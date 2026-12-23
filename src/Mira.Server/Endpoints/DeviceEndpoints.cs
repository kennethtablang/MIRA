using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Mira.Application.Common;
using Mira.Application.Devices;
using Mira.Application.Storage;
using Mira.Application.Uploads;
using Mira.Server.Hosting;
using Mira.Server.Security;

namespace Mira.Server.Endpoints;

public sealed record DeviceStorageStatusDto(bool Available, StorageAvailability Availability, string Message);

public sealed record UploadLimitsDto(int ChunkSizeBytes, long MaxFileSizeBytes);

/// <summary>What a device needs to decide whether to upload now (FR-CON-002/003).</summary>
public sealed record DeviceServerStatusDto(
    DateTime ServerTime,
    Guid DeviceId,
    string DeviceName,
    bool AcceptingUploads,
    DeviceStorageStatusDto Storage,
    UploadLimitsDto Limits,
    /// <summary>
    /// Where this computer can be reached now, including a private VPN such as Tailscale. Phones remember these, so
    /// one paired at home before the VPN was installed can still connect from elsewhere (SRS Phase 5).
    /// </summary>
    IReadOnlyList<string> Addresses);

internal static class DeviceEndpoints
{
    public const string ChunkHashHeader = "X-Chunk-Sha256";

    public static void Map(RouteGroupBuilder api, RouteGroupBuilder device)
    {
        api.MapPost("/devices/pairing/complete",
                async (CompletePairingRequest request, PairingService pairing, CancellationToken ct) =>
                    TypedResults.Ok(await pairing.CompleteAsync(request, ct)))
            .AllowAnonymous()
            .RequireRateLimiting(DeviceApiHost.PairingRateLimit)
            .WithTags("Pairing");

        device.MapGet("/server/status", (ClaimsPrincipal user, StorageState storage, IOptions<UploadOptions> uploads, TimeProvider clock) =>
            {
                var identity = user.GetDevice();
                var s = storage.Current;
                return TypedResults.Ok(new DeviceServerStatusDto(
                    clock.GetUtcNow().UtcDateTime,
                    identity.DeviceId,
                    identity.DeviceName,
                    s.IsAvailable,
                    new DeviceStorageStatusDto(s.IsAvailable, s.Availability,
                        s.IsAvailable ? "Storage is available." : "The server's storage drive is unavailable. Uploads will resume when it is reconnected."),
                    new UploadLimitsDto(uploads.Value.ChunkSizeBytes, uploads.Value.MaxFileSizeBytes),
                    NetworkInfo.GetReachableAddresses()));
            })
            .WithTags("Server");

        var uploads = device.MapGroup("/uploads").WithTags("Uploads");

        uploads.MapPost(string.Empty, async (CreateUploadRequest request, ClaimsPrincipal user, UploadService service, CancellationToken ct) =>
        {
            var session = await service.CreateAsync(user.GetDevice(), request, ct);
            return TypedResults.Created($"/api/v1/uploads/{session.UploadId}", session);
        });

        uploads.MapGet("/{uploadId:guid}", async (Guid uploadId, ClaimsPrincipal user, UploadService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetAsync(user.GetDevice(), uploadId, ct)));

        uploads.MapPut("/{uploadId:guid}/chunks/{chunkIndex:int}",
                async (Guid uploadId, int chunkIndex, HttpContext context, IOptions<UploadOptions> options, UploadService service, CancellationToken ct) =>
                {
                    // Raise the body limit to exactly one chunk for this request only (NFR-SEC-007).
                    var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                    if (limit is { IsReadOnly: false })
                    {
                        limit.MaxRequestBodySize = options.Value.ChunkSizeBytes;
                    }

                    var chunkHash = context.Request.Headers[ChunkHashHeader].FirstOrDefault();
                    var session = await service.ReceiveChunkAsync(
                        context.User.GetDevice(), uploadId, chunkIndex, context.Request.Body, context.Request.ContentLength, chunkHash, ct);
                    // Raw bytes (application/octet-stream). No content-type routing constraint, so any
                    // client sending a plain body is accepted; the size and hash checks are what matter.
                    return TypedResults.Ok(session);
                });

        uploads.MapPost("/{uploadId:guid}/complete", async (Guid uploadId, ClaimsPrincipal user, UploadService service, CancellationToken ct) =>
            TypedResults.Ok(await service.CompleteAsync(user.GetDevice(), uploadId, ct)));

        uploads.MapDelete("/{uploadId:guid}", async (Guid uploadId, ClaimsPrincipal user, UploadService service, CancellationToken ct) =>
        {
            await service.CancelAsync(user.GetDevice(), uploadId, ct);
            return TypedResults.NoContent();
        });
    }
}
