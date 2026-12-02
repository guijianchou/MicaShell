using System.Threading.Channels;
using Renci.SshNet;

namespace TerminalSsh.Core;

internal interface ISshTransport : IAsyncDisposable
{
    Task ConnectAsync(uint columns, uint rows, CancellationToken ct);
    Task PumpAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken ct);
    Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct);
    void Resize(uint columns, uint rows);
}

internal sealed class SshNetTransport(ConnectionProfile profile, Credentials credentials, HostKeyVerifier hostKeys) : ISshTransport
{
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    });
    private SshClient? _client;
    private ShellStream? _shell;
    private TrustedSshConnection<SshClient>? _connection;
    private int _disposed;
    private const int MaximumBufferedBytes = 1024 * 1024;
    private readonly SemaphoreSlim _readSpace = new(0, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _receiveLifetime;

    public async Task ConnectAsync(uint columns, uint rows, CancellationToken ct)
    {
        var fingerprint = await hostKeys.GetExpectedFingerprintAsync(ct).ConfigureAwait(false);
        _connection = await TrustedSshConnection<SshClient>.ConnectAsync(profile, credentials, hostKeys.VerifyAsync,
            info => new SshClient(info), ct, fingerprint).ConfigureAwait(false);
        _client = _connection.Client;
        _receiveLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var receiveToken = _receiveLifetime.Token;
        _client.ErrorOccurred += (_, e) => _signals.Writer.TryComplete(e.Exception);
        ct.ThrowIfCancellationRequested();
        _shell = _client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 16384);
        _shell.DataReceived += (_, _) =>
        {
            _signals.Writer.TryWrite(true);
            // ShellStream otherwise keeps growing its own read buffer while a slow
            // renderer consumes output. Block receipt above the high-water mark so
            // SSH/TCP flow control can apply; the reader never holds ShellStream's lock.
            try
            {
                while (!receiveToken.IsCancellationRequested && _shell.Length > MaximumBufferedBytes)
                    _readSpace.Wait(receiveToken);
            }
            catch (OperationCanceledException) { }
        };
        _shell.ErrorOccurred += (_, e) => _signals.Writer.TryComplete(e.Exception);
        _shell.Closed += (_, _) =>
        {
            // An ordinary `exit` closes the shell while SSH stays connected.
            _signals.Writer.TryComplete(_client.IsConnected ? null : new IOException("SSH transport closed."));
        };
        _signals.Writer.TryWrite(true); // Drain any banner received before event registration.
    }

    public async Task PumpAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken ct)
    {
        var shell = _shell ?? throw new InvalidOperationException("Shell is not connected.");
        var buffer = new byte[TerminalOutputFlow.MaximumChunkBytes];
        await foreach (var _ in _signals.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            while (shell.DataAvailable)
            {
                ct.ThrowIfCancellationRequested();
                var read = shell.Read(buffer, 0, buffer.Length);
                if (_readSpace.CurrentCount == 0) _readSpace.Release();
                if (read == 0) break;
                await output(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var shell = _shell ?? throw new InvalidOperationException("Shell is not connected.");
        await shell.WriteAsync(bytes, ct).ConfigureAwait(false);
        await shell.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Resize(uint columns, uint rows)
    {
        try { _shell?.ChangeWindowSize(columns, rows, 0, 0); }
        // A normal remote exit can dispose ShellStream between the startup pump
        // check and this request. The pump still drains its final bytes and EOF.
        catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _shutdown.Cancel();
        _signals.Writer.TryComplete();
        try { _shell?.Dispose(); }
        finally
        {
            _connection?.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
