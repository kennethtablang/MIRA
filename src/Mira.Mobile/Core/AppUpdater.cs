using System.Reflection;
using Mira.Updates;

namespace Mira.Mobile.Core;

/// <summary>Hands a downloaded APK to Android, which checks the signing key and asks the user to confirm.</summary>
public interface IPackageInstaller
{
    /// <summary>True when the user has let MIRA install apps ("Install unknown apps").</summary>
    bool IsAllowed { get; }

    /// <summary>Opens the system screen with that switch.</summary>
    void OpenPermissionScreen();

    Task InstallAsync(string apkPath);
}

/// <summary>Finds new versions of this app on MIRA's GitHub releases page and downloads them on request.</summary>
public sealed class AppUpdater
{
    private const string AutoCheckKey = "updates.auto";
    private const string LastCheckKey = "updates.last-check";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    /// <summary>Set with -p:MiraUpdateFeed=... to test the updater. Updates still need the release key's signature.</summary>
    private static readonly string Releases =
        typeof(AppUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MiraUpdateFeed")?.Value
        ?? UpdateFeed.DefaultReleases;

    private readonly UpdateFeed _feed;
    private readonly SemaphoreSlim _checking = new(1, 1);

    public AppUpdater()
    {
        // Android's own handler refuses plain http, which only a local test feed uses.
        var http = Releases.StartsWith("http:", StringComparison.Ordinal) ? new HttpClient(new SocketsHttpHandler()) : new HttpClient();
        http.Timeout = Timeout.InfiniteTimeSpan; // the feed has its own stall timeout
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MIRA-updater");
        _feed = new UpdateFeed(http, new Uri(Releases), UpdateFeed.ReleaseKey);
    }

    public event Action? Changed;

    /// <summary>The newer version on offer, if any.</summary>
    public UpdateManifest? Available { get; private set; }

    public bool AutoCheck
    {
        get => Preferences.Get(AutoCheckKey, true);
        set => Preferences.Set(AutoCheckKey, value);
    }

    private static string Folder => Path.Combine(FileSystem.CacheDirectory, "updates");

    /// <summary>At most one silent check a day, when the app is opened.</summary>
    public async Task CheckIfDueAsync()
    {
        var last = Preferences.Get(LastCheckKey, DateTime.MinValue);
        if (!AutoCheck || (Available is not null) || (DateTime.UtcNow - last < CheckInterval && last <= DateTime.UtcNow))
        {
            return;
        }

        try
        {
            await CheckAsync(CancellationToken.None);
        }
        catch (UpdateException)
        {
            // No internet: try again the next time the app is opened.
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        await _checking.WaitAsync(ct);
        try
        {
            var latest = await _feed.GetLatestAsync(ct);
            Available = latest is { Android: not null } && latest.IsNewerThan(AppInfo.Current.VersionString) ? latest : null;
            Preferences.Set(LastCheckKey, DateTime.UtcNow);
            if (Available is null && Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true); // the APK that installed this version
            }
        }
        finally
        {
            _checking.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>Downloads the available version and checks it against the signed release information.</summary>
    public async Task<string> DownloadAsync(IProgress<double> progress, CancellationToken ct)
    {
        var update = Available ?? throw new UpdateException("There is no update to install.");
        var path = Path.Combine(Folder, update.Android!.File);
        await _feed.DownloadAsync(update, update.Android, path, progress, ct);
        return path;
    }
}
