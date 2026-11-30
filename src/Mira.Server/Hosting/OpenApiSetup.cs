using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Mira.Server.Hosting;

internal static class OpenApiSetup
{
    public static void AddMiraOpenApi(this IServiceCollection services, string title, string schemeName, SecuritySchemeType type, string? headerName)
    {
        services.AddOpenApi(o =>
        {
            o.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo { Title = title, Version = "v1" };
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes[schemeName] = type == SecuritySchemeType.Http
                    ? new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Device token from pairing." }
                    : new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = headerName, Description = "Per-launch admin token." };
                document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(schemeName, document)] = [] }];
                return Task.CompletedTask;
            });
        });
    }

    public static void UseMiraApiDocs(this WebApplication app, string title)
    {
        app.MapOpenApi().AllowAnonymous();
        app.UseSwaggerUI(o =>
        {
            o.SwaggerEndpoint("/openapi/v1.json", title);
            o.RoutePrefix = "swagger";
        });
    }
}
