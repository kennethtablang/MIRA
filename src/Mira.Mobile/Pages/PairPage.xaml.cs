using Mira.Mobile.Core;

namespace Mira.Mobile.Pages;

/// <summary>Pairing (UC-002, FR-AUT-001..005): QR code with certificate pinning, or manual entry with fingerprint confirmation.</summary>
public partial class PairPage : HudPage
{
    private static readonly Color Bad = Color.FromArgb("#FF3D3D");
    private static readonly Color Info = Color.FromArgb("#8CC7D3");

    private readonly AppSettings _settings;
    private readonly IQrScanner _scanner;
    private readonly IBackupScheduler _scheduler;
    private string _deviceName, _address = "", _port = "47443", _code = "", _status = "";
    private bool _isBusy, _hasStatus;
    private Color _statusColor = Info;

    public PairPage(AppSettings settings, IQrScanner scanner, IBackupScheduler scheduler)
    {
        _settings = settings;
        _scanner = scanner;
        _scheduler = scheduler;
        _deviceName = settings.Connection?.DeviceName
                      ?? $"{DeviceInfo.Current.Manufacturer} {DeviceInfo.Current.Model}".Trim();
        InitializeComponent();
    }

    public string DeviceName { get => _deviceName; set => Set(ref _deviceName, value); }
    public string Address { get => _address; set => Set(ref _address, value); }
    public string Port { get => _port; set => Set(ref _port, value); }
    public string Code { get => _code; set => Set(ref _code, value); }
    public string Status { get => _status; set { Set(ref _status, value); HasStatus = value.Length > 0; } }
    public bool HasStatus { get => _hasStatus; set => Set(ref _hasStatus, value); }
    public Color StatusColor { get => _statusColor; set => Set(ref _statusColor, value); }
    public bool IsWorking { get => _isBusy; set { if (Set(ref _isBusy, value)) OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !_isBusy;
    public bool CanScan => _scanner.IsAvailable;

    protected override void Subscribe()
    {
    }

    protected override void Unsubscribe()
    {
    }

    protected override Task RefreshAsync() => Task.CompletedTask;

    private async void OnScanClicked(object? sender, EventArgs e)
    {
        string? raw;
        try
        {
            raw = await _scanner.ScanAsync();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return;
        }

        if (raw is null)
        {
            return; // cancelled
        }

        if (PairingPayload.TryParse(raw) is not { } payload)
        {
            Fail("That isn't a MIRA pairing code. Scan the QR code on the PC's Devices screen.");
            return;
        }

        await PairAsync(payload.Name ?? "MIRA", payload.Hosts, payload.Port, payload.Fingerprint, payload.Code);
    }

    private async void OnManualClicked(object? sender, EventArgs e)
    {
        var host = Address.Trim();
        if (host.Length == 0 || host.Contains('/') || host.Contains(' '))
        {
            Fail("Enter the PC's address, for example 192.168.1.20.");
            return;
        }

        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535)
        {
            Fail("Enter a port between 1 and 65535 (MIRA uses 47443 unless it was changed).");
            return;
        }

        if (Code.Replace("-", "").Trim().Length != 8)
        {
            Fail("The pairing code has 8 characters, like ABCD-EFGH.");
            return;
        }

        IsWorking = true;
        Status = "Contacting the PC…";
        StatusColor = Info;
        string fingerprint;
        try
        {
            fingerprint = await MiraClient.ReadFingerprintAsync(host, port, CancellationToken.None);
        }
        catch (ServerUnreachableException ex)
        {
            IsWorking = false;
            Fail(ex.Message);
            return;
        }

        IsWorking = false;

        // Without the QR code there's nothing to pin yet: the owner confirms the certificate by eye (trust on first use).
        var trusted = await DisplayAlertAsync("Is this your PC?",
            $"Compare this fingerprint with MIRA › Settings › Certificate fingerprint on the PC:\n\n{Pinning.Display(fingerprint)}\n\nOnly continue if they match.",
            "They match", "Cancel");
        if (!trusted)
        {
            Status = "";
            return;
        }

        await PairAsync(host, [host], port, fingerprint, Code);
    }

    private async Task PairAsync(string serverName, IReadOnlyList<string> hosts, int port, string fingerprint, string code)
    {
        var name = DeviceName.Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("Give this phone a name (up to 100 characters).");
            return;
        }

        IsWorking = true;
        Status = "Pairing…";
        StatusColor = Info;
        try
        {
            var (result, host) = await MiraClient.PairAsync(hosts, port, fingerprint,
                new CompletePairingRequest(code, name, "Android", _settings.InstallationId), CancellationToken.None);
            var connection = new ServerConnection(serverName, hosts, port, fingerprint, result.DeviceId, result.DeviceName, DateTime.UtcNow)
            {
                PreferredHost = host,
            };
            await _settings.SavePairingAsync(connection, result.Token);
            _scheduler.Schedule(_settings);
            Status = "";
            await DisplayAlertAsync("Paired", $"This phone is now linked to {serverName}. Backups start automatically.", "OK");
            await Shell.Current.GoToAsync("//home");
            ((App)Application.Current!).StartForegroundRun(manual: true);
        }
        catch (MiraApiException ex)
        {
            Fail(ex.Code switch
            {
                "PAIRING_EXPIRED" => "That code has expired. Create a new one on the PC.",
                "PAIRING_INVALID" => "That code isn't valid or was already used. Create a new one on the PC.",
                "RATE_LIMITED" => "Too many attempts. Wait a few minutes and try again.",
                _ => ex.Message,
            });
        }
        catch (ServerUnreachableException ex)
        {
            Fail(ex.Message);
        }
        finally
        {
            IsWorking = false;
        }
    }

    private void Fail(string message)
    {
        Status = message;
        StatusColor = Bad;
    }
}
