using System.Collections.Concurrent;

namespace Mira.Mobile.Core;

/// <summary>
/// Read access to this phone's backups on the PC, shared by the library, the viewer and the video player: one
/// connection, and an on-phone cache of thumbnails so browsing is quick over a remote connection.
/// </summary>
public sealed class RemoteLibrary(AppSettings settings)
{
    private static readonly TimeSpan OpenedFileLifetime = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private readonly SemaphoreSlim _thumbnailGate = new(4);
    private readonly ConcurrentDictionary<string, byte> _noThumbnail = new();
    private MiraClient? _client;
    private (Guid DeviceId, string Fingerprint, string? RemoteHost, string Token) _clientKey;

    private static string ThumbnailRoot => Path.Combine(FileSystem.CacheDirectory, "thumbnails");

    private static string OpenedRoot => Path.Combine(FileSystem.CacheDirectory, "preview");

    /// <summary>The connection to the paired PC, or null when this phone isn't paired.</summary>
    public async Task<MiraClient?> GetClientAsync()
    {
        if (settings.Connection is not { } connection || await settings.GetTokenAsync() is not { } token)
        {
            return null;
        }

        var key = (connection.DeviceId, connection.Fingerprint, connection.RemoteHost, token);
        lock (_lock)
        {
            if (_client is null || _clientKey != key)
            {
                // The old client isn't disposed: a thumbnail or video may still be reading through it.
                _client = new MiraClient(connection, token, settings.SetPreferredHost);
                _clientKey = key;
            }

            return _client;
        }
    }

    /// <summary>Looks for the PC again and gives failed thumbnails another chance (pull to refresh).</summary>
    public async Task ReconnectAsync()
    {
        _noThumbnail.Clear();
        if (await GetClientAsync() is not { } client)
        {
            return;
        }

        client.ForgetRoute();
        settings.LearnHosts((await client.GetStatusAsync(CancellationToken.None)).Addresses);
    }

    /// <summary>A cached thumbnail file, downloaded when needed. Null if the PC can't make one or can't be reached.</summary>
    public async Task<string?> GetThumbnailAsync(BackupItemDto item, bool preview, CancellationToken ct = default)
    {
        var path = Path.Combine(ThumbnailRoot, item.DeviceId.ToString("N"), $"{item.FileId:N}-{(preview ? "preview" : "grid")}.jpg");
        if (File.Exists(path))
        {
            return path;
        }

        if (_noThumbnail.ContainsKey(path))
        {
            return null;
        }

        await _thumbnailGate.WaitAsync(ct);
        try
        {
            if (File.Exists(path))
            {
                return path;
            }

            if (await GetClientAsync() is not { } client)
            {
                return null;
            }

            var bytes = await client.GetThumbnailAsync(item.FileId, preview, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (MiraApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            _noThumbnail[path] = 0; // no codec on the PC, or an older MIRA without thumbnails
            return null;
        }
        catch (Exception ex) when (ex is ServerUnreachableException or MiraApiException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>Downloads the original into the app's cache so a viewer app can open it. Reuses a recent copy.</summary>
    public async Task<string> FetchOriginalAsync(BackupItemDto item, IProgress<double>? progress, CancellationToken ct)
    {
        RemoveOldOriginals();
        var folder = Path.Combine(OpenedRoot, item.FileId.ToString("N"));
        var path = Path.Combine(folder, SafeName(item.Name));
        if (new FileInfo(path) is { Exists: true } existing && existing.Length == item.SizeBytes)
        {
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
            return path;
        }

        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.part");
        try
        {
            await using (var file = File.Create(temp))
            {
                await DownloadAsync(item, file, progress, ct);
            }

            File.Move(temp, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temp); // only still there after a failure
        }
    }

    /// <summary>Restores the original into Pictures/Movies/Download › MIRA (FR-LIB restore).</summary>
    public async Task SaveToPhoneAsync(BackupItemDto item, IFileSaver saver, IProgress<double>? progress, CancellationToken ct)
    {
        var (stream, finish) = saver.CreateDownload(SafeName(item.Name), item.MimeType);
        var success = false;
        try
        {
            await DownloadAsync(item, stream, progress, ct);
            success = true;
        }
        finally
        {
            await finish(success);
        }
    }

    /// <summary>Deletes everything downloaded for browsing. Called when the phone is unpaired.</summary>
    public static void ClearCache()
    {
        foreach (var root in new[] { ThumbnailRoot, OpenedRoot })
        {
            TryDelete(root);
        }
    }

    private async Task DownloadAsync(BackupItemDto item, Stream destination, IProgress<double>? progress, CancellationToken ct)
    {
        var client = await GetClientAsync() ?? throw new ServerUnreachableException("Pair this phone with MIRA first.");
        var bytes = new Progress<long>(b => progress?.Report(item.SizeBytes > 0 ? (double)b / item.SizeBytes : 0));
        await client.DownloadAsync(item.FileId, destination, bytes, ct);
    }

    /// <summary>Keeps recent files, because the app they were opened in or shared to may still be reading them.</summary>
    private static void RemoveOldOriginals()
    {
        if (!Directory.Exists(OpenedRoot))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(OpenedRoot))
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > OpenedFileLifetime)
            {
                TryDelete(folder);
            }
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It's a cache; Android removes it when space runs low.
        }
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 || clean.All(c => c == '.') ? "file" : clean;
    }
}
