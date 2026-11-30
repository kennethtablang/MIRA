using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Abstractions;
using Mira.Application.Common;
using Mira.Domain.Entities;
using Mira.Domain.Enums;

namespace Mira.Application.Devices;

public sealed record PairingSessionDto(Guid Id, string Code, DateTime ExpiresAt);

public enum PairingState
{
    Pending,
    Completed,
    Expired,
    Cancelled,
}

public sealed record PairingStatusDto(Guid Id, PairingState State, DateTime ExpiresAt, Guid? DeviceId, string? DeviceName);

public sealed record CompletePairingRequest(string Code, string DeviceName, DevicePlatform Platform, string? DeviceIdentifier);

/// <summary>Returned once to the device. The token is never retrievable again (only its hash is stored).</summary>
public sealed record PairingResultDto(Guid DeviceId, string DeviceName, string Token);

/// <summary>Owner-controlled pairing with time-limited, single-use codes (FR-AUT-001..005, NFR-SEC-004).</summary>
public sealed class PairingService(
    IMiraDbContext db,
    IOptions<PairingOptions> options,
    TimeProvider clock,
    ILogger<PairingService> logger)
{
    // Unambiguous alphabet (no 0/O, 1/I/L): 31^8 ≈ 8.5e11 combinations, plus expiry and rate limiting.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;

    public async Task<PairingSessionDto> CreateAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var code = GenerateCode();
        var session = new PairingSession
        {
            Id = Guid.NewGuid(),
            CodeHash = HashCode(code),
            CreatedAt = now,
            ExpiresAt = now + options.Value.CodeLifetime,
        };
        db.PairingSessions.Add(session);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Pairing session {PairingId} created, expires {ExpiresAt:o}", session.Id, session.ExpiresAt);
        return new PairingSessionDto(session.Id, Format(code), session.ExpiresAt);
    }

    public async Task<PairingStatusDto> GetStatusAsync(Guid id, CancellationToken ct)
    {
        var session = await db.PairingSessions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct)
                      ?? throw MiraException.NotFound(ErrorCodes.PairingInvalid, "Pairing session not found.");
        var now = clock.GetUtcNow().UtcDateTime;
        string? deviceName = null;
        if (session.DeviceId is { } deviceId)
        {
            deviceName = await db.Devices.Where(d => d.Id == deviceId).Select(d => d.Name).FirstOrDefaultAsync(ct);
        }

        var state = session.UsedAt is not null ? PairingState.Completed
            : session.CancelledAt is not null ? PairingState.Cancelled
            : session.ExpiresAt <= now ? PairingState.Expired
            : PairingState.Pending;
        return new PairingStatusDto(session.Id, state, session.ExpiresAt, session.DeviceId, deviceName);
    }

    public async Task CancelAsync(Guid id, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.PairingSessions
            .Where(p => p.Id == id && p.UsedAt == null && p.CancelledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CancelledAt, now), ct);
    }

    /// <summary>Validates a code and registers the device (UC-002 steps 5-6).</summary>
    public async Task<PairingResultDto> CompleteAsync(CompletePairingRequest request, CancellationToken ct)
    {
        var normalized = Normalize(request.Code);
        if (normalized.Length != CodeLength)
        {
            throw new MiraException(MiraErrorKind.Validation, ErrorCodes.PairingInvalid, "The pairing code is not valid.");
        }

        var deviceName = request.DeviceName?.Trim() ?? string.Empty;
        if (deviceName.Length is 0 or > 100 || deviceName.Any(char.IsControl))
        {
            throw MiraException.Validation("Device name must be 1-100 printable characters.");
        }

        var identifier = request.DeviceIdentifier?.Trim();
        if (identifier is { Length: > 200 })
        {
            throw MiraException.Validation("Device identifier is too long.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var hash = HashCode(normalized);
        var session = await db.PairingSessions.AsNoTracking().FirstOrDefaultAsync(p => p.CodeHash == hash, ct);
        if (session is null || session.CancelledAt is not null || session.UsedAt is not null)
        {
            logger.LogWarning("Rejected pairing attempt with an invalid or already used code");
            throw new MiraException(MiraErrorKind.Unauthorized, ErrorCodes.PairingInvalid, "The pairing code is not valid or has already been used.");
        }

        if (session.ExpiresAt <= now)
        {
            throw new MiraException(MiraErrorKind.Gone, ErrorCodes.PairingExpired, "The pairing code has expired. Generate a new code on the MIRA desktop app.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var device = new Device
        {
            Id = Guid.NewGuid(),
            Name = deviceName,
            Platform = request.Platform,
            DeviceIdentifier = identifier,
            Status = DeviceStatus.Active,
            RegisteredAt = now,
            LastSeenAt = now,
        };
        var token = Crypto.NewToken();
        db.Devices.Add(device);
        db.DeviceCredentials.Add(new DeviceCredential
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            TokenHash = Crypto.Sha256Hex(token),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);

        // Atomic single-use claim: only one concurrent request can flip UsedAt from null.
        var claimed = await db.PairingSessions
            .Where(p => p.Id == session.Id && p.UsedAt == null && p.CancelledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.UsedAt, now).SetProperty(p => p.DeviceId, device.Id), ct);
        if (claimed != 1)
        {
            await tx.RollbackAsync(ct);
            throw new MiraException(MiraErrorKind.Unauthorized, ErrorCodes.PairingInvalid, "The pairing code has already been used.");
        }

        await tx.CommitAsync(ct);
        logger.LogInformation("Device {DeviceId} ({Platform}) paired via session {PairingId}", device.Id, device.Platform, session.Id);
        return new PairingResultDto(device.Id, device.Name, token);
    }

    internal static string Normalize(string? code) =>
        new((code ?? string.Empty).ToUpperInvariant().Where(c => c is not ('-' or ' ')).ToArray());

    private static string HashCode(string normalizedCode) => Crypto.Sha256Hex("mira-pairing:" + normalizedCode);

    private static string GenerateCode()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return new string(chars);
    }

    private static string Format(string code) => $"{code[..4]}-{code[4..]}";
}
