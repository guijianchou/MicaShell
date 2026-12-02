using System.Globalization;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace TerminalSsh.Core;

public enum RemoteLinkTargetKind { None, Directory, File, Missing, PermissionDenied, Unsupported }

public sealed record RemoteFileEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime LastWriteTime)
{
    public bool IsSymbolicLink { get; init; }
    public bool IsRegularFile { get; init; }
    public RemoteLinkTargetKind LinkTargetKind { get; init; }
    public bool CanDownload => IsRegularFile && (!IsSymbolicLink || LinkTargetKind == RemoteLinkTargetKind.File);
}

/// <summary>Exact upload staging paths retained by an owning terminal across workspace replacements.</summary>
public sealed class RemoteUploadCleanupLedger
{
    private readonly object _sync = new();
    private readonly Dictionary<Scope, HashSet<string>> _paths = [];
    private readonly record struct Scope(string Host, int Port, string Username, string Fingerprint);
    private static Scope For(ConnectionProfile profile, string fingerprint) =>
        new(profile.Host.ToUpperInvariant(), profile.Port, profile.Username, fingerprint);

    internal void Add(ConnectionProfile profile, string fingerprint, string path)
    {
        lock (_sync)
        {
            var scope = For(profile, fingerprint);
            if (!_paths.TryGetValue(scope, out var paths)) _paths[scope] = paths = new(StringComparer.Ordinal);
            paths.Add(path);
        }
    }

    internal string[] Snapshot(ConnectionProfile profile, string fingerprint)
    {
        lock (_sync) return _paths.TryGetValue(For(profile, fingerprint), out var paths) ? paths.ToArray() : [];
    }

    internal void Remove(ConnectionProfile profile, string fingerprint, string path)
    {
        lock (_sync)
        {
            var scope = For(profile, fingerprint);
            if (!_paths.TryGetValue(scope, out var paths)) return;
            paths.Remove(path);
            if (paths.Count == 0) _paths.Remove(scope);
        }
    }
}
public sealed record RemoteSystemInfo(string Hostname, string Uptime, double? CpuPercent,
    long? MemoryUsedBytes, long? MemoryTotalBytes, long? DiskUsedBytes, long? DiskTotalBytes,
    bool IsSupported, string Message)
{
    public string OperatingSystem { get; init; } = "";
    public string Kernel { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string CpuModel { get; init; } = "";
    public int? CpuCores { get; init; }
    public string LoadAverage { get; init; } = "";
    public double? NetworkReceiveBytesPerSecond { get; init; }
    public double? NetworkSendBytesPerSecond { get; init; }
    public long? SwapUsedBytes { get; init; }
    public long? SwapTotalBytes { get; init; }
}

/// <summary>
/// An independent SFTP workspace and an on-demand, read-only Linux monitor.
/// Mutations are explicit; directory deletion never recurses. Credentials stay in memory.
/// </summary>
public sealed class RemoteWorkspaceService : IAsyncDisposable
{
    private readonly ConnectionProfile _profile;
    private Credentials _credentials;
    private readonly HostKeyVerifier _hostKeys;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private TrustedSshConnection<SftpClient>? _sftp;
    private TrustedSshConnection<SshClient>? _monitor;
    private readonly RemoteSystemInfoParser _systemParser = new();
    private readonly RemoteUploadCleanupLedger _uploadCleanup;
    private string? _workspaceFingerprint;
    private int _disposed;

    public RemoteWorkspaceService(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirmHostKey, RemoteUploadCleanupLedger? uploadCleanup = null)
    {
        _profile = profile.Clone();
        _credentials = credentials;
        _hostKeys = new(_profile.Host, _profile.Port, knownHosts, confirmHostKey);
        _uploadCleanup = uploadCleanup ?? new();
    }

    public Task ConnectAsync(CancellationToken ct = default) => RunAsync(async token =>
    {
        if (_profile.Validate() is { } error) throw new ArgumentException(error);
        if (_sftp?.Client.IsConnected != true)
        {
            _sftp?.Dispose();
            _sftp = null;
            _sftp = await TrustedSshConnection<SftpClient>.ConnectAsync(_profile, _credentials, _hostKeys.VerifyAsync,
                info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(15) }, token,
                await _hostKeys.GetExpectedFingerprintAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        _workspaceFingerprint = await _hostKeys.GetExpectedFingerprintAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("The workspace host identity was not verified.");
        foreach (var path in _uploadCleanup.Snapshot(_profile, _workspaceFingerprint))
        {
            try
            {
                // Listing preserves the final component. DeleteFileAsync canonicalizes
                // it first and could follow a staging path replaced by a symlink.
                if (await FindFileAsync(_sftp.Client, path, token).ConfigureAwait(false) is { } file)
                    await file.DeleteAsync(token).ConfigureAwait(false);
            }
            catch (SftpPathNotFoundException) { }
            catch (SftpPermissionDeniedException) { continue; } // A server may still hold the cancelled upload open.
            _uploadCleanup.Remove(_profile, _workspaceFingerprint, path);
        }
    }, ct);

    public Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) =>
        RunAsync(token => Task.FromResult(Client.WorkingDirectory), ct);

    public Task<IReadOnlyList<RemoteFileEntry>> ListDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<RemoteFileEntry>>(async token =>
        {
            ValidatePath(path);
            var entries = new List<RemoteFileEntry>();
            await foreach (var file in Client.ListDirectoryAsync(path, token).ConfigureAwait(false))
            {
                if (file.Name is "." or "..") continue;
                var attributes = file.Attributes;
                var targetKind = RemoteLinkTargetKind.None;
                if (file.IsSymbolicLink)
                {
                    try
                    {
                        attributes = await Client.GetAttributesAsync(file.FullName, token).ConfigureAwait(false);
                        targetKind = attributes.IsDirectory ? RemoteLinkTargetKind.Directory : attributes.IsRegularFile
                            ? RemoteLinkTargetKind.File : RemoteLinkTargetKind.Unsupported;
                    }
                    catch (SftpPathNotFoundException) { targetKind = RemoteLinkTargetKind.Missing; }
                    catch (SftpPermissionDeniedException) { targetKind = RemoteLinkTargetKind.PermissionDenied; }
                }
                entries.Add(new(file.Name, file.FullName, attributes.IsDirectory, attributes.Size, file.LastWriteTime)
                {
                    IsSymbolicLink = file.IsSymbolicLink,
                    IsRegularFile = attributes.IsRegularFile,
                    LinkTargetKind = targetKind
                });
            }
            return entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }, ct);

    public Task UploadAsync(string localPath, string remotePath, CancellationToken ct = default) =>
        UploadAsync(localPath, remotePath, overwrite: false, ct);

    public Task UploadAsync(string localPath, string remotePath, bool overwrite, CancellationToken ct = default) => RunAsync(async token =>
    {
        ValidateMutationPath(remotePath);
        var client = Client;
        var connection = _sftp;
        var slash = remotePath.LastIndexOf('/');
        var directory = slash < 0 ? "." : slash == 0 ? "/" : remotePath[..slash];
        var parent = await client.GetAsync(directory, token).ConfigureAwait(false);
        // Resolve the parent separately so a legitimate directory link is usable,
        // while an alias in the final component can never authorize replacement.
        remotePath = parent.FullName.TrimEnd('/') + "/" + remotePath[(slash + 1)..];
        var temporary = RemoteTemporaryPath(remotePath);
        var fingerprint = _workspaceFingerprint ?? throw new InvalidOperationException("The workspace host identity was not verified.");
        var staged = false;
        try
        {
            var existing = await GetUploadTargetAsync(client, remotePath, token).ConfigureAwait(false);
            if (!overwrite && existing is not null)
                throw new IOException(CoreText.Get("The remote file already exists. Confirm replacement before uploading.", "远端文件已存在，请先确认替换后再上传。"));
            var originalAttributes = existing?.Attributes;
            if (originalAttributes is { IsRegularFile: false })
                throw new IOException(CoreText.Get("Only regular remote files can be replaced. Choose a different name.", "只能替换普通远端文件。请选择其他文件名。"));
            await using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // The server may create the staging file and lose the connection before
            // its acknowledgement arrives. Retain only this transfer's exact path.
            staged = true;
            if (originalAttributes is not null)
            {
                // Set the original mode on the empty, uniquely created staging file
                // before any private content is sent to it.
                using (await client.OpenAsync(temporary, FileMode.CreateNew, FileAccess.Write, token).ConfigureAwait(false)) { }
                await PreservePermissionsAsync(client, temporary, originalAttributes, token, staging: true).ConfigureAwait(false);
            }
            await client.UploadFileAsync(input, temporary, originalAttributes is not null, null, token).ConfigureAwait(false);
            if (originalAttributes is not null)
                await PreservePermissionsAsync(client, temporary, originalAttributes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var destination = await GetUploadTargetAsync(client, remotePath, token).ConfigureAwait(false);
            if (originalAttributes is null || destination is null)
            {
                // GetAsync cannot distinguish a dangling link from a missing file
                // on every server. MoveTo sends standard RENAME to the literal new
                // name: an existing dangling link or a concurrently created file wins.
                var source = await client.GetAsync(temporary, token).ConfigureAwait(false);
                if (source.IsSymbolicLink || source.FullName != temporary)
                    throw new IOException(CoreText.Get("The upload staging path changed.", "上传暂存路径已改变。"));
                await Task.Run(() => source.MoveTo(remotePath), token).ConfigureAwait(false);
            }
            else
            {
                if (!destination.IsRegularFile)
                    throw new IOException(CoreText.Get("Only regular remote files can be replaced.", "只能替换普通远端文件。"));
                try { await Task.Run(() => client.RenameFile(temporary, remotePath, isPosix: true), token).ConfigureAwait(false); }
                catch (SftpException ex) when (ex.StatusCode == StatusCode.OperationUnsupported)
                {
                    throw new IOException(CoreText.Get(
                        "This server cannot replace the remote file atomically. The original file was preserved; upload with a different name.",
                        "服务器无法原子替换远端文件。原文件已保留，请使用其他文件名上传。"), ex);
                }
            }
            staged = false;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // A cancelled upload can leave queued writes on its channel. A fresh
            // workspace connection removes only this operation's temporary path.
            _sftp = null;
            _ = FinishCancelledDownloadAsync(connection, null);
            throw new OperationCanceledException(token);
        }
        finally
        {
            if (staged && (token.IsCancellationRequested || !await TryRemoveStagingFileAsync(client, temporary).ConfigureAwait(false)))
                _uploadCleanup.Add(_profile, fingerprint, temporary);
        }
    }, ct);

    private static async Task<bool> TryRemoveStagingFileAsync(SftpClient client, string temporary)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!client.IsConnected) return false;
            if (await FindFileAsync(client, temporary, cleanup.Token).ConfigureAwait(false) is { } file)
                await file.DeleteAsync(cleanup.Token).ConfigureAwait(false);
            return true;
        }
        catch (SftpPathNotFoundException) { return true; }
        catch (Exception ex) when (ex is SshException or IOException or OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    private static async Task<ISftpFile?> GetUploadTargetAsync(SftpClient client, string absolutePath, CancellationToken token)
    {
        ISftpFile file;
        try { file = await client.GetAsync(absolutePath, token).ConfigureAwait(false); }
        catch (SftpPathNotFoundException) { return null; }
        if (file.IsSymbolicLink || file.FullName != absolutePath)
            throw new IOException(CoreText.Get("A symbolic link cannot be replaced by an upload. Choose a different name.", "上传不能替换符号链接。请选择其他文件名。"));
        return file;
    }

    public Task DownloadAsync(string remotePath, string localPath, CancellationToken ct = default) =>
        DownloadAsync(remotePath, localPath, overwrite: false, ct);

    public Task DownloadAsync(string remotePath, string localPath, bool overwrite, CancellationToken ct = default) => RunAsync(async token =>
    {
        ValidatePath(remotePath);
        var destination = Path.GetFullPath(localPath);
        if (!overwrite && File.Exists(destination))
            throw new IOException(CoreText.Get("The local file already exists. Confirm replacement before downloading.", "本地文件已存在，请先确认替换后再下载。"));
        var directory = Path.GetDirectoryName(destination)!;
        var temporary = Path.Combine(directory, TemporaryFileName(Path.GetFileName(destination)));
        var client = Client;
        var connection = _sftp;
        Task? transfer = null;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                transfer = client.DownloadFileAsync(remotePath, output, token);
                await transfer.WaitAsync(token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // SSH.NET's internal close request can wait for its operation timeout
            // after cancellation. Detach this independent connection, close the local
            // stream now, and observe bounded transport cleanup in the background.
            // The original destination is never opened or replaced on this path.
            _sftp = null;
            _ = FinishCancelledDownloadAsync(connection, transfer);
            throw new OperationCanceledException(token);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }, ct);

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => RunAsync(async token =>
    {
        ValidateMutationPath(path);
        await Client.CreateDirectoryAsync(path, token).ConfigureAwait(false);
    }, ct);

    public Task RenameAsync(string oldPath, string newPath, CancellationToken ct = default) => RunAsync(async token =>
    {
        ValidateMutationPath(oldPath);
        ValidateMutationPath(newPath);
        if (await FindFileAsync(Client, newPath, token).ConfigureAwait(false) is not null)
            throw new IOException(CoreText.Get("The destination already exists. Choose a different name.", "目标已存在，请选择其他名称。"));
        var source = await FindFileAsync(Client, oldPath, token).ConfigureAwait(false)
            ?? throw new SftpPathNotFoundException(oldPath);
        // ISftpFile.MoveTo sends the source listing path directly, preserving links.
        await Task.Run(() => source.MoveTo(newPath), token).ConfigureAwait(false);
    }, ct);

    public Task DeleteAsync(string path, bool isDirectory, CancellationToken ct = default) => RunAsync(async token =>
    {
        ValidateMutationPath(path);
        var file = await FindFileAsync(Client, path, token).ConfigureAwait(false)
            ?? throw new SftpPathNotFoundException(path);
        if (file.IsDirectory)
        {
            await foreach (var entry in Client.ListDirectoryAsync(path, token).ConfigureAwait(false))
                if (entry.Name is not ("." or ".."))
                    throw new IOException(CoreText.Get("The directory is not empty. Recursive deletion is not supported.", "目录不为空，不支持递归删除。"));
        }
        // The listing's lstat type distinguishes a directory link from a directory.
        // DeleteAsync sends REMOVE for a link without canonicalizing its final name.
        await file.DeleteAsync(token).ConfigureAwait(false);
    }, ct);

    private static async Task<ISftpFile?> FindFileAsync(SftpClient client, string path, CancellationToken token)
    {
        ValidateMutationPath(path);
        var slash = path.LastIndexOf('/');
        var parent = slash < 0 ? "." : slash == 0 ? "/" : path[..slash];
        var name = path[(slash + 1)..];
        await foreach (var file in client.ListDirectoryAsync(parent, token).ConfigureAwait(false))
            if (file.Name == name) return file;
        return null;
    }

    public Task<RemoteSystemInfo> GetSystemInfoAsync(CancellationToken ct = default) => RunAsync(async token =>
    {
        if (_profile.Validate() is { } error) throw new ArgumentException(error);
        if (_monitor?.Client.IsConnected != true)
        {
            _monitor?.Dispose();
            _monitor = null;
            _systemParser.Reset();
            _monitor = await TrustedSshConnection<SshClient>.ConnectAsync(_profile, _credentials, _hostKeys.VerifyAsync,
                info => new SshClient(info), token,
                await _hostKeys.GetExpectedFingerprintAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        using var command = _monitor.Client.CreateCommand(MonitorCommand.Replace("\r\n", "\n", StringComparison.Ordinal));
        command.CommandTimeout = TimeSpan.FromSeconds(10);
        try { await command.ExecuteAsync(token).ConfigureAwait(false); }
        catch { _systemParser.Reset(); throw; }
        if (command.ExitStatus != 0) { _systemParser.Reset(); return RemoteSystemInfoParser.Unavailable(); }
        return _systemParser.Parse(command.Result);
    }, ct);

    internal const string MonitorCommand = """
if [ -r /proc/stat ] && [ -r /proc/meminfo ] && [ -r /proc/uptime ]; then
  export LC_ALL=C
  printf 'host='; hostname 2>/dev/null
  if [ -r /etc/os-release ]; then
    awk -F= '$1=="PRETTY_NAME" {v=substr($0,index($0,"=")+1); if(v ~ /^".*"$/ || v ~ /^\047.*\047$/) v=substr(v,2,length(v)-2); print "os=" v; exit}' /etc/os-release
  fi
  printf 'kernel=%s\n' "$(uname -r 2>/dev/null)"
  printf 'arch=%s\n' "$(uname -m 2>/dev/null)"
  if [ -r /proc/cpuinfo ]; then
    awk -F: '/^(model name|Hardware|Processor)[ \t]*:/ {v=substr($0,index($0,":")+1); sub(/^[ \t]+/,"",v); print "cpumodel=" v; exit}' /proc/cpuinfo
  fi
  printf 'cores=%s\n' "$(nproc 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null)"
  if [ -r /proc/loadavg ]; then awk '{print "load=" $1 " " $2 " " $3}' /proc/loadavg; fi
  awk '{print "uptime=" $1}' /proc/uptime
  awk '/^cpu / {sub(/^cpu +/, ""); print "cpu=" $0; exit}' /proc/stat
  awk '/^MemTotal:/ {print "memtotal=" $2} /^MemAvailable:/ {print "memavailable=" $2} /^SwapTotal:/ {print "swaptotal=" $2} /^SwapFree:/ {print "swapfree=" $2}' /proc/meminfo
  df -Pk / 2>/dev/null | awk 'NR==2 {print "disk=" $2 " " $3}'
  if [ -r /proc/net/dev ]; then
    awk 'NR>2 {split($0,a,":"); iface=a[1]; gsub(/^[ \t]+|[ \t]+$/,"",iface); if(iface!="lo") {v=a[2]; gsub(/^[ \t]+|[ \t]+$/,"",v); split(v,n,/[ \t]+/); rx+=n[1]; tx+=n[9]}} END {printf "network=%.0f %.0f\n",rx,tx}' /proc/net/dev
  fi
else
  printf 'unsupported=1\n'
fi
""";

    private SftpClient Client => _sftp?.Client is { IsConnected: true } client ? client
        : throw new InvalidOperationException(CoreText.Get("Connect the remote workspace first.", "请先连接远端工作区。"));

    private Task RunAsync(Func<CancellationToken, Task> action, CancellationToken ct) =>
        RunAsync(async token => { await action(token).ConfigureAwait(false); return true; }, ct);

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            // Key parsing and SSH.NET's synchronous request setup must not block WinUI.
            return await Task.Run(() => action(linked.Token), linked.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                try { _monitor?.Dispose(); }
                finally { _sftp?.Dispose(); }
            }).ConfigureAwait(false);
            _credentials = new("", "");
            _monitor = null;
            _sftp = null;
        }
        finally { _gate.Release(); }
    }

    private static string RemoteTemporaryPath(string path)
    {
        var slash = path.LastIndexOf('/');
        var parent = slash >= 0 ? path[..(slash + 1)] : "";
        var name = path[(slash + 1)..];
        if (string.IsNullOrEmpty(name) || name is "." or "..")
            throw new ArgumentException(CoreText.Get("Enter a remote file path.", "请输入远端文件路径。"));
        return parent + TemporaryFileName(name);
    }

    // Keep the destination recognizable without exceeding the server's common
    // 255-byte component limit, including when its name contains multibyte text.
    private static string TemporaryFileName(string name) =>
        $".{string.Concat(name.EnumerateRunes().Take(24))}.{Guid.NewGuid():N}.partial";

    private static async Task PreservePermissionsAsync(SftpClient client, string path,
        SftpFileAttributes original, CancellationToken token, bool staging = false)
    {
        var attributes = await client.GetAttributesAsync(path, token).ConfigureAwait(false);
        attributes.OwnerCanRead = original.OwnerCanRead;
        // Reopening the staging file needs owner-write even when the destination
        // is read-only. Restore the exact mode before publishing the replacement.
        attributes.OwnerCanWrite = staging || original.OwnerCanWrite;
        attributes.OwnerCanExecute = original.OwnerCanExecute;
        attributes.GroupCanRead = original.GroupCanRead;
        attributes.GroupCanWrite = original.GroupCanWrite;
        attributes.GroupCanExecute = original.GroupCanExecute;
        attributes.OthersCanRead = original.OthersCanRead;
        attributes.OthersCanWrite = original.OthersCanWrite;
        attributes.OthersCanExecute = original.OthersCanExecute;
        attributes.IsUIDBitSet = original.IsUIDBitSet;
        attributes.IsGroupIDBitSet = original.IsGroupIDBitSet;
        attributes.IsStickyBitSet = original.IsStickyBitSet;
        token.ThrowIfCancellationRequested();
        client.SetAttributes(path, attributes);
    }

    private static async Task FinishCancelledDownloadAsync(TrustedSshConnection<SftpClient>? connection, Task? transfer)
    {
        try { await Task.Run(() => connection?.Dispose()).ConfigureAwait(false); }
        catch (Exception) { /* Cleanup must not surface after its owner has cancelled. */ }
        if (transfer is not null)
        {
            try { await transfer.ConfigureAwait(false); }
            catch (Exception) { /* Observe the abandoned transfer; it owns no destination file. */ }
        }
    }

    private static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            throw new ArgumentException(CoreText.Get("Enter a valid remote path.", "请输入有效的远端路径。"));
    }

    private static void ValidateMutationPath(string path)
    {
        ValidatePath(path);
        var name = path.TrimEnd('/').Split('/').Last();
        if (string.IsNullOrEmpty(name) || name is "." or "..")
            throw new ArgumentException(CoreText.Get("This operation requires a specific file or directory name.", "此操作需要指定具体的文件或目录名称。"));
    }
}

internal sealed class RemoteSystemInfoParser
{
    private ulong[]? _previousCpu;
    private decimal? _previousUptime;
    private (ulong Receive, ulong Send)? _previousNetwork;

    internal void Reset()
    {
        _previousCpu = null;
        _previousUptime = null;
        _previousNetwork = null;
    }

    internal RemoteSystemInfo Parse(string result)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in result.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator > 0) values[line[..separator]] = line[(separator + 1)..].Trim();
        }
        var counters = UnsignedCounters(values.GetValueOrDefault("cpu"), 4, 8);
        var memoryTotal = Kilobytes(values.GetValueOrDefault("memtotal"));
        if (values.ContainsKey("unsupported") || counters is null || memoryTotal is null || memoryTotal == 0)
        {
            Reset();
            return Unavailable();
        }
        var seconds = decimal.TryParse(values.GetValueOrDefault("uptime"), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var parsedSeconds) && parsedSeconds >= 0 &&
            parsedSeconds < (decimal)TimeSpan.MaxValue.TotalSeconds ? parsedSeconds : (decimal?)null;
        var clockAdvanced = seconds is { } current && _previousUptime is { } previous && current > previous;
        var clockReversed = seconds is { } now && _previousUptime is { } before && now < before;
        var cpuCountersReversed = _previousCpu is { } oldCpu && (oldCpu.Length != counters.Length ||
            counters.Where((value, index) => index < oldCpu.Length && value < oldCpu[index]).Any());
        if (clockReversed || cpuCountersReversed)
        {
            Reset();
            clockAdvanced = false;
        }
        double? percent = null;
        if (_previousCpu is { } previousCpu && previousCpu.Length == counters.Length && clockAdvanced)
        {
            var totalDelta = counters.Select((value, index) => (decimal)value - previousCpu[index]).Sum();
            var idleDelta = (decimal)counters[3] - previousCpu[3] +
                (counters.Length > 4 ? (decimal)counters[4] - previousCpu[4] : 0);
            if (totalDelta > 0) percent = Math.Clamp((double)(100 * (1 - idleDelta / totalDelta)), 0, 100);
        }
        var network = UnsignedCounters(values.GetValueOrDefault("network"), 2, 2);
        double? receiveRate = null, sendRate = null;
        if (network is { Length: 2 } && _previousNetwork is { } previousNetwork && clockAdvanced &&
            network[0] >= previousNetwork.Receive && network[1] >= previousNetwork.Send)
        {
            var elapsed = seconds!.Value - _previousUptime!.Value;
            receiveRate = (double)(((decimal)network[0] - previousNetwork.Receive) / elapsed);
            sendRate = (double)(((decimal)network[1] - previousNetwork.Send) / elapsed);
        }
        _previousCpu = counters;
        _previousUptime = seconds;
        _previousNetwork = network is { Length: 2 } && seconds is not null ? (network[0], network[1]) : null;
        var memoryAvailable = Kilobytes(values.GetValueOrDefault("memavailable"));
        long? memoryUsed = memoryAvailable is null || memoryAvailable > memoryTotal ? null : memoryTotal - memoryAvailable;
        var swapTotal = Kilobytes(values.GetValueOrDefault("swaptotal"));
        var swapFree = Kilobytes(values.GetValueOrDefault("swapfree"));
        // A zero total with zero free is valid: Linux has no configured swap.
        // Incomplete or inconsistent counters must not masquerade as that state.
        if (swapTotal is null || swapFree is null || swapFree > swapTotal) swapTotal = swapFree = null;
        long? swapUsed = swapTotal - swapFree;
        var disk = (values.GetValueOrDefault("disk") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var diskTotal = disk.Length == 2 ? Kilobytes(disk[0]) : null;
        var diskUsed = disk.Length == 2 ? Kilobytes(disk[1]) : null;
        if (diskTotal is null || diskUsed > diskTotal) diskUsed = null;
        var uptime = "—";
        if (seconds is not null)
        {
            var duration = TimeSpan.FromSeconds((double)seconds.Value);
            uptime = CoreText.Get($"{duration.Days}d {duration.Hours}h {duration.Minutes}m", $"{duration.Days} 天 {duration.Hours} 时 {duration.Minutes} 分");
        }
        var cores = int.TryParse(values.GetValueOrDefault("cores"), NumberStyles.None, CultureInfo.InvariantCulture, out var coreCount)
            && coreCount is > 0 and <= 1048576 ? coreCount : (int?)null;
        var loadFields = (values.GetValueOrDefault("load") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var load = loadFields.Length == 3 && loadFields.All(v => double.TryParse(v, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0)
            ? string.Join("  ", loadFields) : "";
        return new(values.GetValueOrDefault("host", "—"), uptime, percent, memoryUsed, memoryTotal,
            diskUsed, diskTotal, true,
            percent is null ? CoreText.Get("CPU and network rates need two consecutive samples.", "CPU 和网络速率需要连续采样两次。") : "")
        {
            OperatingSystem = values.GetValueOrDefault("os", ""),
            Kernel = values.GetValueOrDefault("kernel", ""),
            Architecture = values.GetValueOrDefault("arch", ""),
            CpuModel = values.GetValueOrDefault("cpumodel", ""),
            CpuCores = cores,
            LoadAverage = load,
            NetworkReceiveBytesPerSecond = receiveRate,
            NetworkSendBytesPerSecond = sendRate,
            SwapUsedBytes = swapUsed,
            SwapTotalBytes = swapTotal
        };
    }

    private static ulong[]? UnsignedCounters(string? value, int minimum, int maximum)
    {
        if (value is null) return null;
        var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < minimum || (minimum == maximum && fields.Length != maximum)) return null;
        var counters = new ulong[Math.Min(fields.Length, maximum)];
        for (var index = 0; index < counters.Length; index++)
            if (!ulong.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out counters[index])) return null;
        return counters;
    }

    private static long? Kilobytes(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed >= 0 && parsed <= long.MaxValue / 1024 ? parsed * 1024 : null;

    internal static RemoteSystemInfo Unavailable() => new("—", "—", null, null, null, null, null, false,
        CoreText.Get("System monitoring requires a Linux host with readable /proc data.", "系统监控需要能够读取 /proc 的 Linux 主机。"));
}
