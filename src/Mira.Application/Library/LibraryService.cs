using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public sealed record FileQuery(
    Guid? DeviceId = null,
    FileCategory? Category = null,
    DateTime? From = null,
    DateTime? To = null,
    string? Search = null,
    int Page = 1,
    int PageSize = 50);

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
    DateTime UploadedAt);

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

public sealed record LibraryStatsDto(int FileCount, long TotalBytes, int BackupCount, int DeviceCount);

/// <summary>
/// Browsing, search, download and history (SRS §3.7, §3.9). When <c>restrictToDevice</c> is set
/// (device API callers), results are limited to that device's own backups (FR-MGT-001, FR-MGT-008).
/// </summary>
public sealed class LibraryService(IMiraDbContext db, StorageService storage, ILogger<LibraryService> logger)
{
    public async Task<PagedResult<BackupItemDto>> ListBackupsAsync(FileQuery query, Guid? restrictToDevice, CancellationToken ct)
    {
        var page = new PageRequest(query.Page, query.PageSize);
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

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(b => b.UploadedAt).ThenBy(b => b.Id)
            .Skip(page.Skip).Take(page.SafePageSize)
            .Select(b => new BackupItemDto(
                b.Id, b.StoredFileId, b.OriginalName, b.StoredFile.SizeBytes, b.MimeType, b.Category,
                b.DeviceId, b.Device.Name, b.OriginalCreatedAt, b.UploadedAt))
            .ToListAsync(ct);
        return new PagedResult<BackupItemDto>(items, page.SafePage, page.SafePageSize, total);
    }

    public async Task<StoredFileDto> GetFileAsync(Guid fileId, Guid? restrictToDevice, CancellationToken ct)
    {
        var file = await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        var backups = await db.DeviceBackups.AsNoTracking()
            .Where(b => b.StoredFileId == fileId && (restrictToDevice == null || b.DeviceId == restrictToDevice))
            .OrderBy(b => b.UploadedAt)
            .Select(b => new BackupItemDto(
                b.Id, b.StoredFileId, b.OriginalName, b.StoredFile.SizeBytes, b.MimeType, b.Category,
                b.DeviceId, b.Device.Name, b.OriginalCreatedAt, b.UploadedAt))
            .ToListAsync(ct);

        if (file is null || (restrictToDevice is not null && backups.Count == 0))
        {
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "File not found.");
        }

        return new StoredFileDto(file.Id, file.OriginalName, file.SizeBytes, file.MimeType, file.Category, file.Sha256,
            file.RelativePath, file.CreatedAt, backups);
    }

    /// <summary>Authorizes and locates a file for download, verifying it exists first (FR-MGT-006/007/008).</summary>
    public async Task<FileDownload> OpenDownloadAsync(Guid fileId, Guid? restrictToDevice, CancellationToken ct)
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

        var path = destination.GetLibraryFile(file.RelativePath);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != file.SizeBytes)
        {
            logger.LogError("Stored file {FileId} is missing or changed on disk at {Path}", fileId, file.RelativePath);
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "The file is recorded but is missing from the storage drive.");
        }

        return new FileDownload(path, file.MimeType, name, file.SizeBytes);
    }

    public async Task<PagedResult<HistoryItemDto>> ListHistoryAsync(Guid? deviceId, int pageNumber, int pageSize, CancellationToken ct)
    {
        var page = new PageRequest(pageNumber, pageSize);
        var q = db.UploadHistory.AsNoTracking().AsQueryable();
        if (deviceId is not null)
        {
            q = q.Where(h => h.DeviceId == deviceId);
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
        var backupCount = await db.DeviceBackups.CountAsync(ct);
        var deviceCount = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Active, ct);
        return new LibraryStatsDto(fileCount, totalBytes, backupCount, deviceCount);
    }
}
