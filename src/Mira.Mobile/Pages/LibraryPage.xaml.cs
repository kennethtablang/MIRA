using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

public sealed class LibraryRow(BackupItemDto item, RemoteLibrary library) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private bool _requested;

    public event PropertyChangedEventHandler? PropertyChanged;

    public BackupItemDto Item => item;

    public DateTime Date => (item.OriginalCreatedAt ?? item.UploadedAt).ToLocalTime();

    public string Badge => item.Category switch { "Photo" => "IMG", "Video" => "VID", "Audio" => "AUD", "Document" => "DOC", _ => "BIN" };

    public string Detail => $"{Format.Bytes(item.SizeBytes)} · {Date:d MMM yyyy}";

    public bool IsVideo => item.Category == "Video";

    /// <summary>Loaded when a tile first asks for it, so only photos that scroll into view are downloaded.</summary>
    public ImageSource? Thumbnail
    {
        get
        {
            if (!_requested)
            {
                _requested = true;
                _ = LoadAsync();
            }

            return _thumbnail;
        }
    }

    private async Task LoadAsync()
    {
        if (await library.GetThumbnailAsync(item, preview: false) is { } path)
        {
            _thumbnail = ImageSource.FromFile(path);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
        else
        {
            _requested = false; // ask again the next time the tile comes into view
        }
    }
}

public sealed class LibraryDay(DateTime date) : ObservableCollection<LibraryRow>
{
    public DateTime Date => date;

    public string Title => date == DateTime.Today ? "Today"
        : date == DateTime.Today.AddDays(-1) ? "Yesterday"
        : date.ToString(date.Year == DateTime.Today.Year ? "ddd d MMMM" : "d MMMM yyyy");
}

/// <summary>Backup library: a photo gallery and a file list, read from the PC (SRS §5.1 mobile item 4, §3.7).</summary>
public partial class LibraryPage : HudPage
{
    private const int PageSize = 60;
    private const int Columns = 3;
    private const double TileSpacing = 4, SidePadding = 32;
    private static readonly Color Selected = Color.FromArgb("#4D00E5FF");
    private static readonly Color Unselected = Color.FromArgb("#1000E5FF");

    private readonly AppSettings _settings;
    private readonly RemoteLibrary _library;
    private readonly FileActions _actions;
    private readonly IVideoPlayer _player;
    private readonly List<LibraryRow> _media = []; // the gallery without its day groups, for the viewer
    private string _search = "", _filter = "Gallery", _summary = "", _emptyText = "";
    private bool _isLoading, _hasMore, _viewerOpen;
    private double _cellSize = 110;
    private int _page, _request;
    private Task? _loadingMore;
    private (Guid?, DateTime?)? _loadedFor;

    public LibraryPage(AppSettings settings, RemoteLibrary library, FileActions actions, IVideoPlayer player)
    {
        _settings = settings;
        _library = library;
        _actions = actions;
        _player = player;
        ReloadCommand = new Command(() => _ = LoadAsync(reconnect: true));
        InitializeComponent();
    }

    public ObservableCollection<LibraryDay> Days { get; } = [];
    public ObservableCollection<LibraryRow> Items { get; } = [];
    public ICommand ReloadCommand { get; }
    public string Search { get => _search; set => Set(ref _search, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string EmptyText { get => _emptyText; set => Set(ref _emptyText, value); }
    public bool IsLoading { get => _isLoading; set => Set(ref _isLoading, value); }
    public double CellSize { get => _cellSize; set => Set(ref _cellSize, value); }
    public bool IsGallery => _filter is "Gallery" or "Video";
    public bool IsList => !IsGallery;
    public Color GalleryColor => ColorOf("Gallery");
    public Color VideoColor => ColorOf("Video");
    public Color DocColor => ColorOf("Document");
    public Color AllColor => ColorOf("All");

    private Color ColorOf(string filter) => _filter == filter ? Selected : Unselected;

    protected override void Subscribe()
    {
    }

    protected override void Unsubscribe()
    {
    }

    /// <summary>Reloads when the page appears and there was a new backup or another pairing since the last load.</summary>
    protected override Task RefreshAsync()
    {
        if (_viewerOpen)
        {
            _viewerOpen = false; // keep the scroll position after looking at a photo
            return Task.CompletedTask;
        }

        return _loadedFor == State ? Task.CompletedTask : LoadAsync();
    }

    private (Guid?, DateTime?) State => (_settings.Connection?.DeviceId, _settings.LastSuccessfulBackup);

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width > SidePadding)
        {
            CellSize = Math.Floor((width - SidePadding - (Columns - 1) * TileSpacing) / Columns);
        }
    }

    private async Task LoadAsync(bool reconnect = false)
    {
        var request = ++_request; // a newer filter or search replaces an unfinished load
        _loadingMore = null;
        _hasMore = false;
        IsLoading = true;
        var state = State;
        try
        {
            if (_settings.Connection is null)
            {
                Clear();
                Summary = "";
                EmptyText = "Pair this phone with MIRA to browse its backups.";
                return;
            }

            if (reconnect)
            {
                await _library.ReconnectAsync();
            }

            var result = await FetchAsync(1);
            if (request != _request)
            {
                return;
            }

            Clear();
            Append(result);
            _loadedFor = state;
            Summary = $"{result.TotalCount:N0} FILE(S) ON {_settings.Connection!.ServerName.ToUpperInvariant()}";
            EmptyText = Search.Length > 0 ? "No files match your search." : "No backups from this phone here yet.";
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException)
        {
            if (request == _request)
            {
                Clear();
                Summary = "";
                EmptyText = ex.Message;
                _loadedFor = null;
            }
        }
        finally
        {
            if (request == _request)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Loads the next page once, however many callers ask for it.</summary>
    private Task LoadMoreAsync()
    {
        if (_loadingMore is { IsCompleted: false } running)
        {
            return running;
        }

        return _hasMore ? _loadingMore = NextAsync() : Task.CompletedTask;

        async Task NextAsync()
        {
            var request = _request;
            try
            {
                var result = await FetchAsync(_page + 1);
                if (request == _request)
                {
                    Append(result);
                }
            }
            catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException)
            {
                // Scrolling further, or pulling to refresh, tries again.
            }
        }
    }

    private async Task<PagedResult<BackupItemDto>> FetchAsync(int page)
    {
        var client = await _library.GetClientAsync() ?? throw new ServerUnreachableException("Pair this phone with MIRA to browse its backups.");
        var category = _filter is "Video" or "Document" ? _filter : null;
        return await client.ListFilesAsync(Search, category, media: _filter == "Gallery", byDateTaken: IsGallery, page, PageSize, CancellationToken.None);
    }

    private void Append(PagedResult<BackupItemDto> result)
    {
        _page = result.Page;
        _hasMore = result.HasMore;
        foreach (var item in result.Items)
        {
            var row = new LibraryRow(item, _library);
            if (IsList)
            {
                Items.Add(row);
                continue;
            }

            if (item.Category is not ("Photo" or "Video"))
            {
                continue; // a PC with an older MIRA ignores the gallery filter
            }

            _media.Add(row);
            if (Days.LastOrDefault() is { } last && last.Date == row.Date.Date)
            {
                last.Add(row);
            }
            else
            {
                Days.Add(new LibraryDay(row.Date.Date) { row });
            }
        }
    }

    private void Clear()
    {
        Items.Clear();
        Days.Clear();
        _media.Clear();
    }

    private void OnSearch(object? sender, EventArgs e) => _ = LoadAsync();

    private void OnLoadMore(object? sender, EventArgs e) => _ = LoadMoreAsync();

    private void OnFilterClicked(object? sender, EventArgs e)
    {
        _filter = (string)((Button)sender!).CommandParameter!;
        Clear();
        EmptyText = "";
        foreach (var name in new[] { nameof(IsGallery), nameof(IsList), nameof(GalleryColor), nameof(VideoColor), nameof(DocColor), nameof(AllColor) })
        {
            OnPropertyChanged(name);
        }

        _ = LoadAsync();
    }

    private async void OnTileTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is LibraryRow row && _media.IndexOf(row) is >= 0 and var index)
        {
            await OpenViewerAsync(_media, index, LoadMoreAsync);
        }
    }

    private async void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not LibraryRow row)
        {
            return;
        }

        switch (await DisplayActionSheetAsync(row.Item.Name, "Close", null, "Open", "Share", "Save to phone"))
        {
            case "Open" when row.Item.Category is "Photo" or "Video":
                await OpenViewerAsync([row], 0, () => Task.CompletedTask);
                break;
            case "Open":
                await _actions.OpenWithAsync(this, Downloads, row.Item);
                break;
            case "Share":
                await _actions.ShareAsync(this, Downloads, row.Item);
                break;
            case "Save to phone":
                await _actions.SaveAsync(this, Downloads, row.Item);
                break;
        }
    }

    private async Task OpenViewerAsync(IReadOnlyList<LibraryRow> rows, int index, Func<Task> loadMore)
    {
        if (_viewerOpen)
        {
            return; // double tap
        }

        _viewerOpen = true;
        await Navigation.PushModalAsync(new ViewerPage(_library, _actions, _player, rows, index, loadMore));
    }
}
