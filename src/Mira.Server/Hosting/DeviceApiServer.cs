using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging;

namespace Mira.Server.Hosting;

public enum ServerState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Error,
}

public sealed record DeviceApiStatus(ServerState State, int Port, string? Error, DateTime? StartedAt);

/// <summary>
/// Lifecycle of the network-facing device API (FR-SRV-005/006). It can be stopped and restarted
/// independently of the desktop UI, which talks to the separate loopback admin host.
/// </summary>
public sealed class DeviceApiServer
{
    private readonly MiraRuntime _runtime;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;
    private DeviceApiStatus _status;

    internal DeviceApiServer(MiraRuntime runtime, ILogger logger)
    {
        _runtime = runtime;
        _logger = logger;
        _status = new DeviceApiStatus(ServerState.Stopped, runtime.Options.DeviceApiPort, null, null);
    }

    public DeviceApiStatus Status => Volatile.Read(ref _status);

    public event Action<DeviceApiStatus>? StatusChanged;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_app is not null)
            {
                return;
            }

            SetStatus(ServerState.Starting, null);
            var app = DeviceApiHost.Build(_runtime);
            try
            {
                await app.StartAsync(ct);
            }
            catch (Exception ex)
            {
                await app.DisposeAsync();
                var message = IsAddressInUse(ex)
                    ? $"Port {_runtime.Options.DeviceApiPort} is already in use by another application. Choose a different port in mira.json."
                    : $"The device API could not start: {ex.Message}";
                _logger.LogError(ex, "Device API failed to start on port {Port}", _runtime.Options.DeviceApiPort);
                SetStatus(ServerState.Error, message);
                return;
            }

            _app = app;
            // Running is reported only after Kestrel has actually bound the port (SRS §2.6).
            SetStatus(ServerState.Running, null, DateTime.UtcNow);
            _logger.LogInformation("Device API listening on port {Port}", _runtime.Options.DeviceApiPort);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_app is null)
            {
                if (Status.State == ServerState.Error)
                {
                    SetStatus(ServerState.Stopped, null);
                }

                return;
            }

            SetStatus(ServerState.Stopping, null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _app.StopAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Device API did not stop within the timeout; forcing shutdown");
            }

            await _app.DisposeAsync();
            _app = null;
            SetStatus(ServerState.Stopped, null);
            _logger.LogInformation("Device API stopped");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartAsync(CancellationToken ct = default)
    {
        await StopAsync(ct);
        await StartAsync(ct);
    }

    private void SetStatus(ServerState state, string? error, DateTime? startedAt = null)
    {
        var status = new DeviceApiStatus(state, _runtime.Options.DeviceApiPort, error, startedAt);
        Volatile.Write(ref _status, status);
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Device API status listener failed");
        }
    }

    private static bool IsAddressInUse(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AddressInUseException)
            {
                return true;
            }
        }

        return false;
    }
}
