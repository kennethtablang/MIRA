using System.Collections.ObjectModel;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;

namespace Mira.Mobile.Pages;

public sealed record QueueRow(long Id, string Name, string Detail, string StatusText, Color StatusColor, double Progress, bool ShowProgress, string? Error, QueueStatus Status)
{
    public bool HasError => !string.IsNullOrEmpty(Error);
}

/// <summary>Upload queue (SRS §5.1 mobile item 3, FR-UPL-002/006/014) and manual import (FR-BKP-006).</summary>
public partial class QueuePage : HudPage
{
    private const int ListLimit = 300;
    private static readonly Color Selected = Color.FromArgb("#4D00E5FF");
    private static readonly Color Unselected = Color.FromArgb("#1000E5FF");

    private readonly UploadQueue _queue;
    private readonly BackupEngine _engine;
    private string _filter = "active";
    private string _summary = "", _emptyText = "", _pauseText = "PAUSE ALL";
    private bool _hasFailed, _hasPaused;

    public QueuePage(UploadQueue queue, BackupEngine engine)
    {
        _queue = queue;
        _engine = engine;
        InitializeComponent();
    }

    public ObservableCollection<QueueRow> Items { get; } = [];
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string EmptyText { get => _emptyText; set => Set(ref _emptyText, value); }
    public string PauseText { get => _pauseText; set => Set(ref _pauseText, value); }
    public bool HasFailed { get => _hasFailed; set => Set(ref _hasFailed, value); }
    public Color ActiveTabColor => _filter == "active" ? Selected : Unselected;
    public Color PausedTabColor => _filter == "paused" ? Selected : Unselected;
    public Color FailedTabColor => _filter == "failed" ? Selected : Unselected;
    public Color DoneTabColor => _filter == "done" ? Selected : Unselected;

    protected override void Subscribe()
    {
        _queue.Changed += RequestRefresh;
        _engine.StateChanged += OnEngineState;
    }

    protected override void Unsubscribe()
    {
        _queue.Changed -= RequestRefresh;
        _engine.StateChanged -= OnEngineState;
    }

    private void OnEngineState(EngineState _) => RequestRefresh();

    protected override async Task RefreshAsync()
    {
        var summary = await _queue.SummaryAsync();
        Summary = $"{summary.Pending:N0} PENDING · {Format.Bytes(summary.PendingBytes)} · {summary.Completed:N0} DONE";
        HasFailed = summary.Failed > 0;
        _hasPaused = summary.Paused > 0;
        PauseText = _hasPaused ? "RESUME ALL" : "PAUSE ALL";

        QueueStatus[] statuses = _filter switch
        {
            "paused" => [QueueStatus.Paused],
            "failed" => [QueueStatus.Failed],
            "done" => [QueueStatus.Completed],
            _ => [QueueStatus.Uploading, QueueStatus.Pending],
        };
        EmptyText = _filter switch
        {
            "paused" => "Nothing is paused.",
            "failed" => "No failed uploads.",
            "done" => "Nothing backed up yet.",
            _ => "Nothing waiting. New photos and videos are picked up automatically.",
        };

        var state = _engine.State;
        var rows = (await _queue.ListAsync(statuses, ListLimit)).Select(item => ToRow(item, state)).ToList();

        // Replace in place to keep scroll position steady.
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < Items.Count)
            {
                if (Items[i] != rows[i])
                {
                    Items[i] = rows[i];
                }
            }
            else
            {
                Items.Add(rows[i]);
            }
        }

        while (Items.Count > rows.Count)
        {
            Items.RemoveAt(Items.Count - 1);
        }
    }

    private static QueueRow ToRow(QueueItem item, EngineState state)
    {
        var live = item.Status == QueueStatus.Uploading && state.CurrentFile == item.Name;
        var sent = live ? state.CurrentBytes : item.BytesSent;
        var kind = item.Kind switch { MediaKind.Photo => "PHOTO", MediaKind.Video => "VIDEO", _ => "FILE" };
        var detail = item.Status switch
        {
            QueueStatus.Completed => $"{kind} · {Format.Bytes(item.SizeBytes)} · {Format.Ago(item.CompletedAt)}",
            QueueStatus.Uploading or QueueStatus.Pending or QueueStatus.Paused when sent > 0 =>
                $"{kind} · {Format.Bytes(sent)} / {Format.Bytes(item.SizeBytes)}",
            _ => $"{kind} · {Format.Bytes(item.SizeBytes)}",
        };
        var (text, color) = item.Status switch
        {
            QueueStatus.Uploading => (live && state.Phase == RunPhase.Hashing ? "PREPARING" : "UPLOADING", Color.FromArgb("#00E5FF")),
            QueueStatus.Pending => ("PENDING", Color.FromArgb("#8CC7D3")),
            QueueStatus.Paused => ("PAUSED", Color.FromArgb("#FFB300")),
            QueueStatus.Failed => ("FAILED", Color.FromArgb("#FF3D3D")),
            _ => ("BACKED UP", Color.FromArgb("#00FFA3")),
        };
        var progress = item.SizeBytes > 0 ? Math.Clamp((double)sent / item.SizeBytes, 0, 1) : 0;
        return new QueueRow(item.Id, item.Name, detail, text, color, progress,
            item.Status is QueueStatus.Uploading or QueueStatus.Paused && sent > 0, item.Status == QueueStatus.Failed ? item.LastError : null, item.Status);
    }

    private void OnFilterClicked(object? sender, EventArgs e)
    {
        _filter = (string)((Button)sender!).CommandParameter!;
        OnPropertyChanged(nameof(ActiveTabColor));
        OnPropertyChanged(nameof(PausedTabColor));
        OnPropertyChanged(nameof(FailedTabColor));
        OnPropertyChanged(nameof(DoneTabColor));
        Items.Clear();
        RequestRefresh();
    }

    private async void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not QueueRow row)
        {
            return;
        }

        string? action = row.Status switch
        {
            QueueStatus.Failed => await DisplayActionSheetAsync(row.Name, "Close", null, "Retry"),
            QueueStatus.Pending => await DisplayActionSheetAsync(row.Name, "Close", null, "Pause"),
            QueueStatus.Paused => await DisplayActionSheetAsync(row.Name, "Close", null, "Resume"),
            _ => null,
        };
        switch (action)
        {
            case "Retry" or "Resume":
                await _queue.SetStatusAsync(row.Id, QueueStatus.Pending);
                ((App)Application.Current!).StartForegroundRun(manual: true);
                break;
            case "Pause":
                await _queue.SetStatusAsync(row.Id, QueueStatus.Paused);
                break;
        }
    }

    private async void OnPauseClicked(object? sender, EventArgs e)
    {
        if (_hasPaused)
        {
            await _engine.ResumeAllAsync();
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
        else
        {
            await _engine.PauseAllAsync();
        }
    }

    private async void OnRetryClicked(object? sender, EventArgs e)
    {
        await _queue.MoveAllAsync(QueueStatus.Failed, QueueStatus.Pending);
        ((App)Application.Current!).StartForegroundRun(manual: true);
    }

    /// <summary>
    /// Manual selection (FR-BKP-006). Picked files are copied into private storage first so the upload can
    /// resume after a restart even though the picker's access grant is temporary.
    /// </summary>
    private async void OnAddFilesClicked(object? sender, EventArgs e)
    {
        IEnumerable<FileResult?>? picked;
        try
        {
            picked = await FilePicker.Default.PickMultipleAsync(new PickOptions { PickerTitle = "Choose files to back up" });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't open files", ex.Message, "OK");
            return;
        }

        var imports = Path.Combine(FileSystem.AppDataDirectory, "imports");
        Directory.CreateDirectory(imports);
        var items = new List<QueueItem>();
        foreach (var file in (picked ?? []).OfType<FileResult>())
        {
            var id = Guid.NewGuid().ToString("N");
            var target = Path.Combine(imports, id);
            await using (var source = await file.OpenReadAsync())
            await using (var copy = File.Create(target))
            {
                await source.CopyToAsync(copy);
            }

            var info = new FileInfo(target);
            items.Add(new QueueItem
            {
                SourceKey = "import:" + id,
                Uri = target,
                Name = file.FileName,
                MimeType = file.ContentType,
                SizeBytes = info.Length,
                CreatedAt = DateTimeOffset.UtcNow,
                ModifiedAt = DateTimeOffset.UtcNow,
                Kind = MediaKind.File,
            });
        }

        if (items.Count > 0)
        {
            await _queue.AddAsync(items);
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
    }
}
