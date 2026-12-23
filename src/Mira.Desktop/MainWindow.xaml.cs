using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Mira.Application.Storage;
using Mira.Server;
using Mira.Server.Hosting;

namespace Mira.Desktop;

/// <summary>
/// Native window hosting the React UI in WebView2 (SRS §5.1). The window owns the server lifetime:
/// minimizing keeps it running (FR-SRV-008); closing performs a graceful shutdown (FR-SRV-007).
/// </summary>
public partial class MainWindow : Window
{
    private const string WebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private readonly MiraHost _host;
    private readonly DesktopLaunch _launch;
    private readonly DesktopShell _shell;
    private readonly TrayIcon _tray;
    private bool _hostReady;
    private bool _webViewStarted;
    private Action? _primaryAction;
    private Action? _secondaryAction;
    private bool _readyToClose;
    private bool _stopping;
    private bool _updating;
    private Uri? _uiOrigin;

    internal MainWindow(MiraHost host, DesktopLaunch launch, DesktopShell shell)
    {
        _host = host;
        _launch = launch;
        _shell = shell;
        InitializeComponent();
        _tray = new TrayIcon(ShowFromTray, Exit);
        Closed += (_, _) => _tray.Dispose();
        shell.NotificationRequested += (title, text) => Dispatcher.InvokeAsync(() => _tray.Tell(title, text));
        shell.RestartRequested += () => Dispatcher.InvokeAsync(() =>
        {
            RestartAfterExit = true;
            Exit();
        });
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
        Closing += OnClosing;
        StateChanged += (_, _) => OnWindowStateChanged();
        Activated += (_, _) => OnActiveChanged();
        Deactivated += (_, _) => OnActiveChanged();
    }

    /// <summary>Set when closing must really end MIRA, even if it normally keeps running in the background.</summary>
    public bool ExitOnClose { get; set; }

    /// <summary>Closing continues with a new start, for example to open a restored database.</summary>
    public bool RestartAfterExit { get; private set; }

    // ---------- Background ----------

    public void ShowFromTray()
    {
        if (_readyToClose)
        {
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void Exit()
    {
        ExitOnClose = true;
        ShowFromTray(); // shows that MIRA is stopping, and a window that was never shown can't be closed properly
        Close();
    }

    private async void OnVisibilityChanged()
    {
        PostWindowState();
        if (IsVisible)
        {
            await ShowDashboardAsync();
        }
    }

    /// <summary>The dashboard is only created when the window is first shown: starting with Windows stays light.</summary>
    private async Task ShowDashboardAsync()
    {
        if (_hostReady && IsVisible && !_webViewStarted && !_stopping)
        {
            _webViewStarted = true;
            await InitializeWebViewAsync();
        }
    }

    // ---------- Frameless window chrome ----------

    private void OnWindowStateChanged()
    {
        if (WindowState == WindowState.Maximized)
        {
            // A maximized WindowChrome window overhangs the monitor by the (invisible) frame width.
            // Measure the actual overhang against the work area so nothing is clipped and the taskbar stays visible.
            var hwnd = new WindowInteropHelper(this).Handle;
            var dpi = NativeMethods.GetDpiForWindow(hwnd);
            var scale = dpi == 0 ? 1.0 : 96.0 / dpi;
            if (NativeMethods.GetWindowRect(hwnd, out var r) && NativeMethods.GetWorkArea(hwnd) is { } w)
            {
                Frame.Margin = new Thickness(
                    Math.Max(0, w.Left - r.Left) * scale,
                    Math.Max(0, w.Top - r.Top) * scale,
                    Math.Max(0, r.Right - w.Right) * scale,
                    Math.Max(0, r.Bottom - w.Bottom) * scale);
            }
            else
            {
                Frame.Margin = new Thickness(7);
            }

            Frame.BorderThickness = new Thickness(0);
            Root.Margin = new Thickness(0);
        }
        else
        {
            Frame.Margin = new Thickness(0);
            Frame.BorderThickness = new Thickness(1);
            Root.Margin = new Thickness(3);
        }

        PostWindowState();
    }

    private void OnActiveChanged()
    {
        Frame.BorderBrush = new SolidColorBrush(IsActive ? Color.FromArgb(0x66, 0x00, 0xE5, 0xFF) : Color.FromArgb(0x26, 0x00, 0xE5, 0xFF));
        PostWindowState();
    }

    private void PostWindowState()
    {
        if (WebView.CoreWebView2 is { } core)
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "window",
                maximized = WindowState == WindowState.Maximized,
                minimized = WindowState == WindowState.Minimized || !IsVisible, // the UI pauses polling and animation
                active = IsActive,
            }));
        }
    }

    /// <summary>Window commands from the web title bar. Only accepted from our own UI origin.</summary>
    private void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsOwnOrigin(e.Source))
        {
            return;
        }

        string? action;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.GetString() != "window" ||
                !root.TryGetProperty("action", out var a))
            {
                return;
            }

            action = a.GetString();
        }
        catch (JsonException)
        {
            return;
        }

        switch (action)
        {
            case "drag":
                BeginNativeDrag();
                break;
            case "minimize":
                WindowState = WindowState.Minimized;
                break;
            case "toggleMaximize":
                ToggleMaximize();
                break;
            case "close":
                Close();
                break;
            case "sync":
                PostWindowState();
                break;
        }
    }

    /// <summary>Hands the drag to Windows' own move loop (keeps Aero Snap and drag-to-restore).</summary>
    private void BeginNativeDrag()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(hwnd, NativeMethods.WM_NCLBUTTONDOWN, NativeMethods.HTCAPTION, IntPtr.Zero);
    }

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnOverlayCaptionMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
        }
        else if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    internal async Task StartAsync()
    {
        ShowOverlay("Starting…", "Opening the database, checking storage and starting the server.");
        try
        {
            await _host.StartAsync();
        }
        catch (Exception ex)
        {
            ShowOverlay("MIRA could not start", $"{ex.Message}\n\nDetails were written to the log folder:\n{System.IO.Path.Combine(_launch.DataDirectory, "logs")}",
                ("Open log folder", () => OpenExternal(System.IO.Path.Combine(_launch.DataDirectory, "logs"))),
                ("Exit", Exit));
            ShowFromTray(); // a hidden MIRA that isn't working would go unnoticed
            return;
        }

        _host.DeviceApi.StatusChanged += _ => Dispatcher.InvokeAsync(UpdateTitle);
        _host.Storage.Changed += (_, _) => Dispatcher.InvokeAsync(UpdateTitle);
        _host.Updates.ReadyToInstall += staged => Dispatcher.InvokeAsync(() => InstallUpdate(staged));
        UpdateTitle();

        _hostReady = true;
        await ShowDashboardAsync();
    }

    /// <summary>The new version installs itself: it waits for this process to close, replaces the files and starts MIRA.</summary>
    private void InstallUpdate(string stagedDirectory)
    {
        if (_stopping)
        {
            return;
        }

        try
        {
            UpdateRunner.Launch(stagedDirectory, _launch.ExeDirectory);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            _host.Logger?.LogError(ex, "The update installer could not be started");
            _host.Updates.ReportInstallFailure($"The update could not be started: {ex.Message}");
            return;
        }

        _updating = true;
        Exit();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            // The server keeps running; only the interface is unavailable.
            ShowOverlay("Microsoft Edge WebView2 Runtime is required",
                "MIRA's server is running, but its window needs the WebView2 Runtime to display the dashboard. " +
                "Install the Evergreen WebView2 Runtime from Microsoft, then restart MIRA.",
                ("Download WebView2", () => OpenExternal(WebView2DownloadUrl)),
                ("Exit", Exit));
            return;
        }

        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, _host.Paths.WebViewDirectory);
            await WebView.EnsureCoreWebView2Async(environment);
        }
        catch (Exception ex)
        {
            _host.Logger?.LogError(ex, "WebView2 failed to initialize");
            ShowOverlay("The dashboard could not be displayed", $"WebView2 failed to start: {ex.Message}", ("Exit", Exit));
            return;
        }

        var core = WebView.CoreWebView2;
        var dev = _launch.IsDevelopment;
        core.Settings.AreDevToolsEnabled = dev;
        core.Settings.AreDefaultContextMenusEnabled = dev;
        core.Settings.AreBrowserAcceleratorKeysEnabled = dev;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        try
        {
            // Lets CSS `app-region: drag` act as a native title bar (drag, double-click maximize, system menu).
            core.Settings.IsNonClientRegionSupportEnabled = true;
        }
        catch (Exception ex) when (ex is NotImplementedException or InvalidCastException or System.Runtime.InteropServices.COMException)
        {
            // Older runtime: the web title bar falls back to posting "drag" messages.
        }

        core.WebMessageReceived += (_, e) => OnWebMessage(e);

        var start = _launch.DevUiUrl is not null ? new Uri(_launch.DevUiUrl) : _host.AdminBaseUri;
        _uiOrigin = new Uri(start.GetLeftPart(UriPartial.Authority));

        // Hand the UI its API address and the per-launch admin token, only for our own origin.
        var bootstrap = JsonSerializer.Serialize(new
        {
            apiBase = _host.AdminBaseUri.GetLeftPart(UriPartial.Authority),
            token = _host.AdminToken,
            version = MiraHost.Version,
            shell = "wpf",
        });
        var origin = JsonSerializer.Serialize(_uiOrigin.GetLeftPart(UriPartial.Authority));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"if (window.location.origin === {origin}) {{ Object.defineProperty(window, '__MIRA__', {{ value: Object.freeze({bootstrap}) }}); }}");

        core.NavigationStarting += (_, e) =>
        {
            if (!IsOwnOrigin(e.Uri))
            {
                e.Cancel = true;
                OpenExternal(e.Uri);
            }
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternal(e.Uri);
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess)
            {
                WebView.Visibility = Visibility.Visible;
                Overlay.Visibility = Visibility.Collapsed;
                PostWindowState();
            }
            else if (!_stopping)
            {
                ShowOverlay("The dashboard could not be loaded", $"Navigation failed ({e.WebErrorStatus}).",
                    ("Retry", () => WebView.CoreWebView2.Navigate(start.ToString())), ("Exit", Exit));
            }
        };
        core.ProcessFailed += (_, e) =>
        {
            _host.Logger?.LogError("WebView2 process failed: {Kind}", e.ProcessFailedKind);
            if (!_stopping)
            {
                ShowOverlay("The dashboard stopped responding", "The server is still running. Reload the dashboard to continue.",
                    ("Reload", () => WebView.Reload()), ("Exit", Exit));
            }
        };

        core.Navigate(start.ToString());
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_readyToClose)
        {
            return;
        }

        e.Cancel = true;
        if (_stopping)
        {
            return;
        }

        if (!ExitOnClose && _hostReady && _shell.KeepRunning)
        {
            Hide();
            if (_shell.TakeTrayHint())
            {
                _tray.Tell("MIRA is still running", "Phones can keep backing up. Click the icon next to the clock to open MIRA, or right-click it to exit.");
            }

            return;
        }

        _stopping = true;
        WebView.Visibility = Visibility.Collapsed;
        ShowOverlay(_updating ? "Updating…" : RestartAfterExit ? "Restarting…" : "Stopping…", RestartAfterExit
            ? "MIRA is closing and will open again by itself."
            : _updating
            ? "MIRA is closing to install the new version and will open again by itself. Phones continue their backups afterwards."
            : "Finishing in-progress work and shutting down the server. Phones will keep their pending backups until MIRA runs again.");
        try
        {
            await _host.StopAsync();
        }
        catch (Exception ex)
        {
            _host.Logger?.LogError(ex, "Error during shutdown");
        }

        _readyToClose = true;
        Close();
    }

    private void UpdateTitle()
    {
        if (!_host.IsStarted)
        {
            return;
        }

        var api = _host.DeviceApi.Status.State switch
        {
            ServerState.Running => "Server running",
            ServerState.Starting => "Server starting",
            ServerState.Stopping => "Server stopping",
            ServerState.Stopped => "Server stopped",
            _ => "Server error",
        };
        var storage = _host.Storage.Current.Availability switch
        {
            StorageAvailability.Available => _host.Storage.Current.IsLowSpace ? " · Storage low" : string.Empty,
            StorageAvailability.NotConfigured => " · Storage not set up",
            _ => " · Storage unavailable",
        };
        Title = $"MIRA — {api}{storage}";
        _tray.SetText(Title);
    }

    private bool IsOwnOrigin(string uri) =>
        _uiOrigin is not null && Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
        (Uri.Compare(u, _uiOrigin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0 ||
         u.Scheme is "about" or "data");

    private void OpenExternal(string target)
    {
        var ok = Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "file";
        if (!ok)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _host.Logger?.LogWarning("Could not open {Target}: {Message}", target, ex.Message);
        }
    }

    private void ShowOverlay(string title, string detail, (string Label, Action Action)? primary = null, (string Label, Action Action)? secondary = null)
    {
        OverlayTitle.Text = title;
        OverlayDetail.Text = detail;
        Overlay.Visibility = Visibility.Visible;
        _primaryAction = primary?.Action;
        _secondaryAction = secondary?.Action;
        PrimaryAction.Content = primary?.Label;
        PrimaryAction.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        SecondaryAction.Content = secondary?.Label;
        SecondaryAction.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnPrimaryAction(object sender, RoutedEventArgs e) => _primaryAction?.Invoke();

    private void OnSecondaryAction(object sender, RoutedEventArgs e) => _secondaryAction?.Invoke();
}
