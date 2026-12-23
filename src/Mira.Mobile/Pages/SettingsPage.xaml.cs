using Mira.Mobile.Core;

namespace Mira.Mobile.Pages;

public partial class SettingsPage : HudPage
{
    private readonly AppSettings _settings;
    private readonly IMediaSource _media;
    private readonly IBackupScheduler _scheduler;
    private readonly BackupEngine _engine;
    private readonly AppUpdater _updater;
    private readonly UpdateActions _updateActions;
    private bool _checkingUpdate;
    private string? _updateMessage;
    private string _remoteAddress = "";
    private string? _shownRemoteHost;
    private bool _loading;
    private bool _isPaired, _needsMediaAccess, _needsDocumentAccess, _hasTestResult, _isTesting;
    private string _serverName = "", _serverAddresses = "", _fingerprint = "", _deviceLine = "", _mediaAccessText = "", _documentAccessText = "", _testResult = "";
    private Color _mediaAccessColor = Colors.White, _documentAccessColor = Colors.White, _testColor = Colors.White;

    public SettingsPage(AppSettings settings, IMediaSource media, IBackupScheduler scheduler, BackupEngine engine,
        AppUpdater updater, UpdateActions updateActions)
    {
        _updater = updater;
        _updateActions = updateActions;
        _settings = settings;
        _media = media;
        _scheduler = scheduler;
        _engine = engine;
        InitializeComponent();
    }

    public bool BackupEnabled { get => _settings.BackupEnabled; set => Update(() => _settings.BackupEnabled = value); }
    public bool IncludePhotos { get => _settings.IncludePhotos; set => Update(() => _settings.IncludePhotos = value); }
    public bool IncludeVideos { get => _settings.IncludeVideos; set => Update(() => _settings.IncludeVideos = value); }

    public bool IncludeDocuments
    {
        get => _settings.IncludeDocuments;
        set
        {
            var turnedOn = value && !_loading && !_settings.IncludeDocuments;
            Update(() => _settings.IncludeDocuments = value);
            if (turnedOn && !_media.HasDocumentAccess)
            {
                Dispatcher.Dispatch(() => AskForDocumentAccess());
            }
        }
    }
    public bool WifiOnly { get => _settings.WifiOnly; set => Update(() => _settings.WifiOnly = value); }
    public bool ChargingOnly { get => _settings.ChargingOnly; set => Update(() => _settings.ChargingOnly = value); }

    public bool IsPaired { get => _isPaired; set => Set(ref _isPaired, value); }
    public string PairButtonText => IsPaired ? "PAIR AGAIN" : "PAIR WITH PC";
    public string ServerName { get => _serverName; set => Set(ref _serverName, value); }
    public string ServerAddresses { get => _serverAddresses; set => Set(ref _serverAddresses, value); }
    public string RemoteAddress { get => _remoteAddress; set => Set(ref _remoteAddress, value); }
    public string Fingerprint { get => _fingerprint; set => Set(ref _fingerprint, value); }
    public string DeviceLine { get => _deviceLine; set => Set(ref _deviceLine, value); }
    public bool NeedsMediaAccess { get => _needsMediaAccess; set => Set(ref _needsMediaAccess, value); }
    public string MediaAccessText { get => _mediaAccessText; set => Set(ref _mediaAccessText, value); }
    public Color MediaAccessColor { get => _mediaAccessColor; set => Set(ref _mediaAccessColor, value); }
    public bool NeedsDocumentAccess { get => _needsDocumentAccess; set => Set(ref _needsDocumentAccess, value); }
    public string DocumentAccessText { get => _documentAccessText; set => Set(ref _documentAccessText, value); }
    public Color DocumentAccessColor { get => _documentAccessColor; set => Set(ref _documentAccessColor, value); }
    public string TestResult { get => _testResult; set => Set(ref _testResult, value); }
    public bool HasTestResult { get => _hasTestResult; set => Set(ref _hasTestResult, value); }
    public Color TestColor { get => _testColor; set => Set(ref _testColor, value); }
    public bool IsNotTesting => !_isTesting;
    public string VersionText => $"MIRA FOR ANDROID {AppInfo.Current.VersionString}";

    public bool HasUpdate => _updater.Available is not null;
    public string UpdateNotes => _updater.Available?.Notes ?? "";
    public bool IsNotCheckingUpdate => !_checkingUpdate;
    public bool AutoCheckUpdates { get => _updater.AutoCheck; set => _updater.AutoCheck = value; }
    public string UpdateText => _checkingUpdate ? "Checking…"
        : _updater.Available is { } update ? UpdateActions.Describe(update)
        : _updateMessage ?? $"Installed version: {AppInfo.Current.VersionString}";

    private void Update(Action apply)
    {
        if (_loading)
        {
            return;
        }

        apply();
        _scheduler.Schedule(_settings); // Wi-Fi/charging become WorkManager constraints
        RequestRefresh();
    }

    protected override void Subscribe()
    {
        _settings.Changed += RequestRefresh;
        _updater.Changed += RequestRefresh;
        if (Window is { } window)
        {
            window.Resumed += OnWindowResumed; // back from Android's "All files access" screen
        }
    }

    protected override void Unsubscribe()
    {
        _settings.Changed -= RequestRefresh;
        _updater.Changed -= RequestRefresh;
        if (Window is { } window)
        {
            window.Resumed -= OnWindowResumed;
        }
    }

    private void OnWindowResumed(object? sender, EventArgs e) => RequestRefresh();

    protected override Task RefreshAsync()
    {
        _loading = true;
        try
        {
            OnPropertyChanged(nameof(BackupEnabled));
            OnPropertyChanged(nameof(IncludePhotos));
            OnPropertyChanged(nameof(IncludeVideos));
            OnPropertyChanged(nameof(IncludeDocuments));
            OnPropertyChanged(nameof(WifiOnly));
            OnPropertyChanged(nameof(ChargingOnly));
        }
        finally
        {
            _loading = false;
        }

        ShowUpdate();
        var c = _settings.Connection;
        IsPaired = c is not null;
        OnPropertyChanged(nameof(PairButtonText));
        ServerName = c?.ServerName ?? "Not paired";
        ServerAddresses = c is null ? "" : string.Join("  ", c.HostsInOrder.Select(h => $"{h}:{c.Port}"));
        if (_shownRemoteHost != c?.RemoteHost) // don't overwrite what the user is typing
        {
            _shownRemoteHost = c?.RemoteHost;
            RemoteAddress = _shownRemoteHost ?? "";
        }

        Fingerprint = c is null ? "" : Pinning.Display(c.Fingerprint);
        DeviceLine = c is null ? "" : $"This phone is \"{c.DeviceName}\", paired {c.PairedAt.ToLocalTime():d MMM yyyy}.";

        var access = _media.HasMediaAccess;
        NeedsMediaAccess = !access;
        MediaAccessText = access ? "Photo and video access: allowed" : "Photo and video access: not allowed. MIRA can't find new media.";
        MediaAccessColor = access ? Color.FromArgb("#8CC7D3") : Color.FromArgb("#FFB300");

        var documents = _media.HasDocumentAccess;
        NeedsDocumentAccess = _settings.IncludeDocuments && !documents;
        DocumentAccessText = documents ? "All files access: allowed" : "All files access: not allowed. MIRA can't find your documents.";
        DocumentAccessColor = documents ? Color.FromArgb("#8CC7D3") : Color.FromArgb("#FFB300");
        return Task.CompletedTask;
    }

    private async void OnAllowMediaClicked(object? sender, EventArgs e)
    {
        if (!await _media.RequestMediaAccessAsync())
        {
            await DisplayAlertAsync("Photo access needed",
                "Open Android Settings › Apps › MIRA › Permissions and allow Photos and videos (\"Allow all\" backs up everything).", "OK");
            AppInfo.Current.ShowSettingsUI();
        }

        RequestRefresh();
    }

    private void OnAllowDocumentsClicked(object? sender, EventArgs e) => AskForDocumentAccess();

    /// <summary>Explains the permission first: Android shows a bare system switch with no context.</summary>
    private async void AskForDocumentAccess()
    {
        if (!await DisplayAlertAsync("Allow All files access",
                "To find documents anywhere on this phone, MIRA needs \"All files access\". Android opens a settings screen: " +
                "turn on \"Allow access to manage all files\", then come back. MIRA only reads files to back them up to your PC.",
                "Continue", "Not now"))
        {
            return;
        }

        if (await _media.RequestDocumentAccessAsync())
        {
            RequestRefresh();
        }
    }

    private async void OnScanClicked(object? sender, EventArgs e)
    {
        var added = await _engine.ScanAsync(CancellationToken.None, force: true);
        await DisplayAlertAsync("Scan complete", added == 0 ? "No new files found." : $"Queued {added} new item(s) for backup.", "OK");
        if (added > 0)
        {
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
    }

    /// <summary>Connection test (SRS §5.1 mobile item 5, FR-CON-001).</summary>
    private async void OnTestClicked(object? sender, EventArgs e)
    {
        if (_settings.Connection is not { } c || await _settings.GetTokenAsync() is not { } token)
        {
            return;
        }

        _isTesting = true;
        OnPropertyChanged(nameof(IsNotTesting));
        TestResult = "Testing…";
        TestColor = Color.FromArgb("#8CC7D3");
        HasTestResult = true;
        try
        {
            using var client = new MiraClient(c, token, _settings.SetPreferredHost);
            var started = DateTime.UtcNow;
            var status = await client.GetStatusAsync(CancellationToken.None);
            _settings.LearnHosts(status.Addresses);
            var ms = (int)(DateTime.UtcNow - started).TotalMilliseconds;
            TestResult = status.AcceptingUploads
                ? $"Connected to {client.ActiveHost} in {ms} ms. The server is accepting backups."
                : $"Connected, but the server can't accept backups: {status.Storage.Message}";
            TestColor = status.AcceptingUploads ? Color.FromArgb("#00FFA3") : Color.FromArgb("#FFB300");
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException)
        {
            TestResult = ex is MiraApiException { Code: "DEVICE_UNAUTHORIZED" }
                ? "This phone's access was removed on the PC. Pair again."
                : ex.Message;
            TestColor = Color.FromArgb("#FF3D3D");
        }
        finally
        {
            _isTesting = false;
            OnPropertyChanged(nameof(IsNotTesting));
        }
    }

    private async void OnSaveRemoteClicked(object? sender, EventArgs e)
    {
        var host = RemoteAddress.Trim();
        if (host.Length > 0 && Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            await DisplayAlertAsync("Check the address", "Enter only a name or IP address, without https:// or a port.", "OK");
            return;
        }

        _settings.SetRemoteHost(host.Length == 0 ? null : host);
        await DisplayAlertAsync("Saved", host.Length == 0
            ? "The address was removed."
            : "To check it, turn off Wi-Fi, turn on your VPN and tap Test connection.", "OK");
    }

    private void ShowUpdate()
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateNotes));
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(IsNotCheckingUpdate));
    }

    private async void OnCheckUpdateClicked(object? sender, EventArgs e)
    {
        _checkingUpdate = true;
        ShowUpdate();
        try
        {
            await _updater.CheckAsync(CancellationToken.None);
            _updateMessage = $"You have the latest version ({AppInfo.Current.VersionString}).";
        }
        catch (Updates.UpdateException ex)
        {
            _updateMessage = ex.Message;
        }
        finally
        {
            _checkingUpdate = false;
            ShowUpdate();
        }
    }

    private async void OnUpdateClicked(object? sender, EventArgs e) => await _updateActions.InstallAsync(this, Downloads);

    private async void OnPairClicked(object? sender, EventArgs e) => await Shell.Current.GoToAsync("pair");

    private async void OnForgetClicked(object? sender, EventArgs e)
    {
        if (await DisplayAlertAsync("Unpair this phone?",
                "Backups stop until you pair again. Files already backed up stay on the PC. Also remove this phone under Devices on the PC.",
                "Unpair", "Cancel"))
        {
            _engine.CancelRun();
            _settings.ForgetServer();
            _scheduler.Cancel();
            HasTestResult = false;
        }
    }
}
