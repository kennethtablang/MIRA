using Microsoft.EntityFrameworkCore;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;

namespace Mira.Application.Library;

/// <param name="Date">The right day, or null for the original date.</param>
public sealed record ChangeDateRequest(IReadOnlyList<Guid>? BackupIds, DateOnly? Date);

/// <summary>
/// Corrects when photos were taken, for scans, messenger pictures and cameras with a wrong clock. Only MIRA's record changes,
/// never the file.
/// </summary>
public sealed class DateService(IMiraDbContext db, StorageService storage, IMediaDates dates, TimeProvider clock)
{
    private const int MaxIds = 500;
    private const int FirstYear = 1826; // the oldest surviving photo

    public async Task<ChangedDto> ChangeAsync(ChangeDateRequest request, CancellationToken ct)
    {
        if (request.BackupIds is not { Count: > 0 and <= MaxIds })
        {
            throw MiraException.Validation($"Choose between 1 and {MaxIds} files.");
        }

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        if (request.Date is { } day && (day.Year < FirstYear || day > today))
        {
            throw MiraException.Validation($"Choose a date between {FirstYear} and today.");
        }

        var ids = request.BackupIds.Distinct().ToList();
        var backups = await db.DeviceBackups.Include(b => b.StoredFile).Where(b => ids.Contains(b.Id) && b.DeletedAt == null).ToListAsync(ct);
        var uploads = request.Date is null ? backups.Select(b => b.UploadSessionId).OfType<Guid>().ToList() : [];
        var sent = await db.UploadSessions.AsNoTracking().Where(u => uploads.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.OriginalCreatedAt, ct);
        var changed = 0;
        foreach (var backup in backups)
        {
            var current = backup.OriginalCreatedAt ?? backup.UploadedAt;
            var taken = request.Date is { } date
                ? OnDay(date, current)
                : await FromFileAsync(backup.StoredFile.StorageDestinationId, backup.StoredFile.RelativePath, ct)
                  ?? (backup.UploadSessionId is { } upload && sent.TryGetValue(upload, out var original) ? original : backup.OriginalModifiedAt);
            if (taken != backup.OriginalCreatedAt)
            {
                backup.OriginalCreatedAt = taken;
                changed++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new ChangedDto(changed);
    }

    /// <summary>Keeps the time of day, so that several photos stay in order.</summary>
    private DateTime OnDay(DateOnly date, DateTime current)
    {
        var zone = clock.LocalTimeZone;
        var local = date.ToDateTime(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(current, zone)));
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1); // skipped that day by daylight saving time
        }

        var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        var now = clock.GetUtcNow().UtcDateTime;
        return utc > now ? now : utc;
    }

    private async Task<DateTime?> FromFileAsync(Guid destinationId, string relativePath, CancellationToken ct)
    {
        var destination = await storage.RequireDestinationAsync(destinationId, ct);
        try
        {
            var taken = await dates.GetTakenAsync(destination.GetLibraryFile(relativePath), ct);
            return taken is { Year: >= 1980 } date && date <= clock.GetUtcNow().UtcDateTime.AddDays(1) ? date : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
