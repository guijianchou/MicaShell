using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class HostKeyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task TrustOncePinsTheKeyAcrossReconnectsButDoesNotPersist()
    {
        var store = new KnownHostsStore(_directory);
        var prompts = 0;
        var verifier = new HostKeyVerifier("host", 22, store, _ =>
        {
            prompts++;
            return Task.FromResult(HostKeyDecision.TrustOnce);
        });
        await verifier.VerifyAsync("ssh-ed25519", "SHA256:one", default);
        await verifier.VerifyAsync("ssh-ed25519", "SHA256:one", default);
        Assert.Equal(1, prompts);
        Assert.Null(await store.GetFingerprintAsync("host", 22));
        await Assert.ThrowsAsync<HostKeyRejectedException>(() => verifier.VerifyAsync("ssh-ed25519", "SHA256:two", default));
        Assert.Equal(1, prompts);
    }

    [Fact]
    public async Task SavedKeyChangeIsRejectedWithoutPromptOrOverwrite()
    {
        var store = new KnownHostsStore(_directory);
        await store.TrustAsync("host", 22, "ssh-ed25519", "SHA256:one");
        var verifier = new HostKeyVerifier("host", 22, store, _ => throw new InvalidOperationException("Must not prompt for changed keys"));
        await Assert.ThrowsAsync<HostKeyRejectedException>(() => verifier.VerifyAsync("ssh-ed25519", "SHA256:two", default));
        Assert.Equal("SHA256:one", await store.GetFingerprintAsync("host", 22));
    }

    [Fact]
    public async Task CancelledTrustPromptDoesNotSaveTrust()
    {
        var store = new KnownHostsStore(_directory);
        var response = new TaskCompletionSource<HostKeyDecision>();
        var verifier = new HostKeyVerifier("host", 22, store, _ => response.Task);
        using var cancellation = new CancellationTokenSource();
        var verify = verifier.VerifyAsync("ssh-ed25519", "SHA256:one", cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verify);
        response.SetResult(HostKeyDecision.TrustAndSave);
        Assert.Null(await store.GetFingerprintAsync("host", 22));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
