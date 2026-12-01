namespace TerminalSsh.Core;

/// <summary>Application preferences only. Passwords and private-key contents never belong here.</summary>
public sealed record AppPreferences
{
    public string Language { get; init; } = "en-US";
    public string Theme { get; init; } = "dark";
    // Earlier TerminalFontFamily JSON is intentionally ignored as an obsolete field.
    // Interface typography is independent of the SSH terminal's monospace renderer.
    public string GuiFontFamily { get; init; } = "system";
    public int FontSize { get; init; } = 14;
    public int ScrollbackLines { get; init; } = 10000;
    public bool CursorBlink { get; init; } = true;
    public bool CopyOnSelect { get; init; }
    public bool? UseSystemTray { get; init; }
    public bool EnableDiagnosticLogging { get; init; }
    // Read legacy 0.3.0 settings; an explicit unified choice always wins.
    public bool MinimizeToTray { get; init; }
    public string CloseBehavior { get; init; } = "exit";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool KeepInTray => UseSystemTray ?? (MinimizeToTray || CloseBehavior == "tray");
    public bool ConfirmOnExit { get; init; } = true;
    public bool RememberWindowSize { get; init; } = true;
    public int WindowWidth { get; init; } = 1280;
    public int WindowHeight { get; init; } = 860;
    public int DefaultKeepAliveSeconds { get; init; } = 20;
    public bool DefaultAutoReconnect { get; init; } = true;
    public int DefaultReconnectAttempts { get; init; } = 5;

    public string? Validate()
    {
        if (Language is not ("en-US" or "zh-CN"))
            return CoreText.Get("Choose English or Simplified Chinese.", "请选择英语或简体中文。");
        if (Theme is not ("dark" or "light" or "system"))
            return CoreText.Get("Choose the dark, light or system theme.", "请选择深色、浅色或跟随系统主题。");
        if (GuiFontFamily is not ("system" or "noto-sans-sc"))
            return CoreText.Get("Choose System Default or Noto Sans SC for the interface font.", "界面字体请选择系统默认或 Noto Sans SC。");
        if (FontSize is < 10 or > 26)
            return CoreText.Get("Font size must be between 10 and 26.", "字号必须在 10–26 之间。");
        if (ScrollbackLines is < 1000 or > 100000)
            return CoreText.Get("Scrollback must be between 1000 and 100000 lines.", "回滚行数必须在 1000–100000 之间。");
        if (CloseBehavior is not ("exit" or "tray"))
            return CoreText.Get("Choose exit or minimize to tray for the close button.", "关闭按钮行为请选择退出或最小化到托盘。");
        if (WindowWidth is < 800 or > 7680 || WindowHeight is < 500 or > 4320)
            return CoreText.Get("Window size must be between 800×500 and 7680×4320.", "窗口尺寸必须在 800×500 到 7680×4320 之间。");
        if (DefaultKeepAliveSeconds is < 5 or > 300)
            return CoreText.Get("The default keepalive interval must be between 5 and 300 seconds.", "默认保活间隔必须在 5–300 秒之间。");
        if (DefaultReconnectAttempts is < 0 or > 20)
            return CoreText.Get("The default retry limit must be between 0 and 20.", "默认重试次数必须在 0–20 之间。");
        return null;
    }
}

public sealed class PreferencesStore(string configDirectory)
{
    private readonly string _path = Path.Combine(Path.GetFullPath(configDirectory), "preferences.json");

    public async Task<AppPreferences> LoadAsync()
    {
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var settings = await JsonStorage.ReadAsync<AppPreferences>(_path).ConfigureAwait(false) ?? new();
            Validate(settings);
            return settings;
        }
        finally { gate.Release(); }
    }

    public async Task SaveAsync(AppPreferences settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        var gate = JsonStorage.Gate(_path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var existing = await JsonStorage.ReadAsync<AppPreferences>(_path).ConfigureAwait(false);
            if (existing is not null) Validate(existing);
            await JsonStorage.WriteAsync(_path, settings).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void Validate(AppPreferences settings)
    {
        if (settings.Validate() is { } error) throw new InvalidDataException(error);
    }
}
