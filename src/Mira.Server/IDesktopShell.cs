namespace Mira.Server;

/// <param name="KeepRunning">Closing the window hides it in the notification area instead of stopping the server.</param>
/// <param name="StartWithWindows">Start hidden when the user signs in to Windows.</param>
/// <param name="Notifications">Tell the owner next to the clock when something needs attention.</param>
public sealed record DesktopSettings(bool KeepRunning, bool StartWithWindows, bool Notifications = true);

/// <summary>What the dashboard needs from Windows itself. Implemented by the desktop app; absent in tests and headless hosts.</summary>
public interface IDesktopShell
{
    DesktopSettings Settings { get; }

    DesktopSettings Save(DesktopSettings settings);

    /// <summary>Shows a Windows notification, unless the owner turned them off.</summary>
    void Notify(string title, string text);

    /// <summary>Lets the owner choose a folder. Null if they cancel.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Closes MIRA and starts it again.</summary>
    void Restart();

    /// <summary>Opens a file in its default app.</summary>
    void Open(string path);

    /// <summary>Shows a file in File Explorer without opening it.</summary>
    void Reveal(string path);
}
