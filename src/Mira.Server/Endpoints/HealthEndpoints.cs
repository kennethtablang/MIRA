using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mira.Server.Endpoints;

public sealed record HealthDto(string Status, string Service, string ApiVersion, DateTime ServerTime);

internal static class HealthEndpoints
{
    /// <summary>Anonymous reachability check (FR-CON-001). Deliberately reveals nothing about storage or devices.</summary>
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/health", (TimeProvider clock) => TypedResults.Ok(new HealthDto("ok", "MIRA", "v1", clock.GetUtcNow().UtcDateTime)))
            .AllowAnonymous()
            .WithTags("Health");
    }
}
