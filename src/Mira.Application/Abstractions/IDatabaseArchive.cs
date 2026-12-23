namespace Mira.Application.Abstractions;

public sealed record DatabaseSummary(int Files, int Devices, DateTime? LastBackupAt);

/// <summary>Reads and prepares saved copies of MIRA's database.</summary>
public interface IDatabaseArchive
{
    /// <summary>What a copy contains. Null if it isn't a MIRA database this version can use.</summary>
    Task<DatabaseSummary?> InspectAsync(string path, bool thorough, CancellationToken ct);

    /// <summary>
    /// Copies it next to the live database, which it replaces the next time MIRA starts. All phones are signed out in it:
    /// one that was revoked after the copy was made must not get its access back.
    /// </summary>
    Task StageAsync(string path, DateTime now, CancellationToken ct);
}
