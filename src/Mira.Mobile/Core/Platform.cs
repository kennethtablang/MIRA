namespace Mira.Mobile.Core;

/// <summary>Discovers eligible media and opens source files (FR-BKP-002, FR-BKP-010).</summary>
public interface IMediaSource
{
    /// <summary>True when the app may read the photo and video library.</summary>
    bool HasMediaAccess { get; }

    /// <summary>Asks for media permissions. Returns whether access was granted (FR-BKP-012).</summary>
    Task<bool> RequestMediaAccessAsync();

    /// <summary>All photos and/or videos currently in the shared media library.</summary>
    IReadOnlyList<QueueItem> Scan(bool photos, bool videos);

    /// <summary>True when the app may read documents anywhere in shared storage ("All files access").</summary>
    bool HasDocumentAccess { get; }

    /// <summary>
    /// Asks for document access. On Android 11+ this opens the system "All files access" screen, so the answer
    /// is only known when the user comes back; the return value is the access at the time of the call.
    /// </summary>
    Task<bool> RequestDocumentAccessAsync();

    /// <summary>Documents (PDF, Office, text, e-books) in shared storage. Empty without document access.</summary>
    IReadOnlyList<QueueItem> ScanDocuments();

    /// <summary>Opens the original bytes. Throws <see cref="FileNotFoundException"/> if the file no longer exists.</summary>
    Stream Open(QueueItem item);
}

/// <summary>The system file picker (FR-BKP-006).</summary>
public interface IDocumentPicker
{
    /// <summary>Lets the user choose any number of files. Empty if they cancel.</summary>
    Task<IReadOnlyList<ImportSource>> PickAsync();
}

/// <summary>Device state that decides whether backup may run now (FR-UPL-012/013).</summary>
public interface IDeviceConditions
{
    bool IsOnUnmeteredNetwork { get; }
    bool IsOnline { get; }
    bool IsCharging { get; }
}

/// <summary>Background scheduling through the OS (WorkManager on Android, FR-UPL-005).</summary>
public interface IBackupScheduler
{
    /// <summary>(Re)applies the periodic and new-media triggers with the current Wi-Fi/charging constraints.</summary>
    void Schedule(AppSettings settings);

    /// <summary>
    /// Runs a backup pass soon, in the background, honouring the Wi-Fi/charging constraints. A manual run also
    /// goes ahead when automatic backup is switched off (used for files shared into MIRA).
    /// </summary>
    void RunSoon(AppSettings settings, bool manual = false);

    void Cancel();
}

/// <summary>Saves restored files where the user can find them.</summary>
public interface IFileSaver
{
    /// <summary>Creates a file in Downloads/MIRA and returns a stream plus a commit callback that makes it visible.</summary>
    (Stream Stream, Func<bool, Task> Finish) CreateDownload(string fileName, string mimeType);
}

/// <summary>Plays a backed-up video straight from the PC.</summary>
public interface IVideoPlayer
{
    void Play(BackupItemDto item);
}

/// <summary>Backup progress and completion notifications.</summary>
public interface IBackupNotifications
{
    /// <summary>False until the user allows notifications (Android 13+ asks at runtime).</summary>
    bool CanNotify { get; }

    /// <summary>Asks for the notification permission once; later calls return the current state without asking.</summary>
    Task<bool> RequestPermissionOnceAsync();
}

/// <summary>Reads a pairing QR code with the camera.</summary>
public interface IQrScanner
{
    bool IsAvailable { get; }

    /// <summary>Returns the raw QR text, or null if the user cancelled.</summary>
    Task<string?> ScanAsync();
}
