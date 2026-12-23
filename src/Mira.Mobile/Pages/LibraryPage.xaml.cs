using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

public sealed class LibraryRow(BackupItemDto item, RemoteLibrary library) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private bool _requested, _isSelected;
    private BackupItemDto _item = item;

    public event PropertyChangedEventHandler? PropertyChanged;

    public BackupItemDto Item
    {
        get => _item;
        set
        {
            _item = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
        }
    }

    public bool IsFavorite => _item.IsFavorite == true;

    /// <summary>Set for "On this day": how long ago the photo was taken.</summary>
    public string YearsAgo { get; init; } = "";

    public bool HasYearsAgo => YearsAgo.Length > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public DateTime Date => (_item.OriginalCreatedAt ?? _item.UploadedAt).ToLocalTime();

    public string Badge => _item.Category switch { "Photo" => "IMG", "Video" => "VID", "Audio" => "AUD", "Document" => "DOC", _ => "BIN" };

    public string Detail => $"{Format.Bytes(_item.SizeBytes)} · {Date:d MMM yyyy}";

    public bool IsVideo => _item.Category == "Video";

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
        if (await library.GetThumbnailAsync(_item, preview: false) is { } path)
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
    private readonly List<LibraryRow> _media = []; // the photos and videos of the gallery without its day groups, for the viewer
    private readonly List<LibraryRow> _selected = [];
    private AlbumDto? _album;
    private bool _isSelecting, _listChanged;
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
        ShowFilter();
    }

    public ObservableCollection<LibraryDay> Days { get; } = [];
    public ObservableCollection<LibraryRow> Items { get; } = [];
    public ICommand ReloadCommand { get; }
    public string Search { get => _search; set => Set(ref _search, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string EmptyText { get => _emptyText; set => Set(ref _emptyText, value); }
    public bool IsLoading { get => _isLoading; set => Set(ref _isLoading, value); }
    public double CellSize { get => _cellSize; set => Set(ref _cellSize, value); }
    public ObservableCollection<AlbumDto> Albums { get; } = [];
    public bool IsList => _filter is "Document" or "All";
    public bool IsAlbumList => _filter == "Albums" && _album is null;
    public bool IsAlbumOpen => _filter == "Albums" && _album is not null;
    public bool IsGallery => !IsList && !IsAlbumList;
    public bool IsTrash => _filter == "Trash";
    public bool IsNotTrash => !IsTrash;
    public string AlbumName => _album?.Name ?? "";
    public bool CanSelect => !IsAlbumList && _settings.Connection is not null;
    public string SelectText => IsSelecting ? _selected.Count == 0 ? "CANCEL" : $"CANCEL ({_selected.Count})" : "SELECT";
    public string FavoriteText => _filter == "Favorites" ? "UNFAVORITE" : "FAVORITE";

    public bool IsSelecting
    {
        get => _isSelecting;
        set
        {
            foreach (var row in _selected)
            {
                row.IsSelected = false;
            }

            _selected.Clear();
            Set(ref _isSelecting, value);
            OnPropertyChanged(nameof(SelectText));
        }
    }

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
            _viewerOpen = false;
            if (!_listChanged)
            {
                return Task.CompletedTask; // keep the scroll position after looking at a photo
            }
        }

        if (_listChanged)
        {
            return LoadAsync();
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
        IsSelecting = false;
        _listChanged = false;
        OnPropertyChanged(nameof(CanSelect));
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

            if (IsAlbumList)
            {
                var client = await _library.GetClientAsync() ?? throw new ServerUnreachableException("Pair this phone with MIRA first.");
                var albums = await client.ListAlbumsAsync(CancellationToken.None);
                if (request == _request)
                {
                    Clear();
                    albums.ForEach(Albums.Add);
                    _loadedFor = state;
                    Summary = $"{albums.Count:N0} ALBUM(S)";
                    EmptyText = "No albums yet. Create one, or select photos and tap ALBUM.";
                }

                return;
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
            EmptyText = Search.Length > 0 ? "No files match your search." : _filter switch
            {
                "Favorites" => "No favorites yet.",
                "Albums" => "This album is empty. Select photos in the gallery and tap ALBUM to add them.",
                "Trash" => "The trash is empty.",
                _ => "No backups from this phone here yet.",
            };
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
        var result = await client.ListFilesAsync(new LibraryQuery(Search, _filter is "Video" or "Document" ? _filter : null,
            Media: _filter == "Gallery", ByDateTaken: IsGallery, Favorites: _filter == "Favorites", Trash: IsTrash, AlbumId: _album?.Id), page, PageSize, CancellationToken.None);
        if (_filter is "Favorites" or "Albums" or "Trash" && result.Items.Any(i => i.IsFavorite is null))
        {
            // An older MIRA ignores these filters and returns every file, which must not look like the trash.
            throw new MiraApiException(System.Net.HttpStatusCode.NotFound, "SERVER_TOO_OLD", MiraClient.ServerTooOld, null);
        }

        return result;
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

            if (item.Category is "Photo" or "Video")
            {
                _media.Add(row);
            }
            else if (_filter == "Gallery")
            {
                continue; // a PC with an older MIRA ignores the gallery filter
            }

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
        Albums.Clear();
        _media.Clear();
    }

    private void OnSearch(object? sender, EventArgs e) => _ = LoadAsync();

    private void OnLoadMore(object? sender, EventArgs e) => _ = LoadMoreAsync();

    private void OnFilterClicked(object? sender, EventArgs e)
    {
        ChangeView((string)((Button)sender!).CommandParameter!, null);
    }

    private void ChangeView(string filter, AlbumDto? album)
    {
        _filter = filter;
        _album = album;
        Clear();
        Summary = "";
        EmptyText = "";
        ShowFilter();
        _ = LoadAsync();
    }

    private void ShowFilter()
    {
        foreach (var chip in FilterBar.Children.OfType<Button>())
        {
            chip.BackgroundColor = (string)chip.CommandParameter == _filter ? Selected : Unselected;
        }

        foreach (var name in new[]
                 {
                     nameof(IsGallery), nameof(IsList), nameof(IsAlbumList), nameof(IsAlbumOpen), nameof(AlbumName),
                     nameof(IsTrash), nameof(IsNotTrash), nameof(CanSelect), nameof(FavoriteText),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    // ---------- Albums ----------

    private void OnAlbumTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is AlbumDto album)
        {
            ChangeView("Albums", album);
        }
    }

    private void OnAlbumBackClicked(object? sender, EventArgs e) => ChangeView("Albums", null);

    private async void OnNewAlbumClicked(object? sender, EventArgs e)
    {
        if (await _actions.CreateAlbumAsync(this) is not null)
        {
            await LoadAsync();
        }
    }

    private async void OnRenameAlbumClicked(object? sender, EventArgs e)
    {
        if (_album is { } album && await _actions.RenameAlbumAsync(this, album) is { } name && _album?.Id == album.Id)
        {
            _album = album with { Name = name };
            OnPropertyChanged(nameof(AlbumName));
        }
    }

    private async void OnDeleteAlbumClicked(object? sender, EventArgs e)
    {
        if (_album is { } album && await _actions.DeleteAlbumAsync(this, album))
        {
            ChangeView("Albums", null);
        }
    }

    /// <summary>Back leaves the selection first, then the album.</summary>
    protected override bool OnBackButtonPressed()
    {
        if (IsSelecting)
        {
            IsSelecting = false;
            return true;
        }

        if (IsAlbumOpen)
        {
            ChangeView("Albums", null);
            return true;
        }

        return base.OnBackButtonPressed();
    }

    // ---------- Selection ----------

    private void OnSelectClicked(object? sender, EventArgs e) => IsSelecting = !IsSelecting;

    private bool ToggleSelected(LibraryRow row)
    {
        if (!IsSelecting)
        {
            return false;
        }

        row.IsSelected = !row.IsSelected;
        if (row.IsSelected)
        {
            _selected.Add(row);
        }
        else
        {
            _selected.Remove(row);
        }

        OnPropertyChanged(nameof(SelectText));
        return true;
    }

    /// <summary>Runs an action on the selected files; when it changed the library, shows the new state.</summary>
    private async Task WithSelectedAsync(Func<IReadOnlyList<BackupItemDto>, Task<bool>> action)
    {
        var items = _selected.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            await DisplayAlertAsync("Nothing selected", "Tap the files you want first.", "OK");
        }
        else if (await action(items))
        {
            await LoadAsync();
        }
    }

    private async void OnSaveSelected(object? sender, EventArgs e) => await WithSelectedAsync(async items =>
    {
        await _actions.SaveAllAsync(this, Downloads, items);
        return false;
    });

    private async void OnShareSelected(object? sender, EventArgs e) => await WithSelectedAsync(async items =>
    {
        await _actions.ShareAllAsync(this, Downloads, items);
        return false;
    });

    private async void OnFavoriteSelected(object? sender, EventArgs e) =>
        await WithSelectedAsync(items => _actions.SetFavoriteAsync(this, items, favorite: _filter != "Favorites"));

    private async void OnAlbumSelected(object? sender, EventArgs e) => await WithSelectedAsync(async items =>
    {
        const string remove = "Remove from this album", add = "Add to another album";
        if (_album is { } album)
        {
            var choice = await DisplayActionSheetAsync($"{items.Count} file(s)", "Cancel", null, remove, add);
            if (choice != add)
            {
                return choice == remove && await _actions.RemoveFromAlbumAsync(this, album.Id, items);
            }
        }

        if (await _actions.AddToAlbumAsync(this, items))
        {
            IsSelecting = false;
        }

        return false;
    });

    private async void OnTrashSelected(object? sender, EventArgs e) => await WithSelectedAsync(items => _actions.TrashAsync(this, items));

    private async void OnRestoreSelected(object? sender, EventArgs e) => await WithSelectedAsync(items => _actions.RestoreAsync(this, items));

    private async void OnTileTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not LibraryRow row || ToggleSelected(row))
        {
            return;
        }

        if (_media.IndexOf(row) is >= 0 and var index)
        {
            await OpenViewerAsync(_media, index, LoadMoreAsync);
        }
        else
        {
            await ShowActionsAsync(row); // a document in an album, the favorites or the trash
        }
    }

    private async void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is LibraryRow row && !ToggleSelected(row))
        {
            await ShowActionsAsync(row);
        }
    }

    private async Task ShowActionsAsync(LibraryRow row)
    {
        string[] choices = row.Item.DeletedAt is not null
            ? ["Open", "Restore"]
            : ["Open", "Share", "Save to phone", row.IsFavorite ? "Remove favorite" : "Favorite", "Add to album", "Move to trash"];
        switch (await DisplayActionSheetAsync(row.Item.Name, "Close", null, choices))
        {
            case "Restore" when await _actions.RestoreAsync(this, [row.Item]):
            case "Move to trash" when await _actions.TrashAsync(this, [row.Item]):
            case "Remove favorite" when await _actions.SetFavoriteAsync(this, [row.Item], favorite: false):
                await LoadAsync();
                break;
            case "Favorite" when await _actions.SetFavoriteAsync(this, [row.Item], favorite: true):
                row.Item = row.Item with { IsFavorite = true };
                break;
            case "Add to album":
                await _actions.AddToAlbumAsync(this, [row.Item]);
                break;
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
        await Navigation.PushModalAsync(new ViewerPage(_library, _actions, _player, rows, index, loadMore, () => _listChanged = true));
    }
}
