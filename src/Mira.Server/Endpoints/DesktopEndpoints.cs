using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Server.Hosting;

namespace Mira.Server.Endpoints;

public sealed record BackupIdsRequest(IReadOnlyList<Guid>? BackupIds);

/// <param name="Marked">False: the drive can't store the untrusted mark, so Windows won't warn before opening the file.</param>
public sealed record RevealedDto(bool Marked);

/// <summary>The owner's file management on the PC. Admin host only.</summary>
internal static class DesktopEndpoints
{
    // Backed-up files come from phones, so only types that can't run code are opened. Everything else can be shown in
    // its folder, where the owner decides.
    private static readonly HashSet<string> Playable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".mkv", ".webm", ".avi", ".wmv", ".mpg", ".mpeg", ".ts", ".mts",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma", ".amr",
    };

    private static readonly HashSet<string> Viewable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".avif", ".tif", ".tiff", ".dng",
        ".pdf", ".txt", ".csv", ".rtf", ".epub", ".docx", ".xlsx", ".pptx",
    };

    // Formats that can carry macros (.doc, .xls, .odt, .docm...) are left out above. These can still link to outside
    // content, so they are only opened when marked as untrusted, which makes Office use Protected View.
    private static readonly HashSet<string> OnlyWhenMarked = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".xlsx", ".pptx", ".rtf", ".csv" };

    private static string ViewFolder => Path.Combine(Path.GetTempPath(), "MIRA-view");

    public static void Map(RouteGroupBuilder admin)
    {
        var files = admin.MapGroup("/files").WithTags("Files");
        files.MapPost("/trash/empty", async (BackupIdsRequest request, CollectionService collections) =>
            // Not tied to the request: once confirmed, leaving the page doesn't stop it half-way.
            TypedResults.Ok(new ChangedDto(await collections.EmptyTrashAsync(request.BackupIds, CancellationToken.None))));

        files.MapPost("/date", async (ChangeDateRequest request, DateService service, CancellationToken ct) =>
            TypedResults.Ok(await service.ChangeAsync(request, ct)));

        files.MapGet("/ids", async ([AsParameters] FileQuery query, LibraryService library, CancellationToken ct) =>
            TypedResults.Ok(await library.ListAllAsync(query, ct)));

        files.MapGet("/export", (ExportState state) => TypedResults.Ok(state.Snapshot()));
        files.MapPost("/export", async (ExportRequest request, ExportService service, MiraRuntime runtime, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime) =>
        {
            service.Check(request);
            // The folder always comes from the Windows dialog, never from the request.
            if (await Shell(runtime).PickFolderAsync("Copy files to") is not { } folder)
            {
                return Results.NoContent();
            }

            await StartAsync(scopes, services => Task.FromResult(services.GetRequiredService<ExportService>().Prepare(request, folder, lifetime.ApplicationStopping)));
            return Results.Accepted();
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32 * 1024 * 1024)); // the ids of a whole library
        files.MapPost("/export/stop", (ExportState state) =>
        {
            state.Stop();
            return TypedResults.NoContent();
        });
        files.MapDelete("/export", (ExportService service) =>
        {
            service.Forget();
            return TypedResults.NoContent();
        });

        files.MapGet("/{backupId:guid}/details", async (Guid backupId, DetailsService service, CancellationToken ct) =>
            TypedResults.Ok(await service.GetAsync(backupId, ct)));

        files.MapPost("/{fileId:guid}/open", async (Guid fileId, LibraryService library, MiraRuntime runtime, CancellationToken ct) =>
        {
            var shell = Shell(runtime);
            var path = (await library.OpenDownloadAsync(fileId, null, ct)).FullPath;
            var type = Path.GetExtension(path);
            if (Playable.Contains(type))
            {
                shell.Open(path); // players only read
            }
            else if (Viewable.Contains(type))
            {
                shell.Open(CopyToView(fileId, path)); // so that editing and saving can't change the backup
            }
            else
            {
                throw MiraException.Validation("MIRA doesn't open this type of file, because it could contain a program. Use Show in folder.");
            }

            return Results.NoContent();
        });

        files.MapPost("/{fileId:guid}/reveal", async (Guid fileId, LibraryService library, MiraRuntime runtime, CancellationToken ct) =>
        {
            var shell = Shell(runtime);
            var path = (await library.OpenDownloadAsync(fileId, null, ct)).FullPath;
            // The owner may open the original from there, so Windows and Office must know it isn't trusted.
            // The mark sits beside the content: the file and its SHA-256 stay the same.
            var marked = UntrustedMark.TryAdd(path);
            shell.Reveal(path);
            return Results.Ok(new RevealedDto(marked));
        });

        admin.MapGet("/usage", async (InsightsService insights, CancellationToken ct) => TypedResults.Ok(await insights.GetUsageAsync(ct))).WithTags("Files");
        admin.MapGet("/attention", async (InsightsService insights, MiraRuntime runtime, CancellationToken ct) =>
            TypedResults.Ok(await insights.GetAttentionAsync(runtime.StartedAt, ct))).WithTags("Desktop");
        admin.MapPost("/devices/{deviceId:guid}/albums", async (Guid deviceId, AlbumNameRequest request, CollectionService collections, CancellationToken ct) =>
            TypedResults.Ok(await collections.CreateAlbumAsync(deviceId, request, ct))).WithTags("Albums");

        var integrity = admin.MapGroup("/integrity").WithTags("File health");
        integrity.MapGet(string.Empty, async (IntegrityService service, CancellationToken ct) => TypedResults.Ok(await service.GetAsync(ct)));
        integrity.MapPost("/run", (MiraRuntime runtime, IServiceScopeFactory scopes,
            IHostApplicationLifetime lifetime) =>
        {
            _ = Task.Run(async () =>
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IntegrityService>()
                    .RunAsync(runtime.Clock.GetUtcNow().UtcDateTime, long.MaxValue, gentle: false, lifetime.ApplicationStopping);
            });
            return TypedResults.Accepted((string?)null);
        });
        integrity.MapPost("/stop", (IntegrityState state) =>
        {
            state.Stop();
            return TypedResults.NoContent();
        });

        var mirror = admin.MapGroup("/mirror").WithTags("Second copy");
        mirror.MapGet(string.Empty, async (MirrorService service, CancellationToken ct) => TypedResults.Ok(await service.GetAsync(ct)));
        mirror.MapPut(string.Empty, async (SetDestinationRequest request, MirrorService service, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            var result = await service.SetAsync(request, ct);
            InBackground(scopes, lifetime, (m, stop) => m.RunAsync(stop));
            return TypedResults.Ok(result);
        });
        mirror.MapDelete(string.Empty, async (MirrorService service, CancellationToken ct) => TypedResults.Ok(await service.RemoveAsync(ct)));
        mirror.MapPost("/run", (IServiceScopeFactory scopes, IHostApplicationLifetime lifetime) =>
        {
            InBackground(scopes, lifetime, (m, stop) => m.RunAsync(stop));
            return TypedResults.Accepted((string?)null);
        });
        mirror.MapPost("/repair", (IServiceScopeFactory scopes, IHostApplicationLifetime lifetime) =>
        {
            InBackground(scopes, lifetime, (m, stop) => m.RepairAsync(stop));
            return TypedResults.Accepted((string?)null);
        });
        mirror.MapPost("/stop", (MirrorState state) =>
        {
            state.Stop();
            return TypedResults.NoContent();
        });
        mirror.MapPost("/take-over", async (MirrorService service) => TypedResults.Ok(await service.TakeOverAsync(CancellationToken.None)));

        var import = admin.MapGroup("/import").WithTags("Import");
        import.MapGet(string.Empty, (ImportState state) => TypedResults.Ok(state.Snapshot()));
        import.MapPost("/pick", async (ImportService service, ImportState state, MiraRuntime runtime, CancellationToken ct) =>
        {
            // The folder always comes from the Windows dialog, never from the request.
            var folder = await Shell(runtime).PickFolderAsync("Add files from this folder");
            return TypedResults.Ok(folder is null ? state.Snapshot() : await Task.Run(() => service.Pick(folder, ct), ct));
        });
        import.MapPost("/start", async (ImportRequest request, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            await StartAsync(scopes, services => services.GetRequiredService<ImportService>().PrepareAsync(request, ct, lifetime.ApplicationStopping));
            return TypedResults.Accepted((string?)null);
        });
        import.MapPost("/stop", (ImportState state) =>
        {
            state.Stop();
            return TypedResults.NoContent();
        });
        import.MapDelete(string.Empty, (ImportService service) =>
        {
            service.Forget();
            return TypedResults.NoContent();
        });

        var recovery = admin.MapGroup("/recovery").WithTags("Recovery");
        recovery.MapGet(string.Empty, async (RecoveryService service, CancellationToken ct) => TypedResults.Ok(await service.FindAsync(ct)));
        recovery.MapPost("/restore", async (RestoreRequest request, RecoveryService service, MiraRuntime runtime, CancellationToken ct) =>
        {
            var shell = Shell(runtime);
            await service.StageAsync(request, ct);
            shell.Restart();
            return TypedResults.Accepted((string?)null);
        });

        var desktop = admin.MapGroup("/desktop").WithTags("Desktop");
        desktop.MapGet("/settings", (MiraRuntime runtime) => TypedResults.Ok(Shell(runtime).Settings));
        desktop.MapPut("/settings", (DesktopSettings settings, MiraRuntime runtime) => TypedResults.Ok(Shell(runtime).Save(settings)));
    }

    private static void InBackground(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, Func<MirrorService, CancellationToken, Task> job) =>
        _ = Task.Run(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await job(scope.ServiceProvider.GetRequiredService<MirrorService>(), lifetime.ApplicationStopping);
        });

    /// <summary>Prepares a long job, so that problems are reported at once, and lets it run after the request has ended.</summary>
    private static async Task StartAsync(IServiceScopeFactory scopes, Func<IServiceProvider, Task<Func<Task>>> prepare)
    {
        var scope = scopes.CreateAsyncScope();
        Func<Task> work;
        try
        {
            work = await prepare(scope.ServiceProvider);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }

        _ = Task.Run(async () =>
        {
            await using (scope)
            {
                await work();
            }
        });
    }

    private static IDesktopShell Shell(MiraRuntime runtime) =>
        runtime.Options.Shell ?? throw MiraException.Validation("This is only available in the MIRA desktop app.");

    private static string CopyToView(Guid fileId, string source)
    {
        RemoveOldCopies();
        var folder = Path.Combine(ViewFolder, fileId.ToString("N"));
        var target = Path.Combine(folder, Path.GetFileName(source));
        Directory.CreateDirectory(folder);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
        if (File.Exists(target))
        {
            File.SetAttributes(target, FileAttributes.Normal);
        }

        File.Copy(source, target, overwrite: true);
        if (!UntrustedMark.TryAdd(target) && OnlyWhenMarked.Contains(Path.GetExtension(target)))
        {
            File.Delete(target);
            throw MiraException.Validation("MIRA can't open this document safely, because the temporary folder's drive can't mark it as untrusted. Use Show in folder.");
        }

        File.SetAttributes(target, FileAttributes.ReadOnly); // makes editors ask where to save instead of losing the changes later
        return target;
    }

    private static void RemoveOldCopies()
    {
        try
        {
            foreach (var folder in Directory.Exists(ViewFolder) ? Directory.GetDirectories(ViewFolder) : [])
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > TimeSpan.FromDays(1))
                {
                    foreach (var file in Directory.GetFiles(folder))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(folder, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still open in another app; removed another time.
        }
    }
}
