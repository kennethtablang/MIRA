namespace Mira.Domain.Enums;

public enum DevicePlatform
{
    Unknown = 0,
    Android = 1,
    iOS = 2,
    Other = 3,
}

public enum DeviceStatus
{
    Active = 0,
    Revoked = 1,
}

/// <summary>Lifecycle of a server-side upload session (SRS §11.1).</summary>
public enum UploadStatus
{
    /// <summary>Accepting chunks. Resumable.</summary>
    Receiving = 0,

    /// <summary>Verified; being moved into permanent storage. Startup recovery reconciles this state.</summary>
    Finalizing = 1,

    /// <summary>Stored, verified and recorded. The only state that counts as "backed up" (BR-005).</summary>
    Completed = 2,

    Failed = 3,
    Cancelled = 4,
    Expired = 5,
}

public enum FileCategory
{
    Other = 0,
    Photo = 1,
    Video = 2,
    Audio = 3,
    Document = 4,
}

/// <summary>Result of the last time a stored file was compared with its recorded SHA-256.</summary>
public enum FileHealth
{
    Unknown = 0,
    Healthy = 1,
    Missing = 2,
    Damaged = 3,
}

public enum UploadOutcome
{
    Completed = 0,
    CompletedDuplicate = 1,
    Failed = 2,
    Cancelled = 3,
    Expired = 4,
}
