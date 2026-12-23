using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

/// <summary>The "Update" button, shared by Home and Settings.</summary>
public sealed class UpdateActions(AppUpdater updater, IPackageInstaller installer)
{
    public static string Describe(Updates.UpdateManifest update) =>
        $"MIRA {update.Version} is ready to download ({Format.Bytes(update.Android!.Size)}). Your pairing and settings are kept.";

    public async Task InstallAsync(Page page, DownloadPanel panel)
    {
        if (updater.Available is not { } update)
        {
            return;
        }

        if (!installer.IsAllowed)
        {
            if (await page.DisplayAlertAsync("Allow MIRA to install updates",
                    "Android opens a settings screen. Turn on \"Allow from this source\", come back to MIRA and tap Update again. You only do this once.",
                    "Continue", "Not now"))
            {
                installer.OpenPermissionScreen();
            }

            return;
        }

        string? apk = null;
        if (await panel.RunAsync(page, $"MIRA {update.Version}", async (progress, ct) => apk = await updater.DownloadAsync(progress, ct)) && apk is not null)
        {
            await installer.InstallAsync(apk);
        }
    }
}
