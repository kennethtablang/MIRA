using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mira.Application.Common;
using Mira.Application.Devices;
using Mira.Server.Errors;

namespace Mira.Server.Security;

public static class MiraAuth
{
    public const string DeviceScheme = "Device";
    public const string AdminScheme = "Admin";
    public const string AdminTokenHeader = "X-Mira-Admin-Token";
    public const string DeviceIdClaim = "mira:device_id";

    public static DeviceIdentity GetDevice(this ClaimsPrincipal user)
    {
        var id = user.FindFirstValue(DeviceIdClaim)
                 ?? throw new MiraException(MiraErrorKind.Unauthorized, ErrorCodes.DeviceUnauthorized, "Device authentication required.");
        return new DeviceIdentity(Guid.Parse(id), user.Identity?.Name ?? string.Empty);
    }

    /// <summary>Device callers only see their own backups; admin callers see everything.</summary>
    public static Guid? DeviceRestriction(this ClaimsPrincipal user) =>
        user.FindFirstValue(DeviceIdClaim) is { } id ? Guid.Parse(id) : null;
}

/// <summary>Bearer-token authentication for paired devices (FR-AUT-006/009, NFR-SEC-002/003).</summary>
internal sealed class DeviceTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    DeviceService devices)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var identity = await devices.AuthenticateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted);
        if (identity is null)
        {
            return AuthenticateResult.Fail("Invalid or revoked device credential.");
        }

        var claims = new ClaimsIdentity(
            [new Claim(MiraAuth.DeviceIdClaim, identity.DeviceId.ToString()), new Claim(ClaimTypes.Name, identity.DeviceName)],
            MiraAuth.DeviceScheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(claims), MiraAuth.DeviceScheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        ProblemWriter.WriteAsync(Context, StatusCodes.Status401Unauthorized, ErrorCodes.DeviceUnauthorized,
            "This device is not paired or its access has been revoked. Pair the device again from the MIRA desktop app.");

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        ProblemWriter.WriteAsync(Context, StatusCodes.Status403Forbidden, ErrorCodes.DeviceUnauthorized, "This device is not allowed to perform this operation.");
}

public sealed class AdminTokenOptions : AuthenticationSchemeOptions
{
    public string Token { get; set; } = string.Empty;
}

/// <summary>
/// Admin API authentication: loopback-only plus a per-launch secret held by the desktop WebView
/// (NFR-SEC-009: administrative endpoints are never reachable from the network).
/// </summary>
internal sealed class AdminTokenAuthenticationHandler(
    IOptionsMonitor<AdminTokenOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AdminTokenOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var remote = Context.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote))
        {
            return Task.FromResult(AuthenticateResult.Fail("Admin API is only available locally."));
        }

        var supplied = Request.Headers[MiraAuth.AdminTokenHeader].ToString();
        if (supplied.Length == 0)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var expected = Options.Token;
        if (expected.Length == 0 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected)))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid admin token."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner"), new Claim(ClaimTypes.Role, "owner")], MiraAuth.AdminScheme);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), MiraAuth.AdminScheme)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        ProblemWriter.WriteAsync(Context, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthorized, "Admin authentication required.");
}
