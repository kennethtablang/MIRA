using Mira.Mobile.Core;

namespace Mira.Mobile.Pages;

/// <summary>
/// Full-screen photos and videos from the PC. Shows a screen-sized preview, which is quick over a remote connection;
/// the original is only downloaded to save, share or open it, or when the PC can't make a preview.
/// </summary>
public partial class ViewerPage : ContentPage
{
    private const int LoadMoreMargin = 5;

    private readonly RemoteLibrary _library;
    private readonly FileActions _actions;
    private readonly IVideoPlayer _player;
    private readonly IReadOnlyList<LibraryRow> _rows; // grows as the gallery loads more
    private readonly Func<Task> _loadMore;
    private int _index;
    private CancellationTokenSource _showing = new();

    public ViewerPage(RemoteLibrary library, FileActions actions, IVideoPlayer player, IReadOnlyList<LibraryRow> rows, int index, Func<Task> loadMore)
    {
        _library = library;
        _actions = actions;
        _player = player;
        _rows = rows;
        _index = index;
        _loadMore = loadMore;
        InitializeComponent();
        Photo.Swiped += OnSwiped;
        Photo.Tapped += () => TopBar.IsVisible = BottomBar.IsVisible = !TopBar.IsVisible;
        Photo.Failed += () => ShowMessage("This photo can't be shown here. Try Open with.");
        _ = ShowAsync();
    }

    private BackupItemDto Item => _rows[_index].Item;

    private async void OnSwiped(int direction)
    {
        var next = _index + direction;
        if (next < 0 || next >= _rows.Count)
        {
            return;
        }

        _index = next;
        _ = ShowAsync();
        if (_index >= _rows.Count - LoadMoreMargin)
        {
            await _loadMore();
        }
    }

    private async Task ShowAsync()
    {
        _showing.Cancel();
        _showing = new CancellationTokenSource();
        var ct = _showing.Token;
        var item = Item;
        var isVideo = item.Category == "Video";
        NameLabel.Text = item.Name;
        DetailLabel.Text = _rows[_index].Detail;
        PlayButton.IsVisible = isVideo;
        Message.IsVisible = false;
        Photo.Path = null;
        Busy.IsRunning = !isVideo;
        try
        {
            // The grid's small image first, so something is on screen at once.
            if (await _library.GetThumbnailAsync(item, preview: false, ct) is { } small && !ct.IsCancellationRequested)
            {
                Photo.Path = small;
            }

            var large = await _library.GetThumbnailAsync(item, preview: true, ct);
            if (large is null && !isVideo)
            {
                large = await _library.FetchOriginalAsync(item, null, ct);
            }

            if (large is not null && !ct.IsCancellationRequested)
            {
                Photo.Path = large;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException or UnauthorizedAccessException)
        {
            if (Photo.Path is null)
            {
                ShowMessage(ex.Message);
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                Busy.IsRunning = false;
            }
        }
    }

    private void ShowMessage(string text)
    {
        Message.Text = text;
        Message.IsVisible = Item.Category != "Video"; // a video shows its Play button there
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        if (!Navigation.ModalStack.Contains(this)) // closed, not covered by a dialog or the player
        {
            _showing.Cancel();
            Downloads.Cancel();
        }
    }

    private void OnPlayClicked(object? sender, EventArgs e) => _player.Play(Item);

    private async void OnSaveClicked(object? sender, EventArgs e) => await _actions.SaveAsync(this, Downloads, Item);

    private async void OnShareClicked(object? sender, EventArgs e) => await _actions.ShareAsync(this, Downloads, Item);

    private async void OnOpenClicked(object? sender, EventArgs e) => await _actions.OpenWithAsync(this, Downloads, Item);

    private async void OnCloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();
}
