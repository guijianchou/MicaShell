using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TerminalSsh.Core;

if (args.Length is < 2 or > 3) throw new ArgumentException("Usage: SshSmoke <python.exe> <fixture-directory> [--workspace-only|--large-banner-only]");
var directory = Path.Combine(Path.GetFullPath(args[1]), ".runs", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var statePath = Path.Combine(directory, "server.json");
var start = new ProcessStartInfo(args[0]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
start.Environment["COMPlus_DbgEnableMiniDump"] = "0";
start.ArgumentList.Add(Path.Combine(args[1], "fixture.py"));
start.ArgumentList.Add("--state");
start.ArgumentList.Add(statePath);
using var server = Process.Start(start) ?? throw new InvalidOperationException("Cannot start fixture.");
var errors = server.StandardError.ReadToEndAsync();
var passed = new List<string>();
try
{
    await Until(() => File.Exists(statePath), "loopback server startup");
    using var state = JsonDocument.Parse(await File.ReadAllTextAsync(statePath));
    var port = state.RootElement.GetProperty("port").GetInt32();
    var profile = new ConnectionProfile { Name = "Smoke", Host = "127.0.0.1", Port = port, Username = "smoke", KeepAliveSeconds = 5, ReconnectAttempts = 2 };
    var credentials = new Credentials("smoke-password", "");
    var store = new KnownHostsStore(Path.Combine(directory, "trusted"));
    var mismatchStore = new KnownHostsStore(Path.Combine(directory, "mismatch"));
    await mismatchStore.TrustAsync(profile.Host, profile.Port, "ssh-ed25519", "SHA256:deliberately-different-key");
    var trustPrompts = 0;
    Task<HostKeyDecision> Trust(HostKeyChallenge challenge)
    {
        Interlocked.Increment(ref trustPrompts);
        Check(challenge.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal), "SHA256 fingerprint supplied");
        return Task.FromResult(HostKeyDecision.TrustAndSave);
    }

    if (args.Length == 3 && args[2] == "--large-banner-only")
    {
        await LargeBannerChecks.RunAsync(profile, credentials, store, Trust, directory, Pass);
        await SaveResult(port);
        return;
    }

    if (args.Length == 3 && args[2] == "--workspace-only")
    {
        await using (var initial = new SshSession(profile, credentials, store, Trust))
        {
            await initial.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await initial.DisconnectAsync();
        }
        await RemoteWorkspaceChecks.RunAsync(profile, credentials, store, mismatchStore, directory,
            state.RootElement.GetProperty("sftpRoot").GetString()!, Pass);
        await SaveResult(port);
        return;
    }

    await using (var session = new SshSession(profile, credentials, store, Trust))
    {
        var output = new Capture(session);
        var states = new ConcurrentQueue<SessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await output.WaitFor("SMOKE_READY");
        await session.SendAsync(Encoding.UTF8.GetBytes("roundtrip-你好\n"));
        await output.WaitFor("ECHO roundtrip-你好");
        await session.SendAsync("__TRANSPORT_COUNT__\n"u8.ToArray());
        await output.WaitFor("TOTAL_TRANSPORTS 2 END");
        Check(session.State == SessionState.Connected, "connected state after roundtrip");
        Pass("Password authentication, PTY shell, UTF-8 byte roundtrip");

        session.Resize(103, 41);
        await Task.Delay(200);
        await session.SendAsync(Encoding.UTF8.GetBytes("__SIZE__\n"));
        await output.WaitFor("SIZE 103 41");
        Pass("Remote PTY resize 103 x 41");

        var previousReady = output.Count("SMOKE_READY");
        await session.SendAsync(Encoding.UTF8.GetBytes("__DROP__\n"));
        await Until(() => output.Count("SMOKE_READY") > previousReady, "reconnect after forced TCP close");
        Check(session.State == SessionState.Connected && states.Contains(SessionState.Reconnecting), "automatic reconnect state");
        Check(trustPrompts == 1, "saved trust re-used on reconnect");
        await session.SendAsync("__TRANSPORT_COUNT__\n"u8.ToArray());
        await output.WaitFor("TOTAL_TRANSPORTS 3 END");
        await session.SendAsync(Encoding.UTF8.GetBytes("after-reset\n"));
        await output.WaitFor("ECHO after-reset");
        Pass("Forced connection loss automatically reconnects; shell remains usable");

        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var stoppedCount = states.Count;
        await Task.Delay(1400);
        Check(session.State == SessionState.Disconnected && states.Count == stoppedCount, "manual disconnect does not reconnect");
        Pass("Manual disconnect suppresses automatic retries");
    }

    await using (var session = new SshSession(profile, credentials, new KnownHostsStore(Path.Combine(directory, "trusted")), _ => throw new Exception("Saved trust unexpectedly prompted")))
    {
        var output = new Capture(session);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await session.SendAsync("__TRANSPORT_COUNT__\n"u8.ToArray());
        await output.WaitFor("TOTAL_TRANSPORTS 4 END");
        await session.DisconnectAsync();
        Pass("An unknown shell host uses two transports, then reconnect and a new trusted session each use one");
    }

    await using (var session = new SshSession(profile, credentials, mismatchStore, _ => throw new Exception("Changed key must never prompt")))
    {
        var states = new ConcurrentQueue<SessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        var exception = await Fails(() => session.ConnectAsync(), "changed host key");
        Check(exception is SshSessionException && exception.InnerException is HostKeyRejectedException, "host key rejected explicitly");
        Check(session.State == SessionState.Faulted && !states.Contains(SessionState.Reconnecting), "changed key has no retries");
        Pass("Changed host key is blocked without retry or override prompt");
    }

    await using (var session = new SshSession(profile, new Credentials("incorrect", ""), store, Trust))
    {
        var states = new ConcurrentQueue<SessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        await Fails(() => session.ConnectAsync(), "invalid password");
        Check(session.State == SessionState.Faulted && !states.Contains(SessionState.Reconnecting), "invalid credentials do not retry");
        Pass("Invalid password fails without a reconnect loop");
    }

    foreach (var encrypted in new[] { false, true })
    {
        var keyProfile = profile.Clone();
        keyProfile.Authentication = AuthenticationKind.PrivateKey;
        keyProfile.PrivateKeyPath = state.RootElement.GetProperty(encrypted ? "encryptedClientKey" : "clientKey").GetString()!;
        await using var session = new SshSession(keyProfile, new Credentials("", encrypted ? "smoke-key-secret" : ""), store, Trust);
        var output = new Capture(session);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await output.WaitFor("SMOKE_READY");
        await session.DisconnectAsync();
        Pass(encrypted ? "Encrypted OpenSSH Ed25519 private-key authentication" : "OpenSSH Ed25519 private-key authentication");
    }

    await using (var session = new SshSession(profile, credentials, store, Trust))
    {
        var states = new ConcurrentQueue<SessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        var output = new Capture(session);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await session.SendAsync(Encoding.UTF8.GetBytes("__EXIT__\n"));
        await Until(() => session.State == SessionState.Disconnected, "normal shell exit");
        await output.WaitFor("GOODBYE");
        await Task.Delay(1200);
        Check(!states.Contains(SessionState.Reconnecting), "normal shell exit does not reconnect");
        Pass("Normal remote shell exit stays disconnected");
    }

    var earlyExitProfile = profile.Clone();
    earlyExitProfile.Username = "smoke-early-exit";
    await using (var session = new SshSession(earlyExitProfile, credentials, store, Trust))
    {
        var output = new Capture(session);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => session.State == SessionState.Disconnected, "immediate shell exit");
        await output.WaitFor("EARLY_GOODBYE");
        Pass("Immediate remote shell exit completes and drains final output");
    }

    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var never = new TaskCompletionSource<HostKeyDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using (var session = new SshSession(profile, credentials, new KnownHostsStore(Path.Combine(directory, "pending-trust")), _ => { waiting.TrySetResult(); return never.Task; }))
    {
        using var cts = new CancellationTokenSource();
        var connecting = session.ConnectAsync(cts.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        var error = await Fails(() => connecting, "cancel pending host trust");
        Check(error is OperationCanceledException, "pending trust cancellation throws cancellation");
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(session.State == SessionState.Disconnected, "pending trust cancellation releases transport");
        Pass("Cancellation interrupts a pending host-key confirmation");
    }

    await using (var session = new SshSession(profile, credentials, new KnownHostsStore(Path.Combine(directory, "slow-trust")), async _ =>
    {
        await Task.Delay(TimeSpan.FromSeconds(16));
        return HostKeyDecision.TrustOnce;
    }))
    {
        var output = new Capture(session);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await output.WaitFor("SMOKE_READY");
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Pass("Host-key confirmation can exceed the 15-second SSH handshake timeout");
    }

    await LargeBannerChecks.RunAsync(profile, credentials, store, Trust, directory, Pass);

    await RemoteWorkspaceChecks.RunAsync(profile, credentials, store, mismatchStore, directory,
        state.RootElement.GetProperty("sftpRoot").GetString()!, Pass);

    await using (var session = new SshSession(profile, credentials, store, Trust))
    {
        var output = new Capture(session);
        var states = new ConcurrentQueue<SessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await output.WaitFor("SMOKE_READY");
        await session.SendAsync(Encoding.UTF8.GetBytes("__STOP_SERVER__\n"));
        await Until(() => session.State == SessionState.Faulted, "bounded reconnect exhaustion", 15000);
        var stoppedCount = states.Count;
        await Task.Delay(1400);
        Check(states.Count == stoppedCount, "exhausted retries remain stopped");
        Pass("Server disappearance exhausts the configured two retries and stops");
    }

    await using (var session = new SshSession(profile, credentials, store, Trust))
    {
        using var cts = new CancellationTokenSource();
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (s, _) => { if (s == SessionState.Reconnecting) retrying.TrySetResult(); };
        var connecting = session.ConnectAsync(cts.Token);
        await retrying.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        Check(await Fails(() => connecting, "cancel backoff") is OperationCanceledException, "backoff cancellation error");
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(session.State == SessionState.Disconnected, "backoff cancellation state");
        Pass("Cancellation interrupts reconnect backoff promptly");
    }

    await SaveResult(port);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}
finally
{
    if (!server.HasExited) server.Kill(entireProcessTree: true);
    await server.WaitForExitAsync();
    var errorOutput = await errors;
    if (!string.IsNullOrWhiteSpace(errorOutput)) Console.Error.WriteLine(errorOutput);
}

void Pass(string name) { passed.Add(name); Console.WriteLine("PASS " + name); }
async Task SaveResult(int port)
{
    Console.WriteLine($"PASS: {passed.Count} actual SSH integration checks. All traffic stayed on 127.0.0.1:{port}.");
    await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new { passed, port, timeUtc = DateTimeOffset.UtcNow }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine("Evidence: " + directory);
}
static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL " + message); }
static async Task Until(Func<bool> predicate, string name, int milliseconds = 10000)
{
    var watch = Stopwatch.StartNew();
    while (!predicate())
    {
        if (watch.ElapsedMilliseconds >= milliseconds) throw new TimeoutException("FAIL timed out: " + name);
        await Task.Delay(40);
    }
}
static async Task<Exception> Fails(Func<Task> action, string name)
{
    try { await action().WaitAsync(TimeSpan.FromSeconds(10)); }
    catch (Exception ex) when (ex is not TimeoutException) { return ex; }
    throw new Exception("FAIL expected exception: " + name);
}

sealed class Capture
{
    private readonly MemoryStream _bytes = new();
    private readonly object _gate = new();
    public Capture(SshSession session) => session.OutputReceived += data => { lock (_gate) _bytes.Write(data.Span); };
    public string Text { get { lock (_gate) return Encoding.UTF8.GetString(_bytes.ToArray()); } }
    public int Count(string value) => Text.Split(value, StringSplitOptions.None).Length - 1;
    public async Task WaitFor(string text)
    {
        var watch = Stopwatch.StartNew();
        while (!Text.Contains(text, StringComparison.Ordinal))
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"FAIL output did not contain '{text}'. Received: {Text}");
            await Task.Delay(40);
        }
    }
}
