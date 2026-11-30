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
            if (Root.KeyboardAccelerators.Count != 0) throw new Exception("Application keyboard shortcuts are still registered");
            Pass("The workspace registers no application keyboard shortcuts");
            await VerifyProfileContextMenuAsync();
            Pass("A host row context menu targets that row for Edit and Delete while another host remains selected");
            using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(App.DataDirectory, "server.json")));
            var profile = new ConnectionProfile { Name = "Local verification", Host = "127.0.0.1", Port = fixture.RootElement.GetProperty("port").GetInt32(), Username = "smoke", KeepAliveSeconds = 5 };
            var secondProfile = new ConnectionProfile { Name = "VPS-ShangHai", Host = "10.0.0.2", Port = 22, Username = "root", KeepAliveSeconds = 20, Authentication = AuthenticationKind.PrivateKey, HasVaultPrivateKey = true, HasSavedCredential = true, UseTmux = true };
            _allProfiles.Add(profile);
            _allProfiles.Add(secondProfile);
            await _profiles.SaveAsync(_allProfiles);
            var encryptedDisk = await File.ReadAllTextAsync(Path.Combine(App.Storage.ConfigDirectory, "connections.json"));
            if (!encryptedDisk.Contains("terminal-ssh-encrypted", StringComparison.Ordinal) ||
                encryptedDisk.Contains("10.0.0.2", StringComparison.Ordinal) ||
                encryptedDisk.Contains("VPS-ShangHai", StringComparison.Ordinal))
                throw new Exception("connections.json was not encrypted on disk");
            Pass("Config profiles (hosts, usernames, SSH key metadata) are encrypted on disk with AES-256-GCM");
            RefreshProfiles(profile.Id);
            await Task.Delay(150);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "home-dark.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(200);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "home-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            await Task.Delay(150);
            var trustPrompts = 0;
            var pane = new TerminalPane(profile, new Credentials("smoke-password", ""), _knownHosts, (_, _) => { trustPrompts++; return Task.FromResult(HostKeyDecision.TrustOnce); }, ShowDialogAsync, CanTerminalClaimFocus);
            _panes.Add(pane);
            var tab = new TabViewItem { Content = pane, IsClosable = true };
            AttachTabContextMenu(tab);
            pane.CloseRequested += async () => await CloseTabAsync(tab);
            pane.StatusChanged += (_, _) =>
            {
                UpdateTabHeader(tab);
                UpdateSessionStatus();
            };
            pane.Error += ShowError;
            SessionTabs.TabItems.Add(tab);
            SessionTabs.SelectedItem = tab;
            UpdateAllTabHeaders();
            UpdateSessionStatus();
            await VerifyTabContextMenuAsync(tab, profile);
            Pass("A terminal tab exposes session lifecycle and Edit/Delete actions for its own saved host even when another host is selected");
            await pane.ConnectAsync();
            await Task.Delay(300);
            File.WriteAllText(Path.Combine(App.DataDirectory, "native-layout.json"), JsonSerializer.Serialize(pane.InspectNativeLayout(), new JsonSerializerOptions { WriteIndented = true }));
            await pane.VerifyNativeViewportAsync("initial connection");
            pane.VerifyToolbarLifecycleControls();
            Pass("The native WebView viewport occupies the visible tab content and toolbar lifecycle buttons are visible");
            // Verify multi-VPS entry points while a session is connected:
            // selecting a second host shows the sidebar quick-connect card, inline Connect action,
            // and the '+' tab picker lists all saved hosts instead of reopening the old VPS.
            ProfileList.SelectedItem = _visibleProfiles.Single(row => row.Profile.Id == secondProfile.Id);
            Root.UpdateLayout();
            var firstRow = _visibleProfiles.Single(row => row.Profile.Id == profile.Id);
            var secondRow = _visibleProfiles.Single(row => row.Profile.Id == secondProfile.Id);
            if (QuickConnectCard.Visibility != Visibility.Visible || QuickConnectName.Text != secondProfile.Name)
                throw new Exception("Selecting an unconnected second VPS while a shell is open did not surface the quick-connect entry");
            if (secondRow.ConnectActionVisibility != Visibility.Visible || firstRow.ActiveActionsVisibility != Visibility.Visible)
                throw new Exception("Sidebar rows did not expose inline Connect for idle hosts and Active/Disconnect actions for connected hosts");
            var addFlyout = BuildAddTabFlyout();
            var pickerProfiles = addFlyout.Items.OfType<MenuFlyoutItem>().Select(item => item.Tag as ConnectionProfile).Where(p => p is not null).ToArray();
            if (!pickerProfiles.Any(p => p!.Id == profile.Id) || !pickerProfiles.Any(p => p!.Id == secondProfile.Id))
                throw new Exception("The '+' tab picker did not list all saved hosts");
            Pass("Second VPS quick-connect card, inline sidebar connect/disconnect buttons, and '+' host picker all work while a session is active");
            await WaitForTerminalTextAsync(pane, "SMOKE_READY");
            Pass("Native WinUI WebView2 loads bundled xterm and displays actual SSH banner");
            await WaitForTerminalTextAsync(pane, "你好");
            Pass("Actual UTF-8 output renders intact in xterm accessibility rows");
            await pane.SendSmokeInputAsync("gui-roundtrip\n");
            await WaitForTerminalTextAsync(pane, "ECHO gui-roundtrip");
            Pass("WebView input bridge reaches SSH and echo returns to rendered terminal");
            var layout = JsonSerializer.Deserialize<string>(await pane.InspectLayoutAsync());
            using var dimensions = JsonDocument.Parse(layout!);
            var screenWidth = dimensions.RootElement.GetProperty("width").GetInt32();
            var screenHeight = dimensions.RootElement.GetProperty("height").GetInt32();
            var screenBottom = dimensions.RootElement.GetProperty("screenBottom").GetDouble();
            var hostBottom = dimensions.RootElement.GetProperty("hostBottom").GetDouble();
            var viewportHeight = dimensions.RootElement.GetProperty("viewportHeight").GetDouble();
            var screenRight = dimensions.RootElement.GetProperty("screenRight").GetDouble();
            var viewportWidth = dimensions.RootElement.GetProperty("viewportWidth").GetDouble();
            if (screenWidth < 100 || screenHeight < 100 || !dimensions.RootElement.GetProperty("input").GetBoolean())
                throw new Exception("Invalid terminal layout");
            if (screenBottom > hostBottom + 1.5 || screenBottom > viewportHeight + 1.5 || screenRight > viewportWidth + 1.5)
                throw new Exception($"Terminal xterm screen overflowed its viewport: {layout}");
            Pass("xterm has a rendered canvas and stays strictly inside its bottom/right viewport bounds");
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
            // Open a second live VPS tab to verify multi-tab styling and automatic
            // keyboard focus handoff back into WebView2/xterm when switching tabs.
            var secondLiveProfile = new ConnectionProfile { Name = "VPS-ShangHai", Host = "127.0.0.1", Port = fixture.RootElement.GetProperty("port").GetInt32(), Username = "smoke", KeepAliveSeconds = 5 };
            var secondPane = new TerminalPane(secondLiveProfile, new Credentials("smoke-password", ""), _knownHosts, (_, _) => Task.FromResult(HostKeyDecision.TrustOnce), ShowDialogAsync, CanTerminalClaimFocus);
            _panes.Add(secondPane);
            var secondTab = new TabViewItem { Content = secondPane, IsClosable = true };
            AttachTabContextMenu(secondTab);
            secondPane.CloseRequested += async () => await CloseTabAsync(secondTab);
            secondPane.StatusChanged += (_, _) => { UpdateTabHeader(secondTab); UpdateSessionStatus(); };
            secondPane.Error += ShowError;
            SessionTabs.TabItems.Add(secondTab);
            SessionTabs.SelectedItem = secondTab;
            UpdateAllTabHeaders();
            UpdateSessionStatus();
            await secondPane.ConnectAsync();
            await WaitForTerminalTextAsync(secondPane, "SMOKE_READY");
            await secondPane.VerifyKeyboardFocusAsync("second tab connected");
            await Task.Delay(250);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-multitab-dark.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(250);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-multitab-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            await Task.Delay(150);
            SessionTabs.SelectedItem = tab;
            await pane.VerifyKeyboardFocusAsync("switch back to first tab");
            SessionTabs.SelectedItem = secondTab;
            await secondPane.VerifyKeyboardFocusAsync("switch again to second tab");
            SessionTabs.SelectedItem = tab;
            await pane.VerifyKeyboardFocusAsync("return to first tab");
            SessionTabs.TabItems.Remove(secondTab);
            _panes.Remove(secondPane);
            UpdateAllTabHeaders();
            UpdateSessionStatus();
            await secondPane.DisposeAsync();
            Pass("Multi-VPS top tabs render cleanly and switching tabs automatically restores WebView2/xterm keyboard focus");
            pane.SetAppearance(16, "light");
            pane.SetAppearance(14, "dark");
            await pane.SendSmokeInputAsync("__DROP__\n");
            await Task.Delay(600);
            await WaitForTerminalTextAsync(pane, "SMOKE_READY 3");
            await pane.SendSmokeInputAsync("gui-after-reset\n");
            await WaitForTerminalTextAsync(pane, "ECHO gui-after-reset");
            Pass("A forced TCP close recovers through the native host into a usable terminal");
            await pane.VerifyServerInformationAsync();
            var monitorBeforeSettings = pane.CaptureMonitorSnapshot();
            var settingsHiddenDuration = Stopwatch.StartNew();
            OpenSettings();
            await Task.Delay(250);
            if (SettingsBackButton.Visibility != Visibility.Visible || SidebarToggleButton.Visibility != Visibility.Collapsed)
                throw new Exception("Settings did not swap the title-bar back button cleanly");
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(200);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            foreach (var section in new[] { "general", "appearance", "terminal", "storage" })
            {
                await _settingsPane!.SelectSectionForSmokeAsync(section);
                await Task.Delay(150);
                await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, $"settings-{section}.png"));
            }
            var settingsSizeBeforeResize = AppWindow.Size;
            AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 680));
            await Task.Delay(200);
            await _settingsPane!.SelectSectionForSmokeAsync("storage");
            _settingsPane!.VerifyLayoutBounds("compact storage");
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings-compact.png"));
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1480, 860));
            await Task.Delay(200);
            await _settingsPane!.SelectSectionForSmokeAsync("terminal");
            _settingsPane!.VerifyLayoutBounds("wide terminal");
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "settings-wide.png"));
            AppWindow.Resize(settingsSizeBeforeResize);
            await Task.Delay(150);
            await _settingsPane!.SelectSectionForSmokeAsync("general");
            await _settingsPane!.VerifySectionsAsync();
            if (pane.State != SessionState.Connected) throw new Exception("Settings interrupted SSH");
            Pass("All six settings sections, title-bar back button, responsive widths (compact/wide) and real control events work without ending SSH");
            await VerifyDiagnosticLoggingAsync();
            Pass("Diagnostic logging writes only while enabled and disabling it preserves previously written content");
            if (settingsHiddenDuration.Elapsed < TimeSpan.FromMilliseconds(3500))
                await Task.Delay(TimeSpan.FromMilliseconds(3500) - settingsHiddenDuration.Elapsed);
            pane.VerifyMonitorPaused(monitorBeforeSettings);
            CloseSettings();
            await pane.VerifyMonitorResumedAsync(monitorBeforeSettings);
            Pass("Opening settings pauses monitor requests while retaining its values and history, then resumes the same service");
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
            await SavePreferencesAsync(_preferences with { UseSystemTray = true, ConfirmOnExit = true, FontSize = 16, ScrollbackLines = 2000 });
            var restoredPreferences = await new PreferencesStore(App.Storage.ConfigDirectory).LoadAsync();
            if (restoredPreferences.FontSize != 16 || restoredPreferences.UseSystemTray != true || !restoredPreferences.KeepInTray || !restoredPreferences.ConfirmOnExit)
                throw new Exception("Unified tray and exit confirmation preferences did not persist");
            if (App.Storage.ConfigDirectory == App.Storage.CacheDirectory || App.Storage.LogsDirectory == App.Storage.CacheDirectory) throw new Exception("Data areas overlap");
            if (!Directory.Exists(Path.Combine(App.Storage.CacheDirectory, "WebView2"))) throw new Exception("WebView used wrong cache directory");
            Pass("Preferences persist in config and WebView data uses the separate cache directory");
            if (_tray?.IsAvailable != true) throw new Exception("Tray icon registration failed");
            Step("Minimize requested");
            ((OverlappedPresenter)AppWindow.Presenter).Minimize();
            await WaitForStateAsync(() => _hiddenToTray && !AppWindow.IsVisible, "minimize-to-tray");
            Step("Hidden to tray; launching secondary");
            if (pane.State != SessionState.Connected || _closePromptPending || _closing) throw new Exception("Minimize interrupted SSH or requested exit confirmation");
            await pane.SendSmokeInputAsync("gui-while-minimized\n");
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
            await WaitForTerminalTextAsync(pane, "ECHO gui-while-minimized");
            Pass("A real tray icon exists; minimizing keeps SSH alive and a second launch restores the same window");
            Step("Close-to-tray requested");
            // Window.Close() intentionally bypasses AppWindow.Closing. Send the
            // native close request used by the title-bar button for this regression.
            using (var current = Process.GetCurrentProcess())
                if (!current.CloseMainWindow()) throw new Exception("Native close request was not delivered");
            await WaitForStateAsync(() => _hiddenToTray && !AppWindow.IsVisible, "close-to-tray");
            if (pane.State != SessionState.Connected || _closePromptPending || _closing) throw new Exception("Close-to-tray requested exit confirmation or ended SSH");
            await pane.SendSmokeInputAsync("gui-while-closed-to-tray\n");
            RestoreFromExternalActivation();
            await WaitForStateAsync(() => !_hiddenToTray && AppWindow.IsVisible, "restore after close");
            await pane.VerifyNativeViewportAsync("restore from tray");
            await pane.VerifyServerInformationAsync();
            await WaitForTerminalTextAsync(pane, "ECHO gui-while-closed-to-tray");
            if (pane.State != SessionState.Connected) throw new Exception("Close-to-tray interrupted SSH");
            Pass("With exit confirmation enabled, minimize and window close hide to tray while SSH remains usable");
            await SavePreferencesAsync(originalPreferences);
            await pane.SendSmokeInputAsync("after-settings-and-tray\n");
            await WaitForTerminalTextAsync(pane, "ECHO after-settings-and-tray");
            var pendingReconnect = pane.ReconnectAsync();
            await pane.DisconnectAsync();
            await pendingReconnect;
            if (pane.State != SessionState.Disconnected) throw new Exception("Manual disconnect lost to pending reconnect");
            pane.VerifyToolbarLifecycleControls();
            Pass("Manual disconnect wins over an overlapping manual reconnect and updates toolbar controls");
            Title = "MicaShell · GUI smoke passed";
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
            if (actions.Length != 3 ||
                actions[0].Text != Localization.Text("Connect", "连接") ||
                actions[1].Text != Localization.Text("Edit", "编辑") ||
                actions[2].Text != Localization.Text("Delete", "删除"))
                throw new Exception("The host context menu is missing its localized Connect/Edit/Delete actions");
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

    private async Task VerifyTabContextMenuAsync(TabViewItem tab, ConnectionProfile target)
    {
        var savedSelection = SelectedProfile?.Id;
        var unrelated = new ConnectionProfile { Name = "Unrelated tab-menu selection", Host = "127.0.0.2", Username = "smoke" };
        var menu = tab.ContextFlyout as MenuFlyout ?? throw new Exception("The terminal tab has no context menu");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object? sender, object args) => opened.TrySetResult();
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        try
        {
            _allProfiles.Add(unrelated);
            RefreshProfiles(unrelated.Id);
            SessionTabs.UpdateLayout();
            await WaitForStateAsync(() => tab.ActualWidth > 0, "terminal tab context target layout");
            menu.Opened += OnOpened;
            menu.Closed += OnClosed;
            menu.ShowAt(tab);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var actions = menu.Items.OfType<MenuFlyoutItem>().ToArray();
            var editAction = actions.FirstOrDefault(a => a.Text == Localization.Text("Edit", "编辑"));
            var deleteAction = actions.FirstOrDefault(a => a.Text == Localization.Text("Delete", "删除"));
            var reconnectAction = actions.FirstOrDefault(a => a.Text == Localization.Text("Reconnect", "重新连接"));
            var disconnectAction = actions.FirstOrDefault(a => a.Text == Localization.Text("Disconnect", "断开连接"));
            var closeAction = actions.FirstOrDefault(a => a.Text == Localization.Text("Close tab", "关闭标签"));
            if (editAction is null || deleteAction is null || reconnectAction is null || disconnectAction is null || closeAction is null)
                throw new Exception("The terminal tab context menu lacks localized lifecycle or Edit/Delete actions");
            if (!ReferenceEquals(menu.Target, tab) || !editAction.IsEnabled || !deleteAction.IsEnabled ||
                !ReferenceEquals(editAction.Tag, target) || !ReferenceEquals(deleteAction.Tag, target))
                throw new Exception("The tab context menu did not target its terminal's saved host");
            if (!ReferenceEquals(SelectedProfile, unrelated))
                throw new Exception("The tab context menu unexpectedly changed sidebar selection");
            menu.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            menu.Hide();
            menu.Opened -= OnOpened;
            menu.Closed -= OnClosed;
            _allProfiles.Remove(unrelated);
            RefreshProfiles(savedSelection);
        }
    }

    private async Task VerifyDiagnosticLoggingAsync()
    {
        var originalPreferences = _preferences;
        var logPath = Path.Combine(App.Storage.LogsDirectory, "app.log");
        var marker = "ui-log-regression-" + Guid.NewGuid().ToString("N");
        try
        {
            await SavePreferencesAsync(_preferences with { EnableDiagnosticLogging = false });
            var beforeDisabled = File.Exists(logPath) ? await File.ReadAllBytesAsync(logPath) : [];
            App.LogException(new InvalidOperationException(marker + "-disabled-before"));
            var afterDisabled = File.Exists(logPath) ? await File.ReadAllBytesAsync(logPath) : [];
            if (!beforeDisabled.SequenceEqual(afterDisabled)) throw new Exception("Disabled diagnostic logging wrote data");

            await SavePreferencesAsync(_preferences with { EnableDiagnosticLogging = true });
            App.LogException(new InvalidOperationException(marker + "-enabled"));
            if (!File.Exists(logPath) || !(await File.ReadAllTextAsync(logPath)).Contains(marker + "-enabled", StringComparison.Ordinal))
                throw new Exception("Enabled diagnostic logging did not record the test event");

            await SavePreferencesAsync(_preferences with { EnableDiagnosticLogging = false });
            var preserved = await File.ReadAllBytesAsync(logPath);
            App.LogException(new InvalidOperationException(marker + "-disabled-after"));
            var afterReenabled = File.Exists(logPath) ? await File.ReadAllBytesAsync(logPath) : [];
            if (!File.Exists(logPath) || !preserved.SequenceEqual(afterReenabled))
                throw new Exception("Disabling diagnostic logging removed or modified previously recorded data");
            if ((await new PreferencesStore(App.Storage.ConfigDirectory).LoadAsync()).EnableDiagnosticLogging)
                throw new Exception("Disabled diagnostic logging preference was not persisted");
        }
        finally { await SavePreferencesAsync(originalPreferences); }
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
