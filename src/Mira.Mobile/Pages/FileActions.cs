using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

/// <summary>What can be done with a backed-up file. Shared by the library list and the photo viewer.</summary>
public sealed class FileActions(RemoteLibrary library, IFileSaver saver)
{
    /// <summary>Downloads the original and opens it in another app.</summary>
    public async Task OpenWithAsync(Page page, DownloadPanel panel, BackupItemDto item)
    {
        if (await FetchAsync(page, panel, item) is not { } path)
        {
            return;
        }

        try
        {
            if (await Launcher.Default.OpenAsync(new OpenFileRequest(item.Name, new ReadOnlyFile(path, item.MimeType))))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open failed: {ex}");
        }

        await page.DisplayAlertAsync("No app for this file", $"No app on this phone can open {item.Name}. You can still save it to the phone.", "OK");
    }

    public async Task ShareAsync(Page page, DownloadPanel panel, BackupItemDto item)
    {
        if (await FetchAsync(page, panel, item) is { } path)
        {
            await Share.Default.RequestAsync(new ShareFileRequest(item.Name, new ShareFile(path, item.MimeType)));
        }
    }

    public async Task SaveAsync(Page page, DownloadPanel panel, BackupItemDto item)
    {
        if (await panel.RunAsync(page, item.Name, (progress, ct) => library.SaveToPhoneAsync(item, saver, progress, ct)))
        {
            await page.DisplayAlertAsync("Saved", $"{item.Name} was saved to this phone (folder \"MIRA\").", "OK");
        }
    }

    private async Task<string?> FetchAsync(Page page, DownloadPanel panel, BackupItemDto item)
    {
        string? path = null;
        await panel.RunAsync(page, item.Name, async (progress, ct) => path = await library.FetchOriginalAsync(item, progress, ct));
        return path;
    }
}
