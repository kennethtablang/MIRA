namespace Mira.Mobile.Core;

/// <summary>A file handed to MIRA by the file picker or by another app's share sheet.</summary>
public sealed record ImportSource(string Name, string? MimeType, long? SizeBytes, Func<Task<Stream>> OpenAsync);

public sealed record ImportResult(int Added, IReadOnlyList<string> Failed, bool Cancelled);

/// <summary>Copy progress: which file (1-based) of how many, and bytes copied of that file (size 0 when unknown).</summary>
public sealed record ImportProgress(int FileNumber, int FileCount, string Name, long CopiedBytes, long SizeBytes);

/// <summary>
/// Manual selection and the share target (FR-BKP-006). The access another app grants to a file ends when the
/// picker or share closes, so each file is copied into private storage first. That copy can then resume
/// uploading after a restart, and the engine deletes it once the server has confirmed the backup.
/// </summary>
public sealed class FileImporter(UploadQueue queue)
{
    /// <summary>Left free on the phone so a big import can't fill it up completely.</summary>
    private const long SpareBytes = 200L * 1024 * 1024;

    public static string ImportDirectory => Path.Combine(FileSystem.AppDataDirectory, "imports");

    public async Task<ImportResult> ImportAsync(IReadOnlyList<ImportSource> sources, IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(ImportDirectory);
        var items = new List<QueueItem>();
        var failed = new List<string>();
        var cancelled = false;
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            var number = index + 1;
            var id = Guid.NewGuid().ToString("N");
            var target = Path.Combine(ImportDirectory, id);
            try
            {
                if (source.SizeBytes is { } size && size + SpareBytes > FreeSpace())
                {
                    throw new IOException("Not enough free space on the phone to queue this file.");
                }

                progress?.Report(new ImportProgress(number, sources.Count, source.Name, 0, source.SizeBytes ?? 0));
                await using (var input = await source.OpenAsync())
                await using (var copy = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
                {
                    var buffer = new byte[1024 * 1024];
                    long copied = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        await copy.WriteAsync(buffer.AsMemory(0, read), ct);
                        copied += read;
                        progress?.Report(new ImportProgress(number, sources.Count, source.Name, copied, source.SizeBytes ?? 0));
                    }
                }

                items.Add(new QueueItem
                {
                    SourceKey = "import:" + id,
                    Uri = target,
                    Name = SafeName(source.Name, id),
                    MimeType = source.MimeType,
                    SizeBytes = new FileInfo(target).Length,
                    CreatedAt = DateTimeOffset.UtcNow,
                    ModifiedAt = DateTimeOffset.UtcNow,
                    Kind = MediaKind.File,
                });
            }
            catch (Exception ex)
            {
                // Per file: one unreadable share (revoked grant, provider error) must not lose the others.
                TryDelete(target);
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    cancelled = true; // files already copied are still queued
                    break;
                }

                failed.Add(source.Name);
            }
        }

        var added = items.Count > 0 ? await queue.AddAsync(items, CancellationToken.None) : 0;
        return new ImportResult(added, failed, cancelled);
    }

    private static long FreeSpace()
    {
        try
        {
            return new DriveInfo(FileSystem.AppDataDirectory).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return long.MaxValue; // unknown: let the copy itself fail if space runs out
        }
    }

    /// <summary>Shared names come from other apps: keep only the file name part.</summary>
    private static string SafeName(string name, string fallback)
    {
        var clean = Path.GetFileName(name.Replace('\\', '/')).Trim();
        return clean.Length > 0 ? clean : fallback;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
