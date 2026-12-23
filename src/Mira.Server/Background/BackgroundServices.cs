using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Application.Uploads;

namespace Mira.Server.Background;

/// <summary>Polls the destination so disconnects and low space are noticed promptly (FR-STO-007/009/014, UC-006).</summary>
internal sealed class StorageMonitorService(
    IServiceScopeFactory scopes,
    IOptions<StorageOptions> options,
    ILogger<StorageMonitorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.MonitorInterval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<StorageService>().RefreshStatusAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Storage status check failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}

/// <summary>Works through the library a little every hour, so each file is re-checked about once a month.</summary>
internal sealed class IntegrityBackgroundService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<IntegrityBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private const long BytesPerRun = 20L * 1024 * 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            while (true)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IntegrityService>()
                        .RunAsync(clock.GetUtcNow().UtcDateTime - IntegrityService.Interval, BytesPerRun, gentle: true, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Scheduled health check failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

/// <summary>Copies new files to the second drive soon after they arrive, and saves the database once a day.</summary>
internal sealed class MirrorBackgroundService(IServiceScopeFactory scopes, ILogger<MirrorBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var mirror = scope.ServiceProvider.GetRequiredService<MirrorService>();
                await mirror.SaveDatabaseToMainDriveAsync(stoppingToken);
                await mirror.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Updating the second copy failed");
            }
        }
    }
}

/// <summary>Announces each new problem once, so the owner hears about it while the window is closed.</summary>
internal sealed class AttentionMonitorService(IServiceScopeFactory scopes, Hosting.MiraRuntime runtime, ILogger<AttentionMonitorService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (runtime.Options.Shell is not { } shell)
        {
            return;
        }

        var announced = new HashSet<string>();
        var pending = new HashSet<string>();
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var items = await scope.ServiceProvider.GetRequiredService<InsightsService>().GetAttentionAsync(runtime.StartedAt, stoppingToken);
                var keys = items.Select(i => i.Key).ToHashSet();
                // Only what is still there a minute later: a USB drive that drops out for a moment isn't worth a message.
                foreach (var item in items.Where(i => pending.Contains(i.Key) && announced.Add(i.Key)))
                {
                    logger.LogInformation("Needs attention: {Title}", item.Title);
                    shell.Notify(item.Title, item.Text);
                }

                announced.IntersectWith(keys);
                pending = keys;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Checking for problems failed");
            }
        }
    }
}

/// <summary>Expires idle uploads, removes abandoned staging data (FR-ADM-006) and empties old trash.</summary>
internal sealed class UploadMaintenanceService(IServiceScopeFactory scopes, ILogger<UploadMaintenanceService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var uploads = scope.ServiceProvider.GetRequiredService<UploadService>();
                await uploads.ExpireStaleSessionsAsync(stoppingToken);
                await uploads.SweepOrphanedStagingAsync(stoppingToken);
                await scope.ServiceProvider.GetRequiredService<CollectionService>().PurgeExpiredAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Upload maintenance failed");
            }
        }
    }
}
