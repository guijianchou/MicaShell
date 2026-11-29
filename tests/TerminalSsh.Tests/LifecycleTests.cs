using System.Collections.Concurrent;
using Renci.SshNet.Common;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class LifecycleTests
{
    private static ConnectionProfile Profile() => new() { Name = "test", Host = "example.test", Username = "tester", ReconnectAttempts = 2 };

    private static SshSession Session(ConnectionProfile profile, Func<ISshTransport> factory,
        Func<TimeSpan, CancellationToken, Task>? delay = null) => new(profile, new("", ""),
        new KnownHostsStore(Path.GetTempPath()), _ => Task.FromResult(HostKeyDecision.Reject),
        (_, _, _) => factory(), delay ?? ((_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }));

    [Fact]
    public async Task TransientFailuresStopAtConfiguredRetryLimit()
    {
        var attempts = 0;
        var states = new ConcurrentQueue<SessionState>();
        await using var session = Session(Profile(), () =>
        {
            attempts++;
            return new FakeTransport { ConnectError = new IOException("reset") };
        });
        session.StateChanged += (state, _) => states.Enqueue(state);
        await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync());
        Assert.Equal(3, attempts); // Initial connect plus two reconnect attempts.
        Assert.Equal(SessionState.Faulted, session.State);
        Assert.Contains(SessionState.Reconnecting, states);
    }

    [Fact]
    public async Task AuthenticationFailureNeverRetries()
    {
        var attempts = 0;
        await using var session = Session(Profile(), () =>
        {
            attempts++;
            return new FakeTransport { ConnectError = new SshAuthenticationException("bad credentials") };
        });
        await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync());
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ManualDisconnectCancelsPendingRetryAndPreventsNewTransport()
    {
        var enteredDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var session = Session(Profile(), () =>
        {
            attempts++;
            return new FakeTransport { ConnectError = new IOException("reset") };
        }, async (_, ct) =>
        {
            enteredDelay.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        var connect = session.ConnectAsync();
        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Equal(1, attempts);
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Fact]
    public async Task ManualDisconnectDuringSlowConnectSuppressesLateConnectedState()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<SessionState>();
        var transport = new FakeTransport { OnConnect = async ct => { started.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); } };
        await using var session = Session(Profile(), () => transport);
        session.StateChanged += (state, _) => states.Enqueue(state);
        var connect = session.ConnectAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.DoesNotContain(SessionState.Connected, states);
        Assert.Equal(SessionState.Disconnected, session.State);
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task ConnectedDropReconnectsAndDoesNotReplayUserInput()
    {
        var first = new FakeTransport();
        var second = new FakeTransport();
        var attempts = 0;
        var connectedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = Session(Profile(), () => ++attempts == 1 ? first : second);
        session.StateChanged += (state, _) => { if (state == SessionState.Connected && attempts == 2) connectedAgain.TrySetResult(); };
        await session.ConnectAsync();
        await session.SendAsync("ls\r"u8.ToArray());
        first.End.TrySetException(new IOException("reset"));
        await connectedAgain.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(first.Writes);
        Assert.Empty(second.Writes);
        Assert.True(first.Disposed);
        await session.DisconnectAsync();
        Assert.True(second.Disposed);
    }

    [Fact]
    public async Task CleanShellExitDoesNotAutomaticallyReconnect()
    {
        var transport = new FakeTransport();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var session = Session(Profile(), () => { attempts++; return transport; });
        session.StateChanged += (state, _) => { if (state == SessionState.Disconnected) disconnected.TrySetResult(); };
        await session.ConnectAsync();
        transport.End.SetResult();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, attempts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("x"u8.ToArray()));
    }

    [Fact]
    public async Task TmuxBootstrapCompletesBeforeConnectedAndBeforeUserInput()
    {
        var bootstrapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBootstrap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport { OnWrite = async ct => { bootstrapStarted.TrySetResult(); await finishBootstrap.Task.WaitAsync(ct); } };
        var profile = Profile();
        profile.UseTmux = true;
        await using var session = Session(profile, () => transport);
        var connect = session.ConnectAsync();
        await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(connect.IsCompleted);
        Assert.Equal(SessionState.Connecting, session.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("premature-input"u8.ToArray()));
        finishBootstrap.SetResult();
        await connect;
        await session.SendAsync("user-command\r"u8.ToArray());
        Assert.Equal(2, transport.Writes.Count);
        Assert.Contains("tmux new-session", System.Text.Encoding.UTF8.GetString(transport.Writes[0]));
        Assert.Equal("user-command\r", System.Text.Encoding.UTF8.GetString(transport.Writes[1]));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(8, 30)]
    public void RetryBackoffIsBounded(int attempt, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), RetryPolicy.DelayForAttempt(attempt));

    private sealed class FakeTransport : ISshTransport
    {
        internal Exception? ConnectError;
        internal Func<CancellationToken, Task>? OnConnect;
        internal Func<CancellationToken, Task>? OnWrite;
        internal readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<byte[]> Writes = [];
        internal bool Disposed;
        public async Task ConnectAsync(uint columns, uint rows, CancellationToken ct)
        {
            if (OnConnect is not null) await OnConnect(ct);
            if (ConnectError is not null) throw ConnectError;
        }
        public Task PumpAsync(Action<ReadOnlyMemory<byte>> output, CancellationToken ct) => End.Task.WaitAsync(ct);
        public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (OnWrite is not null) await OnWrite(ct);
            Writes.Add(bytes.ToArray());
        }
        public void Resize(uint columns, uint rows) { }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
