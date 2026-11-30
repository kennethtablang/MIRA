namespace Mira.Application.Common;

public sealed class UploadOptions
{
    /// <summary>Size of every chunk except the last. Bounded so request bodies stay small (NFR-PER-003).</summary>
    public int ChunkSizeBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>Largest single file accepted. SRS NFR-PER-002 requires at least 5 GB.</summary>
    public long MaxFileSizeBytes { get; set; } = 64L * 1024 * 1024 * 1024;

    /// <summary>How long an idle, incomplete session stays resumable. Each received chunk extends it.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromDays(3);

    /// <summary>Concurrent incomplete sessions allowed per device (FR-UPL-015).</summary>
    public int MaxActiveSessionsPerDevice { get; set; } = 8;

    /// <summary>Free space that must remain on the destination after an upload is accounted for.</summary>
    public long FreeSpaceReserveBytes { get; set; } = 1L * 1024 * 1024 * 1024;

    /// <summary>
    /// Library folder layout (FR-FIL-004). Tokens: {device}, {category}, {yyyy}, {MM}, {dd}.
    /// </summary>
    public string FolderTemplate { get; set; } = "{device}/{category}/{yyyy}/{MM}";

    /// <summary>Staging files with no live session older than this are removed (FR-ADM-006).</summary>
    public TimeSpan OrphanStagingRetention { get; set; } = TimeSpan.FromHours(6);
}

public sealed class StorageOptions
{
    /// <summary>Remaining-capacity warning threshold (FR-STO-014).</summary>
    public long LowSpaceThresholdBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>How often the monitor re-checks the destination (FR-STO-007).</summary>
    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed class PairingOptions
{
    public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A device counts as "online" if it was seen within this window.</summary>
    public TimeSpan OnlineWindow { get; set; } = TimeSpan.FromMinutes(2);
}
