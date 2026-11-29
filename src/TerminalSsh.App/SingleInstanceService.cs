using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TerminalSsh.App;

/// <summary>
/// Holds one process per physical profile directory and Windows user. The activation
/// callback runs on a worker thread; its owner must dispatch any UI work.
/// </summary>
internal sealed class SingleInstanceService : IAsyncDisposable, IDisposable
{
    private readonly FileStream _lock;
    private readonly string _pipeName;
    private readonly Action _activation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private NamedPipeServerStream? _pipe;
    private readonly Task _listener;
    private Task? _disposeTask;

    private SingleInstanceService(FileStream instanceLock, string pipeName, Action activation)
    {
        _lock = instanceLock;
        _pipeName = pipeName;
        _activation = activation;
        // Publish the pipe before returning ownership to the application. A secondary
        // launch can connect immediately even before this worker is scheduled.
        _pipe = CreatePipe();
        _listener = Task.Run(ListenAsync);
    }

    public static async Task<SingleInstanceService?> AcquireOrActivateAsync(
        string profileRoot, Action activation, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        ArgumentNullException.ThrowIfNull(activation);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(profileRoot);
        var canonicalRoot = CanonicalDirectory(profileRoot);
        var user = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The current Windows user identity could not be determined.");
        var userKey = Hash(user)[..16];
        var instanceKey = Hash(user + "\n" + canonicalRoot);
        var lockPath = Path.Combine(canonicalRoot, $".terminal-instance-{userKey}.lock");
        var pipeName = "TerminalSsh." + instanceKey;

        FileStream? instanceLock = null;
        try
        {
            instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            // Only a sharing/locking violation denotes another instance. Access and
            // storage errors must not be misreported as an existing process.
        }

        if (instanceLock is not null)
        {
            try { return new(instanceLock, pipeName, activation); }
            catch { instanceLock.Dispose(); throw; }
        }

        await ActivatePrimaryAsync(pipeName, ct).ConfigureAwait(false);
        return null;
    }

    private NamedPipeServerStream CreatePipe() => new(_pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 128, 128);

    private async Task ListenAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe;
            lock (_gate) pipe = _pipe;
            if (pipe is null) return;
            try
            {
                await pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var request = await ReadMessageAsync(pipe, requestTimeout.Token).ConfigureAwait(false);
                var reply = "ERROR\n";
                if (request == "ACTIVATE")
                {
                    try { _activation(); reply = "OK\n"; }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Activation callback failed: {ex}"); }
                }
                await pipe.WriteAsync(Encoding.ASCII.GetBytes(reply), requestTimeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(requestTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                if (!_lifetime.IsCancellationRequested)
                    System.Diagnostics.Trace.WriteLine($"Activation request ended: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    pipe.Dispose();
                    _pipe = null;
                    if (!_lifetime.IsCancellationRequested)
                        _pipe = CreatePipe();
                }
            }
        }
    }

    private static async Task ActivatePrimaryAsync(string pipeName, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Exception? lastError = null;
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                await pipe.WriteAsync("ACTIVATE\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                var reply = await ReadMessageAsync(pipe, timeout.Token).ConfigureAwait(false);
                if (reply == "OK") return;
                throw new InvalidOperationException("The running Terminal SSH instance could not restore its window.");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException)
            {
                lastError = ex;
                if (timeout.IsCancellationRequested) break;
                try { await Task.Delay(100, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new IOException(
            "Another Terminal SSH instance is using this configuration, but it did not respond within five seconds. " +
            "The second instance was not started. Restore or close the existing process and try again.", lastError);
    }

    private static async Task<string> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[16];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, 1), ct).ConfigureAwait(false);
            if (read == 0) throw new IOException("The activation pipe closed before acknowledging the request.");
            if (buffer[length] == (byte)'\n') return Encoding.ASCII.GetString(buffer, 0, length);
            length++;
        }
        throw new IOException("The activation request exceeded its fixed protocol limit.");
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        lock (_gate) _pipe?.Dispose();
        try { await _listener.ConfigureAwait(false); }
        finally
        {
            _lock.Dispose();
            _lifetime.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string CanonicalDirectory(string path)
    {
        var absolute = Path.GetFullPath(path);
        using var directory = CreateFile(absolute, 0, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, 0x02000000, 0); // FILE_FLAG_BACKUP_SEMANTICS
        if (directory.IsInvalid)
            throw new IOException("The configuration directory could not be opened for instance isolation.",
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var capacity = 512;
        while (true)
        {
            var buffer = new StringBuilder(capacity);
            var written = GetFinalPathNameByHandle(directory, buffer, (uint)capacity, 0);
            if (written == 0)
                throw new IOException("The configuration directory could not be resolved.",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            if (written < capacity)
            {
                var result = buffer.ToString();
                if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) result = @"\\" + result[8..];
                else if (result.StartsWith(@"\\?\", StringComparison.Ordinal)) result = result[4..];
                return Path.TrimEndingDirectorySeparator(result).ToUpperInvariant();
            }
            capacity = checked((int)written + 1);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}
