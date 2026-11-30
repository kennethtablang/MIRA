using Mira.Domain.Enums;

namespace Mira.Domain.Entities;

public sealed class Device
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public DevicePlatform Platform { get; set; }

    /// <summary>Optional client-supplied installation identifier. Informational only; never used for auth.</summary>
    public string? DeviceIdentifier { get; set; }

    public DeviceStatus Status { get; set; }
    public DateTime RegisteredAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    public List<DeviceCredential> Credentials { get; set; } = [];
}

public sealed class DeviceCredential
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Device Device { get; set; } = null!;

    /// <summary>Hex SHA-256 of the bearer token. The token itself is never stored.</summary>
    public required string TokenHash { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

public sealed class PairingSession
{
    public Guid Id { get; set; }

    /// <summary>Hex SHA-256 of the normalized pairing code.</summary>
    public required string CodeHash { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public Guid? DeviceId { get; set; }
}
