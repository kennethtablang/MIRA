using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Mira.Domain.Entities;

namespace Mira.Application.Abstractions;

/// <summary>Persistence boundary used by application services. Implemented by the SQLite context in Infrastructure.</summary>
public interface IMiraDbContext
{
    DbSet<ServerSetting> ServerSettings { get; }
    DbSet<StorageVolume> StorageVolumes { get; }
    DbSet<StorageDestination> StorageDestinations { get; }
    DbSet<Device> Devices { get; }
    DbSet<DeviceCredential> DeviceCredentials { get; }
    DbSet<PairingSession> PairingSessions { get; }
    DbSet<StoredFile> StoredFiles { get; }
    DbSet<DeviceBackup> DeviceBackups { get; }
    DbSet<Album> Albums { get; }
    DbSet<AlbumItem> AlbumItems { get; }
    DbSet<MirrorDeletion> MirrorDeletions { get; }
    DbSet<UploadSession> UploadSessions { get; }
    DbSet<UploadChunk> UploadChunks { get; }
    DbSet<UploadHistory> UploadHistory { get; }

    DatabaseFacade Database { get; }

    /// <summary>Writes a consistent copy of the whole database to a new file, while it is in use.</summary>
    Task CopyDatabaseAsync(string path, CancellationToken ct);

    /// <summary>Drops cached entities after a bulk update changed their rows.</summary>
    void ForgetTracked();

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
