using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class RemoteUploadCleanupLedgerTests
{
    [Fact]
    public void ExactPathsSurviveServiceLifetimeAndOnlyMatchTheSameVerifiedIdentity()
    {
        var ledger = new RemoteUploadCleanupLedger();
        var profile = new ConnectionProfile { Host = "server.example", Port = 2222, Username = "alice" };
        const string path = "/private/.file.owned-operation.partial";
        ledger.Add(profile, "SHA256:trusted", path);
        ledger.Add(profile, "SHA256:trusted", path);
        Assert.Equal([path], ledger.Snapshot(profile.Clone(), "SHA256:trusted"));

        var changed = profile.Clone();
        changed.Host = "other.example";
        Assert.Empty(ledger.Snapshot(changed, "SHA256:trusted"));
        changed = profile.Clone();
        changed.Port++;
        Assert.Empty(ledger.Snapshot(changed, "SHA256:trusted"));
        changed = profile.Clone();
        changed.Username = "Alice";
        Assert.Empty(ledger.Snapshot(changed, "SHA256:trusted"));
        Assert.Empty(ledger.Snapshot(profile, "SHA256:changed"));

        changed = profile.Clone();
        changed.Host = "SERVER.EXAMPLE";
        Assert.Equal([path], ledger.Snapshot(changed, "SHA256:trusted"));
        ledger.Remove(changed, "SHA256:trusted", "/private/.other.partial");
        Assert.Equal([path], ledger.Snapshot(profile, "SHA256:trusted"));
        ledger.Remove(changed, "SHA256:trusted", path);
        Assert.Empty(ledger.Snapshot(profile, "SHA256:trusted"));
    }

    [Theory]
    [InlineData(true, false, RemoteLinkTargetKind.Directory, false)]
    [InlineData(false, true, RemoteLinkTargetKind.File, true)]
    [InlineData(false, false, RemoteLinkTargetKind.Missing, false)]
    [InlineData(false, false, RemoteLinkTargetKind.PermissionDenied, false)]
    public void LinkDownloadsRequireAResolvedRegularFile(bool directory, bool regularFile,
        RemoteLinkTargetKind target, bool canDownload)
    {
        var entry = new RemoteFileEntry("link", "/link", directory, 0, DateTime.UnixEpoch)
        {
            IsSymbolicLink = true, IsRegularFile = regularFile, LinkTargetKind = target
        };
        Assert.Equal(canDownload, entry.CanDownload);
    }
}
