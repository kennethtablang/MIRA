namespace Mira.Application.Common;

/// <summary>Error codes shared with clients (SRS §10). Clients branch on these, so they are part of the API contract.</summary>
public static class ErrorCodes
{
    public const string StorageNotConfigured = "STORAGE_NOT_CONFIGURED";
    public const string StorageUnavailable = "STORAGE_UNAVAILABLE";
    public const string StorageFull = "STORAGE_FULL";
    public const string VolumeNotFound = "VOLUME_NOT_FOUND";
    public const string DeviceUnauthorized = "DEVICE_UNAUTHORIZED";
    public const string DeviceNotFound = "DEVICE_NOT_FOUND";
    public const string PairingExpired = "PAIRING_EXPIRED";
    public const string PairingInvalid = "PAIRING_INVALID";
    public const string UploadNotFound = "UPLOAD_NOT_FOUND";
    public const string UploadInvalidState = "UPLOAD_INVALID_STATE";
    public const string UploadIncomplete = "UPLOAD_INCOMPLETE";
    public const string UploadInterrupted = "UPLOAD_INTERRUPTED";
    public const string UploadExpired = "UPLOAD_EXPIRED";
    public const string TooManyActiveUploads = "TOO_MANY_ACTIVE_UPLOADS";
    public const string ChunkHashMismatch = "CHUNK_HASH_MISMATCH";
    public const string FileHashMismatch = "FILE_HASH_MISMATCH";
    public const string FileNotFound = "FILE_NOT_FOUND";
    public const string AlbumNotFound = "ALBUM_NOT_FOUND";
    public const string ThumbnailUnavailable = "THUMBNAIL_UNAVAILABLE";
    public const string InvalidFile = "INVALID_FILE";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string RateLimited = "RATE_LIMITED";
    public const string ServerInternalError = "SERVER_INTERNAL_ERROR";
}

public enum MiraErrorKind
{
    Validation,
    Unauthorized,
    NotFound,
    Conflict,
    Gone,
    Integrity,
    TooMany,
    InsufficientStorage,
    Unavailable,
}

/// <summary>An expected, client-reportable failure. Mapped to a consistent problem response by the API.</summary>
public sealed class MiraException : Exception
{
    public MiraException(MiraErrorKind kind, string code, string message, IReadOnlyDictionary<string, object?>? details = null)
        : base(message)
    {
        Kind = kind;
        Code = code;
        Details = details;
    }

    public MiraErrorKind Kind { get; }
    public string Code { get; }
    public IReadOnlyDictionary<string, object?>? Details { get; }

    public static MiraException Validation(string message, string code = ErrorCodes.ValidationFailed) =>
        new(MiraErrorKind.Validation, code, message);

    public static MiraException NotFound(string code, string message) => new(MiraErrorKind.NotFound, code, message);
}
