using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Uploads;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Devices;

public sealed record DeviceDto(
    Guid Id,
    string Name,
    DevicePlatform Platform,
    DeviceStatus Status,
    DateTime RegisteredAt,
    DateTime? LastSeenAt,
    DateTime? RevokedAt,
    bool IsOnline,
    int BackupCount);

public sealed record MoveBackupsRequest(Guid ToDeviceId);

public sealed record MovedDto(int Moved);

/// <summary>The authenticated caller on the device API.</summary>
public sealed record DeviceIdentity(Guid DeviceId, string DeviceName);

public sealed class DeviceService(
    IMiraDbContext db,
    IOptions<PairingOptions> options,
    UploadLocks locks,
    TimeProvider clock,
    ILogger<DeviceService> logger)
{
    private static readonly TimeSpan LastSeenWriteInterval = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyList<DeviceDto>> ListAsync(CancellationToken ct)
    {
        var onlineSince = clock.GetUtcNow().UtcDateTime - options.Value.OnlineWindow;
        return await db.Devices.AsNoTracking()
            .OrderBy(d => d.Status).ThenByDescending(d => d.LastSeenAt)
            .Select(d => new DeviceDto(
                d.Id, d.Name, d.Platform, d.Status, d.RegisteredAt, d.LastSeenAt, d.RevokedAt,
                d.Status == DeviceStatus.Active && d.LastSeenAt != null && d.LastSeenAt >= onlineSince,
                db.DeviceBackups.Count(b => b.DeviceId == d.Id && b.DeletedAt == null)))
            .ToListAsync(ct);
    }

    /// <summary>Revokes a device and all its credentials; effective on the next request (FR-AUT-008, NFR-SEC-011).</summary>
    public async Task RevokeAsync(Guid deviceId, CancellationToken ct)
    {
        var device = await db.Devices.Include(d => d.Credentials).FirstOrDefaultAsync(d => d.Id == deviceId, ct)
                     ?? throw MiraException.NotFound(ErrorCodes.DeviceNotFound, "Device not found.");
        if (device.Status == DeviceStatus.Revoked)
        {
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        device.Status = DeviceStatus.Revoked;
        device.RevokedAt = now;
        foreach (var credential in device.Credentials.Where(c => c.RevokedAt is null))
        {
            credential.RevokedAt = now;
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Device {DeviceId} revoked", deviceId);
    }

    /// <summary>
    /// Gives a revoked phone's backups and albums to another one, for a new phone or a reinstalled app. Files that both
    /// have are merged. The upload history keeps the old name.
    /// </summary>
    public async Task<MovedDto> MoveBackupsAsync(Guid fromId, Guid toId, CancellationToken ct)
    {
        using var _ = await locks.AcquireFinalizeAsync(ct); // no upload or deletion in between
        var from = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == fromId, ct)
                   ?? throw MiraException.NotFound(ErrorCodes.DeviceNotFound, "Device not found.");
        var to = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == toId, ct)
                 ?? throw MiraException.NotFound(ErrorCodes.DeviceNotFound, "Device not found.");
        if (from.Status != DeviceStatus.Revoked || to.Status != DeviceStatus.Active)
        {
            throw MiraException.Validation("Backups can only be moved from a revoked phone to a paired one.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var moved = await db.DeviceBackups.CountAsync(b => b.DeviceId == fromId, ct);
        var both = await db.DeviceBackups.Where(b => b.DeviceId == fromId)
            .Join(db.DeviceBackups.Where(b => b.DeviceId == toId), o => new { o.StoredFileId, o.OriginalName }, n => new { n.StoredFileId, n.OriginalName },
                (o, n) => new { Old = o, New = n })
            .ToListAsync(ct);
        foreach (var pair in both)
        {
            pair.New.IsFavorite |= pair.Old.IsFavorite;
            if (pair.Old.DeletedAt is null)
            {
                pair.New.DeletedAt = null; // still wanted on one of them
            }

            var kept = await db.AlbumItems.AsNoTracking().Where(i => i.BackupId == pair.Old.Id).ToListAsync(ct);
            foreach (var item in kept)
            {
                if (!await db.AlbumItems.AnyAsync(i => i.AlbumId == item.AlbumId && i.BackupId == pair.New.Id, ct))
                {
                    db.AlbumItems.Add(new AlbumItem { AlbumId = item.AlbumId, BackupId = pair.New.Id, AddedAt = item.AddedAt });
                }
            }

            db.DeviceBackups.Remove(pair.Old); // its album items go with it
        }

        await db.SaveChangesAsync(ct);

        // Old trash of a lost phone must not be deleted right after the move: its 30 days start again.
        await db.DeviceBackups.Where(b => b.DeviceId == fromId && b.DeletedAt != null).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, now), ct);
        await db.DeviceBackups.Where(b => b.DeviceId == fromId).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeviceId, toId), ct);
        await db.Albums.Where(a => a.DeviceId == fromId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DeviceId, toId), ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation("Moved {Count} backup(s) from device {From} to {To}", moved, fromId, toId);
        return new MovedDto(moved);
    }

    /// <summary>Resolves a bearer token to an active device, or null (FR-AUT-006/009).</summary>
    public async Task<DeviceIdentity?> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            return null;
        }

        var hash = Crypto.Sha256Hex(token);
        var now = clock.GetUtcNow().UtcDateTime;
        var match = await db.DeviceCredentials.AsNoTracking()
            .Where(c => c.TokenHash == hash && c.RevokedAt == null && (c.ExpiresAt == null || c.ExpiresAt > now))
            .Select(c => new { c.DeviceId, c.Device.Name, c.Device.Status, c.Device.LastSeenAt })
            .FirstOrDefaultAsync(ct);

        if (match is null || match.Status != DeviceStatus.Active)
        {
            return null;
        }

        if (match.LastSeenAt is null || now - match.LastSeenAt > LastSeenWriteInterval)
        {
            await db.Devices.Where(d => d.Id == match.DeviceId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), ct);
        }

        return new DeviceIdentity(match.DeviceId, match.Name);
    }
}
