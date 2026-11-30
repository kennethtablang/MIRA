using System.Collections.Concurrent;
using Mira.Application.Abstractions;

namespace Mira.Tests.Support;

/// <summary>Maps temporary folders as "volumes" so tests can plug and unplug drives.</summary>
public sealed class FakeVolumeProvider : IVolumeProvider
{
    private readonly ConcurrentDictionary<string, VolumeInfo> _volumes = new();

    public VolumeInfo Add(string identifier, string rootPath, string label, long freeBytes = 100L * 1024 * 1024 * 1024)
    {
        Directory.CreateDirectory(rootPath);
        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var volume = new VolumeInfo(identifier, identifier.GetHashCode().ToString("X8"), root, null, label, "NTFS",
            VolumeKind.Removable, 2 * freeBytes, freeBytes, IsReady: true, IsSystemVolume: false);
        _volumes[identifier] = volume;
        return volume;
    }

    public void Unplug(string identifier) => _volumes.TryRemove(identifier, out _);

    public void Replug(VolumeInfo volume) => _volumes[volume.Identifier] = volume;

    public void SetFreeBytes(string identifier, long freeBytes) =>
        _volumes.AddOrUpdate(identifier, _ => throw new InvalidOperationException(), (_, v) => v with { FreeBytes = freeBytes });

    public IReadOnlyList<VolumeInfo> GetVolumes() => _volumes.Values.ToList();
}
