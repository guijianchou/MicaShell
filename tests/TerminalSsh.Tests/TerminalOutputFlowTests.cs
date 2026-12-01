using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class TerminalOutputFlowTests
{
    [Fact]
    public async Task SlowRendererBoundsChunksAndPreservesByteOrderUntilAcknowledged()
    {
        using var flow = new TerminalOutputFlow();
        var payload = Enumerable.Range(0, TerminalOutputFlow.MaximumChunkBytes * 3 + 7).Select(index => (byte)(index % 251)).ToArray();
        var chunks = new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = true };
        var writes = System.Threading.Channels.Channel.CreateUnbounded<(long Id, byte[] Bytes)>(chunks);
        var received = new List<byte>();
        var delivery = flow.DeliverAsync(payload, (id, data) => writes.Writer.TryWrite((id, data.ToArray()))).AsTask();
        for (var index = 0; index < 4; index++)
        {
            var item = await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.InRange(item.Bytes.Length, 1, TerminalOutputFlow.MaximumChunkBytes);
            await Task.Delay(20);
            Assert.False(writes.Reader.TryPeek(out _));
            Assert.False(delivery.IsCompleted);
            received.AddRange(item.Bytes);
            Assert.False(flow.Acknowledge(item.Id + 100));
            Assert.True(flow.Acknowledge(item.Id));
        }
        await delivery.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(payload, received.ToArray());
    }

    [Fact]
    public async Task CancellationReleasesAStalledRendererAndOldAcknowledgementsCannotReleaseNewWrites()
    {
        using var flow = new TerminalOutputFlow();
        using var canceled = new CancellationTokenSource();
        long first = 0, second = 0;
        var old = flow.DeliverAsync("old"u8.ToArray(), (id, _) => first = id, canceled.Token).AsTask();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        var current = flow.DeliverAsync("new"u8.ToArray(), (id, _) => second = id).AsTask();
        Assert.NotEqual(first, second);
        Assert.False(flow.Acknowledge(first));
        Assert.False(current.IsCompleted);
        flow.Acknowledge(second);
        await current.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task RendererFailureIsPropagatedAndDisposeUnblocksPendingDelivery()
    {
        var flow = new TerminalOutputFlow();
        long id = 0;
        var rejected = flow.DeliverAsync("output"u8.ToArray(), (value, _) => id = value).AsTask();
        flow.Reject(id, "renderer refused output");
        await Assert.ThrowsAsync<TerminalOutputException>(() => rejected);
        var pending = flow.DeliverAsync("last"u8.ToArray(), (_, _) => { }).AsTask();
        flow.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
    }
}
