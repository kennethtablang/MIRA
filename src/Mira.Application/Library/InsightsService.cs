using Microsoft.EntityFrameworkCore;
using Mira.Application.Abstractions;
using Mira.Application.Storage;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public sealed record CategoryUsage(FileCategory Category, int Files, long Bytes);

public sealed record DeviceUsage(Guid DeviceId, string Name, int Files, long Bytes);

public sealed record LargeFile(Guid FileId, Guid BackupId, string Name, string DeviceName, FileCategory Category, long SizeBytes);

/// <param name="Categories">Space on the drive: a file shared by two phones counts once.</param>
/// <param name="Devices">What each phone has backed up: a shared file counts for both.</param>
/// <param name="TrashBytes">Size of the trashed backups.</param>
/// <param name="MonthlyBytes">What 30 days add at the recent pace. Null: too early to say.</param>
public sealed record UsageDto(IReadOnlyList<CategoryUsage> Categories, IReadOnlyList<DeviceUsage> Devices, IReadOnlyList<LargeFile> Largest, long TrashBytes, long? MonthlyBytes = null);

public enum AttentionLevel
{
    Warning = 0,
    Problem = 1,
}

/// <summary>Something the owner should do something about.</summary>
/// <param name="Key">Stays the same while the problem lasts, so that it is announced once.</param>
/// <param name="Page">The dashboard page that helps.</param>
public sealed record AttentionItem(string Key, AttentionLevel Level, string Title, string Text, string Page);

/// <summary>Answers "are my files safe?", "what uses the space?" and "what happened on this day?".</summary>
public sealed class InsightsService(IMiraDbContext db, StorageState storage, TimeProvider clock)
{
    /// <summary>A phone that hasn't contacted MIRA for this long probably isn't backing up any more.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromDays(7);

    /// <summary>Phones need some time to find the PC again after it was off.</summary>
    public static readonly TimeSpan ReconnectTime = TimeSpan.FromHours(2);

    /// <summary>A second drive may be kept unplugged, but not forgotten.</summary>
    public static readonly TimeSpan CopyLateAfter = TimeSpan.FromDays(7);

    /// <summary>Phones try again by themselves, so a failed upload only counts once it stays failed.</summary>
    public static readonly TimeSpan RetryTime = TimeSpan.FromHours(1);

    private static readonly TimeSpan FailuresFor = TimeSpan.FromDays(7);

    private const int MaxMemories = 60;

    public async Task<UsageDto> GetUsageAsync(CancellationToken ct)
    {
        var categories = await db.StoredFiles.GroupBy(f => f.Category)
            .Select(g => new { g.Key, Files = g.Count(), Bytes = g.Sum(f => f.SizeBytes) }).ToListAsync(ct);
        var perDevice = await db.DeviceBackups.Where(b => b.DeletedAt == null).GroupBy(b => b.DeviceId)
            .Select(g => new { g.Key, Files = g.Count(), Bytes = g.Sum(b => b.StoredFile.SizeBytes) }).ToListAsync(ct);
        var names = await db.Devices.ToDictionaryAsync(d => d.Id, d => d.Name, ct);
        // Through the index on size, so that it can stop after a few files.
        var largestFiles = await db.StoredFiles.Where(f => db.DeviceBackups.Any(b => b.StoredFileId == f.Id && b.DeletedAt == null))
            .OrderByDescending(f => f.SizeBytes).ThenByDescending(f => f.Id).Take(8).Select(f => f.Id).ToListAsync(ct);
        var largest = await db.DeviceBackups.AsNoTracking().Where(b => b.DeletedAt == null && largestFiles.Contains(b.StoredFileId))
            .OrderByDescending(b => b.StoredFile.SizeBytes).ThenBy(b => b.Id).Take(8)
            .Select(b => new LargeFile(b.StoredFileId, b.Id, b.OriginalName, b.Device.Name, b.Category, b.StoredFile.SizeBytes)).ToListAsync(ct);
        var trash = await db.DeviceBackups.Where(b => b.DeletedAt != null).SumAsync(b => (long?)b.StoredFile.SizeBytes, ct) ?? 0;
        return new UsageDto(
            categories.OrderByDescending(c => c.Bytes).Select(c => new CategoryUsage(c.Key, c.Files, c.Bytes)).ToList(),
            perDevice.OrderByDescending(d => d.Bytes).Select(d => new DeviceUsage(d.Key, names.GetValueOrDefault(d.Key, "Unknown device"), d.Files, d.Bytes)).ToList(),
            largest, trash, await GetMonthlyBytesAsync(ct));
    }

    /// <summary>
    /// From the last three months. The first week is left out, because it holds everything that was already on the phone.
    /// </summary>
    private async Task<long?> GetMonthlyBytesAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (await db.StoredFiles.MinAsync(f => (DateTime?)f.CreatedAt, ct) is not { } first)
        {
            return null;
        }

        var from = first.AddDays(7) > now.AddDays(-90) ? first.AddDays(7) : now.AddDays(-90);
        var days = (now - from).TotalDays;
        if (days < 14)
        {
            return null;
        }

        var added = await db.StoredFiles.Where(f => f.CreatedAt >= from).SumAsync(f => (long?)f.SizeBytes, ct) ?? 0;
        return (long)(added / days * 30);
    }

    public async Task<IReadOnlyList<AttentionItem>> GetAttentionAsync(DateTime serverStartedAt, CancellationToken ct)
    {
        var items = new List<AttentionItem>();
        var now = clock.GetUtcNow().UtcDateTime;
        var devices = await db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active)
            .Select(d => new { d.Id, d.Name, Seen = d.LastSeenAt ?? d.RegisteredAt }).ToListAsync(ct);

        var mirror = await MirrorConfig.LoadAsync(db, ct);
        var drive = storage.Current;
        if (drive.CheckedAt != DateTime.MinValue && devices.Count > 0 && drive.Availability != StorageAvailability.Available)
        {
            items.Add(new AttentionItem($"storage:{drive.Availability}", AttentionLevel.Problem, "Backup drive not available",
                $"{drive.Message} Phones keep their files queued until it is back." +
                (mirror is null ? string.Empty : " If the drive is broken or lost, the second copy can replace it."), "storage"));
        }
        else if (drive.IsLowSpace)
        {
            items.Add(new AttentionItem("storage:low", AttentionLevel.Warning, "Backup drive almost full", drive.Message, "storage"));
        }

        var broken = await db.StoredFiles.CountAsync(f => f.Health == FileHealth.Damaged || f.Health == FileHealth.Missing, ct);
        if (broken > 0)
        {
            items.Add(new AttentionItem($"health:{broken}", AttentionLevel.Problem,
                broken == 1 ? "1 backed-up file is damaged or missing" : $"{broken} backed-up files are damaged or missing",
                mirror is null ? "See which files under Storage." : "See which files under Storage, and repair them from the second copy.", "storage"));
        }

        if (mirror is not null && now - (mirror.CompletedAt ?? mirror.Since) >= CopyLateAfter)
        {
            var waiting = await db.StoredFiles.CountAsync(f => f.MirrorPath == null, ct);
            if (waiting > 0)
            {
                items.Add(new AttentionItem("mirror:late", AttentionLevel.Warning, $"The second copy is missing {waiting} file(s)",
                    "It hasn't been complete for a week. Connect the second drive, and check that it has free space.", "storage"));
            }
        }

        var trash = await db.DeviceBackups.Where(b => b.DeletedAt != null).GroupBy(b => new { b.DeviceId, b.Device.Name, b.Device.Status })
            .Select(g => new { g.Key.DeviceId, g.Key.Name, g.Key.Status, Count = g.Count() }).ToListAsync(ct);
        items.AddRange(trash.Where(t => t.Count >= CollectionService.NeedsApproval || t.Status != DeviceStatus.Active).Select(t => new AttentionItem(
            $"trash:{t.DeviceId}", AttentionLevel.Warning, $"{t.Count} file(s) from {t.Name} are in the trash",
            "MIRA won't delete these without your OK. If you didn't expect this, restore them in the Library and revoke the phone under Devices. " +
            "Otherwise empty the trash.", "library")));

        var (since, until) = (now - FailuresFor, now - RetryTime);
        var failed = await db.UploadHistory
            .Where(h => h.FinishedAt >= since && h.FinishedAt <= until && h.Outcome == UploadOutcome.Failed)
            .Where(h => !db.UploadHistory.Any(later => later.DeviceId == h.DeviceId && later.FinishedAt > h.FinishedAt && later.FileName == h.FileName &&
                                                       (later.Outcome == UploadOutcome.Completed || later.Outcome == UploadOutcome.CompletedDuplicate)))
            .Select(h => new { h.DeviceId, h.FileName }).Distinct()
            .GroupBy(h => h.DeviceId).Select(g => new { DeviceId = g.Key, Files = g.Count() }).ToListAsync(ct);
        items.AddRange(devices.Join(failed, d => d.Id, f => f.DeviceId, (d, f) => new AttentionItem($"uploads:{d.Id}", AttentionLevel.Warning,
            f.Files == 1 ? $"1 file from {d.Name} could not be backed up" : $"{f.Files} files from {d.Name} could not be backed up",
            "See why under Problems in Activity. Open MIRA on the phone to try again.", "activity")));

        if (now - serverStartedAt >= ReconnectTime)
        {
            items.AddRange(devices.Where(d => now - d.Seen >= SilentAfter).Select(d => new AttentionItem($"silent:{d.Id}", AttentionLevel.Warning,
                $"{d.Name} has stopped checking in",
                $"Last contact {(int)(now - d.Seen).TotalDays} days ago, so new photos on it are not backed up. Open MIRA on the phone while it is on your network.",
                "devices")));
        }

        return items;
    }

    /// <summary>Photos and videos taken on today's date in earlier years, newest first.</summary>
    /// <param name="offsetMinutes">The caller's distance from UTC, because "today" and the day a photo was taken are local.</param>
    public async Task<IReadOnlyList<BackupItemDto>> GetMemoriesAsync(int offsetMinutes, Guid? restrictToDevice, CancellationToken ct)
    {
        double offset = Math.Clamp(offsetMinutes, -14 * 60, 14 * 60);
        var today = clock.GetUtcNow().UtcDateTime.AddMinutes(offset);
        int year = today.Year, month = today.Month, day = today.Day;
        return await db.DeviceBackups.AsNoTracking()
            .Where(b => b.DeletedAt == null && (restrictToDevice == null || b.DeviceId == restrictToDevice) &&
                        (b.Category == FileCategory.Photo || b.Category == FileCategory.Video) && b.OriginalCreatedAt != null &&
                        b.OriginalCreatedAt.Value.AddMinutes(offset).Month == month && b.OriginalCreatedAt.Value.AddMinutes(offset).Day == day &&
                        b.OriginalCreatedAt.Value.AddMinutes(offset).Year < year)
            .OrderByDescending(b => b.OriginalCreatedAt).ThenBy(b => b.Id).Take(MaxMemories)
            .Select(b => new BackupItemDto(
                b.Id, b.StoredFileId, b.OriginalName, b.StoredFile.SizeBytes, b.MimeType, b.Category,
                b.DeviceId, b.Device.Name, b.OriginalCreatedAt, b.UploadedAt, b.IsFavorite, b.DeletedAt))
            .ToListAsync(ct);
    }
}
