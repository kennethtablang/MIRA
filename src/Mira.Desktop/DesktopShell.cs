using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using Mira.Server;

namespace Mira.Desktop;

/// <summary>Windows features for the dashboard: background settings, the folder picker, and opening files.</summary>
internal sealed class DesktopShell : IDesktopShell
{
    public const string BackgroundArgument = "--background";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "MIRA";

    private sealed record Saved(bool KeepRunning = true, bool TrayHintShown = false, bool Notifications = true);

    private readonly string _path;
    private readonly string _command;
    private Saved _saved = new();

    public DesktopShell(DesktopLaunch launch)
    {
        _path = Path.Combine(launch.DataDirectory, "desktop.json");
        _command = $"\"{Path.Combine(launch.ExeDirectory, "MIRA.exe")}\" {BackgroundArgument}";
        try
        {
            if (File.Exists(_path))
            {
                _saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path)) ?? new Saved();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Defaults are fine; the file is written again on the next change.
        }
    }

    public bool KeepRunning => _saved.KeepRunning;

    /// <summary>True only for this copy of MIRA: another folder's entry isn't ours to report or remove.</summary>
    public DesktopSettings Settings => new(_saved.KeepRunning, RunCommand() == _command, _saved.Notifications);

    public DesktopSettings Save(DesktopSettings settings)
    {
        Store(_saved with { KeepRunning = settings.KeepRunning, Notifications = settings.Notifications });
        if (settings.StartWithWindows != Settings.StartWithWindows)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (settings.StartWithWindows)
            {
                key.SetValue(RunValue, _command);
            }
            else
            {
                key.DeleteValue(RunValue, throwOnMissingValue: false);
            }
        }

        return Settings;
    }

    /// <summary>True once per installation: the first time MIRA disappears into the notification area, it says so.</summary>
    public bool TakeTrayHint()
    {
        if (_saved.TrayHintShown)
        {
            return false;
        }

        Store(_saved with { TrayHintShown = true });
        return true;
    }

    /// <summary>Raised on a background thread.</summary>
    public event Action<string, string>? NotificationRequested;

    public void Notify(string title, string text)
    {
        if (_saved.Notifications)
        {
            NotificationRequested?.Invoke(title, text);
        }
    }

    public Task<string?> PickFolderAsync(string title) => System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(System.Windows.Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }).Task;

    /// <summary>Raised on a background thread.</summary>
    public event Action? RestartRequested;

    public void Restart() => RestartRequested?.Invoke();

    public void Open(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw Mira.Application.Common.MiraException.Validation($"Windows could not open this file: {ex.Message}");
        }
    }

    public void Reveal(string path)
    {
        // Explorer needs this exact quoting. File names can't contain quotes.
        using var process = Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" });
    }

    private static string? RunCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) as string;
    }

    private void Store(Saved saved)
    {
        _saved = saved;
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Applies until MIRA is closed.
        }
    }
}
