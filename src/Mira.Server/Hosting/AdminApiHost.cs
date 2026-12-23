using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Mira.Application.Common;
using Mira.Server.Background;
using Mira.Server.Endpoints;
using Mira.Server.Errors;
using Mira.Server.Security;

namespace Mira.Server.Hosting;

/// <summary>
/// Loopback-only host for the desktop UI and the owner's administrative API. Lives for the whole
/// application lifetime and runs the background services.
/// </summary>
internal static class AdminApiHost
{
    public static WebApplication Build(MiraRuntime runtime)
    {
        var options = runtime.Options;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = options.EnableApiDocs ? Environments.Development : Environments.Production,
        });

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, options.AdminPort);
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 1024 * 1024;
        });

        runtime.AddCoreServices(builder.Services);

        builder.Services.AddAuthentication(MiraAuth.AdminScheme)
            .AddScheme<AdminTokenOptions, AdminTokenAuthenticationHandler>(MiraAuth.AdminScheme, o => o.Token = runtime.AdminToken);
        builder.Services.AddAuthorization();

        // Guards the loopback port against DNS-rebinding from web pages in the user's normal browser.
        builder.Services.AddHostFiltering(o =>
        {
            o.AllowedHosts = ["127.0.0.1", "localhost", "[::1]"];
            o.IncludeFailureMessage = false;
        });

        if (!string.IsNullOrEmpty(options.UiDevServerOrigin))
        {
            builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
                p.WithOrigins(options.UiDevServerOrigin).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Content-Disposition")));
        }

        if (options.EnableApiDocs)
        {
            builder.Services.AddMiraOpenApi("MIRA Admin API", MiraAuth.AdminScheme, SecuritySchemeType.ApiKey, MiraAuth.AdminTokenHeader);
        }

        builder.Services.AddHostedService<StorageMonitorService>();
        builder.Services.AddHostedService<UploadMaintenanceService>();
        builder.Services.AddHostedService<IntegrityBackgroundService>();
        builder.Services.AddHostedService<MirrorBackgroundService>();
        builder.Services.AddHostedService<AttentionMonitorService>();

        var app = builder.Build();
        app.UseHostFiltering();
        runtime.UseCommonPipeline(app);

        if (!string.IsNullOrEmpty(options.UiDevServerOrigin))
        {
            app.UseCors();
        }

        MapUi(app, options.UiRootPath);

        app.UseAuthentication();
        app.UseAuthorization();

        if (options.EnableApiDocs)
        {
            app.UseMiraApiDocs("MIRA Admin API");
        }

        var api = app.MapGroup("/api/v1");
        HealthEndpoints.Map(api);

        var admin = api.MapGroup(string.Empty)
            .RequireAuthorization(new AuthorizationPolicyBuilder(MiraAuth.AdminScheme).RequireAuthenticatedUser().Build());
        AdminEndpoints.Map(admin);
        LibraryEndpoints.Map(admin);
        DesktopEndpoints.Map(admin);

        app.MapFallback("/api/{**path}", (HttpContext ctx) =>
            ProblemWriter.WriteAsync(ctx, StatusCodes.Status404NotFound, "NOT_FOUND", "Unknown API endpoint."));

        return app;
    }

    private static void MapUi(WebApplication app, string? uiRoot)
    {
        if (uiRoot is not null && File.Exists(Path.Combine(uiRoot, "index.html")))
        {
            var files = new PhysicalFileProvider(Path.GetFullPath(uiRoot));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                OnPrepareResponse = ctx =>
                {
                    // Hashed assets can be cached; index.html must always be fresh after an update.
                    ctx.Context.Response.Headers.CacheControl = ctx.File.Name == "index.html" ? "no-cache" : "public,max-age=31536000,immutable";
                },
            });
            app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
            return;
        }

        app.MapGet("/", () => Results.Content(
            """
            <!doctype html><html><head><meta charset="utf-8"><title>MIRA</title></head>
            <body style="font-family:Segoe UI,sans-serif;padding:2rem">
            <h1>MIRA server is running</h1>
            <p>The desktop interface has not been built. Run <code>npm run build</code> in the <code>ui</code> folder,
            or start the Vite dev server and set <code>MIRA_UI_DEV_URL</code>.</p>
            </body></html>
            """, "text/html"));
    }
}
