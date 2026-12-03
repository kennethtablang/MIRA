using Mira.Domain.Enums;

namespace Mira.Application.Uploads;

/// <param name="FileName">Original filename; reduced to a safe single segment server-side.</param>
/// <param name="SizeBytes">Exact size of the file in bytes.</param>
/// <param name="Sha256">Lower- or upper-case hex SHA-256 of the whole file, computed by the client.</param>
/// <param name="MimeType">Optional client MIME type; the extension takes precedence when known.</param>
/// <param name="ClientReference">Optional idempotency key (e.g. MediaStore id + modified time). Retries return the same session.</param>
public sealed record CreateUploadRequest(
    string FileName,
    long SizeBytes,
    string Sha256,
    string? MimeType = null,
    DateTimeOffset? OriginalCreatedAt = null,
    DateTimeOffset? OriginalModifiedAt = null,
    string? ClientReference = null);

public sealed record UploadSessionDto(
    Guid UploadId,
    UploadStatus Status,
    string FileName,
    long SizeBytes,
    int ChunkSize,
    int TotalChunks,
    long ReceivedBytes,
    IReadOnlyList<int> ReceivedChunks,
    DateTime ExpiresAt,
    Guid? FileId,
    bool Duplicate,
    string? ErrorCode);

/// <summary>Acknowledges one stored chunk (PUT /uploads/{id}/chunks/{index}).</summary>
public sealed record ChunkReceivedDto(
    Guid UploadId,
    int ChunkIndex,
    string Sha256,
    long ReceivedBytes,
    int ReceivedChunks,
    int TotalChunks,
    DateTime ExpiresAt);

/// <summary>Returned only after the file is written, verified and recorded (FR-UPL-010, BR-005).</summary>
public sealed record UploadCompletedDto(
    Guid UploadId,
    Guid FileId,
    Guid BackupId,
    string Sha256,
    long SizeBytes,
    bool Duplicate,
    DateTime CompletedAt);
