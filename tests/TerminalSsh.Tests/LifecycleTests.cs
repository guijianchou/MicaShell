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
        Assert.IsType<SshAuthenticationException>(session.LastFailure);
        Assert.True(SshSession.NeedsAuthenticationUpdate(session.LastFailure!));
    }

    [Fact]
    public void AuthenticationRecoveryNeverTreatsHostTrustOrNetworkFailuresAsCredentials()
    {
        Assert.True(SshSession.NeedsAuthenticationUpdate(new SshAuthenticationException("invalid password")));
        Assert.True(SshSession.NeedsAuthenticationUpdate(new SshPassPhraseNullOrEmptyException("missing passphrase")));
        Assert.True(SshSession.NeedsAuthenticationUpdate(new SshCredentialException("invalid private key", new InvalidDataException())));
        Assert.False(SshSession.NeedsAuthenticationUpdate(new HostKeyRejectedException("changed server key")));
        Assert.False(SshSession.NeedsAuthenticationUpdate(new IOException("connection reset")));
        Assert.False(SshSession.NeedsAuthenticationUpdate(new System.Net.Sockets.SocketException()));
        Assert.False(SshSession.NeedsAuthenticationUpdate(new SshConnectionException("negotiation failed")));
        Assert.False(SshSession.NeedsAuthenticationUpdate(new SshException("unsupported SSH algorithm")));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateRemoteExitDrainsFinalOutputWithoutFaultOrRetry(bool tmux)
    {
        using var flow = new TerminalOutputFlow();
        var finalOutput = "last line before exit\r\n"u8.ToArray();
        var received = new ConcurrentQueue<byte[]>();
        var states = new ConcurrentQueue<SessionState>();
        var attempts = 0;
        var transport = new FakeTransport
        {
            OnPump = async (output, ct) => await output(finalOutput, ct)
        };
        var profile = Profile(); profile.UseTmux = tmux;
        await using var session = Session(profile, () => { attempts++; return transport; });
        session.StateChanged += (state, _) => states.Enqueue(state);
        session.OutputConsumer = (bytes, ct) => flow.DeliverAsync(bytes, (id, chunk) =>
        {
            received.Enqueue(chunk.ToArray());
            flow.Acknowledge(id);
        }, ct);

        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(SessionState.Disconnected, session.State);
        Assert.Equal(finalOutput, Assert.Single(received));
        Assert.Equal(finalOutput.Length, flow.DeliveredBytes);
        Assert.Null(session.LastFailure);
        Assert.DoesNotContain(SessionState.Connected, states);
        Assert.DoesNotContain(SessionState.Faulted, states);
        Assert.DoesNotContain(SessionState.Reconnecting, states);
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(transport.Disposed);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RemoteExitDuringTmuxBootstrapDrainsFinalOutputAndReleasesTheWriterWithoutRetry()
    {
        var bootstrapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalOutput = new ConcurrentQueue<string>();
        var states = new ConcurrentQueue<SessionState>();
        var attempts = 0;
        var transport = new FakeTransport
        {
            OnWrite = async ct =>
            {
                bootstrapStarted.TrySetResult();
                await writerReleased.Task;
                try { ct.ThrowIfCancellationRequested(); }
                finally { writerFinished.TrySetResult(); }
            },
            OnPump = async (output, ct) =>
            {
                await bootstrapStarted.Task.WaitAsync(ct);
                await output("shell exited during startup\r\n"u8.ToArray(), ct);
            },
            OnDispose = () => writerReleased.TrySetResult()
        };
        var profile = Profile(); profile.UseTmux = true;
        await using var session = Session(profile, () => { attempts++; return transport; });
        session.StateChanged += (state, _) => states.Enqueue(state);
        session.OutputConsumer = (bytes, _) =>
        {
            finalOutput.Enqueue(System.Text.Encoding.UTF8.GetString(bytes.Span));
            return ValueTask.CompletedTask;
        };

        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(SessionState.Disconnected, session.State);
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("shell exited during startup\r\n", Assert.Single(finalOutput));
        Assert.True(writerFinished.Task.IsCompletedSuccessfully);
        Assert.True(transport.Disposed);
        Assert.Equal(1, attempts);
        Assert.DoesNotContain(SessionState.Connected, states);
        Assert.DoesNotContain(SessionState.Faulted, states);
        Assert.DoesNotContain(SessionState.Reconnecting, states);
        Assert.Null(session.LastFailure);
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

    [Fact]
    public async Task OutputResetsAndDrainsTheLoginBannerBeforeTmuxBootstrapWrites()
    {
        var events = new ConcurrentQueue<string>();
        var bannerDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            OnPump = async (output, ct) =>
            {
                events.Enqueue("pump");
                await output("login banner"u8.ToArray(), ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            OnWrite = async ct =>
            {
                events.Enqueue("bootstrap");
                await bannerDrained.Task.WaitAsync(ct);
            }
        };
        var profile = Profile(); profile.UseTmux = true;
        await using var session = Session(profile, () => transport);
        session.OutputResetRequested += () => events.Enqueue("reset");
        session.OutputConsumer = (bytes, _) =>
        {
            Assert.Equal("login banner", System.Text.Encoding.UTF8.GetString(bytes.Span));
            events.Enqueue("output");
            bannerDrained.TrySetResult();
            return ValueTask.CompletedTask;
        };

        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(new[] { "reset", "pump", "output", "bootstrap" }, events.ToArray());
        Assert.Equal(SessionState.Connected, session.State);
    }

    [Fact]
    public async Task RendererFailureDuringBootstrapCancelsAndDisposesTheBlockedWriter()
    {
        var bootstrapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            OnWrite = async ct =>
            {
                bootstrapStarted.TrySetResult();
                // SSH.NET's synchronous Flush can require disposal to unblock.
                await writerReleased.Task;
                try { ct.ThrowIfCancellationRequested(); }
                finally { writerFinished.TrySetResult(); }
            },
            OnPump = async (output, ct) =>
            {
                await bootstrapStarted.Task.WaitAsync(ct);
                await output("refused banner"u8.ToArray(), ct);
            },
            OnDispose = () => writerReleased.TrySetResult()
        };
        var profile = Profile(); profile.UseTmux = true;
        var attempts = 0;
        var states = new ConcurrentQueue<SessionState>();
        await using var session = Session(profile, () => { attempts++; return transport; });
        session.StateChanged += (state, _) => states.Enqueue(state);
        session.OutputConsumer = (_, _) => ValueTask.FromException(new TerminalOutputException("refused output"));

        var failure = await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.IsType<TerminalOutputException>(failure.InnerException);
        Assert.True(writerFinished.Task.IsCompletedSuccessfully);
        Assert.True(transport.Disposed);
        Assert.Equal(1, attempts);
        Assert.DoesNotContain(SessionState.Connected, states);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrDisconnectDuringBootstrapDisposesAndObservesTheBlockedWriter(bool disconnect)
    {
        using var cancellation = new CancellationTokenSource();
        var bootstrapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            OnWrite = async ct =>
            {
                bootstrapStarted.TrySetResult();
                await writerReleased.Task;
                try { ct.ThrowIfCancellationRequested(); }
                finally { writerFinished.TrySetResult(); }
            },
            OnDispose = () => writerReleased.TrySetResult()
        };
        var profile = Profile(); profile.UseTmux = true;
        var states = new ConcurrentQueue<SessionState>();
        var attempts = 0;
        await using var session = Session(profile, () => { attempts++; return transport; });
        session.StateChanged += (state, _) => states.Enqueue(state);
        var connecting = session.ConnectAsync(cancellation.Token);
        await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        if (disconnect) await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        else
        {
            await cancellation.CancelAsync();
            await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.True(writerFinished.Task.IsCompletedSuccessfully);
        Assert.True(transport.Disposed);
        Assert.Equal(1, attempts);
        Assert.DoesNotContain(SessionState.Connected, states);
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(8, 30)]
    public void RetryBackoffIsBounded(int attempt, int seconds) => Assert.Equal(TimeSpan.FromSeconds(seconds), RetryPolicy.DelayForAttempt(attempt));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResizeDuringHandshakeOrTmuxBootstrapIsAppliedBeforeConnectionCompletes(bool tmux)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Wait(CancellationToken token) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
        var transport = new FakeTransport { OnConnect = tmux ? null : Wait, OnWrite = tmux ? Wait : null };
        var profile = Profile(); profile.UseTmux = tmux;
        await using var session = Session(profile, () => transport);
        var connecting = session.ConnectAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Resize(81, 19);
        release.TrySetResult();
        await connecting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal((81u, 19u), transport.Size);
    }

    [Fact]
    public async Task DisconnectCancelsOutputWaitingForTheRendererWithoutStartingAnotherConnection()
    {
        using var flow = new TerminalOutputFlow();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            OnPump = async (output, ct) => await output("slow renderer"u8.ToArray(), ct)
        };
        var attempts = 0;
        await using var session = Session(Profile(), () => { attempts++; return transport; });
        session.OutputConsumer = (bytes, ct) => flow.DeliverAsync(bytes, (_, _) => waiting.TrySetResult(), ct);
        await session.ConnectAsync();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SessionState.Disconnected, session.State);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RendererFailureFaultsTheSessionWithoutSilentlyDroppingOrRetryingItsOutput()
    {
        var transport = new FakeTransport { OnPump = async (output, ct) => await output("refused"u8.ToArray(), ct) };
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var session = Session(Profile(), () => { attempts++; return transport; });
        session.OutputConsumer = (_, _) => ValueTask.FromException(new TerminalOutputException("refused output"));
        session.StateChanged += (state, _) => { if (state == SessionState.Faulted) faulted.TrySetResult(); };
        var failure = await Assert.ThrowsAsync<SshSessionException>(() => session.ConnectAsync());
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsType<TerminalOutputException>(failure.InnerException);
        Assert.IsType<TerminalOutputException>(session.LastFailure);
        Assert.Equal(1, attempts);
    }

    private sealed class FakeTransport : ISshTransport
    {
        internal Exception? ConnectError;
        internal Func<CancellationToken, Task>? OnConnect;
        internal Func<CancellationToken, Task>? OnWrite;
        internal Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task>? OnPump;
        internal Action? OnDispose;
        internal readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<byte[]> Writes = [];
        internal bool Disposed;
        internal (uint Columns, uint Rows) Size;
        public async Task ConnectAsync(uint columns, uint rows, CancellationToken ct)
        {
            if (OnConnect is not null) await OnConnect(ct);
            if (ConnectError is not null) throw ConnectError;
        }
        public Task PumpAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> output, CancellationToken ct) =>
            OnPump is null ? End.Task.WaitAsync(ct) : OnPump(output, ct);
        public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (OnWrite is not null) await OnWrite(ct);
            Writes.Add(bytes.ToArray());
        }
        public void Resize(uint columns, uint rows) => Size = (columns, rows);
        public ValueTask DisposeAsync() { Disposed = true; OnDispose?.Invoke(); return ValueTask.CompletedTask; }
    }
}
