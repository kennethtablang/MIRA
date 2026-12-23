using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Mira.Application.Devices;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Server.Hosting;
using Mira.Server.Updates;

namespace Mira.Server.Endpoints;

public sealed record ConnectionInfoDto(string ServerName, IReadOnlyList<string> Addresses, int Port, string CertificateSha256);

public sealed record DeviceApiStatusDto(ServerState State, int Port, string? Error, DateTime? StartedAt, ConnectionInfoDto Connection);

public sealed record AdminServerStatusDto(
    string Version,
    DateTime StartedAt,
    string DataDirectory,
    DeviceApiStatusDto DeviceApi,
    StorageStatusSnapshot Storage,
    UpdateStatusDto Update);

public sealed record UpdateSettingsRequest(bool AutoCheck);

/// <summary>Pairing session plus the QR payload the mobile app scans (FR-AUT-002/003).</summary>
public sealed record PairingCreatedDto(Guid Id, string Code, DateTime ExpiresAt, string QrPayload, ConnectionInfoDto Connection);

/// <summary>Owner-only operations. Mapped exclusively on the loopback admin host (NFR-SEC-009).</summary>
internal static class AdminEndpoints
{
    private static readonly string Version =
        typeof(AdminEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static void Map(RouteGroupBuilder admin)
    {
        var server = admin.MapGroup("/server").WithTags("Server");
        server.MapGet("/status", (MiraRuntime runtime) => TypedResults.Ok(BuildStatus(runtime)));
        server.MapPost("/device-api/start", async (MiraRuntime runtime, CancellationToken ct) =>
        {
            await runtime.DeviceApi.StartAsync(ct);
            return TypedResults.Ok(BuildStatus(runtime));
        });
        server.MapPost("/device-api/stop", async (MiraRuntime runtime, CancellationToken ct) =>
        {
            await runtime.DeviceApi.StopAsync(ct);
            return TypedResults.Ok(BuildStatus(runtime));
        });
        server.MapPost("/device-api/restart", async (MiraRuntime runtime, CancellationToken ct) =>
        {
            await runtime.DeviceApi.RestartAsync(ct);
            return TypedResults.Ok(BuildStatus(runtime));
        });

        var updates = admin.MapGroup("/updates").WithTags("Updates");
        updates.MapPost("/check", async (MiraRuntime runtime, CancellationToken ct) =>
        {
            await runtime.Updates.CheckAsync(manual: true, ct);
            return TypedResults.Ok(runtime.Updates.Status);
        });
        updates.MapPost("/install", (MiraRuntime runtime) =>
        {
            runtime.Updates.BeginInstall();
            return TypedResults.Ok(runtime.Updates.Status);
        });
        updates.MapPut("/settings", (UpdateSettingsRequest request, MiraRuntime runtime) =>
        {
            runtime.Updates.SetAutoCheck(request.AutoCheck);
            return TypedResults.Ok(runtime.Updates.Status);
        });

        var storage = admin.MapGroup("/storage").WithTags("Storage");
        storage.MapGet("/volumes", async (StorageService service, CancellationToken ct) => TypedResults.Ok(await service.GetVolumesAsync(ct)));
        storage.MapGet("/destination", async (StorageService service, CancellationToken ct) => TypedResults.Ok(await service.GetDestinationAsync(ct)));
        storage.MapPut("/destination", async (SetDestinationRequest request, StorageService service, CancellationToken ct) =>
            TypedResults.Ok(await service.SetDestinationAsync(request, ct)));
        storage.MapPost("/refresh", async (StorageService service, CancellationToken ct) => TypedResults.Ok(await service.RefreshStatusAsync(ct)));

        var devices = admin.MapGroup("/devices").WithTags("Devices");
        devices.MapPost("/pairing", async (PairingService pairing, MiraRuntime runtime, CancellationToken ct) =>
        {
            var session = await pairing.CreateAsync(ct);
            var connection = Connection(runtime);
            var qr = JsonSerializer.Serialize(new
            {
                v = 1,
                app = "mira",
                name = connection.ServerName,
                hosts = connection.Addresses,
                port = connection.Port,
                fp = connection.CertificateSha256,
                code = session.Code,
            });
            return TypedResults.Ok(new PairingCreatedDto(session.Id, session.Code, session.ExpiresAt, qr, connection));
        });
        devices.MapGet("/pairing/{id:guid}", async (Guid id, PairingService pairing, CancellationToken ct) =>
            TypedResults.Ok(await pairing.GetStatusAsync(id, ct)));
        devices.MapDelete("/pairing/{id:guid}", async (Guid id, PairingService pairing, CancellationToken ct) =>
        {
            await pairing.CancelAsync(id, ct);
            return TypedResults.NoContent();
        });
        devices.MapGet(string.Empty, async (DeviceService service, CancellationToken ct) => TypedResults.Ok(await service.ListAsync(ct)));
        devices.MapDelete("/{deviceId:guid}", async (Guid deviceId, DeviceService service, CancellationToken ct) =>
        {
            await service.RevokeAsync(deviceId, ct);
            return TypedResults.NoContent();
        });

        devices.MapPost("/{deviceId:guid}/move", async (Guid deviceId, MoveBackupsRequest request, DeviceService service) =>
            TypedResults.Ok(await service.MoveBackupsAsync(deviceId, request.ToDeviceId, CancellationToken.None)));

        admin.MapGet("/stats", async (LibraryService library, CancellationToken ct) => TypedResults.Ok(await library.GetStatsAsync(ct)))
            .WithTags("Server");
    }

    private static AdminServerStatusDto BuildStatus(MiraRuntime runtime)
    {
        var api = runtime.DeviceApi.Status;
        return new AdminServerStatusDto(
            Version,
            runtime.StartedAt,
            runtime.Paths.DataDirectory,
            new DeviceApiStatusDto(api.State, api.Port, api.Error, api.StartedAt, Connection(runtime)),
            runtime.Storage.Current,
            runtime.Updates.Status);
    }

    private static ConnectionInfoDto Connection(MiraRuntime runtime) => new(
        Environment.MachineName,
        NetworkInfo.GetReachableAddresses(),
        runtime.Options.DeviceApiPort,
        runtime.CertificateFingerprint);
}
