using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public enum FileAction
{
    Trash = 1,
    Restore = 2,
    Favorite = 3,
    Unfavorite = 4,
}

public sealed record FileActionRequest(IReadOnlyList<Guid>? BackupIds, FileAction Action);

public sealed record ChangedDto(int Changed);

/// <param name="CoverFileId">The newest photo or video in the album.</param>
public sealed record AlbumDto(Guid Id, string Name, int Count, Guid DeviceId, string DeviceName, DateTime CreatedAt, Guid? CoverFileId = null);

public sealed record AlbumNameRequest(string? Name);

public sealed record AlbumItemsRequest(IReadOnlyList<Guid>? BackupIds, bool Remove = false);

/// <summary>
/// Favorites, albums and the trash. As in <see cref="LibraryService"/>, <c>restrictToDevice</c> limits a phone to its own
/// backups and albums.
/// <para>
/// Trashing only sets a date: the file stays where it is until <see cref="PurgeAsync"/> removes it after
/// <see cref="Retention"/>, or the owner empties the trash on the PC. Everything that changes or acts on that date holds
/// the finalize lock, so a restore or a repeated upload can't slip in while the file is being deleted.
/// </para>
/// </summary>
public sealed class CollectionService(IMiraDbContext db, StorageService storage, UploadLocks locks, TimeProvider clock, ILogger<CollectionService> logger)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>
    /// From this many trashed files of one phone on, nothing of that phone is deleted without the owner's OK on the PC.
    /// Otherwise a lost or stolen phone could wipe its backups by trashing everything and waiting.
    /// </summary>
    public const int NeedsApproval = 20;

    private const int MaxIds = 500;
    private const int MaxAlbums = 500;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<ChangedDto> ApplyAsync(FileActionRequest request, Guid? restrictToDevice, CancellationToken ct)
    {
        var ids = Ids(request.BackupIds);
        var q = db.DeviceBackups.Where(b => ids.Contains(b.Id) && (restrictToDevice == null || b.DeviceId == restrictToDevice));
        var now = Now;
        using var _ = await locks.AcquireFinalizeAsync(ct);
        var changed = request.Action switch
        {
            FileAction.Trash => await q.Where(b => b.DeletedAt == null).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, now), ct),
            FileAction.Restore => await q.Where(b => b.DeletedAt != null).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, (DateTime?)null), ct),
            FileAction.Favorite => await q.Where(b => !b.IsFavorite).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsFavorite, true), ct),
            FileAction.Unfavorite => await q.Where(b => b.IsFavorite).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsFavorite, false), ct),
            _ => throw MiraException.Validation("Unknown action."),
        };
        if (request.Action is FileAction.Trash or FileAction.Restore)
        {
            logger.LogInformation("{Action}: {Count} backup(s), requested by {Source}", request.Action, changed, restrictToDevice?.ToString() ?? "the PC");
        }

        return new ChangedDto(changed);
    }

    // ---------- Albums ----------

    public async Task<IReadOnlyList<AlbumDto>> ListAlbumsAsync(Guid? restrictToDevice, CancellationToken ct) =>
        await db.Albums.AsNoTracking()
            .Where(a => restrictToDevice == null || a.DeviceId == restrictToDevice)
            .OrderBy(a => a.Name).ThenBy(a => a.Id)
            .Select(a => new AlbumDto(a.Id, a.Name, a.Items.Count(i => i.Backup.DeletedAt == null), a.DeviceId, a.Device.Name, a.CreatedAt,
                a.Items.Where(i => i.Backup.DeletedAt == null && (i.Backup.Category == FileCategory.Photo || i.Backup.Category == FileCategory.Video))
                    .OrderByDescending(i => i.Backup.OriginalCreatedAt ?? i.Backup.UploadedAt).ThenBy(i => i.BackupId)
                    .Select(i => (Guid?)i.Backup.StoredFileId).FirstOrDefault()))
            .ToListAsync(ct);

    public async Task<AlbumDto> CreateAlbumAsync(Guid deviceId, AlbumNameRequest request, CancellationToken ct)
    {
        var name = Name(request);
        if (!await db.Devices.AnyAsync(d => d.Id == deviceId, ct))
        {
            throw MiraException.NotFound(ErrorCodes.DeviceNotFound, "Device not found.");
        }

        if (await db.Albums.CountAsync(a => a.DeviceId == deviceId, ct) >= MaxAlbums)
        {
            throw MiraException.Validation($"There can be at most {MaxAlbums} albums.");
        }

        var album = new Album { Id = Guid.NewGuid(), DeviceId = deviceId, Name = name, CreatedAt = Now };
        db.Albums.Add(album);
        await db.SaveChangesAsync(ct);
        var deviceName = await db.Devices.Where(d => d.Id == deviceId).Select(d => d.Name).FirstAsync(ct);
        return new AlbumDto(album.Id, album.Name, 0, deviceId, deviceName, album.CreatedAt);
    }

    public async Task RenameAlbumAsync(Guid albumId, AlbumNameRequest request, Guid? restrictToDevice, CancellationToken ct)
    {
        var name = Name(request);
        var album = await FindAlbumAsync(albumId, restrictToDevice, ct);
        album.Name = name;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes only the album; its files stay in the library.</summary>
    public async Task DeleteAlbumAsync(Guid albumId, Guid? restrictToDevice, CancellationToken ct)
    {
        db.Albums.Remove(await FindAlbumAsync(albumId, restrictToDevice, ct));
        await db.SaveChangesAsync(ct);
    }

    public async Task<ChangedDto> ChangeAlbumItemsAsync(Guid albumId, AlbumItemsRequest request, Guid? restrictToDevice, CancellationToken ct)
    {
        var ids = Ids(request.BackupIds);
        var album = await FindAlbumAsync(albumId, restrictToDevice, ct);
        if (request.Remove)
        {
            return new ChangedDto(await db.AlbumItems.Where(i => i.AlbumId == albumId && ids.Contains(i.BackupId)).ExecuteDeleteAsync(ct));
        }

        // An album belongs to one phone, so only that phone's backups fit in it, whoever is asking.
        using var _ = await locks.AcquireFinalizeAsync(ct);
        var add = await db.DeviceBackups
            .Where(b => ids.Contains(b.Id) && b.DeviceId == album.DeviceId && b.DeletedAt == null &&
                        !db.AlbumItems.Any(i => i.AlbumId == albumId && i.BackupId == b.Id))
            .Select(b => b.Id).ToListAsync(ct);
        var now = Now;
        db.AlbumItems.AddRange(add.Select(id => new AlbumItem { AlbumId = albumId, BackupId = id, AddedAt = now }));
        await db.SaveChangesAsync(ct);
        return new ChangedDto(add.Count);
    }

    private async Task<Album> FindAlbumAsync(Guid albumId, Guid? restrictToDevice, CancellationToken ct) =>
        await db.Albums.FirstOrDefaultAsync(a => a.Id == albumId && (restrictToDevice == null || a.DeviceId == restrictToDevice), ct)
        ?? throw MiraException.NotFound(ErrorCodes.AlbumNotFound, "Album not found.");

    // ---------- Permanent deletion ----------

    /// <summary>
    /// Deletes what has been in the trash for the whole retention time, except large batches (<see cref="NeedsApproval"/>)
    /// and files of revoked phones. Those wait until the owner empties the trash on the PC.
    /// </summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken ct)
    {
        var before = Now - Retention;
        var ids = await db.DeviceBackups
            .Where(b => b.DeletedAt != null && b.DeletedAt <= before && b.Device.Status == DeviceStatus.Active &&
                        db.DeviceBackups.Count(o => o.DeviceId == b.DeviceId && o.DeletedAt != null) < NeedsApproval)
            .Select(b => b.Id).ToListAsync(ct);
        return ids.Count == 0 ? 0 : await PurgeAsync(before, ids, ct);
    }

    /// <summary>Deletes trashed files now: the given ones, or everything in the trash. Only offered on the PC.</summary>
    public Task<int> EmptyTrashAsync(IReadOnlyList<Guid>? backupIds, CancellationToken ct) =>
        PurgeAsync(Now, backupIds is null ? null : Ids(backupIds), ct);

    private async Task<int> PurgeAsync(DateTime trashedBefore, List<Guid>? only, CancellationToken ct)
    {
        var candidates = await db.DeviceBackups.AsNoTracking()
            .Where(b => b.DeletedAt != null && b.DeletedAt <= trashedBefore && (only == null || only.Contains(b.Id)))
            .Select(b => b.Id).ToListAsync(ct);
        var purged = 0;
        foreach (var id in candidates)
        {
            ct.ThrowIfCancellationRequested();
            using var _ = await locks.AcquireFinalizeAsync(ct);
            if (await PurgeOneAsync(id, trashedBefore))
            {
                purged++;
            }
        }

        if (purged > 0)
        {
            logger.LogInformation("Permanently deleted {Count} trashed backup(s)", purged);
        }

        return purged;
    }

    private async Task<bool> PurgeOneAsync(Guid backupId, DateTime trashedBefore)
    {
        var ct = CancellationToken.None; // file and record must go together
        var backup = await db.DeviceBackups.AsNoTracking().Include(b => b.StoredFile)
            .FirstOrDefaultAsync(b => b.Id == backupId && b.DeletedAt != null && b.DeletedAt <= trashedBefore, ct);
        if (backup is null)
        {
            return false; // restored in the meantime
        }

        // The same file may also be backed up by another phone, or under another name, in the trash or not.
        var shared = await db.DeviceBackups.AnyAsync(b => b.StoredFileId == backup.StoredFileId && b.Id != backupId, ct);
        if (!shared)
        {
            try
            {
                var destination = await storage.RequireDestinationAsync(backup.StoredFile.StorageDestinationId, ct);
                DeleteFile(destination.GetLibraryFile(backup.StoredFile.RelativePath));
                foreach (var size in Enum.GetValues<ThumbnailSize>())
                {
                    if (destination.GetThumbnailFile(backup.StoredFileId, size.ToString()) is { } thumbnail)
                    {
                        DeleteFile(thumbnail);
                    }
                }
            }
            catch (Exception ex) when (ex is MiraException or IOException or UnauthorizedAccessException)
            {
                // Drive not connected or file in use. The record stays in the trash, so the next run tries again.
                logger.LogWarning("Could not delete trashed file {FileId} yet: {Message}", backup.StoredFileId, ex.Message);
                return false;
            }
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.AlbumItems.Where(i => i.BackupId == backupId).ExecuteDeleteAsync(ct);
        await db.DeviceBackups.Where(b => b.Id == backupId).ExecuteDeleteAsync(ct);
        if (!shared)
        {
            if (backup.StoredFile.MirrorPath is { } copy)
            {
                db.MirrorDeletions.Add(new MirrorDeletion { Path = copy });
                await db.SaveChangesAsync(ct);
            }

            await db.StoredFiles.Where(f => f.Id == backup.StoredFileId).ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static List<Guid> Ids(IReadOnlyList<Guid>? ids) =>
        ids is { Count: > 0 and <= MaxIds } ? ids.Distinct().ToList() : throw MiraException.Validation($"Choose between 1 and {MaxIds} files.");

    private static string Name(AlbumNameRequest request) =>
        request.Name?.Trim() is { Length: > 0 and <= 100 } name ? name : throw MiraException.Validation("An album name of at most 100 characters is required.");
}
