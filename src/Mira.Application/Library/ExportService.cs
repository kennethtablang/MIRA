using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Storage;

namespace Mira.Application.Library;

public sealed record ExportResultDto(string Folder, int Copied, IReadOnlyList<string> Failed);

/// <summary>Copies backed-up files to a folder the owner chose, or to a temporary one to look at. Never hands out the originals to edit.</summary>
public sealed class ExportService(IMiraDbContext db, StorageService storage, ILogger<ExportService> logger)
{
    private const int MaxFiles = 500;

    /// <summary>Copies the originals, never overwriting anything. One bad file doesn't stop the rest.</summary>
    public async Task<ExportResultDto> CopyAsync(IReadOnlyList<Guid>? backupIds, string folder, CancellationToken ct)
    {
        if (backupIds is not { Count: > 0 and <= MaxFiles })
        {
            throw MiraException.Validation($"Choose between 1 and {MaxFiles} files.");
        }

        var ids = backupIds.Distinct().ToList();
        var items = await db.DeviceBackups.AsNoTracking().Include(b => b.StoredFile).Where(b => ids.Contains(b.Id)).ToListAsync(ct);
        var failed = new List<string>();
        foreach (var item in items)
        {
            var name = Path.GetFileName(item.OriginalName);
            try
            {
                var destination = await storage.RequireDestinationAsync(item.StoredFile.StorageDestinationId, ct);
                var target = await CopyOneAsync(destination.GetLibraryFile(item.StoredFile.RelativePath), folder, name, ct);
                UntrustedMark.TryAdd(target); // not possible on FAT/exFAT drives; the copy is still what the owner asked for
                if ((item.OriginalModifiedAt ?? item.OriginalCreatedAt) is { } date)
                {
                    File.SetLastWriteTimeUtc(target, date);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MiraException or ArgumentOutOfRangeException)
            {
                logger.LogWarning("Could not export {Name}: {Message}", name, ex.Message);
                failed.Add(name);
            }
        }

        return new ExportResultDto(folder, items.Count - failed.Count, failed);
    }

    private static async Task<string> CopyOneAsync(string source, string folder, string name, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, FileNames.WithCollisionSuffix(name, n));
            FileStream output;
            try
            {
                output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
            }
            catch (IOException) when (File.Exists(target) && n < 10_000)
            {
                continue;
            }

            try
            {
                await using (output)
                {
                    await input.CopyToAsync(output, 1024 * 1024, ct);
                }

                return target;
            }
            catch
            {
                File.Delete(target); // never leave half a photo that looks like a whole one
                throw;
            }
        }
    }
}
