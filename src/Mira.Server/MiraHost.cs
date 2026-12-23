using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Infrastructure.Persistence;
using Mira.Server.Hosting;
using Serilog.Extensions.Logging;

namespace Mira.Server;

/// <summary>
/// The embedded MIRA server. Owns two in-process Kestrel hosts:
/// <list type="bullet">
/// <item>Admin host: loopback HTTP, serves the desktop UI and owner API, runs background work. Lives as long as the app.</item>
/// <item>Device host: HTTPS on the LAN for paired phones. Can be stopped/restarted from the UI (FR-SRV-006).</item>
/// </list>
/// </summary>
public sealed class MiraHost : IAsyncDisposable
{
    private readonly MiraHostOptions _options;
    private MiraRuntime? _runtime;
    private WebApplication? _admin;
    private Serilog.Core.Logger? _logger;
    private Microsoft.Extensions.Logging.ILogger? _log;
    private SerilogLoggerFactory? _loggerFactory;

    public MiraHost(MiraHostOptions options)
    {
        _options = options;
    }

    public static string Version { get; } =
        typeof(MiraHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public bool IsStarted => _admin is not null;

    /// <summary>Host logger (file + debug), available after <see cref="StartAsync"/> begins.</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger => _log;
    public Uri AdminBaseUri { get; private set; } = null!;
    public string AdminToken => Runtime.AdminToken;
    public DeviceApiServer DeviceApi => Runtime.DeviceApi;
    public Updates.UpdateService Updates => Runtime.Updates;
    public StorageState Storage => Runtime.Storage;
    public MiraPaths Paths => Runtime.Paths;

    /// <summary>For tests that run a background job directly.</summary>
    internal IServiceProvider AdminServices => _admin!.Services;
    public string CertificateFingerprint => Runtime.CertificateFingerprint;

    private MiraRuntime Runtime => _runtime ?? throw new InvalidOperationException("MIRA has not been started.");

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_admin is not null)
        {
            return;
        }

        var paths = new MiraPaths(_options.DataDirectory);
        paths.EnsureCreated();
        _logger = (Serilog.Core.Logger)MiraLogging.Create(paths, _options.EnableFileLogging, _options.EnableApiDocs);
        var loggerFactory = _loggerFactory = new SerilogLoggerFactory(_logger);
        _log = loggerFactory.CreateLogger("Mira.Host");
        _log.LogInformation("MIRA {Version} starting. Data directory: {DataDirectory}", Version, paths.DataDirectory);

        try
        {
            var certificate = _options.Certificate ?? ServerCertificate.LoadOrCreate(paths.CertificatesDirectory, _log);
            _runtime = new MiraRuntime(_options, paths, _logger, certificate, _options.AdminToken ?? Crypto.NewToken());
            _runtime.DeviceApi = new DeviceApiServer(_runtime, loggerFactory.CreateLogger("Mira.DeviceApi"));
            _runtime.Updates = new Updates.UpdateService(_options.Updates, paths.DataDirectory, loggerFactory.CreateLogger("Mira.Updates"));

            var admin = AdminApiHost.Build(_runtime);
            await DatabaseArchive.ApplyStagedAsync(paths, _log, TimeSpan.FromSeconds(30), ct);

            // Migrate and reconcile before any request is accepted (FR-ADM-005, NFR-REL-002).
            await using (var scope = admin.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MiraDbContext>();
                await DatabaseInitializer.InitializeAsync(db, _log, ct);
                await scope.ServiceProvider.GetRequiredService<StorageService>().RefreshStatusAsync(ct);
                var recovered = await scope.ServiceProvider.GetRequiredService<UploadService>().RecoverInterruptedFinalizationsAsync(ct);
                if (recovered > 0)
                {
                    _log.LogWarning("Reconciled {Count} upload(s) interrupted during finalization", recovered);
                }
            }

            await admin.StartAsync(ct);
            _admin = admin;
            AdminBaseUri = new Uri(admin.Urls.First());
            _log.LogInformation("Admin host listening on {Url}", AdminBaseUri);

            await _runtime.DeviceApi.StartAsync(ct);
            _runtime.Updates.Start();
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "MIRA failed to start");
            await StopAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>Graceful shutdown: stop accepting devices, finish in-flight work, flush logs (FR-SRV-007).</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_runtime?.Updates is { } updates)
        {
            await updates.DisposeAsync();
        }

        if (_runtime?.DeviceApi is { } deviceApi)
        {
            await deviceApi.StopAsync(ct);
        }

        if (_admin is { } admin)
        {
            _admin = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await admin.StopAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _log?.LogWarning("Admin host did not stop within the timeout");
            }

            await admin.DisposeAsync();
        }

        if (_logger is { } logger)
        {
            _log?.LogInformation("MIRA stopped");
            _logger = null;
            _loggerFactory?.Dispose();
            _loggerFactory = null;
            await logger.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
