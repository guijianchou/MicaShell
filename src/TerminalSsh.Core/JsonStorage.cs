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
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, data, Options).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed class ProfileStore(string directory)
{
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "connections.json");

    public async Task<IReadOnlyList<ConnectionProfile>> LoadAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var profiles = await JsonStorage.ReadAsync<List<ConnectionProfile>>(_path).ConfigureAwait(false) ?? [];
            Validate(profiles);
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
            var existing = await JsonStorage.ReadAsync<List<ConnectionProfile>>(_path).ConfigureAwait(false);
            if (existing is not null) Validate(existing);
            await JsonStorage.WriteAsync(_path, snapshot).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void Validate(IReadOnlyCollection<ConnectionProfile> profiles)
    {
        if (profiles.Any(p => p is null)) throw new InvalidDataException(CoreText.Get("The connection list contains an empty entry. The original file was preserved.", "连接列表包含空项目。原文件已保留。"));
        foreach (var profile in profiles)
            if (profile.Validate() is { } error) throw new InvalidDataException(error);
        if (profiles.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != profiles.Count)
            throw new InvalidDataException(CoreText.Get("Duplicate connection IDs were found. The original file was preserved.", "连接标识重复。原文件已保留。"));
    }
}

public sealed class KnownHostsStore(string directory)
{
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "known-hosts.json");
    private sealed record Entry(string KeyType, string Fingerprint);
    private static string Key(string host, int port) => $"{host.Trim().ToLowerInvariant()}:{port}";

    public async Task<string?> GetFingerprintAsync(string host, int port)
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = await JsonStorage.ReadAsync<Dictionary<string, Entry>>(_path).ConfigureAwait(false);
            return entries?.GetValueOrDefault(Key(host, port))?.Fingerprint;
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
            var entries = await JsonStorage.ReadAsync<Dictionary<string, Entry>>(_path).ConfigureAwait(false) ?? [];
            var key = Key(host, port);
            if (entries.TryGetValue(key, out var previous) && previous.Fingerprint != fingerprint)
                throw new HostKeyRejectedException(CoreText.Get("The host key differs from the saved fingerprint. Verify the server key before updating known-hosts.json.", "主机密钥与已保存的指纹不一致。请在核实服务器密钥后更新 known-hosts.json。"));
            entries[key] = new(keyType, fingerprint);
            await JsonStorage.WriteAsync(_path, entries).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}

public sealed class HostKeyRejectedException(string message) : Exception(message);
