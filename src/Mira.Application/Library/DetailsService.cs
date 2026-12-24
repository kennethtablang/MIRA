using Microsoft.EntityFrameworkCore;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

/// <param name="VerifiedAt">When the file was last read again and compared. Null: not since it was stored.</param>
/// <param name="CopiedAt">When the second copy was made or checked. Null: there is none.</param>
/// <param name="Media">Null when the file says nothing, or its drive isn't connected.</param>
public sealed record FileDetailsDto(
    string Path, string MimeType, DateTime UploadedAt, DateTime? ModifiedAt, FileHealth Health, DateTime? VerifiedAt, DateTime? CopiedAt,
    IReadOnlyList<string> Albums, MediaDetails? Media);

/// <summary>Everything MIRA knows about one backup, for the owner on the PC.</summary>
public sealed class DetailsService(IMiraDbContext db, StorageService storage, IMediaDates media)
{
    public async Task<FileDetailsDto> GetAsync(Guid backupId, CancellationToken ct)
    {
        var backup = await db.DeviceBackups.AsNoTracking().Include(b => b.StoredFile).FirstOrDefaultAsync(b => b.Id == backupId, ct)
                     ?? throw MiraException.NotFound(ErrorCodes.FileNotFound, "File not found.");
        var file = backup.StoredFile;
        var albums = await db.Albums.Where(a => a.Items.Any(i => i.BackupId == backupId)).OrderBy(a => a.Name).Select(a => a.Name).ToListAsync(ct);
        MediaDetails? details = null;
        try
        {
            var destination = await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
            details = await media.GetDetailsAsync(destination.GetLibraryFile(file.RelativePath), ct);
        }
        catch (Exception ex) when (ex is MiraException or IOException or UnauthorizedAccessException)
        {
            // The rest is still worth showing.
        }

        return new FileDetailsDto(file.RelativePath, backup.MimeType, backup.UploadedAt, backup.OriginalModifiedAt, file.Health, file.VerifiedAt,
            file.MirrorPath is null ? null : file.MirroredAt, albums, details);
    }
}
