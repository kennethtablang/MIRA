namespace Mira.Application.Abstractions;

public enum VolumeKind
{
    Unknown = 0,
    Fixed = 1,
    Removable = 2,
    Network = 3,
    Optical = 4,
    Ram = 5,
}

/// <summary>A mounted storage volume as reported by the operating system (FR-STO-001/002).</summary>
public sealed record VolumeInfo(
    string Identifier,
    string? SerialNumber,
    string RootPath,
    string? DriveLetter,
    string? Label,
    string? FileSystem,
    VolumeKind Kind,
    long TotalBytes,
    long FreeBytes,
    bool IsReady,
    bool IsSystemVolume);

/// <summary>Enumerates mounted volumes. Abstracted so tests can map temporary folders as volumes.</summary>
public interface IVolumeProvider
{
    IReadOnlyList<VolumeInfo> GetVolumes();
}

public static class VolumeProviderExtensions
{
    public static VolumeInfo? FindByIdentifier(this IVolumeProvider provider, string identifier) =>
        provider.GetVolumes().FirstOrDefault(v => string.Equals(v.Identifier, identifier, StringComparison.OrdinalIgnoreCase));
}
