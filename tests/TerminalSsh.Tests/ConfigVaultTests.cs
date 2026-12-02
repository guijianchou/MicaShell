using System.Text.Json;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class ConfigVaultTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SensitiveFilesAreEncryptedOnDiskWithZeroPlaintextLeakage()
    {
        using var vault = new ConfigVault(_directory);
        var profiles = new ProfileStore(_directory, vault);
        var hosts = new KnownHostsStore(_directory, vault);
        var creds = new CredentialStore(_directory, vault);

        var profile = new ConnectionProfile
        {
            Name = "Prod-SG",
            Host = "prod-sg.secret.internal",
            Port = 2222,
            Username = "deploy-admin",
            Authentication = AuthenticationKind.PrivateKey,
            HasVaultPrivateKey = true,
            HasSavedCredential = true
        };
        await profiles.SaveAsync([profile]);
        await hosts.TrustAsync("prod-sg.secret.internal", 2222, "ssh-ed25519", "SHA256:TopSecretFingerprint123");
        await creds.SaveAsync(profile.Id, new SavedCredential(
            "SuperSecretPassword!99",
            "KeyPassphrase#42",
            "-----BEGIN OPENSSH PRIVATE KEY-----\nFAKE_KEY_MATERIAL_DO_NOT_LEAK\n-----END OPENSSH PRIVATE KEY-----"));

        var connRaw = await File.ReadAllTextAsync(Path.Combine(_directory, "connections.json"));
        var hostsRaw = await File.ReadAllTextAsync(Path.Combine(_directory, "known-hosts.json"));
        var credsRaw = await File.ReadAllTextAsync(Path.Combine(_directory, "credentials.vault"));

        foreach (var secret in new[] { "prod-sg.secret.internal", "deploy-admin", "Prod-SG", "TopSecretFingerprint123", "SuperSecretPassword!99", "KeyPassphrase#42", "FAKE_KEY_MATERIAL_DO_NOT_LEAK" })
        {
            Assert.DoesNotContain(secret, connRaw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, hostsRaw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, credsRaw, StringComparison.OrdinalIgnoreCase);
        }

        // Fresh vault instance decrypts via Windows DPAPI transparently.
        using var reopened = new ConfigVault(_directory);
        var loadedProfile = Assert.Single(await new ProfileStore(_directory, reopened).LoadAsync());
        Assert.Equal("deploy-admin", loadedProfile.Username);
        Assert.Equal("prod-sg.secret.internal", loadedProfile.Host);
        Assert.Equal("SHA256:TopSecretFingerprint123", await new KnownHostsStore(_directory, reopened).GetFingerprintAsync("prod-sg.secret.internal", 2222));
        var loadedSecret = await new CredentialStore(_directory, reopened).GetAsync(profile.Id);
        Assert.NotNull(loadedSecret);
        Assert.Equal("SuperSecretPassword!99", loadedSecret!.Password);
        Assert.Equal("KeyPassphrase#42", loadedSecret.KeyPassphrase);
        Assert.Contains("FAKE_KEY_MATERIAL_DO_NOT_LEAK", loadedSecret.PrivateKeyContent);
        Assert.DoesNotContain("SuperSecretPassword", loadedSecret.ToString());
    }

    [Fact]
    public async Task LegacyPlaintextConnectionsAutoUpgradeToEncryptedFormat()
    {
        Directory.CreateDirectory(_directory);
        var legacy = new[] { new ConnectionProfile { Name = "LegacyHost", Host = "legacy.internal", Username = "olduser" } };
        var path = Path.Combine(_directory, "connections.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(legacy));
        Assert.Contains("olduser", await File.ReadAllTextAsync(path));

        using var vault = new ConfigVault(_directory);
        var loaded = Assert.Single(await new ProfileStore(_directory, vault).LoadAsync());
        Assert.Equal("olduser", loaded.Username);

        var upgraded = await File.ReadAllTextAsync(path);
        Assert.Contains("terminal-ssh-encrypted", upgraded);
        Assert.DoesNotContain("olduser", upgraded);
        Assert.DoesNotContain("legacy.internal", upgraded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceLoadUpgradesLegacyFilesAndKeepsTheirValues(bool credentialsAlreadyEncrypted)
    {
        Directory.CreateDirectory(_directory);
        var profile = new ConnectionProfile
        {
            Name = "Legacy", Host = "fixture.invalid", Username = "legacy-account", HasSavedCredential = true
        };
        var credential = new SavedCredential("legacy-password", "");
        var connections = Path.Combine(_directory, "connections.json");
        var credentials = Path.Combine(_directory, "credentials.vault");
        using (var vault = new ConfigVault(_directory))
        {
            await File.WriteAllTextAsync(connections, JsonSerializer.Serialize(new[] { profile }));
            if (credentialsAlreadyEncrypted)
                await new CredentialStore(_directory, vault).SaveAsync(profile.Id, credential);
            else
                await File.WriteAllTextAsync(credentials, JsonSerializer.Serialize(
                    new Dictionary<string, SavedCredential> { [profile.Id] = credential }));
            Assert.Equal(profile.Id, Assert.Single(await new ProfileRepository(_directory, vault).LoadAsync()).Id);
        }
        foreach (var path in new[] { connections, credentials })
        {
            var bytes = await File.ReadAllTextAsync(path);
            Assert.Contains("terminal-ssh-encrypted", bytes);
            Assert.DoesNotContain(profile.Username, bytes);
            Assert.DoesNotContain(credential.Password, bytes);
        }
        using var reopened = new ConfigVault(_directory);
        Assert.Equal(profile.Username, Assert.Single(await new ProfileRepository(_directory, reopened).LoadAsync()).Username);
        Assert.Equal(credential, await new CredentialStore(_directory, reopened).GetAsync(profile.Id));
    }

    [Fact]
    public async Task MissingVaultKeyPreventsColdReadsAndFirstWritesBesideExistingCiphertext()
    {
        var path = Path.Combine(_directory, "known-hosts.json");
        var key = Path.Combine(_directory, "vault-key.json");
        using (var vault = new ConfigVault(_directory))
            await new KnownHostsStore(_directory, vault).TrustAsync("fixture.invalid", 22, "ssh-ed25519", "SHA256:fixture");
        var wrappedKey = await File.ReadAllBytesAsync(key);
        var before = await File.ReadAllBytesAsync(path);
        File.Delete(key);
        using var reopened = new ConfigVault(_directory);
        var hosts = new KnownHostsStore(_directory, reopened);
        await Assert.ThrowsAsync<InvalidDataException>(() => hosts.GetFingerprintAsync("fixture.invalid", 22));
        Assert.False(File.Exists(key));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CredentialStore(_directory, reopened).SaveAsync("example", new("test", "")));
        Assert.False(File.Exists(key));
        Assert.False(File.Exists(Path.Combine(_directory, "credentials.vault")));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        await File.WriteAllBytesAsync(key, wrappedKey);
        Assert.Equal("SHA256:fixture", await hosts.GetFingerprintAsync("fixture.invalid", 22));
    }

    [Fact]
    public async Task TamperedCiphertextOrSwappedPurposeFailsVerificationAndPreservesFile()
    {
        using var vault = new ConfigVault(_directory);
        var profiles = new ProfileStore(_directory, vault);
        var hosts = new KnownHostsStore(_directory, vault);
        await profiles.SaveAsync([new ConnectionProfile { Name = "HostA", Host = "a.test", Username = "alice" }]);
        await hosts.TrustAsync("a.test", 22, "ssh-ed25519", "SHA256:abc");

        // Swapping known-hosts ciphertext into connections.json must fail AAD/purpose verification.
        var connPath = Path.Combine(_directory, "connections.json");
        var hostsRaw = await File.ReadAllTextAsync(Path.Combine(_directory, "known-hosts.json"));
        await File.WriteAllTextAsync(connPath, hostsRaw);
        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.LoadAsync());
        Assert.Equal(hostsRaw, await File.ReadAllTextAsync(connPath));

        // Flipping a byte inside ciphertext fails AES-GCM authentication tag verification.
        File.Delete(connPath);
        await profiles.SaveAsync([new ConnectionProfile { Name = "HostB", Host = "b.test", Username = "bob" }]);
        var original = await File.ReadAllTextAsync(connPath);
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(original)!;
        var ct = Convert.FromBase64String(doc["ciphertext"].GetString()!);
        ct[0] ^= 0xFF;
        doc["ciphertext"] = JsonSerializer.SerializeToElement(Convert.ToBase64String(ct));
        var tampered = JsonSerializer.Serialize(doc);
        await File.WriteAllTextAsync(connPath, tampered);

        await Assert.ThrowsAsync<InvalidDataException>(() => profiles.LoadAsync());
        Assert.Equal(tampered, await File.ReadAllTextAsync(connPath));
    }

    [Fact]
    public async Task MasterPasswordRotatesKeyBlocksLockedReadsAndSupportsChangeAndRemoval()
    {
        using var vault = new ConfigVault(_directory);
        var profiles = new ProfileStore(_directory, vault);
        var creds = new CredentialStore(_directory, vault);
        var p = new ConnectionProfile { Name = "Vaulted", Host = "vault.test", Username = "root", HasSavedCredential = true };
        await profiles.SaveAsync([p]);
        await creds.SaveAsync(p.Id, new SavedCredential("my-root-pw", ""));

        var oldDpapiKeyFile = await File.ReadAllTextAsync(Path.Combine(_directory, "vault-key.json"));

        // Upgrade from DPAPI -> Master Password (must rotate DEK and re-encrypt files).
        await vault.SetMasterPasswordAsync("MasterPass#2026");
        Assert.Equal(VaultProtectionMode.Passphrase, vault.ProtectionMode);

        // Fresh vault requires unlocking with Master Password; reading while locked throws VaultLockedException.
        using (var lockedVault = new ConfigVault(_directory))
        {
            Assert.True(lockedVault.RequiresPassphrase);
            Assert.False(lockedVault.IsUnlocked);
            await Assert.ThrowsAsync<VaultLockedException>(() => new ProfileStore(_directory, lockedVault).LoadAsync());
            Assert.False(await lockedVault.TryUnlockAsync("WrongPassword!"));
            Assert.True(await lockedVault.TryUnlockAsync("MasterPass#2026"));

            var loaded = Assert.Single(await new ProfileStore(_directory, lockedVault).LoadAsync());
            Assert.Equal("root", loaded.Username);
            Assert.Equal("my-root-pw", (await new CredentialStore(_directory, lockedVault).GetAsync(p.Id))?.Password);

            // Change Master Password requires current password.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => lockedVault.SetMasterPasswordAsync("NewMaster#999", "WrongCurrent"));
            await lockedVault.SetMasterPasswordAsync("NewMaster#999", "MasterPass#2026");
        }

        // Restoring the old DPAPI vault-key.json must NOT decrypt newly rotated files (true DEK rotation).
        var rotatedKeyFile = await File.ReadAllTextAsync(Path.Combine(_directory, "vault-key.json"));
        await File.WriteAllTextAsync(Path.Combine(_directory, "vault-key.json"), oldDpapiKeyFile);
        using (var staleKeyVault = new ConfigVault(_directory))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => new ProfileStore(_directory, staleKeyVault).LoadAsync());
        }
        await File.WriteAllTextAsync(Path.Combine(_directory, "vault-key.json"), rotatedKeyFile);

        // Unlock with new Master Password, then remove Master Password back to DPAPI.
        using (var finalVault = new ConfigVault(_directory))
        {
            Assert.False(await finalVault.TryUnlockAsync("MasterPass#2026"));
            Assert.True(await finalVault.TryUnlockAsync("NewMaster#999"));
            await finalVault.RemoveMasterPasswordAsync("NewMaster#999");
            Assert.Equal(VaultProtectionMode.Dpapi, finalVault.ProtectionMode);
        }

        using var dpapiAgain = new ConfigVault(_directory);
        Assert.False(dpapiAgain.RequiresPassphrase);
        Assert.Equal("my-root-pw", (await new CredentialStore(_directory, dpapiAgain).GetAsync(p.Id))?.Password);
    }

    [Theory]
    [InlineData("connections.json")]
    [InlineData("known-hosts.json")]
    [InlineData("credentials.vault")]
    [InlineData("vault-key.json")]
    public async Task InterruptedRotationRecoversEveryFileOnNextOpen(string blockedFile)
    {
        var profile = new ConnectionProfile { Name = "Recover", Host = "recover.test", Username = "tester" };
        string oldKey;
        using (var vault = new ConfigVault(_directory))
        {
            await new ProfileStore(_directory, vault).SaveAsync([profile]);
            await new KnownHostsStore(_directory, vault).TrustAsync(profile.Host, 22, "ssh-ed25519", "SHA256:original");
            await new CredentialStore(_directory, vault).SaveAsync(profile.Id, new("recover-secret", ""));
            oldKey = await File.ReadAllTextAsync(Path.Combine(_directory, "vault-key.json"));

            // Windows permits reading the old generation but rejects replacing this destination.
            // This exercises real filesystem failures at each step, rather than a mocked commit.
            using (var held = new FileStream(Path.Combine(_directory, blockedFile), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => vault.SetMasterPasswordAsync("Recovered#2026"));
                Assert.Contains("pending", failure.Message, StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(Path.Combine(_directory, ".vault-rotation")));
            }
        }

        using var reopened = new ConfigVault(_directory);
        // Startup chooses its unlock flow only after completing the prepared generation.
        Assert.True(reopened.RequiresPassphrase);
        Assert.False(await reopened.TryUnlockAsync("Incorrect#2026"));
        Assert.True(await reopened.TryUnlockAsync("Recovered#2026"));
        Assert.Equal(profile.Id, Assert.Single(await new ProfileStore(_directory, reopened).LoadAsync()).Id);
        Assert.Equal("SHA256:original", await new KnownHostsStore(_directory, reopened).GetFingerprintAsync(profile.Host, 22));
        Assert.Equal("recover-secret", (await new CredentialStore(_directory, reopened).GetAsync(profile.Id))?.Password);
        Assert.False(Directory.Exists(Path.Combine(_directory, ".vault-rotation")));
        Assert.Empty(Directory.GetDirectories(_directory, ".vault-rotation-*"));
        Assert.NotEqual(oldKey, await File.ReadAllTextAsync(Path.Combine(_directory, "vault-key.json")));
    }

    [Fact]
    public async Task PendingRotationIsRecoveredBeforeClearingCredentialsAndNeverReplaysLaterEdits()
    {
        using var vault = new ConfigVault(_directory);
        var profiles = new ProfileStore(_directory, vault);
        var credentials = new CredentialStore(_directory, vault);
        var profile = new ConnectionProfile { Name = "Original", Host = "recover.test", Username = "tester" };
        await profiles.SaveAsync([profile]);
        await credentials.SaveAsync(profile.Id, new("remove-me", ""));
        using (var held = new FileStream(Path.Combine(_directory, "credentials.vault"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => vault.SetMasterPasswordAsync("Recovered#2026"));

        // Clearing must complete pending recovery first, or a later read would resurrect the secret.
        await credentials.ClearAllAsync();
        Assert.False(File.Exists(Path.Combine(_directory, "credentials.vault")));
        Assert.True(await vault.TryUnlockAsync("Recovered#2026"));
        profile.Name = "Edited after recovery";
        await profiles.SaveAsync([profile]);
        using var reopened = new ConfigVault(_directory);
        Assert.True(await reopened.TryUnlockAsync("Recovered#2026"));
        Assert.Equal("Edited after recovery", Assert.Single(await new ProfileStore(_directory, reopened).LoadAsync()).Name);
        Assert.Null(await new CredentialStore(_directory, reopened).GetAsync(profile.Id));
    }

    [Fact]
    public async Task RotationSerializesWithConcurrentReadsAndWritesAcrossSensitiveFiles()
    {
        using var vault = new ConfigVault(_directory);
        var profile = new ConnectionProfile { Name = "Concurrent", Host = "concurrent.test", Username = "tester" };
        var profiles = new ProfileStore(_directory, vault);
        var hosts = new KnownHostsStore(_directory, vault);
        var credentials = new CredentialStore(_directory, vault);
        await profiles.SaveAsync([profile]);

        // Queue rotation behind the vault gate, with readers and independent file writes pending.
        // Prior code read ciphertext outside this gate and could pair it with the replacement DEK.
        var gate = JsonStorage.Gate(Path.Combine(_directory, "vault-key.json"));
        await gate.WaitAsync();
        Task rotation;
        Task[] operations;
        try
        {
            rotation = vault.SetMasterPasswordAsync("Concurrent#2026");
            operations = Enumerable.Range(0, 12).Select(async index =>
            {
                Assert.Equal(profile.Id, Assert.Single(await profiles.LoadAsync()).Id);
                await hosts.TrustAsync($"host{index}.test", 22, "ssh-ed25519", $"SHA256:{index}");
                await credentials.SaveAsync($"credential-{index}", new($"secret-{index}", ""));
            }).ToArray();
        }
        finally { gate.Release(); }
        await Task.WhenAll(operations.Append(rotation)).WaitAsync(TimeSpan.FromSeconds(15));
        using var reopened = new ConfigVault(_directory);
        Assert.True(await reopened.TryUnlockAsync("Concurrent#2026"));
        for (var index = 0; index < 12; index++)
        {
            Assert.Equal($"SHA256:{index}", await new KnownHostsStore(_directory, reopened).GetFingerprintAsync($"host{index}.test", 22));
            Assert.Equal($"secret-{index}", (await new CredentialStore(_directory, reopened).GetAsync($"credential-{index}"))?.Password);
        }
    }

    [Fact]
    public async Task SeparateVaultInstancesInvalidateCachedKeyAfterAnotherInstanceRotates()
    {
        using var first = new ConfigVault(_directory);
        var profile = new ConnectionProfile { Name = "Cache", Host = "cache.test", Username = "tester" };
        await new ProfileStore(_directory, first).SaveAsync([profile]);
        using var second = new ConfigVault(_directory);
        Assert.Single(await new ProfileStore(_directory, second).LoadAsync());
        Assert.True(second.IsUnlocked);
        await first.SetMasterPasswordAsync("Rotated#2026");
        await Assert.ThrowsAsync<VaultLockedException>(() => new ProfileStore(_directory, second).LoadAsync());
        Assert.True(second.RequiresPassphrase);
        Assert.True(await second.TryUnlockAsync("Rotated#2026"));
        Assert.Single(await new ProfileStore(_directory, second).LoadAsync());
    }

    [Theory]
    [InlineData("../connections.json")]
    [InlineData("preferences.json")]
    [InlineData("C:\\outside.json")]
    public async Task PendingRecoveryRejectsUnexpectedManifestPathsBeforeReplacingFiles(string unexpectedName)
    {
        using var vault = new ConfigVault(_directory);
        await new ProfileStore(_directory, vault).SaveAsync([new ConnectionProfile { Name = "Safe", Host = "safe.test", Username = "tester" }]);
        var originalKey = await File.ReadAllBytesAsync(Path.Combine(_directory, "vault-key.json"));
        using (var held = new FileStream(Path.Combine(_directory, "connections.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => vault.SetMasterPasswordAsync("Recovered#2026"));
        var manifestPath = Path.Combine(_directory, ".vault-rotation", "manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["Files"]!.AsObject()[unexpectedName] = "invalid-hash";
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => vault.TryUnlockAsync("Recovered#2026"));
        Assert.Equal(originalKey, await File.ReadAllBytesAsync(Path.Combine(_directory, "vault-key.json")));
        Assert.True(Directory.Exists(Path.Combine(_directory, ".vault-rotation")));
    }

    public void Dispose()
    {
        ConfigVault.ReleaseSharedForTest(_directory);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
