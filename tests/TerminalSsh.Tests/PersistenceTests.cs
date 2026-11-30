using System.Text.Json;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));
    private static ConnectionProfile Profile() => new() { Name = "测试", Host = "example.test", Username = "tester" };

    [Fact]
    public async Task ProfilesRoundTripWithoutCredentials()
    {
        var store = new ProfileStore(_directory);
        var profile = Profile();
        profile.Authentication = AuthenticationKind.PrivateKey;
        profile.PrivateKeyPath = "C:\\keys\\id_ed25519";
        profile.UseTmux = true;
        await store.SaveAsync([profile]);
        var saved = Assert.Single(await store.LoadAsync());
        Assert.Equal(profile.Id, saved.Id);
        Assert.Equal(profile.PrivateKeyPath, saved.PrivateKeyPath);
        Assert.True(saved.UseTmux);
        var raw = await File.ReadAllTextAsync(Path.Combine(_directory, "connections.json"));
        using var json = JsonDocument.Parse(raw);
        Assert.Equal("terminal-ssh-encrypted", json.RootElement.GetProperty("format").GetString());
        Assert.Equal("AES-256-GCM", json.RootElement.GetProperty("alg").GetString());
        Assert.DoesNotContain("example.test", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tester", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("id_ed25519", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", new Credentials("secret", "secret").ToString());
    }

    [Fact]
    public async Task InvalidProfilesCannotReplaceExistingData()
    {
        var store = new ProfileStore(_directory);
        await store.SaveAsync([Profile()]);
        var before = await File.ReadAllTextAsync(Path.Combine(_directory, "connections.json"));
        var invalid = Profile();
        invalid.Port = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync([invalid]));
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(_directory, "connections.json")));
    }

    [Fact]
    public async Task CorruptDataIsReportedAndPreserved()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "connections.json");
        await File.WriteAllTextAsync(path, "{broken JSON");
        await Assert.ThrowsAsync<JsonException>(() => new ProfileStore(_directory).LoadAsync());
        Assert.Equal("{broken JSON", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task SavingAfterFailedLoadCannotOverwriteCorruptData()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "connections.json");
        await File.WriteAllTextAsync(path, "{broken JSON");
        var store = new ProfileStore(_directory);
        await Assert.ThrowsAsync<JsonException>(() => store.LoadAsync());
        await Assert.ThrowsAsync<JsonException>(() => store.SaveAsync([Profile()]));
        Assert.Equal("{broken JSON", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task KnownHostsAreScopedByPortAndPreventReplacement()
    {
        var store = new KnownHostsStore(_directory);
        await store.TrustAsync("Example.TEST", 22, "ssh-ed25519", "SHA256:first");
        await store.TrustAsync("example.test", 2222, "ssh-ed25519", "SHA256:second");
        Assert.Equal("SHA256:first", await store.GetFingerprintAsync("example.test", 22));
        Assert.Equal("SHA256:second", await store.GetFingerprintAsync("EXAMPLE.TEST", 2222));
        await Assert.ThrowsAsync<HostKeyRejectedException>(() => store.TrustAsync("example.test", 22, "ssh-ed25519", "SHA256:changed"));
        Assert.Equal("SHA256:first", await store.GetFingerprintAsync("example.test", 22));
    }

    [Fact]
    public async Task ConcurrentKnownHostWritesKeepEveryHost()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            new KnownHostsStore(_directory).TrustAsync($"host{i}", 22, "ssh-ed25519", $"SHA256:{i}")));
        for (var i = 0; i < 12; i++)
            Assert.Equal($"SHA256:{i}", await new KnownHostsStore(_directory).GetFingerprintAsync($"host{i}", 22));
    }

    [Theory]
    [InlineData("main; reboot")]
    [InlineData("$(id)")]
    [InlineData("a'b")]
    [InlineData("")]
    public void TmuxSessionRejectsShellSyntax(string name)
    {
        var profile = Profile();
        profile.UseTmux = true;
        profile.TmuxSession = name;
        Assert.NotNull(profile.Validate());
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
