using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;

namespace Mira.Infrastructure.Persistence;

public sealed class DatabaseArchive(MiraDbContext db, MiraPaths paths, ILogger<DatabaseArchive> logger) : IDatabaseArchive
{
    private static string StagedPath(MiraPaths paths) => paths.DatabasePath + ".restore";

    public async Task<DatabaseSummary?> InspectAsync(string path, bool thorough, CancellationToken ct)
    {
        try
        {
            await using var connection = await OpenAsync(path, SqliteOpenMode.ReadOnly, ct);

            // MIRA never creates triggers or views, so a file with some was changed by something else.
            if (await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type IN ('trigger', 'view')", ct) is not 0L ||
                (thorough && await ScalarAsync(connection, "PRAGMA integrity_check", ct) is not "ok"))
            {
                return null;
            }

            var known = db.Database.GetMigrations().ToHashSet();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory";
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (!known.Contains(reader.GetString(0)))
                    {
                        return null; // saved by a newer MIRA
                    }
                }
            }

            var last = await ScalarAsync(connection, "SELECT MAX(UploadedAt) FROM DeviceBackups", ct) as string;
            return new DatabaseSummary(
                Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM StoredFiles", ct), CultureInfo.InvariantCulture),
                Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM Devices", ct), CultureInfo.InvariantCulture),
                last is null ? null : DateTime.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or FormatException)
        {
            logger.LogInformation("{Path} is not a usable database copy: {Message}", path, ex.Message);
            return null;
        }
    }

    public async Task StageAsync(string path, DateTime now, CancellationToken ct)
    {
        var temp = StagedPath(paths) + ".tmp";
        await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous))
        await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
        {
            await source.CopyToAsync(target, ct);
            target.Flush(flushToDisk: true);
        }

        try
        {
            if (await InspectAsync(temp, thorough: true, ct) is null)
            {
                throw new InvalidDataException("The copy is damaged.");
            }

            await using (var connection = await OpenAsync(temp, SqliteOpenMode.ReadWrite, ct))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    BEGIN;
                    UPDATE Devices SET Status = 'Revoked', RevokedAt = $now WHERE Status <> 'Revoked';
                    UPDATE DeviceCredentials SET RevokedAt = $now WHERE RevokedAt IS NULL;
                    UPDATE PairingSessions SET CancelledAt = $now WHERE UsedAt IS NULL AND CancelledAt IS NULL;
                    UPDATE UploadSessions SET Status = 'Cancelled', UpdatedAt = $now WHERE Status IN ('Receiving', 'Finalizing');
                    COMMIT;
                    """;
                command.Parameters.AddWithValue("$now", now);
                await command.ExecuteNonQueryAsync(ct);
            }

            File.Move(temp, StagedPath(paths), overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// Before the database is opened: puts a staged copy in place. The replaced database is kept. The staged file is moved
    /// last, so after a crash in between this simply runs again. After a restart the previous process may need a moment to
    /// let go of the database; if it never does, nothing is changed and MIRA starts with the current one. If files have been
    /// backed up by the time it is tried again, the staged copy is dropped: it must never replace a library in use.
    /// </summary>
    public static async Task ApplyStagedAsync(MiraPaths paths, ILogger logger, TimeSpan patience, CancellationToken ct)
    {
        var staged = StagedPath(paths);
        if (!File.Exists(staged))
        {
            return;
        }

        var kept = Path.Combine(paths.DataDirectory, $"mira-replaced-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        var deadline = DateTime.UtcNow + patience;
        while (File.Exists(paths.DatabasePath))
        {
            try
            {
                if (await HasFilesAsync(paths.DatabasePath, ct))
                {
                    File.Delete(staged); // the copy it was made from is still on its drive
                    logger.LogWarning("The restored copy was not used, because this library has files by now");
                    return;
                }

                File.Move(paths.DatabasePath, kept);
            }
            catch (Exception ex) when (ex is IOException or SqliteException && File.Exists(paths.DatabasePath))
            {
                if (DateTime.UtcNow > deadline)
                {
                    logger.LogError(ex, "The database is in use, so the restored copy was not put in place. It is tried again at the next start");
                    return;
                }

                await Task.Delay(200, ct);
            }
        }

        // Only now: without the database nobody can have these open, and they must never meet a different one.
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            if (File.Exists(paths.DatabasePath + suffix))
            {
                File.Move(paths.DatabasePath + suffix, kept + suffix);
            }
        }

        File.Move(staged, paths.DatabasePath);
        logger.LogWarning("The database was replaced with a restored copy. The previous one was kept as {Kept}", kept);
    }

    private static async Task<bool> HasFilesAsync(string path, CancellationToken ct)
    {
        await using var connection = await OpenAsync(path, SqliteOpenMode.ReadWrite, ct); // may have to finish its write-ahead log
        return await ScalarAsync(connection, "SELECT EXISTS (SELECT 1 FROM StoredFiles)", ct) is 1L;
    }

    private static async Task<SqliteConnection> OpenAsync(string path, SqliteOpenMode mode, CancellationToken ct)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(ct);
            await ScalarAsync(connection, "PRAGMA trusted_schema = OFF", ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct);
    }
}
