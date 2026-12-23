using Mira.Mobile.Core;

namespace Mira.Mobile.Hud;

/// <summary>Progress panel for one download at a time, with a Cancel button. Hidden while idle.</summary>
public sealed class DownloadPanel : Border
{
    private readonly Label _title = new() { LineBreakMode = LineBreakMode.MiddleTruncation };
    private readonly ProgressBar _bar = new() { HeightRequest = 6 };
    private CancellationTokenSource? _cts;

    public DownloadPanel()
    {
        SetDynamicResource(StyleProperty, "Panel");
        BackgroundColor = Color.FromArgb("#F2050C14");
        Background = new SolidColorBrush(Color.FromArgb("#F2050C14"));
        IsVisible = false;
        var cancel = new Button { Text = "CANCEL" };
        cancel.Clicked += (_, _) => Cancel();
        Content = new VerticalStackLayout { Spacing = 6, Children = { _title, _bar, cancel } };
    }

    public void Cancel() => _cts?.Cancel();

    /// <summary>Runs a download, showing its progress. False if it was cancelled, failed, or another one is running.</summary>
    public async Task<bool> RunAsync(Page page, string title, Func<IProgress<double>, CancellationToken, Task> download)
    {
        if (_cts is not null)
        {
            return false;
        }

        var cts = _cts = new CancellationTokenSource();
        _title.Text = title;
        _bar.Progress = 0;
        IsVisible = true;
        string? error = null;
        try
        {
            await download(new Progress<double>(p => _bar.Progress = p), cts.Token);
            return true;
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or HttpRequestException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        finally
        {
            IsVisible = false;
            _cts = null;
            cts.Dispose();
        }

        await page.DisplayAlertAsync("Download failed", error, "OK");
        return false;
    }
}
