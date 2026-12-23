using Mira.Mobile.Core;

namespace Mira.Mobile;

public partial class App : Application
{
    private readonly AppShell _shell;
    private readonly AppSettings _settings;
    private readonly IBackupScheduler _scheduler;
    private readonly BackupEngine _engine;
    private readonly AppUpdater _updater;

    public App(AppShell shell, AppSettings settings, IBackupScheduler scheduler, BackupEngine engine, AppUpdater updater)
    {
        InitializeComponent();
        UserAppTheme = AppTheme.Dark;
        _shell = shell;
        _settings = settings;
        _scheduler = scheduler;
        _engine = engine;
        _updater = updater;
    }

    protected override Window CreateWindow(IActivationState? activationState) => new(_shell) { Title = "MIRA" };

    protected override void OnStart()
    {
        _scheduler.Schedule(_settings);
        StartForegroundRun();
        CheckForUpdate();
    }

    protected override void OnResume()
    {
        StartForegroundRun();
        CheckForUpdate();
    }

    private void CheckForUpdate() => _ = Task.Run(async () =>
    {
        try
        {
            await _updater.CheckIfDueAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Update check failed: {ex}");
        }
    });

    /// <summary>While the app is open, back up immediately instead of waiting for WorkManager.</summary>
    public void StartForegroundRun(bool manual = false)
    {
        if (_settings.Connection is null || (!manual && !_settings.BackupEnabled))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.RunAsync(manual, budget: null, CancellationToken.None);
            }
            catch (Exception)
            {
                // Failures are reported through the engine state; nothing to do here.
            }
        });
    }
}
