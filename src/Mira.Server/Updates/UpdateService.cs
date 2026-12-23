using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mira.Application.Common;
using Mira.Updates;

namespace Mira.Server.Updates;

/// <summary>Turns on in-app updates. Left out by tests and development builds, which must not replace their own files.</summary>
public sealed class UpdateOptions
{
    /// <summary>The folder that holds MIRA.exe.</summary>
    public required string InstallDirectory { get; init; }

    public string Releases { get; init; } = UpdateFeed.DefaultReleases;
    public string PublicKeyPem { get; init; } = UpdateFeed.ReleaseKey;
    public string CurrentVersion { get; init; } = MiraHost.Version;
}

public enum UpdateState
{
    Disabled,
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Installing,
    Failed,
}

public sealed record UpdateStatusDto(
    UpdateState State,
    string CurrentVersion,
    string? AvailableVersion,
    string? Notes,
    long? SizeBytes,
    double Progress,
    string? Error,
    DateTime? CheckedAt,
    bool AutoCheck,
    UpdateResult? LastResult);

/// <summary>Finds, downloads and stages new versions. The desktop shell then closes MIRA and swaps the files.</summary>
public sealed class UpdateService : IAsyncDisposable
{
    private sealed record Settings(bool AutoCheck = true);

    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private readonly UpdateOptions? _options;
    private readonly string _settingsPath;
    private readonly ILogger _logger;
    private readonly HttpClient _http = new();
    private readonly UpdateFeed? _feed;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private Settings _settings = new();
    private UpdateManifest? _manifest;
    private UpdateStatusDto _status;
    private Task _work = Task.CompletedTask;
    private Task _background = Task.CompletedTask;

    internal UpdateService(UpdateOptions? options, string dataDirectory, ILogger logger)
    {
        _options = options;
        _logger = logger;
        _settingsPath = Path.Combine(dataDirectory, "updates.json");
        _status = new UpdateStatusDto(UpdateState.Disabled, options?.CurrentVersion ?? MiraHost.Version, null, null, null, 0, null, null, false, null);
        if (options is null)
        {
            return;
        }

        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MIRA-updater");
        _feed = new UpdateFeed(_http, new Uri(options.Releases), options.PublicKeyPem);
        LoadSettings();
        _status = _status with
        {
            State = UpdateState.Idle,
            AutoCheck = _settings.AutoCheck,
            LastResult = UpdateInstaller.ReadResult(options.InstallDirectory),
        };
    }

    /// <summary>Raised with the staged folder when a verified update is ready. MIRA must close for it to be applied.</summary>
    public event Action<string>? ReadyToInstall;

    public UpdateStatusDto Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>Call once MIRA is running: clears the previous update's leftovers and starts the daily check.</summary>
    internal void Start()
    {
        if (_options is not null)
        {
            _background = Task.Run(BackgroundAsync);
        }
    }

    /// <summary>Looks for a newer version. A check the owner didn't ask for stays silent when it fails.</summary>
    public async Task CheckAsync(bool manual, CancellationToken ct)
    {
        UpdateStatusDto before;
        lock (_gate)
        {
            if (_feed is null || _status.State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing)
            {
                return;
            }

            before = _status;
            _status = _status with { State = UpdateState.Checking, Error = null };
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            var latest = await _feed.GetLatestAsync(linked.Token);
            var offer = latest is { Windows: not null } && latest.IsNewerThan(before.CurrentVersion) ? latest : null;
            lock (_gate)
            {
                _manifest = offer;
                _status = _status with
                {
                    State = offer is null ? UpdateState.UpToDate : UpdateState.Available,
                    AvailableVersion = offer?.Version,
                    Notes = offer?.Notes,
                    SizeBytes = offer?.Windows?.Size,
                    CheckedAt = DateTime.UtcNow,
                };
            }

            _logger.LogInformation("Update check: {Result}", offer is null ? "up to date" : $"version {offer.Version} is available");
        }
        catch (Exception ex)
        {
            Update(before with { Error = manual ? Describe(ex) : before.Error, State = manual && before.State != UpdateState.Available ? UpdateState.Failed : before.State });
            if (ex is OperationCanceledException)
            {
                return;
            }

            _logger.LogWarning("Update check failed: {Message}", ex.Message);
        }
    }

    /// <summary>Starts downloading the available version and returns at once; progress is in <see cref="Status"/>.</summary>
    public void BeginInstall()
    {
        lock (_gate)
        {
            if (_status.State is UpdateState.Downloading or UpdateState.Installing)
            {
                return;
            }

            if (_manifest is null || _options is null || _feed is null)
            {
                throw MiraException.Validation("There is no update to install. Check for updates first.");
            }

            var manifest = _manifest;
            _status = _status with { State = UpdateState.Downloading, Progress = 0, Error = null, LastResult = null };
            _work = Task.Run(() => InstallAsync(_options, _feed, manifest));
        }
    }

    public void SetAutoCheck(bool enabled)
    {
        if (_options is null)
        {
            return;
        }

        lock (_gate)
        {
            _settings = _settings with { AutoCheck = enabled };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings));
            _status = _status with { AutoCheck = enabled };
        }
    }

    /// <summary>The shell could not start the installer; MIRA keeps running on the current version.</summary>
    public void ReportInstallFailure(string message) => Fail(message);

    private async Task InstallAsync(UpdateOptions options, UpdateFeed feed, UpdateManifest manifest)
    {
        try
        {
            var work = UpdateInstaller.WorkDirectory(options.InstallDirectory);
            Directory.CreateDirectory(work); // fails early when the folder is read-only
            var package = Path.Combine(work, "package.zip");
            await feed.DownloadAsync(manifest, manifest.Windows!, package, new InlineProgress(p =>
            {
                lock (_gate)
                {
                    _status = _status with { Progress = p };
                }
            }), _stopping.Token);

            lock (_gate)
            {
                _status = _status with { State = UpdateState.Installing, Progress = 1 };
            }

            var staged = UpdateInstaller.Stage(package, options.InstallDirectory);
            File.Delete(package);
            _logger.LogInformation("Update {Version} is staged; closing to install it", manifest.Version);
            if (ReadyToInstall is not { } ready)
            {
                throw new UpdateException("This copy of MIRA can't replace its own files.");
            }

            ready(staged);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update to {Version} failed", manifest.Version);
            Fail(Describe(ex));
        }
    }

    private async Task BackgroundAsync()
    {
        try
        {
            // The installer process that started this copy may need a moment to exit.
            for (var i = 0; i < 20 && !UpdateInstaller.TryCleanUp(_options!.InstallDirectory); i++)
            {
                await Task.Delay(500, _stopping.Token);
            }

            await Task.Delay(FirstCheckDelay, _stopping.Token);
            while (true)
            {
                if (Status is { AutoCheck: true, State: not UpdateState.Available })
                {
                    await CheckAsync(manual: false, _stopping.Token);
                }

                await Task.Delay(CheckInterval, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Back to "available", so the owner can try again, with the reason.</summary>
    private void Fail(string message)
    {
        lock (_gate)
        {
            _status = _status with { State = _manifest is null ? UpdateState.Failed : UpdateState.Available, Progress = 0, Error = message };
        }
    }

    private void Update(UpdateStatusDto status)
    {
        lock (_gate)
        {
            _status = status with { AutoCheck = _settings.AutoCheck };
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        UpdateException => ex.Message,
        UnauthorizedAccessException => "MIRA can't write to its own folder. Move the MIRA folder somewhere writable, such as Documents, or update by hand.",
        InvalidDataException => "The update package is not valid, so it wasn't installed.",
        _ => $"The update failed: {ex.Message}",
    };

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath)) ?? new Settings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("updates.json could not be read; using defaults: {Message}", ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await Task.WhenAny(Task.WhenAll(_background, _work), Task.Delay(TimeSpan.FromSeconds(5)));
        _http.Dispose();
    }

    /// <summary>Reports on the calling thread, so progress can't arrive after the download has ended.</summary>
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
