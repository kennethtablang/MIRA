using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Domain.Enums;

namespace Mira.Application.Library;

public sealed record IntegrityRun(bool Running, int Checked, int Total, DateTime? StartedAt, DateTime? FinishedAt, string? Message);

public sealed record IntegrityProblem(Guid FileId, Guid? BackupId, string Name, string RelativePath, string? DeviceName, long SizeBytes, FileHealth Health, DateTime? CheckedAt);

public sealed record IntegrityDto(IntegrityRun Run, int Healthy, int NotChecked, int Missing, int Damaged, DateTime? OldestCheck, IReadOnlyList<IntegrityProblem> Problems);

/// <summary>The one check that may run at a time, shared by all requests and the background service.</summary>
public sealed class IntegrityState
{
    private readonly Lock _gate = new();
    private IntegrityRun _run = new(false, 0, 0, null, null, null);
    private CancellationTokenSource? _cancel;

    public IntegrityRun Run
    {
        get
        {
            lock (_gate)
            {
                return _run;
            }
        }
    }

    public CancellationTokenSource? TryBegin(DateTime now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_run.Running)
            {
                return null;
            }

            _run = new IntegrityRun(true, 0, 0, now, null, null);
            return _cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
    }

    public void Report(int done, int total)
    {
        lock (_gate)
        {
            _run = _run with { Checked = done, Total = total };
        }
    }

    public void End(DateTime now, string? message)
    {
        lock (_gate)
        {
            _run = _run with { Running = false, FinishedAt = now, Message = message };
            _cancel?.Dispose();
            _cancel = null;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _cancel?.Cancel();
        }
    }
}

/// <summary>
/// Re-reads stored files and compares them with the SHA-256 recorded when they were uploaded, to notice failing drives and
/// files changed or deleted outside MIRA. It only reports: it never deletes or changes a file.
/// </summary>
public sealed class IntegrityService(IMiraDbContext db, StorageService storage, IntegrityState state, TimeProvider clock, ILogger<IntegrityService> logger)
{
    /// <summary>Every file is checked about this often in the background.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(30);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<IntegrityDto> GetAsync(CancellationToken ct)
    {
        var counts = await db.StoredFiles.GroupBy(f => f.Health).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var oldest = await db.StoredFiles.Where(f => f.VerifiedAt != null).OrderBy(f => f.VerifiedAt).Select(f => f.VerifiedAt).FirstOrDefaultAsync(ct);
        var problems = await db.StoredFiles.AsNoTracking()
            .Where(f => f.Health == FileHealth.Missing || f.Health == FileHealth.Damaged)
            .OrderBy(f => f.RelativePath).Take(100)
            .Select(f => new IntegrityProblem(f.Id,
                f.Backups.OrderBy(b => b.UploadedAt).Select(b => (Guid?)b.Id).FirstOrDefault(), f.OriginalName, f.RelativePath,
                f.Backups.OrderBy(b => b.UploadedAt).Select(b => b.Device.Name).FirstOrDefault(), f.SizeBytes, f.Health, f.VerifiedAt))
            .ToListAsync(ct);
        int Count(FileHealth health) => counts.GetValueOrDefault(health);
        return new IntegrityDto(state.Run, Count(FileHealth.Healthy), Count(FileHealth.Unknown), Count(FileHealth.Missing), Count(FileHealth.Damaged), oldest, problems);
    }

    /// <summary>
    /// Checks files not checked since <paramref name="before"/>, longest-unchecked first. A gentle run pauses as long as it
    /// reads, so backups and other programs aren't slowed down. False if a check is already running.
    /// </summary>
    public async Task<bool> RunAsync(DateTime before, long maxBytes, bool gentle, CancellationToken ct)
    {
        if (state.TryBegin(Now, ct) is not { } cancel)
        {
            return false;
        }

        string? message = null;
        try
        {
            var token = cancel.Token;
            var due = await db.StoredFiles.AsNoTracking()
                .Where(f => f.VerifiedAt == null || f.VerifiedAt < before)
                .OrderBy(f => f.VerifiedAt).ThenBy(f => f.Id).Select(f => f.Id).ToListAsync(token);
            long bytes = 0;
            var unreadable = 0;
            state.Report(0, due.Count);
            for (var i = 0; i < due.Count && bytes < maxBytes; i++)
            {
                var watch = Stopwatch.StartNew();
                var (size, read) = await CheckAsync(due[i], token);
                bytes += size;
                unreadable += read ? 0 : 1;
                state.Report(i + 1, due.Count);
                if (gentle)
                {
                    await Task.Delay(watch.Elapsed, token);
                }
            }

            message = unreadable > 0 ? $"{unreadable} file(s) were in use or could not be read and will be tried again." : null;
        }
        catch (OperationCanceledException)
        {
            message = "The check was stopped. It continues where it left off next time.";
        }
        catch (MiraException ex)
        {
            message = ex.Message; // the drive was disconnected: that says nothing about its files
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "File health check failed");
            message = "The check ended because of an unexpected error. See the log.";
        }
        finally
        {
            state.End(Now, message);
        }

        return true;
    }

    /// <summary>Returns the bytes read, and false if the file could not be judged.</summary>
    private async Task<(long Bytes, bool Judged)> CheckAsync(Guid fileId, CancellationToken ct)
    {
        var file = await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null)
        {
            return (0, true); // deleted from the trash since the list was made
        }

        var destination = await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
        var info = new FileInfo(destination.GetLibraryFile(file.RelativePath));
        FileHealth health;
        try
        {
            health = !info.Exists ? FileHealth.Missing
                : info.Length != file.SizeBytes || !Crypto.HexEquals(await Crypto.HashFileAsync(info.FullName, ct), file.Sha256) ? FileHealth.Damaged
                : FileHealth.Healthy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await storage.RequireDestinationAsync(file.StorageDestinationId, ct); // throws if the drive just went away
            logger.LogWarning("Could not read {Path} for its health check: {Message}", file.RelativePath, ex.Message);
            return (0, false);
        }

        if (health != FileHealth.Healthy)
        {
            await storage.RequireDestinationAsync(file.StorageDestinationId, ct);
            logger.LogWarning("Health check: {Path} is {Health}", file.RelativePath, health);
        }

        var now = Now;
        await db.StoredFiles.Where(f => f.Id == fileId)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Health, health).SetProperty(f => f.VerifiedAt, now), CancellationToken.None);
        return (health == FileHealth.Missing ? 0 : info.Length, true);
    }
}
