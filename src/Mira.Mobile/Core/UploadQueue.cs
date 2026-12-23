using Microsoft.Data.Sqlite;

namespace Mira.Mobile.Core;

/// <summary>FR-UPL-002 states.</summary>
public enum QueueStatus
{
    Pending = 0,
    Uploading = 1,
    Paused = 2,
    Failed = 3,
    Completed = 4,
}

public enum MediaKind
{
    Photo = 0,
    Video = 1,

    /// <summary>A private copy made by manual import or the share target; deleted once it's backed up.</summary>
    File = 2,

    /// <summary>A document found in shared storage by the documents scan. Read in place, never deleted.</summary>
    Document = 3,
}

public sealed class QueueItem
{
    public long Id { get; init; }

    /// <summary>Identity of this version of the source file; doubles as the server idempotency key.</summary>
    public required string SourceKey { get; init; }

    /// <summary>content:// URI for MediaStore items, or an absolute path for imported files and documents.</summary>
    public required string Uri { get; init; }

    public required string Name { get; init; }
    public string? MimeType { get; init; }
    public long SizeBytes { get; set; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
    public MediaKind Kind { get; init; }
    public QueueStatus Status { get; set; }
    public string? Sha256 { get; set; }
    public Guid? UploadId { get; set; }
    public long BytesSent { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime AddedAt { get; init; }
    public DateTime? CompletedAt { get; set; }
}

public sealed record QueueSummary(int Pending, long PendingBytes, int Failed, int Paused, int Completed, int Uploading);

/// <summary>
/// Persistent local upload queue (FR-UPL-001). SQLite in the app's private storage, so pending work
/// survives restarts, process death and long server outages (UC-004).
/// </summary>
public sealed class UploadQueue
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public UploadQueue(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    /// <summary>Raised after any change, so screens can refresh.</summary>
    public event Action? Changed;

    public async Task<int> AddAsync(IEnumerable<QueueItem> items, CancellationToken ct = default)
    {
        var added = 0;
        await WithConnectionAsync(async db =>
        {
            await using var tx = await db.BeginTransactionAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO queue (source_key, uri, name, mime, size, created_at, modified_at, kind, status, added_at)
                VALUES ($key, $uri, $name, $mime, $size, $created, $modified, $kind, 0, $added)
                """;
            var key = cmd.Parameters.Add("$key", SqliteType.Text);
            var uri = cmd.Parameters.Add("$uri", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var mime = cmd.Parameters.Add("$mime", SqliteType.Text);
            var size = cmd.Parameters.Add("$size", SqliteType.Integer);
            var created = cmd.Parameters.Add("$created", SqliteType.Integer);
            var modified = cmd.Parameters.Add("$modified", SqliteType.Integer);
            var kind = cmd.Parameters.Add("$kind", SqliteType.Integer);
            var addedAt = cmd.Parameters.Add("$added", SqliteType.Integer);
            var now = DateTime.UtcNow.Ticks;
            foreach (var item in items)
            {
                key.Value = item.SourceKey;
                uri.Value = item.Uri;
                name.Value = item.Name;
                mime.Value = (object?)item.MimeType ?? DBNull.Value;
                size.Value = item.SizeBytes;
                created.Value = (object?)item.CreatedAt?.ToUnixTimeMilliseconds() ?? DBNull.Value;
                modified.Value = (object?)item.ModifiedAt?.ToUnixTimeMilliseconds() ?? DBNull.Value;
                kind.Value = (int)item.Kind;
                addedAt.Value = now;
                added += await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }, ct);

        if (added > 0)
        {
            Changed?.Invoke();
        }

        return added;
    }

    /// <summary>Next item to upload: oldest pending first, skipping kinds the user has excluded.</summary>
    public Task<QueueItem?> NextPendingAsync(bool photos, bool videos, bool documents, CancellationToken ct = default) =>
        QuerySingleAsync($"""
            SELECT * FROM queue WHERE status = 0 AND {KindFilter(photos, videos, documents)}
            ORDER BY created_at IS NULL, created_at, id LIMIT 1
            """, ct);

    /// <summary>Imported files always go; the other kinds only while their setting is on.</summary>
    private static string KindFilter(bool photos, bool videos, bool documents) =>
        $"(kind = 2 OR (kind = 0 AND {(photos ? 1 : 0)} = 1) OR (kind = 1 AND {(videos ? 1 : 0)} = 1) OR (kind = 3 AND {(documents ? 1 : 0)} = 1))";

    /// <summary>How many items <see cref="NextPendingAsync"/> would hand out, with the same kind filter.</summary>
    public async Task<int> CountPendingAsync(bool photos, bool videos, bool documents, CancellationToken ct = default)
    {
        var count = 0;
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM queue WHERE status = 0 AND {KindFilter(photos, videos, documents)}";
            count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }, ct);
        return count;
    }

    public async Task<IReadOnlyList<QueueItem>> ListAsync(IReadOnlyCollection<QueueStatus> statuses, int limit, CancellationToken ct = default)
    {
        var list = new List<QueueItem>();
        var order = statuses.Contains(QueueStatus.Completed) ? "completed_at DESC, id DESC" : "status = 1 DESC, id";
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT * FROM queue WHERE status IN ({string.Join(',', statuses.Select(s => (int)s))}) ORDER BY {order} LIMIT {limit}";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(Read(reader));
            }
        }, ct);
        return list;
    }

    public async Task<QueueSummary> SummaryAsync(CancellationToken ct = default)
    {
        QueueSummary summary = new(0, 0, 0, 0, 0, 0);
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT
                  COALESCE(SUM(status IN (0, 1)), 0),
                  COALESCE(SUM(CASE WHEN status IN (0, 1) THEN size - bytes_sent ELSE 0 END), 0),
                  COALESCE(SUM(status = 3), 0),
                  COALESCE(SUM(status = 2), 0),
                  COALESCE(SUM(status = 4), 0),
                  COALESCE(SUM(status = 1), 0)
                FROM queue
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            summary = new QueueSummary(r.GetInt32(0), Math.Max(0, r.GetInt64(1)), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5));
        }, ct);
        return summary;
    }

    public async Task UpdateAsync(QueueItem item, CancellationToken ct = default)
    {
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE queue SET status = $status, size = $size, sha256 = $sha, upload_id = $upload, bytes_sent = $sent,
                  attempts = $attempts, last_error = $error, completed_at = $completed
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$status", (int)item.Status);
            cmd.Parameters.AddWithValue("$size", item.SizeBytes);
            cmd.Parameters.AddWithValue("$sha", (object?)item.Sha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$upload", (object?)item.UploadId?.ToString("N") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sent", item.BytesSent);
            cmd.Parameters.AddWithValue("$attempts", item.Attempts);
            cmd.Parameters.AddWithValue("$error", (object?)item.LastError ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$completed", (object?)item.CompletedAt?.Ticks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", item.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        Changed?.Invoke();
    }

    /// <summary>Progress only: cheap, and deliberately does not raise <see cref="Changed"/> for every chunk.</summary>
    public Task SaveProgressAsync(QueueItem item, CancellationToken ct = default) =>
        ExecuteAsync("UPDATE queue SET bytes_sent = $v WHERE id = $id", ct, ("$v", item.BytesSent), ("$id", item.Id));

    /// <summary>Retry (Failed → Pending), pause (Pending → Paused) or resume (Paused → Pending) everything in one state.</summary>
    public async Task MoveAllAsync(QueueStatus from, QueueStatus to, CancellationToken ct = default)
    {
        await ExecuteAsync("UPDATE queue SET status = $to, attempts = CASE WHEN $to = 0 THEN 0 ELSE attempts END WHERE status = $from", ct,
            ("$to", (int)to), ("$from", (int)from));
        Changed?.Invoke();
    }

    public async Task SetStatusAsync(long id, QueueStatus status, CancellationToken ct = default)
    {
        await ExecuteAsync("UPDATE queue SET status = $s, attempts = CASE WHEN $s = 0 THEN 0 ELSE attempts END WHERE id = $id AND status <> 4", ct,
            ("$s", (int)status), ("$id", id));
        Changed?.Invoke();
    }

    /// <summary>Items stuck in Uploading after process death go back to Pending; their server session is resumed.</summary>
    public Task RecoverInterruptedAsync(CancellationToken ct = default) => ExecuteAsync("UPDATE queue SET status = 0 WHERE status = 1", ct);

    public async Task<string?> GetStateAsync(string key, CancellationToken ct = default)
    {
        string? value = null;
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT value FROM state WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            value = await cmd.ExecuteScalarAsync(ct) as string;
        }, ct);
        return value;
    }

    public Task SetStateAsync(string key, string value, CancellationToken ct = default) =>
        ExecuteAsync("INSERT INTO state (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ct, ("$k", key), ("$v", value));

    private async Task<QueueItem?> QuerySingleAsync(string sql, CancellationToken ct)
    {
        QueueItem? item = null;
        await WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                item = Read(reader);
            }
        }, ct);
        return item;
    }

    private Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters) =>
        WithConnectionAsync(async db =>
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }

            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    private async Task WithConnectionAsync(Func<SqliteConnection, Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = new SqliteConnection(_connectionString);
            await db.OpenAsync(ct);
            if (!_initialized)
            {
                await using var init = db.CreateCommand();
                init.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE IF NOT EXISTS queue (
                      id INTEGER PRIMARY KEY AUTOINCREMENT,
                      source_key TEXT NOT NULL UNIQUE,
                      uri TEXT NOT NULL,
                      name TEXT NOT NULL,
                      mime TEXT,
                      size INTEGER NOT NULL,
                      created_at INTEGER,
                      modified_at INTEGER,
                      kind INTEGER NOT NULL,
                      status INTEGER NOT NULL,
                      sha256 TEXT,
                      upload_id TEXT,
                      bytes_sent INTEGER NOT NULL DEFAULT 0,
                      attempts INTEGER NOT NULL DEFAULT 0,
                      last_error TEXT,
                      added_at INTEGER NOT NULL,
                      completed_at INTEGER
                    );
                    CREATE INDEX IF NOT EXISTS ix_queue_status ON queue (status, created_at);
                    CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    """;
                await init.ExecuteNonQueryAsync(ct);
                _initialized = true;
            }

            await action(db);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static QueueItem Read(SqliteDataReader r)
    {
        DateTimeOffset? Ms(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(r.GetOrdinal(col)));
        string? Str(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : r.GetString(r.GetOrdinal(col));
        var upload = Str("upload_id");
        var completed = r.IsDBNull(r.GetOrdinal("completed_at")) ? (DateTime?)null : new DateTime(r.GetInt64(r.GetOrdinal("completed_at")), DateTimeKind.Utc);
        return new QueueItem
        {
            Id = r.GetInt64(r.GetOrdinal("id")),
            SourceKey = r.GetString(r.GetOrdinal("source_key")),
            Uri = r.GetString(r.GetOrdinal("uri")),
            Name = r.GetString(r.GetOrdinal("name")),
            MimeType = Str("mime"),
            SizeBytes = r.GetInt64(r.GetOrdinal("size")),
            CreatedAt = Ms("created_at"),
            ModifiedAt = Ms("modified_at"),
            Kind = (MediaKind)r.GetInt32(r.GetOrdinal("kind")),
            Status = (QueueStatus)r.GetInt32(r.GetOrdinal("status")),
            Sha256 = Str("sha256"),
            UploadId = upload is null ? null : Guid.ParseExact(upload, "N"),
            BytesSent = r.GetInt64(r.GetOrdinal("bytes_sent")),
            Attempts = r.GetInt32(r.GetOrdinal("attempts")),
            LastError = Str("last_error"),
            AddedAt = new DateTime(r.GetInt64(r.GetOrdinal("added_at")), DateTimeKind.Utc),
            CompletedAt = completed,
        };
    }
}
