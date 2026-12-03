using Android.Content;
using Android.Provider;
using Android.Runtime;
using AndroidX.Work;
using Mira.Mobile.Core;

namespace Mira.Mobile.Platforms.Android;

/// <summary>
/// Automatic backup through WorkManager (FR-UPL-005, SRS §5.3): an hourly safety net, a trigger that fires when
/// new photos or videos appear, and on-demand runs. Wi-Fi-only and charging-only become WorkManager constraints,
/// so Android itself waits for the right conditions and survives reboots.
/// </summary>
public sealed class WorkManagerScheduler : IBackupScheduler
{
    private const string PeriodicName = "mira-periodic";
    private const string MediaTriggerName = "mira-new-media";
    private const string RunNowName = "mira-run-now";
    private const string ContinueName = "mira-continue";

    /// <summary>Worker input: true for runs the user asked for (Back up now, shared files), which ignore the automatic-backup switch.</summary>
    internal const string ManualKey = "manual";

    private static WorkManager Work => WorkManager.GetInstance(global::Android.App.Application.Context);

    public void Schedule(AppSettings settings)
    {
        if (!settings.BackupEnabled || settings.Connection is null)
        {
            Cancel();
            return;
        }

        var periodic = new PeriodicWorkRequest.Builder(Java.Lang.Class.FromType(typeof(BackupWorker)), 1, Java.Util.Concurrent.TimeUnit.Hours!)
            .SetConstraints(Constraints(settings))
            .Build();
        Work.EnqueueUniquePeriodicWork(PeriodicName, ExistingPeriodicWorkPolicy.Update!, (PeriodicWorkRequest)periodic);
        ScheduleMediaTrigger(settings);
    }

    /// <summary>Content-URI triggers fire once, so the worker re-arms this after every run.</summary>
    public static void ScheduleMediaTrigger(AppSettings settings)
    {
        if (!settings.BackupEnabled || settings.Connection is null)
        {
            return;
        }

        var builder = new Constraints.Builder()
            .SetRequiredNetworkType(settings.WifiOnly ? NetworkType.Unmetered! : NetworkType.Connected!)
            .SetRequiresCharging(settings.ChargingOnly)
            .SetTriggerContentUpdateDelay(TimeSpan.FromSeconds(30))
            .SetTriggerContentMaxDelay(TimeSpan.FromMinutes(2));
        if (settings.IncludePhotos)
        {
            builder.AddContentUriTrigger(MediaStore.Images.Media.ExternalContentUri!, true);
        }

        if (settings.IncludeVideos)
        {
            builder.AddContentUriTrigger(MediaStore.Video.Media.ExternalContentUri!, true);
        }

        var request = new OneTimeWorkRequest.Builder(Java.Lang.Class.FromType(typeof(BackupWorker)))
            .SetConstraints(builder.Build())
            .Build();
        Work.EnqueueUniqueWork(MediaTriggerName, ExistingWorkPolicy.Replace!, (OneTimeWorkRequest)request);
    }

    public void RunSoon(AppSettings settings, bool manual = false) =>
        Enqueue(settings, RunNowName, manual ? ExistingWorkPolicy.Replace! : ExistingWorkPolicy.Keep!, manual);

    /// <summary>Continues a run that stopped at its time budget.</summary>
    public static void Continue(AppSettings settings, bool manual) => Enqueue(settings, ContinueName, ExistingWorkPolicy.Replace!, manual);

    public void Cancel()
    {
        Work.CancelUniqueWork(PeriodicName);
        Work.CancelUniqueWork(MediaTriggerName);
        Work.CancelUniqueWork(RunNowName);
        Work.CancelUniqueWork(ContinueName);
    }

    private static void Enqueue(AppSettings settings, string name, ExistingWorkPolicy policy, bool manual)
    {
        var request = new OneTimeWorkRequest.Builder(Java.Lang.Class.FromType(typeof(BackupWorker)))
            .SetConstraints(Constraints(settings))
            .SetInputData(new Data.Builder().PutBoolean(ManualKey, manual)!.Build())
            .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromMinutes(1))
            .Build();
        Work.EnqueueUniqueWork(name, policy, (OneTimeWorkRequest)request);
    }

    private static Constraints Constraints(AppSettings settings) => new Constraints.Builder()
        .SetRequiredNetworkType(settings.WifiOnly ? NetworkType.Unmetered! : NetworkType.Connected!)
        .SetRequiresCharging(settings.ChargingOnly)
        .Build();
}

/// <summary>One background backup pass. WorkManager gives a worker about ten minutes, so the run has a budget and continues in a new worker.</summary>
[Register("app.mira.mobile.BackupWorker")]
public sealed class BackupWorker : Worker
{
    private readonly CancellationTokenSource _stop = new();

    public BackupWorker(Context context, WorkerParameters parameters) : base(context, parameters)
    {
    }

    public override Result DoWork()
    {
        var services = IPlatformApplication.Current?.Services;
        if (services is null)
        {
            return Result.InvokeRetry()!;
        }

        var engine = services.GetRequiredService<BackupEngine>();
        var settings = services.GetRequiredService<AppSettings>();
        var manual = InputData?.GetBoolean(WorkManagerScheduler.ManualKey, false) ?? false;
        try
        {
            var outcome = Task.Run(() => engine.RunAsync(manual, TimeSpan.FromMinutes(8), _stop.Token)).GetAwaiter().GetResult();
            if (outcome == RunOutcome.MoreWork)
            {
                WorkManagerScheduler.Continue(settings, manual);
            }

            return Result.InvokeSuccess()!;
        }
        catch (Exception)
        {
            return Result.InvokeRetry()!;
        }
        finally
        {
            WorkManagerScheduler.ScheduleMediaTrigger(settings);
        }
    }

    public override void OnStopped()
    {
        _stop.Cancel();
        base.OnStopped();
    }
}
