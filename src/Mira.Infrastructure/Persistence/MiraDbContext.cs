using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Mira.Application.Abstractions;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Infrastructure.Persistence;

/// <summary>SQLite metadata store. Holds metadata only; file contents live on the storage destination (FR-FIL-007).</summary>
public sealed class MiraDbContext(DbContextOptions<MiraDbContext> options) : DbContext(options), IMiraDbContext
{
    public DbSet<ServerSetting> ServerSettings => Set<ServerSetting>();
    public DbSet<StorageVolume> StorageVolumes => Set<StorageVolume>();
    public DbSet<StorageDestination> StorageDestinations => Set<StorageDestination>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceCredential> DeviceCredentials => Set<DeviceCredential>();
    public DbSet<PairingSession> PairingSessions => Set<PairingSession>();
    public DbSet<StoredFile> StoredFiles => Set<StoredFile>();
    public DbSet<DeviceBackup> DeviceBackups => Set<DeviceBackup>();
    public DbSet<Album> Albums => Set<Album>();
    public DbSet<AlbumItem> AlbumItems => Set<AlbumItem>();
    public DbSet<MirrorDeletion> MirrorDeletions => Set<MirrorDeletion>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<UploadChunk> UploadChunks => Set<UploadChunk>();
    public DbSet<UploadHistory> UploadHistory => Set<UploadHistory>();

    public Task CopyDatabaseAsync(string path, CancellationToken ct) => Database.ExecuteSqlAsync($"VACUUM INTO {path}", ct);

    public void ForgetTracked() => ChangeTracker.Clear();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // All timestamps are UTC. SQLite stores them as sortable ISO-8601 text; restore the Kind on read.
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        builder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();

        // Enums as text keep the database readable during recovery and diagnostics.
        builder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<ServerSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasMaxLength(4000);
        });

        model.Entity<StorageVolume>(e =>
        {
            e.HasIndex(x => x.VolumeIdentifier).IsUnique();
            e.Property(x => x.VolumeIdentifier).HasMaxLength(260);
            e.Property(x => x.SerialNumber).HasMaxLength(32);
            e.Property(x => x.LastKnownDriveLetter).HasMaxLength(8);
            e.Property(x => x.VolumeLabel).HasMaxLength(128);
            e.Property(x => x.FileSystem).HasMaxLength(32);
        });

        model.Entity<StorageDestination>(e =>
        {
            e.Property(x => x.RelativeRoot).HasMaxLength(260);
            e.HasOne(x => x.Volume).WithMany().HasForeignKey(x => x.StorageVolumeId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<Device>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.DeviceIdentifier).HasMaxLength(200);
            e.HasMany(x => x.Credentials).WithOne(x => x.Device).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<DeviceCredential>(e =>
        {
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
        });

        model.Entity<PairingSession>(e =>
        {
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.HasIndex(x => x.CodeHash).IsUnique();
        });

        model.Entity<StoredFile>(e =>
        {
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.MimeType).HasMaxLength(255);
            e.Property(x => x.OriginalName).HasMaxLength(255);
            e.Property(x => x.StoredName).HasMaxLength(255);
            e.Property(x => x.RelativePath).HasMaxLength(1024);
            e.Property(x => x.Health).HasDefaultValue(FileHealth.Unknown); // for files stored before health checks existed
            e.HasIndex(x => new { x.Sha256, x.SizeBytes });
            e.HasIndex(x => x.VerifiedAt);
            e.HasIndex(x => new { x.SizeBytes, x.Id });
            e.Property(x => x.MirrorPath).HasMaxLength(1024);
            e.HasIndex(x => x.MirrorPath);
            e.HasOne(x => x.StorageDestination).WithMany().HasForeignKey(x => x.StorageDestinationId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<MirrorDeletion>(e => e.Property(x => x.Path).HasMaxLength(1024));

        model.Entity<DeviceBackup>(e =>
        {
            e.Property(x => x.OriginalName).HasMaxLength(255);
            e.Property(x => x.MimeType).HasMaxLength(255);
            e.HasIndex(x => new { x.DeviceId, x.UploadedAt });
            e.HasIndex(x => x.UploadedAt);
            e.HasIndex(x => x.OriginalName);
            e.HasIndex(x => x.StoredFileId);
            e.HasIndex(x => x.DeletedAt);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.StoredFile).WithMany(x => x.Backups).HasForeignKey(x => x.StoredFileId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<Album>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Items).WithOne().HasForeignKey(x => x.AlbumId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AlbumItem>(e =>
        {
            e.HasKey(x => new { x.AlbumId, x.BackupId });
            e.HasOne(x => x.Backup).WithMany().HasForeignKey(x => x.BackupId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<UploadSession>(e =>
        {
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.MimeType).HasMaxLength(255);
            e.Property(x => x.ExpectedSha256).HasMaxLength(64);
            e.Property(x => x.ClientReference).HasMaxLength(200);
            e.Property(x => x.FinalRelativePath).HasMaxLength(1024);
            e.Property(x => x.ErrorCode).HasMaxLength(64);
            e.HasIndex(x => new { x.DeviceId, x.Status });
            e.HasIndex(x => new { x.DeviceId, x.ClientReference });
            e.HasIndex(x => new { x.Status, x.ExpiresAt });
            e.HasMany(x => x.Chunks).WithOne().HasForeignKey(x => x.UploadSessionId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<UploadChunk>(e =>
        {
            e.HasKey(x => new { x.UploadSessionId, x.ChunkIndex });
            e.Property(x => x.Sha256).HasMaxLength(64);
        });

        model.Entity<UploadHistory>(e =>
        {
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.ErrorCode).HasMaxLength(64);
            e.HasIndex(x => x.FinishedAt);
            e.HasIndex(x => new { x.DeviceId, x.FinishedAt });
        });
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v == null ? v : v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime(),
        v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
}
