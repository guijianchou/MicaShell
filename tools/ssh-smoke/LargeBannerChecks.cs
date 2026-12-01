using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TerminalSsh.Core;

internal static class LargeBannerChecks
{
    private const int BannerBytes = 4 * 1024 * 1024;

    internal static async Task RunAsync(ConnectionProfile profile, Credentials credentials, KnownHostsStore store,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirm, string runDirectory, Action<string> pass)
    {
        var bannerProfile = profile.Clone();
        bannerProfile.Username = "smoke-large-banner";
        bannerProfile.UseTmux = true;
        bannerProfile.AutoReconnect = false;
        var eventsPath = Path.Combine(runDirectory, "banner-events.jsonl");
        long deliveredBytes;
        int largestChunk;
        var watch = Stopwatch.StartNew();
        using (var flow = new TerminalOutputFlow())
        await using (var session = new SshSession(bannerProfile, credentials, store, confirm))
        {
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var received = new MemoryStream();
            var captureGate = new object();
            string Text() { lock (captureGate) return Encoding.UTF8.GetString(received.ToArray()); }
            session.OutputConsumer = (bytes, ct) => flow.DeliverAsync(bytes, (id, chunk) =>
            {
                lock (captureGate) received.Write(chunk.Span);
                _ = AcknowledgeAfterDelayAsync(flow, id, ct);
            }, ct);
            await session.ConnectAsync(lifetime.Token).WaitAsync(TimeSpan.FromSeconds(15));
            await UntilAsync(() => Text().Contains("TMUX_BOOTSTRAP_DONE", StringComparison.Ordinal),
                "large banner and tmux bootstrap marker", lifetime.Token);
            var output = Text();
            const string begin = "LARGE_BANNER_BEGIN\r\n";
            const string end = "\r\nLARGE_BANNER_END\r\n";
            var start = output.IndexOf(begin, StringComparison.Ordinal) + begin.Length;
            var finish = output.IndexOf(end, StringComparison.Ordinal);
            Check(start >= begin.Length && finish - start == BannerBytes &&
                output.AsSpan(start, BannerBytes).IndexOfAnyExcept('B') < 0,
                "all 4 MiB login banner bytes arrive unchanged before bootstrap output");
            await session.SendAsync(Encoding.UTF8.GetBytes("after-large-banner\n"), lifetime.Token);
            await UntilAsync(() => Text().Contains("BANNER_ECHO after-large-banner", StringComparison.Ordinal),
                "usable shell after large banner", lifetime.Token);
            Check(session.State == SessionState.Connected && flow.LargestChunkBytes <= TerminalOutputFlow.MaximumChunkBytes,
                "tmux startup remains connected with bounded renderer chunks");
            await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await UntilAsync(() => HasEvent(eventsPath, 1, "connection_closed"), "large-banner remote transport cleanup", lifetime.Token);
            deliveredBytes = flow.DeliveredBytes;
            largestChunk = flow.LargestChunkBytes;
            pass("Real SSH drains a 4 MiB login banner during tmux startup with delayed renderer acknowledgements and preserves every byte");
        }

        var cancellationWatch = Stopwatch.StartNew();
        using (var flow = new TerminalOutputFlow())
        await using (var session = new SshSession(bannerProfile, credentials, store, confirm))
        {
            using var cancellation = new CancellationTokenSource();
            var waitingForAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OutputConsumer = (bytes, ct) => flow.DeliverAsync(bytes, (_, _) => waitingForAck.TrySetResult(), ct);
            var connecting = session.ConnectAsync(cancellation.Token);
            await waitingForAck.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The server records submission beyond the transport's 1 MiB high-water
            // mark while the first renderer delivery deliberately remains unacked.
            await UntilAsync(() => HasEvent(eventsPath, 2, "submitted_2mib"),
                "large banner pressure with stalled renderer", CancellationToken.None);
            cancellationWatch.Restart();
            await cancellation.CancelAsync();
            try { await connecting.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(session.State == SessionState.Disconnected && flow.DeliveredBytes == 0,
                "cancellation releases unacknowledged output without reporting it consumed");
            await UntilAsync(() => HasEvent(eventsPath, 2, "connection_closed"),
                "stalled large-banner remote transport cleanup", CancellationToken.None, 5000);
            cancellationWatch.Stop();
            pass("Canceling real SSH with a large banner and stalled renderer releases receive backpressure and closes the server connection promptly");
        }

        await File.WriteAllTextAsync(Path.Combine(runDirectory, "large-banner-result.json"), JsonSerializer.Serialize(new
        {
            bannerBytes = BannerBytes, delayedAcknowledgementMilliseconds = 10, deliveredBytes, largestChunkBytes = largestChunk,
            maximumChunkBytes = TerminalOutputFlow.MaximumChunkBytes, cancellationMilliseconds = cancellationWatch.ElapsedMilliseconds,
            completedWithinMilliseconds = watch.ElapsedMilliseconds, remoteConnectionsClosed = true
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task AcknowledgeAfterDelayAsync(TerminalOutputFlow flow, long id, CancellationToken ct)
    {
        try { await Task.Delay(10, ct); flow.Acknowledge(id); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static bool HasEvent(string path, int id, string name)
    {
        if (!File.Exists(path)) return false;
        // The server appends lifecycle evidence concurrently. Windows' default
        // File.ReadAllLines sharing would deny that append and could lose an event.
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            JsonDocument entry;
            try { entry = JsonDocument.Parse(line); }
            catch (JsonException) { return false; } // Retry a final record still being appended.
            using var document = entry;
            if (entry.RootElement.GetProperty("id").GetInt32() == id && entry.RootElement.GetProperty("event").GetString() == name)
                return true;
        }
        return false;
    }

    private static async Task UntilAsync(Func<bool> predicate, string name, CancellationToken ct, int milliseconds = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.ElapsedMilliseconds >= milliseconds) throw new TimeoutException("FAIL timed out: " + name);
            await Task.Delay(20, ct);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL " + message);
    }
}
