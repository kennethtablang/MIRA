using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Common;

namespace Mira.Server;

/// <summary>Everything needed to start the embedded server inside the desktop process (or a test).</summary>
public sealed class MiraHostOptions
{
    public const int DefaultDeviceApiPort = 47443;

    /// <summary>MIRA working data: database, logs, certificates. Never the backup-content destination.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>HTTPS port that paired mobile devices connect to (all interfaces).</summary>
    public int DeviceApiPort { get; init; } = DefaultDeviceApiPort;

    /// <summary>Interface for the device API. Null listens on all interfaces (needed for phones); tests use loopback.</summary>
    public System.Net.IPAddress? DeviceApiListenAddress { get; init; }

    /// <summary>Loopback port for the desktop UI and admin API. 0 picks a free port at each launch.</summary>
    public int AdminPort { get; init; }

    /// <summary>Folder containing the built React UI (index.html). Null or missing shows a placeholder page.</summary>
    public string? UiRootPath { get; init; }

    /// <summary>Vite dev-server origin allowed to call the admin API during development (CORS).</summary>
    public string? UiDevServerOrigin { get; init; }

    /// <summary>Expose OpenAPI documents and Swagger UI (NFR-MNT-005: during development).</summary>
    public bool EnableApiDocs { get; init; }

    /// <summary>Admin token; generated per launch when null. Injected into the desktop WebView only.</summary>
    public string? AdminToken { get; init; }

    /// <summary>Overrides the persisted self-signed device API certificate (tests).</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Write logs to files under the data directory.</summary>
    public bool EnableFileLogging { get; init; } = true;

    /// <summary>Windows integration for the dashboard: folder picker, opening files, startup settings.</summary>
    public IDesktopShell? Shell { get; init; }

    /// <summary>In-app updates (portable installations). Null turns them off.</summary>
    public Updates.UpdateOptions? Updates { get; init; }

    public Action<UploadOptions>? ConfigureUploads { get; init; }
    public Action<StorageOptions>? ConfigureStorage { get; init; }
    public Action<PairingOptions>? ConfigurePairing { get; init; }

    /// <summary>Last-chance service overrides, applied to every host (used by tests to fake volumes).</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }
}
