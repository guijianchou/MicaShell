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
            _ => Path.Combine(Path.GetFullPath(localAppData), "TerminalSsh")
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
    /// Copies the original first-version configuration only into a new release/user/default
    /// profile. Validation and staging complete before a single directory move activates it.
    /// Existing destinations and every legacy source file are left untouched.
    /// </summary>
    public async Task MigrateLegacyAsync(string legacyDirectory)
    {
        if (Mode != "user" || IsDevelopment || ProfileName != "default") return;
        RequireAbsolute(legacyDirectory, nameof(legacyDirectory));
        var source = Path.GetFullPath(legacyDirectory);
        if (!Directory.Exists(source)) return;
        var gate = JsonStorage.Gate(Path.Combine(RootDirectory, ".legacy-migration"));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(ConfigDirectory) && Directory.EnumerateFileSystemEntries(ConfigDirectory).Any()) return;
            var candidates = new[] { "connections.json", "known-hosts.json", "appearance.json", "language.json" };
            var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var name in candidates)
            {
                var path = Path.Combine(source, name);
                if (File.Exists(path)) payloads[name] = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            if (payloads.Count == 0) return;

            var preferences = ValidateLegacy(payloads);
            Directory.CreateDirectory(RootDirectory);
            var stage = Path.Combine(RootDirectory, ".migration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                foreach (var (name, bytes) in payloads)
                    await File.WriteAllBytesAsync(Path.Combine(stage, name), bytes).ConfigureAwait(false);
                await new PreferencesStore(stage).SaveAsync(preferences).ConfigureAwait(false);
                // If another instance initialized the destination meanwhile, it wins.
                if (Directory.Exists(ConfigDirectory))
                {
                    if (Directory.EnumerateFileSystemEntries(ConfigDirectory).Any()) return;
                    Directory.Delete(ConfigDirectory, recursive: false);
                }
                try { Directory.Move(stage, ConfigDirectory); }
                catch (IOException) when (Directory.Exists(ConfigDirectory)) { /* Never replace another instance's data. */ }
            }
            finally
            {
                // This UUID directory was created by this migration below its resolved root.
                if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            }
        }
        finally { gate.Release(); }
    }

    private static AppPreferences ValidateLegacy(IReadOnlyDictionary<string, byte[]> payloads)
    {
        var preferences = new AppPreferences();
        foreach (var (name, bytes) in payloads)
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            switch (name)
            {
                case "connections.json":
                    if (root.ValueKind != JsonValueKind.Array) throw InvalidLegacy(name);
                    var connections = JsonSerializer.Deserialize<List<ConnectionProfile>>(bytes) ?? throw InvalidLegacy(name);
                    if (connections.Any(p => p is null || p.Validate() is not null) ||
                        connections.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != connections.Count)
                        throw InvalidLegacy(name);
                    break;
                case "known-hosts.json":
                    if (root.ValueKind != JsonValueKind.Object) throw InvalidLegacy(name);
                    foreach (var entry in root.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object ||
                            !entry.Value.TryGetProperty("KeyType", out var keyType) || keyType.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(keyType.GetString()) ||
                            !entry.Value.TryGetProperty("Fingerprint", out var fingerprint) || fingerprint.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(fingerprint.GetString())) throw InvalidLegacy(name);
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
