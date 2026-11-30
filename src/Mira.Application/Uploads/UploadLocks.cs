namespace Mira.Application.Uploads;

/// <summary>
/// Process-wide upload locks. Per-upload operations are serialized through a fixed set of striped
/// semaphores (no per-upload allocation to leak); finalization is serialized globally so duplicate
/// detection and the move into the library cannot race.
/// </summary>
public sealed class UploadLocks
{
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _finalize = new(1, 1);

    public Task<IDisposable> AcquireAsync(Guid uploadId, CancellationToken ct) =>
        AcquireAsync(_stripes[(uploadId.GetHashCode() & int.MaxValue) % _stripes.Length], ct);

    public Task<IDisposable> AcquireFinalizeAsync(CancellationToken ct) => AcquireAsync(_finalize, ct);

    private static async Task<IDisposable> AcquireAsync(SemaphoreSlim semaphore, CancellationToken ct)
    {
        await semaphore.WaitAsync(ct);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
