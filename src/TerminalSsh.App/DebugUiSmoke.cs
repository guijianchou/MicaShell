#if DEBUG
using System.Text.Json;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TerminalSsh.Core;

namespace TerminalSsh.App;

public sealed partial class MainWindow
{
    // Explicit local-only development harness. This code is absent from Release builds.
    private async Task RunUiSmokeAsync()
    {
        var checks = new List<string>();
        void Step(string text) => File.AppendAllText(Path.Combine(App.DataDirectory, "ui-progress.log"), $"{DateTimeOffset.Now:O} {text}\n");
        void Pass(string text) { checks.Add(text); Step(text); }
        try
        {
            var expectedLanguage = Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_LANGUAGE") ?? "en-US";
            if (Localization.CurrentLanguage != expectedLanguage) throw new Exception("Wrong UI language");
            if ((string)ConnectButton.Content != Localization.Text("Connect to selected host", "连接选中主机")) throw new Exception("XAML localization failed");
            Pass($"Native XAML and runtime culture use {expectedLanguage}");
            await VerifyProfileContextMenuAsync();
            Pass("A host row context menu targets that row for Edit and Delete while another host remains selected");
            using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(App.DataDirectory, "server.json")));
            var profile = new ConnectionProfile { Name = "Local verification", Host = "127.0.0.1", Port = fixture.RootElement.GetProperty("port").GetInt32(), Username = "smoke", KeepAliveSeconds = 5 };
            _allProfiles.Add(profile);
            RefreshProfiles(profile.Id);
            var trustPrompts = 0;
            var pane = new TerminalPane(profile, new Credentials("smoke-password", ""), _knownHosts, (_, _) => { trustPrompts++; return Task.FromResult(HostKeyDecision.TrustOnce); }, ShowDialogAsync);
            _panes.Add(pane);
            var tab = new TabViewItem { Header = profile.Name, Content = pane };
            pane.StatusChanged += (_, _) => UpdateSessionStatus();
            pane.Error += ShowError;
            SessionTabs.TabItems.Add(tab);
            SessionTabs.SelectedItem = tab;
            UpdateSessionStatus();
            await pane.ConnectAsync();
            await Task.Delay(300);
            File.WriteAllText(Path.Combine(App.DataDirectory, "native-layout.json"), JsonSerializer.Serialize(pane.InspectNativeLayout(), new JsonSerializerOptions { WriteIndented = true }));
            await pane.VerifyNativeViewportAsync("initial connection");
            Pass("The native WebView viewport occupies the visible tab content instead of collapsing to zero height");
            await WaitForTerminalTextAsync(pane, "SMOKE_READY");
            Pass("Native WinUI WebView2 loads bundled xterm and displays actual SSH banner");
            await WaitForTerminalTextAsync(pane, "你好");
            Pass("Actual UTF-8 output renders intact in xterm accessibility rows");
            await pane.SendSmokeInputAsync("gui-roundtrip\n");
            await WaitForTerminalTextAsync(pane, "ECHO gui-roundtrip");
            Pass("WebView input bridge reaches SSH and echo returns to rendered terminal");
            var layout = JsonSerializer.Deserialize<string>(await pane.InspectLayoutAsync());
            using var dimensions = JsonDocument.Parse(layout!);
            if (dimensions.RootElement.GetProperty("width").GetInt32() < 100 || dimensions.RootElement.GetProperty("height").GetInt32() < 100 || !dimensions.RootElement.GetProperty("input").GetBoolean()) throw new Exception("Invalid terminal layout");
            Pass("xterm has a rendered canvas and an input textarea");
            await pane.SendSmokeInputAsync("__SIZE__\n");
            await WaitForTerminalTextAsync(pane, "SIZE ");
            Pass("xterm sends initial PTY dimensions to SSH");
            await pane.VerifyRemoteToolsAsync();
            if (trustPrompts != 1) throw new Exception($"Trust once prompted {trustPrompts} times across this tab's channels");
            Pass("Server overview and SFTP files are visible by default and populate automatically without opening a panel");
            await pane.VerifyServerInformationAsync();
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-dark.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(300);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            pane.SetAppearance(16, "light");
            pane.SetAppearance(14, "dark");
            await pane.SendSmokeInputAsync("__DROP__\n");
            await Task.Delay(600);
            await WaitForTerminalTextAsync(pane, "SMOKE_READY 2");
            await pane.SendSmokeInputAsync("gui-after-reset\n");
            await WaitForTerminalTextAsync(pane, "ECHO gui-after-reset");
            Pass("A forced TCP close recovers through the native host into a usable terminal");
            await pane.VerifyServerInformationAsync();
            OpenSettings();
            await Task.Delay(250);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(200);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            await _settingsPane!.VerifySectionsAsync();
            if (pane.State != SessionState.Connected) throw new Exception("Settings interrupted SSH");
            Pass("All six settings sections and real theme/terminal control events work without ending SSH");
            CloseSettings();
            await pane.VerifyNativeViewportAsync("return from settings");
            var initialWindowSize = AppWindow.Size;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1000, 700));
            await Task.Delay(150);
            await pane.VerifyNativeViewportAsync("smaller window");
            await pane.VerifyServerInformationAsync();
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-compact.png"));
            AppWindow.Resize(initialWindowSize);
            await Task.Delay(150);
            await pane.VerifyNativeViewportAsync("restored window size");
            Pass("The native terminal remains visible after settings and window resizing");
            var originalPreferences = _preferences;
            await SavePreferencesAsync(_preferences with { MinimizeToTray = true, CloseBehavior = "tray", FontSize = 16, ScrollbackLines = 2000 });
            var restoredPreferences = await new PreferencesStore(App.Storage.ConfigDirectory).LoadAsync();
            if (restoredPreferences.FontSize != 16 || !restoredPreferences.MinimizeToTray) throw new Exception("Preferences did not persist");
            if (App.Storage.ConfigDirectory == App.Storage.CacheDirectory || App.Storage.LogsDirectory == App.Storage.CacheDirectory) throw new Exception("Data areas overlap");
            if (!Directory.Exists(Path.Combine(App.Storage.CacheDirectory, "WebView2"))) throw new Exception("WebView used wrong cache directory");
            Pass("Preferences persist in config and WebView data uses the separate cache directory");
            if (_tray?.IsAvailable != true) throw new Exception("Tray icon registration failed");
            Step("Minimize requested");
            ((OverlappedPresenter)AppWindow.Presenter).Minimize();
            await WaitForStateAsync(() => _hiddenToTray && !AppWindow.IsVisible, "minimize-to-tray");
            Step("Hidden to tray; launching secondary");
            if (pane.State != SessionState.Connected) throw new Exception("Minimize interrupted SSH");
            var secondaryInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            secondaryInfo.ArgumentList.Add("--ui-smoke");
            using (var secondary = Process.Start(secondaryInfo) ?? throw new Exception("Secondary instance did not start"))
            {
                Step($"Secondary PID {secondary.Id}; original PID {Environment.ProcessId}");
                try { await secondary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
                finally { if (!secondary.HasExited) secondary.Kill(true); }
                if (secondary.ExitCode != 0) throw new Exception("Secondary process did not exit cleanly");
                Step("Secondary exited cleanly");
            }
            await WaitForStateAsync(() => !_hiddenToTray && AppWindow.IsVisible, "secondary instance restore");
            Pass("A real tray icon exists; minimizing keeps SSH alive and a second launch restores the same window");
            Step("Close-to-tray requested");
            // Window.Close() intentionally bypasses AppWindow.Closing. Send the
            // native close request used by the title-bar button for this regression.
            using (var current = Process.GetCurrentProcess())
                if (!current.CloseMainWindow()) throw new Exception("Native close request was not delivered");
            await WaitForStateAsync(() => _hiddenToTray && !AppWindow.IsVisible, "close-to-tray");
            RestoreFromExternalActivation();
            await WaitForStateAsync(() => !_hiddenToTray && AppWindow.IsVisible, "restore after close");
            await pane.VerifyNativeViewportAsync("restore from tray");
            await pane.VerifyServerInformationAsync();
            if (pane.State != SessionState.Connected) throw new Exception("Close-to-tray interrupted SSH");
            Pass("Close-to-tray preserves the session and can restore the existing window");
            await SavePreferencesAsync(originalPreferences);
            await pane.SendSmokeInputAsync("after-settings-and-tray\n");
            await WaitForTerminalTextAsync(pane, "ECHO after-settings-and-tray");
            var pendingReconnect = pane.ReconnectAsync();
            await pane.DisconnectAsync();
            await pendingReconnect;
            if (pane.State != SessionState.Disconnected) throw new Exception("Manual disconnect lost to pending reconnect");
            Pass("Manual disconnect wins over an overlapping manual reconnect");
            Title = "Terminal · GUI smoke passed";
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"), JsonSerializer.Serialize(new { passed = true, checks }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            ShowError(ex.ToString());
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"), JsonSerializer.Serialize(new { passed = false, checks, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private async Task VerifyProfileContextMenuAsync()
    {
        var savedProfiles = _allProfiles.ToArray();
        var savedSelection = SelectedProfile?.Id;
        var savedSearch = SearchBox.Text;
        MenuFlyout? menu = null;
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object? sender, object args) => opened.TrySetResult();
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        try
        {
            // This is an in-memory fixture only. No profile store or action handlers
            // are invoked, so the test cannot edit/delete a real saved connection.
            var selected = new ConnectionProfile { Name = "Context A", Host = "127.0.0.1", Username = "smoke" };
            var target = new ConnectionProfile { Name = "Context B", Host = "127.0.0.2", Username = "smoke" };
            _allProfiles.Clear();
            _allProfiles.AddRange([selected, target]);
            SearchBox.Text = "";
            RefreshProfiles(selected.Id);
            ProfileList.ScrollIntoView(_visibleProfiles.Single(row => row.Profile.Id == target.Id));
            ProfileList.UpdateLayout();
            await WaitForStateAsync(() => ProfileList.ContainerFromIndex(1) is ListViewItem, "host context-menu container realization");
            var targetContainer = (ListViewItem)ProfileList.ContainerFromIndex(1);
            menu = targetContainer.ContextFlyout as MenuFlyout
                ?? throw new Exception("The host row has no native context menu");
            menu.Opened += OnOpened;
            menu.Closed += OnClosed;
            // Show the actual container's ContextFlyout, the same flyout used by
            // right-click/keyboard context requests, without injecting user input.
            menu.ShowAt(targetContainer);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var actions = menu.Items.OfType<MenuFlyoutItem>().ToArray();
            if (actions.Length != 2 ||
                actions[0].Text != Localization.Text("Edit connection", "编辑连接") ||
                actions[1].Text != Localization.Text("Delete connection", "删除连接"))
                throw new Exception("The host context menu is missing its localized Edit/Delete actions");
            if (!ReferenceEquals(menu.Target, targetContainer) ||
                actions.Any(action => !action.IsEnabled || !ReferenceEquals(action.Tag, target)))
                throw new Exception("Host context actions did not bind to the row whose menu opened");
            if (!ReferenceEquals(SelectedProfile, selected))
                throw new Exception("Opening a different row's context menu changed the selected connection");
            menu.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (menu is not null)
            {
                menu.Hide();
                menu.Opened -= OnOpened;
                menu.Closed -= OnClosed;
            }
            _allProfiles.Clear();
            _allProfiles.AddRange(savedProfiles);
            SearchBox.Text = savedSearch;
            RefreshProfiles(savedSelection);
        }
    }

    private static async Task WaitForTerminalTextAsync(TerminalPane pane, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var actual = "";
        while (DateTime.UtcNow < deadline)
        {
            actual = await pane.InspectTerminalAsync();
            if (actual.Contains(expected, StringComparison.Ordinal)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Terminal did not render '{expected}'. Actual: {actual}");
    }

    private static async Task WaitForStateAsync(Func<bool> predicate, string name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(50);
        if (!predicate()) throw new Exception("Native behavior failed: " + name);
    }
}
#endif
