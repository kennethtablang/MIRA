using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Devices;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public sealed record ImportGroup(int Files, long Bytes);

/// <param name="Folder">The folder the owner picked, or null.</param>
/// <param name="Already">Files the phone's library or trash already had.</param>
/// <param name="Failed">Names of the first files that could not be added.</param>
public sealed record ImportDto(string? Folder, ImportGroup Media, ImportGroup All, int Added, int Already, int FailedCount, IReadOnlyList<string> Failed, RunStatus Run);

public sealed record ImportRequest(Guid DeviceId, bool MediaOnly, string? Album);

/// <summary>The picked folder and the one import that may run at a time.</summary>
public sealed class ImportState : RunState
{
    private const int MaxNames = 20;
    private readonly Lock _gate = new();
    private readonly List<string> _failed = [];
    private (string? Folder, ImportGroup Media, ImportGroup All) _picked = (null, new(0, 0), new(0, 0));
    private int _added;
    private int _already;
    private int _failedCount;

    public string? Folder
    {
        get
        {
            lock (_gate)
            {
                return _picked.Folder;
            }
        }
    }

    public ImportDto Snapshot()
    {
        lock (_gate)
        {
            return new ImportDto(_picked.Folder, _picked.Media, _picked.All, _added, _already, _failedCount, _failed.ToList(), Run);
        }
    }

    internal void Pick(string? folder, ImportGroup media, ImportGroup all)
    {
        lock (_gate)
        {
            _picked = (folder, media, all);
        }
    }

    internal void ClearResults()
    {
        lock (_gate)
        {
            (_added, _already, _failedCount) = (0, 0, 0);
            _failed.Clear();
        }
    }

    internal void Count(bool added)
    {
        lock (_gate)
        {
            _ = added ? _added++ : _already++;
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

/// <summary>
/// Adds files from a folder on the PC to a phone's library. They take the same way as uploads, so they are verified, stored
/// once and safe against a crash. The originals are only read.
/// </summary>
public sealed class ImportService(
    IMiraDbContext db, UploadService uploads, IMediaDates dates, ImportState state, IOptions<UploadOptions> options, TimeProvider clock, ILogger<ImportService> logger)
{
    private static readonly EnumerationOptions Visible = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Counts what is in the folder, so the owner can decide.</summary>
    public ImportDto Pick(string folder, CancellationToken ct)
    {
        if (state.Run.Running)
        {
            throw Busy();
        }

        for (var parent = new DirectoryInfo(folder); parent is not null; parent = parent.Parent)
        {
            if (IsLibrary(parent.FullName))
            {
                throw MiraException.Validation("This folder belongs to MIRA's own storage. Its files are already backed up.");
            }
        }

        int media = 0, all = 0;
        long mediaBytes = 0, allBytes = 0;
        foreach (var file in Files(folder))
        {
            ct.ThrowIfCancellationRequested();
            all++;
            allBytes += file.Length;
            if (IsMedia(file.Name))
            {
                media++;
                mediaBytes += file.Length;
            }
        }

        state.ClearResults();
        state.Pick(folder, new ImportGroup(media, mediaBytes), new ImportGroup(all, allBytes));
        return state.Snapshot();
    }

    public void Forget()
    {
        if (!state.Run.Running)
        {
            state.Pick(null, new ImportGroup(0, 0), new ImportGroup(0, 0));
        }
    }

    /// <summary>Checks the request and claims the import. The returned work must be run.</summary>
    public async Task<Func<Task>> PrepareAsync(ImportRequest request, CancellationToken ct, CancellationToken stopping)
    {
        var folder = state.Folder ?? throw MiraException.Validation("Choose a folder first.");
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == request.DeviceId && d.Status == DeviceStatus.Active, ct)
                     ?? throw MiraException.NotFound(ErrorCodes.DeviceNotFound, "Choose a paired phone.");
        var album = request.Album?.Trim();
        if (album is { Length: > 100 })
        {
            throw MiraException.Validation("An album name can have at most 100 characters.");
        }

        var cancel = state.TryBegin(Now, stopping) ?? throw Busy();
        state.ClearResults();
        return () => RunAsync(folder, new DeviceIdentity(device.Id, device.Name), request.MediaOnly, string.IsNullOrEmpty(album) ? null : album, cancel.Token);
    }

    private async Task RunAsync(string folder, DeviceIdentity device, bool mediaOnly, string? albumName, CancellationToken ct)
    {
        string? message = null;
        try
        {
            var files = Files(folder).Where(f => !mediaOnly || IsMedia(f.Name)).Select(f => f.FullName).ToList();
            Guid? album = null;
            state.Report(0, files.Count);
            for (var i = 0; i < files.Count; i++)
            {
                try
                {
                    var (backupId, added) = await ImportAsync(device, files[i], ct);
                    if (albumName is not null && backupId is { } id)
                    {
                        album ??= await GetAlbumAsync(device.DeviceId, albumName, ct);
                        await AddToAlbumAsync(album.Value, id, ct);
                    }

                    state.Count(added);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
                                           ex is MiraException { Kind: not (MiraErrorKind.Unavailable or MiraErrorKind.InsufficientStorage) })
                {
                    ct.ThrowIfCancellationRequested(); // stopped in the middle of this file: nothing is wrong with it
                    if (!Directory.Exists(folder))
                    {
                        throw FolderGone();
                    }

                    logger.LogWarning("Could not import {Path}: {Message}", files[i], ex.Message);
                    state.Fail(Path.GetFileName(files[i]));
                }

                db.ForgetTracked();
                state.Report(i + 1, files.Count);
            }
        }
        catch (OperationCanceledException)
        {
            message = "Stopped. Files added so far stay in the library. Start it again to add the rest.";
        }
        catch (MiraException ex)
        {
            message = $"{ex.Message} Files added so far stay in the library. Start it again to add the rest.";
        }
        catch (DirectoryNotFoundException)
        {
            message = FolderGone().Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Import failed");
            message = "It ended because of an unexpected error. See the log.";
        }
        finally
        {
            state.End(Now, message);
        }
    }

    /// <summary>The backup, or null if it is in the trash: importing doesn't bring back what was thrown away.</summary>
    private async Task<(Guid? BackupId, bool Added)> ImportAsync(DeviceIdentity device, string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        var size = info.Length;
        var sha = await Crypto.HashFileAsync(path, ct);
        var known = await db.DeviceBackups.AsNoTracking()
            .Where(b => b.DeviceId == device.DeviceId && b.StoredFile.Sha256 == sha && b.StoredFile.SizeBytes == size &&
                        b.StoredFile.Health != FileHealth.Damaged && b.StoredFile.Health != FileHealth.Missing)
            .OrderBy(b => b.DeletedAt != null).Select(b => new { b.Id, b.DeletedAt }).FirstOrDefaultAsync(ct);
        if (known is not null)
        {
            return (known.DeletedAt is null ? known.Id : null, false);
        }

        // Copying a file changes its creation date but keeps the modified one, so that is the next best guess.
        var modified = info.LastWriteTimeUtc;
        var taken = await dates.GetTakenAsync(path, ct) is { } date && date.Year >= 1980 && date <= Now.AddDays(1) ? date : modified;
        var request = new CreateUploadRequest(info.Name, size, sha, null, new DateTimeOffset(taken, TimeSpan.Zero), new DateTimeOffset(modified, TimeSpan.Zero), null);
        var session = await CreateAsync(device, request, ct);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[(int)Math.Min(session.ChunkSize, Math.Max(size, 1))];
            for (var i = 0; i < session.TotalChunks; i++)
            {
                var length = await file.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
                await uploads.ReceiveChunkAsync(device, session.UploadId, i, new MemoryStream(buffer, 0, length), length, null, ct);
            }

            return ((await uploads.CompleteAsync(device, session.UploadId, ct)).BackupId, true);
        }
        catch
        {
            try
            {
                await uploads.CancelAsync(device, session.UploadId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is MiraException or IOException)
            {
                logger.LogDebug("Import session {UploadId} is cleaned up later: {Message}", session.UploadId, ex.Message);
            }

            throw;
        }
    }

    /// <summary>The phone may be using all its upload slots at the moment; then this waits its turn.</summary>
    private async Task<UploadSessionDto> CreateAsync(DeviceIdentity device, CreateUploadRequest request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await uploads.CreateAsync(device, request, ct);
            }
            catch (MiraException ex) when (ex.Code == ErrorCodes.TooManyActiveUploads && attempt < 30)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    private async Task<Guid> GetAlbumAsync(Guid deviceId, string name, CancellationToken ct)
    {
        var existing = (await db.Albums.AsNoTracking().Where(a => a.DeviceId == deviceId).Select(a => new { a.Id, a.Name }).ToListAsync(ct))
            .FirstOrDefault(a => a.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existing is not null)
        {
            return existing.Id;
        }

        var album = new Album { Id = Guid.NewGuid(), DeviceId = deviceId, Name = name, CreatedAt = Now };
        db.Albums.Add(album);
        await db.SaveChangesAsync(ct);
        return album.Id;
    }

    private async Task AddToAlbumAsync(Guid albumId, Guid backupId, CancellationToken ct)
    {
        if (await db.Albums.AnyAsync(a => a.Id == albumId, ct) && !await db.AlbumItems.AnyAsync(i => i.AlbumId == albumId && i.BackupId == backupId, ct))
        {
            db.AlbumItems.Add(new AlbumItem { AlbumId = albumId, BackupId = backupId, AddedAt = Now });
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>All visible files below the folder, without links and without MIRA's own library.</summary>
    private IEnumerable<FileInfo> Files(string folder)
    {
        var open = new Stack<DirectoryInfo>([new DirectoryInfo(folder)]);
        while (open.TryPop(out var current))
        {
            foreach (var entry in current.EnumerateFileSystemInfos("*", Visible))
            {
                if (entry is DirectoryInfo child)
                {
                    if (!IsLibrary(child.FullName))
                    {
                        open.Push(child);
                    }
                }
                else if (entry is FileInfo file && file.Length <= options.Value.MaxFileSizeBytes)
                {
                    yield return file;
                }
            }
        }
    }

    private static bool IsLibrary(string folder) => File.Exists(Path.Combine(folder, ResolvedDestination.MarkerFileName));

    private static bool IsMedia(string name) => FileNames.CategoryFor(FileNames.ResolveMimeType(name, null)) is FileCategory.Photo or FileCategory.Video;

    private static MiraException FolderGone() => new(MiraErrorKind.Unavailable, ErrorCodes.FileNotFound, "The folder can't be read any more. Is its drive still connected?");

    private static MiraException Busy() => new(MiraErrorKind.Conflict, ErrorCodes.ValidationFailed, "Files are being added already. Wait until that is done, or stop it.");
}
