using System.Buffers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Devices;
using Mira.Application.Storage;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Uploads;

/// <summary>
/// Implements the safe upload lifecycle from SRS §11.1:
/// create session → receive chunks into same-volume staging → verify size and SHA-256 →
/// mark Finalizing → atomic move into the library → record metadata → confirm.
/// A file is reported as backed up only after the last step succeeds (BR-005, FR-UPL-010).
/// </summary>
public sealed class UploadService(
    IMiraDbContext db,
    StorageService storage,
    UploadLocks locks,
    IOptions<UploadOptions> options,
    TimeProvider clock,
    ILogger<UploadService> logger)
{
    private const int CopyBufferSize = 1024 * 1024;
    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<UploadSessionDto> CreateAsync(DeviceIdentity device, CreateUploadRequest request, CancellationToken ct)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(request.FileName) || request.FileName.Length > 1024)
        {
            throw MiraException.Validation("A file name of at most 1024 characters is required.", ErrorCodes.InvalidFile);
        }

        if (request.SizeBytes < 0 || request.SizeBytes > o.MaxFileSizeBytes)
        {
            throw MiraException.Validation($"File size must be between 0 and {o.MaxFileSizeBytes} bytes.", ErrorCodes.InvalidFile);
        }

        if (!Crypto.IsSha256Hex(request.Sha256))
        {
            throw MiraException.Validation("sha256 must be a 64-character hex SHA-256 digest.", ErrorCodes.InvalidFile);
        }

        if (request.ClientReference is { Length: > 200 })
        {
            throw MiraException.Validation("clientReference must be at most 200 characters.");
        }

        var sha = request.Sha256.ToLowerInvariant();
        var now = Now;

        // Idempotent create (NFR-REL-007): the same client reference + content returns the existing session.
        if (!string.IsNullOrEmpty(request.ClientReference))
        {
            var existing = await db.UploadSessions
                .Where(s => s.DeviceId == device.DeviceId && s.ClientReference == request.ClientReference &&
                            s.ExpectedSha256 == sha && s.ExpectedSize == request.SizeBytes &&
                            (s.Status == UploadStatus.Receiving || s.Status == UploadStatus.Finalizing || s.Status == UploadStatus.Completed))
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (existing is not null && !(existing.Status == UploadStatus.Receiving && existing.ExpiresAt <= now))
            {
                return await ToDtoAsync(existing, ct);
            }
        }

        var active = await db.UploadSessions.CountAsync(
            s => s.DeviceId == device.DeviceId && s.Status == UploadStatus.Receiving && s.ExpiresAt > now, ct);
        if (active >= o.MaxActiveSessionsPerDevice)
        {
            throw new MiraException(MiraErrorKind.TooMany, ErrorCodes.TooManyActiveUploads,
                $"This device already has {active} uploads in progress. Finish or cancel one first.");
        }

        var destination = await storage.RequirePrimaryForWriteAsync(ct);

        // Capacity check before accepting (FR-STO-010, NFR-SCL-004): account for space promised to other sessions.
        var promised = await db.UploadSessions
            .Where(s => s.StorageDestinationId == destination.DestinationId && s.Status == UploadStatus.Receiving && s.ExpiresAt > now)
            .SumAsync(s => s.ExpectedSize - s.ReceivedBytes, ct);
        var usable = destination.Volume.FreeBytes - promised - o.FreeSpaceReserveBytes;
        if (usable < request.SizeBytes)
        {
            throw new MiraException(MiraErrorKind.InsufficientStorage, ErrorCodes.StorageFull,
                "The storage drive does not have enough free space for this file.",
                new Dictionary<string, object?> { ["requiredBytes"] = request.SizeBytes, ["availableBytes"] = Math.Max(0, usable) });
        }

        var fileName = FileNames.SanitizeFileName(request.FileName);
        var mime = FileNames.ResolveMimeType(fileName, request.MimeType);
        var chunkSize = o.ChunkSizeBytes;
        var session = new UploadSession
        {
            Id = Guid.NewGuid(),
            DeviceId = device.DeviceId,
            StorageDestinationId = destination.DestinationId,
            ClientReference = string.IsNullOrEmpty(request.ClientReference) ? null : request.ClientReference,
            FileName = fileName,
            MimeType = mime,
            Category = FileNames.CategoryFor(mime),
            ExpectedSize = request.SizeBytes,
            ExpectedSha256 = sha,
            ChunkSize = chunkSize,
            TotalChunks = (int)((request.SizeBytes + chunkSize - 1) / chunkSize),
            Status = UploadStatus.Receiving,
            OriginalCreatedAt = request.OriginalCreatedAt?.UtcDateTime,
            OriginalModifiedAt = request.OriginalModifiedAt?.UtcDateTime,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + o.SessionLifetime,
        };

        try
        {
            Directory.CreateDirectory(destination.StagingPath);
            await using (File.Create(destination.GetStagingFile(session.Id)))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw StorageWriteFailure(ex);
        }

        db.UploadSessions.Add(session);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Upload {UploadId} created by device {DeviceId}: {Size} bytes in {Chunks} chunks",
            session.Id, device.DeviceId, session.ExpectedSize, session.TotalChunks);
        return await ToDtoAsync(session, ct);
    }

    public async Task<UploadSessionDto> GetAsync(DeviceIdentity device, Guid uploadId, CancellationToken ct)
    {
        var session = await LoadOwnedAsync(device, uploadId, ct);
        return await ToDtoAsync(session, ct);
    }

    /// <summary>
    /// Streams one chunk to its offset in the staging file with a bounded buffer (NFR-PER-003).
    /// A chunk is recorded only if exactly the expected number of bytes arrived and, when supplied,
    /// its SHA-256 matches. Re-sending a chunk simply overwrites it, so retries are safe.
    /// </summary>
    public async Task<ChunkReceivedDto> ReceiveChunkAsync(
        DeviceIdentity device, Guid uploadId, int chunkIndex, Stream body, long? contentLength, string? chunkSha256, CancellationToken ct)
    {
        using var _ = await locks.AcquireAsync(uploadId, ct);
        var session = await LoadOwnedAsync(device, uploadId, ct);
        await EnsureReceivingAsync(session, ct);

        if (chunkIndex < 0 || chunkIndex >= session.TotalChunks)
        {
            throw MiraException.Validation($"Chunk index must be between 0 and {session.TotalChunks - 1}.");
        }

        if (chunkSha256 is not null && !Crypto.IsSha256Hex(chunkSha256))
        {
            throw MiraException.Validation("The chunk SHA-256 header must be a 64-character hex digest.");
        }

        var expectedLength = ChunkLength(session, chunkIndex);
        if (contentLength is not null && contentLength != expectedLength)
        {
            throw MiraException.Validation($"Chunk {chunkIndex} must be exactly {expectedLength} bytes (got {contentLength}).");
        }

        var destination = await storage.RequireDestinationAsync(session.StorageDestinationId, ct);
        var stagingPath = destination.GetStagingFile(session.Id);
        if (!File.Exists(stagingPath))
        {
            // Staging data was lost (e.g. cleaned up while the drive was away); restart from scratch.
            await ResetChunksAsync(session, ct);
            await using (File.Create(stagingPath))
            {
            }
        }

        string hash;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using var file = OpenStagingForWrite(stagingPath);
            file.Position = (long)chunkIndex * session.ChunkSize;
            using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var filled = 0;
            var ended = false;
            while (!ended)
            {
                // Request bodies arrive in small pieces (one TLS record is at most 16 KiB). Coalesce them so
                // the unbuffered staging file sees few large writes instead of hundreds of small ones,
                // which matters on USB drives (NFR-PER-006).
                int read;
                try
                {
                    read = await body.ReadAsync(buffer.AsMemory(filled, CopyBufferSize - filled), ct);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadInterrupted,
                        $"The transfer of chunk {chunkIndex} was interrupted. Resend the chunk.");
                }

                ended = read == 0;
                filled += read;

                // Never write past this chunk's boundary: that would corrupt the next chunk.
                if (total + filled > expectedLength)
                {
                    throw MiraException.Validation($"Chunk {chunkIndex} is larger than the expected {expectedLength} bytes.");
                }

                if (filled > 0 && (ended || filled == CopyBufferSize))
                {
                    await WriteAsync(file, buffer.AsMemory(0, filled), ct);
                    incremental.AppendData(buffer, 0, filled);
                    total += filled;
                    filled = 0;
                }
            }

            if (total != expectedLength)
            {
                throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadInterrupted,
                    $"Chunk {chunkIndex} was incomplete ({total} of {expectedLength} bytes). Resend the chunk.");
            }

            try
            {
                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
            }
            catch (IOException ex)
            {
                throw StorageWriteFailure(ex);
            }

            hash = Convert.ToHexStringLower(incremental.GetHashAndReset());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException)
        {
            throw StorageWriteFailure(ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (chunkSha256 is not null && !Crypto.HexEquals(hash, chunkSha256))
        {
            throw new MiraException(MiraErrorKind.Integrity, ErrorCodes.ChunkHashMismatch,
                $"Chunk {chunkIndex} failed its integrity check. Resend the chunk.");
        }

        var now = Now;
        var chunk = await db.UploadChunks.FindAsync([session.Id, chunkIndex], ct);
        if (chunk is null)
        {
            db.UploadChunks.Add(new UploadChunk
            {
                UploadSessionId = session.Id,
                ChunkIndex = chunkIndex,
                SizeBytes = (int)expectedLength,
                Sha256 = hash,
                ReceivedAt = now,
            });
            session.ReceivedBytes += expectedLength;
        }
        else
        {
            chunk.Sha256 = hash;
            chunk.ReceivedAt = now;
        }

        session.UpdatedAt = now;
        session.ExpiresAt = now + options.Value.SessionLifetime;
        await db.SaveChangesAsync(CancellationToken.None);

        // A small acknowledgement instead of the full chunk list: listing every received chunk on each
        // PUT made a large upload cost O(chunks²). Clients resume with GET /uploads/{id}.
        var receivedChunks = await db.UploadChunks.CountAsync(c => c.UploadSessionId == session.Id, CancellationToken.None);
        return new ChunkReceivedDto(session.Id, chunkIndex, hash, session.ReceivedBytes, receivedChunks, session.TotalChunks, session.ExpiresAt);
    }

    /// <summary>Verifies and finalizes an upload. Idempotent: completing a completed upload returns the same result.</summary>
    public async Task<UploadCompletedDto> CompleteAsync(DeviceIdentity device, Guid uploadId, CancellationToken ct)
    {
        using var _ = await locks.AcquireAsync(uploadId, ct);
        var session = await LoadOwnedAsync(device, uploadId, ct);

        if (session.Status == UploadStatus.Finalizing)
        {
            await RecoverFinalizingAsync(session, ct);
        }

        if (session.Status == UploadStatus.Completed)
        {
            return ToCompleted(session);
        }

        await EnsureReceivingAsync(session, ct);

        var received = await db.UploadChunks.Where(c => c.UploadSessionId == session.Id).Select(c => c.ChunkIndex).ToListAsync(ct);
        if (received.Count != session.TotalChunks)
        {
            var have = received.ToHashSet();
            var missing = Enumerable.Range(0, session.TotalChunks).Where(i => !have.Contains(i)).Take(100).ToList();
            throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadIncomplete,
                $"The upload is missing {session.TotalChunks - received.Count} chunk(s).",
                new Dictionary<string, object?> { ["missingChunks"] = missing });
        }

        var destination = await storage.RequireDestinationAsync(session.StorageDestinationId, ct);
        var stagingPath = destination.GetStagingFile(session.Id);
        if (!File.Exists(stagingPath))
        {
            await ResetChunksAsync(session, ct);
            throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadIncomplete,
                "The received data is no longer available on the server. Upload all chunks again.",
                new Dictionary<string, object?> { ["missingChunks"] = Enumerable.Range(0, Math.Min(session.TotalChunks, 100)).ToList() });
        }

        // Verify size and full-file SHA-256 before anything is considered stored (FR-UPL-009, FR-FIL-001).
        var length = new FileInfo(stagingPath).Length;
        var actualHash = length == session.ExpectedSize ? await Crypto.HashFileAsync(stagingPath, ct) : null;
        if (actualHash is null || !Crypto.HexEquals(actualHash, session.ExpectedSha256))
        {
            await FailAsync(session, ErrorCodes.FileHashMismatch, stagingPath);
            logger.LogWarning("Upload {UploadId} failed verification (size {Length}/{Expected})", session.Id, length, session.ExpectedSize);
            throw new MiraException(MiraErrorKind.Integrity, ErrorCodes.FileHashMismatch,
                "The received file does not match its expected SHA-256 hash. Start a new upload.");
        }

        var deviceName = await db.Devices.Where(d => d.Id == session.DeviceId).Select(d => d.Name).FirstAsync(ct);

        // From here on the client's cancellation must not interrupt finalization half-way.
        return await FinalizeAsync(session, destination, stagingPath, deviceName);
    }

    public async Task CancelAsync(DeviceIdentity device, Guid uploadId, CancellationToken ct)
    {
        using var _ = await locks.AcquireAsync(uploadId, ct);
        var session = await LoadOwnedAsync(device, uploadId, ct);
        switch (session.Status)
        {
            case UploadStatus.Cancelled or UploadStatus.Failed or UploadStatus.Expired:
                return;
            case UploadStatus.Completed or UploadStatus.Finalizing:
                throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadInvalidState, "A completed upload cannot be cancelled.");
        }

        await TerminateAsync(session, UploadStatus.Cancelled, UploadOutcome.Cancelled, null);
        logger.LogInformation("Upload {UploadId} cancelled by device", session.Id);
    }

    /// <summary>Reconciles uploads interrupted during finalization by a crash or power loss (FR-ADM-005, NFR-REL-002).</summary>
    public async Task<int> RecoverInterruptedFinalizationsAsync(CancellationToken ct)
    {
        var sessions = await db.UploadSessions.Where(s => s.Status == UploadStatus.Finalizing).ToListAsync(ct);
        foreach (var session in sessions)
        {
            using var _ = await locks.AcquireAsync(session.Id, ct);
            await RecoverFinalizingAsync(session, ct);
        }

        return sessions.Count;
    }

    /// <summary>Expires idle incomplete sessions and removes their staging data (FR-ADM-006).</summary>
    public async Task<int> ExpireStaleSessionsAsync(CancellationToken ct)
    {
        var now = Now;
        var stale = await db.UploadSessions
            .Where(s => s.Status == UploadStatus.Receiving && s.ExpiresAt <= now)
            .OrderBy(s => s.ExpiresAt).Take(200).ToListAsync(ct);
        foreach (var session in stale)
        {
            using var _ = await locks.AcquireAsync(session.Id, ct);
            if (session.Status == UploadStatus.Receiving)
            {
                await TerminateAsync(session, UploadStatus.Expired, UploadOutcome.Expired, ErrorCodes.UploadExpired);
            }
        }

        if (stale.Count > 0)
        {
            logger.LogInformation("Expired {Count} idle upload session(s)", stale.Count);
        }

        return stale.Count;
    }

    /// <summary>Deletes staging files that no longer belong to a live session.</summary>
    public async Task<int> SweepOrphanedStagingAsync(CancellationToken ct)
    {
        ResolvedDestination destination;
        try
        {
            destination = await storage.RequirePrimaryForWriteAsync(ct);
        }
        catch (MiraException)
        {
            return 0;
        }

        if (!Directory.Exists(destination.StagingPath))
        {
            return 0;
        }

        var live = (await db.UploadSessions
                .Where(s => s.Status == UploadStatus.Receiving || s.Status == UploadStatus.Finalizing)
                .Select(s => s.Id).ToListAsync(ct))
            .ToHashSet();
        var cutoff = Now - options.Value.OrphanStagingRetention;
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(destination.StagingPath, "*.part"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && live.Contains(id))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(path) < cutoff && TryDelete(path))
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} orphaned staging file(s)", removed);
        }

        return removed;
    }

    private async Task<UploadCompletedDto> FinalizeAsync(UploadSession session, ResolvedDestination destination, string stagingPath, string deviceName)
    {
        var ct = CancellationToken.None;
        using var _ = await locks.AcquireFinalizeAsync(ct);

        // Duplicate policy (FR-FIL-003, BR-007): reuse the existing object, keep a separate backup record.
        var existing = await FindExistingCopyAsync(session.ExpectedSha256, session.ExpectedSize, ct);
        if (existing is not null)
        {
            TryDelete(stagingPath);
            logger.LogInformation("Upload {UploadId} matched existing file {FileId}; stored once", session.Id, existing.Id);
            return await RecordCompletionAsync(session, existing, isDuplicate: true, ct);
        }

        var now = Now;
        var relativeDir = FileNames.ApplyFolderTemplate(options.Value.FolderTemplate, deviceName, session.Category, session.OriginalCreatedAt ?? now);
        string relativePath;
        try
        {
            Directory.CreateDirectory(relativeDir.Length == 0 ? destination.LibraryPath : destination.GetLibraryFile(relativeDir));
            for (var n = 1; ; n++)
            {
                if (n > 10_000)
                {
                    throw new IOException("Could not find a free file name in the library folder.");
                }

                var candidateName = FileNames.WithCollisionSuffix(session.FileName, n);
                var candidate = relativeDir.Length == 0 ? candidateName : $"{relativeDir}/{candidateName}";
                var finalPath = destination.GetLibraryFile(candidate);
                if (File.Exists(finalPath))
                {
                    continue;
                }

                // Record the intended location first so recovery can find the file if we crash after the move.
                session.Status = UploadStatus.Finalizing;
                session.FinalRelativePath = candidate;
                session.UpdatedAt = now;
                await db.SaveChangesAsync(ct);

                try
                {
                    // Same volume: an atomic rename. Never overwrites (FR-FIL-006).
                    File.Move(stagingPath, finalPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(finalPath) && File.Exists(stagingPath))
                {
                    continue; // Name taken concurrently by something outside MIRA; try the next one.
                }

                relativePath = candidate;
                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.Status = UploadStatus.Receiving;
            session.FinalRelativePath = null;
            await db.SaveChangesAsync(ct);
            logger.LogError(ex, "Finalizing upload {UploadId} failed", session.Id);
            throw StorageWriteFailure(ex);
        }

        var stored = new StoredFile
        {
            Id = Guid.NewGuid(),
            StorageDestinationId = destination.DestinationId,
            Sha256 = session.ExpectedSha256,
            SizeBytes = session.ExpectedSize,
            MimeType = session.MimeType,
            Category = session.Category,
            OriginalName = session.FileName,
            StoredName = Path.GetFileName(relativePath),
            RelativePath = relativePath,
            CreatedAt = now,
        };
        db.StoredFiles.Add(stored);
        var result = await RecordCompletionAsync(session, stored, isDuplicate: false, ct);
        logger.LogInformation("Upload {UploadId} stored as {FileId} at {Path}", session.Id, stored.Id, relativePath);
        return result;
    }

    private async Task RecoverFinalizingAsync(UploadSession session, CancellationToken ct)
    {
        ResolvedDestination destination;
        try
        {
            destination = await storage.RequireDestinationAsync(session.StorageDestinationId, ct);
        }
        catch (MiraException ex)
        {
            logger.LogWarning("Cannot reconcile upload {UploadId} yet: {Reason}", session.Id, ex.Message);
            return;
        }

        var stagingPath = destination.GetStagingFile(session.Id);
        var finalPath = session.FinalRelativePath is null ? null : destination.GetLibraryFile(session.FinalRelativePath);
        var stagingExists = File.Exists(stagingPath);
        var finalExists = finalPath is not null && File.Exists(finalPath);

        if (finalExists && !stagingExists && new FileInfo(finalPath!).Length == session.ExpectedSize)
        {
            // The move completed (the content was verified before Finalizing was recorded); only metadata is missing.
            var stored = new StoredFile
            {
                Id = Guid.NewGuid(),
                StorageDestinationId = destination.DestinationId,
                Sha256 = session.ExpectedSha256,
                SizeBytes = session.ExpectedSize,
                MimeType = session.MimeType,
                Category = session.Category,
                OriginalName = session.FileName,
                StoredName = Path.GetFileName(finalPath!),
                RelativePath = session.FinalRelativePath!,
                CreatedAt = Now,
            };
            db.StoredFiles.Add(stored);
            await RecordCompletionAsync(session, stored, isDuplicate: false, CancellationToken.None);
            logger.LogInformation("Recovered upload {UploadId}: completed metadata for {Path}", session.Id, session.FinalRelativePath);
        }
        else if (stagingExists)
        {
            // The move never happened; the client can complete again.
            session.Status = UploadStatus.Receiving;
            session.FinalRelativePath = null;
            session.UpdatedAt = Now;
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Recovered upload {UploadId}: returned to Receiving", session.Id);
        }
        else
        {
            await TerminateAsync(session, UploadStatus.Failed, UploadOutcome.Failed, ErrorCodes.UploadInterrupted);
            logger.LogWarning("Recovered upload {UploadId}: data missing, marked failed", session.Id);
        }
    }

    private async Task<StoredFile?> FindExistingCopyAsync(string sha256, long size, CancellationToken ct)
    {
        var candidates = await db.StoredFiles
            .Where(f => f.Sha256 == sha256 && f.SizeBytes == size && f.Health != FileHealth.Damaged) // a good copy replaces a damaged one
            .ToListAsync(ct);
        foreach (var candidate in candidates)
        {
            try
            {
                var destination = await storage.RequireDestinationAsync(candidate.StorageDestinationId, ct);
                if (File.Exists(destination.GetLibraryFile(candidate.RelativePath)))
                {
                    return candidate;
                }
            }
            catch (MiraException)
            {
                // That copy's drive is unavailable; store a new copy rather than rely on it.
            }
        }

        return null;
    }

    private async Task<UploadCompletedDto> RecordCompletionAsync(UploadSession session, StoredFile stored, bool isDuplicate, CancellationToken ct)
    {
        var now = Now;
        DeviceBackup? backup = null;
        if (isDuplicate)
        {
            backup = await db.DeviceBackups.FirstOrDefaultAsync(
                b => b.DeviceId == session.DeviceId && b.StoredFileId == stored.Id && b.OriginalName == session.FileName, ct);
        }

        if (backup is not null)
        {
            backup.DeletedAt = null; // backing a file up again takes it out of the trash
        }
        else
        {
            backup = new DeviceBackup
            {
                Id = Guid.NewGuid(),
                DeviceId = session.DeviceId,
                StoredFileId = stored.Id,
                UploadSessionId = session.Id,
                OriginalName = session.FileName,
                MimeType = session.MimeType,
                Category = session.Category,
                OriginalCreatedAt = session.OriginalCreatedAt,
                OriginalModifiedAt = session.OriginalModifiedAt,
                UploadedAt = now,
            };
            db.DeviceBackups.Add(backup);
        }

        session.Status = UploadStatus.Completed;
        session.StoredFileId = stored.Id;
        session.DeviceBackupId = backup.Id;
        session.WasDuplicate = isDuplicate;
        session.CompletedAt = now;
        session.UpdatedAt = now;
        session.ErrorCode = null;
        db.UploadHistory.Add(NewHistory(session, isDuplicate ? UploadOutcome.CompletedDuplicate : UploadOutcome.Completed, null, stored.Id));
        await db.SaveChangesAsync(ct);
        await db.UploadChunks.Where(c => c.UploadSessionId == session.Id).ExecuteDeleteAsync(ct);
        return ToCompleted(session);
    }

    private async Task FailAsync(UploadSession session, string errorCode, string stagingPath)
    {
        TryDelete(stagingPath);
        await TerminateAsync(session, UploadStatus.Failed, UploadOutcome.Failed, errorCode);
    }

    private async Task TerminateAsync(UploadSession session, UploadStatus status, UploadOutcome outcome, string? errorCode)
    {
        session.Status = status;
        session.ErrorCode = errorCode;
        session.UpdatedAt = Now;
        db.UploadHistory.Add(NewHistory(session, outcome, errorCode, null));
        await db.SaveChangesAsync(CancellationToken.None);
        await db.UploadChunks.Where(c => c.UploadSessionId == session.Id).ExecuteDeleteAsync(CancellationToken.None);

        try
        {
            var destination = await storage.RequireDestinationAsync(session.StorageDestinationId, CancellationToken.None);
            TryDelete(destination.GetStagingFile(session.Id));
        }
        catch (MiraException)
        {
            // Drive unavailable; the orphan sweep removes the staging file later.
        }
    }

    private async Task ResetChunksAsync(UploadSession session, CancellationToken ct)
    {
        await db.UploadChunks.Where(c => c.UploadSessionId == session.Id).ExecuteDeleteAsync(ct);
        session.ReceivedBytes = 0;
        session.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
    }

    private UploadHistory NewHistory(UploadSession session, UploadOutcome outcome, string? errorCode, Guid? storedFileId) => new()
    {
        DeviceId = session.DeviceId,
        UploadSessionId = session.Id,
        StoredFileId = storedFileId,
        FileName = session.FileName,
        SizeBytes = session.ExpectedSize,
        StartedAt = session.CreatedAt,
        FinishedAt = Now,
        Outcome = outcome,
        ErrorCode = errorCode,
    };

    private async Task<UploadSession> LoadOwnedAsync(DeviceIdentity device, Guid uploadId, CancellationToken ct) =>
        await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == uploadId && s.DeviceId == device.DeviceId, ct)
        ?? throw MiraException.NotFound(ErrorCodes.UploadNotFound, "Upload session not found.");

    private async Task EnsureReceivingAsync(UploadSession session, CancellationToken ct)
    {
        if (session.Status == UploadStatus.Receiving && session.ExpiresAt <= Now)
        {
            await TerminateAsync(session, UploadStatus.Expired, UploadOutcome.Expired, ErrorCodes.UploadExpired);
        }

        switch (session.Status)
        {
            case UploadStatus.Receiving:
                return;
            case UploadStatus.Expired:
                throw new MiraException(MiraErrorKind.Gone, ErrorCodes.UploadExpired, "The upload session has expired. Start a new upload.");
            default:
                throw new MiraException(MiraErrorKind.Conflict, ErrorCodes.UploadInvalidState,
                    $"The upload session is {session.Status} and cannot accept data.",
                    new Dictionary<string, object?> { ["status"] = session.Status.ToString() });
        }
    }

    private static long ChunkLength(UploadSession session, int index) =>
        index < session.TotalChunks - 1 ? session.ChunkSize : session.ExpectedSize - (long)session.ChunkSize * (session.TotalChunks - 1);

    private static FileStream OpenStagingForWrite(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Write,
        Share = FileShare.Read,
        BufferSize = 0,
        Options = FileOptions.Asynchronous,
    });

    private static async Task WriteAsync(FileStream file, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            await file.WriteAsync(data, ct);
        }
        catch (IOException ex)
        {
            throw StorageWriteFailure(ex);
        }
    }

    private static MiraException StorageWriteFailure(Exception ex) =>
        ex.HResult is ErrorDiskFull or ErrorHandleDiskFull
            ? new MiraException(MiraErrorKind.InsufficientStorage, ErrorCodes.StorageFull, "The storage drive is full.")
            : new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The storage drive could not be written to. It may have been disconnected.");

    private bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete {Path}: {Message}", path, ex.Message);
            return false;
        }
    }

    private async Task<UploadSessionDto> ToDtoAsync(UploadSession session, CancellationToken ct)
    {
        var chunks = session.Status == UploadStatus.Receiving
            ? await db.UploadChunks.Where(c => c.UploadSessionId == session.Id).OrderBy(c => c.ChunkIndex).Select(c => c.ChunkIndex).ToListAsync(ct)
            : session.Status == UploadStatus.Completed ? Enumerable.Range(0, session.TotalChunks).ToList() : [];
        return new UploadSessionDto(
            session.Id, session.Status, session.FileName, session.ExpectedSize, session.ChunkSize, session.TotalChunks,
            session.Status == UploadStatus.Completed ? session.ExpectedSize : session.ReceivedBytes,
            chunks, session.ExpiresAt, session.StoredFileId, session.WasDuplicate, session.ErrorCode);
    }

    private static UploadCompletedDto ToCompleted(UploadSession session) => new(
        session.Id, session.StoredFileId!.Value, session.DeviceBackupId!.Value, session.ExpectedSha256, session.ExpectedSize,
        session.WasDuplicate, session.CompletedAt!.Value);
}
