using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet.Common;

namespace TerminalSsh.Core;

public sealed class SshSession : IAsyncDisposable
{
    private readonly ConnectionProfile _profile;
    private Credentials _credentials;
    private readonly HostKeyVerifier _hostKeys;
    private readonly Func<ConnectionProfile, Credentials, HostKeyVerifier, ISshTransport> _factory;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _resizeLock = new();
    private CancellationTokenSource? _lifetime;
    private Task? _run;
    private TaskCompletionSource? _initialConnection;
    private ISshTransport? _transport;
    private int _generation;
    private int _state;
    private int _disposed;
    private Exception? _lastFailure;
    private uint _columns = 120, _rows = 32;

    public event Action<ReadOnlyMemory<byte>>? OutputReceived;
    public event Action? OutputResetRequested;
    public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? OutputConsumer { get; set; }
    public event Action<SessionState, string>? StateChanged;
    public SessionState State => (SessionState)Volatile.Read(ref _state);
    public Exception? LastFailure => Volatile.Read(ref _lastFailure);

    public static bool NeedsAuthenticationUpdate(Exception failure) => failure is
        SshAuthenticationException or SshPassPhraseNullOrEmptyException or SshCredentialException;

    public static bool ImportedKeyNeedsPassphrase(string content)
    {
        // The OpenSSH cipher and KDF names are inside the base64 container. Use
        // the same parser as authentication for both OpenSSH and legacy PEM.
        var bytes = Encoding.UTF8.GetBytes(content);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var key = new Renci.SshNet.PrivateKeyFile(stream);
            return false;
        }
        catch (SshPassPhraseNullOrEmptyException) { return true; }
        catch (Exception ex) when (ex is SshException or IOException or ArgumentException or
            FormatException or System.Security.Cryptography.CryptographicException or NotSupportedException)
        {
            // Let the connection report the key format failure and offer credential recovery.
            return false;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    public SshSession(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirmHostKey)
        : this(profile, credentials, knownHosts, confirmHostKey,
            (p, c, hostKeys) => new SshNetTransport(p, c, hostKeys), Task.Delay) { }

    internal SshSession(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirmHostKey,
        Func<ConnectionProfile, Credentials, HostKeyVerifier, ISshTransport> factory,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _profile = profile.Clone();
        _credentials = credentials;
        _hostKeys = new(_profile.Host, _profile.Port, knownHosts, confirmHostKey);
        _factory = factory;
        _delay = delay;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Task initial;
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_profile.Validate() is { } error) throw new ArgumentException(error);
            if (_run is { IsCompleted: false }) initial = _initialConnection!.Task;
            else
            {
                _lifetime?.Dispose();
                _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _initialConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
                initial = _initialConnection.Task;
                var generation = NextGeneration();
                var token = _lifetime.Token;
                // Host-key confirmation may await the UI; all SSH setup stays off its thread.
                _run = Task.Run(() => RunAsync(generation, _initialConnection, token), CancellationToken.None);
            }
        }
        finally { _lifecycleGate.Release(); }
        await initial.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunAsync(int generation, TaskCompletionSource initial, CancellationToken ct)
    {
        var retries = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ISshTransport? transport = null;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task? pump = null;
                Task? bootstrap = null;
                var connectedAt = 0L;
                Exception? failure = null;
                try
                {
                    SetState(generation, retries == 0 ? SessionState.Connecting : SessionState.Reconnecting,
                        retries == 0 ? CoreText.Get("Establishing a secure connection…", "正在建立安全连接…") : CoreText.Get($"Reconnecting ({retries}/{_profile.ReconnectAttempts})…", $"正在重连（{retries}/{_profile.ReconnectAttempts}）…"));
                    transport = _factory(_profile, _credentials, _hostKeys);
                    Volatile.Write(ref _transport, transport);
                    await transport.ConnectAsync(Volatile.Read(ref _columns), Volatile.Read(ref _rows), attempt.Token).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref _generation)) return;
                    // Reset before any output, then drain immediately: a large login
                    // banner must not block SSH window updates needed by tmux startup.
                    OutputResetRequested?.Invoke();
                    pump = transport.PumpAsync(async (bytes, token) =>
                    {
                        if (generation == Volatile.Read(ref _generation) && !token.IsCancellationRequested)
                        {
                            if (OutputConsumer is { } consumer) await consumer(bytes, token).ConfigureAwait(false);
                            if (OutputReceived is { } observer) observer(bytes.ToArray());
                        }
                    }, attempt.Token);
                    if (_profile.UseTmux)
                    {
                        // Validate restricts the session name to a shell-safe identifier.
                        var notice = CoreText.Get("tmux is not installed. This remote shell cannot survive disconnects.", "未安装 tmux，会话无法跨断线保留。");
                        var command = $"if command -v tmux >/dev/null 2>&1; then tmux new-session -A -s '{_profile.TmuxSession}'; else printf '\\r\\n[MicaShell] {notice}\\r\\n'; fi\r";
                        // ShellStream.FlushAsync can synchronously wait on the SSH
                        // receive window. Keep observing the pump while it runs.
                        bootstrap = Task.Run(() => transport.WriteAsync(Encoding.UTF8.GetBytes(command), attempt.Token), CancellationToken.None);
                        if (await Task.WhenAny(pump, bootstrap).ConfigureAwait(false) == pump)
                        {
                            await pump.ConfigureAwait(false);
                            SetState(generation, SessionState.Disconnected, CoreText.Get("The remote shell has exited.", "远端终端已结束。"));
                            initial.TrySetResult();
                            return;
                        }
                        await bootstrap.ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (pump.IsCompleted)
                    {
                        await pump.ConfigureAwait(false);
                        SetState(generation, SessionState.Disconnected, CoreText.Get("The remote shell has exited.", "远端终端已结束。"));
                        initial.TrySetResult();
                        return;
                    }
                    connectedAt = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _lastFailure, null);
                    lock (_resizeLock)
                    {
                        ct.ThrowIfCancellationRequested();
                        transport.Resize(Volatile.Read(ref _columns), Volatile.Read(ref _rows));
                        SetState(generation, SessionState.Connected, CoreText.Get($"Connected · keepalive {_profile.KeepAliveSeconds}s", $"已连接 · 保活 {_profile.KeepAliveSeconds} 秒"));
                    }
                    initial.TrySetResult();
                    await pump.ConfigureAwait(false);
                    SetState(generation, SessionState.Disconnected, CoreText.Get("The remote shell has exited.", "远端终端已结束。"));
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failure = ex;
                }
                finally
                {
                    await attempt.CancelAsync().ConfigureAwait(false);
                    Interlocked.CompareExchange(ref _transport, null, transport);
                    if (transport is not null)
                        await transport.DisposeAsync().ConfigureAwait(false);
                    // Observe both tasks after cancellation/disposal unblocks their
                    // waits; preserve the original failure from the active path.
                    if (bootstrap is not null) try { await bootstrap.ConfigureAwait(false); } catch (Exception) { }
                    if (pump is not null) try { await pump.ConfigureAwait(false); } catch (Exception) { }
                }

                ct.ThrowIfCancellationRequested();
                if (connectedAt != 0 && Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromMinutes(1)) retries = 0;
                if (!_profile.AutoReconnect || !RetryPolicy.IsTransient(failure!) || retries >= _profile.ReconnectAttempts)
                {
                    var message = RetryPolicy.Describe(failure!);
                    Volatile.Write(ref _lastFailure, failure);
                    SetState(generation, SessionState.Faulted, message);
                    initial.TrySetException(new SshSessionException(message, failure!));
                    return;
                }
                retries++;
                var delay = RetryPolicy.DelayForAttempt(retries);
                SetState(generation, SessionState.Reconnecting,
                    CoreText.Get($"{RetryPolicy.Describe(failure!)} Retrying in {delay.TotalSeconds:0}s ({retries}/{_profile.ReconnectAttempts}).", $"{RetryPolicy.Describe(failure!)} {delay.TotalSeconds:0} 秒后重试（{retries}/{_profile.ReconnectAttempts}）。"));
                await _delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            initial.TrySetCanceled(ct);
            SetState(generation, SessionState.Disconnected, CoreText.Get("Disconnected.", "已断开连接。"));
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastFailure, ex);
            var message = RetryPolicy.Describe(ex);
            SetState(generation, SessionState.Faulted, message);
            initial.TrySetException(new SshSessionException(message, ex));
        }
        finally
        {
            // A stale generation must never leave a caller waiting for its initial result.
            if (!initial.Task.IsCompleted) initial.TrySetCanceled();
        }
    }

    public async Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        var expected = Volatile.Read(ref _transport);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SessionState.Connected || expected is null || !ReferenceEquals(expected, Volatile.Read(ref _transport)))
                throw new InvalidOperationException(CoreText.Get("The connection is not ready. Input was not sent.", "连接尚未就绪，输入未发送。"));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime?.Token ?? new CancellationToken(true));
            await expected.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    public void Resize(uint columns, uint rows)
    {
        lock (_resizeLock)
        {
            Volatile.Write(ref _columns, Math.Clamp(columns, 2u, 1000u));
            Volatile.Write(ref _rows, Math.Clamp(rows, 1u, 1000u));
        }
        var expected = Volatile.Read(ref _transport);
        if (State == SessionState.Connected && expected is not null)
            _ = Task.Run(() =>
            {
                try
                {
                    lock (_resizeLock)
                        if (ReferenceEquals(expected, Volatile.Read(ref _transport)) && State == SessionState.Connected)
                            expected.Resize(Volatile.Read(ref _columns), Volatile.Read(ref _rows));
                }
                catch (ObjectDisposedException) { }
                catch (SshException) { }
                catch (IOException) { }
                catch (InvalidOperationException) { }
                catch (SocketException) { }
            });
    }

    public async Task DisconnectAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var generation = NextGeneration();
            if (_lifetime is not null) await _lifetime.CancelAsync().ConfigureAwait(false);
            if (_run is not null) await _run.ConfigureAwait(false);
            _run = null;
            _lifetime?.Dispose();
            _lifetime = null;
            SetState(generation, SessionState.Disconnected, CoreText.Get("Disconnected.", "已断开连接。"));
        }
        finally { _lifecycleGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await DisconnectAsync().ConfigureAwait(false);
        _credentials = new("", "");
        OutputReceived = null;
        OutputResetRequested = null;
        OutputConsumer = null;
        StateChanged = null;
    }

    private void SetState(int generation, SessionState state, string detail)
    {
        lock (_stateLock)
        {
            if (generation != _generation) return;
            Volatile.Write(ref _state, (int)state);
            StateChanged?.Invoke(state, detail);
        }
    }

    private int NextGeneration()
    {
        lock (_stateLock) return ++_generation;
    }

}

public sealed class SshSessionException(string message, Exception innerException) : Exception(message, innerException);
public sealed class SshCredentialException(string message, Exception innerException) : Exception(message, innerException);

internal static class RetryPolicy
{
    internal static TimeSpan DelayForAttempt(int attempt) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Clamp(attempt - 1, 0, 5))));
    internal static bool IsTransient(Exception ex) => ex is SocketException or IOException or SshOperationTimeoutException or SshConnectionException
        && ex is not (HostKeyRejectedException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException);
    internal static string Describe(Exception ex) => ex switch
    {
        HostKeyRejectedException => ex.Message,
        SshAuthenticationException => CoreText.Get("Authentication failed. Check your username, password or private key.", "身份验证失败。请检查用户名、密码或私钥。"),
        SshCredentialException => CoreText.Get("Could not read or unlock the private key. Check its source and passphrase.", "无法读取或解锁私钥，请检查私钥来源与口令。"),
        TerminalOutputException => CoreText.Get("The terminal renderer stopped accepting output. Close this tab and open a new connection.", "终端渲染器已停止接收输出，请关闭此标签后重新连接。"),
        FileNotFoundException or DirectoryNotFoundException => CoreText.Get("The private key file was not found.", "找不到私钥文件。"),
        UnauthorizedAccessException => CoreText.Get("Cannot read the private key or local configuration. Check file permissions.", "无法读取私钥或本地配置，请检查文件权限。"),
        SshPassPhraseNullOrEmptyException => CoreText.Get("This private key requires a passphrase.", "此私钥需要口令。"),
        SocketException => CoreText.Get("The network connection failed or was reset.", "网络连接失败或被重置。"),
        SshOperationTimeoutException or TimeoutException => CoreText.Get("The connection timed out.", "连接超时。"),
        InvalidDataException => CoreText.Get("The local configuration or private key format is invalid.", "本地配置或私钥格式无效。"),
        IOException or SshConnectionException => CoreText.Get("The SSH connection was interrupted.", "SSH 连接已中断。"),
        _ => CoreText.Get("Cannot establish the SSH session. Check the host settings, private key format and server SSH support.", "无法建立 SSH 会话。请检查主机设置、私钥格式及服务器的 SSH 支持。")
    };
}

internal sealed class HostKeyVerifier(string host, int port, KnownHostsStore store,
    Func<HostKeyChallenge, Task<HostKeyDecision>> confirm)
{
    private string? _sessionFingerprint;

    internal async Task<string?> GetExpectedFingerprintAsync(CancellationToken ct = default) =>
        _sessionFingerprint ??= await store.GetFingerprintAsync(host, port).WaitAsync(ct).ConfigureAwait(false);

    internal async Task VerifyAsync(string keyType, string fingerprint, CancellationToken ct)
    {
        var previous = await GetExpectedFingerprintAsync(ct).ConfigureAwait(false);
        if (previous is not null)
        {
            if (!string.Equals(previous, fingerprint, StringComparison.Ordinal))
                throw new HostKeyRejectedException(CoreText.Get($"The host key changed. Connection blocked. Presented: {fingerprint}; trusted: {previous}. Verify the server identity before proceeding.", $"主机密钥已变更，连接已阻止。当前指纹：{fingerprint}；已信任指纹：{previous}。请先核实服务器身份。"));
            _sessionFingerprint = fingerprint;
            return;
        }
        var decision = await confirm(new(host, port, keyType, fingerprint, null)).WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (decision is not (HostKeyDecision.TrustOnce or HostKeyDecision.TrustAndSave))
            throw new HostKeyRejectedException(CoreText.Get("The host key was not trusted. Connection cancelled.", "未信任主机密钥，连接已取消。"));
        if (decision == HostKeyDecision.TrustAndSave)
            await store.TrustAsync(host, port, keyType, fingerprint).ConfigureAwait(false);
        _sessionFingerprint = fingerprint;
    }
}
