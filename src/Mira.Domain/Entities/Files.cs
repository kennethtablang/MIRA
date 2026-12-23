using Mira.Domain.Enums;

namespace Mira.Domain.Entities;

/// <summary>A physical, verified object on a storage destination. Shared by duplicate backups (FR-FIL-003).</summary>
public sealed class StoredFile
{
    public Guid Id { get; set; }
    public Guid StorageDestinationId { get; set; }
    public StorageDestination StorageDestination { get; set; } = null!;

    /// <summary>Lower-case hex SHA-256 of the content.</summary>
    public required string Sha256 { get; set; }

    public long SizeBytes { get; set; }
    public required string MimeType { get; set; }
    public FileCategory Category { get; set; }

    /// <summary>Original filename of the first backup that produced this object.</summary>
    public required string OriginalName { get; set; }

    /// <summary>Filename on disk (may differ from <see cref="OriginalName"/> to avoid collisions).</summary>
    public required string StoredName { get; set; }

    /// <summary>Path relative to the destination's library directory, using '/' separators.</summary>
    public required string RelativePath { get; set; }

    public DateTime CreatedAt { get; set; }

    public FileHealth Health { get; set; }

    /// <summary>When <see cref="Health"/> was determined. Null: not checked since it was stored.</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>Where the verified second copy is in the second drive's library. Null: there is none.</summary>
    public string? MirrorPath { get; set; }

    /// <summary>When the second copy was written or last re-read.</summary>
    public DateTime? MirroredAt { get; set; }

    public List<DeviceBackup> Backups { get; set; } = [];
}

/// <summary>A second copy to delete once its drive is connected, because the file was deleted for good.</summary>
public sealed class MirrorDeletion
{
    public long Id { get; set; }
    public required string Path { get; set; }
}

/// <summary>Associates a stored object with the device and upload event that backed it up (BR-007).</summary>
public sealed class DeviceBackup
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public Guid StoredFileId { get; set; }
    public StoredFile StoredFile { get; set; } = null!;
    public Guid? UploadSessionId { get; set; }

    public required string OriginalName { get; set; }
    public required string MimeType { get; set; }
    public FileCategory Category { get; set; }
    public DateTime? OriginalCreatedAt { get; set; }
    public DateTime? OriginalModifiedAt { get; set; }
    public DateTime UploadedAt { get; set; }

    public bool IsFavorite { get; set; }

    /// <summary>When it was moved to the trash. Null: a normal backup.</summary>
    public DateTime? DeletedAt { get; set; }
}

/// <summary>A named group of one phone's backups.</summary>
public sealed class Album
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public required string Name { get; set; }
    public DateTime CreatedAt { get; set; }

    public List<AlbumItem> Items { get; set; } = [];
}

public sealed class AlbumItem
{
    public Guid AlbumId { get; set; }
    public Guid BackupId { get; set; }
    public DeviceBackup Backup { get; set; } = null!;
    public DateTime AddedAt { get; set; }
}

public sealed class UploadSession
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Guid StorageDestinationId { get; set; }

    /// <summary>Optional client idempotency key; a retry with the same key returns the same session.</summary>
    public string? ClientReference { get; set; }

    public required string FileName { get; set; }
    public required string MimeType { get; set; }
    public FileCategory Category { get; set; }
    public long ExpectedSize { get; set; }
    public required string ExpectedSha256 { get; set; }
    public int ChunkSize { get; set; }
    public int TotalChunks { get; set; }
    public long ReceivedBytes { get; set; }
    public UploadStatus Status { get; set; }

    public DateTime? OriginalCreatedAt { get; set; }
    public DateTime? OriginalModifiedAt { get; set; }

    /// <summary>Library-relative path of the final file, recorded before the staging file is moved.</summary>
    public string? FinalRelativePath { get; set; }

    public Guid? StoredFileId { get; set; }
    public Guid? DeviceBackupId { get; set; }
    public bool WasDuplicate { get; set; }
    public string? ErrorCode { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public List<UploadChunk> Chunks { get; set; } = [];
}

public sealed class UploadChunk
{
    public Guid UploadSessionId { get; set; }
    public int ChunkIndex { get; set; }
    public int SizeBytes { get; set; }
    public required string Sha256 { get; set; }
    public DateTime ReceivedAt { get; set; }
}

public sealed class UploadHistory
{
    public long Id { get; set; }
    public Guid DeviceId { get; set; }
    public Guid? UploadSessionId { get; set; }
    public Guid? StoredFileId { get; set; }
    public required string FileName { get; set; }
    public long SizeBytes { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
    public UploadOutcome Outcome { get; set; }
    public string? ErrorCode { get; set; }
}
