using System.Collections.ObjectModel;
using System.Windows.Input;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

public sealed record LibraryRow(BackupItemDto Item)
{
    public string Badge => Item.Category switch { "Photo" => "IMG", "Video" => "VID", "Audio" => "AUD", "Document" => "DOC", _ => "BIN" };

    public string Detail => $"{Format.Bytes(Item.SizeBytes)} · {(Item.OriginalCreatedAt ?? Item.UploadedAt).ToLocalTime():d MMM yyyy}";
}

/// <summary>Backup library: browse, search, preview and restore (SRS §5.1 mobile item 4, §3.7).</summary>
public partial class LibraryPage : HudPage
{
    private const int PageSize = 50;
    private static readonly Color Selected = Color.FromArgb("#4D00E5FF");
    private static readonly Color Unselected = Color.FromArgb("#1000E5FF");

    private readonly AppSettings _settings;
    private readonly IFileSaver _saver;
    private string _search = "", _category = "", _summary = "", _emptyText = "", _downloadTitle = "";
    private bool _isLoading, _isDownloading, _hasMore, _loadingMore, _loadedOnce;
    private double _downloadProgress;
    private int _page;
    private CancellationTokenSource? _downloadCts;

    public LibraryPage(AppSettings settings, IFileSaver saver)
    {
        _settings = settings;
        _saver = saver;
        ReloadCommand = new Command(() => _ = LoadAsync(reset: true));
        InitializeComponent();
    }

    public ObservableCollection<LibraryRow> Items { get; } = [];
    public ICommand ReloadCommand { get; }
    public string Search { get => _search; set => Set(ref _search, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string EmptyText { get => _emptyText; set => Set(ref _emptyText, value); }
    public bool IsLoading { get => _isLoading; set => Set(ref _isLoading, value); }
    public bool IsDownloading { get => _isDownloading; set => Set(ref _isDownloading, value); }
    public string DownloadTitle { get => _downloadTitle; set => Set(ref _downloadTitle, value); }
    public double DownloadProgress { get => _downloadProgress; set => Set(ref _downloadProgress, value); }
    public Color AllColor => _category == "" ? Selected : Unselected;
    public Color PhotoColor => _category == "Photo" ? Selected : Unselected;
    public Color VideoColor => _category == "Video" ? Selected : Unselected;
    public Color DocColor => _category == "Document" ? Selected : Unselected;

    protected override void Subscribe() => _settings.Changed += OnSettingsChanged;

    protected override void Unsubscribe() => _settings.Changed -= OnSettingsChanged;

    private void OnSettingsChanged() => _loadedOnce = false;

    protected override Task RefreshAsync() => _loadedOnce ? Task.CompletedTask : LoadAsync(reset: true);

    private async Task<MiraClient?> CreateClientAsync()
    {
        if (_settings.Connection is not { } connection || await _settings.GetTokenAsync() is not { } token)
        {
            EmptyText = "Pair this phone with MIRA to browse its backups.";
            return null;
        }

        return new MiraClient(connection, token, _settings.SetPreferredHost);
    }

    private async Task LoadAsync(bool reset)
    {
        if (_loadingMore || (!reset && !_hasMore))
        {
            return;
        }

        _loadingMore = true;
        IsLoading = reset;
        try
        {
            using var client = await CreateClientAsync();
            if (client is null)
            {
                Items.Clear();
                Summary = "";
                return;
            }

            var page = reset ? 1 : _page + 1;
            var result = await client.ListFilesAsync(Search, _category.Length == 0 ? null : _category, page, PageSize, CancellationToken.None);
            if (reset)
            {
                Items.Clear();
            }

            foreach (var item in result.Items)
            {
                Items.Add(new LibraryRow(item));
            }

            _page = page;
            _hasMore = result.HasMore;
            _loadedOnce = true;
            Summary = $"{result.TotalCount:N0} FILE(S) ON {_settings.Connection!.ServerName.ToUpperInvariant()}";
            EmptyText = Search.Length > 0 ? "No files match your search." : "No backups from this phone yet.";
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException)
        {
            EmptyText = ex.Message;
            if (reset)
            {
                Items.Clear();
            }
        }
        finally
        {
            _loadingMore = false;
            IsLoading = false;
        }
    }

    private void OnSearch(object? sender, EventArgs e) => _ = LoadAsync(reset: true);

    private void OnLoadMore(object? sender, EventArgs e) => _ = LoadAsync(reset: false);

    private void OnCategoryClicked(object? sender, EventArgs e)
    {
        _category = (string)((Button)sender!).CommandParameter!;
        OnPropertyChanged(nameof(AllColor));
        OnPropertyChanged(nameof(PhotoColor));
        OnPropertyChanged(nameof(VideoColor));
        OnPropertyChanged(nameof(DocColor));
        _ = LoadAsync(reset: true);
    }

    private async void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not LibraryRow row || IsDownloading)
        {
            return;
        }

        var action = await DisplayActionSheetAsync(row.Item.Name, "Close", null, "Open", "Save to phone");
        if (action == "Open")
        {
            await PreviewAsync(row.Item);
        }
        else if (action == "Save to phone")
        {
            await RestoreAsync(row.Item);
        }
    }

    /// <summary>Downloads to the cache and hands the file to a viewer app.</summary>
    private async Task PreviewAsync(BackupItemDto item)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, "preview");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir))
        {
            File.Delete(old); // keep at most one preview around
        }

        var path = Path.Combine(dir, SafeName(item.Name));
        var ok = await DownloadAsync(item, () => (File.Create(path), success =>
        {
            if (!success)
            {
                File.Delete(path);
            }

            return Task.CompletedTask;
        }));
        if (ok)
        {
            await Launcher.Default.OpenAsync(new OpenFileRequest(item.Name, new ReadOnlyFile(path, item.MimeType)));
        }
    }

    /// <summary>Restore into Pictures/Movies/Download › MIRA (FR-LIB restore).</summary>
    private async Task RestoreAsync(BackupItemDto item)
    {
        if (await DownloadAsync(item, () => _saver.CreateDownload(SafeName(item.Name), item.MimeType)))
        {
            await DisplayAlertAsync("Saved", $"{item.Name} was restored to this phone (folder \"MIRA\").", "OK");
        }
    }

    private async Task<bool> DownloadAsync(BackupItemDto item, Func<(Stream Stream, Func<bool, Task> Finish)> open)
    {
        using var client = await CreateClientAsync();
        if (client is null)
        {
            return false;
        }

        _downloadCts = new CancellationTokenSource();
        DownloadTitle = item.Name;
        DownloadProgress = 0;
        IsDownloading = true;
        var (stream, finish) = open();
        var success = false;
        try
        {
            var progress = new Progress<long>(bytes => DownloadProgress = item.SizeBytes > 0 ? (double)bytes / item.SizeBytes : 0);
            await client.DownloadAsync(item.FileId, stream, progress, _downloadCts.Token);
            success = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException)
        {
            await DisplayAlertAsync("Download failed", ex.Message, "OK");
        }
        finally
        {
            await finish(success);
            IsDownloading = false;
            _downloadCts.Dispose();
            _downloadCts = null;
        }

        return success;
    }

    private void OnCancelDownload(object? sender, EventArgs e) => _downloadCts?.Cancel();

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "file" : clean;
    }
}
