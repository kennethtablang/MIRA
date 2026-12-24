namespace Mira.Application.Abstractions;

/// <param name="Seconds">Length of a video.</param>
public sealed record MediaDetails(string? Camera, int? Width, int? Height, double? Seconds);

/// <summary>Reads when and how a photo or video was taken from the file itself.</summary>
public interface IMediaDates
{
    /// <summary>UTC, or null if the file doesn't say.</summary>
    Task<DateTime?> GetTakenAsync(string path, CancellationToken ct);

    /// <summary>Null if the file says nothing about itself.</summary>
    Task<MediaDetails?> GetDetailsAsync(string path, CancellationToken ct);
}
