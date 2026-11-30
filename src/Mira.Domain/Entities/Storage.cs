namespace Mira.Domain.Entities;

public sealed class ServerSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A Windows volume that has been configured as (or has hosted) a storage destination.</summary>
public sealed class StorageVolume
{
    public Guid Id { get; set; }

    /// <summary>Stable Windows volume identifier (volume GUID path). Not the drive letter (FR-STO-006).</summary>
    public required string VolumeIdentifier { get; set; }

    /// <summary>File-system serial number, used as a secondary identity check.</summary>
    public string? SerialNumber { get; set; }

    public string? LastKnownDriveLetter { get; set; }
    public string? VolumeLabel { get; set; }
    public string? FileSystem { get; set; }
    public bool IsAvailable { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>
/// The selected root directory for backup content. Stored relative to its volume so that a
/// drive-letter change does not break resolution (SRS §6.2 rule 2).
/// </summary>
public sealed class StorageDestination
{
    public Guid Id { get; set; }
    public Guid StorageVolumeId { get; set; }
    public StorageVolume Volume { get; set; } = null!;

    /// <summary>Directory relative to the volume root, e.g. <c>MIRA</c>. Empty means the volume root.</summary>
    public required string RelativeRoot { get; set; }

    public bool IsPrimary { get; set; }
    public DateTime CreatedAt { get; set; }
}
