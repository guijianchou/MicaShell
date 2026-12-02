using System.Text.Json;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class AppStorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));
    private string Executable => Path.Combine(_directory, "app");
    private string LocalAppData => Path.Combine(_directory, "Local");
    private string Legacy => Path.Combine(LocalAppData, "TerminalSsh");

    [Fact]
    public void DefaultProfilesAndChannelsAreIsolatedAndResolveIsReadOnly()
    {
        var release = AppStorage.Resolve(Executable, LocalAppData, [], false);
        var debug = AppStorage.Resolve(Executable, LocalAppData, [], true);
        var other = AppStorage.Resolve(Executable, LocalAppData, ["--profile", "Lab-01"], false);
        Assert.Equal(Path.Combine(LocalAppData, "MicaShell", "profiles", "default"), release.RootDirectory);
        Assert.Equal(Path.Combine(LocalAppData, "MicaShell", "Development", "profiles", "default"), debug.RootDirectory);
        Assert.Equal(Path.Combine(LocalAppData, "MicaShell", "profiles", "lab-01"), other.RootDirectory);
        Assert.Equal("user", release.Mode);
        Assert.False(release.IsDevelopment);
        Assert.True(debug.IsDevelopment);
        Assert.Equal(Path.Combine(release.RootDirectory, "config"), release.ConfigDirectory);
        Assert.Equal(Path.Combine(release.RootDirectory, "cache"), release.CacheDirectory);
        Assert.Equal(Path.Combine(release.RootDirectory, "logs"), release.LogsDirectory);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void PortableFlagAndExplicitDataDirectoryHaveDeterministicPrecedence()
    {
        Directory.CreateDirectory(Executable);
        File.WriteAllText(Path.Combine(Executable, "portable.flag"), "");
        var portable = AppStorage.Resolve(Executable, LocalAppData, [], false);
        var customBase = Path.Combine(_directory, "custom");
        var custom = AppStorage.Resolve(Executable, LocalAppData, ["--data-dir=" + customBase, "--profile=work"], false);
        var debugPortable = AppStorage.Resolve(Executable, LocalAppData, [], true);
        var debugCustom = AppStorage.Resolve(Executable, LocalAppData, ["--data-dir", customBase, "--profile", "work"], true);
        Assert.Equal("portable", portable.Mode);
        Assert.Equal(Path.Combine(Executable, "Data", "profiles", "default"), portable.RootDirectory);
        Assert.Equal("custom", custom.Mode);
        Assert.Equal(Path.Combine(customBase, "profiles", "work"), custom.RootDirectory);
        Assert.NotEqual(portable.RootDirectory, debugPortable.RootDirectory);
        Assert.NotEqual(custom.RootDirectory, debugCustom.RootDirectory);
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\outside")]
    [InlineData("a.b")]
    [InlineData("con")]
    [InlineData("LPT1")]
    [InlineData(" trailing ")]
    [InlineData("")]
    public void UnsafeProfileNamesAreRejected(string name) =>
        Assert.Throws<ArgumentException>(() => AppStorage.Resolve(Executable, LocalAppData, ["--profile", name], false));

    [Fact]
    public void InvalidArgumentsAreRejectedInsteadOfFallingBackToDefaultData()
    {
        string[][] arguments =
        [
            ["--profile"], ["--profile="], ["--profile", "--data-dir"],
            ["--profile=a", "--profile", "b"], ["--data-dir", "relative"],
            ["--data-dir"], ["--data-dir="], ["--unknown"], ["positional"],
            ["--ui-smoke", "--ui-smoke"], ["--data-dir", LocalAppData, "--data-dir", LocalAppData]
        ];
        Assert.All(arguments, args => Assert.Throws<ArgumentException>(() =>
            AppStorage.Resolve(Executable, LocalAppData, args, false)));
    }

    [Fact]
    public async Task ConfigFilesDoNotLeakAcrossProfilesOrDebugAndRelease()
    {
        var profiles = new[]
        {
            AppStorage.Resolve(Executable, LocalAppData, [], false),
            AppStorage.Resolve(Executable, LocalAppData, [], true),
            AppStorage.Resolve(Executable, LocalAppData, ["--profile", "other"], false)
        };
        await new PreferencesStore(profiles[0].ConfigDirectory).SaveAsync(new() { Language = "zh-CN" });
        await new ProfileStore(profiles[0].ConfigDirectory).SaveAsync([new() { Name = "release", Host = "host.test", Username = "user" }]);
        await new KnownHostsStore(profiles[0].ConfigDirectory).TrustAsync("host.test", 22, "ssh-ed25519", "SHA256:test");
        foreach (var profile in profiles.Skip(1))
        {
            Assert.Equal("en-US", (await new PreferencesStore(profile.ConfigDirectory).LoadAsync()).Language);
            Assert.Empty(await new ProfileStore(profile.ConfigDirectory).LoadAsync());
            Assert.Null(await new KnownHostsStore(profile.ConfigDirectory).GetFingerprintAsync("host.test", 22));
        }
    }

    [Fact]
    public async Task ValidLegacyMigrationIsAtomicPreservesSourcesAndCombinesPreferences()
    {
        await WriteLegacyAsync();
        await File.WriteAllTextAsync(Path.Combine(Legacy, "app.log"), "never migrate logs");
        await File.WriteAllTextAsync(Path.Combine(Legacy, "unrelated.json"), "never migrate unrelated data");
        var before = Directory.GetFiles(Legacy).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);
        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await storage.MigrateLegacyAsync(Legacy);
        var settings = await new PreferencesStore(storage.ConfigDirectory).LoadAsync();
        Assert.Equal("zh-CN", settings.Language);
        Assert.Equal("system", settings.Theme);
        Assert.Equal(18, settings.FontSize);
        Assert.Single(await new ProfileStore(storage.ConfigDirectory).LoadAsync());
        Assert.Equal("SHA256:legacy", await new KnownHostsStore(storage.ConfigDirectory).GetFingerprintAsync("legacy.test", 22));
        foreach (var (name, bytes) in before)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Legacy, name!)));
        Assert.False(File.Exists(Path.Combine(storage.ConfigDirectory, "app.log")));
        Assert.False(File.Exists(Path.Combine(storage.ConfigDirectory, "unrelated.json")));
        Assert.Empty(Directory.GetDirectories(storage.RootDirectory, ".migration-*"));
        await new PreferencesStore(storage.ConfigDirectory).SaveAsync(settings with { Theme = "light" });
        await storage.MigrateLegacyAsync(Legacy);
        Assert.Equal("light", (await new PreferencesStore(storage.ConfigDirectory).LoadAsync()).Theme);
    }

    [Theory]
    [InlineData("connections.json", "{broken")]
    [InlineData("known-hosts.json", "{\"legacy.test:22\":null}")]
    [InlineData("appearance.json", "{\"Theme\":9,\"FontSize\":18}")]
    [InlineData("language.json", "{\"Language\":\"fr-FR\"}")]
    public async Task InvalidLegacyFilePreventsTheWholeMigration(string filename, string content)
    {
        await WriteLegacyAsync();
        await File.WriteAllTextAsync(Path.Combine(Legacy, filename), content);
        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await Assert.ThrowsAnyAsync<Exception>(() => storage.MigrateLegacyAsync(Legacy));
        Assert.False(Directory.Exists(storage.ConfigDirectory));
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(Legacy, filename)));
    }

    [Fact]
    public async Task ExistingConfigurationWinsWithoutMixingInLegacyProfiles()
    {
        await WriteLegacyAsync();
        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await new PreferencesStore(storage.ConfigDirectory).SaveAsync(new() { Theme = "light" });
        await storage.MigrateLegacyAsync(Legacy);
        Assert.Equal("light", (await new PreferencesStore(storage.ConfigDirectory).LoadAsync()).Theme);
        Assert.False(File.Exists(Path.Combine(storage.ConfigDirectory, "connections.json")));
        Assert.False(File.Exists(Path.Combine(storage.ConfigDirectory, "known-hosts.json")));
    }

    [Fact]
    public async Task NonDefaultOrNonReleaseStorageNeverMigratesLegacyUserData()
    {
        await WriteLegacyAsync();
        Directory.CreateDirectory(Executable);
        var debug = AppStorage.Resolve(Executable, LocalAppData, [], true);
        var otherProfile = AppStorage.Resolve(Executable, LocalAppData, ["--profile=other"], false);
        var custom = AppStorage.Resolve(Executable, LocalAppData, ["--data-dir=" + Path.Combine(_directory, "custom")], false);
        var test = AppStorage.ForTest(Path.Combine(_directory, "test"));
        File.WriteAllText(Path.Combine(Executable, "portable.flag"), "");
        var portable = AppStorage.Resolve(Executable, LocalAppData, [], false);
        foreach (var storage in new[] { debug, otherProfile, custom, test, portable })
        {
            await storage.MigrateLegacyAsync(Legacy);
            Assert.False(Directory.Exists(storage.ConfigDirectory));
        }
        Assert.Equal("test", test.Mode);
        Assert.Equal(Path.Combine(_directory, "test"), test.RootDirectory);
    }

    [Fact]
    public async Task ModernTerminalSshDpapiProfileMigratesEncryptedDataIntoMicaShell()
    {
        var oldConfig = Path.Combine(Legacy, "profiles", "work", "config");
        var profile = new ConnectionProfile { Name = "prod-sg", Host = "sg.example.com", Username = "ubuntu" };
        using (var oldVault = new ConfigVault(oldConfig))
        {
            await new ProfileStore(oldConfig, oldVault).SaveAsync([profile]);
            await new KnownHostsStore(oldConfig, oldVault).TrustAsync("sg.example.com", 22, "ssh-ed25519", "SHA256:modern");
            await new CredentialStore(oldConfig, oldVault).SaveAsync(profile.Id, new SavedCredential("pw-123", "kp-456", "-----BEGIN OPENSSH PRIVATE KEY-----\ntest\n-----END OPENSSH PRIVATE KEY-----"));
            await new PreferencesStore(oldConfig).SaveAsync(new() { Language = "zh-CN", FontSize = 16 });
        }

        var storage = AppStorage.Resolve(Executable, LocalAppData, ["--profile", "work"], false);
        await storage.MigrateLegacyAsync(Legacy);

        using var migratedVault = new ConfigVault(storage.ConfigDirectory);
        var migratedProfiles = await new ProfileStore(storage.ConfigDirectory, migratedVault).LoadAsync();
        Assert.Single(migratedProfiles);
        Assert.Equal("prod-sg", migratedProfiles[0].Name);
        Assert.Equal("SHA256:modern", await new KnownHostsStore(storage.ConfigDirectory, migratedVault).GetFingerprintAsync("sg.example.com", 22));
        var cred = await new CredentialStore(storage.ConfigDirectory, migratedVault).GetAsync(profile.Id);
        Assert.NotNull(cred);
        Assert.Equal("pw-123", cred!.Password);
        Assert.Equal("kp-456", cred.KeyPassphrase);
        Assert.Contains("BEGIN OPENSSH PRIVATE KEY", cred.PrivateKeyContent);
        var prefs = await new PreferencesStore(storage.ConfigDirectory).LoadAsync();
        Assert.Equal("zh-CN", prefs.Language);
        Assert.Equal(16, prefs.FontSize);
        Assert.True(File.Exists(Path.Combine(oldConfig, "connections.json")));
    }

    [Fact]
    public async Task ModernTerminalSshMasterPasswordProfileMigratesWithoutRequiringUnlock()
    {
        var oldConfig = Path.Combine(Legacy, "profiles", "default", "config");
        var profile = new ConnectionProfile { Name = "vault-host", Host = "vault.example.com", Username = "root" };
        using (var oldVault = new ConfigVault(oldConfig))
        {
            await oldVault.SetMasterPasswordAsync("micashell-master-99");
            await new ProfileStore(oldConfig, oldVault).SaveAsync([profile]);
            await new CredentialStore(oldConfig, oldVault).SaveAsync(profile.Id, new SavedCredential("top-secret", "", ""));
            await new PreferencesStore(oldConfig).SaveAsync(new() { Theme = "light" });
        }

        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await storage.MigrateLegacyAsync(Legacy);

        using var newVault = new ConfigVault(storage.ConfigDirectory);
        Assert.True(newVault.RequiresPassphrase);
        Assert.False(newVault.IsUnlocked);
        Assert.True(await newVault.TryUnlockAsync("micashell-master-99"));
        var migrated = await new ProfileStore(storage.ConfigDirectory, newVault).LoadAsync();
        Assert.Single(migrated);
        Assert.Equal("vault-host", migrated[0].Name);
        var cred = await new CredentialStore(storage.ConfigDirectory, newVault).GetAsync(profile.Id);
        Assert.Equal("top-secret", cred?.Password);
        Assert.Equal("light", (await new PreferencesStore(storage.ConfigDirectory).LoadAsync()).Theme);
    }

    [Theory]
    [InlineData(".vault-rotation")]
    [InlineData(".profile-transaction")]
    public async Task ModernMigrationRejectsUnfinishedCommitWithoutActivatingDestinationOrChangingSource(string pendingName)
    {
        var oldConfig = Path.Combine(Legacy, "profiles", "default", "config");
        var profile = new ConnectionProfile { Name = "synthetic", Host = "fixture.invalid", Username = "old-user", HasSavedCredential = true };
        using (var vault = new ConfigVault(oldConfig))
        {
            var repository = new ProfileRepository(oldConfig, vault);
            await repository.UpsertAsync(profile, new("synthetic-secret", ""), null);
            using var held = new FileStream(Path.Combine(oldConfig, "credentials.vault"), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (pendingName == ".vault-rotation")
                await Assert.ThrowsAsync<IOException>(() => vault.SetMasterPasswordAsync("synthetic-master"));
            else
            {
                var updated = profile.Clone(); updated.Username = "new-user";
                await Assert.ThrowsAsync<ConfigCommitPendingException>(() => repository.UpsertAsync(updated, new("synthetic-new-secret", ""), profile));
            }
        }
        var originalBytes = Directory.GetFiles(oldConfig, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(oldConfig, path), File.ReadAllBytes);
        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.MigrateLegacyAsync(Legacy));
        Assert.False(Directory.Exists(storage.ConfigDirectory));
        foreach (var (path, bytes) in originalBytes)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(oldConfig, path)));
        Assert.True(Directory.Exists(Path.Combine(oldConfig, pendingName)));
        using var recovered = new ConfigVault(oldConfig);
        if (pendingName == ".vault-rotation") Assert.True(await recovered.TryUnlockAsync("synthetic-master"));
        var original = Assert.Single(await new ProfileRepository(oldConfig, recovered).LoadAsync());
        var restarted = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await restarted.MigrateLegacyAsync(Legacy);
        using var migrated = new ConfigVault(restarted.ConfigDirectory);
        if (pendingName == ".vault-rotation") Assert.True(await migrated.TryUnlockAsync("synthetic-master"));
        Assert.Equal(original.Username, Assert.Single(await new ProfileRepository(restarted.ConfigDirectory, migrated).LoadAsync()).Username);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLegacyVaultKeyPreservesBothLocationsAndCanBeRestored(bool perProfile)
    {
        var source = perProfile ? Path.Combine(Legacy, "profiles", "default", "config") : Legacy;
        var profile = new ConnectionProfile { Name = "cold-host", Host = "fixture.invalid", Username = "alice" };
        using (var vault = new ConfigVault(source))
            await new ProfileStore(source, vault).SaveAsync([profile]);
        var key = Path.Combine(source, "vault-key.json");
        var connections = Path.Combine(source, "connections.json");
        var originalKey = await File.ReadAllBytesAsync(key);
        var originalHosts = await File.ReadAllBytesAsync(connections);
        File.Delete(key);
        var storage = AppStorage.Resolve(Executable, LocalAppData, [], false);
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.MigrateLegacyAsync(Legacy));
        Assert.False(File.Exists(key));
        Assert.False(Directory.Exists(storage.ConfigDirectory));
        Assert.Equal(originalHosts, await File.ReadAllBytesAsync(connections));

        await File.WriteAllBytesAsync(key, originalKey);
        await storage.MigrateLegacyAsync(Legacy);
        using var reopened = new ConfigVault(storage.ConfigDirectory);
        Assert.Equal(profile.Id, Assert.Single(await new ProfileRepository(storage.ConfigDirectory, reopened).LoadAsync()).Id);
    }

    private async Task WriteLegacyAsync()
    {
        Directory.CreateDirectory(Legacy);
        await new ProfileStore(Legacy).SaveAsync([new() { Name = "legacy", Host = "legacy.test", Username = "user" }]);
        await new KnownHostsStore(Legacy).TrustAsync("legacy.test", 22, "ssh-ed25519", "SHA256:legacy");
        await File.WriteAllTextAsync(Path.Combine(Legacy, "appearance.json"), "{\"Theme\":2,\"FontSize\":18}");
        await File.WriteAllTextAsync(Path.Combine(Legacy, "language.json"), "{\"Language\":\"zh-CN\"}");
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
