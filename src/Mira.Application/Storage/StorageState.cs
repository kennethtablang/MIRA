namespace Mira.Application.Storage;

public sealed record StorageStatusSnapshot(
    StorageAvailability Availability,
    string Message,
    Guid? DestinationId,
    string? RootPath,
    string? VolumeLabel,
    string? DriveLetter,
    long? TotalBytes,
    long? FreeBytes,
    bool IsLowSpace,
    DateTime CheckedAt)
{
    public static StorageStatusSnapshot Initial { get; } =
        new(StorageAvailability.NotConfigured, "Storage has not been checked yet.", null, null, null, null, null, null, false, DateTime.MinValue);

    public bool IsAvailable => Availability == StorageAvailability.Available;
}

/// <summary>
/// Latest known storage status, shared process-wide. Updated by the storage monitor and by
/// destination changes; read by the dashboard and the device API.
/// </summary>
public sealed class StorageState
{
    private StorageStatusSnapshot _current = StorageStatusSnapshot.Initial;

    public StorageStatusSnapshot Current => Volatile.Read(ref _current);

    internal DateTime LastWriteProbeAt { get; set; } = DateTime.MinValue;

    /// <summary>Raised when availability or the low-space flag changes (old, new).</summary>
    public event Action<StorageStatusSnapshot, StorageStatusSnapshot>? Changed;

    public void Update(StorageStatusSnapshot snapshot)
    {
        var previous = Interlocked.Exchange(ref _current, snapshot);
        if (previous.Availability != snapshot.Availability || previous.IsLowSpace != snapshot.IsLowSpace ||
            previous.DestinationId != snapshot.DestinationId)
        {
            Changed?.Invoke(previous, snapshot);
        }
    }
}
