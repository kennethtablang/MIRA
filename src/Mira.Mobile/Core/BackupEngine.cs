using System.Buffers;
using System.Net;
using System.Security.Cryptography;

namespace Mira.Mobile.Core;

public enum RunPhase
{
    Idle,
    Scanning,
    Connecting,
    Hashing,
    Uploading,
    Verifying,
}

/// <summary>What the engine is doing right now, for the Home and Queue screens.</summary>
public sealed record EngineState(RunPhase Phase, string? CurrentFile, long CurrentBytes, long CurrentSize, string? Notice, bool NoticeIsError)
{
    public static readonly EngineState Idle = new(RunPhase.Idle, null, 0, 0, null, false);
    public bool IsRunning => Phase != RunPhase.Idle;

    /// <summary>1-based position of the current file in this run, and how many files the run started with (0 when unknown).</summary>
    public int FileNumber { get; init; }

    public int FileCount { get; init; }
}

/// <summary>How a run ended, for the completion notification.</summary>
public sealed record RunSummary(RunOutcome Outcome, int Uploaded, int Failed, string? Notice, bool NoticeIsError, bool NeedsRepair);

public enum RunOutcome
{
    /// <summary>Nothing left to upload.</summary>
    Done,

    /// <summary>Stopped by the time budget with work remaining.</summary>
    MoreWork,

    /// <summary>Conditions not met (no Wi-Fi, server offline, storage unavailable...). Pending jobs are kept.</summary>
    Blocked,

    AlreadyRunning,
    Cancelled,
}

/// <summary>
/// The upload pipeline (SRS §3.5): scan → check reachability → hash → create or resume the server session →
/// send only missing chunks → complete. An item becomes Completed only after the server's completion
/// response (FR-UPL-011, BR-005). One file at a time, which keeps memory and battery use bounded.
/// </summary>
public sealed class BackupEngine(AppSettings settings, UploadQueue queue, IMediaSource media, IDeviceConditions conditions)
{
    private const int MaxAttempts = 3;
    private static readonly string[] ServerSideBlockers =
        ["STORAGE_UNAVAILABLE", "STORAGE_NOT_CONFIGURED", "STORAGE_FULL", "RATE_LIMITED", "TOO_MANY_ACTIVE_UPLOADS", "SERVER_INTERNAL_ERROR"];

    private readonly SemaphoreSlim _runLock = new(1, 1);

    /// <summary>The documents scan walks the whole of shared storage, so automatic runs repeat it at most this often.</summary>
    private static readonly TimeSpan DocumentScanInterval = TimeSpan.FromMinutes(15);

    private DateTime _lastDocumentScan = DateTime.MinValue;
    private CancellationTokenSource? _runCts;
    private bool _pauseRequested;
    private int _uploaded, _failed, _fileCount;

    public EngineState State { get; private set; } = EngineState.Idle;

    /// <summary>The message from the last run that stopped early (connection error, permissions...), or null.</summary>
    public string? LastBlocker { get; private set; }

    public bool NeedsRepair { get; private set; }

    public event Action<EngineState>? StateChanged;

    /// <summary>Raised once at the end of every run that actually started (not for AlreadyRunning).</summary>
    public event Action<RunSummary>? RunCompleted;

    /// <summary>Runs one backup pass. Safe to call from the UI and from WorkManager; concurrent calls return AlreadyRunning.</summary>
    public async Task<RunOutcome> RunAsync(bool manual, TimeSpan? budget, CancellationToken ct)
    {
        if (!await _runLock.WaitAsync(0, ct))
        {
            return RunOutcome.AlreadyRunning;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _runCts = cts;
        _pauseRequested = false;
        _uploaded = _failed = _fileCount = 0;
        var deadline = budget is { } b ? DateTime.UtcNow + b : DateTime.MaxValue;
        var outcome = RunOutcome.Cancelled;
        try
        {
            outcome = await RunCoreAsync(manual, deadline, cts.Token);
            return outcome;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return RunOutcome.Cancelled;
        }
        finally
        {
            _runCts = null;
            _fileCount = 0;
            Publish(EngineState.Idle with { Notice = State.Notice, NoticeIsError = State.NoticeIsError });
            _runLock.Release();
            try
            {
                RunCompleted?.Invoke(new RunSummary(outcome, _uploaded, _failed, State.Notice, State.NoticeIsError, NeedsRepair));
            }
            catch (Exception)
            {
                // A listener (e.g. the notification) must never break the backup run.
            }
        }
    }

    /// <summary>FR-UPL-014: pauses everything queued, including the file in flight. Its server session is kept for resuming.</summary>
    public async Task PauseAllAsync()
    {
        _pauseRequested = true;
        await queue.MoveAllAsync(QueueStatus.Pending, QueueStatus.Paused);
        _runCts?.Cancel();
    }

    /// <summary>Stops the current run; the file in flight goes back to Pending.</summary>
    public void CancelRun() => _runCts?.Cancel();

    public Task ResumeAllAsync() => queue.MoveAllAsync(QueueStatus.Paused, QueueStatus.Pending);

    /// <summary>
    /// Discovers new photos, videos and documents and queues them (FR-BKP-004). Returns how many were added.
    /// <paramref name="force"/> also rescans documents when the last documents scan was recent.
    /// </summary>
    public async Task<int> ScanAsync(CancellationToken ct, bool force = false)
    {
        var added = 0;
        if (media.HasMediaAccess && (settings.IncludePhotos || settings.IncludeVideos))
        {
            var found = await Task.Run(() => media.Scan(settings.IncludePhotos, settings.IncludeVideos), ct);
            added += await queue.AddAsync(found, ct);
        }

        if (settings.IncludeDocuments && media.HasDocumentAccess && (force || DateTime.UtcNow - _lastDocumentScan >= DocumentScanInterval))
        {
            var documents = await Task.Run(() => media.ScanDocuments(), ct);
            added += await queue.AddAsync(documents, ct);
            _lastDocumentScan = DateTime.UtcNow;
        }

        return added;
    }

    private async Task<RunOutcome> RunCoreAsync(bool manual, DateTime deadline, CancellationToken ct)
    {
        await queue.RecoverInterruptedAsync(ct);

        if (!manual && !settings.BackupEnabled)
        {
            return Blocked("Automatic backup is off.", isError: false);
        }

        Publish(new EngineState(RunPhase.Scanning, null, 0, 0, "Looking for new files…", false));
        if (!media.HasMediaAccess && (settings.IncludePhotos || settings.IncludeVideos))
        {
            LastBlocker = "MIRA can't see your photos and videos. Allow access in Settings › Backup.";
        }
        else if (settings.IncludeDocuments && !media.HasDocumentAccess)
        {
            LastBlocker = "MIRA can't see your documents. Allow \"All files access\" in Settings › Backup.";
        }

        await ScanAsync(ct, force: manual);

        if (settings.Connection is not { } connection || await settings.GetTokenAsync() is not { } token)
        {
            return Blocked("This phone isn't paired with a MIRA server yet.", isError: true);
        }

        if (!conditions.IsOnline)
        {
            return Blocked("No network connection. Backups will resume automatically.", isError: false);
        }

        if (settings.WifiOnly && !conditions.IsOnUnmeteredNetwork)
        {
            return Blocked("Waiting for Wi-Fi (Wi-Fi only is on).", isError: false);
        }

        if (settings.ChargingOnly && !conditions.IsCharging)
        {
            return Blocked("Waiting for the phone to charge (charging only is on).", isError: false);
        }

        // Re-queue failed jobs that still have attempts left (FR-UPL-005).
        await RequeueRetryableFailuresAsync(ct);
        if (await queue.NextPendingAsync(settings.IncludePhotos, settings.IncludeVideos, settings.IncludeDocuments, ct) is null)
        {
            LastBlocker = null;
            return Finish(RunOutcome.Done, "Everything is backed up.");
        }

        Publish(new EngineState(RunPhase.Connecting, null, 0, 0, $"Connecting to {connection.ServerName}…", false));
        using var client = new MiraClient(connection, token, settings.SetPreferredHost);
        DeviceServerStatusDto status;
        try
        {
            status = await client.GetStatusAsync(ct);
            settings.LearnHosts(status.Addresses);
        }
        catch (ServerUnreachableException ex)
        {
            return Blocked(ex.Message, isError: true);
        }
        catch (MiraApiException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            NeedsRepair = true;
            return Blocked("This phone's access was removed on the MIRA server. Pair it again.", isError: true);
        }

        NeedsRepair = false;
        if (!status.AcceptingUploads)
        {
            return Blocked(status.Storage.Message, isError: true);
        }

        _fileCount = await queue.CountPendingAsync(settings.IncludePhotos, settings.IncludeVideos, settings.IncludeDocuments, ct);
        while (await queue.NextPendingAsync(settings.IncludePhotos, settings.IncludeVideos, settings.IncludeDocuments, ct) is { } item)
        {
            if (DateTime.UtcNow >= deadline)
            {
                return Finish(RunOutcome.MoreWork, $"Backed up {_uploaded} file(s); continuing shortly.");
            }

            try
            {
                await UploadAsync(client, item, status.Limits, ct);
                _uploaded++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                item.Status = _pauseRequested ? QueueStatus.Paused : QueueStatus.Pending;
                await queue.UpdateAsync(item, CancellationToken.None);
                throw;
            }
            catch (ServerUnreachableException ex)
            {
                await RequeueAsync(item);
                return Blocked(ex.Message, isError: true);
            }
            catch (MiraApiException ex) when (ex.Status == HttpStatusCode.Unauthorized || ex.Code == "DEVICE_UNAUTHORIZED")
            {
                await RequeueAsync(item);
                NeedsRepair = true;
                return Blocked("This phone's access was removed on the MIRA server. Pair it again.", isError: true);
            }
            catch (MiraApiException ex) when (ServerSideBlockers.Contains(ex.Code) || (int)ex.Status >= 500)
            {
                // A server-wide condition, not this file's fault: keep the job and stop (UC-006).
                await RequeueAsync(item);
                return Blocked(ex.Message, isError: true);
            }
            catch (Exception ex) when (ex is MiraApiException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                await FailAsync(item, ex is FileNotFoundException ? "This file is no longer on the phone." : ex.Message,
                    permanent: ex is FileNotFoundException || ex is MiraApiException { Code: "INVALID_FILE" });
            }
        }

        LastBlocker = null;
        return Finish(RunOutcome.Done, _uploaded > 0 ? $"Backed up {_uploaded} file(s)." : "Everything is backed up.");
    }

    private async Task UploadAsync(MiraClient client, QueueItem item, UploadLimitsDto limits, CancellationToken ct)
    {
        item.Status = QueueStatus.Uploading;
        item.LastError = null;
        await queue.UpdateAsync(item, ct);

        // 1. Fingerprint the exact bytes we are about to send (FR-UPL-009).
        if (item.Sha256 is null)
        {
            Publish(new EngineState(RunPhase.Hashing, item.Name, 0, item.SizeBytes, "Preparing", false));
            (item.Sha256, item.SizeBytes) = await HashAsync(item, ct);
            item.UploadId = null;
            await queue.UpdateAsync(item, ct);
        }

        if (item.SizeBytes > limits.MaxFileSizeBytes)
        {
            throw new InvalidDataException($"This file is larger than the server's {limits.MaxFileSizeBytes / (1024 * 1024 * 1024)} GB limit.");
        }

        for (var round = 0; ; round++)
        {
            // 2. Resume the server session when there is one; otherwise create it. ClientReference makes creation idempotent.
            var session = await ResumeOrCreateAsync(client, item, ct);
            if (session.Status is not ("Completed" or "Finalizing"))
            {
                await SendMissingChunksAsync(client, item, session, ct);
            }

            // 3. Only the completion response makes this a backup (BR-005).
            Publish(State with { Phase = RunPhase.Verifying, Notice = "Verifying on the server" });
            try
            {
                var done = await client.CompleteUploadAsync(session.UploadId, ct);
                item.Status = QueueStatus.Completed;
                item.CompletedAt = DateTime.UtcNow;
                item.BytesSent = done.SizeBytes;
                item.Attempts = 0;
                item.LastError = null;
                await queue.UpdateAsync(item, CancellationToken.None);
                settings.LastSuccessfulBackup = item.CompletedAt;
                if (item.Kind == MediaKind.File)
                {
                    TryDeleteImportCopy(item.Uri);
                }

                return;
            }
            catch (MiraApiException ex) when (ex.Code == "UPLOAD_INCOMPLETE" && round < 2)
            {
                // The server lost some chunks (e.g. its drive was reconnected); send the missing ones again.
            }
            catch (MiraApiException ex) when (ex.Code == "FILE_HASH_MISMATCH")
            {
                // The file changed while it was being uploaded. Start over from a fresh hash.
                item.Sha256 = null;
                item.UploadId = null;
                item.BytesSent = 0;
                throw new InvalidDataException("The file changed during upload; it will be retried.");
            }
        }
    }

    private async Task<UploadSessionDto> ResumeOrCreateAsync(MiraClient client, QueueItem item, CancellationToken ct)
    {
        if (item.UploadId is { } existing)
        {
            try
            {
                var session = await client.GetUploadAsync(existing, ct);
                if (session.Status is "Receiving" or "Finalizing" or "Completed")
                {
                    return session;
                }
            }
            catch (MiraApiException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
            }
        }

        var created = await client.CreateUploadAsync(new CreateUploadRequest(
            item.Name, item.SizeBytes, item.Sha256!, item.MimeType, item.CreatedAt, item.ModifiedAt, item.SourceKey), ct);
        item.UploadId = created.UploadId;
        item.BytesSent = created.ReceivedBytes;
        await queue.UpdateAsync(item, ct);
        return created;
    }

    private async Task SendMissingChunksAsync(MiraClient client, QueueItem item, UploadSessionDto session, CancellationToken ct)
    {
        var have = session.ReceivedChunks.ToHashSet();
        item.BytesSent = session.ReceivedBytes;
        Publish(new EngineState(RunPhase.Uploading, item.Name, item.BytesSent, item.SizeBytes, null, false));
        if (have.Count == session.TotalChunks)
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(session.ChunkSize);
        try
        {
            await using var source = media.Open(item);
            for (var index = 0; index < session.TotalChunks; index++)
            {
                var length = (int)Math.Min(session.ChunkSize, session.SizeBytes - (long)index * session.ChunkSize);
                if (have.Contains(index))
                {
                    await SkipAsync(source, length, buffer, ct);
                    continue;
                }

                await ReadExactlyAsync(source, buffer.AsMemory(0, length), ct);
                var chunk = buffer.AsMemory(0, length);
                var sha = Convert.ToHexStringLower(SHA256.HashData(chunk.Span));
                ChunkReceivedDto ack;
                try
                {
                    ack = await client.PutChunkAsync(session.UploadId, index, chunk, sha, ct);
                }
                catch (MiraApiException ex) when (ex.Code is "CHUNK_HASH_MISMATCH" or "UPLOAD_INTERRUPTED")
                {
                    ack = await client.PutChunkAsync(session.UploadId, index, chunk, sha, ct); // corrupted in transit: once more
                }

                item.BytesSent = ack.ReceivedBytes;
                await queue.SaveProgressAsync(item, CancellationToken.None);
                Publish(new EngineState(RunPhase.Uploading, item.Name, item.BytesSent, item.SizeBytes, null, false));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<(string Sha256, long Size)> HashAsync(QueueItem item, CancellationToken ct)
    {
        await using var source = media.Open(item);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long total = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, 1024 * 1024), ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
                if (total % (8 * 1024 * 1024) < read)
                {
                    Publish(new EngineState(RunPhase.Hashing, item.Name, total, Math.Max(total, item.SizeBytes), "Preparing", false));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (Convert.ToHexStringLower(hash.GetHashAndReset()), total);
    }

    private static async Task SkipAsync(Stream source, int length, byte[] buffer, CancellationToken ct)
    {
        if (source.CanSeek)
        {
            source.Seek(length, SeekOrigin.Current);
            return;
        }

        await ReadExactlyAsync(source, buffer.AsMemory(0, length), ct);
    }

    private static async Task ReadExactlyAsync(Stream source, Memory<byte> target, CancellationToken ct)
    {
        try
        {
            await source.ReadExactlyAsync(target, ct);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("The file got shorter during upload; it will be retried.");
        }
    }

    private async Task RequeueRetryableFailuresAsync(CancellationToken ct)
    {
        foreach (var failed in await queue.ListAsync([QueueStatus.Failed], 500, ct))
        {
            if (failed.Attempts < MaxAttempts)
            {
                failed.Status = QueueStatus.Pending;
                await queue.UpdateAsync(failed, ct);
            }
        }
    }

    private async Task RequeueAsync(QueueItem item)
    {
        item.Status = QueueStatus.Pending;
        await queue.UpdateAsync(item, CancellationToken.None);
    }

    private async Task FailAsync(QueueItem item, string message, bool permanent)
    {
        _failed++;
        item.Attempts = permanent ? MaxAttempts : item.Attempts + 1;
        item.Status = QueueStatus.Failed;
        item.LastError = message;
        await queue.UpdateAsync(item, CancellationToken.None);
    }

    private static void TryDeleteImportCopy(string path)
    {
        try
        {
            if (Path.IsPathRooted(path) && path.StartsWith(FileSystem.AppDataDirectory, StringComparison.Ordinal))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private RunOutcome Blocked(string message, bool isError)
    {
        LastBlocker = message;
        Publish(EngineState.Idle with { Notice = message, NoticeIsError = isError });
        return RunOutcome.Blocked;
    }

    private RunOutcome Finish(RunOutcome outcome, string message)
    {
        Publish(EngineState.Idle with { Notice = message });
        return outcome;
    }

    private void Publish(EngineState state)
    {
        if (state.IsRunning && _fileCount > 0)
        {
            // Files done so far plus the current one; a file queued mid-run can push this past the start count.
            var number = _uploaded + _failed + 1;
            state = state with { FileNumber = number, FileCount = Math.Max(_fileCount, number) };
        }

        State = state;
        StateChanged?.Invoke(state);
    }
}
