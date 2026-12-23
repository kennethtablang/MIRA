using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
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

/// <summary>The authenticated caller on the device API.</summary>
public sealed record DeviceIdentity(Guid DeviceId, string DeviceName);

public sealed class DeviceService(
    IMiraDbContext db,
    IOptions<PairingOptions> options,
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
