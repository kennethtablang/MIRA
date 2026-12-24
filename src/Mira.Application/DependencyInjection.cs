using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Devices;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Application.Uploads;

namespace Mira.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers stateless application services. Process-wide state (<see cref="StorageState"/>,
    /// <see cref="UploadLocks"/>) is registered by the host so that it can be shared between the
    /// admin and device API hosts.
    /// </summary>
    public static IServiceCollection AddMiraApplication(this IServiceCollection services)
    {
        services.AddScoped<StorageService>();
        services.AddScoped<PairingService>();
        services.AddScoped<DeviceService>();
        services.AddScoped<UploadService>();
        services.AddScoped<LibraryService>();
        services.AddScoped<CollectionService>();
        services.AddScoped<IntegrityService>();
        services.AddScoped<MirrorService>();
        services.AddScoped<RecoveryService>();
        services.AddScoped<ImportService>();
        services.AddScoped<ExportService>();
        services.AddScoped<DateService>();
        services.AddScoped<DetailsService>();
        services.AddScoped<InsightsService>();
        services.AddSingleton<StorageLocator>();
        return services;
    }
}
