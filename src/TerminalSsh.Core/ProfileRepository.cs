using System.Text.Json;

namespace TerminalSsh.Core;

public sealed record SavedConnection(ConnectionProfile Profile, SavedCredential? Credential);

/// <summary>Changes a saved host and its credential as one recoverable encrypted snapshot.</summary>
public sealed class ProfileRepository
{
    private readonly ConfigVault _vault;

    public ProfileRepository(string directory, ConfigVault? vault = null)
    {
        var full = Path.GetFullPath(directory);
        if (vault is not null && !string.Equals(full, vault.ConfigDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The profile repository and vault must use the same configuration directory.");
        _vault = vault ?? ConfigVault.ForDirectory(full);
    }

    /// <summary>Completes a pending commit before returning the authoritative saved hosts.</summary>
    public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken ct = default) =>
        _vault.AccessProfilesAsync(null, CopyProfiles, ct);

    public Task<SavedConnection> ReadConnectionAsync(ConnectionProfile expected, CancellationToken ct = default)
    {
        var baseline = expected.Clone();
        return _vault.AccessProfilesAsync(null, (profiles, secrets) =>
        {
            var current = profiles.Find(profile => profile.Id == baseline.Id);
            RequireExpected(current, baseline);
            return new SavedConnection(current!.Clone(), secrets.GetValueOrDefault(baseline.Id));
        }, ct);
    }

    private static IReadOnlyList<ConnectionProfile> CopyProfiles(List<ConnectionProfile> profiles, Dictionary<string, SavedCredential> _)
        => profiles.Select(profile => profile.Clone()).ToArray();

    /// <summary>Null credential removes saved secrets; null expectedProfile creates a new host.</summary>
    public Task<IReadOnlyList<ConnectionProfile>> UpsertAsync(ConnectionProfile updated, SavedCredential? credential,
        ConnectionProfile? expectedProfile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var snapshot = updated.Clone();
        var expected = expectedProfile?.Clone();
        if (snapshot.Validate() is { } error) throw new InvalidDataException(error);
        if (snapshot.HasSavedCredential != (credential?.HasAnySecret == true) ||
            snapshot.HasVaultPrivateKey != !string.IsNullOrEmpty(credential?.PrivateKeyContent))
            throw new InvalidDataException(CoreText.Get("The host's credential flags do not match its saved secrets.", "主机的凭据标记与要保存的凭据不一致。"));
        return _vault.AccessProfilesAsync((profiles, secrets) =>
        {
            var index = profiles.FindIndex(profile => profile.Id == snapshot.Id);
            RequireExpected(index >= 0 ? profiles[index] : null, expected);
            snapshot.CredentialRevision = index >= 0 ? profiles[index].CredentialRevision : 0;
            if (index >= 0 && secrets.GetValueOrDefault(snapshot.Id) != credential)
                snapshot.CredentialRevision++;
            if (index < 0) profiles.Add(snapshot);
            else profiles[index] = snapshot;
            if (credential?.HasAnySecret == true) secrets[snapshot.Id] = credential;
            else secrets.Remove(snapshot.Id);
        }, CopyProfiles, ct);
    }

    public Task<IReadOnlyList<ConnectionProfile>> SaveAuthenticationAsync(SavedConnection expected,
        ConnectionProfile authenticated, Credentials credentials, CancellationToken ct = default)
    {
        var baseline = expected.Profile.Clone();
        var update = authenticated.Clone();
        if (update.Id != baseline.Id || update.Host != baseline.Host || update.Port != baseline.Port)
            throw new ProfileConflictException(CoreText.Get("The saved host endpoint changed.", "已保存的主机地址已更改。"));
        var saved = new SavedCredential(credentials.Password, credentials.KeyPassphrase, credentials.PrivateKeyContent);
        if (update.HasVaultPrivateKey != !string.IsNullOrEmpty(saved.PrivateKeyContent))
            throw new InvalidDataException(CoreText.Get("The private key source does not match the authenticated key.", "私钥来源与已认证的密钥不一致。"));
        return _vault.AccessProfilesAsync((profiles, secrets) =>
        {
            var current = profiles.Find(profile => profile.Id == baseline.Id);
            if (current is null || current.CredentialRevision != baseline.CredentialRevision ||
                current.Host != baseline.Host || current.Port != baseline.Port ||
                current.Username != baseline.Username || current.Authentication != baseline.Authentication ||
                current.PrivateKeyPath != baseline.PrivateKeyPath || current.HasVaultPrivateKey != baseline.HasVaultPrivateKey ||
                current.HasSavedCredential != baseline.HasSavedCredential || secrets.GetValueOrDefault(baseline.Id) != expected.Credential)
                throw new ProfileConflictException(CoreText.Get(
                    "The saved authentication changed while connecting. Your latest saved settings were preserved.",
                    "连接期间已保存的认证信息已更改，已保留最新设置。"));
            current.Username = update.Username;
            current.Authentication = update.Authentication;
            current.PrivateKeyPath = update.PrivateKeyPath;
            current.HasVaultPrivateKey = update.HasVaultPrivateKey;
            current.HasSavedCredential = saved.HasAnySecret;
            current.CredentialRevision++;
            if (saved.HasAnySecret) secrets[current.Id] = saved;
            else secrets.Remove(current.Id);
        }, CopyProfiles, ct);
    }

    public Task<IReadOnlyList<ConnectionProfile>> DeleteAsync(string id, ConnectionProfile expectedProfile,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(expectedProfile);
        var expected = expectedProfile.Clone();
        if (id != expected.Id) throw new ArgumentException("The expected profile must match the deleted host.");
        return _vault.AccessProfilesAsync((profiles, secrets) =>
        {
            var index = profiles.FindIndex(profile => profile.Id == id);
            RequireExpected(index >= 0 ? profiles[index] : null, expected);
            profiles.RemoveAt(index);
            secrets.Remove(id);
        }, CopyProfiles, ct);
    }

    public Task<IReadOnlyList<ConnectionProfile>> ClearSavedCredentialsAsync(CancellationToken ct = default) =>
        _vault.AccessProfilesAsync((profiles, secrets) =>
        {
            secrets.Clear();
            foreach (var profile in profiles)
            {
                profile.CredentialRevision++;
                profile.HasSavedCredential = false;
                if (profile.HasVaultPrivateKey && string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
                    profile.Authentication = AuthenticationKind.Password;
                profile.HasVaultPrivateKey = false;
            }
        }, CopyProfiles, ct);

    private static void RequireExpected(ConnectionProfile? current, ConnectionProfile? expected)
    {
        if (current is null && expected is null) return;
        if (current is null || expected is null ||
            JsonSerializer.Serialize(current, JsonStorage.Options) != JsonSerializer.Serialize(expected, JsonStorage.Options))
            throw new ProfileConflictException(CoreText.Get(
                "This host changed or was deleted. Reload the saved hosts before applying these changes.",
                "此主机已更改或删除，请重新加载主机列表后再应用修改。"));
    }
}

public sealed class ProfileConflictException(string message) : InvalidOperationException(message);
public sealed class ConfigCommitPendingException(string message, Exception innerException) : IOException(message, innerException);
