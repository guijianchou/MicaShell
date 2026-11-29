using System.Threading.Channels;
using Renci.SshNet;

namespace TerminalSsh.Core;

internal interface ISshTransport : IAsyncDisposable
{
    Task ConnectAsync(uint columns, uint rows, CancellationToken ct);
    Task PumpAsync(Action<ReadOnlyMemory<byte>> output, CancellationToken ct);
    Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct);
    void Resize(uint columns, uint rows);
}

internal sealed class SshNetTransport(ConnectionProfile profile, Credentials credentials,
    Func<string, string, CancellationToken, Task> verifyHostKey) : ISshTransport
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

    public async Task ConnectAsync(uint columns, uint rows, CancellationToken ct)
    {
        _connection = await TrustedSshConnection<SshClient>.ConnectAsync(profile, credentials, verifyHostKey,
            info => new SshClient(info), ct).ConfigureAwait(false);
        _client = _connection.Client;
        _client.ErrorOccurred += (_, e) => _signals.Writer.TryComplete(e.Exception);
        ct.ThrowIfCancellationRequested();
        _shell = _client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 16384);
        _shell.DataReceived += (_, _) => _signals.Writer.TryWrite(true);
        _shell.ErrorOccurred += (_, e) => _signals.Writer.TryComplete(e.Exception);
        _shell.Closed += (_, _) =>
        {
            // An ordinary `exit` closes the shell while SSH stays connected.
            _signals.Writer.TryComplete(_client.IsConnected ? null : new IOException("SSH transport closed."));
        };
        _signals.Writer.TryWrite(true); // Drain any banner received before event registration.
    }

    public async Task PumpAsync(Action<ReadOnlyMemory<byte>> output, CancellationToken ct)
    {
        var shell = _shell ?? throw new InvalidOperationException("Shell is not connected.");
        var buffer = new byte[16384];
        await foreach (var _ in _signals.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            while (shell.DataAvailable)
            {
                ct.ThrowIfCancellationRequested();
                var read = shell.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                // Subscribers may queue bytes to the UI; never expose a reused buffer.
                output(buffer.AsMemory(0, read).ToArray());
            }
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var shell = _shell ?? throw new InvalidOperationException("Shell is not connected.");
        await shell.WriteAsync(bytes, ct).ConfigureAwait(false);
        await shell.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Resize(uint columns, uint rows) => _shell?.ChangeWindowSize(columns, rows, 0, 0);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _signals.Writer.TryComplete();
        try { _shell?.Dispose(); }
        finally
        {
            _connection?.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
