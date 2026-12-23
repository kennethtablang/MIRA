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

    public HomePage(AppSettings settings, UploadQueue queue, BackupEngine engine, IMediaSource media, IBackupScheduler scheduler,
        IBackupNotifications notifications, AppUpdater updater, UpdateActions updateActions)
    {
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
    }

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
