using System.Text.Json;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Domain.Entities;

namespace Mira.Application.Storage;

public enum StorageAvailability
{
    NotConfigured,
    Available,
    VolumeMissing,
    FolderMissing,
    IdentityMismatch,
    NotWritable,
}

/// <summary>
/// A destination whose volume and folder were found and whose identity marker matched. Layout:
/// <code>
/// &lt;root&gt;\.mira-destination.json   identity marker
/// &lt;root&gt;\.mira\staging\            in-progress uploads (same volume, so finalization is an atomic move)
/// &lt;root&gt;\.mira\thumbnails\         generated thumbnails and previews (a cache)
/// &lt;root&gt;\Library\                   verified backup content
/// </code>
/// </summary>
public sealed class ResolvedDestination
{
    public const string MarkerFileName = ".mira-destination.json";

    public ResolvedDestination(Guid destinationId, VolumeInfo volume, string rootPath)
    {
        DestinationId = destinationId;
        Volume = volume;
        RootPath = Path.GetFullPath(rootPath);
    }

    public Guid DestinationId { get; }
    public VolumeInfo Volume { get; }
    public string RootPath { get; }
    public string LibraryPath => Path.Combine(RootPath, "Library");
    public string StagingPath => Path.Combine(RootPath, ".mira", "staging");


    /// <summary>Generated images only: safe to delete at any time, they are made again on demand.</summary>
    public string ThumbnailsPath => Path.Combine(RootPath, ".mira", "thumbnails");

    /// <summary>Null if it is behind a link: then there is no cache for this file.</summary>
    public string? GetThumbnailFile(Guid fileId, string size)
    {
        var name = fileId.ToString("N");
        var path = Path.Combine(ThumbnailsPath, name[..2], $"{name}-{size.ToLowerInvariant()}.jpg");
        return StorageLocator.HasLink(RootPath, path) ? null : path;
    }

    public string GetStagingFile(Guid uploadId) => Path.Combine(StagingPath, $"{uploadId:N}.part");

    /// <summary>Maps a library-relative path to a full path, refusing anything that escapes the library (NFR-SEC-006).</summary>
    public string GetLibraryFile(string relativePath)
    {
        var library = LibraryPath + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(LibraryPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(library, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved path escapes the storage library.");
        }

        if (StorageLocator.HasLink(LibraryPath, full))
        {
            throw new IOException($"'{full}' is behind a link, which MIRA doesn't follow.");
        }

        return full;
    }
}

public sealed record DestinationResolution(StorageAvailability Availability, ResolvedDestination? Destination, VolumeInfo? Volume, string Message)
{
    public bool IsAvailable => Availability == StorageAvailability.Available && Destination is not null;
}

/// <summary>Finds a configured destination on the currently mounted volumes and validates its identity (UC-006 step 8).</summary>
public sealed class StorageLocator(IVolumeProvider volumes)
{
    private sealed record Marker(Guid DestinationId, DateTime CreatedAt, string Application = "MIRA");

    public DestinationResolution Resolve(StorageDestination destination, bool probeWrite)
    {
        var label = destination.Volume.VolumeLabel ?? destination.Volume.LastKnownDriveLetter ?? "storage drive";
        try
        {
            var all = volumes.GetVolumes();
            var volume = all.FirstOrDefault(v => string.Equals(v.Identifier, destination.Volume.VolumeIdentifier, StringComparison.OrdinalIgnoreCase));

            // Volume GUIDs are assigned per computer; after moving the portable app, fall back to the
            // file-system serial. The identity marker below still guards against picking the wrong drive.
            if (volume is null && !string.IsNullOrEmpty(destination.Volume.SerialNumber))
            {
                volume = all.FirstOrDefault(v => v.SerialNumber == destination.Volume.SerialNumber);
            }

            if (volume is null || !volume.IsReady)
            {
                return new(StorageAvailability.VolumeMissing, null, volume, $"The storage drive '{label}' is not connected.");
            }

            // Checked before anything is opened: the folder may come from a restored database, and a network path would
            // already sign in to a server when touched.
            if (Within(volume.RootPath, destination.RelativeRoot) is not { } root)
            {
                return new(StorageAvailability.FolderMissing, null, volume, "The storage folder is not on its drive.");
            }

            if (HasLinks(volume.RootPath, root))
            {
                return new(StorageAvailability.FolderMissing, null, volume, $"The storage folder '{root}' is or contains a link to another place, which MIRA doesn't follow.");
            }

            if (!Directory.Exists(root))
            {
                return new(StorageAvailability.FolderMissing, null, volume, $"The storage folder '{root}' no longer exists.");
            }

            if (ReadMarker(root) != destination.Id)
            {
                return new(StorageAvailability.IdentityMismatch, null, volume,
                    $"The folder '{root}' is not the configured MIRA storage destination.");
            }

            if (probeWrite && !ProbeWritable(Path.Combine(root, ".mira")))
            {
                return new(StorageAvailability.NotWritable, null, volume, $"The storage folder '{root}' is read-only or not accessible.");
            }

            return new(StorageAvailability.Available, new ResolvedDestination(destination.Id, volume, root), volume, "Storage is available.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(StorageAvailability.VolumeMissing, null, null, $"The storage drive '{label}' could not be accessed: {ex.Message}");
        }
    }

    private static readonly string[] OwnPaths =
        [ResolvedDestination.MarkerFileName, "Library", @".mira\staging", @".mira\thumbnails", @".mira\database", @".mira\damaged"];

    /// <summary>Whether a storage folder, or one of the places MIRA uses in it, is a link.</summary>
    internal static bool HasLinks(string volumeRoot, string root) => HasLink(volumeRoot, root) || OwnPaths.Any(p => HasLink(root, Path.Combine(root, p)));

    /// <summary>
    /// Whether anything below <paramref name="parent"/> on the way to <paramref name="path"/> is a symbolic link or junction.
    /// Goes from the top down and stops at the first one, so none is followed. Cloud folders such as OneDrive's are no links.
    /// </summary>
    internal static bool HasLink(string parent, string path)
    {
        var current = parent;
        foreach (var part in Path.GetRelativePath(parent, path).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."))
        {
            current = Path.Combine(current, part);
            var info = new FileInfo(current);
            if ((int)info.Attributes == -1)
            {
                return false; // nothing there
            }

            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static string? Within(string volumeRoot, string relative)
    {
        if (relative.Contains('\0') || Path.IsPathRooted(relative))
        {
            return null;
        }

        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(volumeRoot)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(parent, relative));
        return (full + Path.DirectorySeparatorChar).StartsWith(parent, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public static Guid? ReadMarker(string root)
    {
        var path = Path.Combine(root, ResolvedDestination.MarkerFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            // Shared, so that the regular check never keeps the marker from being replaced.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Marker>(file)?.DestinationId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void WriteMarker(string root, Guid destinationId, DateTime now)
    {
        if (ReadMarker(root) == destinationId)
        {
            return;
        }

        var path = Path.Combine(root, ResolvedDestination.MarkerFileName);
        var content = JsonSerializer.Serialize(new Marker(destinationId, now), new JsonSerializerOptions { WriteIndented = true });
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal); // Windows refuses to overwrite a hidden file
                }

                File.WriteAllText(path, content);
                break;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50); // a virus scanner may have it open for a moment
            }
        }

        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        catch (IOException)
        {
            // Hiding the marker is cosmetic.
        }
    }

    public static bool ProbeWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".probe-{Guid.NewGuid():N}");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(1);
                fs.Flush(flushToDisk: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static MiraException ToException(DestinationResolution resolution) => resolution.Availability switch
    {
        StorageAvailability.NotConfigured => new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageNotConfigured, resolution.Message),
        _ => new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, resolution.Message),
    };
}
