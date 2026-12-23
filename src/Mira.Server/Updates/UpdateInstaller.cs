using System.IO.Compression;
using System.Text.Json;

namespace Mira.Server.Updates;

/// <summary>How the last update attempt ended, handed from the installer process to the MIRA it starts.</summary>
public sealed record UpdateResult(bool Succeeded, string Message);

/// <summary>The update failed and so did putting the old files back: MIRA must not be started in this state.</summary>
public sealed class UpdateRollbackException(string previousDirectory, Exception inner) : IOException(
    "The update could not be finished or undone. Your backups and the Data folder are not affected.\n\n" +
    "To repair MIRA, download its zip from GitHub and extract it over the MIRA folder. The replaced files are kept in:\n" +
    previousDirectory, inner);

/// <summary>
/// Replaces the application files of a portable installation. Everything it creates lives in one work folder next to
/// MIRA.exe. Files that aren't part of the package (Data, mira.json, anything the owner put there) are never touched.
/// </summary>
public static class UpdateInstaller
{
    private const string WorkFolder = ".update";
    private static readonly string[] Protected = ["Data", "mira.json", WorkFolder];

    public static string WorkDirectory(string installDirectory) => Path.Combine(installDirectory, WorkFolder);

    public static string StagedDirectory(string installDirectory) => Path.Combine(WorkDirectory(installDirectory), "new");

    private static string PreviousDirectory(string installDirectory) => Path.Combine(WorkDirectory(installDirectory), "previous");

    private static string ResultPath(string installDirectory) => Path.Combine(WorkDirectory(installDirectory), "result.json");

    /// <summary>Unpacks a verified package into the staging folder.</summary>
    public static string Stage(string packagePath, string installDirectory)
    {
        var target = StagedDirectory(installDirectory);
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        using (var zip = ZipFile.OpenRead(packagePath))
        {
            foreach (var entry in zip.Entries)
            {
                var parts = entry.FullName.Split('/', '\\');
                if (parts.Contains("..") || Path.IsPathRooted(entry.FullName) || Protected.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Unexpected entry in the update package: {entry.FullName}");
                }
            }
        }

        ZipFile.ExtractToDirectory(packagePath, target); // also refuses paths that leave the folder
        return target;
    }

    /// <summary>
    /// Copies the staged files over the installation, which must not be running. If any file fails, everything
    /// is put back and the exception is rethrown.
    /// </summary>
    public static void Apply(string stagedDirectory, string installDirectory, TimeSpan lockTimeout)
    {
        var previous = PreviousDirectory(installDirectory);
        if (Directory.Exists(previous))
        {
            Directory.Delete(previous, recursive: true);
        }

        var deadline = DateTime.UtcNow + lockTimeout;
        var done = new Stack<(string Target, string? Backup)>();
        try
        {
            foreach (var source in Directory.EnumerateFiles(stagedDirectory, "*", SearchOption.AllDirectories).ToList())
            {
                var relative = Path.GetRelativePath(stagedDirectory, source);
                var target = Path.Combine(installDirectory, relative);
                string? backup = null;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    backup = Path.Combine(previous, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    Retry(() => File.Move(target, backup), deadline);
                }

                done.Push((target, backup)); // before copying, so a half-written file is undone too
                File.Copy(source, target);
            }
        }
        catch (Exception error)
        {
            try
            {
                Undo();
            }
            catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
            {
                throw new UpdateRollbackException(previous, error);
            }

            throw;
        }

        void Undo()
        {
            while (done.TryPop(out var item))
            {
                Retry(() =>
                {
                    if (item.Backup is null)
                    {
                        File.Delete(item.Target);
                    }
                    else
                    {
                        File.Move(item.Backup, item.Target, overwrite: true);
                    }
                }, DateTime.UtcNow + lockTimeout);
            }
        }
    }

    public static void WriteResult(string installDirectory, UpdateResult result)
    {
        Directory.CreateDirectory(WorkDirectory(installDirectory));
        File.WriteAllText(ResultPath(installDirectory), JsonSerializer.Serialize(result));
    }

    public static UpdateResult? ReadResult(string installDirectory)
    {
        try
        {
            return File.Exists(ResultPath(installDirectory))
                ? JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(ResultPath(installDirectory)))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the work folder, including the previous version's files. Called once the installed version has
    /// started properly. False while the installer process is still closing.
    /// </summary>
    public static bool TryCleanUp(string installDirectory)
    {
        try
        {
            if (Directory.Exists(WorkDirectory(installDirectory)))
            {
                Directory.Delete(WorkDirectory(installDirectory), recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Antivirus scanners briefly hold files open, and a closing MIRA may too.</summary>
    private static void Retry(Action action, DateTime deadline)
    {
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(250);
            }
        }
    }
}
