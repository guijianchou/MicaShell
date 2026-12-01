namespace TerminalSsh.Core;

/// <summary>Allows one bounded renderer write at a time, released only by its completion acknowledgement.</summary>
public sealed class TerminalOutputFlow : IDisposable
{
    public const int MaximumChunkBytes = 64 * 1024;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _gate = new();
    private TaskCompletionSource? _pending;
    private long _nextId, _pendingId;
    private bool _disposed;
    private long _deliveredBytes;
    private int _largestChunk;

    public long DeliveredBytes => Interlocked.Read(ref _deliveredBytes);
    public int LargestChunkBytes => Volatile.Read(ref _largestChunk);

    public async ValueTask DeliverAsync(ReadOnlyMemory<byte> bytes, Action<long, ReadOnlyMemory<byte>> send,
        CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (!bytes.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource completion;
                long id;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    id = _pendingId = ++_nextId;
                    completion = _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                var chunk = bytes[..Math.Min(bytes.Length, MaximumChunkBytes)];
                if (chunk.Length > _largestChunk) Volatile.Write(ref _largestChunk, chunk.Length);
                try
                {
                    send(id, chunk);
                    await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    Interlocked.Add(ref _deliveredBytes, chunk.Length);
                }
                catch (TimeoutException ex)
                {
                    throw new TerminalOutputException("The terminal renderer did not acknowledge output within 30 seconds.", ex);
                }
                finally
                {
                    lock (_gate) if (_pendingId == id) _pending = null;
                }
                bytes = bytes[chunk.Length..];
            }
        }
        finally { _writer.Release(); }
    }

    public bool Acknowledge(long id)
    {
        lock (_gate) return id == _pendingId && _pending?.TrySetResult() == true;
    }

    public void Reject(long id, string reason)
    {
        lock (_gate)
            if (id == _pendingId) _pending?.TrySetException(new TerminalOutputException(reason));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending?.TrySetException(new ObjectDisposedException(nameof(TerminalOutputFlow)));
        }
    }
}

public sealed class TerminalOutputException(string message, Exception? innerException = null) : Exception(message, innerException);
