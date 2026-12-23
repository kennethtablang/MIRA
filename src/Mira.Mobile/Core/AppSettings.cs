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

    /// <summary>An address the user typed for use away from home, such as the PC's Tailscale name.</summary>
    public string? RemoteHost { get; init; }

    public IEnumerable<string> HostsInOrder
    {
        get
        {
            var all = (RemoteHost is { } remote ? Hosts.Append(remote) : Hosts).Distinct().ToList();
            return PreferredHost is { } preferred && all.Contains(preferred) ? all.Where(h => h != preferred).Prepend(preferred) : all;
        }
    }
}

/// <summary>User preferences and the pairing record (FR-BKP-001/005, FR-UPL-012/013).</summary>
public sealed class AppSettings
{
    private const string TokenKey = "mira.device-token";
    private const string ConnectionKey = "mira.connection";
    private const int MaxHosts = 10;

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

    /// <summary>Off by default: it needs "All files access", which the user grants in Android settings.</summary>
    public bool IncludeDocuments
    {
        get => Preferences.Get("backup.documents", false);
        set => Set("backup.documents", value);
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

    /// <summary>
    /// Remembers the addresses the PC reports, newest first. This is how a phone paired before a VPN was set up learns
    /// the VPN address. Safe because every connection still checks the pinned certificate.
    /// </summary>
    public void LearnHosts(IReadOnlyList<string>? reported)
    {
        if (reported is not { Count: > 0 } || Connection is not { } c)
        {
            return;
        }

        var hosts = reported.Concat(c.Hosts).Distinct().Take(MaxHosts).ToList();
        if (!hosts.SequenceEqual(c.Hosts))
        {
            Preferences.Set(ConnectionKey, JsonSerializer.Serialize(c with { Hosts = hosts }, Json.Options));
        }
    }

    public void SetRemoteHost(string? host)
    {
        if (Connection is { } c && c.RemoteHost != host)
        {
            Preferences.Set(ConnectionKey, JsonSerializer.Serialize(c with { RemoteHost = host }, Json.Options));
            Changed?.Invoke();
        }
    }

    public async Task SavePairingAsync(ServerConnection connection, string token)
    {
        // Pairing the same PC again keeps the address the user typed for it.
        if (Connection is { } old && old.Fingerprint == connection.Fingerprint)
        {
            connection = connection with { RemoteHost = old.RemoteHost };
        }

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
        RemoteLibrary.ClearCache();
        Changed?.Invoke();
    }

    private void Set(string key, bool value)
    {
        Preferences.Set(key, value);
        Changed?.Invoke();
    }
}
