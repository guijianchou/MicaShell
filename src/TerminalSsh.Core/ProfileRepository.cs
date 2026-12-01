using System.Text.Json;

namespace TerminalSsh.Core;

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
        _vault.AccessProfilesAsync(null, ct);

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
            if (index < 0) profiles.Add(snapshot);
            else profiles[index] = snapshot;
            if (credential?.HasAnySecret == true) secrets[snapshot.Id] = credential;
            else secrets.Remove(snapshot.Id);
        }, ct);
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
        }, ct);
    }

    public Task<IReadOnlyList<ConnectionProfile>> ClearSavedCredentialsAsync(CancellationToken ct = default) =>
        _vault.AccessProfilesAsync((profiles, secrets) =>
        {
            secrets.Clear();
            foreach (var profile in profiles)
            {
                profile.HasSavedCredential = false;
                if (profile.HasVaultPrivateKey && string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
                    profile.Authentication = AuthenticationKind.Password;
                profile.HasVaultPrivateKey = false;
            }
        }, ct);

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
