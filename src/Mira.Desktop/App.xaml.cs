using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Mira.Server;

namespace Mira.Desktop;

public partial class App : System.Windows.Application
{
    private FileStream? _instanceLock;
    private MainWindow? _window;
    private MiraHost? _host;
    private EventWaitHandle? _showRequest;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (UpdateRunner.TryParse(e.Args, out var installDirectory, out var processId))
        {
            _ = UpdateRunner.RunAsync(this, installDirectory, processId);
            return;
        }

        DesktopLaunch launch;
        try
        {
            launch = DesktopLaunch.Resolve();
        }
        catch (LaunchException ex)
        {
            MessageBox.Show(ex.Message, "MIRA cannot start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // One instance per data directory (FR-SRV-010). The lock file is released by the OS even after a crash.
        _instanceLock = TryAcquireInstanceLock(launch.DataDirectory);
        var background = e.Args.Contains(DesktopShell.BackgroundArgument);
        if (_instanceLock is null)
        {
            // Usually it is running hidden next to the clock: starting MIRA again means "show me the window".
            if (background || TryShowRunningInstance(launch.DataDirectory))
            {
                Shutdown();
                return;
            }

            MessageBox.Show(
                $"MIRA is already running with this data folder:\n\n{launch.DataDirectory}\n\nUse the window that is already open.",
                "MIRA is already running", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }

        var shell = new DesktopShell(launch);
        _host = new MiraHost(launch.ToHostOptions(shell));
        var window = new MainWindow(_host, launch, shell);
        MainWindow = _window = window;
        SessionEnding += (_, _) => window.ExitOnClose = true;
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowRequestName(launch.DataDirectory));
        ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.InvokeAsync(window.ShowFromTray), null, Timeout.Infinite, executeOnlyOnce: false);
        if (!background)
        {
            window.Show();
        }

        _ = window.StartAsync();
    }

    private static string ShowRequestName(string dataDirectory) =>
        @"Local\MIRA-show-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory).ToUpperInvariant())))[..32];

    private static bool TryShowRunningInstance(string dataDirectory)
    {
        if (!EventWaitHandle.TryOpenExisting(ShowRequestName(dataDirectory), out var request))
        {
            return false;
        }

        using (request)
        {
            return request.Set();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceLock?.Dispose();
        if (_window is { RestartAfterExit: true } && Environment.ProcessPath is { } exe)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        }

        base.OnExit(e);
    }

    private static FileStream? TryAcquireInstanceLock(string dataDirectory)
    {
        try
        {
            var stream = new FileStream(Path.Combine(dataDirectory, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.DeleteOnClose);
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(Environment.ProcessId);
            return stream;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _host?.Logger?.LogError(e.Exception, "Unhandled UI exception");
        MessageBox.Show($"An unexpected error occurred:\n\n{e.Exception.Message}", "MIRA", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
