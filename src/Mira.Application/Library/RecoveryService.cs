using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;

namespace Mira.Application.Library;

/// <param name="Name">File name of the database copy.</param>
public sealed record RecoveryPoint(string VolumeIdentifier, string? DriveLetter, string? VolumeLabel, string Folder, string Name,
    DateTime SavedAt, int Files, int Devices, DateTime? LastBackupAt);

public sealed record RestoreRequest(string? VolumeIdentifier, string? Folder, string? Name);

/// <summary>
/// Brings a library back on a new or reinstalled PC, from the database copies MIRA keeps on its drives. Only offered while
/// this installation has no files, so it can never replace a library that is in use.
/// </summary>
public sealed partial class RecoveryService(IMiraDbContext db, IVolumeProvider volumes, IDatabaseArchive archive, TimeProvider clock, ILogger<RecoveryService> logger)
{
    private const int MaxPerFolder = 10;

    /// <summary>
    /// Links are never followed: the drive may come from someone else, and one that leads to a network path would make
    /// Windows sign in to that server.
    /// </summary>
    private static readonly EnumerationOptions NoLinks = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    [GeneratedRegex(@"^mira-\d{8}(-[0-9a-f]{8})?\.db$", RegexOptions.IgnoreCase)]
    private static partial Regex CopyName();

    /// <summary>Copies on all connected drives, newest first. Looks in the top-level folders, where MIRA's folder normally is.</summary>
    public async Task<IReadOnlyList<RecoveryPoint>> FindAsync(CancellationToken ct)
    {
        if (await db.StoredFiles.AnyAsync(ct))
        {
            return [];
        }

        var found = new List<RecoveryPoint>();
        foreach (var volume in volumes.GetVolumes().Where(v => v.IsReady && v.Kind is VolumeKind.Fixed or VolumeKind.Removable))
        {
            foreach (var folder in Folders(volume))
            {
                foreach (var file in Copies(Path.Combine(volume.RootPath, folder)))
                {
                    if (await archive.InspectAsync(file.FullName, thorough: false, ct) is { Files: > 0 } content)
                    {
                        found.Add(new RecoveryPoint(volume.Identifier, volume.DriveLetter, volume.Label, folder, file.Name,
                            file.LastWriteTimeUtc, content.Files, content.Devices, content.LastBackupAt));
                    }
                }
            }
        }

        return found.OrderByDescending(p => p.SavedAt).ToList();
    }

    /// <summary>Prepares the copy. It takes effect when MIRA starts again.</summary>
    public async Task StageAsync(RestoreRequest request, CancellationToken ct)
    {
        if (await db.StoredFiles.AnyAsync(ct))
        {
            throw MiraException.Validation("This MIRA already has backups, so an older library can't replace them.");
        }

        // Chosen from what is on the drives now, never from a path in the request.
        var volume = volumes.GetVolumes().FirstOrDefault(v => v.IsReady && v.Identifier == request.VolumeIdentifier);
        var folder = volume is null ? null : Folders(volume).FirstOrDefault(f => f == request.Folder);
        var file = folder is null ? null : Copies(Path.Combine(volume!.RootPath, folder)).FirstOrDefault(f => f.Name == request.Name);
        if (file is null)
        {
            throw MiraException.NotFound(ErrorCodes.FileNotFound, "That copy is no longer there. Is the drive still connected?");
        }

        try
        {
            await archive.StageAsync(file.FullName, clock.GetUtcNow().UtcDateTime, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw MiraException.Validation($"This copy can't be used: {ex.Message} Try an older one.");
        }

        logger.LogWarning("Restoring the database from {File}", file.FullName);
    }

    private static List<string> Folders(VolumeInfo volume)
    {
        try
        {
            return new DirectoryInfo(volume.RootPath).EnumerateDirectories("*", NoLinks).Select(d => d.Name).Prepend(string.Empty)
                .Where(f => IsPlain(Path.Combine(volume.RootPath, f, ResolvedDestination.MarkerFileName), directory: false)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Exists and is not a link. Reading the attributes doesn't follow one.</summary>
    private static bool IsPlain(string path, bool directory)
    {
        var info = new FileInfo(path);
        return (int)info.Attributes != -1 && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Attributes.HasFlag(FileAttributes.Directory) == directory;
    }

    private static List<FileInfo> Copies(string root)
    {
        try
        {
            var folder = Path.Combine(root, ".mira", "database");
            if (!IsPlain(Path.Combine(root, ".mira"), directory: true) || !IsPlain(folder, directory: true))
            {
                return [];
            }

            // SQLite would also open a journal beside the copy. MIRA's copies never have one.
            var files = new DirectoryInfo(folder).GetFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 });
            return files.OfType<FileInfo>()
                .Where(f => CopyName().IsMatch(f.Name) && !f.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                            !files.Any(o => o.Name.StartsWith(f.Name + "-", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxPerFolder).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
