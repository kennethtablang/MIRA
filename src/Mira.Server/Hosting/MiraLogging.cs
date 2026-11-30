using Mira.Application.Abstractions;
using Serilog;
using Serilog.Events;

namespace Mira.Server.Hosting;

internal static class MiraLogging
{
    /// <summary>
    /// File logs with timestamp, level and correlation id (NFR-MNT-006). Request bodies and headers are
    /// never logged, so tokens and pairing codes stay out of the logs (NFR-SEC-010).
    /// </summary>
    public static Serilog.ILogger Create(MiraPaths paths, bool fileLogging, bool verbose)
    {
        var config = new LoggerConfiguration()
            .MinimumLevel.Is(verbose ? LogEventLevel.Debug : LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Mira.Server.Security", LogEventLevel.Information)
            .MinimumLevel.Override("Serilog.AspNetCore.RequestLoggingMiddleware", LogEventLevel.Information)
            .Enrich.FromLogContext()
            .WriteTo.Debug();

        if (fileLogging)
        {
            config = config.WriteTo.File(
                Path.Combine(paths.LogsDirectory, "mira-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                fileSizeLimitBytes: 50 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{CorrelationId}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
        }

        return config.CreateLogger();
    }
}
