using System.Security.Cryptography;
using System.Text;
using TerminalSsh.Core;

internal static class RemoteWorkspaceChecks
{
    internal static async Task RunAsync(ConnectionProfile profile, Credentials credentials,
        KnownHostsStore store, KnownHostsStore mismatchStore, string runDirectory, string fixtureRoot,
        Action<string> pass)
    {
        Task<HostKeyDecision> UnexpectedPrompt(HostKeyChallenge _) => throw new Exception("Persisted trust unexpectedly prompted for workspace service.");
        await using (var workspace = new RemoteWorkspaceService(profile, credentials, store, UnexpectedPrompt))
        {
            await workspace.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var home = await workspace.GetHomeDirectoryAsync();
            Check(home == "/", "SFTP fixture root is reported as home");
            var entries = await workspace.ListDirectoryAsync(home);
            Check(entries.Any(e => e.Name == "welcome.txt" && !e.IsDirectory), "SFTP file metadata");
            Check(entries.All(e => e.Name is not "." and not ".."), "SFTP navigation excludes pseudoentries");
            pass("SFTP connects with persisted trust and lists home-directory metadata");

            const string remoteDirectory = "/集成测试";
            await workspace.CreateDirectoryAsync(remoteDirectory);
            entries = await workspace.ListDirectoryAsync("/");
            Check(entries.Any(e => e.Name == "集成测试" && e.IsDirectory), "SFTP Unicode mkdir");
            pass("SFTP creates and lists a Unicode directory");

            var localSource = Path.Combine(runDirectory, "upload-源.bin");
            var content = new byte[131113];
            RandomNumberGenerator.Fill(content);
            Encoding.UTF8.GetBytes("你好 — SFTP binary roundtrip\n").CopyTo(content, 0);
            await File.WriteAllBytesAsync(localSource, content);
            const string remoteFile = remoteDirectory + "/数据.bin";
            await workspace.UploadAsync(localSource, remoteFile);
            var localDownloaded = Path.Combine(runDirectory, "download-结果.bin");
            await workspace.DownloadAsync(remoteFile, localDownloaded);
            Check(SameHash(content, await File.ReadAllBytesAsync(localDownloaded)), "downloaded bytes exactly match upload");
            Check(SameHash(content, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, "集成测试", "数据.bin"))), "actual server-side uploaded file");
            entries = await workspace.ListDirectoryAsync(remoteDirectory);
            Check(entries.Any(e => e.Name == "数据.bin" && e.Size == content.Length), "SFTP uploaded file size metadata");
            pass("SFTP upload/download preserve binary bytes and Unicode paths");

            var replacement = Encoding.UTF8.GetBytes("replacement payload — 替换\n");
            await File.WriteAllBytesAsync(localSource, replacement);
            await MustFail(() => workspace.UploadAsync(localSource, remoteFile), "upload without overwrite confirmation");
            Check(SameHash(content, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, "集成测试", "数据.bin"))), "default upload preserves existing remote target");
            pass("SFTP upload refuses an existing destination unless replacement is explicit");
            await workspace.UploadAsync(localSource, remoteFile, overwrite: true);
            await MustFail(() => workspace.DownloadAsync(remoteFile, localDownloaded), "download without overwrite confirmation");
            Check(SameHash(content, await File.ReadAllBytesAsync(localDownloaded)), "default download preserves existing local target");
            pass("SFTP download refuses an existing local destination unless replacement is explicit");
            await workspace.DownloadAsync(remoteFile, localDownloaded, overwrite: true);
            Check(SameHash(replacement, await File.ReadAllBytesAsync(localDownloaded)), "atomic overwrite yields replacement bytes");
            Check((await workspace.ListDirectoryAsync(remoteDirectory)).Count == 1, "successful transfer leaves no temporary remote files");
            pass("SFTP safely replaces existing upload/download targets without temporary-file residue");

            const string renamed = remoteDirectory + "/已重命名.bin";
            await workspace.RenameAsync(remoteFile, renamed);
            entries = await workspace.ListDirectoryAsync(remoteDirectory);
            Check(entries.Count == 1 && entries[0].Name == "已重命名.bin", "SFTP rename");
            await workspace.DeleteAsync(renamed, false);
            Check((await workspace.ListDirectoryAsync(remoteDirectory)).Count == 0, "SFTP file deletion");
            await workspace.DeleteAsync(remoteDirectory, true);
            Check((await workspace.ListDirectoryAsync("/")).All(e => e.Name != "集成测试"), "SFTP empty directory deletion");
            pass("SFTP renames/deletes a file and removes its empty directory");

            var raceSource = Path.Combine(runDirectory, "race-upload.bin");
            await File.WriteAllBytesAsync(raceSource, new byte[256 * 1024]);
            const string raceRemote = "/slow-upload-race.bin";
            var racingUpload = workspace.UploadAsync(raceSource, raceRemote);
            var raceWatch = System.Diagnostics.Stopwatch.StartNew();
            while (!Directory.EnumerateFiles(fixtureRoot, ".slow-upload-race.bin.*.partial").Any())
            {
                if (raceWatch.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("SFTP race fixture did not receive upload.");
                await Task.Delay(10);
            }
            var concurrentContent = Encoding.UTF8.GetBytes("another actor created this target while upload was in flight");
            await File.WriteAllBytesAsync(Path.Combine(fixtureRoot, "slow-upload-race.bin"), concurrentContent);
            await MustFail(() => racingUpload, "destination appears during upload");
            Check(SameHash(concurrentContent, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, "slow-upload-race.bin"))), "upload race preserves concurrent target");
            Check(!Directory.EnumerateFiles(fixtureRoot, ".slow-upload-race.bin.*.partial").Any(), "failed upload race removes remote partial");
            pass("SFTP upload preserves a destination created by another actor during transfer");

            var cancelledTarget = Path.Combine(runDirectory, "cancelled-download.bin");
            var preserved = Encoding.UTF8.GetBytes("existing local target must survive cancellation");
            await File.WriteAllBytesAsync(cancelledTarget, preserved);
            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
                await MustCancel(() => workspace.DownloadAsync("/slow.bin", cancelledTarget, overwrite: true, cts.Token), "in-flight SFTP download");
            Check(SameHash(preserved, await File.ReadAllBytesAsync(cancelledTarget)), "cancelled download preserves existing target");
            Check(!Directory.EnumerateFiles(runDirectory, "*.partial").Any(), "cancelled download removes partial file");
            pass("Cancellation interrupts a live SFTP download and preserves the existing local file");
            await workspace.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));

            var smallUpload = Path.Combine(runDirectory, "small-upload.bin");
            var uploadOriginal = Encoding.UTF8.GetBytes("existing remote target must survive cancellation");
            await File.WriteAllBytesAsync(smallUpload, uploadOriginal);
            await workspace.UploadAsync(smallUpload, "/slow-upload.bin");
            var largeUpload = Path.Combine(runDirectory, "large-upload.bin");
            await File.WriteAllBytesAsync(largeUpload, new byte[4 * 1024 * 1024]);
            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
                await MustCancel(() => workspace.UploadAsync(largeUpload, "/slow-upload.bin", overwrite: true, cts.Token), "in-flight SFTP upload");
            Check(SameHash(uploadOriginal, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, "slow-upload.bin"))), "cancelled upload preserves existing remote file");
            await workspace.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check((await workspace.ListDirectoryAsync("/")).Any(e => e.Name == "welcome.txt"), "workspace remains usable while old server handle drains");
            var cleanupWatch = System.Diagnostics.Stopwatch.StartNew();
            while ((await workspace.ListDirectoryAsync("/")).Any(e => e.Name.EndsWith(".partial", StringComparison.Ordinal)))
            {
                if (cleanupWatch.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Cancelled upload partial did not clear after server handle drained.");
                await Task.Delay(250);
                await workspace.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            pass("Cancellation interrupts a live SFTP upload and preserves the existing remote file");

            var first = await workspace.GetSystemInfoAsync();
            var second = await workspace.GetSystemInfoAsync();
            Check(first.IsSupported && first.CpuPercent is null, "CPU first sample lacks a delta");
            Check(second.IsSupported && second.Hostname == "test-host", "SSH exec metrics hostname");
            Check(second.CpuPercent is { } cpu && Math.Abs(cpu - 15) < 0.001, "CPU delta percentage");
            Check(second.MemoryTotalBytes == 1073741824 && second.MemoryUsedBytes == 536870912, "memory KiB conversion");
            Check(first.SwapTotalBytes == 2147483648 && first.SwapUsedBytes == 536870912 &&
                second.SwapTotalBytes == 2147483648 && second.SwapUsedBytes == 536870912, "swap capacity and usage from meminfo KiB counters");
            Check(second.DiskTotalBytes == 2147483648 && second.DiskUsedBytes == 1073741824, "disk KiB conversion");
            Check(second.OperatingSystem == "Ubuntu 24.04.3 LTS" && second.Kernel == "6.8.0-79-generic" &&
                second.Architecture == "x86_64" && second.CpuModel == "AMD EPYC 7B13" && second.CpuCores == 8, "server OS and CPU identity");
            Check(second.LoadAverage == "0.10  0.20  0.30", "server load averages");
            Check(first.NetworkReceiveBytesPerSecond is null && first.NetworkSendBytesPerSecond is null, "network first sample lacks rates");
            Check(second.NetworkReceiveBytesPerSecond == 2048 && second.NetworkSendBytesPerSecond == 1024, "network rates use remote elapsed time");
            pass("SSH exec deterministic Linux metrics parse CPU deltas, memory, and disk sizes");
            pass("SSH exec reports OS, kernel, architecture, CPU identity, load, and network rates");
            pass("SSH exec reports Linux swap capacity and usage independently from RAM");
        }

        var monitorOnlyProfile = profile.Clone();
        monitorOnlyProfile.Username = "smoke-monitor-only";
        await using (var monitor = new RemoteWorkspaceService(monitorOnlyProfile, credentials, store, UnexpectedPrompt))
        {
            var first = await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var second = await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(first.IsSupported && first.CpuPercent is null && first.NetworkReceiveBytesPerSecond is null, "independent monitor first sample");
            Check(second.CpuPercent == 15 && second.NetworkReceiveBytesPerSecond == 2048, "independent monitor consecutive samples");
            await MustFail(() => monitor.ConnectAsync(), "SFTP-disabled monitor account");
            Check((await monitor.GetSystemInfoAsync()).IsSupported, "SSH monitor continues when independent SFTP fails");
            pass("Server monitor connects directly and remains usable for accounts without SFTP");
        }

        await using (var monitor = new RemoteWorkspaceService(profile, credentials, mismatchStore, UnexpectedPrompt))
        {
            Exception? failure = null;
            try { await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception ex) { failure = ex; }
            Check(ContainsHostKeyFailure(failure), "independent monitor rejects a changed host key");
            pass("Independent SSH monitor blocks a changed host key before running diagnostics");
        }

        var reconnectMonitorProfile = profile.Clone();
        reconnectMonitorProfile.Username = "smoke-monitor-reset";
        await using (var monitor = new RemoteWorkspaceService(reconnectMonitorProfile, credentials, store, UnexpectedPrompt))
        {
            await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var beforeDrop = await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(beforeDrop.CpuPercent is not null && beforeDrop.NetworkReceiveBytesPerSecond is not null, "monitor baseline exists before reset");
            await Task.Delay(300); // Fixture aborts this SSH transport after its second sample.
            var afterDrop = await monitor.GetSystemInfoAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(afterDrop.IsSupported && afterDrop.CpuPercent is null && afterDrop.NetworkReceiveBytesPerSecond is null,
                "monitor reconnect resets both CPU and network baselines");
            pass("Monitor reconnect resets sample baselines after a forced SSH transport loss");
        }

        await using (var workspace = new RemoteWorkspaceService(profile, credentials, mismatchStore, UnexpectedPrompt))
        {
            Exception? failure = null;
            try { await workspace.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception ex) { failure = ex; }
            Check(ContainsHostKeyFailure(failure), "SFTP workspace rejects a changed host key");
            pass("SFTP workspace blocks a changed host key before file operations");
        }
    }

    private static bool SameHash(byte[] expected, byte[] actual) => SHA256.HashData(expected).SequenceEqual(SHA256.HashData(actual));
    private static bool ContainsHostKeyFailure(Exception? exception) => exception is HostKeyRejectedException || exception?.InnerException is { } inner && ContainsHostKeyFailure(inner);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL " + message); }
    private static async Task MustCancel(Func<Task> action, string name)
    {
        try { await action().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("FAIL expected cancellation: " + name);
    }
    private static async Task MustFail(Func<Task> action, string name)
    {
        try { await action().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception ex) when (ex is not TimeoutException and not OperationCanceledException) { return; }
        throw new Exception("FAIL expected failure: " + name);
    }
}
