namespace Mira.Application.Library;

public sealed record RunStatus(bool Running, int Checked, int Total, DateTime? StartedAt, DateTime? FinishedAt, string? Message);

/// <summary>Progress of a long job that may only run once at a time, shared by all requests and background services.</summary>
public abstract class RunState
{
    private readonly Lock _gate = new();
    private RunStatus _run = new(false, 0, 0, null, null, null);
    private CancellationTokenSource? _cancel;

    public RunStatus Run
    {
        get
        {
            lock (_gate)
            {
                return _run;
            }
        }
    }

    public CancellationTokenSource? TryBegin(DateTime now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_run.Running)
            {
                return null;
            }

            _run = new RunStatus(true, 0, 0, now, null, null);
            return _cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
    }

    public void Report(int done, int total)
    {
        lock (_gate)
        {
            _run = _run with { Checked = done, Total = total };
        }
    }

    public void End(DateTime now, string? message)
    {
        lock (_gate)
        {
            _run = _run with { Running = false, FinishedAt = now, Message = message };
            _cancel?.Dispose();
            _cancel = null;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _cancel?.Cancel();
        }
    }
}
