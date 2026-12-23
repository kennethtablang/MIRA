namespace Mira.Mobile.Core;

/// <summary>
/// Random access to a file on the PC, for playing a video without downloading it first. Reads whole blocks, keeps the
/// recent ones, and fetches the next block ahead so playback doesn't wait on every request.
/// </summary>
public sealed class RemoteFileReader(RemoteLibrary library, Guid fileId, long size) : IDisposable
{
    private const int BlockSize = 1024 * 1024;
    private const int MaxBlocks = 12;
    private const int Attempts = 3;

    private readonly object _lock = new();
    private readonly Dictionary<long, Task<byte[]>> _blocks = [];
    private readonly LinkedList<long> _recent = new();
    private readonly CancellationTokenSource _closed = new();

    public long Size => size;

    /// <summary>Blocks until data arrives. Returns the bytes copied, or -1 at the end of the file.</summary>
    public int Read(long position, byte[] buffer, int offset, int count)
    {
        if (position >= size)
        {
            return -1;
        }

        if (count == 0)
        {
            return 0;
        }

        var index = position / BlockSize;
        var current = GetBlock(index);
        if ((index + 1) * BlockSize < size)
        {
            _ = GetBlock(index + 1);
        }

        var block = current.GetAwaiter().GetResult();
        var start = (int)(position - index * BlockSize);
        var copied = Math.Min(count, block.Length - start);
        if (copied <= 0)
        {
            throw new IOException("The file on the PC is shorter than expected.");
        }

        Array.Copy(block, start, buffer, offset, copied);
        return copied; // a short read is fine: the player asks again for the rest
    }

    private Task<byte[]> GetBlock(long index)
    {
        lock (_lock)
        {
            _recent.Remove(index);
            _recent.AddFirst(index);
            if (_blocks.TryGetValue(index, out var known) && !known.IsFaulted && !known.IsCanceled)
            {
                return known;
            }

            var task = Task.Run(() => FetchAsync(index, _closed.Token));
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // read-ahead may never be awaited
            _blocks[index] = task;
            while (_recent.Count > MaxBlocks)
            {
                _blocks.Remove(_recent.Last!.Value);
                _recent.RemoveLast();
            }

            return task;
        }
    }

    private async Task<byte[]> FetchAsync(long index, CancellationToken ct)
    {
        var from = index * BlockSize;
        var length = (int)Math.Min(BlockSize, size - from);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var client = await library.GetClientAsync() ?? throw new ServerUnreachableException("This phone isn't paired.");
                return await client.ReadRangeAsync(fileId, from, length, ct);
            }
            catch (Exception ex) when (attempt < Attempts && !ct.IsCancellationRequested && ex is ServerUnreachableException or IOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct); // e.g. switching from Wi-Fi to mobile data
            }
        }
    }

    public void Dispose() => _closed.Cancel();
}
