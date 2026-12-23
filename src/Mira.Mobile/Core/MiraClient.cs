using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Mira.Mobile.Core;

public static class Pinning
{
    public static bool IsFingerprint(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static string Of(X509Certificate2 certificate) => Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));

    /// <summary>"AB:CD:..." as shown on the desktop Settings page.</summary>
    public static string Display(string fingerprint) =>
        string.Join(':', Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2))).ToUpperInvariant();

    /// <summary>
    /// An HTTP handler that trusts exactly one certificate. MIRA servers are self-signed LAN hosts with no public
    /// domain (FR-CON-006), so the SHA-256 fingerprint from the pairing QR code replaces CA validation.
    /// Host-name mismatches are expected (phones connect by IP) and are ignored; the fingerprint is what matters.
    /// </summary>
    public static HttpMessageHandler CreateHandler(string fingerprint) => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            certificate is not null && CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(Of(certificate)), Convert.FromHexString(fingerprint)),
    };
}

/// <summary>A failure reported by the server in its problem+json shape (SRS §10).</summary>
public sealed class MiraApiException(HttpStatusCode status, string code, string message, JsonElement? body) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public JsonElement? Body { get; } = body;

    public IReadOnlyList<int> MissingChunks =>
        Body is { } b && b.TryGetProperty("missingChunks", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Select(e => e.GetInt32()).ToList()
            : [];
}

/// <summary>The server could not be reached on any of its addresses (FR-UPL-004).</summary>
public sealed class ServerUnreachableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Device API client with certificate pinning and multi-address fail-over.</summary>
public sealed class MiraClient : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10); // a sleeping VPN can take several seconds
    private static readonly TimeSpan ProbeStagger = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(5);

    private readonly ServerConnection _connection;
    private readonly HttpClient _http;
    private readonly Action<string>? _onHostSelected;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private volatile Uri? _base;
    private volatile Failure? _failure;

    private sealed record Failure(DateTime At, ServerUnreachableException Error);

    public MiraClient(ServerConnection connection, string token, Action<string>? onHostSelected = null)
    {
        _connection = connection;
        _onHostSelected = onHostSelected;
        _http = new HttpClient(Pinning.CreateHandler(connection.Fingerprint))
        {
            // Chunks are 8 MiB and completion re-hashes the whole file on the server; allow slow links.
            Timeout = TimeSpan.FromMinutes(20),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MIRA-Android", AppInfo.Current.VersionString));
    }

    public string? ActiveHost => _base?.Host;

    /// <summary>Looks for the server again on the next call, e.g. after the user asks to refresh.</summary>
    public void ForgetRoute()
    {
        _base = null;
        _failure = null;
    }

    /// <summary>
    /// Finds an address that answers with the pinned certificate (FR-UPL-003, FR-CON-001). Addresses are tried almost
    /// together, in order of preference, so being away from home doesn't cost a timeout per home address.
    /// </summary>
    private async Task<Uri> EnsureReachableAsync(CancellationToken ct)
    {
        if (_base is { } known)
        {
            return known;
        }

        await _probeGate.WaitAsync(ct);
        try
        {
            if (_base is { } found)
            {
                return found;
            }

            // Many thumbnails may be waiting here; they share one failure instead of each probing again.
            if (_failure is { } failure && DateTime.UtcNow - failure.At < FailureLifetime)
            {
                throw new ServerUnreachableException(failure.Error.Message, failure.Error.InnerException);
            }

            var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = _connection.HostsInOrder.Select((host, i) => ProbeAsync(host, i * ProbeStagger, race.Token)).ToList();
            Exception? last = null;
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var (host, uri, error) = await finished;
                if (uri is not null)
                {
                    race.Cancel();
                    _base = uri;
                    _failure = null;
                    _onHostSelected?.Invoke(host);
                    return uri;
                }

                last = error;
            }

            ct.ThrowIfCancellationRequested();
            var unreachable = new ServerUnreachableException(
                $"Can't reach {_connection.ServerName}. Make sure MIRA is running on the PC and this phone is on the same network or your VPN is on.", last);
            _failure = new Failure(DateTime.UtcNow, unreachable);
            throw unreachable;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private async Task<(string Host, Uri? Base, Exception? Error)> ProbeAsync(string host, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probe.CancelAfter(ProbeTimeout);
            var candidate = BuildBase(host, _connection.Port);
            using var response = await _http.GetAsync(new Uri(candidate, "api/v1/health"), probe.Token);
            return response.IsSuccessStatusCode
                ? (host, candidate, null)
                : (host, null, new HttpRequestException($"{host} answered {(int)response.StatusCode}."));
        }
        catch (Exception ex)
        {
            return (host, null, ex); // the caller decides once every address has answered or failed
        }
    }

    public Task<DeviceServerStatusDto> GetStatusAsync(CancellationToken ct) => SendAsync<DeviceServerStatusDto>(HttpMethod.Get, "server/status", null, ct);

    public Task<UploadSessionDto> CreateUploadAsync(CreateUploadRequest request, CancellationToken ct) =>
        SendAsync<UploadSessionDto>(HttpMethod.Post, "uploads", JsonContent.Create(request, options: Json.Options), ct);

    public Task<UploadSessionDto> GetUploadAsync(Guid id, CancellationToken ct) => SendAsync<UploadSessionDto>(HttpMethod.Get, $"uploads/{id}", null, ct);

    public Task<ChunkReceivedDto> PutChunkAsync(Guid id, int index, ReadOnlyMemory<byte> data, string sha256, CancellationToken ct)
    {
        var content = new ReadOnlyMemoryContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = data.Length;
        content.Headers.Add("X-Chunk-Sha256", sha256);
        return SendAsync<ChunkReceivedDto>(HttpMethod.Put, $"uploads/{id}/chunks/{index}", content, ct);
    }

    public Task<UploadCompletedDto> CompleteUploadAsync(Guid id, CancellationToken ct) =>
        SendAsync<UploadCompletedDto>(HttpMethod.Post, $"uploads/{id}/complete", null, ct);

    public Task<PagedResult<BackupItemDto>> ListFilesAsync(LibraryQuery filter, int page, int pageSize, CancellationToken ct)
    {
        var query = $"files?page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            query += "&search=" + Uri.EscapeDataString(filter.Search.Trim());
        }

        if (!string.IsNullOrEmpty(filter.Category))
        {
            query += "&category=" + filter.Category;
        }

        if (filter.Media)
        {
            query += "&media=true";
        }

        if (filter.ByDateTaken)
        {
            query += "&sort=Taken";
        }

        if (filter.Favorites)
        {
            query += "&favorite=true";
        }

        if (filter.Trash)
        {
            query += "&trash=true";
        }

        if (filter.AlbumId is { } albumId)
        {
            query += $"&albumId={albumId}";
        }

        return SendAsync<PagedResult<BackupItemDto>>(HttpMethod.Get, query, null, ct);
    }

    /// <summary>Photos taken on this day in earlier years.</summary>
    public Task<List<BackupItemDto>> GetMemoriesAsync(CancellationToken ct) =>
        SendCollectionAsync<List<BackupItemDto>>(HttpMethod.Get, $"files/memories?offsetMinutes={(int)DateTimeOffset.Now.Offset.TotalMinutes}", null, ct);

    /// <summary>Trash, Restore, Favorite or Unfavorite. Deleting for good is only possible on the PC.</summary>
    public Task ChangeFilesAsync(IReadOnlyList<Guid> backupIds, string action, CancellationToken ct) =>
        SendCollectionAsync<ChangedDto>(HttpMethod.Post, "files/actions", new FileActionRequest(backupIds, action), ct);

    public Task<List<AlbumDto>> ListAlbumsAsync(CancellationToken ct) => SendCollectionAsync<List<AlbumDto>>(HttpMethod.Get, "albums", null, ct);

    public Task<AlbumDto> CreateAlbumAsync(string name, CancellationToken ct) =>
        SendCollectionAsync<AlbumDto>(HttpMethod.Post, "albums", new AlbumNameRequest(name), ct);

    public Task<ChangedDto> ChangeAlbumItemsAsync(Guid albumId, IReadOnlyList<Guid> backupIds, bool remove, CancellationToken ct) =>
        SendCollectionAsync<ChangedDto>(HttpMethod.Post, $"albums/{albumId}/items", new AlbumItemsRequest(backupIds, remove), ct);

    public async Task RenameAlbumAsync(Guid albumId, string name, CancellationToken ct) =>
        (await SendCoreAsync(HttpMethod.Put, $"albums/{albumId}", JsonContent.Create(new AlbumNameRequest(name), options: Json.Options),
            HttpCompletionOption.ResponseContentRead, ct)).Dispose();

    /// <summary>Deletes the album, not the files in it.</summary>
    public async Task DeleteAlbumAsync(Guid albumId, CancellationToken ct) =>
        (await SendCoreAsync(HttpMethod.Delete, $"albums/{albumId}", null, HttpCompletionOption.ResponseContentRead, ct)).Dispose();

    /// <summary>These calls don't exist on a PC with an older MIRA, which then answers "not found".</summary>
    private async Task<T> SendCollectionAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            return await SendAsync<T>(method, path, body is null ? null : JsonContent.Create(body, body.GetType(), options: Json.Options), ct);
        }
        catch (MiraApiException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed && ex.Code != "ALBUM_NOT_FOUND")
        {
            throw new MiraApiException(ex.Status, "SERVER_TOO_OLD", ServerTooOld, ex.Body);
        }
    }

    public const string ServerTooOld = "Update MIRA on the PC to use favorites, albums and the trash.";

    /// <summary>Streams a backed-up file into <paramref name="destination"/> (FR-LIB restore).</summary>
    public async Task DownloadAsync(Guid fileId, Stream destination, IProgress<long>? progress, CancellationToken ct)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"files/{fileId}/download", null, HttpCompletionOption.ResponseHeadersRead, ct);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[256 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
            progress?.Report(total);
        }
    }

    /// <summary>A JPEG of a photo, video or document: small for the grid, or screen-sized.</summary>
    public async Task<byte[]> GetThumbnailAsync(Guid fileId, bool preview, CancellationToken ct)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"files/{fileId}/thumbnail?size={(preview ? "Preview" : "Grid")}", null,
            HttpCompletionOption.ResponseContentRead, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Part of a backed-up file, for streaming video.</summary>
    public async Task<byte[]> ReadRangeAsync(Guid fileId, long from, int length, CancellationToken ct)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"files/{fileId}/download", null, HttpCompletionOption.ResponseContentRead, ct,
            new RangeHeaderValue(from, from + length - 1));
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return response.StatusCode == HttpStatusCode.PartialContent && bytes.Length == length
            ? bytes
            : throw new IOException("The server didn't return the requested part of the file.");
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var response = await SendCoreAsync(method, path, content, HttpCompletionOption.ResponseContentRead, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json.Options, ct)
               ?? throw new MiraApiException(response.StatusCode, "EMPTY_RESPONSE", "The server returned an empty response.", null);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string path, HttpContent? content, HttpCompletionOption completion, CancellationToken ct,
        RangeHeaderValue? range = null)
    {
        var server = await EnsureReachableAsync(ct);
        using var request = new HttpRequestMessage(method, new Uri(server, "api/v1/" + path)) { Content = content };
        request.Headers.Range = range;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, completion, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _base = null; // Re-probe next time; the PC may have changed address.
            throw new ServerUnreachableException("The connection to MIRA was lost.", ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            JsonElement? body = null;
            string code = "HTTP_" + (int)response.StatusCode;
            string message = $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.";
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                body = problem;
                if (problem.TryGetProperty("code", out var c) && c.GetString() is { } s)
                {
                    code = s;
                }

                if (problem.TryGetProperty("detail", out var d) && d.GetString() is { Length: > 0 } detail)
                {
                    message = detail;
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
            }

            throw new MiraApiException(response.StatusCode, code, message, body);
        }
    }

    private static Uri BuildBase(string host, int port)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host; // IPv6 literal
        return new Uri($"https://{h}:{port}/");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Pairing (UC-002): an anonymous, pinned call that exchanges the one-time code for a device token.
    /// Returns the address that worked as well.
    /// </summary>
    public static async Task<(PairingResultDto Result, string Host)> PairAsync(
        IReadOnlyList<string> hosts, int port, string fingerprint, CompletePairingRequest request, CancellationToken ct)
    {
        using var http = new HttpClient(Pinning.CreateHandler(fingerprint)) { Timeout = TimeSpan.FromSeconds(20) };
        ServerUnreachableException? unreachable = null;
        foreach (var host in hosts)
        {
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsJsonAsync(new Uri(BuildBase(host, port), "api/v1/devices/pairing/complete"), request, Json.Options, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                unreachable = new ServerUnreachableException(
                    "Can't reach the MIRA server. Check that the phone and PC are on the same network and that Windows Firewall allows MIRA.", ex);
                continue;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    var result = await response.Content.ReadFromJsonAsync<PairingResultDto>(Json.Options, ct)
                                 ?? throw new InvalidOperationException("Empty pairing response.");
                    return (result, host);
                }

                var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                var code = problem.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                var detail = problem.TryGetProperty("detail", out var d) ? d.GetString() : null;
                throw new MiraApiException(response.StatusCode, code, detail ?? "Pairing failed.", problem);
            }
        }

        throw unreachable ?? new ServerUnreachableException("No server address to try.");
    }

    /// <summary>
    /// For manual pairing without the QR code: connects once without pinning, only to read the server's
    /// certificate so the user can compare its fingerprint with the desktop app before trusting it.
    /// </summary>
    public static async Task<string> ReadFingerprintAsync(string host, int port, CancellationToken ct)
    {
        string? seen = null;
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is not null)
                {
                    seen = Pinning.Of(certificate);
                }

                return true;
            },
        }) { Timeout = TimeSpan.FromSeconds(8) };

        try
        {
            using var response = await http.GetAsync(new Uri(BuildBase(host, port), "api/v1/health"), ct);
            var health = await response.Content.ReadFromJsonAsync<HealthDto>(Json.Options, ct);
            if (health?.Service != "MIRA")
            {
                throw new ServerUnreachableException("That address answered, but it isn't a MIRA server.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ServerUnreachableException($"Can't reach MIRA at {host}:{port}.", ex);
        }

        return seen ?? throw new ServerUnreachableException("The server did not present a certificate.");
    }
}
