using System.Text.Json;
using System.Text.RegularExpressions;

namespace TerminalSsh.Core;

/// <summary>Immutable, explicitly resolved paths for one application workspace profile.</summary>
public sealed record AppStorage
{
    public string RootDirectory { get; }
    public string ConfigDirectory { get; }
    public string CacheDirectory { get; }
    public string LogsDirectory { get; }
    public string ProfileName { get; }
    public string Mode { get; }
    public bool IsDevelopment { get; }

    private AppStorage(string rootDirectory, string profileName, string mode, bool development)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        ConfigDirectory = Path.Combine(RootDirectory, "config");
        CacheDirectory = Path.Combine(RootDirectory, "cache");
        LogsDirectory = Path.Combine(RootDirectory, "logs");
        ProfileName = profileName;
        Mode = mode;
        IsDevelopment = development;
    }

    public static AppStorage Resolve(string executableDirectory, string localAppData, string[] args, bool development)
    {
        ArgumentNullException.ThrowIfNull(args);
        RequireAbsolute(executableDirectory, nameof(executableDirectory));
        RequireAbsolute(localAppData, nameof(localAppData));
        string? customDirectory = null, profile = null;
        var smokeSeen = false;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument == "--ui-smoke")
            {
                if (smokeSeen) throw InvalidArgument("--ui-smoke");
                smokeSeen = true;
                continue;
            }
            if (argument == "--profile" || argument.StartsWith("--profile=", StringComparison.Ordinal))
            {
                if (profile is not null) throw InvalidArgument("--profile");
                profile = ReadValue(args, ref index, "--profile");
                continue;
            }
            if (argument == "--data-dir" || argument.StartsWith("--data-dir=", StringComparison.Ordinal))
            {
                if (customDirectory is not null) throw InvalidArgument("--data-dir");
                customDirectory = ReadValue(args, ref index, "--data-dir");
                RequireAbsolute(customDirectory, "--data-dir");
                continue;
            }
            throw InvalidArgument(argument);
        }

        profile ??= "default";
        ValidateProfileName(profile);
        profile = profile.ToLowerInvariant();
        var mode = customDirectory is not null ? "custom"
            : File.Exists(Path.Combine(executableDirectory, "portable.flag")) ? "portable" : "user";
        var baseDirectory = mode switch
        {
            "custom" => Path.GetFullPath(customDirectory!),
            "portable" => Path.Combine(Path.GetFullPath(executableDirectory), "Data"),
            _ => Path.Combine(Path.GetFullPath(localAppData), "MicaShell")
        };
        // Debug and release remain isolated in every storage mode, including a
        // deliberately shared custom/portable base directory.
        if (development) baseDirectory = Path.Combine(baseDirectory, "Development");
        return new(Path.Combine(baseDirectory, "profiles", profile), profile, mode, development);
    }

    public static AppStorage ForTest(string root)
    {
        RequireAbsolute(root, nameof(root));
        return new(root, "default", "test", development: true);
    }

    /// <summary>
    /// Migrates configuration from a previous TerminalSsh installation into a new MicaShell
    /// user profile without modifying any legacy source files.
    /// Supports both modern per-profile encrypted layouts (<c>profiles/&lt;name&gt;/config</c>
    /// or <c>Development/profiles/&lt;name&gt;/config</c>) and original v1 flat files (release default profile only).
    /// Validation and staging complete before a single directory move activates the destination.
    /// </summary>
    public async Task MigrateLegacyAsync(string legacyDirectory)
    {
        if (Mode != "user") return;
        RequireAbsolute(legacyDirectory, nameof(legacyDirectory));
        var source = Path.GetFullPath(legacyDirectory);
        if (!Directory.Exists(source)) return;
        var gate = JsonStorage.Gate(Path.Combine(RootDirectory, ".legacy-migration"));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(ConfigDirectory) && Directory.EnumerateFileSystemEntries(ConfigDirectory).Any()) return;

            // Priority 1: Migrate a matching modern TerminalSsh profile config directory
            // (preserving encrypted vault keys, credentials, connections, known hosts, and preferences).
            var legacyProfileConfig = IsDevelopment
                ? Path.Combine(source, "Development", "profiles", ProfileName, "config")
                : Path.Combine(source, "profiles", ProfileName, "config");
            if (await TryMigrateModernProfileConfigAsync(legacyProfileConfig).ConfigureAwait(false))
                return;

            // Priority 2: Migrate original v1 flat files only into a new release/user/default profile.
            if (IsDevelopment || ProfileName != "default") return;
            var candidates = new[] { "connections.json", "known-hosts.json", "appearance.json", "language.json" };
            var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var name in candidates)
            {
                var path = Path.Combine(source, name);
                if (File.Exists(path)) payloads[name] = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            if (payloads.Count == 0) return;

            var preferences = await ValidateLegacyAsync(source, payloads).ConfigureAwait(false);
            Directory.CreateDirectory(RootDirectory);
            var stage = Path.Combine(RootDirectory, ".migration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                // Stage profiles and known hosts through encrypted stores under a fresh vault key.
                using var stageVault = new ConfigVault(stage);
                if (payloads.ContainsKey("connections.json"))
                {
                    var migratedProfiles = await new ProfileStore(source).ReadWithoutUpgradeAsync().ConfigureAwait(false);
                    if (migratedProfiles is not null)
                        await new ProfileStore(stage, stageVault).SaveAsync(migratedProfiles).ConfigureAwait(false);
                }
                if (payloads.ContainsKey("known-hosts.json"))
                {
                    var migratedHosts = await new KnownHostsStore(source).ReadWithoutUpgradeAsync().ConfigureAwait(false);
                    if (migratedHosts is not null)
                        await new KnownHostsStore(stage, stageVault).SaveEntriesAsync(migratedHosts).ConfigureAwait(false);
                }
                await new PreferencesStore(stage).SaveAsync(preferences).ConfigureAwait(false);
                CommitStagedConfig(stage);
            }
            finally
            {
                // This UUID directory was created by this migration below its resolved root.
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
        }
        finally { gate.Release(); }
    }

    private async Task<bool> TryMigrateModernProfileConfigAsync(string legacyConfigDirectory)
    {
        if (!Directory.Exists(legacyConfigDirectory)) return false;
        // A prepared vault generation may already have replaced some live files.
        // Copying only the live files would discard the material needed to recover it.
        // Leave the source and destination untouched until its owner finishes recovery.
        if (Directory.Exists(Path.Combine(legacyConfigDirectory, ".vault-rotation")) ||
            Directory.Exists(Path.Combine(legacyConfigDirectory, ConfigVault.PendingProfileTransactionName)))
            throw new InvalidDataException(CoreText.Get(
                "The previous workspace has an unfinished configuration update. Open it and complete recovery before migrating. No files were migrated or replaced.",
                "旧工作区存在未完成的配置更新，请先打开旧工作区完成恢复后再迁移。未迁移或替换任何文件。"));
        var fileNames = new[] { "vault-key.json", "connections.json", "known-hosts.json", "credentials.vault", "preferences.json" };
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in fileNames)
        {
            var path = Path.Combine(legacyConfigDirectory, name);
            if (File.Exists(path)) payloads[name] = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        }
        if (payloads.Count == 0) return false;

        // Validate every JSON artifact before staging so corrupted legacy files are never partially copied.
        // Encrypted files (including master-password-locked vaults) stay ciphertext-intact without requiring unlock.
        foreach (var (name, bytes) in payloads)
        {
            using var document = JsonDocument.Parse(bytes);
            if (name is "connections.json" or "known-hosts.json" or "credentials.vault" &&
                ConfigVault.IsEncryptedEnvelope(document.RootElement) && !payloads.ContainsKey("vault-key.json"))
                throw new InvalidDataException(CoreText.Get(
                    "The previous workspace is missing its vault key. Restore the matching vault-key.json and retry migration.",
                    "旧工作区缺少保险库密钥。请恢复匹配的 vault-key.json 后重试迁移。"));
            if (name == "preferences.json")
            {
                var prefs = JsonSerializer.Deserialize<AppPreferences>(bytes, JsonStorage.Options) ?? throw InvalidLegacy(name);
                if (prefs.Validate() is { } error) throw new InvalidDataException(error);
            }
            else if (name is "vault-key.json" or "credentials.vault")
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidLegacy(name);
            }
            else if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                throw InvalidLegacy(name);
            }
        }

        Directory.CreateDirectory(RootDirectory);
        var stage = Path.Combine(RootDirectory, ".migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var (name, bytes) in payloads)
            {
                var target = Path.Combine(stage, name);
                await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            CommitStagedConfig(stage);
            return true;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private void CommitStagedConfig(string stage)
    {
        // If another instance initialized the destination meanwhile, it wins.
        if (Directory.Exists(ConfigDirectory))
        {
            if (Directory.EnumerateFileSystemEntries(ConfigDirectory).Any()) return;
            Directory.Delete(ConfigDirectory, recursive: false);
        }
        try { Directory.Move(stage, ConfigDirectory); }
        catch (IOException) when (Directory.Exists(ConfigDirectory)) { /* Never replace another instance's data. */ }
    }

    private static async Task<AppPreferences> ValidateLegacyAsync(string source, IReadOnlyDictionary<string, byte[]> payloads)
    {
        var preferences = new AppPreferences();
        foreach (var (name, bytes) in payloads)
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            switch (name)
            {
                case "connections.json":
                    if (root.ValueKind == JsonValueKind.Array)
                    {
                        var connections = JsonSerializer.Deserialize<List<ConnectionProfile>>(bytes) ?? throw InvalidLegacy(name);
                        if (connections.Any(p => p is null || p.Validate() is not null) ||
                            connections.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != connections.Count)
                            throw InvalidLegacy(name);
                    }
                    else
                    {
                        _ = await new ProfileStore(source).ReadWithoutUpgradeAsync().ConfigureAwait(false) ?? throw InvalidLegacy(name);
                    }
                    break;
                case "known-hosts.json":
                    if (root.ValueKind == JsonValueKind.Object &&
                        (!root.TryGetProperty("format", out var format) || format.GetString() != "terminal-ssh-encrypted"))
                    {
                        foreach (var entry in root.EnumerateObject())
                        {
                            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object ||
                                !entry.Value.TryGetProperty("KeyType", out var keyType) || keyType.ValueKind != JsonValueKind.String ||
                                string.IsNullOrWhiteSpace(keyType.GetString()) ||
                                !entry.Value.TryGetProperty("Fingerprint", out var fingerprint) || fingerprint.ValueKind != JsonValueKind.String ||
                                string.IsNullOrWhiteSpace(fingerprint.GetString())) throw InvalidLegacy(name);
                        }
                    }
                    else
                    {
                        _ = await new KnownHostsStore(source).ReadWithoutUpgradeAsync().ConfigureAwait(false) ?? throw InvalidLegacy(name);
                    }
                    break;
                case "appearance.json":
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("Theme", out var theme) || !theme.TryGetInt32(out var themeIndex) || themeIndex is < 0 or > 2 ||
                        !root.TryGetProperty("FontSize", out var font) || !font.TryGetInt32(out var size)) throw InvalidLegacy(name);
                    preferences = preferences with { Theme = themeIndex switch { 1 => "light", 2 => "system", _ => "dark" }, FontSize = size };
                    break;
                case "language.json":
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("Language", out var language) || language.ValueKind != JsonValueKind.String) throw InvalidLegacy(name);
                    preferences = preferences with { Language = language.GetString()! };
                    break;
            }
        }
        if (preferences.Validate() is { } error) throw new InvalidDataException(error);
        return preferences;
    }

    private static string ReadValue(string[] args, ref int index, string name)
    {
        var argument = args[index];
        var value = argument.Length > name.Length ? argument[(name.Length + 1)..]
            : ++index < args.Length ? args[index] : "";
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal)) throw InvalidArgument(name);
        return value;
    }

    private static void ValidateProfileName(string name)
    {
        if (!Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant) ||
            Regex.IsMatch(name, "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException(CoreText.Get(
                "Profile names must use 1–64 letters, digits, underscores or hyphens and cannot be a reserved Windows name.",
                "配置名称必须使用 1–64 个字母、数字、下划线或连字符，且不能为 Windows 保留名称。"));
    }

    private static void RequireAbsolute(string path, string name)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException(CoreText.Get($"{name} must be an absolute path.", $"{name} 必须是绝对路径。"));
    }

    private static ArgumentException InvalidArgument(string argument) => new(CoreText.Get(
        $"Invalid, missing or duplicate command-line option: {argument}.", $"命令行选项无效、缺少参数或重复：{argument}。"));

    private static InvalidDataException InvalidLegacy(string name) => new(CoreText.Get(
        $"Legacy configuration {name} is invalid. No files were migrated or replaced.", $"旧配置 {name} 无效。未迁移或替换任何文件。"));
}
