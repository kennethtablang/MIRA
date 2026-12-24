using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mira.Application;
using Mira.Application.Abstractions;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Infrastructure;
using Mira.Server.Errors;
using Serilog;
using Serilog.Context;

namespace Mira.Server.Hosting;

/// <summary>
/// Process-wide state shared by the admin host and the device host. Both hosts build their own
/// service containers but receive these same instances, so storage status and upload locks are
/// consistent no matter which host handles a request.
/// </summary>
internal sealed class MiraRuntime(MiraHostOptions options, MiraPaths paths, Serilog.ILogger logger, X509Certificate2 certificate, string adminToken)
{
    public MiraHostOptions Options { get; } = options;
    public MiraPaths Paths { get; } = paths;
    public Serilog.ILogger Logger { get; } = logger;
    public X509Certificate2 Certificate { get; } = certificate;
    public string CertificateFingerprint { get; } = ServerCertificate.Fingerprint(certificate);
    public string AdminToken { get; } = adminToken;
    public StorageState Storage { get; } = new();
    public UploadLocks UploadLocks { get; } = new();
    public Mira.Application.Library.IntegrityState Integrity { get; } = new();
    public Mira.Application.Library.MirrorState Mirror { get; } = new();
    public Mira.Application.Library.ImportState Import { get; } = new();
    public Mira.Application.Library.ExportState Export { get; } = new();
    public TimeProvider Clock { get; } = TimeProvider.System;
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    public DeviceApiServer DeviceApi { get; set; } = null!;
    public Updates.UpdateService Updates { get; set; } = null!;

    /// <summary>Registrations common to every host.</summary>
    public void AddCoreServices(IServiceCollection services)
    {
        services.AddSingleton(this);
        services.AddSingleton(Paths);
        services.AddSingleton(Storage);
        services.AddSingleton(UploadLocks);
        services.AddSingleton(Integrity);
        services.AddSingleton(Mirror);
        services.AddSingleton(Import);
        services.AddSingleton(Export);
        services.AddSingleton(Clock);
        services.AddSingleton(DeviceApi);

        services.Configure<Mira.Application.Common.UploadOptions>(o => Options.ConfigureUploads?.Invoke(o));
        services.Configure<Mira.Application.Common.StorageOptions>(o => Options.ConfigureStorage?.Invoke(o));
        services.Configure<Mira.Application.Common.PairingOptions>(o => Options.ConfigurePairing?.Invoke(o));

        services.AddMiraApplication();
        services.AddMiraInfrastructure(Paths);

        services.AddSerilog(Logger, dispose: false);
        services.AddProblemDetails();
        services.AddExceptionHandler<MiraExceptionHandler>();
        services.Configure<JsonOptions>(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

        Options.ConfigureServices?.Invoke(services);
    }

    /// <summary>Middleware common to every host.</summary>
    public void UseCommonPipeline(WebApplication app)
    {
        app.UseExceptionHandler();
        app.Use(async (context, next) =>
        {
            // Correlation id for log tracing (NFR-MNT-006); also returned to clients for support.
            context.Response.Headers["X-Correlation-Id"] = context.TraceIdentifier;
            using (LogContext.PushProperty("CorrelationId", context.TraceIdentifier))
            {
                await next(context);
            }
        });
        app.UseSerilogRequestLogging(o =>
        {
            o.GetLevel = (ctx, _, ex) => ex is not null || ctx.Response.StatusCode >= 500
                ? Serilog.Events.LogEventLevel.Error
                : ctx.Request.Path.StartsWithSegments("/api/v1/health") || ctx.Request.Path.StartsWithSegments("/api/v1/server/status")
                    ? Serilog.Events.LogEventLevel.Verbose
                    : Serilog.Events.LogEventLevel.Information;
        });
    }

    public ILoggerFactory CreateLoggerFactory() => LoggerFactory.Create(b => b.AddSerilog(Logger));
}
