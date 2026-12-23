using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mira.Server;
using Mira.Server.Updates;

namespace Mira.Desktop;

/// <summary>
/// The "install" launch mode. MIRA can't replace files it is running from, so the freshly downloaded MIRA.exe is
/// started from the staging folder: it waits for the old one to close, swaps the files, and starts the result.
/// </summary>
internal static class UpdateRunner
{
    private const string Argument = "--apply-update";
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(20);

    public static void Launch(string stagedDirectory, string installDirectory)
    {
        var start = new ProcessStartInfo(Path.Combine(stagedDirectory, "MIRA.exe")) { WorkingDirectory = stagedDirectory };
        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(installDirectory));
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var process = Process.Start(start);
    }

    public static bool TryParse(string[] args, out string installDirectory, out int processId)
    {
        processId = 0;
        installDirectory = args.Length == 3 ? args[1] : string.Empty;
        return args.Length == 3 && args[0] == Argument && int.TryParse(args[2], CultureInfo.InvariantCulture, out processId);
    }

    public static async Task RunAsync(App app, string installDirectory, int processId)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = ProgressWindow();
        window.Show();
        try
        {
            await Task.Run(() => Install(installDirectory, processId));
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(installDirectory, "MIRA.exe"))
            {
                WorkingDirectory = installDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "MIRA update", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        app.Shutdown();
    }

    private static void Install(string installDirectory, int processId)
    {
        var staged = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!staged.Equals(UpdateInstaller.StagedDirectory(installDirectory), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("This copy of MIRA is not a downloaded update.");
        }

        if (!WaitForExit(processId))
        {
            throw new InvalidOperationException("MIRA is still running, so the update was not installed. Close MIRA, open it again and retry.");
        }

        UpdateResult result;
        try
        {
            UpdateInstaller.Apply(staged, installDirectory, LockTimeout);
            result = new UpdateResult(true, $"MIRA was updated to version {MiraHost.Version}.");
        }
        catch (Exception ex) when (ex is not UpdateRollbackException)
        {
            result = new UpdateResult(false, $"The update to version {MiraHost.Version} was undone, and MIRA is unchanged. {ex.Message}");
        }

        UpdateInstaller.WriteResult(installDirectory, result);
    }

    private static bool WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(CloseTimeout);
        }
        catch (ArgumentException)
        {
            return true; // already closed
        }
    }

    private static Window ProgressWindow() => new()
    {
        Title = "MIRA update",
        Width = 380,
        Height = 130,
        ResizeMode = ResizeMode.NoResize,
        WindowStyle = WindowStyle.None,
        WindowStartupLocation = WindowStartupLocation.CenterScreen,
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)),
        Background = new SolidColorBrush(Color.FromRgb(0x03, 0x07, 0x0D)),
        Content = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 0, 24, 0),
            Children =
            {
                new TextBlock
                {
                    Text = $"Installing MIRA {MiraHost.Version}…",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xD8, 0xFB, 0xFF)),
                    FontSize = 17,
                    Margin = new Thickness(0, 0, 0, 12),
                },
                new ProgressBar { IsIndeterminate = true, Height = 4 },
            },
        },
    };
}
