using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Domain.Entities;

namespace Mira.Application.Storage;

public sealed record VolumeDto(
    string Identifier,
    string? DriveLetter,
    string? Label,
    string? FileSystem,
    VolumeKind Kind,
    long TotalBytes,
    long FreeBytes,
    bool IsReady,
    bool IsSystemVolume,
    bool IsSelected);

public sealed record DestinationDto(
    bool IsConfigured,
    Guid? Id,
    string? VolumeIdentifier,
    string? VolumeLabel,
    string? DriveLetter,
    string? RelativeRoot,
    StorageStatusSnapshot Status);

public sealed record SetDestinationRequest(string VolumeIdentifier, string? RelativeDirectory);

public sealed class StorageService(
    IMiraDbContext db,
    IVolumeProvider volumes,
    StorageLocator locator,
    StorageState state,
    IOptions<StorageOptions> options,
    TimeProvider clock,
    ILogger<StorageService> logger)
{
    private static readonly TimeSpan WriteProbeInterval = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<VolumeDto>> GetVolumesAsync(CancellationToken ct)
    {
        var selected = await GetPrimaryAsync(ct);
        var current = state.Current;
        return volumes.GetVolumes()
            .Where(v => v.Kind != VolumeKind.Optical)
            .Select(v => new VolumeDto(
                v.Identifier, v.DriveLetter, v.Label, v.FileSystem, v.Kind, v.TotalBytes, v.FreeBytes, v.IsReady, v.IsSystemVolume,
                IsSelected: selected is not null && current.IsAvailable &&
                            (string.Equals(selected.Volume.VolumeIdentifier, v.Identifier, StringComparison.OrdinalIgnoreCase) ||
                             (selected.Volume.SerialNumber is not null && selected.Volume.SerialNumber == v.SerialNumber))))
            .OrderBy(v => v.DriveLetter ?? v.RootPathSortKey())
            .ToList();
    }

    public async Task<DestinationDto> GetDestinationAsync(CancellationToken ct)
    {
        var primary = await GetPrimaryAsync(ct);
        var status = state.Current;
        return primary is null
            ? new DestinationDto(false, null, null, null, null, null, status)
            : new DestinationDto(true, primary.Id, primary.Volume.VolumeIdentifier, primary.Volume.VolumeLabel,
                status.DriveLetter ?? primary.Volume.LastKnownDriveLetter, primary.RelativeRoot, status);
    }

    internal sealed record PreparedFolder(VolumeInfo Volume, string Relative, string Root);

    /// <summary>Checks the chosen drive and creates the folder on it.</summary>
    internal PreparedFolder PrepareFolder(SetDestinationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.VolumeIdentifier))
        {
            throw MiraException.Validation("A volume must be selected.");
        }

        var volume = volumes.FindByIdentifier(request.VolumeIdentifier)
                     ?? throw MiraException.NotFound(ErrorCodes.VolumeNotFound, "The selected volume is not connected.");
        if (!volume.IsReady)
        {
            throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The selected volume is not ready.");
        }

        var relative = FileNames.NormalizeRelativeDirectory(request.RelativeDirectory);
        var root = Path.GetFullPath(Path.Combine(volume.RootPath, relative));
        if (!root.StartsWith(Path.GetFullPath(volume.RootPath), StringComparison.OrdinalIgnoreCase))
        {
            throw MiraException.Validation("The folder must be located on the selected volume.");
        }

        if (StorageLocator.HasLinks(volume.RootPath, root))
        {
            throw MiraException.Validation("This folder is or contains a link to another place. Choose the real folder instead.");
        }

        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, $"The folder could not be created: {ex.Message}");
        }

        if (!StorageLocator.ProbeWritable(Path.Combine(root, ".mira")))
        {
            throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The selected folder is not writable.");
        }

        return new PreparedFolder(volume, relative, root);
    }

    internal async Task<StorageVolume> TrackVolumeAsync(VolumeInfo volume, DateTime now, CancellationToken ct)
    {
        var storageVolume = await db.StorageVolumes.FirstOrDefaultAsync(v => v.VolumeIdentifier == volume.Identifier, ct);
        if (storageVolume is null)
        {
            storageVolume = new StorageVolume { Id = Guid.NewGuid(), VolumeIdentifier = volume.Identifier };
            db.StorageVolumes.Add(storageVolume);
        }

        storageVolume.SerialNumber = volume.SerialNumber;
        storageVolume.LastKnownDriveLetter = volume.DriveLetter;
        storageVolume.VolumeLabel = volume.Label;
        storageVolume.FileSystem = volume.FileSystem;
        storageVolume.IsAvailable = true;
        storageVolume.LastSeenAt = now;
        return storageVolume;
    }

    /// <summary>Selects a volume and folder as the backup destination (UC-001, FR-STO-003/004/005).</summary>
    public async Task<DestinationDto> SetDestinationAsync(SetDestinationRequest request, CancellationToken ct)
    {
        if (await MirrorConfig.LoadAsync(db, ct) is { } mirror &&
            await db.StorageDestinations.AnyAsync(d => d.Id == mirror.DestinationId && d.Volume.VolumeIdentifier == request.VolumeIdentifier, ct))
        {
            throw MiraException.Validation("This drive holds the second copy. Choose another drive, or stop using this one for the second copy first.");
        }

        var (volume, relative, root) = PrepareFolder(request);
        var now = clock.GetUtcNow().UtcDateTime;

        // Re-selecting an existing MIRA folder (e.g. after moving the portable app) keeps its identity.
        var destinationId = StorageLocator.ReadMarker(root) ?? Guid.NewGuid();

        var storageVolume = await TrackVolumeAsync(volume, now, ct);
        foreach (var other in await db.StorageDestinations.Where(d => d.IsPrimary).ToListAsync(ct))
        {
            other.IsPrimary = false;
        }

        var destination = await db.StorageDestinations.FirstOrDefaultAsync(d => d.Id == destinationId, ct);
        if (destination is null)
        {
            destination = new StorageDestination { Id = destinationId, RelativeRoot = relative, CreatedAt = now };
            db.StorageDestinations.Add(destination);
        }

        destination.Volume = storageVolume;
        destination.StorageVolumeId = storageVolume.Id;
        destination.RelativeRoot = relative;
        destination.IsPrimary = true;

        StorageLocator.WriteMarker(root, destinationId, now);
        Directory.CreateDirectory(Path.Combine(root, "Library"));

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Storage destination set to {Root} on volume {Volume} ({Label})", root, volume.Identifier, volume.Label);

        state.LastWriteProbeAt = DateTime.MinValue;
        await RefreshStatusAsync(ct);
        return await GetDestinationAsync(ct);
    }

    /// <summary>Re-checks the primary destination and publishes the result (FR-STO-007/009/014).</summary>
    public async Task<StorageStatusSnapshot> RefreshStatusAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var primary = await GetPrimaryAsync(ct);
        StorageStatusSnapshot snapshot;

        if (primary is null)
        {
            snapshot = StorageStatusSnapshot.Initial with { Message = "No storage destination has been selected.", CheckedAt = now };
        }
        else
        {
            var probe = now - state.LastWriteProbeAt >= WriteProbeInterval || !state.Current.IsAvailable;
            var resolution = locator.Resolve(primary, probe);
            if (probe)
            {
                state.LastWriteProbeAt = now;
            }

            var volume = resolution.Volume;
            var lowSpace = resolution.IsAvailable && volume is not null && volume.FreeBytes < options.Value.LowSpaceThresholdBytes;
            snapshot = new StorageStatusSnapshot(
                resolution.Availability,
                lowSpace ? "Storage is available but running low on free space." : resolution.Message,
                primary.Id,
                resolution.Destination?.RootPath,
                volume?.Label ?? primary.Volume.VolumeLabel,
                volume?.DriveLetter ?? primary.Volume.LastKnownDriveLetter,
                volume?.TotalBytes,
                volume?.FreeBytes,
                lowSpace,
                now);

            if (primary.Volume.IsAvailable != resolution.IsAvailable ||
                (volume?.DriveLetter is not null && primary.Volume.LastKnownDriveLetter != volume.DriveLetter))
            {
                primary.Volume.IsAvailable = resolution.IsAvailable;
                primary.Volume.LastKnownDriveLetter = volume?.DriveLetter ?? primary.Volume.LastKnownDriveLetter;
                primary.Volume.LastSeenAt = now;
                await db.SaveChangesAsync(ct);
            }
        }

        var previous = state.Current;
        state.Update(snapshot);
        if (previous.Availability != snapshot.Availability)
        {
            var level = snapshot.IsAvailable || snapshot.Availability == StorageAvailability.NotConfigured ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "Storage status changed {Previous} -> {Current}: {Message}", previous.Availability, snapshot.Availability, snapshot.Message);
        }

        return snapshot;
    }

    /// <summary>The primary destination, verified available, for new uploads. Never falls back to another drive (BR-004).</summary>
    public async Task<ResolvedDestination> RequirePrimaryForWriteAsync(CancellationToken ct)
    {
        var primary = await GetPrimaryAsync(ct)
                      ?? throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageNotConfigured,
                          "The server owner has not selected a storage destination.");
        return RequireAvailable(primary);
    }

    public async Task<ResolvedDestination> RequireDestinationAsync(Guid destinationId, CancellationToken ct)
    {
        var destination = await db.StorageDestinations.Include(d => d.Volume).FirstOrDefaultAsync(d => d.Id == destinationId, ct)
                          ?? throw new MiraException(MiraErrorKind.Unavailable, ErrorCodes.StorageUnavailable, "The storage destination no longer exists.");
        return RequireAvailable(destination);
    }

    private ResolvedDestination RequireAvailable(StorageDestination destination)
    {
        var resolution = locator.Resolve(destination, probeWrite: false);
        if (!resolution.IsAvailable)
        {
            throw StorageLocator.ToException(resolution);
        }

        return resolution.Destination!;
    }

    private Task<StorageDestination?> GetPrimaryAsync(CancellationToken ct) =>
        db.StorageDestinations.Include(d => d.Volume).FirstOrDefaultAsync(d => d.IsPrimary, ct);
}

internal static class VolumeDtoExtensions
{
    public static string RootPathSortKey(this VolumeDto volume) => "~" + volume.Identifier;
}
