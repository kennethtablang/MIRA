namespace Mira.Application.Abstractions;

/// <summary>Reads when a photo or video was taken from the file itself.</summary>
public interface IMediaDates
{
    /// <summary>UTC, or null if the file doesn't say.</summary>
    Task<DateTime?> GetTakenAsync(string path, CancellationToken ct);
}
