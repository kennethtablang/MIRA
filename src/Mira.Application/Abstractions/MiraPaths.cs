namespace Mira.Application.Abstractions;

/// <summary>
/// Locations of MIRA's own working data (database, logs, certificates). These are always separate
/// from the backup-content destination (SRS §2.6).
/// </summary>
public sealed class MiraPaths
{
    public MiraPaths(string dataDirectory)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
    }

    public string DataDirectory { get; }
    public string DatabasePath => Path.Combine(DataDirectory, "mira.db");
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public string CertificatesDirectory => Path.Combine(DataDirectory, "certs");
    public string BackupsDirectory => Path.Combine(DataDirectory, "db-backups");
    public string WebViewDirectory => Path.Combine(DataDirectory, "webview2");
    public string LockFilePath => Path.Combine(DataDirectory, ".lock");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(CertificatesDirectory);
    }
}
