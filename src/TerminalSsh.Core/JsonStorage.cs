using System.Collections.Concurrent;
using System.Text.Json;

namespace TerminalSsh.Core;

internal static class JsonStorage
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    internal static SemaphoreSlim Gate(string path) => Gates.GetOrAdd(Path.GetFullPath(path), _ => new(1, 1));

    internal static async Task<T?> ReadAsync<T>(string path)
    {
        if (!File.Exists(path)) return default;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await JsonSerializer.DeserializeAsync<T>(stream, Options).ConfigureAwait(false)
            ?? throw new InvalidDataException(CoreText.Get("The configuration is empty. The original file was preserved.", "配置文件内容为空。原文件已保留。"));
    }

    internal static async Task WriteAsync<T>(string path, T data)
        => await WriteBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(data, Options)).ConfigureAwait(false);

    internal static async Task WriteBytesAsync(string path, ReadOnlyMemory<byte> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(data).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed class ProfileStore(string directory, ConfigVault? vault = null)
{
    private const string Purpose = "connections";
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "connections.json");
    private readonly ConfigVault _vault = vault ?? ConfigVault.ForDirectory(directory);

    public async Task<IReadOnlyList<ConnectionProfile>> LoadAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (profiles, wasPlaintext) = await _vault.ReadEncryptedJsonAsync<List<ConnectionProfile>>(_path, Purpose).ConfigureAwait(false);
            profiles ??= [];
            Validate(profiles);
            // Automatically upgrade legacy plaintext connections.json to AES-256-GCM on disk.
            if (wasPlaintext && File.Exists(_path))
                await _vault.WriteEncryptedJsonAsync(_path, profiles, Purpose).ConfigureAwait(false);
            return profiles;
        }
        finally { gate.Release(); }
    }

    internal async Task<List<ConnectionProfile>?> ReadWithoutUpgradeAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (profiles, _) = await _vault.ReadEncryptedJsonAsync<List<ConnectionProfile>>(_path, Purpose).ConfigureAwait(false);
            if (profiles is not null) Validate(profiles);
            return profiles;
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(IEnumerable<ConnectionProfile> profiles)
    {
        var snapshot = profiles.Select(p => p.Clone()).ToArray();
        Validate(snapshot);
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A failed Load must never turn a later Add/Save into silent replacement
            // of the user's damaged configuration. Recovery requires fixing/removing it.
            var (existing, _) = await _vault.ReadEncryptedJsonAsync<List<ConnectionProfile>>(_path, Purpose).ConfigureAwait(false);
            if (existing is not null) Validate(existing);
            await _vault.WriteEncryptedJsonAsync(_path, snapshot, Purpose).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal static void Validate(IReadOnlyCollection<ConnectionProfile> profiles)
    {
        if (profiles.Any(p => p is null)) throw new InvalidDataException(CoreText.Get("The connection list contains an empty entry. The original file was preserved.", "连接列表包含空项目。原文件已保留。"));
        foreach (var profile in profiles)
            if (profile.Validate() is { } error) throw new InvalidDataException(error);
        if (profiles.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != profiles.Count)
            throw new InvalidDataException(CoreText.Get("Duplicate connection IDs were found. The original file was preserved.", "连接标识重复。原文件已保留。"));
    }
}

public sealed class KnownHostsStore(string directory, ConfigVault? vault = null)
{
    private const string Purpose = "known-hosts";
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "known-hosts.json");
    private readonly ConfigVault _vault = vault ?? ConfigVault.ForDirectory(directory);
    internal sealed record Entry(string KeyType, string Fingerprint);
    private static string Key(string host, int port) => $"{host.Trim().ToLowerInvariant()}:{port}";

    public async Task<string?> GetFingerprintAsync(string host, int port)
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (entries, wasPlaintext) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, Entry>>(_path, Purpose).ConfigureAwait(false);
            if (entries is not null)
            {
                ValidateEntries(entries);
                if (wasPlaintext && File.Exists(_path))
                    await _vault.WriteEncryptedJsonAsync(_path, entries, Purpose).ConfigureAwait(false);
            }
            return entries?.GetValueOrDefault(Key(host, port))?.Fingerprint;
        }
        finally { gate.Release(); }
    }

    internal async Task<Dictionary<string, Entry>?> ReadWithoutUpgradeAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (entries, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, Entry>>(_path, Purpose).ConfigureAwait(false);
            if (entries is not null) ValidateEntries(entries);
            return entries;
        }
        finally { gate.Release(); }
    }

    internal async Task SaveEntriesAsync(Dictionary<string, Entry> entries)
    {
        ValidateEntries(entries);
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _vault.WriteEncryptedJsonAsync(_path, entries, Purpose).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task TrustAsync(string host, int port, string keyType, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(keyType) || string.IsNullOrWhiteSpace(fingerprint))
            throw new ArgumentException(CoreText.Get("The host key information is incomplete.", "主机密钥信息不完整。"));
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var (entries, _) = await _vault.ReadEncryptedJsonAsync<Dictionary<string, Entry>>(_path, Purpose).ConfigureAwait(false);
            entries ??= [];
            var key = Key(host, port);
            if (entries.TryGetValue(key, out var previous) && previous.Fingerprint != fingerprint)
                throw new HostKeyRejectedException(CoreText.Get("The host key differs from the saved fingerprint. Verify the server key before updating known-hosts.json.", "主机密钥与已保存的指纹不一致。请在核实服务器密钥后更新 known-hosts.json。"));
            entries[key] = new(keyType, fingerprint);
            await _vault.WriteEncryptedJsonAsync(_path, entries, Purpose).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void ValidateEntries(Dictionary<string, Entry> entries)
    {
        foreach (var (hostKey, entry) in entries)
        {
            if (string.IsNullOrWhiteSpace(hostKey) || entry is null ||
                string.IsNullOrWhiteSpace(entry.KeyType) || string.IsNullOrWhiteSpace(entry.Fingerprint))
                throw new InvalidDataException(CoreText.Get("The known-hosts file contains an invalid entry. The original file was preserved.", "已知主机文件包含无效项。原文件已保留。"));
        }
    }
}

public sealed class HostKeyRejectedException(string message) : Exception(message);
