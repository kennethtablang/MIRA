using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public sealed record FileQuery(
    Guid? DeviceId = null,
    FileCategory? Category = null,
    DateTime? From = null,
    DateTime? To = null,
    string? Search = null,
    int Page = 1,
    int PageSize = 50,
    /// <summary>True: photos and videos only (the phone's gallery).</summary>
    bool? Media = null,
    FileSort? Sort = null,
    bool? Favorite = null,
    Guid? AlbumId = null,
    /// <summary>True: what is in the trash. Otherwise trashed files are left out.</summary>
    bool? Trash = null);

/// <summary>Every file matching a query, for doing something with all of them.</summary>
public sealed record MatchingFilesDto(IReadOnlyList<Guid> BackupIds, IReadOnlyList<Guid> DeviceIds);

/// <summary>How many files were taken in one month.</summary>
public sealed record TimelineMonth(int Year, int Month, int Count);

public enum FileSort
{
    /// <summary>Newest backup first (the default).</summary>
    Uploaded = 0,

    /// <summary>Newest photo first, by the date it was taken.</summary>
    Taken = 1,
}

public enum ThumbnailSize
{
    /// <summary>For a gallery grid.</summary>
    Grid = 0,

    /// <summary>For one photo filling a phone screen, with room to zoom.</summary>
    Preview = 1,
}

public sealed record BackupItemDto(
    Guid BackupId,
    Guid FileId,
    string Name,
    long SizeBytes,
    string MimeType,
    FileCategory Category,
    Guid DeviceId,
    string DeviceName,
    DateTime? OriginalCreatedAt,
    DateTime UploadedAt,
    bool IsFavorite,
    DateTime? DeletedAt);

public sealed record StoredFileDto(
    Guid FileId,
    string Name,
    long SizeBytes,
    string MimeType,
    FileCategory Category,
    string Sha256,
    string RelativePath,
    DateTime CreatedAt,
    IReadOnlyList<BackupItemDto> Backups);

public sealed record FileDownload(string FullPath, string MimeType, string DownloadName, long SizeBytes);

public sealed record HistoryItemDto(
    long Id,
    Guid DeviceId,
    string DeviceName,
    Guid? UploadId,
    Guid? FileId,
    string FileName,
    long SizeBytes,
    DateTime StartedAt,
    DateTime FinishedAt,
    UploadOutcome Outcome,
    string? ErrorCode);

public sealed record LibraryStatsDto(int FileCount, long TotalBytes, int BackupCount, int DeviceCount, int TrashCount);

/// <summary>
/// Browsing, search, download and history (SRS §3.7, §3.9). When <c>restrictToDevice</c> is set
/// (device API callers), results are limited to that device's own backups (FR-MGT-001, FR-MGT-008).
/// </summary>
public sealed class LibraryService(IMiraDbContext db, StorageService storage, IThumbnailRenderer thumbnails, ILogger<LibraryService> logger)
{
    public async Task<PagedResult<BackupItemDto>> ListBackupsAsync(FileQuery query, Guid? restrictToDevice, CancellationToken ct)
    {
        var page = new PageRequest(query.Page, query.PageSize);
        var q = Filter(query, restrictToDevice);
        var total = await q.CountAsync(ct);
        var ordered = query.Sort == FileSort.Taken
            ? q.OrderByDescending(b => b.OriginalCreatedAt ?? b.UploadedAt)
            : q.OrderByDescending(b => b.UploadedAt);
        // The page is picked by id first. Otherwise every skipped row is looked up in the other tables too, which takes seconds deep in a large library.
        var ids = await ordered.ThenBy(b => b.Id).Skip(page.Skip).Take(page.SafePageSize).Select(b => b.Id).ToListAsync(ct);
        var found = await db.DeviceBackups.AsNoTracking().Where(b => ids.Contains(b.Id))
            .Select(b => new BackupItemDto(
                b.Id, b.StoredFileId, b.OriginalName, b.StoredFile.SizeBytes, b.MimeType, b.Category,
                b.DeviceId, b.Device.Name, b.OriginalCreatedAt, b.UploadedAt, b.IsFavorite, b.DeletedAt))
            .ToDictionaryAsync(b => b.BackupId, ct);
        var items = ids.Where(found.ContainsKey).Select(id => found[id]).ToList(); // one may have been deleted in between
        return new PagedResult<BackupItemDto>(items, page.SafePage, page.SafePageSize, total);
    }

    /// <summary>What <see cref="ListBackupsAsync"/> would list on all its pages together, newest first.</summary>
    public async Task<MatchingFilesDto> ListAllAsync(FileQuery query, CancellationToken ct)
    {
        var all = await Filter(query, null).OrderByDescending(b => b.OriginalCreatedAt ?? b.UploadedAt).ThenBy(b => b.Id)
            .Select(b => new { b.Id, b.DeviceId }).ToListAsync(ct);
        return new MatchingFilesDto(all.Select(b => b.Id).ToList(), all.Select(b => b.DeviceId).Distinct().ToList());
    }

    /// <summary>The months that have files matching the query, newest first, for jumping to a date.</summary>
    /// <param name="offsetMinutes">The caller's distance from UTC, because months are local.</param>
    public async Task<IReadOnlyList<TimelineMonth>> GetTimelineAsync(FileQuery query, int offsetMinutes, Guid? restrictToDevice, CancellationToken ct)
    {
        double offset = Math.Clamp(offsetMinutes, -14 * 60, 14 * 60);
        return await Filter(query with { From = null, To = null }, restrictToDevice)
            .Select(b => (b.OriginalCreatedAt ?? b.UploadedAt).AddMinutes(offset))
            .GroupBy(d => new { d.Year, d.Month })
            .OrderByDescending(g => g.Key.Year).ThenByDescending(g => g.Key.Month)
            .Select(g => new TimelineMonth(g.Key.Year, g.Key.Month, g.Count()))
            .ToListAsync(ct);
    }

    private IQueryable<DeviceBackup> Filter(FileQuery query, Guid? restrictToDevice)
    {
        var q = db.DeviceBackups.AsNoTracking().AsQueryable();

        var deviceId = restrictToDevice ?? query.DeviceId;
        if (deviceId is not null)
        {
            q = q.Where(b => b.DeviceId == deviceId);
        }

        if (query.Category is not null)
        {
            q = q.Where(b => b.Category == query.Category);
        }

        if (query.Media == true)
        {
            q = q.Where(b => b.Category == FileCategory.Photo || b.Category == FileCategory.Video);
        }

        q = query.Trash == true ? q.Where(b => b.DeletedAt != null) : q.Where(b => b.DeletedAt == null);
        if (query.Favorite == true)
        {
            q = q.Where(b => b.IsFavorite);
        }

        if (query.AlbumId is { } albumId)
        {
            // Restricting the backups to the caller's own is enough: an album only holds its owner's backups.
            q = q.Where(b => db.AlbumItems.Any(i => i.AlbumId == albumId && i.BackupId == b.Id));
        }

        if (query.From is not null)
        {
            q = q.Where(b => (b.OriginalCreatedAt ?? b.UploadedAt) >= query.From);
        }

        if (query.To is not null)
        {
            q = q.Where(b => (b.OriginalCreatedAt ?? b.UploadedAt) < query.To);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            if (term.Length > 200)
            {
                throw MiraException.Validation("Search text is too long.");
            }

            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            q = q.Where(b => EF.Functions.Like(b.OriginalName, pattern, "\\"));
        }

        return q;
    }

    public async Task<StoredFileDto> GetFileAsync(Guid fileId, Guid? restrictToDevice, CancellationToken ct)
    {
        var file = await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        var backups = await db.DeviceBackups.AsNoTracking()
            .Where(b => b.StoredFileId == fileId && (restrictToDevice == null || b.DeviceId == restrictToDevice))
            .OrderBy(b => b.UploadedAt)
            .Select(b => new BackupItemDto(
                b.Id, b.StoredFileId, b.OriginalName, b.StoredFile.SizeBytes, b.MimeType, b.Category,
                b.DeviceId, b.Device.Name, b.OriginalCreatedAt, b.UploadedAt, b.IsFavorite, b.DeletedAt))
            .ToListAsync(ct);

        if (file is null || (restrictToDevice is not null && backups.Count == 0))
        {
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "File not found.");
        }

        return new StoredFileDto(file.Id, file.OriginalName, file.SizeBytes, file.MimeType, file.Category, file.Sha256,
            file.RelativePath, file.CreatedAt, backups);
    }

    /// <summary>Authorizes and locates a file for download, verifying it exists first (FR-MGT-006/007/008).</summary>
    public async Task<FileDownload> OpenDownloadAsync(Guid fileId, Guid? restrictToDevice, CancellationToken ct) =>
        (await LocateAsync(fileId, restrictToDevice, ct)).File;

    /// <summary>
    /// A JPEG of the file, made on first request and then kept on the storage drive. Same access rules as a download.
    /// </summary>
    public async Task<byte[]> GetThumbnailAsync(Guid fileId, ThumbnailSize size, Guid? restrictToDevice, CancellationToken ct)
    {
        // Query binding also accepts numbers, and each unknown one would add another cached copy to the drive.
        if (!Enum.IsDefined(size))
        {
            throw MiraException.Validation("Unknown thumbnail size.");
        }

        var (file, destination) = await LocateAsync(fileId, restrictToDevice, ct);
        var cached = destination.GetThumbnailFile(fileId, size.ToString());
        try
        {
            if (cached is not null)
            {
                return await File.ReadAllBytesAsync(cached, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not made yet, or unreadable: make it now.
        }

        var image = await thumbnails.RenderJpegAsync(file.FullPath, size == ThumbnailSize.Grid ? 512 : 2048, ct)
                    ?? throw MiraException.NotFound(ErrorCodes.ThumbnailUnavailable, "The server can't make a preview of this file.");

        if (cached is null)
        {
            return image;
        }

        var temp = $"{cached}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
            await File.WriteAllBytesAsync(temp, image, ct);
            File.Move(temp, cached, overwrite: true); // never leaves a half-written image under the final name
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A full or read-only drive only costs the cache; the caller still gets the image.
            logger.LogDebug("Could not cache the thumbnail of {FileId}: {Message}", fileId, ex.Message);
            try
            {
                File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return image;
    }

    private async Task<(FileDownload File, ResolvedDestination Destination)> LocateAsync(Guid fileId, Guid? restrictToDevice, CancellationToken ct)
    {
        var file = await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        string? name = file?.OriginalName;
        if (file is not null && restrictToDevice is not null)
        {
            name = await db.DeviceBackups
                .Where(b => b.StoredFileId == fileId && b.DeviceId == restrictToDevice)
                .OrderBy(b => b.UploadedAt).Select(b => b.OriginalName).FirstOrDefaultAsync(ct);
        }

        if (file is null || name is null)
        {
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "File not found.");
        }

        ResolvedDestination destination;
        try
        {
            destination = await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
        }
        catch (MiraException ex)
        {
            logger.LogWarning("Download of {FileId} failed: {Reason}", fileId, ex.Message);
            throw;
        }

        string? path;
        try
        {
            path = destination.GetLibraryFile(file.RelativePath);
        }
        catch (IOException)
        {
            path = null; // behind a link
        }

        if (path is null || new FileInfo(path) is not { Exists: true } info || info.Length != file.SizeBytes)
        {
            logger.LogError("Stored file {FileId} is missing or changed on disk at {Path}", fileId, file.RelativePath);
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "The file is recorded but is missing from the storage drive.");
        }

        return (new FileDownload(path, file.MimeType, name, file.SizeBytes), destination);
    }

    public async Task<PagedResult<HistoryItemDto>> ListHistoryAsync(Guid? deviceId, bool problems, int pageNumber, int pageSize, CancellationToken ct)
    {
        var page = new PageRequest(pageNumber, pageSize);
        var q = db.UploadHistory.AsNoTracking().AsQueryable();
        if (deviceId is not null)
        {
            q = q.Where(h => h.DeviceId == deviceId);
        }

        if (problems)
        {
            q = q.Where(h => h.Outcome == UploadOutcome.Failed || h.Outcome == UploadOutcome.Expired);
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(h => h.FinishedAt).ThenByDescending(h => h.Id)
            .Skip(page.Skip).Take(page.SafePageSize)
            .Select(h => new HistoryItemDto(
                h.Id, h.DeviceId,
                db.Devices.Where(d => d.Id == h.DeviceId).Select(d => d.Name).FirstOrDefault() ?? "Unknown device",
                h.UploadSessionId, h.StoredFileId, h.FileName, h.SizeBytes, h.StartedAt, h.FinishedAt, h.Outcome, h.ErrorCode))
            .ToListAsync(ct);
        return new PagedResult<HistoryItemDto>(items, page.SafePage, page.SafePageSize, total);
    }

    public async Task<LibraryStatsDto> GetStatsAsync(CancellationToken ct)
    {
        var fileCount = await db.StoredFiles.CountAsync(ct);
        var totalBytes = fileCount == 0 ? 0 : await db.StoredFiles.SumAsync(f => f.SizeBytes, ct);
        var backupCount = await db.DeviceBackups.CountAsync(b => b.DeletedAt == null, ct);
        var trashCount = await db.DeviceBackups.CountAsync(b => b.DeletedAt != null, ct);
        var deviceCount = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Active, ct);
        return new LibraryStatsDto(fileCount, totalBytes, backupCount, deviceCount, trashCount);
    }
}
