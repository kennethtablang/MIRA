using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Domain.Entities;

namespace Mira.Application.Library;

/// <param name="ByMonth">Sorts the copies into folders such as 2015\2015-03.</param>
public sealed record ExportRequest(IReadOnlyList<Guid>? BackupIds, bool ByMonth = false);

/// <param name="Already">Files that were in the folder already, for example from an earlier copy.</param>
/// <param name="Failed">Names of the first files that could not be copied.</param>
public sealed record ExportDto(string? Folder, int Copied, int Already, int FailedCount, IReadOnlyList<string> Failed, RunStatus Run);

/// <summary>Progress and result of the one copy that may run at a time.</summary>
public sealed class ExportState : RunState
{
    private const int MaxNames = 20;
    private readonly Lock _gate = new();
    private readonly List<string> _failed = [];
    private string? _folder;
    private int _copied;
    private int _already;
    private int _failedCount;

    public ExportDto Snapshot()
    {
        lock (_gate)
        {
            return new ExportDto(_folder, _copied, _already, _failedCount, _failed.ToList(), Run);
        }
    }

    /// <summary>Starts over for this folder. With null, the last result is no longer shown.</summary>
    internal void Reset(string? folder)
    {
        lock (_gate)
        {
            (_folder, _copied, _already, _failedCount) = (folder, 0, 0, 0);
            _failed.Clear();
        }
    }

    internal void Count(bool copied)
    {
        lock (_gate)
        {
            _ = copied ? _copied++ : _already++;
        }
    }

    internal void Fail(string name)
    {
        lock (_gate)
        {
            _failedCount++;
            if (_failed.Count < MaxNames)
            {
                _failed.Add(name);
            }
        }
    }
}

/// <summary>Copies backed-up files to a folder the owner chose. Never hands out the originals to edit.</summary>
public sealed class ExportService(IMiraDbContext db, StorageService storage, ExportState state, TimeProvider clock, ILogger<ExportService> logger)
{
    private const int BatchSize = 200;
    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public void Forget()
    {
        if (!state.Run.Running)
        {
            state.Reset(null);
        }
    }

    /// <summary>Checked before the owner is asked for a folder.</summary>
    public void Check(ExportRequest request)
    {
        if (request.BackupIds is not { Count: > 0 })
        {
            throw MiraException.Validation("Choose at least one file.");
        }

        if (state.Run.Running)
        {
            throw Busy();
        }
    }

    /// <summary>Claims the copy. The returned work must be run.</summary>
    public Func<Task> Prepare(ExportRequest request, string folder, CancellationToken stopping)
    {
        var ids = request.BackupIds!.Distinct().ToList();
        var cancel = state.TryBegin(Now, stopping) ?? throw Busy();
        state.Reset(folder);
        state.Report(0, ids.Count);
        return () => RunAsync(ids, folder, request.ByMonth, cancel.Token);
    }

    /// <summary>Copies the originals, never overwriting anything. One bad file doesn't stop the rest.</summary>
    private async Task RunAsync(List<Guid> ids, string folder, bool byMonth, CancellationToken ct)
    {
        string? message = null;
        try
        {
            var done = 0;
            foreach (var batch in ids.Chunk(BatchSize))
            {
                var items = await db.DeviceBackups.AsNoTracking().Include(b => b.StoredFile).Where(b => batch.Contains(b.Id)).ToDictionaryAsync(b => b.Id, ct);
                // Looking for the drive takes longer than copying a photo, so once per batch. After an error it is checked again.
                var drives = new Dictionary<Guid, ResolvedDestination>();
                foreach (var drive in items.Values.Select(b => b.StoredFile.StorageDestinationId).Distinct())
                {
                    drives[drive] = await storage.RequireDestinationAsync(drive, ct);
                }

                foreach (var id in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (items.TryGetValue(id, out var item)) // otherwise deleted in the meantime
                    {
                        await CopyOneAsync(item, drives[item.StoredFile.StorageDestinationId], folder, byMonth, ct);
                    }

                    state.Report(++done, ids.Count);
                }
            }
        }
        catch (OperationCanceledException)
        {
            message = "Stopped. Copy the same files to this folder again to continue: those already there are skipped.";
        }
        catch (MiraException ex)
        {
            message = $"{ex.Message} Copy the same files to this folder again to continue: those already there are skipped.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Copying to a folder failed");
            message = "It ended because of an unexpected error. See the log.";
        }
        finally
        {
            state.End(Now, message);
        }
    }

    private async Task CopyOneAsync(DeviceBackup item, ResolvedDestination source, string root, bool byMonth, CancellationToken ct)
    {
        var name = Path.GetFileName(item.OriginalName);
        try
        {
            var folder = root;
            if (byMonth)
            {
                var taken = TimeZoneInfo.ConvertTimeFromUtc(item.OriginalCreatedAt ?? item.UploadedAt, clock.LocalTimeZone);
                folder = Path.Combine(root, taken.ToString("yyyy", CultureInfo.InvariantCulture), taken.ToString("yyyy-MM", CultureInfo.InvariantCulture));
                RequireFolder(root); // so that it isn't made again on a drive that was just removed
                Directory.CreateDirectory(folder);
            }

            var target = await CopyFileAsync(source.GetLibraryFile(item.StoredFile.RelativePath), folder, name, item.StoredFile, ct);
            if (target is not null)
            {
                UntrustedMark.TryAdd(target); // not possible on FAT/exFAT drives; the copy is still what the owner asked for
                if ((item.OriginalModifiedAt ?? item.OriginalCreatedAt) is { } date)
                {
                    TrySetDate(target, date);
                }
            }

            state.Count(copied: target is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
                                   ex is MiraException { Kind: not (MiraErrorKind.Unavailable or MiraErrorKind.InsufficientStorage) })
        {
            ct.ThrowIfCancellationRequested();
            RequireFolder(root);
            if (ex.HResult is ErrorDiskFull or ErrorHandleDiskFull && !HasRoom(root, item.StoredFile.SizeBytes))
            {
                throw new MiraException(MiraErrorKind.InsufficientStorage, ErrorCodes.StorageFull, "The drive you are copying to is full.");
            }

            await storage.RequireDestinationAsync(item.StoredFile.StorageDestinationId, ct); // throws if the backup drive just went away
            logger.LogWarning("Could not export {Name}: {Message}", name, ex.Message);
            state.Fail(name);
        }
    }

    /// <summary>The new file, or null if the same one is there already.</summary>
    private static async Task<string?> CopyFileAsync(string source, string folder, string name, StoredFile file, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, FileNames.WithCollisionSuffix(name, n));
            FileStream output;
            try
            {
                output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
            }
            catch (IOException) when (File.Exists(target) && n < 10_000)
            {
                if (await IsSameAsync(target, file, ct))
                {
                    return null;
                }

                continue;
            }

            try
            {
                await using (output)
                {
                    await input.CopyToAsync(output, 1024 * 1024, ct);
                }

                return target;
            }
            catch
            {
                TryDelete(target); // never leave half a photo that looks like a whole one
                throw;
            }
        }
    }

    private static async Task<bool> IsSameAsync(string path, StoredFile file, CancellationToken ct)
    {
        try
        {
            return new FileInfo(path).Length == file.SizeBytes && Crypto.HexEquals(await Crypto.HashFileAsync(path, ct), file.Sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void RequireFolder(string root)
    {
        if (!Directory.Exists(root))
        {
            throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The folder can't be reached any more. Is its drive still connected?");
        }
    }

    /// <summary>A "disk full" error can also mean that one file is too large for the drive's format, such as 4 GB on FAT32.</summary>
    private static bool HasRoom(string folder, long size)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace > size;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false; // a network folder
        }
    }

    private static void TrySetDate(string path, DateTime date)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, date);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // Older than the drive's format can store; the copy itself is fine.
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
        }
    }

    private static MiraException Busy() => new(MiraErrorKind.Conflict, ErrorCodes.ValidationFailed, "Files are being copied already. Wait until that is done, or stop it.");
}
