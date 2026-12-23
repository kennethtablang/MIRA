using Android.Content;
using Android.Provider;
using Mira.Mobile.Core;

namespace Mira.Mobile.Platforms.Android;

/// <summary>Uses Android's own installer screen. Android refuses an APK that isn't signed with the installed app's key.</summary>
public sealed class AndroidPackageInstaller : IPackageInstaller
{
    private static Context Context => global::Android.App.Application.Context;

    public bool IsAllowed => Context.PackageManager?.CanRequestPackageInstalls() == true;

    public void OpenPermissionScreen()
    {
        var intent = new Intent(Settings.ActionManageUnknownAppSources, global::Android.Net.Uri.Parse($"package:{Context.PackageName}"));
        intent.AddFlags(ActivityFlags.NewTask);
        Context.StartActivity(intent);
    }

    public Task InstallAsync(string apkPath) =>
        Launcher.Default.OpenAsync(new OpenFileRequest("Install MIRA", new ReadOnlyFile(apkPath, "application/vnd.android.package-archive")));
}
