using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mira.Mobile.Core;

// Wire contracts of the MIRA device API (README "Upload protocol"). Enums travel as strings.

public sealed record HealthDto(string Status, string Service, string ApiVersion, DateTime ServerTime);

public sealed record CompletePairingRequest(string Code, string DeviceName, string Platform, string? DeviceIdentifier);

public sealed record PairingResultDto(Guid DeviceId, string DeviceName, string Token);

public sealed record DeviceStorageStatusDto(bool Available, string Availability, string Message);

public sealed record UploadLimitsDto(int ChunkSizeBytes, long MaxFileSizeBytes);

public sealed record DeviceServerStatusDto(
    DateTime ServerTime,
    Guid DeviceId,
    string DeviceName,
    bool AcceptingUploads,
    DeviceStorageStatusDto Storage,
    UploadLimitsDto Limits,
    IReadOnlyList<string>? Addresses = null); // absent before MIRA 0.2

public sealed record CreateUploadRequest(
    string FileName,
    long SizeBytes,
    string Sha256,
    string? MimeType,
    DateTimeOffset? OriginalCreatedAt,
    DateTimeOffset? OriginalModifiedAt,
    string? ClientReference);

public sealed record UploadSessionDto(
    Guid UploadId,
    string Status,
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

public sealed record ChunkReceivedDto(Guid UploadId, int ChunkIndex, string Sha256, long ReceivedBytes, int ReceivedChunks, int TotalChunks, DateTime ExpiresAt);

public sealed record UploadCompletedDto(Guid UploadId, Guid FileId, Guid BackupId, string Sha256, long SizeBytes, bool Duplicate, DateTime CompletedAt);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount)
{
    public bool HasMore => Page * PageSize < TotalCount;
}

public sealed record BackupItemDto(
    Guid BackupId,
    Guid FileId,
    string Name,
    long SizeBytes,
    string MimeType,
    string Category,
    Guid DeviceId,
    string DeviceName,
    DateTime? OriginalCreatedAt,
    DateTime UploadedAt,
    bool? IsFavorite = null, // null: the PC runs a MIRA from before 0.3, without favorites, albums and trash
    DateTime? DeletedAt = null);

public sealed record FileActionRequest(IReadOnlyList<Guid> BackupIds, string Action);

public sealed record ChangedDto(int Changed);

public sealed record AlbumDto(Guid Id, string Name, int Count);

public sealed record AlbumNameRequest(string Name);

public sealed record AlbumItemsRequest(IReadOnlyList<Guid> BackupIds, bool Remove = false);

/// <summary>What the library shows. Everything left out isn't filtered on.</summary>
public sealed record LibraryQuery(
    string? Search = null,
    string? Category = null,
    bool Media = false,
    bool ByDateTaken = false,
    bool Favorites = false,
    bool Trash = false,
    Guid? AlbumId = null);

/// <summary>Contents of the pairing QR code shown by the desktop app.</summary>
public sealed record PairingPayload(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("hosts")] IReadOnlyList<string> Hosts,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("fp")] string Fingerprint,
    [property: JsonPropertyName("code")] string Code)
{
    public static PairingPayload? TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var p = JsonSerializer.Deserialize<PairingPayload>(raw);
            return p is { App: "mira", Version: 1, Port: > 0 and < 65536, Hosts.Count: > 0 } && Pinning.IsFingerprint(p.Fingerprint) && !string.IsNullOrWhiteSpace(p.Code)
                ? p
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
