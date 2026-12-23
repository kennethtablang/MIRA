namespace Mira.Application.Abstractions;

/// <summary>Makes small JPEG images of photos, videos and documents.</summary>
public interface IThumbnailRenderer
{
    /// <summary>
    /// A JPEG whose longest side is at most <paramref name="maxSide"/> pixels, upright (EXIF orientation applied),
    /// or null when this computer can't make one for the file.
    /// </summary>
    Task<byte[]?> RenderJpegAsync(string path, int maxSide, CancellationToken ct);
}
