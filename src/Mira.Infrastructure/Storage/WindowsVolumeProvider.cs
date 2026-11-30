using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;

namespace Mira.Infrastructure.Storage;

/// <summary>
/// Enumerates mounted volumes using <see cref="DriveInfo"/> plus Win32 calls for the stable volume
/// GUID path and serial number (FR-STO-001/002/006).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsVolumeProvider(ILogger<WindowsVolumeProvider> logger) : IVolumeProvider
{
    public IReadOnlyList<VolumeInfo> GetVolumes()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var result = new List<VolumeInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                result.Add(Describe(drive, systemRoot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug("Skipping volume {Root}: {Message}", drive.Name, ex.Message);
            }
        }

        return result;
    }

    private static VolumeInfo Describe(DriveInfo drive, string? systemRoot)
    {
        var root = drive.RootDirectory.FullName;
        var ready = drive.IsReady;
        var identifier = GetVolumeGuidPath(root) ?? root;
        string? serial = null;
        if (ready && GetVolumeInformationW(root, null, 0, out var serialNumber, out _, out _, null, 0))
        {
            serial = serialNumber.ToString("X8");
        }

        return new VolumeInfo(
            Identifier: identifier,
            SerialNumber: serial,
            RootPath: root,
            DriveLetter: root.Length >= 2 && root[1] == ':' ? root[..2].ToUpperInvariant() : null,
            Label: ready && !string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.VolumeLabel : null,
            FileSystem: ready ? drive.DriveFormat : null,
            Kind: drive.DriveType switch
            {
                DriveType.Fixed => VolumeKind.Fixed,
                DriveType.Removable => VolumeKind.Removable,
                DriveType.Network => VolumeKind.Network,
                DriveType.CDRom => VolumeKind.Optical,
                DriveType.Ram => VolumeKind.Ram,
                _ => VolumeKind.Unknown,
            },
            TotalBytes: ready ? drive.TotalSize : 0,
            FreeBytes: ready ? drive.AvailableFreeSpace : 0,
            IsReady: ready,
            IsSystemVolume: string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetVolumeGuidPath(string root)
    {
        Span<char> buffer = stackalloc char[64];
        unsafe
        {
            fixed (char* p = buffer)
            {
                return GetVolumeNameForVolumeMountPointW(root, p, (uint)buffer.Length)
                    ? new string(p)
                    : null;
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, char* volumeName, uint bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(
        string rootPathName,
        char[]? volumeNameBuffer,
        uint volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        char[]? fileSystemNameBuffer,
        uint fileSystemNameSize);
}
