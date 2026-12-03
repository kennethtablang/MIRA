using Android.App;
using Android.Runtime;

namespace Mira.Mobile;

[Application]
public class MainApplication(IntPtr handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public override void OnCreate()
    {
        base.OnCreate();

        // Created here rather than by a page, so progress shows for WorkManager and share-sheet runs too,
        // when no MIRA screen has been opened in this process.
        IPlatformApplication.Current!.Services.GetRequiredService<Platforms.Android.AndroidBackupNotifications>();
    }
}
