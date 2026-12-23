using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Abstractions;
using Mira.Application.Devices;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Domain.Enums;
using Mira.Server;
using Mira.Server.Endpoints;
using Mira.Server.Security;

namespace Mira.Tests.Support;

/// <summary>
/// Runs the real embedded server (both Kestrel hosts, SQLite, HTTPS) against temporary folders.
/// The device client pins the server certificate fingerprint, exactly as the mobile app will.
/// </summary>
public sealed class MiraTestHost : IAsyncDisposable
{
    public const int ChunkSize = 64 * 1024;
    public const string VolumeId = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly List<HttpClient> _clients = [];

    private readonly int _chunkSize;

    private MiraTestHost(string root, int chunkSize)
    {
        Root = root;
        _chunkSize = chunkSize;
        Volumes = new FakeVolumeProvider();
        Volume = Volumes.Add(VolumeId, Path.Combine(root, "ExternalDrive"), "Backup Drive");
    }

    public string Root { get; }
    public string DataDirectory => Path.Combine(Root, "Data");
    public FakeVolumeProvider Volumes { get; }
    public VolumeInfo Volume { get; }
    public MiraHost Host { get; private set; } = null!;
    public HttpClient Admin { get; private set; } = null!;
    public int DevicePort { get; private set; }

    /// <summary>Set before a restart to stand in for the desktop app.</summary>
    public IDesktopShell? Shell { get; set; }

    public static async Task<MiraTestHost> StartAsync(int chunkSize = ChunkSize)
    {
        var root = Path.Combine(Path.GetTempPath(), "mira-tests", Guid.NewGuid().ToString("N"));
        var test = new MiraTestHost(root, chunkSize);
        await test.StartHostAsync();
        return test;
    }

    /// <summary>Simulates closing and relaunching MIRA on the same data directory.</summary>
    public async Task RestartAsync()
    {
        await StopAsync();
        await StartAgainAsync();
    }

    public async Task StopAsync()
    {
        await Host.StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    public Task StartAgainAsync() => StartHostAsync();

    /// <summary>Direct database access while the host is stopped, to fabricate crash states.</summary>
    public Mira.Infrastructure.Persistence.MiraDbContext OpenDatabase() =>
        new(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Mira.Infrastructure.Persistence.MiraDbContext>()
            .UseSqlite($"Data Source={Path.Combine(DataDirectory, "mira.db")}").Options);

    public string DestinationRoot => Path.Combine(Volume.RootPath, "MIRA");

    private async Task StartHostAsync()
    {
        // Another test process can take the free port before this host does; then try another one.
        for (var attempt = 1; ; attempt++)
        {
            await TryStartHostAsync();
            if (Host.DeviceApi.Status.State == Mira.Server.Hosting.ServerState.Running || attempt == 5)
            {
                return;
            }

            await StopAsync();
        }
    }

    private async Task TryStartHostAsync()
    {
        DevicePort = GetFreePort();
        Host = new MiraHost(new MiraHostOptions
        {
            DataDirectory = DataDirectory,
            DeviceApiPort = DevicePort,
            DeviceApiListenAddress = IPAddress.Loopback,
            AdminPort = 0,
            EnableFileLogging = false,
            Shell = Shell,
            ConfigureUploads = o =>
            {
                o.ChunkSizeBytes = _chunkSize;
                o.FreeSpaceReserveBytes = 0;
                o.MaxActiveSessionsPerDevice = 3;
            },
            ConfigureStorage = o => o.MonitorInterval = TimeSpan.FromMilliseconds(200),
            ConfigureServices = s => s.AddSingleton<IVolumeProvider>(Volumes),
        });
        await Host.StartAsync();

        Admin = Track(new HttpClient { BaseAddress = Host.AdminBaseUri });
        Admin.DefaultRequestHeaders.Add(MiraAuth.AdminTokenHeader, Host.AdminToken);
    }

    public HttpClient CreateAnonymousDeviceClient()
    {
        var fingerprint = Host.CertificateFingerprint;
        var handler = new HttpClientHandler
        {
            // Certificate pinning: trust only the server's self-signed certificate.
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null && Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256)) == fingerprint,
        };
        return Track(new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{DevicePort}") });
    }

    public HttpClient CreateDeviceClient(string token)
    {
        var client = CreateAnonymousDeviceClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task ConfigureDestinationAsync(string folder = "MIRA")
    {
        var response = await Admin.PutAsJsonAsync("/api/v1/storage/destination", new SetDestinationRequest(VolumeId, folder), Json);
        await EnsureSuccess(response);
    }

    public async Task<(HttpClient Client, PairingResultDto Device)> PairDeviceAsync(string name = "Test Phone")
    {
        var created = await ReadAsync<PairingCreatedDto>(await Admin.PostAsync("/api/v1/devices/pairing", null));
        var anonymous = CreateAnonymousDeviceClient();
        var result = await ReadAsync<PairingResultDto>(await anonymous.PostAsJsonAsync("/api/v1/devices/pairing/complete",
            new CompletePairingRequest(created.Code, name, DevicePlatform.Android, "install-" + Guid.NewGuid()), Json));
        return (CreateDeviceClient(result.Token), result);
    }

    /// <summary>Uploads a file the way the mobile client will: create session, PUT chunks, complete.</summary>
    public static async Task<UploadCompletedDto> UploadAsync(HttpClient device, string name, byte[] content, DateTimeOffset? created = null)
    {
        var session = await CreateUploadAsync(device, name, content, created);
        await SendChunksAsync(device, session, content, Enumerable.Range(0, session.TotalChunks));
        return await ReadAsync<UploadCompletedDto>(await device.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null));
    }

    public static async Task<UploadSessionDto> CreateUploadAsync(
        HttpClient device, string name, byte[] content, DateTimeOffset? created = null, string? sha256 = null, string? clientReference = null)
    {
        var request = new CreateUploadRequest(name, content.Length, sha256 ?? Sha256(content), null, created, created, clientReference);
        return await ReadAsync<UploadSessionDto>(await device.PostAsJsonAsync("/api/v1/uploads", request, Json));
    }

    public static async Task SendChunksAsync(HttpClient device, UploadSessionDto session, byte[] content, IEnumerable<int> indices)
    {
        foreach (var i in indices)
        {
            var response = await SendChunkAsync(device, session, content, i);
            await EnsureSuccess(response);
        }
    }

    public static Task<HttpResponseMessage> SendChunkAsync(HttpClient device, UploadSessionDto session, byte[] content, int index, string? chunkHash = null)
    {
        var offset = index * session.ChunkSize;
        var length = Math.Min(session.ChunkSize, content.Length - offset);
        var body = new ByteArrayContent(content, offset, length);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.Add("X-Chunk-Sha256", chunkHash ?? Convert.ToHexStringLower(SHA256.HashData(content.AsSpan(offset, length))));
        return device.PutAsync($"/api/v1/uploads/{session.UploadId}/chunks/{index}", body);
    }

    public static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        await EnsureSuccess(response);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    public static async Task<JsonElement> ReadProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected} but got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    public static async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            Assert.Fail($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} returned {(int)response.StatusCode}: " +
                        await response.Content.ReadAsStringAsync());
        }
    }

    /// <summary>Waits until the storage monitor reports the expected availability.</summary>
    public async Task WaitForStorageAsync(StorageAvailability expected)
    {
        for (var i = 0; i < 50 && Host.Storage.Current.Availability != expected; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(expected, Host.Storage.Current.Availability);
    }

    private HttpClient Track(HttpClient client)
    {
        _clients.Add(client);
        return client;
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        await Host.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
