using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Mira.Server;

namespace Mira.Desktop;

public partial class App : System.Windows.Application
{
    private FileStream? _instanceLock;
    private MiraHost? _host;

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
        if (_instanceLock is null)
        {
            MessageBox.Show(
                $"MIRA is already running with this data folder:\n\n{launch.DataDirectory}\n\nUse the window that is already open.",
                "MIRA is already running", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }

        _host = new MiraHost(launch.ToHostOptions());
        var window = new MainWindow(_host, launch);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceLock?.Dispose();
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
