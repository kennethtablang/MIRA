using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

/// <summary>The one copy, repair or takeover that may run at a time.</summary>
public sealed class MirrorState : RunState;

/// <param name="Pending">Healthy files that are not on the second drive yet.</param>
/// <param name="CompletedAt">When every file was last known to be on the second drive.</param>
/// <param name="CanTakeOver">The main drive is unavailable and this one can replace it.</param>
public sealed record MirrorDto(
    bool IsConfigured, string? VolumeLabel, string? DriveLetter, string? RootPath, bool IsAvailable, string? Message,
    int Copied, int Pending, long PendingBytes, DateTime? CompletedAt, bool CanTakeOver, RunStatus Run)
{
    internal static MirrorDto None(RunStatus run) => new(false, null, null, null, false, null, 0, 0, 0, null, false, run);
}

/// <param name="LeftBehind">Files that were only on the old drive.</param>
public sealed record TakeOverDto(int Moved, int LeftBehind);

/// <summary>Which destination holds the second copy. Kept in the server settings.</summary>
internal sealed record MirrorConfig(Guid DestinationId, DateTime Since, DateTime? CompletedAt)
{
    private const string Key = "mirror";

    public static async Task<MirrorConfig?> LoadAsync(IMiraDbContext db, CancellationToken ct) =>
        await db.ServerSettings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).FirstOrDefaultAsync(ct) is { } json
            ? JsonSerializer.Deserialize<MirrorConfig>(json) : null;

    public static async Task SaveAsync(IMiraDbContext db, MirrorConfig? config, DateTime now, CancellationToken ct)
    {
        await db.ServerSettings.Where(s => s.Key == Key).ExecuteDeleteAsync(ct);
        if (config is not null)
        {
            db.ServerSettings.Add(new ServerSetting { Key = Key, Value = JsonSerializer.Serialize(config), UpdatedAt = now });
            await db.SaveChangesAsync(ct);
        }
    }
}

/// <summary>
/// Keeps a second copy of the library on another drive, because one drive is not a backup.
/// <list type="bullet">
/// <item>Every copy is compared with the SHA-256 from the upload, so a damaged file never replaces a good copy.</item>
/// <item>Files on the second drive that MIRA didn't put there are never overwritten or deleted.</item>
/// <item>A file is only removed there after it was deleted for good in MIRA.</item>
/// <item>The copy has the same layout as the main drive, so it can take over when that one is lost.</item>
/// </list>
/// </summary>
public sealed class MirrorService(
    IMiraDbContext db, StorageService storage, StorageState storageState, StorageLocator locator, UploadLocks locks, MirrorState state,
    IOptions<UploadOptions> options, TimeProvider clock, ILogger<MirrorService> logger)
{
    /// <summary>Copies are re-read about this often.</summary>
    public static readonly TimeSpan VerifyInterval = TimeSpan.FromDays(30);

    private const long VerifyBytesPerRun = 20L * 1024 * 1024 * 1024;
    private const int DatabaseCopies = 7;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<MirrorDto> GetAsync(CancellationToken ct)
    {
        var pending = db.StoredFiles.Where(IsPending);
        if (await MirrorConfig.LoadAsync(db, ct) is not { } config || await FindAsync(config.DestinationId, ct) is not { } destination)
        {
            // What a second drive would have to hold, so the owner can choose one that is large enough.
            return MirrorDto.None(state.Run) with { Pending = await pending.CountAsync(ct), PendingBytes = await pending.SumAsync(f => (long?)f.SizeBytes, ct) ?? 0 };
        }

        var found = locator.Resolve(destination, probeWrite: false);
        return new MirrorDto(true, destination.Volume.VolumeLabel, found.Volume?.DriveLetter ?? destination.Volume.LastKnownDriveLetter,
            found.Destination?.RootPath, found.IsAvailable, found.IsAvailable ? null : found.Message,
            await db.StoredFiles.CountAsync(f => f.MirrorPath != null, ct),
            await pending.CountAsync(ct), await pending.SumAsync(f => (long?)f.SizeBytes, ct) ?? 0,
            config.CompletedAt, found.IsAvailable && MainDriveIsGone, state.Run);
    }

    /// <summary>Chooses the drive for the second copy.</summary>
    public Task<MirrorDto> SetAsync(SetDestinationRequest request, CancellationToken ct) => ExclusiveAsync(async () =>
    {
        var primary = await db.StorageDestinations.Include(d => d.Volume).FirstOrDefaultAsync(d => d.IsPrimary, ct)
                      ?? throw MiraException.Validation("Choose the main backup drive first.");
        var folder = storage.PrepareFolder(request);
        if (string.Equals(folder.Volume.Identifier, primary.Volume.VolumeIdentifier, StringComparison.OrdinalIgnoreCase) ||
            (folder.Volume.SerialNumber is { Length: > 0 } serial && serial == primary.Volume.SerialNumber))
        {
            throw MiraException.Validation("The second copy must be on a different drive than the backups.");
        }

        var marker = StorageLocator.ReadMarker(folder.Root);
        var known = marker is null ? null : await FindAsync(marker.Value, ct);
        if (known is not null && await db.StoredFiles.AnyAsync(f => f.StorageDestinationId == known.Id, ct))
        {
            throw MiraException.Validation("This folder already holds backups that are only stored there. Choose another folder.");
        }

        if (known is null && Directory.Exists(Path.Combine(folder.Root, "Library")))
        {
            throw MiraException.Validation("This folder already contains a library that MIRA doesn't know. Choose another folder.");
        }

        var now = Now;
        var current = await MirrorConfig.LoadAsync(db, ct);
        var id = known?.Id ?? Guid.NewGuid();
        if (current?.DestinationId != id)
        {
            await ForgetCopiesAsync(ct);
            if (known is null)
            {
                db.StorageDestinations.Add(known = new StorageDestination { Id = id, RelativeRoot = folder.Relative, CreatedAt = now });
            }

            current = new MirrorConfig(id, now, null);
        }

        known!.Volume = await storage.TrackVolumeAsync(folder.Volume, now, ct);
        known.StorageVolumeId = known.Volume.Id;
        known.RelativeRoot = folder.Relative;
        StorageLocator.WriteMarker(folder.Root, id, now);
        await db.SaveChangesAsync(ct);
        await MirrorConfig.SaveAsync(db, current, now, ct);
        logger.LogInformation("Second copy set to {Root}", folder.Root);
        return await GetAsync(ct);
    });

    /// <summary>Stops keeping the second copy. The files already copied stay on that drive.</summary>
    public Task<MirrorDto> RemoveAsync(CancellationToken ct) => ExclusiveAsync(async () =>
    {
        await MirrorConfig.SaveAsync(db, null, Now, ct);
        await ForgetCopiesAsync(ct);
        return MirrorDto.None(state.Run);
    });

    /// <summary>Brings the second copy up to date and re-reads its oldest copies. False if it is already running or not set up.</summary>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        if (await MirrorConfig.LoadAsync(db, ct) is not { } config)
        {
            return false;
        }

        return await RunExclusiveAsync(async token =>
        {
            var id = config.DestinationId;
            var mirror = await storage.RequireDestinationAsync(id, token);
            RemoveLeftovers(mirror);
            await DeletePurgedAsync(mirror, token);

            var taken = (await db.StoredFiles.Where(f => f.MirrorPath != null).Select(f => f.MirrorPath!).ToListAsync(token))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stale = Now - VerifyInterval;
            var due = await db.StoredFiles.Where(IsPending).OrderBy(f => f.CreatedAt).Select(f => f.Id).ToListAsync(token);
            var recheck = await db.StoredFiles.Where(f => f.MirrorPath != null && f.MirroredAt < stale)
                .OrderBy(f => f.MirroredAt).Select(f => new { f.Id, f.SizeBytes }).ToListAsync(token);
            long verify = 0;
            due.AddRange(recheck.TakeWhile(f => (verify += f.SizeBytes) - f.SizeBytes < VerifyBytesPerRun).Select(f => f.Id));

            var failed = 0;
            state.Report(0, due.Count);
            for (var i = 0; i < due.Count; i++)
            {
                mirror = await storage.RequireDestinationAsync(id, token); // still there, still the same drive?
                try
                {
                    failed += await CopyAsync(due[i], mirror, taken, token) ? 0 : 1;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await storage.RequireDestinationAsync(id, token);
                    logger.LogWarning("Could not copy file {FileId} to the second drive: {Message}", due[i], ex.Message);
                    failed++;
                }

                state.Report(i + 1, due.Count);
            }

            if (failed == 0)
            {
                await MirrorConfig.SaveAsync(db, config with { CompletedAt = Now }, Now, token);
            }

            await SaveDatabaseAsync(mirror, force: due.Count > 0, token);
            return failed == 0 ? null : $"Not copied, will be tried again: {failed}.";
        }, ct);
    }

    /// <summary>Replaces damaged and missing files with their second copy. The damaged ones are kept in .mira\damaged.</summary>
    public Task<bool> RepairAsync(CancellationToken ct) => RunExclusiveAsync(async token =>
    {
        var config = await MirrorConfig.LoadAsync(db, token) ?? throw MiraException.Validation("There is no second copy to repair from.");
        var broken = await db.StoredFiles.Where(f => f.Health == FileHealth.Damaged || f.Health == FileHealth.Missing)
            .Select(f => new { f.Id, HasCopy = f.MirrorPath != null }).ToListAsync(token);
        var repairable = broken.Where(f => f.HasCopy).ToList();
        var repaired = 0;
        state.Report(0, repairable.Count);
        for (var i = 0; i < repairable.Count; i++)
        {
            var mirror = await storage.RequireDestinationAsync(config.DestinationId, token);
            try
            {
                repaired += await RepairOneAsync(repairable[i].Id, mirror, token) ? 1 : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not repair file {FileId}: {Message}", repairable[i].Id, ex.Message);
            }

            state.Report(i + 1, repairable.Count);
        }

        var left = broken.Count - repaired;
        return $"Repaired: {repaired}." + (left > 0 ? $" Could not be repaired, because there is no good copy: {left}." : string.Empty);
    }, ct);

    /// <summary>Makes the second drive the main one after the main drive was lost. No file is moved.</summary>
    public Task<TakeOverDto> TakeOverAsync(CancellationToken ct) => ExclusiveAsync(async () =>
    {
        var config = await MirrorConfig.LoadAsync(db, ct) ?? throw MiraException.Validation("There is no second copy.");
        await storage.RefreshStatusAsync(ct);
        if (!MainDriveIsGone)
        {
            throw MiraException.Validation("The main drive is connected, so there is nothing to replace.");
        }

        var mirror = await storage.RequireDestinationAsync(config.DestinationId, ct);
        if (!StorageLocator.ProbeWritable(mirror.StagingPath))
        {
            throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The second drive is read-only.");
        }

        await DeletePurgedAsync(mirror, ct);
        using var _ = await locks.AcquireFinalizeAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        // Not checked: the health check reads them all again at their new place.
        var moved = await db.StoredFiles.Where(f => f.MirrorPath != null).ExecuteUpdateAsync(s => s
            .SetProperty(f => f.StorageDestinationId, mirror.DestinationId)
            .SetProperty(f => f.RelativePath, f => f.MirrorPath!)
            .SetProperty(f => f.Health, FileHealth.Unknown).SetProperty(f => f.VerifiedAt, (DateTime?)null)
            .SetProperty(f => f.MirrorPath, (string?)null).SetProperty(f => f.MirroredAt, (DateTime?)null), CancellationToken.None);
        await db.StorageDestinations.ExecuteUpdateAsync(s => s.SetProperty(d => d.IsPrimary, d => d.Id == mirror.DestinationId), CancellationToken.None);
        await MirrorConfig.SaveAsync(db, null, Now, CancellationToken.None);
        await db.MirrorDeletions.ExecuteDeleteAsync(CancellationToken.None);
        var left = await db.StoredFiles.CountAsync(f => f.StorageDestinationId != mirror.DestinationId, CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);

        logger.LogWarning("The second drive took over: {Moved} file(s), {Left} left on the old drive", moved, left);
        db.ForgetTracked();
        storageState.LastWriteProbeAt = DateTime.MinValue;
        await storage.RefreshStatusAsync(CancellationToken.None);
        return new TakeOverDto(moved, left);
    });

    /// <summary>
    /// Keeps the last days of the database (names, albums, phones) in .mira\database on the main drive. The second drive gets
    /// its copy in <see cref="RunAsync"/>. Without it, the files would survive a broken PC but not their albums and dates.
    /// </summary>
    public async Task SaveDatabaseToMainDriveAsync(CancellationToken ct)
    {
        try
        {
            await SaveDatabaseAsync(await storage.RequirePrimaryForWriteAsync(ct), force: false, ct);
        }
        catch (MiraException)
        {
            // No drive now; tried again later.
        }
    }

    private static readonly System.Linq.Expressions.Expression<Func<StoredFile, bool>> IsPending =
        f => f.MirrorPath == null && f.Health != FileHealth.Damaged && f.Health != FileHealth.Missing;

    private bool MainDriveIsGone =>
        storageState.Current is { IsAvailable: false, Availability: not StorageAvailability.NotConfigured } current && current.CheckedAt != DateTime.MinValue;

    private Task<StorageDestination?> FindAsync(Guid id, CancellationToken ct) =>
        db.StorageDestinations.Include(d => d.Volume).FirstOrDefaultAsync(d => d.Id == id, ct);

    /// <summary>False: not copied, and worth another try. A damaged original is marked and doesn't count as a failure.</summary>
    private async Task<bool> CopyAsync(Guid fileId, ResolvedDestination mirror, HashSet<string> taken, CancellationToken ct)
    {
        if (await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct) is not { } file)
        {
            return true; // deleted for good since the list was made
        }

        var own = file.MirrorPath;
        if (own is not null)
        {
            if (await MatchesAsync(mirror.GetLibraryFile(own), file, ct))
            {
                await RecordAsync(file, own, ct);
                return true;
            }

            logger.LogWarning("The second copy of {Path} is damaged or missing and is made again", file.RelativePath);
            await db.StoredFiles.Where(f => f.Id == fileId)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.MirrorPath, (string?)null).SetProperty(f => f.MirroredAt, (DateTime?)null), ct);
        }

        var path = own;
        for (var n = 1; path is null; n++)
        {
            var slash = file.RelativePath.LastIndexOf('/') + 1;
            var candidate = file.RelativePath[..slash] + FileNames.WithCollisionSuffix(file.RelativePath[slash..], n);
            if (taken.Contains(candidate))
            {
                continue;
            }

            var existing = mirror.GetLibraryFile(candidate);
            if (!File.Exists(existing))
            {
                path = candidate;
            }
            else if (await MatchesAsync(existing, file, ct)) // from an earlier second copy on this drive
            {
                taken.Add(candidate);
                await RecordAsync(file, candidate, ct);
                return true;
            }
        }

        ResolvedDestination source;
        try
        {
            source = await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
        }
        catch (MiraException)
        {
            return false;
        }

        RequireSpace(mirror, file.SizeBytes, "The second drive is full. Free some space on it or choose a larger one.");
        var original = source.GetLibraryFile(file.RelativePath);
        var temp = Path.Combine(mirror.StagingPath, $"{fileId:N}.copy");
        try
        {
            if (!File.Exists(original) || !await CopyVerifiedAsync(original, temp, file, ct))
            {
                await storage.RequireDestinationAsync(file.StorageDestinationId, ct); // throws if the drive just went away
                await SetHealthAsync(fileId, File.Exists(original) ? FileHealth.Damaged : FileHealth.Missing);
                logger.LogWarning("{Path} is damaged or missing, so it was not copied to the second drive", file.RelativePath);
                return true;
            }

            var target = mirror.GetLibraryFile(path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(temp, target, overwrite: own is not null); // own: only ever replaces MIRA's own bad copy
            taken.Add(path);
            await SetHealthAsync(fileId, FileHealth.Healthy); // it was just read completely
            await RecordAsync(file, path, CancellationToken.None);
            return true;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Under the finalize lock, like permanent deletion: either the deletion sees the copy, or the copy is queued for removal here.</summary>
    private async Task RecordAsync(StoredFile file, string path, CancellationToken ct)
    {
        using var _ = await locks.AcquireFinalizeAsync(ct);
        var now = Now;
        var updated = await db.StoredFiles.Where(f => f.Id == file.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.MirrorPath, path).SetProperty(f => f.MirroredAt, now), CancellationToken.None);
        if (updated == 0)
        {
            db.MirrorDeletions.Add(new MirrorDeletion { Path = path });
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<bool> RepairOneAsync(Guid fileId, ResolvedDestination mirror, CancellationToken ct)
    {
        if (await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.MirrorPath != null, ct) is not { } file)
        {
            return false;
        }

        var main = await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
        var target = main.GetLibraryFile(file.RelativePath);
        if (await MatchesAsync(target, file, ct))
        {
            await SetHealthAsync(fileId, FileHealth.Healthy);
            return true;
        }

        var copy = mirror.GetLibraryFile(file.MirrorPath!);
        RequireSpace(main, file.SizeBytes, "The main drive has no space left for the repair.");
        var temp = Path.Combine(main.StagingPath, $"{fileId:N}.repair");
        try
        {
            if (!File.Exists(copy) || !await CopyVerifiedAsync(copy, temp, file, ct))
            {
                return false;
            }

            using var _ = await locks.AcquireFinalizeAsync(ct);
            if (!await db.StoredFiles.AnyAsync(f => f.Id == fileId, CancellationToken.None))
            {
                return false;
            }

            if (File.Exists(target))
            {
                // Perhaps it isn't damaged but was edited outside MIRA, so it isn't thrown away.
                var aside = Path.Combine(main.RootPath, ".mira", "damaged", $"{Now:yyyyMMdd-HHmmss}-{fileId.ToString("N")[..8]}{Path.GetExtension(target)}");
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                File.Move(target, aside);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(temp, target);
            foreach (var size in Enum.GetValues<ThumbnailSize>())
            {
                if (main.GetThumbnailFile(fileId, size.ToString()) is { } thumbnail)
                {
                    TryDelete(thumbnail);
                }
            }

            await SetHealthAsync(fileId, FileHealth.Healthy);
            logger.LogInformation("Repaired {Path} from the second copy", file.RelativePath);
            return true;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private async Task DeletePurgedAsync(ResolvedDestination mirror, CancellationToken ct)
    {
        foreach (var gone in await db.MirrorDeletions.AsNoTracking().ToListAsync(ct))
        {
            if (!await db.StoredFiles.AnyAsync(f => f.MirrorPath == gone.Path, ct))
            {
                try
                {
                    File.Delete(mirror.GetLibraryFile(gone.Path));
                }
                catch (DirectoryNotFoundException)
                {
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not delete {Path} on the second drive yet: {Message}", gone.Path, ex.Message);
                    continue;
                }
            }

            await db.MirrorDeletions.Where(d => d.Id == gone.Id).ExecuteDeleteAsync(ct);
        }
    }

    private async Task SaveDatabaseAsync(ResolvedDestination destination, bool force, CancellationToken ct)
    {
        try
        {
            if (!await db.StoredFiles.AnyAsync(ct))
            {
                return; // nothing worth restoring
            }

            // The name says which installation saved it, so that a new MIRA on this drive never replaces or removes the
            // copies of the one before it.
            var folder = Path.Combine(destination.RootPath, ".mira", "database");
            var owner = (await GetDatabaseIdAsync(ct)).ToString("N")[..8];
            var file = Path.Combine(folder, $"mira-{Now:yyyyMMdd}-{owner}.db");
            if (StorageLocator.HasLink(destination.RootPath, file))
            {
                throw new IOException($"'{file}' is a link.");
            }

            if (File.Exists(file) && !force)
            {
                return;
            }

            Directory.CreateDirectory(folder);
            var temp = file + ".tmp";
            File.Delete(temp);
            await db.CopyDatabaseAsync(temp, ct);
            File.Move(temp, file, overwrite: true);
            foreach (var old in Directory.GetFiles(folder, $"mira-????????-{owner}.db").OrderDescending(StringComparer.OrdinalIgnoreCase).Skip(DatabaseCopies))
            {
                TryDelete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            logger.LogWarning("Could not save a copy of the database to {Root}: {Message}", destination.RootPath, ex.Message);
        }
    }

    private async Task<Guid> GetDatabaseIdAsync(CancellationToken ct)
    {
        const string key = "database.id";
        if (await db.ServerSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) is { } value)
        {
            return Guid.Parse(value);
        }

        var id = Guid.NewGuid();
        db.ServerSettings.Add(new ServerSetting { Key = key, Value = id.ToString(), UpdatedAt = Now });
        await db.SaveChangesAsync(ct);
        return id;
    }

    private async Task ForgetCopiesAsync(CancellationToken ct)
    {
        await db.StoredFiles.Where(f => f.MirrorPath != null)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.MirrorPath, (string?)null).SetProperty(f => f.MirroredAt, (DateTime?)null), ct);
        await db.MirrorDeletions.ExecuteDeleteAsync(ct);
    }

    private async Task SetHealthAsync(Guid fileId, FileHealth health)
    {
        var now = Now;
        await db.StoredFiles.Where(f => f.Id == fileId)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Health, health).SetProperty(f => f.VerifiedAt, now), CancellationToken.None);
    }

    private void RequireSpace(ResolvedDestination destination, long bytes, string message)
    {
        if (destination.Volume.FreeBytes < bytes + options.Value.FreeSpaceReserveBytes)
        {
            throw new MiraException(MiraErrorKind.InsufficientStorage, ErrorCodes.StorageFull, message);
        }
    }

    private static async Task<bool> MatchesAsync(string path, StoredFile file, CancellationToken ct)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == file.SizeBytes && Crypto.HexEquals(await Crypto.HashFileAsync(path, ct), file.Sha256);
    }

    /// <summary>Copies through a temporary file. True if exactly the content from the upload was read and written.</summary>
    private static async Task<bool> CopyVerifiedAsync(string source, string temp, StoredFile file, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        File.Delete(temp); // and never write into what is there: it could be a link to another file
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        await using (var input = new FileStream(source, new FileStreamOptions
                     {
                         Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read | FileShare.Delete, BufferSize = 0,
                         Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                     }))
        await using (var output = new FileStream(temp, new FileStreamOptions
                     {
                         Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.Asynchronous,
                     }))
        {
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                size += read;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            output.Flush(flushToDisk: true);
        }

        File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
        return size == file.SizeBytes && Crypto.HexEquals(Convert.ToHexStringLower(hash.GetHashAndReset()), file.Sha256);
    }

    private static void RemoveLeftovers(ResolvedDestination mirror)
    {
        if (Directory.Exists(mirror.StagingPath))
        {
            foreach (var path in Directory.GetFiles(mirror.StagingPath, "*.copy"))
            {
                TryDelete(path);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temporary or generated file; replaced or removed next time.
        }
    }

    /// <summary>For settings changes: must not overlap with copying.</summary>
    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> action)
    {
        if (state.TryBegin(Now, CancellationToken.None) is null)
        {
            throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.ValidationFailed, "MIRA is copying files to the second drive. Stop it first, then try again.");
        }

        try
        {
            return await action();
        }
        finally
        {
            state.End(Now, null);
        }
    }

    private async Task<bool> RunExclusiveAsync(Func<CancellationToken, Task<string?>> action, CancellationToken ct)
    {
        if (state.TryBegin(Now, ct) is not { } cancel)
        {
            return false;
        }

        string? message = null;
        try
        {
            message = await action(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            message = "Stopped. It continues where it left off next time.";
        }
        catch (MiraException ex)
        {
            message = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Working on the second copy failed");
            message = "It ended because of an unexpected error. See the log.";
        }
        finally
        {
            state.End(Now, message);
        }

        return true;
    }
}
