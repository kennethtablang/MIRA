using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Mira.Application.Library;
using Mira.Server.Security;

namespace Mira.Server.Endpoints;

/// <summary>
/// Browse, search, download and history (SRS §3.7). Mapped on both hosts; device callers are
/// automatically restricted to their own backups.
/// </summary>
internal static class LibraryEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        var files = group.MapGroup("/files").WithTags("Files");

        files.MapGet(string.Empty, async ([AsParameters] FileQuery query, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
            TypedResults.Ok(await library.ListBackupsAsync(query, user.DeviceRestriction(), ct)));

        files.MapGet("/{fileId:guid}", async (Guid fileId, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
            TypedResults.Ok(await library.GetFileAsync(fileId, user.DeviceRestriction(), ct)));

        files.MapGet("/{fileId:guid}/download", async (Guid fileId, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
        {
            var download = await library.OpenDownloadAsync(fileId, user.DeviceRestriction(), ct);
            // Streamed from disk with range support so interrupted restores can resume.
            return TypedResults.PhysicalFile(download.FullPath, download.MimeType, download.DownloadName, enableRangeProcessing: true);
        });

        files.MapGet("/{fileId:guid}/thumbnail", async (Guid fileId, ThumbnailSize? size, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
            TypedResults.Bytes(await library.GetThumbnailAsync(fileId, size ?? ThumbnailSize.Grid, user.DeviceRestriction(), ct), "image/jpeg"));

        group.MapGet("/backup/history", async (Guid? deviceId, int? page, int? pageSize, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
                TypedResults.Ok(await library.ListHistoryAsync(user.DeviceRestriction() ?? deviceId, page ?? 1, pageSize ?? 50, ct)))
            .WithTags("History");
    }
}
