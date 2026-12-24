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

        files.MapGet("/timeline", async ([AsParameters] FileQuery query, int? offsetMinutes, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
            TypedResults.Ok(await library.GetTimelineAsync(query, offsetMinutes ?? 0, user.DeviceRestriction(), ct)));

        files.MapGet("/memories", async (int? offsetMinutes, ClaimsPrincipal user, InsightsService insights, CancellationToken ct) =>
            TypedResults.Ok(await insights.GetMemoriesAsync(offsetMinutes ?? 0, user.DeviceRestriction(), ct)));

        files.MapPost("/actions", async (FileActionRequest request, ClaimsPrincipal user, CollectionService collections, CancellationToken ct) =>
            TypedResults.Ok(await collections.ApplyAsync(request, user.DeviceRestriction(), ct)));

        var albums = group.MapGroup("/albums").WithTags("Albums");
        albums.MapGet(string.Empty, async (ClaimsPrincipal user, CollectionService collections, CancellationToken ct) =>
            TypedResults.Ok(await collections.ListAlbumsAsync(user.DeviceRestriction(), ct)));
        albums.MapPut("/{albumId:guid}", async (Guid albumId, AlbumNameRequest request, ClaimsPrincipal user, CollectionService collections, CancellationToken ct) =>
        {
            await collections.RenameAlbumAsync(albumId, request, user.DeviceRestriction(), ct);
            return TypedResults.NoContent();
        });
        albums.MapDelete("/{albumId:guid}", async (Guid albumId, ClaimsPrincipal user, CollectionService collections, CancellationToken ct) =>
        {
            await collections.DeleteAlbumAsync(albumId, user.DeviceRestriction(), ct);
            return TypedResults.NoContent();
        });
        albums.MapPost("/{albumId:guid}/items", async (Guid albumId, AlbumItemsRequest request, ClaimsPrincipal user, CollectionService collections, CancellationToken ct) =>
            TypedResults.Ok(await collections.ChangeAlbumItemsAsync(albumId, request, user.DeviceRestriction(), ct)));

        group.MapGet("/backup/history", async (Guid? deviceId, bool? problems, int? page, int? pageSize, ClaimsPrincipal user, LibraryService library, CancellationToken ct) =>
                TypedResults.Ok(await library.ListHistoryAsync(user.DeviceRestriction() ?? deviceId, problems ?? false, page ?? 1, pageSize ?? 50, ct)))
            .WithTags("History");
    }
}
