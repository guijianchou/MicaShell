using System.Text.Json;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class ProfileRepositoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));
    private static ConnectionProfile Profile() => new() { Name = "Old", Host = "old.fixture.invalid", Username = "old-user", HasSavedCredential = true };

    [Theory]
    [InlineData("connections.json", false)]
    [InlineData("credentials.vault", false)]
    [InlineData("connections.json", true)]
    [InlineData("credentials.vault", true)]
    public async Task InterruptedMutationRecoversMatchingHostAndCredentialInNewInstances(string blockedFile, bool delete)
    {
        var original = Profile();
        var updated = original.Clone(); updated.Host = "new.fixture.invalid"; updated.Username = "new-user";
        using (var vault = new ConfigVault(_directory))
        {
            var repository = new ProfileRepository(_directory, vault);
            await repository.UpsertAsync(original, new("synthetic-old-secret", ""), null);
            using var held = new FileStream(Path.Combine(_directory, blockedFile), FileMode.Open, FileAccess.Read, FileShare.Read);
            await Assert.ThrowsAsync<ConfigCommitPendingException>(() => delete
                ? repository.DeleteAsync(original.Id, original)
                : repository.UpsertAsync(updated, new("synthetic-new-secret", ""), original));
            Assert.True(Directory.Exists(Path.Combine(_directory, ".profile-transaction")));
            // A persistent sharing violation must block reads and subsequent mutations,
            // instead of exposing/replacing a partially committed host/secret mapping.
            var readFailure = await Record.ExceptionAsync(() => repository.LoadAsync());
            Assert.True(readFailure is IOException or UnauthorizedAccessException);
            var updateFailure = await Record.ExceptionAsync(() => repository.UpsertAsync(original, new("must-not-save", ""), original));
            Assert.True(updateFailure is IOException or UnauthorizedAccessException);
        }
        using var reopened = new ConfigVault(_directory);
        var restored = await new ProfileRepository(_directory, reopened).LoadAsync();
        var secret = await new CredentialStore(_directory, reopened).GetAsync(original.Id);
        if (delete) { Assert.Empty(restored); Assert.Null(secret); }
        else
        {
            var host = Assert.Single(restored);
            Assert.Equal(updated.Host, host.Host);
            Assert.Equal(updated.Username, host.Username);
            Assert.Equal("synthetic-new-secret", secret?.Password);
            // A caller holding an old snapshot cannot overwrite the recovered generation.
            await Assert.ThrowsAsync<ProfileConflictException>(() => new ProfileRepository(_directory, reopened)
                .UpsertAsync(original, new("stale-secret", ""), original));
        }
        Assert.False(Directory.Exists(Path.Combine(_directory, ".profile-transaction")));
    }

    [Fact]
    public async Task CancellationWhileWaitingForSnapshotPreservesBothFilesAndReleasesAcquiredGates()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("old-secret", ""), null);
        var before = Directory.GetFiles(_directory).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);
        var gate = JsonStorage.Gate(Path.Combine(_directory, "credentials.vault"));
        await gate.WaitAsync();
        using var cancel = new CancellationTokenSource();
        try
        {
            var update = original.Clone(); update.Username = "must-not-save";
            var pending = repository.UpsertAsync(update, new("new-secret", ""), original, cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally { gate.Release(); }
        foreach (var (name, bytes) in before) Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_directory, name!)));
        Assert.False(Directory.Exists(Path.Combine(_directory, ".profile-transaction")));
        Assert.Single(await repository.LoadAsync().WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task CredentialRemovalAndAuthenticationSourceChangesRemainOneSnapshot()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("old-secret", ""), null);
        var key = original.Clone();
        key.Authentication = AuthenticationKind.PrivateKey;
        key.HasVaultPrivateKey = true;
        await repository.UpsertAsync(key, new("", "key-pass", "synthetic-private-key"), original);
        var loaded = Assert.Single(await repository.LoadAsync());
        Assert.Equal(AuthenticationKind.PrivateKey, loaded.Authentication);
        Assert.True(loaded.HasVaultPrivateKey);
        Assert.Equal("synthetic-private-key", (await new CredentialStore(_directory, vault).GetAsync(key.Id))?.PrivateKeyContent);
        var noSecret = loaded.Clone();
        noSecret.Authentication = AuthenticationKind.Password;
        noSecret.HasVaultPrivateKey = noSecret.HasSavedCredential = false;
        await repository.UpsertAsync(noSecret, null, loaded);
        Assert.False(Assert.Single(await repository.LoadAsync()).HasSavedCredential);
        Assert.Null(await new CredentialStore(_directory, vault).GetAsync(noSecret.Id));
    }

    [Fact]
    public async Task ConcurrentTransactionsAndMasterPasswordRotationPreserveAllProfilesAndSecrets()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var profiles = Enumerable.Range(0, 8).Select(index => new ConnectionProfile
        {
            Name = "Host " + index, Host = $"host{index}.fixture.invalid", Username = "fixture", HasSavedCredential = true
        }).ToArray();
        var operations = profiles.Select((profile, index) => repository.UpsertAsync(profile, new("secret-" + index, ""), null));
        await Task.WhenAll(operations.Cast<Task>().Append(vault.SetMasterPasswordAsync("synthetic-master"))).WaitAsync(TimeSpan.FromSeconds(15));
        using var reopened = new ConfigVault(_directory);
        Assert.True(await reopened.TryUnlockAsync("synthetic-master"));
        Assert.Equal(8, (await new ProfileRepository(_directory, reopened).LoadAsync()).Count);
        for (var index = 0; index < profiles.Length; index++)
            Assert.Equal("secret-" + index, (await new CredentialStore(_directory, reopened).GetAsync(profiles[index].Id))?.Password);
    }

    [Fact]
    public async Task NewRepositoryRecoversBeforeLegacyReadersAndMasterPasswordChanges()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("old-secret", ""), null);
        var updated = original.Clone(); updated.Username = "new-user";
        using (var held = new FileStream(Path.Combine(_directory, "credentials.vault"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<ConfigCommitPendingException>(() => repository.UpsertAsync(updated, new("new-secret", ""), original));
        Assert.Equal(updated.Username, Assert.Single(await new ProfileStore(_directory, vault).LoadAsync()).Username);
        await vault.SetMasterPasswordAsync("synthetic-master");
        using var reopened = new ConfigVault(_directory);
        Assert.True(await reopened.TryUnlockAsync("synthetic-master"));
        Assert.Equal("new-secret", (await new CredentialStore(_directory, reopened).GetAsync(original.Id))?.Password);
    }

    [Fact]
    public async Task CancelAfterPublishedFailureDoesNotAbandonTheCommittedGeneration()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("old-secret", ""), null);
        var updated = original.Clone(); updated.Username = "new-user";
        using var canceled = new CancellationTokenSource();
        using (var held = new FileStream(Path.Combine(_directory, "credentials.vault"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<ConfigCommitPendingException>(() => repository.UpsertAsync(updated, new("new-secret", ""), original, canceled.Token));
        await canceled.CancelAsync();
        using var reopened = new ConfigVault(_directory);
        var recovered = Assert.Single(await new ProfileRepository(_directory, reopened).LoadAsync());
        Assert.Equal("new-user", recovered.Username);
        Assert.Equal("new-secret", (await new CredentialStore(_directory, reopened).GetAsync(original.Id))?.Password);
    }

    [Fact]
    public async Task ClearingCredentialsRecoversPendingHostChangeThenCommitsFlagsAndSecretsTogether()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        original.Authentication = AuthenticationKind.PrivateKey;
        original.HasVaultPrivateKey = true;
        await repository.UpsertAsync(original, new("", "key-pass", "synthetic-key"), null);
        var updated = original.Clone(); updated.Username = "new-user";
        using (var held = new FileStream(Path.Combine(_directory, "credentials.vault"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<ConfigCommitPendingException>(() => repository.UpsertAsync(updated, new("", "new-pass", "synthetic-new-key"), original));
        var cleared = Assert.Single(await repository.ClearSavedCredentialsAsync());
        Assert.Equal("new-user", cleared.Username);
        Assert.False(cleared.HasSavedCredential);
        Assert.False(cleared.HasVaultPrivateKey);
        Assert.Equal(AuthenticationKind.Password, cleared.Authentication);
        using var reopened = new ConfigVault(_directory);
        Assert.Null(await new CredentialStore(_directory, reopened).GetAsync(original.Id));
        Assert.False(Assert.Single(await new ProfileRepository(_directory, reopened).LoadAsync()).HasSavedCredential);
    }

    [Fact]
    public async Task CorruptOrUnexpectedPendingManifestCannotReplaceEitherFile()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("old-secret", ""), null);
        var bytesBefore = await File.ReadAllBytesAsync(Path.Combine(_directory, "connections.json"));
        var updated = original.Clone(); updated.Username = "new-user";
        using (var held = new FileStream(Path.Combine(_directory, "connections.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<ConfigCommitPendingException>(() => repository.UpsertAsync(updated, new("new-secret", ""), original));
        var manifestPath = Path.Combine(_directory, ".profile-transaction", "manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["Files"]!.AsObject()["../outside.json"] = "bad-hash";
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.LoadAsync());
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(Path.Combine(_directory, "connections.json")));
    }

    [Fact]
    public async Task StaleConnectionSelectionCannotReceiveCredentialsForARepointedOrDeletedHost()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        await repository.UpsertAsync(original, new("first-password", ""), null);
        var updated = original.Clone();
        updated.Host = "new.fixture.invalid";
        var saved = Assert.Single(await repository.UpsertAsync(updated, new("second-password", ""), original));
        await Assert.ThrowsAsync<ProfileConflictException>(() => repository.ReadConnectionAsync(original));
        var current = await repository.ReadConnectionAsync(saved);
        Assert.Equal("new.fixture.invalid", current.Profile.Host);
        Assert.Equal("second-password", current.Credential?.Password);
        await repository.DeleteAsync(saved.Id, saved);
        await Assert.ThrowsAsync<ProfileConflictException>(() => repository.ReadConnectionAsync(saved));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingCredentialsInvalidatesPendingSavesEvenAcrossRepositoryInstances(bool initiallySaved)
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        original.HasSavedCredential = initiallySaved;
        await repository.UpsertAsync(original, initiallySaved ? new("first-password", "") : null, null);
        var pending = await repository.ReadConnectionAsync(original);
        using var otherVault = new ConfigVault(_directory);
        var reopened = new ProfileRepository(_directory, otherVault);
        var cleared = Assert.Single(await reopened.ClearSavedCredentialsAsync());
        await Assert.ThrowsAsync<ProfileConflictException>(() =>
            repository.SaveAuthenticationAsync(pending, original, new Credentials("late-password", "")));
        Assert.Null((await reopened.ReadConnectionAsync(cleared)).Credential);
    }

    [Fact]
    public async Task DelayedAuthenticationPreservesUnrelatedEditsAndRefusesAConcurrentPasswordChange()
    {
        using var vault = new ConfigVault(_directory);
        var repository = new ProfileRepository(_directory, vault);
        var original = Profile();
        var old = new SavedCredential("old-password", "");
        await repository.UpsertAsync(original, old, null);
        var pending = await repository.ReadConnectionAsync(original);
        var renamed = original.Clone(); renamed.Name = "Updated label";
        await repository.UpsertAsync(renamed, old, original);
        var merged = Assert.Single(await repository.SaveAuthenticationAsync(pending, original, new Credentials("new-password", "")));
        Assert.Equal("Updated label", merged.Name);
        var stale = await repository.ReadConnectionAsync(merged);
        var newest = Assert.Single(await repository.UpsertAsync(merged, new("latest-password", ""), merged));
        await Assert.ThrowsAsync<ProfileConflictException>(() =>
            repository.SaveAuthenticationAsync(stale, merged, new Credentials("late-password", "")));
        Assert.Equal("latest-password", (await repository.ReadConnectionAsync(newest)).Credential?.Password);
    }

    public void Dispose()
    {
        ConfigVault.ReleaseSharedForTest(_directory);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
