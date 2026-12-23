using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

/// <summary>What can be done with a backed-up file. Shared by the library list and the photo viewer.</summary>
public sealed class FileActions(RemoteLibrary library, IFileSaver saver)
{
    private const int MaxPerRequest = 500;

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

    // ---------- Several files ----------

    public async Task SaveAllAsync(Page page, DownloadPanel panel, IReadOnlyList<BackupItemDto> items)
    {
        var saved = 0;
        foreach (var item in items)
        {
            if (!await panel.RunAsync(page, Counted(item, items), (progress, ct) => library.SaveToPhoneAsync(item, saver, progress, ct)))
            {
                break; // cancelled, or the connection is gone: the rest would fail as well
            }

            saved++;
        }

        if (saved > 0)
        {
            await page.DisplayAlertAsync("Saved", $"{saved} of {items.Count} file(s) were saved to this phone (folder \"MIRA\").", "OK");
        }
    }

    public async Task ShareAllAsync(Page page, DownloadPanel panel, IReadOnlyList<BackupItemDto> items)
    {
        var files = new List<ShareFile>();
        foreach (var item in items)
        {
            string? path = null;
            if (!await panel.RunAsync(page, Counted(item, items), async (progress, ct) => path = await library.FetchOriginalAsync(item, progress, ct)))
            {
                return;
            }

            files.Add(new ShareFile(path!, item.MimeType));
        }

        await Share.Default.RequestAsync(new ShareMultipleFilesRequest($"{files.Count} files", files));
    }

    private static string Counted(BackupItemDto item, IReadOnlyList<BackupItemDto> items) =>
        items.Count == 1 ? item.Name : $"{items.ToList().IndexOf(item) + 1}/{items.Count}  {item.Name}";

    // ---------- Favorites, trash and albums ----------

    public Task<bool> SetFavoriteAsync(Page page, IReadOnlyList<BackupItemDto> items, bool favorite) =>
        ChangeAsync(page, items, favorite ? "Favorite" : "Unfavorite");

    public Task<bool> RestoreAsync(Page page, IReadOnlyList<BackupItemDto> items) => ChangeAsync(page, items, "Restore");

    public async Task<bool> TrashAsync(Page page, IReadOnlyList<BackupItemDto> items)
    {
        var what = items.Count == 1 ? items[0].Name : $"{items.Count} files";
        return await page.DisplayAlertAsync("Move to trash?",
                   $"{what} will be deleted from the backup after 30 days. Large batches wait for an OK on the PC. Until then you can restore it from Trash. " +
                   "Copies in this phone's own gallery are not touched.", "Move to trash", "Keep")
               && await ChangeAsync(page, items, "Trash");
    }

    private Task<bool> ChangeAsync(Page page, IReadOnlyList<BackupItemDto> items, string action) => TryAsync(page, async client =>
    {
        foreach (var ids in items.Select(i => i.BackupId).Chunk(MaxPerRequest))
        {
            await client.ChangeFilesAsync(ids, action, CancellationToken.None);
        }
    });

    /// <summary>Lets the user choose an album, or name a new one, and adds the files to it.</summary>
    public async Task<bool> AddToAlbumAsync(Page page, IReadOnlyList<BackupItemDto> items)
    {
        List<AlbumDto>? albums = null;
        if (!await TryAsync(page, async client => albums = await client.ListAlbumsAsync(CancellationToken.None)))
        {
            return false;
        }

        const string create = "+ New album";
        // Numbered when needed, because the sheet only returns the text and two albums may have the same name.
        var choices = albums!.Select((a, i) => (Album: a, Text: albums!.Count(b => b.Name == a.Name) > 1 ? $"{a.Name} ({i + 1})" : a.Name)).ToList();
        var chosen = await page.DisplayActionSheetAsync("Add to album", "Cancel", null, [create, .. choices.Select(c => c.Text)]);
        var album = choices.FirstOrDefault(c => c.Text == chosen).Album;
        if (chosen == create)
        {
            album = await CreateAlbumAsync(page);
        }

        if (album is null)
        {
            return false;
        }

        var added = 0;
        var done = await TryAsync(page, async client =>
        {
            foreach (var ids in items.Select(i => i.BackupId).Chunk(MaxPerRequest))
            {
                added += (await client.ChangeAlbumItemsAsync(album.Id, ids, remove: false, CancellationToken.None)).Changed;
            }
        });
        if (done)
        {
            await page.DisplayAlertAsync(album.Name, added == 0 ? "Already in this album." : $"{added} file(s) added.", "OK");
        }

        return done;
    }

    public Task<bool> RemoveFromAlbumAsync(Page page, Guid albumId, IReadOnlyList<BackupItemDto> items) => TryAsync(page, async client =>
    {
        foreach (var ids in items.Select(i => i.BackupId).Chunk(MaxPerRequest))
        {
            await client.ChangeAlbumItemsAsync(albumId, ids, remove: true, CancellationToken.None);
        }
    });

    public async Task<AlbumDto?> CreateAlbumAsync(Page page)
    {
        AlbumDto? album = null;
        return await AskNameAsync(page, "New album", "") is { } name &&
               await TryAsync(page, async client => album = await client.CreateAlbumAsync(name, CancellationToken.None))
            ? album
            : null;
    }

    public async Task<string?> RenameAlbumAsync(Page page, AlbumDto album) =>
        await AskNameAsync(page, "Rename album", album.Name) is { } name &&
        await TryAsync(page, client => client.RenameAlbumAsync(album.Id, name, CancellationToken.None))
            ? name
            : null;

    public async Task<bool> DeleteAlbumAsync(Page page, AlbumDto album) =>
        await page.DisplayAlertAsync("Delete album?", $"\"{album.Name}\" is removed. The files in it stay in your library.", "Delete album", "Keep") &&
        await TryAsync(page, client => client.DeleteAlbumAsync(album.Id, CancellationToken.None));

    private static async Task<string?> AskNameAsync(Page page, string title, string current)
    {
        var name = await page.DisplayPromptAsync(title, "Album name", "OK", "Cancel", maxLength: 100, initialValue: current);
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    /// <summary>Runs a change on the PC. False after telling the user why it didn't work.</summary>
    private async Task<bool> TryAsync(Page page, Func<MiraClient, Task> change)
    {
        string error;
        try
        {
            await change(await library.GetClientAsync() ?? throw new ServerUnreachableException("Pair this phone with MIRA first."));
            return true;
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException)
        {
            error = ex.Message;
        }

        await page.DisplayAlertAsync("Not done", error, "OK");
        return false;
    }

    private async Task<string?> FetchAsync(Page page, DownloadPanel panel, BackupItemDto item)
    {
        string? path = null;
        await panel.RunAsync(page, item.Name, async (progress, ct) => path = await library.FetchOriginalAsync(item, progress, ct));
        return path;
    }
}
