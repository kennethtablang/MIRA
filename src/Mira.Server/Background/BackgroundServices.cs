using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Common;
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

/// <summary>Expires idle uploads and removes abandoned staging data (FR-ADM-006).</summary>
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
