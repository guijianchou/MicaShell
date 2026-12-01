using System.Text.Json;
using TerminalSsh.Core;
using Xunit;

namespace TerminalSsh.Tests;

public sealed class AppPreferencesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TerminalSsh.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingPreferencesReturnEnglishDefaultsWithoutWriting()
    {
        var preferences = await new PreferencesStore(_directory).LoadAsync();
        Assert.Equal(new AppPreferences(), preferences);
        Assert.Equal("en-US", preferences.Language);
        Assert.Equal("system", preferences.GuiFontFamily);
        Assert.True(preferences.RememberWindowSize);
        Assert.False(preferences.KeepInTray);
        Assert.False(preferences.EnableDiagnosticLogging);
        Assert.Null(preferences.Validate());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task AllSettingsRoundTripWithoutSecretFields()
    {
        var expected = new AppPreferences
        {
            Language = "zh-CN", Theme = "system", FontSize = 22, ScrollbackLines = 50000,
            CursorBlink = false, CopyOnSelect = true, UseSystemTray = true, EnableDiagnosticLogging = true,
            ConfirmOnExit = false, RememberWindowSize = false, WindowWidth = 1800, WindowHeight = 1000,
            DefaultKeepAliveSeconds = 45, DefaultAutoReconnect = false, DefaultReconnectAttempts = 9
        };
        var store = new PreferencesStore(_directory);
        await store.SaveAsync(expected);
        Assert.Equal(expected, await store.LoadAsync());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, "preferences.json")));
        Assert.DoesNotContain(document.RootElement.EnumerateObject(), property =>
            property.Name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            property.Name.Contains("passphrase", StringComparison.OrdinalIgnoreCase) ||
            property.Name.Contains("privatekey", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"Language\":\"fr-FR\"}")]
    [InlineData("null")]
    [InlineData("{\"FontSize\":0}")]
    [InlineData("{\"GuiFontFamily\":\"arbitrary font\"}")]
    public async Task InvalidExistingPreferencesCannotBeOverwritten(string content)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "preferences.json");
        await File.WriteAllTextAsync(path, content);
        var store = new PreferencesStore(_directory);
        await Assert.ThrowsAnyAsync<Exception>(() => store.LoadAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveAsync(new()));
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task InvalidReplacementDoesNotChangeValidPreferences()
    {
        var store = new PreferencesStore(_directory);
        var original = new AppPreferences { Theme = "light" };
        await store.SaveAsync(original);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { FontSize = 100 }));
        Assert.Equal(original, await store.LoadAsync());
    }

    [Fact]
    public void ValidationRejectsEveryUnsupportedChoiceAndOutOfRangeNumber()
    {
        var defaults = new AppPreferences();
        var invalid = new[]
        {
            defaults with { Language = "fr-FR" }, defaults with { Theme = "auto" },
            defaults with { GuiFontFamily = "" }, defaults with { GuiFontFamily = null! },
            defaults with { CloseBehavior = "hide" }, defaults with { FontSize = 9 },
            defaults with { FontSize = 27 }, defaults with { ScrollbackLines = 999 },
            defaults with { ScrollbackLines = 100001 }, defaults with { WindowWidth = 799 },
            defaults with { WindowHeight = 499 }, defaults with { WindowWidth = 7681 },
            defaults with { WindowHeight = 4321 }, defaults with { DefaultKeepAliveSeconds = 4 },
            defaults with { DefaultKeepAliveSeconds = 301 }, defaults with { DefaultReconnectAttempts = -1 },
            defaults with { DefaultReconnectAttempts = 21 }
        };
        Assert.All(invalid, preferences => Assert.NotNull(preferences.Validate()));
        Assert.Null((defaults with { FontSize = 10, ScrollbackLines = 1000, WindowWidth = 800, WindowHeight = 500,
            DefaultKeepAliveSeconds = 5, DefaultReconnectAttempts = 0 }).Validate());
        Assert.Null((defaults with { FontSize = 26, ScrollbackLines = 100000, WindowWidth = 7680, WindowHeight = 4320,
            DefaultKeepAliveSeconds = 300, DefaultReconnectAttempts = 20 }).Validate());
    }

    [Fact]
    public async Task ConcurrentWritesRemainValidCompleteSnapshots()
    {
        await Task.WhenAll(Enumerable.Range(10, 17).Select(size =>
            new PreferencesStore(_directory).SaveAsync(new AppPreferences { FontSize = size })));
        var saved = await new PreferencesStore(_directory).LoadAsync();
        Assert.InRange(saved.FontSize, 10, 26);
        Assert.Null(saved.Validate());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }

    [Fact]
    public async Task LegacyPreferencesKeepDefaultInterfaceFontWithoutRewritingFile()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "preferences.json");
        const string legacy = "{\"FontSize\":18,\"Theme\":\"light\"}";
        await File.WriteAllTextAsync(path, legacy);
        var saved = await new PreferencesStore(_directory).LoadAsync();
        Assert.Equal("system", saved.GuiFontFamily);
        Assert.Equal(18, saved.FontSize);
        Assert.Equal(legacy, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("system")]
    [InlineData("noto-sans-sc")]
    public async Task InterfaceFontChoicesPersistWithoutChangingSshFontSize(string family)
    {
        var store = new PreferencesStore(_directory);
        var preferences = new AppPreferences { GuiFontFamily = family, FontSize = 19 };
        await store.SaveAsync(preferences);
        var loaded = await store.LoadAsync();
        Assert.Equal(family, loaded.GuiFontFamily);
        Assert.Equal(19, loaded.FontSize);
    }

    [Theory]
    [InlineData("consolas")]
    [InlineData("noto-sans-sc")]
    [InlineData("obsolete-custom-value")]
    public async Task ObsoleteTerminalFontChoiceIsIgnoredAndRemovedOnNextSave(string oldChoice)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "preferences.json");
        var legacy = JsonSerializer.Serialize(new { TerminalFontFamily = oldChoice, FontSize = 18, Theme = "light" });
        await File.WriteAllTextAsync(path, legacy);
        var store = new PreferencesStore(_directory);
        var preferences = await store.LoadAsync();
        Assert.Equal("system", preferences.GuiFontFamily);
        Assert.Equal(18, preferences.FontSize);
        Assert.Equal(legacy, await File.ReadAllTextAsync(path));
        await store.SaveAsync(preferences with { GuiFontFamily = "noto-sans-sc" });
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.False(saved.RootElement.TryGetProperty("TerminalFontFamily", out _));
        Assert.Equal("noto-sans-sc", saved.RootElement.GetProperty("GuiFontFamily").GetString());
        Assert.Equal(18, saved.RootElement.GetProperty("FontSize").GetInt32());
    }

    [Theory]
    [InlineData(true, "exit", true)]
    [InlineData(false, "tray", true)]
    [InlineData(false, "exit", false)]
    public async Task UnifiedTrayChoiceMigratesLegacySettingsAndExplicitOffWins(bool minimize, string close, bool expected)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "preferences.json"), JsonSerializer.Serialize(new { MinimizeToTray = minimize, CloseBehavior = close }));
        var store = new PreferencesStore(_directory);
        var legacy = await store.LoadAsync();
        Assert.Equal(expected, legacy.KeepInTray);
        Assert.False(legacy.EnableDiagnosticLogging);
        await store.SaveAsync(legacy with { UseSystemTray = false });
        Assert.False((await store.LoadAsync()).KeepInTray);
        await store.SaveAsync(legacy with { UseSystemTray = true });
        Assert.True((await store.LoadAsync()).KeepInTray);
    }
}
