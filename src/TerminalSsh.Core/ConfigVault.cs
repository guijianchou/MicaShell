using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerminalSsh.Core;

public enum VaultProtectionMode
{
    Dpapi,
    Passphrase
}

public sealed record SavedCredential(string Password, string KeyPassphrase, string PrivateKeyContent = "")
{
    public bool HasAnySecret =>
        !string.IsNullOrEmpty(Password) ||
        !string.IsNullOrEmpty(KeyPassphrase) ||
        !string.IsNullOrEmpty(PrivateKeyContent);

    public override string ToString() => "SavedCredential { [redacted] }";
}

/// <summary>
/// Authenticated AES-256-GCM encryption layer for sensitive files inside a profile's config directory.
/// Uses a random 256-bit Data Encryption Key (DEK) wrapped either by Windows DPAPI (CurrentUser,
/// default zero-friction mode) or by a user Master Password via PBKDF2-HMAC-SHA256 (600,000 iterations)
/// to block even other processes running under the same Windows account.
/// </summary>
public sealed class ConfigVault : IDisposable
{
    private const string EnvelopeFormat = "terminal-ssh-encrypted";
    private const int EnvelopeVersion = 1;
    private const string KeyAlgorithm = "AES-256-GCM";
    private const string KeyFileName = "vault-key.json";
    private const string PendingRotationName = ".vault-rotation";
    internal const string PendingProfileTransactionName = ".profile-transaction";
    private static readonly string[] SensitiveFileNames = ["connections.json", "known-hosts.json", "credentials.vault"];
    private const int DekLength = 32;
    private const int SaltLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    internal const int Pbkdf2Iterations = 600_000;

    private static readonly ConcurrentDictionary<string, ConfigVault> SharedVaults = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _directory;
    private readonly string _keyPath;
    private readonly SemaphoreSlim _gate;
    private byte[]? _dek;
    private string? _keyIdentity;
    private VaultProtectionMode _mode = VaultProtectionMode.Dpapi;
    private bool _disposed;

    public string ConfigDirectory => _directory;

    public ConfigVault(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        _directory = Path.GetFullPath(configDirectory);
        _keyPath = Path.Combine(_directory, KeyFileName);
        // Independent vault instances for the same directory must coordinate recovery and key changes.
        _gate = JsonStorage.Gate(_keyPath);
    }

    public static ConfigVault ForDirectory(string configDirectory)
    {
        var full = Path.GetFullPath(configDirectory);
        return SharedVaults.GetOrAdd(full, static path => new ConfigVault(path));
    }

    internal static void ReleaseSharedForTest(string configDirectory)
    {
        if (SharedVaults.TryRemove(Path.GetFullPath(configDirectory), out var vault))
            vault.Dispose();
    }

    public VaultProtectionMode ProtectionMode
    {
        get
        {
            _gate.Wait();
            try
            {
                RecoverPendingCoreAsync().GetAwaiter().GetResult();
                RefreshModeFromDisk();
                return _mode;
            }
            finally { _gate.Release(); }
        }
    }

    public bool RequiresPassphrase => ProtectionMode == VaultProtectionMode.Passphrase;
    public bool IsUnlocked => _dek is not null;

    private void RefreshModeFromDisk()
    {
        if (!File.Exists(_keyPath))
        {
            _mode = VaultProtectionMode.Dpapi;
            return;
        }
        try
        {
            var doc = JsonSerializer.Deserialize<VaultKeyDocument>(File.ReadAllBytes(_keyPath), JsonStorage.Options);
            if (doc?.Mode == "passphrase") _mode = VaultProtectionMode.Passphrase;
            else if (doc?.Mode == "dpapi") _mode = VaultProtectionMode.Dpapi;
        }
        catch { /* Corrupted key file is surfaced cleanly when unlocking or reading. */ }
    }

    public async Task<bool> TryUnlockAsync(string passphrase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(passphrase);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RecoverPendingCoreAsync().ConfigureAwait(false);
            if (!File.Exists(_keyPath)) return false;
            var doc = await ReadKeyDocumentAsync().ConfigureAwait(false);
            if (doc.Mode != "passphrase")
            {
                await EnsureUnlockedCoreAsync().ConfigureAwait(false);
                return true;
            }
            var salt = Convert.FromBase64String(doc.Salt ?? "");
            var nonce = Convert.FromBase64String(doc.Nonce ?? "");
            var ciphertext = Convert.FromBase64String(doc.Ciphertext ?? "");
            var tag = Convert.FromBase64String(doc.Tag ?? "");
            if (salt.Length < 16 || nonce.Length != NonceLength || ciphertext.Length != DekLength || tag.Length != TagLength || doc.Iterations < 100_000)
                throw new InvalidDataException(CoreText.Get("The vault key metadata is invalid. Original files were preserved.", "保险库密钥元数据无效。原文件已保留。"));

            var passwordBytes = Encoding.UTF8.GetBytes(passphrase);
            var kek = new byte[DekLength];
            var dek = new byte[DekLength];
            try
            {
                Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, kek, doc.Iterations, HashAlgorithmName.SHA256);
                using var aes = new AesGcm(kek, TagLength);
                var aad = Encoding.UTF8.GetBytes("TerminalSsh.VaultKey.v1:passphrase");
                aes.Decrypt(nonce, ciphertext, tag, dek, aad);
                ReplaceDek(dek);
                _keyIdentity = KeyIdentity(doc);
                _mode = VaultProtectionMode.Passphrase;
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                CryptographicOperations.ZeroMemory(dek);
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
                CryptographicOperations.ZeroMemory(kek);
            }
        }
        finally { _gate.Release(); }
    }

    public void Lock()
    {
        if (_disposed) return;
        _gate.Wait();
        try { ClearDek(); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Enables or changes the Master Password, rotating to a fresh 256-bit DEK and atomically
    /// re-encrypting all known sensitive config files so any previously copied DPAPI/passphrase key blob
    /// cannot decrypt future data.
    /// </summary>
    public async Task SetMasterPasswordAsync(string newPassphrase, string? currentPassphrase = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(newPassphrase) || newPassphrase.Length < 6)
            throw new ArgumentException(CoreText.Get("Master password must be at least 6 characters.", "主密码长度至少为 6 个字符。"));

        var fileGates = await AcquireSensitiveFileGatesAsync().ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await RecoverPendingCoreAsync().ConfigureAwait(false);
                if (File.Exists(_keyPath))
                {
                    var existing = await ReadKeyDocumentAsync().ConfigureAwait(false);
                    if (existing.Mode == "passphrase")
                    {
                        if (string.IsNullOrEmpty(currentPassphrase))
                            throw new UnauthorizedAccessException(CoreText.Get("Enter the current master password to change it.", "请输入当前主密码以进行修改。"));
                        if (!VerifyPassphraseAgainstDoc(existing, currentPassphrase))
                            throw new UnauthorizedAccessException(CoreText.Get("The current master password is incorrect.", "当前主密码不正确。"));
                    }
                }
                var oldDek = await EnsureUnlockedCoreAsync().ConfigureAwait(false);
                await RotateVaultCoreAsync(oldDek, VaultProtectionMode.Passphrase, newPassphrase).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        finally { ReleaseSensitiveFileGates(fileGates); }
    }

    /// <summary>
    /// Removes the Master Password and switches back to Windows DPAPI (CurrentUser) protection,
    /// rotating to a fresh DEK and re-encrypting all sensitive config files.
    /// </summary>
    public async Task RemoveMasterPasswordAsync(string currentPassphrase)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(currentPassphrase))
            throw new UnauthorizedAccessException(CoreText.Get("Enter the current master password.", "请输入当前主密码。"));

        var fileGates = await AcquireSensitiveFileGatesAsync().ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await RecoverPendingCoreAsync().ConfigureAwait(false);
                if (!File.Exists(_keyPath))
                {
                    _mode = VaultProtectionMode.Dpapi;
                    return;
                }
                var existing = await ReadKeyDocumentAsync().ConfigureAwait(false);
                if (existing.Mode != "passphrase")
                {
                    _mode = VaultProtectionMode.Dpapi;
                    return;
                }
                if (!VerifyPassphraseAgainstDoc(existing, currentPassphrase))
                    throw new UnauthorizedAccessException(CoreText.Get("The current master password is incorrect.", "当前主密码不正确。"));
                var oldDek = await EnsureUnlockedCoreAsync().ConfigureAwait(false);
                await RotateVaultCoreAsync(oldDek, VaultProtectionMode.Dpapi, passphrase: null).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        finally { ReleaseSensitiveFileGates(fileGates); }
    }

    internal async Task<(T? Value, bool WasPlaintext)> ReadEncryptedJsonAsync<T>(string path, string purpose)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RecoverPendingCoreAsync().ConfigureAwait(false);
            return await ReadEncryptedJsonCoreAsync<T>(path, purpose).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    // The caller holds the directory-wide vault gate for the complete snapshot.
    private async Task<(T? Value, bool WasPlaintext)> ReadEncryptedJsonCoreAsync<T>(string path, string purpose)
    {
        if (!File.Exists(path)) return (default, false);
        var raw = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var root = JsonSerializer.Deserialize<JsonElement>(raw, JsonStorage.Options);
        if (IsEncryptedEnvelope(root))
        {
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(raw, JsonStorage.Options)
                ?? throw new InvalidDataException(CoreText.Get("The encrypted configuration is empty. The original file was preserved.", "加密配置文件内容为空。原文件已保留。"));
            if (envelope.Version != EnvelopeVersion || envelope.Alg != KeyAlgorithm || envelope.Purpose != purpose)
                throw new InvalidDataException(CoreText.Get("The encrypted configuration header does not match this file. The original file was preserved.", "加密配置头与当前文件不匹配。原文件已保留。"));

            var plaintext = DecryptBytes(envelope, await EnsureUnlockedCoreAsync(createIfMissing: false).ConfigureAwait(false), purpose);
            try
            {
                var value = JsonSerializer.Deserialize<T>(plaintext, JsonStorage.Options)
                    ?? throw new InvalidDataException(CoreText.Get("The configuration is empty. The original file was preserved.", "配置文件内容为空。原文件已保留。"));
                return (value, false);
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }

        // Legacy plaintext JSON: deserialize cleanly so callers can validate and auto-upgrade on disk.
        var legacy = JsonSerializer.Deserialize<T>(raw, JsonStorage.Options)
            ?? throw new InvalidDataException(CoreText.Get("The configuration is empty. The original file was preserved.", "配置文件内容为空。原文件已保留。"));
        return (legacy, true);
    }

    internal async Task WriteEncryptedJsonAsync<T>(string path, T data, string purpose)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[]? plaintext = null;
        try
        {
            plaintext = JsonSerializer.SerializeToUtf8Bytes(data, JsonStorage.Options);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await RecoverPendingCoreAsync().ConfigureAwait(false);
                var dek = await EnsureUnlockedCoreAsync().ConfigureAwait(false);
                var envelope = EncryptBytes(plaintext, dek, purpose);
                await JsonStorage.WriteAsync(path, envelope).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal async Task RecoverAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RecoverPendingCoreAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<T> AccessProfilesAsync<T>(
        Action<List<ConnectionProfile>, Dictionary<string, SavedCredential>>? mutation,
        Func<List<ConnectionProfile>, Dictionary<string, SavedCredential>, T> select, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fileGates = await AcquireSensitiveFileGatesAsync(ct).ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // A pending commit always completes before another snapshot can be read or changed.
                // Callers must compare their expected profile to this recovered, authoritative state.
                await RecoverPendingCoreAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var (profiles, plaintextProfiles) = await ReadEncryptedJsonCoreAsync<List<ConnectionProfile>>(
                    Path.Combine(_directory, "connections.json"), "connections").ConfigureAwait(false);
                var (credentials, plaintextCredentials) = await ReadEncryptedJsonCoreAsync<Dictionary<string, SavedCredential>>(
                    Path.Combine(_directory, "credentials.vault"), "credentials").ConfigureAwait(false);
                profiles ??= [];
                credentials ??= new(StringComparer.Ordinal);
                ProfileStore.Validate(profiles);
                ValidateCredentialMap(credentials);
                if (mutation is not null)
                {
                    mutation(profiles, credentials);
                    ProfileStore.Validate(profiles);
                    ValidateCredentialMap(credentials);
                }
                if (mutation is not null || plaintextProfiles || plaintextCredentials)
                {
                    ct.ThrowIfCancellationRequested();
                    await CommitProfilesCoreAsync(profiles, credentials, ct).ConfigureAwait(false);
                }
                return select(profiles, credentials);
            }
            finally { _gate.Release(); }
        }
        finally { ReleaseSensitiveFileGates(fileGates); }
    }

    private static void ValidateCredentialMap(Dictionary<string, SavedCredential> credentials)
    {
        if (credentials.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
            throw new InvalidDataException(CoreText.Get("The credential store contains an invalid entry. Original files were preserved.", "凭据存储包含无效项，原文件已保留。"));
    }

    private async Task CommitProfilesCoreAsync(List<ConnectionProfile> profiles,
        Dictionary<string, SavedCredential> credentials, CancellationToken ct)
    {
        var stage = Path.Combine(_directory, ".profile-transaction-staging-" + Guid.NewGuid().ToString("N"));
        var pending = Path.Combine(_directory, PendingProfileTransactionName);
        var published = false;
        try
        {
            var dek = await EnsureUnlockedCoreAsync().ConfigureAwait(false);
            var manifest = new RotationManifest { KeyIdentity = _keyIdentity };
            Directory.CreateDirectory(stage);
            await StageEncryptedProfileFileAsync(stage, "connections.json", "connections", profiles, dek, manifest).ConfigureAwait(false);
            await StageEncryptedProfileFileAsync(stage, "credentials.vault", "credentials", credentials, dek, manifest).ConfigureAwait(false);
            await WriteTempJsonAsync(Path.Combine(stage, "manifest.json"), manifest).ConfigureAwait(false);
            // Cancellation is safe until this rename. After publication the complete new
            // generation must finish, regardless of a dialog/window cancellation token.
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, pending);
            published = true;
            await RecoverProfileTransactionCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (published && ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigCommitPendingException(CoreText.Get(
                "The profile update is pending. Close applications holding configuration files, then reload the workspace to complete recovery before making further changes.",
                "主机配置更新尚待完成。请关闭占用配置文件的程序，然后重新加载工作区完成恢复后再继续修改。"), ex);
        }
        finally { if (!published) TryDeleteRotationDirectory(stage); }
    }

    private static async Task StageEncryptedProfileFileAsync<T>(string stage, string name, string purpose,
        T value, byte[] dek, RotationManifest manifest)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value, JsonStorage.Options);
        try { await StageRotationFileAsync(stage, name, EncryptBytes(plaintext, dek, purpose), manifest).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private async Task RecoverPendingCoreAsync()
    {
        if (Directory.Exists(Path.Combine(_directory, PendingRotationName)) &&
            Directory.Exists(Path.Combine(_directory, PendingProfileTransactionName)))
            throw new InvalidDataException(CoreText.Get("Conflicting pending configuration updates were found. Recovery files were preserved.", "发现冲突的待完成配置更新，恢复文件已保留。"));
        await RecoverRotationCoreAsync().ConfigureAwait(false);
        await RecoverProfileTransactionCoreAsync().ConfigureAwait(false);
    }

    private async Task RecoverProfileTransactionCoreAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pending = Path.Combine(_directory, PendingProfileTransactionName);
        if (!Directory.Exists(pending)) return;
        var manifest = JsonSerializer.Deserialize<RotationManifest>(
            await File.ReadAllBytesAsync(Path.Combine(pending, "manifest.json")).ConfigureAwait(false), JsonStorage.Options);
        if (manifest?.Version != 1 || manifest.Files is null || manifest.Files.Count != 2 ||
            !manifest.Files.ContainsKey("connections.json") || !manifest.Files.ContainsKey("credentials.vault") ||
            string.IsNullOrEmpty(manifest.KeyIdentity) ||
            !string.Equals(manifest.KeyIdentity, KeyIdentity(await ReadKeyDocumentAsync().ConfigureAwait(false)), StringComparison.Ordinal))
            throw new InvalidDataException(CoreText.Get("The pending profile update is invalid. Recovery files were preserved.", "待完成的主机配置更新无效，恢复文件已保留。"));

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, expectedHash) in manifest.Files)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(pending, name)).ConfigureAwait(false);
            if (!string.Equals(expectedHash, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.Ordinal))
                throw new InvalidDataException(CoreText.Get("A pending profile update file is damaged. Recovery files were preserved.", "待完成的主机配置更新文件已损坏，恢复文件已保留。"));
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(bytes, JsonStorage.Options);
            if (envelope is null || envelope.Format != EnvelopeFormat || envelope.Version != EnvelopeVersion ||
                envelope.Alg != KeyAlgorithm || envelope.Purpose != (name == "connections.json" ? "connections" : "credentials"))
                throw new InvalidDataException(CoreText.Get("A pending profile update header is invalid. Recovery files were preserved.", "待完成的主机配置更新头无效，恢复文件已保留。"));
            payloads.Add(name, bytes);
        }
        // Preserve full prepared copies until the commit is marked complete. Either file
        // can fail to replace; subsequent reads must replay both before exposing a snapshot.
        foreach (var name in new[] { "connections.json", "credentials.vault" })
            await JsonStorage.WriteBytesAsync(Path.Combine(_directory, name), payloads[name]).ConfigureAwait(false);
        var completed = Path.Combine(_directory, ".profile-transaction-completed-" + Guid.NewGuid().ToString("N"));
        Directory.Move(pending, completed);
        TryDeleteRotationDirectory(completed);
    }

    private async Task RotateVaultCoreAsync(byte[] oldDek, VaultProtectionMode targetMode, string? passphrase)
    {
        var files = new (string Path, string Purpose)[]
        {
            (Path.Combine(_directory, "connections.json"), "connections"),
            (Path.Combine(_directory, "known-hosts.json"), "known-hosts"),
            (Path.Combine(_directory, "credentials.vault"), "credentials")
        };

        var decryptedPayloads = new List<(string Path, string Purpose, byte[] Plaintext)>();
        var newDek = RandomNumberGenerator.GetBytes(DekLength);
        var stage = Path.Combine(_directory, ".vault-rotation-staging-" + Guid.NewGuid().ToString("N"));
        var pending = Path.Combine(_directory, PendingRotationName);
        var published = false;
        try
        {
            // 1. Decrypt all existing sensitive config files with the old DEK (or read legacy plaintext).
            foreach (var (filePath, purpose) in files)
            {
                if (!File.Exists(filePath)) continue;
                var raw = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                byte[] plaintext;
                if (IsEncryptedEnvelope(doc.RootElement))
                {
                    var env = JsonSerializer.Deserialize<EncryptedEnvelope>(raw, JsonStorage.Options)
                        ?? throw new InvalidDataException(CoreText.Get("The encrypted configuration is empty.", "加密配置文件为空。"));
                    if (env.Purpose != purpose)
                        throw new InvalidDataException(CoreText.Get("Encrypted file purpose mismatch.", "加密文件用途不匹配。"));
                    plaintext = DecryptBytes(env, oldDek, purpose);
                }
                else
                {
                    plaintext = raw;
                }
                decryptedPayloads.Add((filePath, purpose, plaintext));
            }

            // Stage a complete, flushed replacement generation before publishing its commit intent.
            var newKeyDoc = targetMode == VaultProtectionMode.Passphrase
                ? WrapDekWithPassphrase(newDek, passphrase!)
                : WrapDekWithDpapi(newDek);
            Directory.CreateDirectory(stage);
            var manifest = new RotationManifest();
            await StageRotationFileAsync(stage, KeyFileName, newKeyDoc, manifest).ConfigureAwait(false);
            foreach (var (filePath, purpose, plaintext) in decryptedPayloads)
            {
                var env = EncryptBytes(plaintext, newDek, purpose);
                await StageRotationFileAsync(stage, Path.GetFileName(filePath), env, manifest).ConfigureAwait(false);
            }
            await WriteTempJsonAsync(Path.Combine(stage, "manifest.json"), manifest).ConfigureAwait(false);

            // Directory rename publishes the complete intent atomically. After this point recovery
            // always rolls forward, using ciphertext copies and the NEW wrapped key only.
            Directory.Move(stage, pending);
            published = true;
            await RecoverRotationCoreAsync().ConfigureAwait(false);
            ReplaceDek(newDek);
            _keyIdentity = KeyIdentity(newKeyDoc);
            newDek = null; // Ownership transferred to _dek
            _mode = targetMode;
        }
        catch (Exception ex) when (published && ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(CoreText.Get(
                "The vault update is pending. Close applications holding configuration files and retry. Recovery will complete the newly selected protection settings; if a master password was set, use the new password.",
                "保险库更新尚待完成。请关闭占用配置文件的程序后重试。恢复时将完成新选择的保护设置；如果设置了主密码，请使用新密码。"), ex);
        }
        finally
        {
            if (newDek is not null) CryptographicOperations.ZeroMemory(newDek);
            foreach (var (_, _, plaintext) in decryptedPayloads) CryptographicOperations.ZeroMemory(plaintext);
            // A published pending generation must survive both an I/O error and process termination.
            if (!published) TryDeleteRotationDirectory(stage);
        }
    }

    private async Task<SemaphoreSlim[]> AcquireSensitiveFileGatesAsync(CancellationToken ct = default)
    {
        var gates = SensitiveFileNames.Select(name => JsonStorage.Gate(Path.Combine(_directory, name))).ToArray();
        var acquired = 0;
        try
        {
            // Stores take their file gate before the vault gate; rotation follows that same order.
            for (; acquired < gates.Length; acquired++) await gates[acquired].WaitAsync(ct).ConfigureAwait(false);
            return gates;
        }
        catch
        {
            for (var i = acquired - 1; i >= 0; i--) gates[i].Release();
            throw;
        }
    }

    private static void ReleaseSensitiveFileGates(SemaphoreSlim[] gates)
    {
        for (var i = gates.Length - 1; i >= 0; i--) gates[i].Release();
    }

    private static async Task StageRotationFileAsync<T>(string stage, string name, T data, RotationManifest manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonStorage.Options);
        await WriteTempBytesAsync(Path.Combine(stage, name), bytes).ConfigureAwait(false);
        manifest.Files[name] = Convert.ToHexString(SHA256.HashData(bytes));
    }

    private async Task RecoverRotationCoreAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pending = Path.Combine(_directory, PendingRotationName);
        if (!Directory.Exists(pending)) return;
        var manifest = JsonSerializer.Deserialize<RotationManifest>(
            await File.ReadAllBytesAsync(Path.Combine(pending, "manifest.json")).ConfigureAwait(false), JsonStorage.Options);
        if (manifest?.Version != 1 || manifest.Files is null || !manifest.Files.ContainsKey(KeyFileName) ||
            manifest.Files.Keys.Any(name => name != KeyFileName && !SensitiveFileNames.Contains(name, StringComparer.Ordinal)))
            throw new InvalidDataException(CoreText.Get("The pending vault update is invalid. Its recovery files were preserved.", "待完成的保险库更新无效。恢复文件已保留。"));

        // Verify the complete generation before replacing any live file. Retain these staged copies
        // until all replacements and the completion rename succeed, making recovery idempotent.
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, expectedHash) in manifest.Files)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(pending, name)).ConfigureAwait(false);
            if (!string.Equals(expectedHash, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.Ordinal))
                throw new InvalidDataException(CoreText.Get("A pending vault update file is damaged. Its recovery files were preserved.", "待完成的保险库更新文件已损坏。恢复文件已保留。"));
            payloads.Add(name, bytes);
        }
        foreach (var name in SensitiveFileNames)
            if (payloads.TryGetValue(name, out var bytes))
                await JsonStorage.WriteBytesAsync(Path.Combine(_directory, name), bytes).ConfigureAwait(false);
        await JsonStorage.WriteBytesAsync(_keyPath, payloads[KeyFileName]).ConfigureAwait(false);

        // A cleanup failure must never replay a completed snapshot over later user edits.
        var completed = Path.Combine(_directory, ".vault-rotation-completed-" + Guid.NewGuid().ToString("N"));
        Directory.Move(pending, completed);
        ClearDek();
        RefreshModeFromDisk();
        TryDeleteRotationDirectory(completed);
    }

    private static void TryDeleteRotationDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class RotationManifest
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
        public string? KeyIdentity { get; set; }
    }

    private async Task<byte[]> EnsureUnlockedCoreAsync(bool createIfMissing = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(_keyPath))
        {
            if (!createIfMissing || _dek is not null || await HasEncryptedFilesCoreAsync().ConfigureAwait(false))
                throw new InvalidDataException(CoreText.Get("The vault key file is missing. Original files were preserved.", "保险库密钥文件缺失。原文件已保留。"));
            // First-time initialization: create a DPAPI-protected random 256-bit DEK.
            var fresh = RandomNumberGenerator.GetBytes(DekLength);
            try
            {
                var doc = WrapDekWithDpapi(fresh);
                await JsonStorage.WriteAsync(_keyPath, doc).ConfigureAwait(false);
                ReplaceDek(fresh);
                _keyIdentity = KeyIdentity(doc);
                fresh = null;
                _mode = VaultProtectionMode.Dpapi;
                return _dek!;
            }
            finally
            {
                if (fresh is not null) CryptographicOperations.ZeroMemory(fresh);
            }
        }

        var existing = await ReadKeyDocumentAsync().ConfigureAwait(false);
        var identity = KeyIdentity(existing);
        if (_dek is not null && _keyIdentity == identity) return _dek;
        ClearDek();
        if (existing.Mode == "passphrase")
        {
            _mode = VaultProtectionMode.Passphrase;
            throw new VaultLockedException(CoreText.Get("Configuration is locked with a master password. Unlock it first.", "配置已由主密码加密锁定，请先解锁。"));
        }
        if (existing.Mode != "dpapi")
            throw new InvalidDataException(CoreText.Get("Unsupported vault protection mode. Original files were preserved.", "不支持的保险库保护模式。原文件已保留。"));

        var dek = UnwrapDekWithDpapi(existing);
        ReplaceDek(dek);
        _keyIdentity = identity;
        _mode = VaultProtectionMode.Dpapi;
        return _dek!;
    }

    // First writes may upgrade legacy plaintext, but must never initialize a new
    // key beside ciphertext belonging to an earlier vault.
    private async Task<bool> HasEncryptedFilesCoreAsync()
    {
        foreach (var name in SensitiveFileNames)
        {
            var path = Path.Combine(_directory, name);
            if (!File.Exists(path)) continue;
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            if (IsEncryptedEnvelope(document.RootElement)) return true;
        }
        return false;
    }

    private async Task<VaultKeyDocument> ReadKeyDocumentAsync()
    {
        var raw = await File.ReadAllBytesAsync(_keyPath).ConfigureAwait(false);
        return JsonSerializer.Deserialize<VaultKeyDocument>(raw, JsonStorage.Options)
            ?? throw new InvalidDataException(CoreText.Get("The vault key file is empty.", "保险库密钥文件为空。"));
    }

    private static string KeyIdentity(VaultKeyDocument document) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document, JsonStorage.Options)));

    private static bool VerifyPassphraseAgainstDoc(VaultKeyDocument doc, string passphrase)
    {
        var salt = Convert.FromBase64String(doc.Salt ?? "");
        var nonce = Convert.FromBase64String(doc.Nonce ?? "");
        var ciphertext = Convert.FromBase64String(doc.Ciphertext ?? "");
        var tag = Convert.FromBase64String(doc.Tag ?? "");
        if (salt.Length < 16 || nonce.Length != NonceLength || ciphertext.Length != DekLength || tag.Length != TagLength || doc.Iterations < 100_000)
            return false;
        var passwordBytes = Encoding.UTF8.GetBytes(passphrase);
        var kek = new byte[DekLength];
        var probe = new byte[DekLength];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, kek, doc.Iterations, HashAlgorithmName.SHA256);
            using var aes = new AesGcm(kek, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, probe, Encoding.UTF8.GetBytes("TerminalSsh.VaultKey.v1:passphrase"));
            return true;
        }
        catch (AuthenticationTagMismatchException) { return false; }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(probe);
        }
    }

    private static VaultKeyDocument WrapDekWithPassphrase(byte[] dek, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[DekLength];
        var tag = new byte[TagLength];
        var passwordBytes = Encoding.UTF8.GetBytes(passphrase);
        var kek = new byte[DekLength];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, kek, Pbkdf2Iterations, HashAlgorithmName.SHA256);
            using var aes = new AesGcm(kek, TagLength);
            aes.Encrypt(nonce, dek, ciphertext, tag, Encoding.UTF8.GetBytes("TerminalSsh.VaultKey.v1:passphrase"));
            return new VaultKeyDocument
            {
                Version = EnvelopeVersion,
                Mode = "passphrase",
                Kdf = "pbkdf2-sha256",
                Iterations = Pbkdf2Iterations,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Ciphertext = Convert.ToBase64String(ciphertext),
                Tag = Convert.ToBase64String(tag)
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static VaultKeyDocument WrapDekWithDpapi(byte[] dek)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is required for default vault encryption.");
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var entropy = DeriveDpapiEntropy(salt);
        var protectedBlob = DpapiProtect(dek, entropy);
        return new VaultKeyDocument
        {
            Version = EnvelopeVersion,
            Mode = "dpapi",
            Salt = Convert.ToBase64String(salt),
            DpapiBlob = Convert.ToBase64String(protectedBlob)
        };
    }

    private static byte[] UnwrapDekWithDpapi(VaultKeyDocument doc)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI is required for default vault decryption.");
        var salt = Convert.FromBase64String(doc.Salt ?? "");
        var blob = Convert.FromBase64String(doc.DpapiBlob ?? "");
        if (salt.Length < 16 || blob.Length == 0)
            throw new InvalidDataException(CoreText.Get("The DPAPI vault key is damaged. Original files were preserved.", "DPAPI 保险库密钥已损坏。原文件已保留。"));
        var entropy = DeriveDpapiEntropy(salt);
        var dek = DpapiUnprotect(blob, entropy);
        if (dek.Length != DekLength)
        {
            CryptographicOperations.ZeroMemory(dek);
            throw new InvalidDataException(CoreText.Get("The decrypted vault key has an unexpected length.", "解密后的保险库密钥长度无效。"));
        }
        return dek;
    }

    private static byte[] DeriveDpapiEntropy(byte[] salt)
    {
        var prefix = Encoding.UTF8.GetBytes("TerminalSsh.VaultKey.v1:dpapi:");
        var combined = new byte[prefix.Length + salt.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(salt, 0, combined, prefix.Length, salt.Length);
        return SHA256.HashData(combined);
    }

    private static EncryptedEnvelope EncryptBytes(byte[] plaintext, byte[] dek, string purpose)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        var aad = Encoding.UTF8.GetBytes("TerminalSsh.File.v1:" + purpose);
        using var aes = new AesGcm(dek, TagLength);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        return new EncryptedEnvelope
        {
            Format = EnvelopeFormat,
            Version = EnvelopeVersion,
            Alg = KeyAlgorithm,
            Purpose = purpose,
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(ciphertext),
            Tag = Convert.ToBase64String(tag)
        };
    }

    private static byte[] DecryptBytes(EncryptedEnvelope envelope, byte[] dek, string purpose)
    {
        byte[] nonce, ciphertext, tag;
        try
        {
            nonce = Convert.FromBase64String(envelope.Nonce ?? "");
            ciphertext = Convert.FromBase64String(envelope.Ciphertext ?? "");
            tag = Convert.FromBase64String(envelope.Tag ?? "");
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException(CoreText.Get("The encrypted configuration is corrupted. The original file was preserved.", "加密配置文件已损坏。原文件已保留。"), ex);
        }
        if (nonce.Length != NonceLength || tag.Length != TagLength)
            throw new InvalidDataException(CoreText.Get("The encrypted configuration is corrupted. The original file was preserved.", "加密配置文件已损坏。原文件已保留。"));

        var plaintext = new byte[ciphertext.Length];
        var aad = Encoding.UTF8.GetBytes("TerminalSsh.File.v1:" + purpose);
        try
        {
            using var aes = new AesGcm(dek, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException(CoreText.Get("Could not decrypt or verify the configuration file. It may be corrupted or belong to another user/key. The original file was preserved.", "无法解密或校验配置文件，可能已损坏或不属于当前用户/密钥。原文件已保留。"), ex);
        }
    }

    internal static bool IsEncryptedEnvelope(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("format", out var format) &&
        format.ValueKind == JsonValueKind.String &&
        format.GetString() == EnvelopeFormat;

    private static async Task WriteTempJsonAsync<T>(string tempPath, T data)
        => await WriteTempBytesAsync(tempPath, JsonSerializer.SerializeToUtf8Bytes(data, JsonStorage.Options)).ConfigureAwait(false);

    private static async Task WriteTempBytesAsync(string tempPath, ReadOnlyMemory<byte> data)
    {
        await using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(data).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private void ReplaceDek(byte[] newDek)
    {
        if (_dek is not null) CryptographicOperations.ZeroMemory(_dek);
        _dek = newDek;
    }

    private void ClearDek()
    {
        _keyIdentity = null;
        if (_dek is not null)
        {
            CryptographicOperations.ZeroMemory(_dek);
            _dek = null;
        }
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            ClearDek();
        }
        finally { _gate.Release(); }
    }

    private sealed class VaultKeyDocument
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("mode")] public string Mode { get; set; } = "";
        [JsonPropertyName("kdf")] public string? Kdf { get; set; }
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("salt")] public string? Salt { get; set; }
        [JsonPropertyName("nonce")] public string? Nonce { get; set; }
        [JsonPropertyName("ciphertext")] public string? Ciphertext { get; set; }
        [JsonPropertyName("tag")] public string? Tag { get; set; }
        [JsonPropertyName("dpapiBlob")] public string? DpapiBlob { get; set; }
    }

    private sealed class EncryptedEnvelope
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("alg")] public string Alg { get; set; } = "";
        [JsonPropertyName("purpose")] public string Purpose { get; set; } = "";
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";
        [JsonPropertyName("ciphertext")] public string Ciphertext { get; set; } = "";
        [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    }

    // Native Windows DPAPI (CurrentUser scope, UI forbidden)
    private const uint CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
        nint reserved, nint promptStruct, uint flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, nint description, ref DataBlob optionalEntropy,
        nint reserved, nint promptStruct, uint flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    private static byte[] DpapiProtect(byte[] plaintext, byte[] entropy)
    {
        var inHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { Size = (uint)plaintext.Length, Data = inHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { Size = (uint)entropy.Length, Data = entHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "MicaShell Vault", ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                throw new CryptographicException($"Windows DPAPI protection failed (Win32 error {Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, result, 0, (int)outBlob.Size);
                return result;
            }
            finally
            {
                if (outBlob.Data != 0) LocalFree(outBlob.Data);
            }
        }
        finally
        {
            entHandle.Free();
            inHandle.Free();
        }
    }

    private static byte[] DpapiUnprotect(byte[] ciphertext, byte[] entropy)
    {
        var inHandle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { Size = (uint)ciphertext.Length, Data = inHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { Size = (uint)entropy.Length, Data = entHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, 0, ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                throw new CryptographicException($"Windows DPAPI decryption failed (Win32 error {Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, result, 0, (int)outBlob.Size);
                return result;
            }
            finally
            {
                if (outBlob.Data != 0)
                {
                    var zero = new byte[outBlob.Size];
                    Marshal.Copy(zero, 0, outBlob.Data, (int)outBlob.Size);
                    LocalFree(outBlob.Data);
                }
            }
        }
        finally
        {
            entHandle.Free();
            inHandle.Free();
        }
    }
}

public sealed class VaultLockedException(string message) : Exception(message);

/// <summary>Encrypted per-profile secret store (passwords, key passphrases, and imported SSH private keys).</summary>
public sealed class CredentialStore(string directory, ConfigVault? vault = null)
{
    private const string Purpose = "credentials";
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "credentials.vault");
    private readonly ConfigVault _vault = vault ?? ConfigVault.ForDirectory(directory);

    public async Task<SavedCredential?> GetAsync(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (map, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, SavedCredential>>(_path, Purpose).ConfigureAwait(false);
            return map?.GetValueOrDefault(profileId);
        }
        finally { gate.Release(); }
    }

    public async Task<int> CountAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (map, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, SavedCredential>>(_path, Purpose).ConfigureAwait(false);
            return map?.Count ?? 0;
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(string profileId, SavedCredential credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(credential);
        if (!credential.HasAnySecret)
        {
            await RemoveAsync(profileId).ConfigureAwait(false);
            return;
        }
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (map, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, SavedCredential>>(_path, Purpose).ConfigureAwait(false);
            map ??= new(StringComparer.Ordinal);
            map[profileId] = credential;
            await _vault.WriteEncryptedJsonAsync(_path, map, Purpose).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task RemoveAsync(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return;
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _vault.RecoverAsync().ConfigureAwait(false);
            if (!File.Exists(_path)) return;
            var (map, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, SavedCredential>>(_path, Purpose).ConfigureAwait(false);
            if (map is null || !map.Remove(profileId)) return;
            if (map.Count == 0) File.Delete(_path);
            else await _vault.WriteEncryptedJsonAsync(_path, map, Purpose).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ClearAllAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _vault.RecoverAsync().ConfigureAwait(false);
            if (File.Exists(_path)) File.Delete(_path);
        }
        finally { gate.Release(); }
    }
}
