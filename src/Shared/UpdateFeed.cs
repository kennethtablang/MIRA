// Compiled into both Mira.Server and Mira.Mobile (they target different .NET versions, so there is no shared assembly).
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mira.Updates;

/// <summary>An update problem that can be shown to the user as is.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : IOException(message, inner);

public sealed record UpdatePackage(string File, long Size, string Sha256);

/// <summary>What a release offers. Written and signed by tools/release.ps1.</summary>
public sealed record UpdateManifest(string Version, string? Notes, UpdatePackage? Windows, UpdatePackage? Android)
{
    private sealed record Envelope(string? Payload, string? Signature);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Checks the signature before trusting anything in the file, so a tampered download, or even a hijacked
    /// GitHub account, can't deliver a package that wasn't signed with the MIRA release key.
    /// </summary>
    public static UpdateManifest Open(ReadOnlySpan<byte> file, string publicKeyPem)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(file, Json);
            var payload = Convert.FromBase64String(envelope?.Payload ?? "");
            using var key = RSA.Create();
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData(payload, Convert.FromBase64String(envelope?.Signature ?? ""), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                throw new UpdateException("The update information isn't signed by MIRA's release key, so it was ignored.");
            }

            var manifest = JsonSerializer.Deserialize<UpdateManifest>(payload, Json);
            if (manifest is null || !TryParseVersion(manifest.Version, out _) || !IsValid(manifest.Windows) || !IsValid(manifest.Android))
            {
                throw new UpdateException("The update information is incomplete.");
            }

            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException)
        {
            throw new UpdateException("The update information could not be read.", ex);
        }
    }

    /// <summary>Only a higher version counts: replaying an older signed release can't downgrade an installation.</summary>
    public bool IsNewerThan(string current) =>
        TryParseVersion(Version, out var mine) && TryParseVersion(current, out var theirs) && mine > theirs;

    private static bool TryParseVersion(string? text, out Version version)
    {
        var ok = System.Version.TryParse(text, out var v) && v.Build >= 0 && v.Revision < 0;
        version = v ?? new Version();
        return ok;
    }

    private static bool IsValid(UpdatePackage? p) =>
        p is null || (p.Size > 0 && p.Sha256 is { Length: 64 } && !string.IsNullOrEmpty(p.File) &&
                      p.File.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));
}

/// <summary>
/// Reads MIRA's GitHub releases. Uses the plain "latest release" download address, so there is no API quota, and
/// nothing about this installation is sent.
/// </summary>
public sealed class UpdateFeed(HttpClient http, Uri releases, string publicKeyPem)
{
    public const string ManifestName = "MIRA-update.json";
    public const string DefaultReleases = "https://github.com/kennethtablang/MIRA/releases/";

    /// <summary>Public half of the key in mira-release.keystore, which also signs the APK.</summary>
    public const string ReleaseKey = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA0TtxUVXAjy/r8AQfQNGx
        Tq+UnrzUWcLLUL5L49ZdJbaELAGaLM0leFg/WEeJDmOWeh5CaLq1KCPntqhpZuSK
        7Vh0pdoWfqY0OTnDyFCRUYouUBqZ0ZUqmIf2JQCrsZ65vVTR2rMU8h/nnOmjZR3S
        AWMC/W66GMqiZuI3FxOkeVrqAJ2hEYOPwrtCQUrd/UAcIPKC6Gwdl1OLgXfqhv72
        qnvUvZZn1iCkta/SLcryl+NhSUBaBupxpbKJXyI0F+U4EcZrRpADbOeGEDe20Pkf
        sdbdVArCJB+VWXJ/2kgMUx7SxSeri8EU/nqbQGfJovE3S5toOsRXLraGJWwGYLuP
        VLIn7/pRCYEAwZizTfa150E+kgtksBoX8vjs9WUKbHjz6hBCpzT2Fe9o+I3wsJjW
        gLJW6uXzoz3DZm6eO8etHr4TlCp1mL+ayTKquhx4BLfAVuHhMPioHu0HvHxa/945
        ipRF53mL6D7BmlnUrOVMRAqrzblLNq+ZmnT3rJhZvnQhAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    private const int MaxManifestBytes = 256 * 1024;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The latest release, or null when it doesn't offer in-app updates.</summary>
    public async Task<UpdateManifest?> GetLatestAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StallTimeout);
        try
        {
            using var response = await http.GetAsync(new Uri(releases, $"latest/download/{ManifestName}"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            using var buffer = new MemoryStream();
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(chunk, timeout.Token)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxManifestBytes)
                {
                    throw new UpdateException("The update information could not be read.");
                }
            }

            return UpdateManifest.Open(buffer.ToArray(), publicKeyPem);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not UpdateException && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            throw new UpdateException("Couldn't reach GitHub to look for updates. Check the internet connection.", ex);
        }
    }

    /// <summary>Downloads a package and checks its size and SHA-256. The file appears at the destination only if both match.</summary>
    public async Task DownloadAsync(UpdateManifest manifest, UpdatePackage package, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        if (await MatchesAsync(destination, package, ct))
        {
            return; // already downloaded by an earlier attempt
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + ".part";
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);
            using var response = await http.GetAsync(new Uri(releases, $"download/v{manifest.Version}/{package.File}"), HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            await using (var body = await response.Content.ReadAsStreamAsync(stall.Token))
            await using (var file = File.Create(partial))
            {
                var chunk = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(chunk, stall.Token)) > 0)
                {
                    total += read;
                    if (total > package.Size)
                    {
                        break; // fails the check below without filling the disk
                    }

                    await file.WriteAsync(chunk.AsMemory(0, read), ct);
                    progress?.Report((double)total / package.Size);
                    stall.CancelAfter(StallTimeout);
                }
            }

            if (!await MatchesAsync(partial, package, ct))
            {
                throw new UpdateException("The downloaded update is damaged or incomplete, so it wasn't installed. Try again.");
            }

            File.Move(partial, destination, overwrite: true);
        }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !ct.IsCancellationRequested)
        {
            throw new UpdateException("The update download was interrupted. Check the internet connection and try again.", ex);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private static async Task<bool> MatchesAsync(string path, UpdatePackage package, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != package.Size)
        {
            return false;
        }

        await using var stream = info.OpenRead();
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
