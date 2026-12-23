using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Mira.Application.Abstractions;
using Mira.Infrastructure.Persistence;
using Mira.Infrastructure.Storage;

namespace Mira.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMiraInfrastructure(this IServiceCollection services, MiraPaths paths)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 30,
        }.ToString();

        services.AddDbContext<MiraDbContext>(o => o.UseSqlite(connectionString));
        services.AddScoped<IMiraDbContext>(sp => sp.GetRequiredService<MiraDbContext>());

        services.AddScoped<IDatabaseArchive, DatabaseArchive>();

        if (OperatingSystem.IsWindows())
        {
            services.TryAddSingleton<IVolumeProvider, WindowsVolumeProvider>();
            services.TryAddSingleton<IThumbnailRenderer, WindowsThumbnailRenderer>();
            services.TryAddSingleton<IMediaDates, WindowsMediaDates>();
        }

        return services;
    }
}
