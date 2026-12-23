using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Mira.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    /// <summary>Applies pending migrations (NFR-MNT-003) and enables WAL for crash-safe concurrent access.</summary>
    public static async Task InitializeAsync(MiraDbContext db, ILogger logger, CancellationToken ct)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count > 0)
        {
            logger.LogInformation("Applying {Count} database migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
            await SaveCopyAsync(db, pending[0], logger, ct);
        }

        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=FULL;", ct);
    }

    /// <summary>Before an existing database changes format, keeps a copy next to it (mira-before-*.db).</summary>
    private static async Task SaveCopyAsync(MiraDbContext db, string migration, ILogger logger, CancellationToken ct)
    {
        if (!(await db.Database.GetAppliedMigrationsAsync(ct)).Any())
        {
            return; // new installation
        }

        var source = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var copy = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, $"mira-before-{migration}.db");
        if (!File.Exists(copy))
        {
            var temp = copy + ".tmp";
            File.Delete(temp); // left over from an interrupted attempt
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {temp}", ct);
            File.Move(temp, copy);
            logger.LogInformation("Saved a copy of the database as {Copy}", copy);
        }
    }
}
