using System.Collections.ObjectModel;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

/// <summary>Home / Backup overview (SRS §5.1 mobile item 1).</summary>
public partial class HomePage : HudPage
{
    private static readonly Color Ok = Color.FromArgb("#00FFA3");
    private static readonly Color Warn = Color.FromArgb("#FFB300");
    private static readonly Color Bad = Color.FromArgb("#FF3D3D");
    private static readonly Color Idle = Color.FromArgb("#8CC7D3");

    private readonly AppSettings _settings;
    private readonly UploadQueue _queue;
    private readonly BackupEngine _engine;
    private readonly IMediaSource _media;
    private readonly IBackupScheduler _scheduler;
    private readonly IBackupNotifications _notifications;

    private bool _isPaired, _isRunning, _hasNotice, _needsMediaAccess, _backupEnabled;
    private string _linkText = "OFFLINE", _serverName = "", _serverAddress = "", _activityTitle = "", _activityDetail = "", _notice = "";
    private string _pendingCount = "0", _pendingSize = "", _lastBackup = "never", _completedCount = "0", _attentionCount = "0", _pauseText = "PAUSE ALL";
    private Color _linkColor = Idle, _noticeColor = Idle, _attentionColor = Idle;
    private double _activityProgress;
    private bool _hasPaused, _hasUpdate;
    private string _updateText = "";
    private readonly AppUpdater _updater;
    private readonly UpdateActions _updateActions;
    private readonly RemoteLibrary _library;
    private readonly FileActions _actions;
    private readonly IVideoPlayer _player;
    private (Guid? Pc, DateTime? Backup, DateTime Day)? _photosFor;
    private DateTime _photosTriedAt;
    private bool _loadingPhotos, _viewerOpen;
    private string _headline = "", _headlineDetail = "";
    private Color _headlineColor = Idle;

    public HomePage(AppSettings settings, UploadQueue queue, BackupEngine engine, IMediaSource media, IBackupScheduler scheduler,
        IBackupNotifications notifications, AppUpdater updater, UpdateActions updateActions, RemoteLibrary library, FileActions actions, IVideoPlayer player)
    {
        _library = library;
        _actions = actions;
        _player = player;
        _updater = updater;
        _updateActions = updateActions;
        _notifications = notifications;
        _settings = settings;
        _queue = queue;
        _engine = engine;
        _media = media;
        _scheduler = scheduler;
        InitializeComponent();
    }

    public bool IsPaired { get => _isPaired; set { if (Set(ref _isPaired, value)) OnPropertyChanged(nameof(IsUnpaired)); } }
    public bool HasUpdate { get => _hasUpdate; set => Set(ref _hasUpdate, value); }
    public string UpdateText { get => _updateText; set => Set(ref _updateText, value); }
    public bool IsUnpaired => !_isPaired;
    public bool IsRunning { get => _isRunning; set { if (Set(ref _isRunning, value)) OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !_isRunning;
    public string LinkText { get => _linkText; set => Set(ref _linkText, value); }
    public Color LinkColor { get => _linkColor; set => Set(ref _linkColor, value); }
    public string ServerName { get => _serverName; set => Set(ref _serverName, value); }
    public string ServerAddress { get => _serverAddress; set => Set(ref _serverAddress, value); }
    public string ActivityTitle { get => _activityTitle; set => Set(ref _activityTitle, value); }
    public string ActivityDetail { get => _activityDetail; set => Set(ref _activityDetail, value); }
    public double ActivityProgress { get => _activityProgress; set => Set(ref _activityProgress, value); }
    public string Notice { get => _notice; set => Set(ref _notice, value); }
    public bool HasNotice { get => _hasNotice; set => Set(ref _hasNotice, value); }
    public Color NoticeColor { get => _noticeColor; set => Set(ref _noticeColor, value); }
    public string PendingCount { get => _pendingCount; set => Set(ref _pendingCount, value); }
    public string PendingSize { get => _pendingSize; set => Set(ref _pendingSize, value); }
    public string LastBackup { get => _lastBackup; set => Set(ref _lastBackup, value); }
    public string CompletedCount { get => _completedCount; set => Set(ref _completedCount, value); }
    public string AttentionCount { get => _attentionCount; set => Set(ref _attentionCount, value); }
    public Color AttentionColor { get => _attentionColor; set => Set(ref _attentionColor, value); }
    public string PauseText { get => _pauseText; set => Set(ref _pauseText, value); }
    public bool NeedsMediaAccess { get => _needsMediaAccess; set => Set(ref _needsMediaAccess, value); }

    public string Headline { get => _headline; set => Set(ref _headline, value); }
    public string HeadlineDetail { get => _headlineDetail; set => Set(ref _headlineDetail, value); }
    public Color HeadlineColor { get => _headlineColor; set => Set(ref _headlineColor, value); }
    public ObservableCollection<LibraryRow> Memories { get; } = [];
    public ObservableCollection<LibraryRow> Recent { get; } = [];
    public bool HasMemories => Memories.Count > 0;
    public bool HasRecent => Recent.Count > 0;

    public bool BackupEnabled
    {
        get => _backupEnabled;
        set
        {
            if (Set(ref _backupEnabled, value) && _settings.BackupEnabled != value)
            {
                _settings.BackupEnabled = value; // FR-BKP-001
                _scheduler.Schedule(_settings);
                if (value)
                {
                    ((App)Application.Current!).StartForegroundRun();
                }
            }
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // Ask once, after pairing, when the reason is obvious: so backups can show their progress.
        if (_settings.Connection is not null)
        {
            try
            {
                await _notifications.RequestPermissionOnceAsync();
            }
            catch (Exception)
            {
                // Notifications are optional; backups work without them.
            }
        }
    }

    protected override void Subscribe()
    {
        _engine.StateChanged += OnEngineState;
        _queue.Changed += RequestRefresh;
        _settings.Changed += RequestRefresh;
        _updater.Changed += RequestRefresh;
    }

    protected override void Unsubscribe()
    {
        _engine.StateChanged -= OnEngineState;
        _queue.Changed -= RequestRefresh;
        _settings.Changed -= RequestRefresh;
        _updater.Changed -= RequestRefresh;
    }

    private void OnEngineState(EngineState _) => RequestRefresh();

    protected override async Task RefreshAsync()
    {
        HasUpdate = _updater.Available is not null;
        UpdateText = _updater.Available is { } update ? UpdateActions.Describe(update) : "";

        var connection = _settings.Connection;
        IsPaired = connection is not null;
        BackupEnabled = _settings.BackupEnabled;
        NeedsMediaAccess = !_media.HasMediaAccess && (_settings.IncludePhotos || _settings.IncludeVideos);
        ServerName = connection?.ServerName ?? "";
        ServerAddress = connection is null ? "" : $"{connection.PreferredHost ?? connection.Hosts.FirstOrDefault()}:{connection.Port}";

        var state = _engine.State;
        IsRunning = state.IsRunning;
        var blocked = _engine.LastBlocker;
        (LinkText, LinkColor) = connection is null ? ("NOT PAIRED", Idle)
            : _engine.NeedsRepair ? ("REVOKED", Bad)
            : state.IsRunning && state.Phase is not (RunPhase.Scanning or RunPhase.Connecting) ? ("ONLINE", Ok)
            : blocked is not null && state.NoticeIsError ? ("OFFLINE", Bad)
            : ("STANDBY", Idle);

        ActivityTitle = state.Phase switch
        {
            RunPhase.Idle => blocked is null ? "Idle" : "Waiting",
            RunPhase.Scanning => "Scanning library",
            RunPhase.Connecting => "Connecting",
            RunPhase.Hashing => state.CurrentFile ?? "Preparing",
            RunPhase.Uploading => state.CurrentFile ?? "Uploading",
            RunPhase.Verifying => state.CurrentFile ?? "Verifying",
            _ => "",
        };
        ActivityProgress = state.CurrentSize > 0 ? Math.Clamp((double)state.CurrentBytes / state.CurrentSize, 0, 1) : 0;
        ActivityDetail = state.Phase switch
        {
            RunPhase.Hashing => $"FINGERPRINTING {Format.Bytes(state.CurrentBytes)} / {Format.Bytes(state.CurrentSize)}",
            RunPhase.Uploading => $"SENT {Format.Bytes(state.CurrentBytes)} / {Format.Bytes(state.CurrentSize)}",
            RunPhase.Verifying => "SERVER VERIFYING SHA-256",
            _ => "",
        };
        Notice = state.Notice ?? blocked ?? "";
        HasNotice = Notice.Length > 0;
        NoticeColor = state.NoticeIsError ? Bad : Color.FromArgb("#8CC7D3");

        var summary = await _queue.SummaryAsync();
        PendingCount = summary.Pending.ToString("N0");
        PendingSize = summary.Pending > 0 ? Format.Bytes(summary.PendingBytes) : "all caught up";
        CompletedCount = summary.Completed.ToString("N0");
        AttentionCount = (summary.Failed + summary.Paused).ToString("N0");
        AttentionColor = summary.Failed > 0 ? Bad : summary.Paused > 0 ? Warn : Idle;
        LastBackup = Format.Ago(_settings.LastSuccessfulBackup);
        _hasPaused = summary.Paused > 0;
        PauseText = _hasPaused ? "RESUME" : "PAUSE ALL";

        // What is wrong or missing comes first; "all backed up" is only said when nothing is.
        (Headline, HeadlineColor) = _engine.NeedsRepair ? ("Pair again", Bad)
            : NeedsMediaAccess ? ("No access to photos", Warn)
            : summary.Failed > 0 ? ($"{summary.Failed:N0} failed", Bad)
            : state.IsRunning && summary.Pending > 0 ? ("Backing up", Idle)
            : summary.Paused > 0 ? ("Paused", Warn)
            : summary.Pending > 0 ? ($"{summary.Pending:N0} waiting", Warn)
            : !_settings.BackupEnabled ? ("Automatic backup is off", Warn)
            : _settings.LastSuccessfulBackup is null ? ("No backup yet", Idle)
            : ("All backed up", Ok);
        HeadlineDetail = (summary.Pending > 0 ? $"{summary.Pending:N0} file(s) to go, {Format.Bytes(summary.PendingBytes)}. " : "") +
                         (_settings.LastSuccessfulBackup is null ? "Tap Back up now to start." : $"Last backup {LastBackup}.");

        _ = LoadPhotosAsync();
    }

    /// <summary>Photos are an extra on this page: when the PC can't be reached they just keep what they showed.</summary>
    private async Task LoadPhotosAsync()
    {
        var wanted = (_settings.Connection?.DeviceId, _settings.LastSuccessfulBackup, DateTime.Today);
        // While a backup runs this is called often, and every file changes the last backup time.
        if (_loadingPhotos || _photosFor == wanted || DateTime.UtcNow - _photosTriedAt < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _loadingPhotos = true;
        _photosTriedAt = DateTime.UtcNow;
        try
        {
            if (_photosFor?.Pc != wanted.DeviceId)
            {
                Show(Memories, []);
                Show(Recent, []);
            }

            if (await _library.GetClientAsync() is not { } client)
            {
                return;
            }

            var recent = await client.ListFilesAsync(new LibraryQuery(Media: true, ByDateTaken: true), 1, 20, CancellationToken.None);
            Show(Recent, recent.Items.Where(i => i.Category is "Photo" or "Video").Select(i => new LibraryRow(i, _library)));
            try
            {
                Show(Memories, (await client.GetMemoriesAsync(CancellationToken.None)).Select(i => new LibraryRow(i, _library) { YearsAgo = Years(i) }));
            }
            catch (MiraApiException ex) when (ex.Code == "SERVER_TOO_OLD")
            {
            }

            _photosFor = wanted;
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException)
        {
            System.Diagnostics.Debug.WriteLine($"Home photos: {ex.Message}");
        }
        finally
        {
            _loadingPhotos = false;
        }

        static string Years(BackupItemDto item)
        {
            var years = DateTime.Today.Year - (item.OriginalCreatedAt ?? item.UploadedAt).ToLocalTime().Year;
            return years == 1 ? "1 year ago" : $"{years} years ago";
        }
    }

    private void Show(ObservableCollection<LibraryRow> list, IEnumerable<LibraryRow> rows)
    {
        list.Clear();
        foreach (var row in rows)
        {
            list.Add(row);
        }

        OnPropertyChanged(nameof(HasMemories));
        OnPropertyChanged(nameof(HasRecent));
    }

    private async void OnMemoriesTapped(object? sender, TappedEventArgs e) => await OpenAsync(Memories, e);

    private async void OnRecentTapped(object? sender, TappedEventArgs e) => await OpenAsync(Recent, e);

    private async Task OpenAsync(ObservableCollection<LibraryRow> list, TappedEventArgs e)
    {
        var rows = list.ToList(); // a refresh must not change what the viewer is swiping through
        if (_viewerOpen || e.Parameter is not LibraryRow row || rows.IndexOf(row) is not (>= 0 and var index))
        {
            return;
        }

        _viewerOpen = true;
        try
        {
            await Navigation.PushModalAsync(new ViewerPage(_library, _actions, _player, rows, index, () => Task.CompletedTask, () =>
            {
                _photosFor = null; // a photo was deleted
                _photosTriedAt = default;
            }));
        }
        finally
        {
            _viewerOpen = false;
        }
    }

    private async void OnAllPhotosClicked(object? sender, EventArgs e) => await Shell.Current.GoToAsync("//library");

    private async void OnUpdateClicked(object? sender, EventArgs e) => await _updateActions.InstallAsync(this, Downloads);

    private async void OnPairClicked(object? sender, EventArgs e) => await Shell.Current.GoToAsync("pair");

    private void OnBackupNowClicked(object? sender, EventArgs e) => ((App)Application.Current!).StartForegroundRun(manual: true);

    private async void OnPauseClicked(object? sender, EventArgs e)
    {
        if (_hasPaused)
        {
            await _engine.ResumeAllAsync();
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
        else
        {
            await _engine.PauseAllAsync();
        }
    }

    private async void OnAllowMediaClicked(object? sender, EventArgs e)
    {
        if (await _media.RequestMediaAccessAsync())
        {
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
        else
        {
            await DisplayAlertAsync("Photo access needed",
                "MIRA backs up the photos and videos in your gallery. Open Android Settings › Apps › MIRA › Permissions and allow Photos and videos.",
                "OK");
        }

        RequestRefresh();
    }
}
