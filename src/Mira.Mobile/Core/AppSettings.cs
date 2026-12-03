using System.Text.Json;

namespace Mira.Mobile.Core;

/// <summary>A paired server. The bearer token lives separately in <see cref="SecureStorage"/> (Android Keystore).</summary>
public sealed record ServerConnection(
    string ServerName,
    IReadOnlyList<string> Hosts,
    int Port,
    string Fingerprint,
    Guid DeviceId,
    string DeviceName,
    DateTime PairedAt)
{
    /// <summary>The address that answered last; tried first next time.</summary>
    public string? PreferredHost { get; init; }

    public IEnumerable<string> HostsInOrder =>
        PreferredHost is { } preferred && Hosts.Contains(preferred) ? Hosts.Where(h => h != preferred).Prepend(preferred) : Hosts;
}

/// <summary>User preferences and the pairing record (FR-BKP-001/005, FR-UPL-012/013).</summary>
public sealed class AppSettings
{
    private const string TokenKey = "mira.device-token";
    private const string ConnectionKey = "mira.connection";

    public event Action? Changed;

    public bool BackupEnabled
    {
        get => Preferences.Get("backup.enabled", true);
        set => Set("backup.enabled", value);
    }

    public bool IncludePhotos
    {
        get => Preferences.Get("backup.photos", true);
        set => Set("backup.photos", value);
    }

    public bool IncludeVideos
    {
        get => Preferences.Get("backup.videos", true);
        set => Set("backup.videos", value);
    }

    public bool WifiOnly
    {
        get => Preferences.Get("backup.wifi-only", true);
        set => Set("backup.wifi-only", value);
    }

    public bool ChargingOnly
    {
        get => Preferences.Get("backup.charging-only", false);
        set => Set("backup.charging-only", value);
    }

    public DateTime? LastSuccessfulBackup
    {
        get => Preferences.ContainsKey("backup.last-success") ? Preferences.Get("backup.last-success", DateTime.MinValue) : null;
        set
        {
            if (value is { } v)
            {
                Preferences.Set("backup.last-success", v);
            }
            else
            {
                Preferences.Remove("backup.last-success");
            }

            Changed?.Invoke();
        }
    }

    /// <summary>Stable random id for this installation, sent when pairing so the owner can tell re-pairs apart.</summary>
    public string InstallationId
    {
        get
        {
            var id = Preferences.Get("install.id", string.Empty);
            if (id.Length == 0)
            {
                id = Guid.NewGuid().ToString("N");
                Preferences.Set("install.id", id);
            }

            return id;
        }
    }

    public ServerConnection? Connection
    {
        get
        {
            var json = Preferences.Get(ConnectionKey, string.Empty);
            if (json.Length == 0)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<ServerConnection>(json, Json.Options);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    public void SetPreferredHost(string host)
    {
        if (Connection is { } c && c.PreferredHost != host)
        {
            Preferences.Set(ConnectionKey, JsonSerializer.Serialize(c with { PreferredHost = host }, Json.Options));
        }
    }

    public async Task SavePairingAsync(ServerConnection connection, string token)
    {
        await SecureStorage.Default.SetAsync(TokenKey, token);
        Preferences.Set(ConnectionKey, JsonSerializer.Serialize(connection, Json.Options));
        Changed?.Invoke();
    }

    public async Task<string?> GetTokenAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(TokenKey);
        }
        catch (Exception)
        {
            // Keystore entries can be lost (e.g. after a device restore). Treat as unpaired.
            return null;
        }
    }

    public void ForgetServer()
    {
        SecureStorage.Default.Remove(TokenKey);
        Preferences.Remove(ConnectionKey);
        Changed?.Invoke();
    }

    private void Set(string key, bool value)
    {
        Preferences.Set(key, value);
        Changed?.Invoke();
    }
}
