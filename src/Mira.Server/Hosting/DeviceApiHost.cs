using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Mira.Application.Common;
using Mira.Server.Endpoints;
using Mira.Server.Errors;
using Mira.Server.Security;

namespace Mira.Server.Hosting;

/// <summary>
/// HTTPS host that paired mobile devices talk to over the LAN or a private VPN. Exposes only
/// device-scoped operations; no administrative endpoints are mapped here (SRS §9.1).
/// </summary>
internal static class DeviceApiHost
{
    public const string PairingRateLimit = "pairing";

    public static WebApplication Build(MiraRuntime runtime)
    {
        var options = runtime.Options;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = options.EnableApiDocs ? Environments.Development : Environments.Production,
        });

        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            if (options.DeviceApiListenAddress is { } address)
            {
                k.Listen(address, options.DeviceApiPort, listen => listen.UseHttps(runtime.Certificate));
            }
            else
            {
                k.ListenAnyIP(options.DeviceApiPort, listen => listen.UseHttps(runtime.Certificate));
            }
            k.AddServerHeader = false;
            // Small default; the chunk endpoint raises its own limit to exactly one chunk (NFR-SEC-007).
            k.Limits.MaxRequestBodySize = 1024 * 1024;
        });

        runtime.AddCoreServices(builder.Services);

        builder.Services.AddAuthentication(MiraAuth.DeviceScheme)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, DeviceTokenAuthenticationHandler>(MiraAuth.DeviceScheme, null);
        builder.Services.AddAuthorization();

        // Request throttling (NFR-SEC-008). Pairing is limited hard to frustrate code guessing.
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) => new ValueTask(ProblemWriter.WriteAsync(ctx.HttpContext, StatusCodes.Status429TooManyRequests,
                ErrorCodes.RateLimited, "Too many requests. Please wait and try again."));
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                // Thumbnails are counted apart: scrolling a gallery asks for many small images and must not
                // use up the allowance of a backup running at the same time.
                IsThumbnail(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter("thumbnails:" + ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 6000,
                        Window = TimeSpan.FromMinutes(1),
                    })
                    : RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 1200,
                        Window = TimeSpan.FromMinutes(1),
                    }));
            o.AddPolicy(PairingRateLimit, ctx =>
                RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(5),
                }));
        });

        if (options.EnableApiDocs)
        {
            builder.Services.AddMiraOpenApi("MIRA Device API", MiraAuth.DeviceScheme, SecuritySchemeType.Http, null);
        }

        var app = builder.Build();
        runtime.UseCommonPipeline(app);
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        if (options.EnableApiDocs)
        {
            app.UseMiraApiDocs("MIRA Device API");
        }

        var api = app.MapGroup("/api/v1");
        HealthEndpoints.Map(api);

        var device = api.MapGroup(string.Empty)
            .RequireAuthorization(new AuthorizationPolicyBuilder(MiraAuth.DeviceScheme).RequireAuthenticatedUser().Build());
        DeviceEndpoints.Map(api, device);
        LibraryEndpoints.Map(device);
        // Albums belong to a phone, so only a phone can create one. Deleting for good is only possible on the PC:
        // a lost phone must not be able to destroy backups.
        device.MapPost("/albums", async (Mira.Application.Library.AlbumNameRequest request, System.Security.Claims.ClaimsPrincipal user,
                Mira.Application.Library.CollectionService collections, CancellationToken ct) =>
            TypedResults.Ok(await collections.CreateAlbumAsync(user.GetDevice().DeviceId, request, ct))).WithTags("Albums");

        app.MapFallback((HttpContext ctx) => ProblemWriter.WriteAsync(ctx, StatusCodes.Status404NotFound, "NOT_FOUND", "Unknown API endpoint."));
        return app;
    }

    private static bool IsThumbnail(HttpContext ctx) =>
        ctx.Request.Path.Value?.EndsWith("/thumbnail", StringComparison.OrdinalIgnoreCase) == true;

    private static string ClientKey(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
