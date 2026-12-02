using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Sftp;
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

            await VerifySymbolicLinksAsync(workspace, localSource, runDirectory, fixtureRoot, pass);
            await VerifyLargeDirectoryUploadAsync(workspace, localSource, fixtureRoot, pass);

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

            var longName = new string('n', 236) + ".bin";
            var longRemote = "/" + longName;
            await workspace.UploadAsync(localSource, longRemote);
            var longDownloadDirectory = Path.Combine(runDirectory, "long-download");
            Directory.CreateDirectory(longDownloadDirectory);
            var longDownloaded = Path.Combine(longDownloadDirectory, longName);
            await workspace.DownloadAsync(longRemote, longDownloaded);
            Check(SameHash(replacement, await File.ReadAllBytesAsync(longDownloaded)), "long filename roundtrip bytes");
            await workspace.DeleteAsync(longRemote, false);
            Check(!Directory.EnumerateFiles(longDownloadDirectory, "*.partial").Any(), "long download leaves no temporary file");
            pass("SFTP upload/download support valid 240-character filenames without overlong temporary names");

            var expectedFingerprint = await store.GetFingerprintAsync(profile.Host, profile.Port);
            using (var metadata = new SftpClient(profile.Host, profile.Port, profile.Username, credentials.Password))
            {
                metadata.HostKeyReceived += (_, args) => args.CanTrust = expectedFingerprint ==
                    "SHA256:" + Convert.ToBase64String(SHA256.HashData(args.HostKey)).TrimEnd('=');
                await metadata.ConnectAsync(CancellationToken.None);
                foreach (short mode in new short[] { 600, 755, 400, 444, 0 })
                {
                    var modePath = $"/preserve-mode-{mode}.bin";
                    await workspace.UploadAsync(localSource, modePath);
                    metadata.ChangePermissions(modePath, mode);
                    Check(PermissionMode(await metadata.GetAttributesAsync(modePath, CancellationToken.None)) == mode, "fixture reports original POSIX mode");
                    await workspace.UploadAsync(localSource, modePath, overwrite: true);
                    Check(PermissionMode(await metadata.GetAttributesAsync(modePath, CancellationToken.None)) == mode, $"replacement preserves mode {mode}");
                    await workspace.DeleteAsync(modePath, false);
                }
                const string deniedPath = "/deny-mode-change.bin";
                await workspace.UploadAsync(localSource, deniedPath);
                metadata.ChangePermissions(deniedPath, 600);
                await File.WriteAllBytesAsync(localSource, Encoding.UTF8.GetBytes("replacement must not be published"));
                await MustFail(() => workspace.UploadAsync(localSource, deniedPath, overwrite: true), "denied permission preservation");
                Check(SameHash(replacement, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, "deny-mode-change.bin"))), "failed chmod preserves original file bytes");
                Check(PermissionMode(await metadata.GetAttributesAsync(deniedPath, CancellationToken.None)) == 600, "failed chmod preserves original mode");
                Check(!(await workspace.ListDirectoryAsync("/")).Any(e => e.Name.EndsWith(".partial", StringComparison.Ordinal)), "failed chmod removes staging file");
                await File.WriteAllBytesAsync(localSource, replacement);
                await workspace.DeleteAsync(deniedPath, false);
            }
            pass("SFTP atomic replacement preserves private, executable and read-only modes; denied chmod preserves the original");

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

        await VerifyReplacementCleanupAsync(profile, credentials, store, UnexpectedPrompt, runDirectory, fixtureRoot, pass);
        await VerifyDisconnectedUploadCleanupAsync(profile, credentials, store, UnexpectedPrompt, runDirectory, fixtureRoot, pass);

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

    private static async Task VerifySymbolicLinksAsync(RemoteWorkspaceService workspace, string localSource,
        string runDirectory, string fixtureRoot, Action<string> pass)
    {
        var entries = await workspace.ListDirectoryAsync("/");
        var directory = entries.Single(e => e.Name == "link-dir");
        var file = entries.Single(e => e.Name == "link-file");
        var broken = entries.Single(e => e.Name == "link-broken");
        var denied = entries.Single(e => e.Name == "link-denied");
        Check(directory.IsSymbolicLink && directory.IsDirectory && !directory.CanDownload &&
            directory.LinkTargetKind == RemoteLinkTargetKind.Directory, "directory link resolves its navigation type");
        Check(file.IsSymbolicLink && !file.IsDirectory && file.CanDownload &&
            file.LinkTargetKind == RemoteLinkTargetKind.File, "file link resolves its download type");
        Check(broken.IsSymbolicLink && !broken.IsDirectory && !broken.CanDownload &&
            broken.LinkTargetKind == RemoteLinkTargetKind.Missing, "broken link stays visible without a fake file type");
        Check(denied.IsSymbolicLink && !denied.CanDownload && denied.LinkTargetKind == RemoteLinkTargetKind.PermissionDenied,
            "permission denied link is distinct from a missing target");
        Check((await workspace.ListDirectoryAsync(directory.FullPath)).Any(e => e.Name == "payload.txt"),
            "directory link navigation lists the real target");
        await workspace.UploadAsync(localSource, directory.FullPath + "/via-parent.bin");
        Check(File.Exists(Path.Combine(fixtureRoot, "link-target", "via-parent.bin")), "uploads via a directory link use its canonical parent");
        var downloaded = Path.Combine(runDirectory, "link-download.txt");
        await workspace.DownloadAsync(file.FullPath, downloaded);
        var target = Path.Combine(fixtureRoot, "link-target", "payload.txt");
        var original = await File.ReadAllBytesAsync(target);
        Check(SameHash(original, await File.ReadAllBytesAsync(downloaded)), "file link download follows target bytes");
        foreach (var link in new[] { directory, file, broken, denied })
            await MustFail(() => workspace.UploadAsync(localSource, link.FullPath, overwrite: true), "upload over symbolic link " + link.Name);
        Check(!File.Exists(Path.Combine(fixtureRoot, "missing-link-target")), "upload over a dangling link never creates its absent target");
        Check(SameHash(original, await File.ReadAllBytesAsync(target)), "refused link replacement preserves target bytes");
        Check((await workspace.ListDirectoryAsync("/")).Count(e => e.IsSymbolicLink) == 4, "refused uploads preserve every link");
        await workspace.RenameAsync(file.FullPath, "/renamed-file-link");
        Check((await workspace.ListDirectoryAsync("/")).Any(e => e.Name == "renamed-file-link" && e.IsSymbolicLink && e.CanDownload),
            "rename changes the link name instead of the target");
        await workspace.DeleteAsync(directory.FullPath, true);
        await workspace.DeleteAsync("/renamed-file-link", false);
        await workspace.DeleteAsync(broken.FullPath, false);
        await workspace.DeleteAsync(denied.FullPath, false);
        Check(!(await workspace.ListDirectoryAsync("/")).Any(e => e.IsSymbolicLink), "link deletion removes link entries");
        Check(Directory.Exists(Path.Combine(fixtureRoot, "link-target")) && SameHash(original, await File.ReadAllBytesAsync(target)),
            "directory/file link deletion keeps nonempty target and bytes");
        pass("SFTP resolves directory/file links, distinguishes broken/denied targets and refuses upload replacement");
        pass("SFTP renames and unlinks symbolic links without deleting or renaming their targets");
    }

    private static async Task VerifyLargeDirectoryUploadAsync(RemoteWorkspaceService workspace, string source,
        string fixtureRoot, Action<string> pass)
    {
        var bulk = Directory.CreateDirectory(Path.Combine(fixtureRoot, "bulk-upload")).FullName;
        for (var i = 0; i < 512; i++)
            File.WriteAllText(Path.Combine(bulk, $"existing-{i:D4}"), "");
        var scans = Path.Combine(Path.GetDirectoryName(fixtureRoot)!, "bulk-upload-scans.txt");
        await workspace.UploadAsync(source, "/bulk-upload/new.bin");
        await workspace.UploadAsync(source, "/bulk-upload/new.bin", overwrite: true);
        Check(!File.Exists(scans), "upload checks and publication do not scan the parent directory");
        var listing = await workspace.ListDirectoryAsync("/bulk-upload");
        Check(listing.Count == 513 && File.ReadAllLines(scans).Length == 1, "one directory refresh lists all uploaded files");
        pass("SFTP new and replacement uploads in a 512-entry directory need zero directory scans before the single refresh");
    }

    private static async Task VerifyDisconnectedUploadCleanupAsync(ConnectionProfile profile, Credentials credentials,
        KnownHostsStore store, Func<HostKeyChallenge, Task<HostKeyDecision>> confirm, string runDirectory,
        string fixtureRoot, Action<string> pass)
    {
        var original = "existing remote file"u8.ToArray();
        var destination = Path.Combine(fixtureRoot, "drop-upload.bin");
        await File.WriteAllBytesAsync(destination, original);
        var source = Path.Combine(runDirectory, "drop-source.bin");
        await File.WriteAllBytesAsync(source, new byte[1024 * 1024]);
        var ledger = new RemoteUploadCleanupLedger();
        await using (var prior = new RemoteWorkspaceService(profile, credentials, store, confirm, ledger))
        {
            await prior.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await MustFail(() => prior.UploadAsync(source, "/drop-upload.bin", overwrite: true), "connection dropped during upload");
        }
        var staging = Directory.GetFiles(fixtureRoot, ".drop-upload.bin.*.partial").Single();
        var unrelated = Path.Combine(fixtureRoot, ".drop-upload.bin.unrelated.partial");
        await File.WriteAllTextAsync(unrelated, "keep");
        await using var next = new RemoteWorkspaceService(profile, credentials, store, confirm, ledger);
        await next.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(!File.Exists(staging) && File.Exists(unrelated) && SameHash(original, await File.ReadAllBytesAsync(destination)),
            "reconnect after transport loss cleans only the failed upload's staging file");
        pass("Unrequested SSH transport loss during upload is recovered on the next authenticated workspace connection");
    }

    private static async Task VerifyReplacementCleanupAsync(ConnectionProfile profile, Credentials credentials,
        KnownHostsStore store, Func<HostKeyChallenge, Task<HostKeyDecision>> confirm, string runDirectory,
        string fixtureRoot, Action<string> pass)
    {
        var ledger = new RemoteUploadCleanupLedger();
        var localSource = Path.Combine(runDirectory, "cleanup-original.bin");
        var original = Encoding.UTF8.GetBytes("Original survives replacement workspace cleanup");
        await File.WriteAllBytesAsync(localSource, original);
        const string remote = "/slow-upload-ledger.bin";
        await using (var old = new RemoteWorkspaceService(profile, credentials, store, confirm, ledger))
        {
            await old.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await old.UploadAsync(localSource, remote);
            var large = Path.Combine(runDirectory, "cleanup-large.bin");
            await File.WriteAllBytesAsync(large, new byte[4 * 1024 * 1024]);
            using var cancellation = new CancellationTokenSource();
            var transfer = old.UploadAsync(large, remote, overwrite: true, cancellation.Token);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!Directory.EnumerateFiles(fixtureRoot, ".slow-upload-ledger.bin.*.partial").Any())
            {
                if (transfer.IsCompleted || watch.Elapsed > TimeSpan.FromSeconds(5))
                    throw new Exception("Replacement-cleanup fixture did not start the live upload.");
                await Task.Delay(10);
            }
            await cancellation.CancelAsync();
            await MustCancel(() => transfer, "upload before workspace replacement");
        }
        var partial = Directory.EnumerateFiles(fixtureRoot, ".slow-upload-ledger.bin.*.partial").Single();
        var otherUser = profile.Clone();
        otherUser.Username = "smoke-monitor-reset";
        await using (var isolated = new RemoteWorkspaceService(otherUser, credentials, store, confirm, ledger))
            await isolated.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(File.Exists(partial), "a different username cannot consume another account's cleanup record");
        var unrelatedPartial = Path.Combine(fixtureRoot, ".unrelated-operation.partial");
        await File.WriteAllTextAsync(unrelatedPartial, "not owned by this upload");
        await using (var replacement = new RemoteWorkspaceService(profile.Clone(), credentials, store, confirm, ledger))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                await replacement.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (!File.Exists(partial)) break;
                if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Replacement workspace did not clean the owned staging path.");
                await Task.Delay(250);
            } while (true);
            Check((await replacement.ListDirectoryAsync("/")).Any(e => e.Name == "welcome.txt"), "replacement workspace remains usable");
        }
        Check(File.Exists(unrelatedPartial), "exact-path cleanup preserves unrelated partial files");
        Check(SameHash(original, await File.ReadAllBytesAsync(Path.Combine(fixtureRoot, remote.TrimStart('/')))),
            "replacement cleanup preserves the original destination");
        File.Delete(unrelatedPartial);
        pass("Canceled-upload cleanup survives service disposal/replacement and stays scoped to its owner identity and exact path");
    }

    private static bool SameHash(byte[] expected, byte[] actual) => SHA256.HashData(expected).SequenceEqual(SHA256.HashData(actual));
    private static short PermissionMode(SftpFileAttributes attributes) => (short)(
        (attributes.OwnerCanRead ? 400 : 0) + (attributes.OwnerCanWrite ? 200 : 0) + (attributes.OwnerCanExecute ? 100 : 0) +
        (attributes.GroupCanRead ? 40 : 0) + (attributes.GroupCanWrite ? 20 : 0) + (attributes.GroupCanExecute ? 10 : 0) +
        (attributes.OthersCanRead ? 4 : 0) + (attributes.OthersCanWrite ? 2 : 0) + (attributes.OthersCanExecute ? 1 : 0));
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
