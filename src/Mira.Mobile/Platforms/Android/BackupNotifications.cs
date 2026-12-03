using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Platforms.Android;

/// <summary>
/// Shows backup progress in the notification shade while files are uploading, whether the run started in the app
/// or in a WorkManager worker. Runs that find nothing to upload stay silent, so the hourly check never shows a
/// notification. When a run ends, the progress notification turns into a short summary.
/// </summary>
public sealed class AndroidBackupNotifications : IBackupNotifications
{
    private const string ProgressChannel = "backup-progress";
    private const string AlertChannel = "backup-alerts";
    internal const int ProgressId = 1001;
    private const int RepairId = 1002;
    private const string AskedKey = "notifications.asked";
    private const string RepairAlertedKey = "notifications.repair-alerted";
    private static readonly TimeSpan MinUpdateInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SuccessLingers = TimeSpan.FromMinutes(10);

    internal const string PauseAction = "app.mira.mobile.action.PAUSE";
    internal const string ResumeAction = "app.mira.mobile.action.RESUME";

    private readonly Lock _gate = new();
    private bool _showingProgress;
    private DateTime _lastUpdate;
    private (RunPhase Phase, string? File) _lastShown;

    public AndroidBackupNotifications(BackupEngine engine)
    {
        CreateChannels();
        engine.StateChanged += OnStateChanged;
        engine.RunCompleted += OnRunCompleted;
    }

    private static Context Context => global::Android.App.Application.Context;

    private static NotificationManagerCompat Manager => NotificationManagerCompat.From(Context)!;

    /// <summary>Set by the Pause button in the notification, so the paused run ends with a Resume button instead of vanishing.</summary>
    internal bool PausedFromNotification { get; set; }

    public bool CanNotify => Manager.AreNotificationsEnabled();

    public async Task<bool> RequestPermissionOnceAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || CanNotify || Preferences.Get(AskedKey, false))
        {
            return CanNotify;
        }

        Preferences.Set(AskedKey, true);
        await MainThread.InvokeOnMainThreadAsync(() => Permissions.RequestAsync<Permissions.PostNotifications>());
        return CanNotify;
    }

    private void OnStateChanged(EngineState state)
    {
        // Scanning and connecting happen on every hourly check; only real upload work is worth a notification.
        if (state.Phase is not (RunPhase.Hashing or RunPhase.Uploading or RunPhase.Verifying))
        {
            return;
        }

        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var changed = _lastShown != (state.Phase, state.CurrentFile);
            if (!changed && now - _lastUpdate < MinUpdateInterval)
            {
                return;
            }

            _lastUpdate = now;
            _lastShown = (state.Phase, state.CurrentFile);
            _showingProgress = true;
        }

        var title = state.FileCount > 0 ? $"Backing up {state.FileNumber} of {state.FileCount}" : "Backing up";
        var percent = state.CurrentSize > 0 ? (int)Math.Clamp(state.CurrentBytes * 100 / state.CurrentSize, 0, 100) : 0;
        var text = state.Phase switch
        {
            RunPhase.Hashing => $"Preparing {state.CurrentFile}",
            RunPhase.Verifying => $"Checking {state.CurrentFile} on the server",
            _ => $"{state.CurrentFile} · {Format.Bytes(state.CurrentBytes)} of {Format.Bytes(state.CurrentSize)}",
        };

        var builder = Build(ProgressChannel, title, text);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetSilent(true);
        builder.SetCategory(NotificationCompat.CategoryProgress);
        builder.SetProgress(100, percent, state.Phase == RunPhase.Verifying);
        builder.AddAction(0, "Pause", ActionIntent(PauseAction));
        Post(ProgressId, builder);
    }

    private void OnRunCompleted(RunSummary run)
    {
        UpdateRepairAlert(run.NeedsRepair);

        bool wasShowing;
        bool pausedHere;
        lock (_gate)
        {
            wasShowing = _showingProgress;
            pausedHere = PausedFromNotification;
            _showingProgress = false;
            PausedFromNotification = false;
            _lastShown = default;
        }

        if (!wasShowing && run.Uploaded == 0)
        {
            return; // nothing was uploaded and nothing was on screen
        }

        if (run.Outcome == RunOutcome.Cancelled)
        {
            if (pausedHere)
            {
                var paused = Build(ProgressChannel, "Backup paused",
                    run.Uploaded > 0 ? $"{Files(run.Uploaded)} backed up before pausing." : "Nothing more will upload until you resume.");
                paused.SetSilent(true);
                paused.AddAction(0, "Resume", ActionIntent(ResumeAction));
                Post(ProgressId, paused);
            }
            else
            {
                Manager.Cancel(ProgressId); // paused or stopped from inside the app, which already shows it
            }

            return;
        }

        var title = run.Uploaded > 0 ? $"Backed up {Files(run.Uploaded)}"
            : run.Outcome == RunOutcome.Blocked ? "Backup stopped"
            : "Backup finished";
        var text = run.Outcome switch
        {
            RunOutcome.MoreWork => "More to go. MIRA will continue shortly.",
            RunOutcome.Blocked when run.Notice is not null => run.Notice,
            _ when run.Failed > 0 => $"{Files(run.Failed)} couldn't be uploaded. Open MIRA to retry.",
            _ => "Everything is backed up.",
        };
        var builder = Build(ProgressChannel, title, text);
        builder.SetSilent(true);
        if (run.Outcome is RunOutcome.Done or RunOutcome.MoreWork && run.Failed == 0)
        {
            // Routine success: don't let a "backed up" note sit in the shade after every new photo.
            builder.SetTimeoutAfter((long)SuccessLingers.TotalMilliseconds);
        }

        Post(ProgressId, builder);
    }

    /// <summary>A revoked phone never backs up again on its own, so this one is worth an audible alert, once.</summary>
    private void UpdateRepairAlert(bool needsRepair)
    {
        if (!needsRepair)
        {
            if (Preferences.Get(RepairAlertedKey, false))
            {
                Preferences.Remove(RepairAlertedKey);
                Manager.Cancel(RepairId);
            }

            return;
        }

        if (Preferences.Get(RepairAlertedKey, false))
        {
            return;
        }

        Preferences.Set(RepairAlertedKey, true);
        const string text = "This phone was removed on the MIRA server, so backups have stopped. Open MIRA and pair it again.";
        var builder = Build(AlertChannel, "Backups stopped", text);
        builder.SetCategory(NotificationCompat.CategoryError);
        Post(RepairId, builder);
    }

    /// <summary>The builder mutates itself; its fluent return values are ignored because the bindings mark them nullable.</summary>
    private static NotificationCompat.Builder Build(string channel, string title, string text)
    {
        var builder = new NotificationCompat.Builder(Context, channel);
        builder.SetSmallIcon(Resource.Drawable.ic_stat_mira);
        builder.SetColor(unchecked((int)0xFF00E5FF));
        builder.SetContentIntent(OpenAppIntent());
        builder.SetAutoCancel(true);
        builder.SetContentTitle(title);
        builder.SetContentText(text);
        var style = new NotificationCompat.BigTextStyle();
        style.BigText(text);
        builder.SetStyle(style);
        return builder;
    }

    private static void Post(int id, NotificationCompat.Builder builder)
    {
        if (!Manager.AreNotificationsEnabled())
        {
            return;
        }

        try
        {
            Manager.Notify(id, builder.Build());
        }
        catch (Java.Lang.SecurityException)
        {
            // The permission was revoked between the check and the post.
        }
    }

    private static PendingIntent OpenAppIntent()
    {
        var intent = new Intent(Context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask);
        return PendingIntent.GetActivity(Context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    private static PendingIntent ActionIntent(string action)
    {
        var intent = new Intent(Context, typeof(BackupActionReceiver)).SetAction(action);
        return PendingIntent.GetBroadcast(Context, action == PauseAction ? 1 : 2, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count:N0} files";

    private static void CreateChannels()
    {
        if (Context.GetSystemService(Context.NotificationService) is not NotificationManager system)
        {
            return;
        }

        system.CreateNotificationChannel(new NotificationChannel(ProgressChannel, "Backup progress", NotificationImportance.Low)
        {
            Description = "Shows uploads while they run and a summary when they finish.",
        });
        system.CreateNotificationChannel(new NotificationChannel(AlertChannel, "Backup problems", NotificationImportance.Default)
        {
            Description = "Problems that stop backups until you act, such as this phone being removed from the server.",
        });
    }
}

/// <summary>Handles the Pause and Resume buttons on the progress notification. Not exported: only MIRA's own notifications can reach it.</summary>
[BroadcastReceiver(Name = "app.mira.mobile.BackupActionReceiver", Exported = false)]
public sealed class BackupActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var services = IPlatformApplication.Current?.Services;
        if (services is null || intent?.Action is not { } action)
        {
            return;
        }

        var engine = services.GetRequiredService<BackupEngine>();
        var notifications = services.GetRequiredService<AndroidBackupNotifications>();
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                if (action == AndroidBackupNotifications.PauseAction)
                {
                    // Only a live run ends through RunCompleted; a stale button just pauses the queue.
                    notifications.PausedFromNotification = engine.State.IsRunning;
                    await engine.PauseAllAsync();
                }
                else if (action == AndroidBackupNotifications.ResumeAction)
                {
                    NotificationManagerCompat.From(global::Android.App.Application.Context)!.Cancel(AndroidBackupNotifications.ProgressId);
                    await engine.ResumeAllAsync();
                    services.GetRequiredService<IBackupScheduler>().RunSoon(services.GetRequiredService<AppSettings>(), manual: true);
                }
            }
            catch (Exception)
            {
                // Best effort: the app's Queue screen offers the same actions.
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
