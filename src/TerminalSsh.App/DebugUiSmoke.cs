#if DEBUG
using System.Text.Json;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;

namespace TerminalSsh.App;

public sealed partial class MainWindow
{
    // Explicit local-only development harness. This code is absent from Release builds.
    private async Task RunUiSmokeAsync()
    {
        var checks = new List<string>();
        void Step(string text) => File.AppendAllText(Path.Combine(App.DataDirectory, "ui-progress.log"), $"{DateTimeOffset.Now:O} {text} [windowVisible={AppWindow.IsVisible}, hiddenToTray={_hiddenToTray}, minimized={_minimizedToTaskbar}]\n");
        void Pass(string text) { checks.Add(text); Step(text); }
        try
        {
            if (Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_CASE") == "workspace-mica")
            {
                if (IsHighContrast || App.Storage.Mode != "test") throw new InvalidOperationException("Workspace material checks require isolated storage and a standard Windows contrast theme.");
                var language = Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_LANGUAGE");
                if (Localization.CurrentLanguage != language || NewConnectionLabel.Text != Localization.Text("New connection", "新建连接"))
                    throw new InvalidOperationException("Unexpected language for the workspace fixture");
                await VerifyWorkspaceMicaAsync();
                Pass("Light and dark Overview show saved hosts before statistics, keep connection actions accessible at compact widths, and restore the selected host after an empty search");
                await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"),
                    JsonSerializer.Serialize(new { passed = true, checks, focusedCase = "workspace-mica", language, systemHighContrast = IsHighContrast }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
            if (Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_CASE") == "settings-materials")
            {
                if (IsHighContrast)
                    throw new InvalidOperationException("System High Contrast is active. The light/dark material test requires a standard Windows contrast theme.");
                OpenSettings("appearance");
                await _settingsPane!.VerifyInputMaterialsForSmokeAsync(name =>
                    DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, name)));
                Pass("Light and dark settings show translucent choices, numbers, ordinary buttons and master-password fields, including native input focus");
                await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"),
                    JsonSerializer.Serialize(new { passed = true, checks, focusedCase = "settings-materials", systemHighContrast = IsHighContrast }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
            if (Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_CASE") == "private-key-source")
            {
                using var focusedFixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(App.DataDirectory, "server.json")));
                await VerifyPrivateKeySourceSelectionAsync(focusedFixture.RootElement);
                Pass("Native private-key source cancel, typed path, browse and re-import preserve the intended source and authenticate with the chosen key");
                await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"),
                    JsonSerializer.Serialize(new { passed = true, checks, focusedCase = "private-key-source" }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
            var expectedLanguage = Environment.GetEnvironmentVariable("TERMINAL_SSH_SMOKE_LANGUAGE") ?? "en-US";
            if (Localization.CurrentLanguage != expectedLanguage) throw new Exception("Wrong UI language");
            if (NewConnectionLabel.Text != Localization.Text("New connection", "新建连接")) throw new Exception("XAML localization failed");
            Pass($"Native XAML and runtime culture use {expectedLanguage}");
            if (Root.KeyboardAccelerators.Count != 0) throw new Exception("Application keyboard shortcuts are still registered");
            Pass("The workspace registers no application keyboard shortcuts");
            if (NewConnectionLabel.FontFamily.Source != App.ResolveGuiFontFamily(_preferences).Source)
                throw new Exception("The saved interface font was not applied at startup");
            Pass("The saved interface font is applied at startup before opening Settings");
            await VerifyStartupRecoveryFailureAsync();
            Pass("Invalid pending vault recovery disables profile mutations, preserves files, and supports retry");
            VerifyContrastPalettes();
            Pass("Session indicators and secondary text resolve the HighContrast system resources");
            await VerifyCanceledConnectionOpeningAsync();
            Pass("Canceling the window lifetime during delayed credential loading cannot create a terminal or show a credential prompt");
            await VerifyVaultUnlockRetryAsync();
            Pass("Master-password unlock tolerates repeated incorrect entries and cancellation using an isolated vault");
            await SettingsPane.VerifySaveAndCredentialErrorsForSmokeAsync(App.Storage);
            Pass("Settings are disabled during pending saves, consecutive changes persist, and corrupt credentials show a recoverable error");
            await VerifyProfileContextMenuAsync();
            Pass("A host row context menu targets that row for Edit and Delete while another host remains selected");
            using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(App.DataDirectory, "server.json")));
            VerifyOverviewSessionStatuses();
            Pass("Overview and sidebar share accurate Connecting, Reconnecting, Failed and mixed-session state labels and colors");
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
            // Verify sidebar host selection synchronizes with the right-hand view:
            // 1) Selecting an unconnected host while a shell is active switches the main pane to Overview
            //    showing that host's details + background sessions banner (instead of showing the other VPS).
            // 2) Selecting the connected host again switches immediately back to its live terminal tab.
            ProfileList.SelectedItem = _visibleProfiles.Single(row => row.Profile.Id == secondProfile.Id);
            Root.UpdateLayout();
            var firstRow = _visibleProfiles.Single(row => row.Profile.Id == profile.Id);
            var secondRow = _visibleProfiles.Single(row => row.Profile.Id == secondProfile.Id);
            if (HomeView.Visibility != Visibility.Visible || SessionsView.Visibility != Visibility.Collapsed ||
                SelectedNameText.Text != secondProfile.Name || ActiveSessionsBanner.Visibility != Visibility.Visible)
                throw new Exception("Selecting an unconnected host in the sidebar did not switch the main area to Overview for that host");
            await Task.Delay(150);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "home-selected-unconnected.png"));
            Root.RequestedTheme = ElementTheme.Light;
            await Task.Delay(200);
            await VerifyOverviewPaletteAsync();
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "overview-light.png"));
            Root.RequestedTheme = ElementTheme.Dark;
            ProfileList.SelectedItem = firstRow;
            Root.UpdateLayout();
            if (SessionsView.Visibility != Visibility.Visible || HomeView.Visibility != Visibility.Collapsed || !ReferenceEquals(SelectedTerminal, pane))
                throw new Exception("Selecting a connected host in the sidebar did not switch back to its live terminal");
            if (secondRow.ConnectActionVisibility != Visibility.Visible || firstRow.ActiveActionsVisibility != Visibility.Visible)
                throw new Exception("Sidebar rows did not expose inline Connect for idle hosts and Active/Disconnect actions for connected hosts");
            var addFlyout = BuildAddTabFlyout();
            var pickerProfiles = addFlyout.Items.OfType<MenuFlyoutItem>().Select(item => item.Tag as ConnectionProfile).Where(p => p is not null).ToArray();
            if (!pickerProfiles.Any(p => p!.Id == profile.Id) || !pickerProfiles.Any(p => p!.Id == secondProfile.Id))
                throw new Exception("The '+' tab picker did not list all saved hosts");
            Pass("Sidebar host selection syncs Overview and active terminals, all three statistic tiles use native card colors, and '+' lists all hosts");
            VerifyHostSearch(pane, profile, secondProfile);
            Pass("Host search matches name/address/user/group, handles no results, and clears without replacing the active terminal");
            // Verify native right-click terminal context menu items (Copy, Paste, Select all, Clear terminal — no duplicate Disconnect).
            var ctxWithSel = pane.BuildTerminalContextMenu(hasSelection: true, selection: "selected-smoke");
            var ctxItems = ctxWithSel.Items.OfType<MenuFlyoutItem>().ToArray();
            var copyItem = ctxItems.FirstOrDefault(i => i.Text == Localization.Text("Copy", "复制"));
            var pasteItem = ctxItems.FirstOrDefault(i => i.Text == Localization.Text("Paste", "粘贴"));
            var selectAllItem = ctxItems.FirstOrDefault(i => i.Text == Localization.Text("Select all", "全选"));
            var clearItem = ctxItems.FirstOrDefault(i => i.Text == Localization.Text("Clear terminal", "清空终端"));
            var duplicateDisconnect = ctxItems.FirstOrDefault(i => i.Text == Localization.Text("Disconnect", "断开连接"));
            if (copyItem is null || !copyItem.IsEnabled || pasteItem is null || selectAllItem is null || clearItem is null || duplicateDisconnect is not null)
                throw new Exception("Terminal right-click context menu items did not match expected Copy/Paste/Select all/Clear actions");
            var ctxNoSel = pane.BuildTerminalContextMenu(hasSelection: false, selection: "");
            var copyDisabled = ctxNoSel.Items.OfType<MenuFlyoutItem>().FirstOrDefault(i => i.Text == Localization.Text("Copy", "复制"));
            if (copyDisabled is null || copyDisabled.IsEnabled)
                throw new Exception("Terminal right-click Copy action should be disabled when nothing is selected");
            Pass("Terminal right-click context menu exposes Copy, Paste, Select all, and Clear terminal without redundant Disconnect");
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
            using (var lightAppearance = JsonDocument.Parse(await pane.InspectAppearanceAsync()))
            {
                var appearance = lightAppearance.RootElement;
                if (appearance.GetProperty("background").GetString() != "rgba(0, 0, 0, 0)" ||
                    appearance.GetProperty("webBackgroundAlpha").GetInt32() != 0 ||
                    appearance.GetProperty("nativeLightSurfaceAlpha").GetInt32() != 128 ||
                    appearance.GetProperty("nativeLightSurfaceColor").GetString() != "#80FFFFFF" ||
                    appearance.GetProperty("frontendRevision").GetString() != "ssh-mica-transparent-20261201" ||
                    !(appearance.GetProperty("source").GetString() ?? "").StartsWith("https://terminal-" + appearance.GetProperty("frontendHash").GetString()![..16] + ".local/", StringComparison.Ordinal))
                    throw new Exception("The live light terminal did not expose its Mica surface: " + appearance);
                await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "terminal-light-appearance.json"), appearance.GetRawText());
            }
            await VerifyWorkspaceMaterialsAsync();
            Pass("Light workspace panels share low-opacity neutral Mica layers around the transparent terminal");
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
            foreach (var kind in new[] { Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.GpuProcessExited,
                Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.UtilityProcessExited,
                Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessUnresponsive })
                await secondPane.HandleProcessFailureAsync(kind);
            await secondPane.SendSmokeInputAsync("after-recoverable-webview-event\n");
            await WaitForTerminalTextAsync(secondPane, "ECHO after-recoverable-webview-event");
            SessionTabs.SelectedItem = tab;
            await pane.VerifyKeyboardFocusAsync("return to first tab");
            await secondPane.HandleProcessFailureAsync(Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessExited);
            if (secondPane.State != SessionState.Disconnected)
                throw new InvalidOperationException("Losing the terminal document did not close its SSH session");
            Pass("Recoverable WebView2 notifications preserve the live SSH roundtrip and a main renderer exit disconnects the affected tab");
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
            await pane.VerifyDelayedClipboardAsync();
            Pass("Delayed clipboard input is discarded across automatic reconnect, disconnect, and leaving the terminal");
            await pane.VerifyServerInformationAsync();
            await VerifyTerminalFontSizeIsolationAsync(pane);
            Pass("SSH text retains its monospace family while terminal font size remains independently configurable");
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
            pane.VerifyMonitorPaused(monitorBeforeSettings);
            await _settingsPane!.VerifySectionsAsync(async family =>
            {
                await VerifyGuiFontPresentationAsync(pane, family);
            });
            Pass("Native interface font choices update workspace, Settings and dialogs while SSH text keeps its monospace font");
            monitorBeforeSettings = pane.CaptureMonitorSnapshot();
            settingsHiddenDuration.Restart();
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
            await WaitForStateAsync(() => AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }, "minimize-to-taskbar");
            if (_hiddenToTray || !AppWindow.IsVisible) throw new Exception("Minimize button unexpectedly hid window to tray instead of minimizing to the taskbar");
            Step("Minimized to taskbar; launching secondary");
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
            await WaitForStateAsync(() => !_hiddenToTray && AppWindow.IsVisible && AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Minimized }, "secondary instance restore");
            await WaitForTerminalTextAsync(pane, "ECHO gui-while-minimized");
            Pass("Minimize button stays on the Windows taskbar while keeping SSH alive and secondary launch restores it");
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
            Pass("With Close to system tray enabled, window close (×) hides to tray while minimize (-) stays on the taskbar");
            await SavePreferencesAsync(originalPreferences);
            await pane.SendSmokeInputAsync("after-settings-and-tray\n");
            await WaitForTerminalTextAsync(pane, "ECHO after-settings-and-tray");
            var pendingReconnect = pane.ReconnectAsync();
            await pane.DisconnectAsync();
            await pendingReconnect;
            if (pane.State != SessionState.Disconnected) throw new Exception("Manual disconnect lost to pending reconnect");
            pane.VerifyToolbarLifecycleControls();
            Pass("Manual disconnect wins over an overlapping manual reconnect and updates toolbar controls");
            await VerifyAuthenticationRecoveryAsync(fixture.RootElement);
            Pass("Real SSH authentication failures recover through native password/key dialogs in the same tab; cancel, reentry, failed-save and network-only reconnect paths remain safe");
            await VerifyPrivateKeySourceSelectionAsync(fixture.RootElement);
            Pass("Editing an imported private key switches typed and browsed paths to the actual new key; re-import and cancel preserve their intended sources and saved passphrase");
            SessionTabs.SelectedItem = tab;
            _showHomeExplicitly = false;
            SyncSidebarSelectionToActiveTab();
            UpdateSessionStatus();
            UpdateActivePane();
            try
            {
                await pane.ReconnectAsync();
                await pane.VerifyOutputFlowAsync();
                await WaitForTerminalTextAsync(pane, "FLOW_BURST_DONE");
                Pass("Actual SSH output bursts are parsed in a background terminal with bounded chunks and renderer acknowledgements");
            }
            finally { await pane.DisconnectAsync(); }
            VerifySshOnlyWorkspace();
            Pass("Overview, sidebar and tab picker contain only SSH actions with no local shell launchers");
            Title = "MicaShell · GUI smoke passed";
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"), JsonSerializer.Serialize(new { passed = true, checks }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            ShowError(ex.ToString());
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "ui-result.json"), JsonSerializer.Serialize(new { passed = false, checks, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private async Task VerifyWorkspaceMicaAsync()
    {
        var host = new ConnectionProfile
        {
            Name = Localization.Text("Build server", "构建服务器"), Host = "build.example.test", Username = "deploy",
            Authentication = AuthenticationKind.PrivateKey, PrivateKeyPath = "fixture-key",
            HasSavedCredential = true, UseTmux = true, Group = Localization.Text("Development", "开发")
        };
        _allProfiles.Add(host);
        var staging = new ConnectionProfile { Name = Localization.Text("Staging", "预发布"), Host = "staging.example.test", Username = "ops" };
        _allProfiles.Add(staging);
        RefreshProfiles(host.Id);
        var normalSize = AppWindow.Size;
        var reports = new List<object>();
        try
        {
            foreach (var (width, height, sidebar) in new[]
            {
                (1526, 1018, true), (2100, 1050, true), (2100, 1050, false),
                (900, 650, false), (900, 650, true), (1526, 1018, true)
            })
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
                if (_sidebarOpen != sidebar) ToggleSidebar_Click(SidebarToggleButton, new RoutedEventArgs());
                await Task.Delay(250);
                Root.UpdateLayout();
                var report = InspectOverviewWindowEdges(out var failures);
                reports.Add(report);
                await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "overview-window-bounds.json"),
                    JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
                if (failures.Count > 0)
                    throw new InvalidOperationException($"Overview at {width}x{height}, sidebar={sidebar}: " + string.Join(" | ", failures));
            }
        }
        finally
        {
            AppWindow.Resize(normalSize);
            if (!_sidebarOpen) ToggleSidebar_Click(SidebarToggleButton, new RoutedEventArgs());
        }
        foreach (var (mode, theme) in new[] { ("light", ElementTheme.Light), ("dark", ElementTheme.Dark) })
        {
            await SavePreferencesAsync(_preferences with { Theme = mode });
            OpenSettings("appearance");
            await Task.Delay(150);
            if (SettingsHost.Visibility != Visibility.Visible) throw new InvalidOperationException("Settings did not open");
            CloseSettings();
            SidebarToggleButton.Focus(FocusState.Programmatic);
            Root.UpdateLayout();
            await Task.Delay(200);
            if (Root.ActualTheme != theme || HomeView.Visibility != Visibility.Visible ||
                SelectedNameText.Text != host.Name || _panes.Count != 0 || Notice.IsOpen ||
                SidebarSessionStatus.Visibility == Visibility.Visible || QuickConnectCard.Visibility == Visibility.Visible)
                throw new InvalidOperationException("The workspace did not return to the selected offline host");
            await VerifyWorkspaceMaterialsAsync();
            await VerifyOverviewPaletteAsync();
            await VerifyOverviewLayoutAsync("wide", host);
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, $"overview-{mode}.png"));
            var shortHost = host.Host;
            try
            {
                host.Host = "ci-release-artifacts-01.production.eu-west.internal.build-platform.example.test";
                RefreshProfiles(host.Id);
                AppWindow.Resize(new Windows.Graphics.SizeInt32(900, 650));
                await Task.Delay(250);
                Root.UpdateLayout();
                await VerifyOverviewLayoutAsync("compact", host);
                await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, $"overview-{mode}-compact.png"));
            }
            finally
            {
                host.Host = shortHost;
                AppWindow.Resize(normalSize);
                RefreshProfiles(host.Id);
            }
        }
        ProfileList.SelectedItem = _visibleProfiles.Single(row => row.Profile.Id == staging.Id);
        SearchBox.Text = "no-such-host.invalid";
        await WaitForStateAsync(() => _visibleProfiles.Count == 0 && NoProfiles.Visibility == Visibility.Visible &&
            ClearOverviewSearchButton.ActualWidth > 0, "empty host search");
        if (SelectedHostCard.Visibility == Visibility.Visible || QuickLaunchSection.Visibility == Visibility.Visible ||
            DetailConnectButton.IsEnabled || NoSearchResultsCard.Visibility != Visibility.Visible ||
            ClearOverviewSearchButton.ActualWidth <= 0)
            throw new InvalidOperationException("The empty search still advertises the selected host or the first-run action");
        var clearPeer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(ClearOverviewSearchButton);
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)clearPeer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await WaitForStateAsync(() => _visibleProfiles.Count == 2 && SelectedProfile?.Id == staging.Id &&
            QuickLaunchSection.Visibility == Visibility.Visible && SelectedHostCard.Visibility == Visibility.Visible &&
            NoSearchResultsCard.Visibility == Visibility.Collapsed && SearchBox.Text.Length == 0, "restored search selection");
    }

    private object InspectOverviewWindowEdges(out List<string> failures)
    {
        var errors = new List<string>();
        var bounds = new Dictionary<string, double[]>();
        var frame = Bounds(MainContentFrame);
        var left = Math.Max(0, frame.X);
        var right = Math.Min(Root.ActualWidth, frame.Right);
        if (frame.X < -1 || frame.Right > Root.ActualWidth + 1)
            errors.Add($"MainContentFrame [{frame.X:F0},{frame.Right:F0}] outside client [0,{Root.ActualWidth:F0}]");
        var header = (Grid)((StackPanel)NewConnectionButton.Parent).Parent;
        Check("header", header, section: true);
        Check("selected host", SelectedHostCard, section: true);
        Check("saved hosts", QuickLaunchSection, section: true);
        Check("summary", OverviewSummary, section: true);
        Check("connect", DetailConnectButton);
        Check("edit", DetailEditButton);
        Check("delete", DeleteButton);
        Check("copy", CopyEndpointButton);
        foreach (var (button, i) in SmokeVisualDescendants<Button>(header).Select((button, i) => (button, i)))
            Check($"toolbar {i}", button);
        foreach (var (button, i) in OverviewSummary.Children.OfType<Button>().Select((button, i) => (button, i)))
            Check($"summary {i}", button);
        for (var i = 0; i < _visibleProfiles.Count; i++)
        {
            if (QuickLaunchRepeater.TryGetElement(i) is not FrameworkElement row)
                throw new InvalidOperationException($"Expected visible host row {i} in two-host window geometry fixture");
            foreach (var (button, j) in SmokeVisualDescendants<Button>(row).Where(item => item.Visibility == Visibility.Visible).Select((button, j) => (button, j)))
                Check($"host row {i} action {j}", button);
        }
        failures = errors;
        return new { window = new { AppWindow.Size.Width, AppWindow.Size.Height }, sidebar = _sidebarOpen,
            scale = Root.XamlRoot.RasterizationScale, rootWidth = Root.ActualWidth, frame = new[] { frame.X, frame.Right }, bounds, errors };

        Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(Root).TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        void Check(string label, FrameworkElement element, bool section = false)
        {
            var rect = Bounds(element);
            bounds.Add(label, [rect.X, rect.Right]);
            if (rect.Width <= 0 || rect.X < left - 1 || rect.Right > right + 1)
                errors.Add($"{label} [{rect.X:F0},{rect.Right:F0}] outside visible [{left:F0},{right:F0}]");
            if (section && (rect.X - left < 8 || rect.X - left > 48 || right - rect.Right < 8 || right - rect.Right > 48))
                errors.Add($"{label} has unexpected left/right insets {rect.X - left:F0}/{right - rect.Right:F0} DIP");
        }
    }

    private async Task VerifyOverviewLayoutAsync(string size, ConnectionProfile host)
    {
        HomeView.ChangeView(null, 0, null, disableAnimation: true);
        Root.UpdateLayout();
        await WaitForStateAsync(() => QuickLaunchRepeater.TryGetElement(0) is FrameworkElement { ActualHeight: > 0 }, "first host row layout");
        var first = (FrameworkElement)QuickLaunchRepeater.TryGetElement(0);
        var row = Bounds(first);
        var summary = Bounds(OverviewSummary);
        var card = Bounds(SelectedHostCard);
        var action = Bounds(DetailConnectButton);
        var copy = Bounds(CopyEndpointButton);
        if (row.Y < card.Bottom - 1 || row.Bottom > summary.Y + 1 || row.Y >= HomeView.ViewportHeight)
            throw new InvalidOperationException($"Host rows are not reachable before statistics at {size}: selected={card} first={row} summary={summary} viewport={HomeView.ViewportHeight}");
        if (!DetailConnectButton.IsEnabled || action.Width < 30 || action.Height < 24 || !Inside(card, action) ||
            action.X < -1 || action.Right > HomeView.ViewportWidth + 1 || action.Bottom > HomeView.ViewportHeight + 1)
            throw new InvalidOperationException($"Selected connection action is clipped at {size}: action={action} selected={card} viewport={HomeView.ViewportWidth}x{HomeView.ViewportHeight}");
        if (!CopyEndpointButton.IsEnabled || copy.Width <= 0 || !Inside(card, copy) ||
            SelectedEndpointText.Text != $"{host.Username}@{host.Host}:{host.Port}" || !Inside(card, Bounds(SelectedEndpointText)))
            throw new InvalidOperationException($"Selected endpoint or its copy action is clipped at {size}");
        if (size == "compact" && !SelectedEndpointText.IsTextTrimmed && SelectedEndpointText.TextWrapping == TextWrapping.NoWrap)
            throw new InvalidOperationException("The compact fixture did not exercise long endpoint handling");
        await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, $"overview-layout-{CurrentThemeName}-{size}.json"), JsonSerializer.Serialize(new
        {
            window = new { AppWindow.Size.Width, AppWindow.Size.Height }, viewport = new { HomeView.ViewportWidth, HomeView.ViewportHeight },
            first = row.ToString(), summary = summary.ToString(), selected = card.ToString(), connect = action.ToString(), copy = copy.ToString(),
            endpointTrimmed = SelectedEndpointText.IsTextTrimmed
        }, new JsonSerializerOptions { WriteIndented = true }));

        Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(HomeView).TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        static bool Inside(Windows.Foundation.Rect container, Windows.Foundation.Rect element) =>
            element.X >= container.X - 1 && element.Y >= container.Y - 1 &&
            element.Right <= container.Right + 1 && element.Bottom <= container.Bottom + 1;
    }

    private string CurrentThemeName => Root.ActualTheme.ToString().ToLowerInvariant();

    // Resolve ThemeResource on an element in this window. Its local RequestedTheme
    // can differ from the process or Windows theme used by a dictionary indexer.
    private Dictionary<string, string> InspectThemeBrushes(IEnumerable<string> keys)
    {
        var colors = new Dictionary<string, string>();
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            var probe = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                $"<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Visibility='Collapsed' Background='{{ThemeResource {key}}}'/>");
            Root.Children.Add(probe);
            try { colors.Add(key, BrushColor(probe.Background, key)); }
            finally { Root.Children.Remove(probe); }
        }
        return colors;
    }

    private static string BrushColor(Brush? brush, string name)
    {
        if (brush is not SolidColorBrush solid || solid.Opacity != 1)
            throw new InvalidOperationException($"Expected a system solid brush on {name}: {brush}");
        var color = solid.Color;
        return $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private async Task VerifyWorkspaceMaterialsAsync()
    {
        if (SystemBackdrop is not MicaBackdrop { Kind: Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt })
            throw new InvalidOperationException("The workspace window does not use Mica BaseAlt");
        var keys = new[]
        {
            "WorkspaceSurfaceBrush", "TabViewItemHeaderBackgroundSelected", "WorkspaceCanvasBorderBrush",
            "WorkspaceElevatedBrush", "WorkspaceCardBrush", "SettingsCardBrush", "WorkspaceCardHoverBrush",
            "WorkspacePanelBrush", "WorkspaceInspectorBrush", "WorkspaceFooterBrush",
            "WorkspaceSubtleStrokeBrush", "WorkspaceInputBrush", "WorkspaceSpotlightBorderBrush",
            "SubtleFillColorTransparentBrush"
        };
        var colors = InspectThemeBrushes(keys);
        if (colors["WorkspaceSurfaceBrush"] != colors["TabViewItemHeaderBackgroundSelected"])
            throw new InvalidOperationException("Selected tab header must match WorkspaceSurfaceBrush");
        foreach (var key in new[] { "WorkspaceElevatedBrush", "WorkspaceCardBrush", "SettingsCardBrush" })
            if (colors[key] != colors["WorkspaceCardBrush"])
                throw new InvalidOperationException($"{key} resolved to {colors[key]}, expected WorkspaceCardBrush ({colors["WorkspaceCardBrush"]})");
        foreach (var key in new[] { "WorkspacePanelBrush", "WorkspaceInspectorBrush", "WorkspaceFooterBrush" })
            if (colors[key] != colors["SubtleFillColorTransparentBrush"])
                throw new InvalidOperationException($"{key} resolved to {colors[key]}, expected transparent ({colors["SubtleFillColorTransparentBrush"]})");
        foreach (var translucentKey in new[] { "WorkspaceSurfaceBrush", "WorkspaceCardBrush", "WorkspaceInputBrush" })
        {
            var alpha = Convert.ToByte(colors[translucentKey].Substring(1, 2), 16);
            if (alpha is 0 or 255)
                throw new InvalidOperationException($"{translucentKey} ({colors[translucentKey]}) must remain translucent over MicaAlt");
        }
        await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, $"{CurrentThemeName}-workspace-materials.json"),
            JsonSerializer.Serialize(colors, new JsonSerializerOptions { WriteIndented = true }));
    }

    private async Task VerifyOverviewPaletteAsync()
    {
        const string surface = "WorkspaceSurfaceBrush", canvasStroke = "WorkspaceCanvasBorderBrush";
        const string card = "WorkspaceCardBrush", stroke = "WorkspaceSubtleStrokeBrush";
        const string input = "WorkspaceInputBrush", spotlightStroke = "WorkspaceSpotlightBorderBrush";
        const string primary = "TextFillColorPrimaryBrush", secondary = "TextFillColorSecondaryBrush";
        var palette = InspectThemeBrushes([surface, canvasStroke, card, stroke, input, spotlightStroke, primary, secondary]);
        var observed = new Dictionary<string, string>();
        Check("mainSurface", MainContentFrame.Background, surface);
        Check("mainSurface.stroke", MainContentFrame.BorderBrush, canvasStroke);
        Check("sidebar.search", SearchBox.Background, input);
        foreach (var (name, label) in new[] { ("hosts", OverviewHostsValue), ("vault", OverviewVaultValue), ("profile", OverviewProfileValue) })
        {
            DependencyObject? parent = label;
            while (parent is not null && parent is not Button) parent = VisualTreeHelper.GetParent(parent);
            if (parent is not Button button) throw new InvalidOperationException($"No actionable Overview tile for {name}");
            Check(name + ".fill", button.Background, card);
            Check(name + ".stroke", button.BorderBrush, stroke);
            Check(name + ".text", label.Foreground, primary);
            var caption = SmokeVisualDescendants<TextBlock>(button).First(text =>
                text != label && text.Text.Length > 1 && !string.IsNullOrWhiteSpace(text.Text));
            Check(name + ".caption", caption.Foreground, secondary);
        }
        if (SelectedHostCard.Background is not LinearGradientBrush spotlight || spotlight.GradientStops.Count < 2 ||
            spotlight.GradientStops.Any(stop => stop.Color.A is 0 or 255))
            throw new InvalidOperationException("SelectedHostCard must use a translucent frosted Mica spotlight gradient");
        observed.Add("selectedHost.fill", string.Join("->", spotlight.GradientStops.Select(stop => $"#{stop.Color.A:X2}{stop.Color.R:X2}{stop.Color.G:X2}{stop.Color.B:X2}")));
        Check("selectedHost.stroke", SelectedHostCard.BorderBrush, spotlightStroke);
        var selected = SelectedProfile ?? throw new InvalidOperationException("Missing selected host");
        var cards = _visibleProfiles.Select((row, index) => QuickLaunchRepeater.TryGetElement(index)).OfType<Border>().ToArray();
        if (cards.Length == 0) throw new InvalidOperationException("No realized quick-launch host cards");
        for (var i = 0; i < cards.Length; i++)
        {
            Check($"quickHost.{i}.fill", cards[i].Background, card);
            if (_visibleProfiles[i].Profile.Id == selected.Id)
            {
                var selectedBorder = BrushColor(cards[i].BorderBrush, $"quickHost.{i}.stroke");
                if (selectedBorder == palette[stroke])
                    throw new InvalidOperationException("The selected quick-launch card should show its host accent border");
                observed.Add($"quickHost.{i}.stroke", selectedBorder);
            }
            else
            {
                Check($"quickHost.{i}.stroke", cards[i].BorderBrush, stroke);
            }
        }
        Check("selectedHost.metadata", SelectedHostMetadata.Foreground, secondary);
        var chipTexts = string.Join(" ", SmokeVisualDescendants<TextBlock>(SelectedHostChips).Select(text => text.Text));
        if (SelectedHostMetadata.TextWrapping == TextWrapping.NoWrap ||
            chipTexts.Contains("tmux", StringComparison.OrdinalIgnoreCase) != selected.UseTmux ||
            !SelectedHostMetadata.Text.Contains(selected.KeepAliveSeconds.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("Selected host footer must wrap and show its keepalive and tmux settings");
        await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, $"overview-palette-{CurrentThemeName}.json"),
            JsonSerializer.Serialize(observed, new JsonSerializerOptions { WriteIndented = true }));

        void Check(string element, Brush brush, string key)
        {
            var actual = BrushColor(brush, element);
            if (actual != palette[key]) throw new InvalidOperationException($"{element} is {actual}, expected {key} ({palette[key]})");
            observed.Add(element, actual);
        }
    }

    private async Task VerifyTerminalFontSizeIsolationAsync(TerminalPane pane)
    {
        var original = _preferences;
        var guiSize = NewConnectionLabel.FontSize;
        try
        {
            await SavePreferencesAsync(_preferences with { FontSize = 18 });
            await Task.Delay(200);
            using var appearance = JsonDocument.Parse(await pane.InspectAppearanceAsync());
            var family = appearance.RootElement.GetProperty("family").GetString() ?? "";
            if (!family.TrimStart('\'', '"').StartsWith("Consolas", StringComparison.Ordinal) ||
                appearance.RootElement.GetProperty("size").GetString() != "18px" || NewConnectionLabel.FontSize != guiSize)
                throw new Exception("Terminal font size affected GUI typography or lost monospace SSH rendering");
        }
        finally { await SavePreferencesAsync(original); }
    }

    private async Task VerifyGuiFontPresentationAsync(TerminalPane pane, string family)
    {
        var expected = App.ResolveGuiFontFamily(_preferences).Source;
        await Task.Delay(150);
        Root.UpdateLayout();
        if (NewConnectionLabel.FontFamily.Source != expected || SearchBox.FontFamily.Source != expected ||
            GlobalStatusText.FontFamily.Source != expected || _settingsPane!.FontFamily.Source != expected)
            throw new Exception("The saved interface font was not applied to native workspace/Settings text: " + family);
        foreach (var icon in SmokeVisualDescendants<FontIcon>(Root))
            if (icon.FontFamily.Source.Contains("Noto", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Interface font selection replaced an icon glyph font");

        var dialogText = new TextBlock { Text = "MicaShell 界面字体 ABC 123", FontSize = 18 };
        var dialog = new ContentDialog
        {
            Title = Localization.Text("Interface font preview", "界面字体预览"), Content = dialogText,
            CloseButtonText = Localization.Text("Close", "关闭")
        };
        var showing = ShowDialogAsync(dialog);
        try
        {
            await WaitForStateAsync(() => FindDescendantByName<Button>(dialog, "CloseButton") is not null, "interface font dialog");
            await Task.Delay(100);
            if (dialog.FontFamily.Source != expected || dialogText.FontFamily.Source != expected ||
                FindDescendantByName<Button>(dialog, "CloseButton")!.FontFamily.Source != expected)
                throw new Exception("New dialog text did not inherit the selected interface font");
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, $"gui-font-{family}-dialog.png"));
        }
        finally { dialog.Hide(); await showing; }

        CloseSettings();
        Root.UpdateLayout();
        try
        {
            await Task.Delay(200);
            using var appearance = JsonDocument.Parse(await pane.InspectAppearanceAsync());
            var actual = appearance.RootElement.GetProperty("family").GetString() ?? "";
            if (!actual.TrimStart('\'', '"').StartsWith("Consolas", StringComparison.Ordinal) ||
                appearance.RootElement.GetProperty("size").GetString() != $"{_preferences.FontSize}px")
                throw new Exception("Interface font choice changed SSH content typography: " + family);
            var platform = await pane.InspectPlatformFontsAsync();
            await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, $"gui-font-{family}.json"),
                JsonSerializer.Serialize(new { choice = family, expected, labelFont = NewConnectionLabel.FontFamily.Source,
                    searchFont = SearchBox.FontFamily.Source, statusFont = GlobalStatusText.FontFamily.Source,
                    terminal = appearance.RootElement.Clone(), platform = JsonSerializer.Deserialize<JsonElement>(platform) },
                    new JsonSerializerOptions { WriteIndented = true }));
            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, $"gui-font-{family}.png"));
        }
        finally
        {
            SettingsHost.Visibility = Visibility.Visible;
            WorkspaceView.Visibility = Visibility.Collapsed;
            SidebarToggleButton.Visibility = Visibility.Collapsed;
            SettingsBackButton.Visibility = Visibility.Visible;
            TitleSettingsBreadcrumb.Visibility = Visibility.Visible;
            UpdateActivePane();
        }
    }

    private void VerifySshOnlyWorkspace()
    {
        if (Root.FindName("LocalShellSection") is not null || Root.FindName("OverviewLocalShellLaunchers") is not null)
            throw new Exception("A removed local-shell launcher remains in the native workspace");
        if (BuildAddTabFlyout().Items.OfType<MenuFlyoutItem>().Any(item => item.Tag is not null && item.Tag is not ConnectionProfile))
            throw new Exception("The tab picker contains a non-SSH session profile");
        if (SmokeVisualDescendants<TextBlock>(Root).Any(text => text.Text.Contains("Open a local terminal", StringComparison.OrdinalIgnoreCase) ||
            text.Text == "Local shells" || text.Text == "本机终端"))
            throw new Exception("A local-shell entry remains visible");
    }

    private static IEnumerable<T> SmokeVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in SmokeVisualDescendants<T>(child)) yield return nested;
        }
    }

    private void VerifyOverviewSessionStatuses()
    {
        try
        {
            foreach (var state in new[] { SessionState.Connecting, SessionState.Reconnecting, SessionState.Faulted, SessionState.Disconnected })
            {
                ApplySelectedHostSessionStatus([state]);
                var row = new ProfileRow(new ConnectionProfile { Name = "state-regression" });
                var reduced = ReduceSessionStates([state]);
                row.UpdateSession(1, state is SessionState.Connecting or SessionState.Reconnecting ? 1 : 0,
                    reduced, StateBrush(reduced));
                if (SelectedHostStatusText.Text != row.StatusLabel || row.StatusLabel != SessionStateLabel(state))
                    throw new Exception("Overview and sidebar disagree on session status " + state);
                if (state != SessionState.Disconnected &&
                    ((Microsoft.UI.Xaml.Media.SolidColorBrush)SelectedHostStatusDot.Fill).Color != ((Microsoft.UI.Xaml.Media.SolidColorBrush)StateBrush(state)).Color)
                    throw new Exception("Overview did not show the semantic state color " + state);
            }
            ApplySelectedHostSessionStatus([SessionState.Faulted, SessionState.Connecting, SessionState.Reconnecting]);
            if (SelectedHostStatusText.Text != SessionStateLabel(SessionState.Reconnecting))
                throw new Exception("Reconnecting did not take precedence over a separate failed session");
            ApplySelectedHostSessionStatus([SessionState.Faulted, SessionState.Connected, SessionState.Reconnecting]);
            if (SelectedHostStatusText.Text != Localization.Text("Connected (1)", "已连接 (1)"))
                throw new Exception("An active connection did not take precedence over other sessions");
        }
        finally { UpdateSelectedHostStatusBadge(); }
    }

    private async Task VerifyPrivateKeySourceSelectionAsync(JsonElement fixture)
    {
        var directory = Path.Combine(App.DataDirectory, "profile-key-source-regression");
        using var vault = new ConfigVault(directory);
        var repository = new ProfileRepository(directory, vault);
        var secrets = new CredentialStore(directory, vault);
        var keyAPath = fixture.GetProperty("rejectedClientKey").GetString()!;
        var keyBPath = fixture.GetProperty("encryptedClientKey").GetString()!;
        var keyA = await File.ReadAllTextAsync(keyAPath);
        var profile = new ConnectionProfile
        {
            Name = "Key source regression", Host = "127.0.0.1", Port = fixture.GetProperty("port").GetInt32(), Username = "smoke",
            Authentication = AuthenticationKind.PrivateKey, HasVaultPrivateKey = true, HasSavedCredential = true, AutoReconnect = false
        };
        var originalSecret = new SavedCredential("", "smoke-key-secret", keyA);
        await repository.UpsertAsync(profile, originalSecret, null);
        await using (var rejected = new SshSession(profile, new Credentials("", originalSecret.KeyPassphrase, keyA),
            new KnownHostsStore(directory, vault), _ => Task.FromResult(HostKeyDecision.TrustOnce)))
        {
            try { await rejected.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(12)); throw new Exception("The baseline imported key unexpectedly authenticated"); }
            catch (SshSessionException ex) when (ex.InnerException is Renci.SshNet.Common.SshAuthenticationException) { }
        }
        var imported = new ProfileDialog(WinRT.Interop.WindowNative.GetWindowHandle(this), profile, _preferences, originalSecret,
            VaultProtectionMode.Dpapi, () => Task.FromResult<string?>(keyBPath));
        await SubmitAsync(imported, dialog => { FindDescendantByName<TextBox>(dialog, "ProfileKeyPath")!.Text = keyBPath; return Task.CompletedTask; }, "cancel", cancel: true);
        if ((await secrets.GetAsync(profile.Id))?.PrivateKeyContent != keyA || !(await repository.LoadAsync()).Single().HasVaultPrivateKey)
            throw new Exception("Canceling a key-source edit changed the saved imported key");

        foreach (var mode in new[] { "typed", "browse", "reimport" })
        {
            var current = (await repository.LoadAsync()).Single();
            // Reset the same test host to imported A before each source-switch path.
            profile = (await repository.UpsertAsync(profile, originalSecret, current)).Single();
            var dialog = new ProfileDialog(WinRT.Interop.WindowNative.GetWindowHandle(this), profile, _preferences, originalSecret,
                VaultProtectionMode.Dpapi, () => Task.FromResult<string?>(keyBPath));
            await SubmitAsync(dialog, async value =>
            {
                if (mode != "browse") FindDescendantByName<TextBox>(value, "ProfileKeyPath")!.Text = keyBPath;
                if (mode == "browse")
                {
                    InvokeElementButton(FindDescendantByName<Button>(value, "ProfileBrowseKey")!);
                    await WaitForStateAsync(() => FindDescendantByName<TextBox>(value, "ProfileKeyPath")!.Text == keyBPath, "browsed key source");
                }
                if (mode == "reimport")
                {
                    InvokeElementButton(FindDescendantByName<Button>(value, "ProfileImportKey")!);
                    await WaitForStateAsync(() => FindDescendantByName<TextBox>(value, "ProfileKeyPath")!.Text == "", "reimported key source");
                }
            }, mode);
            var updated = dialog.Profile ?? throw new Exception("A valid private-key editor did not produce a profile");
            var secret = dialog.SecretToSave ?? throw new Exception("Changing the key source dropped its saved passphrase");
            File.AppendAllText(Path.Combine(App.DataDirectory, "profile-key-source-ui.jsonl"),
                JsonSerializer.Serialize(new { scenario = mode, phase = "selection-result",
                    authentication = updated.Authentication.ToString(), updated.HasVaultPrivateKey, updated.HasSavedCredential,
                    pathMatches = updated.PrivateKeyPath == keyBPath, pathEmpty = string.IsNullOrEmpty(updated.PrivateKeyPath),
                    contentEmpty = string.IsNullOrEmpty(secret.PrivateKeyContent), contentMatchesOriginal = secret.PrivateKeyContent == keyA,
                    passphraseMatches = secret.KeyPassphrase == "smoke-key-secret" }) + "\n");
            if (secret.KeyPassphrase != "smoke-key-secret" || updated.HasVaultPrivateKey != (mode == "reimport") ||
                (mode != "reimport" && (updated.PrivateKeyPath != keyBPath || secret.PrivateKeyContent != "")) ||
                (mode == "reimport" && (updated.PrivateKeyPath != "" || secret.PrivateKeyContent == keyA)))
                throw new Exception("Private-key source or retained passphrase mismatch: " + mode);
            await repository.UpsertAsync(updated, secret, profile);
            var persistedProfile = (await repository.LoadAsync()).Single();
            var persistedSecret = (await secrets.GetAsync(profile.Id))!;
            await using var session = new SshSession(persistedProfile,
                new Credentials("", persistedSecret.KeyPassphrase, persistedSecret.PrivateKeyContent), new KnownHostsStore(directory, vault),
                _ => Task.FromResult(HostKeyDecision.TrustOnce));
            await session.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(12));
            if (session.State != SessionState.Connected) throw new Exception("The chosen key source did not authenticate: " + mode);
            await session.DisconnectAsync();
        }

        async Task SubmitAsync(ProfileDialog dialog, Func<ProfileDialog, Task> edit, string scenario, bool cancel = false)
        {
            dialog.XamlRoot = Root.XamlRoot; dialog.RequestedTheme = Root.ActualTheme;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commandName = cancel ? "CloseButton" : "PrimaryButton";
            Button? command = null;
            void Record(string phase, bool canceled = false)
            {
                var firstMatch = FindDescendantByName<Button>(dialog, commandName);
                File.AppendAllText(Path.Combine(App.DataDirectory, "profile-key-source-ui.jsonl"),
                    JsonSerializer.Serialize(new { scenario, phase, canceled, commandName,
                        commandLoaded = command?.IsLoaded, commandEnabled = command?.IsEnabled,
                        commandVisibility = command?.Visibility.ToString(), commandWidth = command?.ActualWidth,
                        commandHeight = command?.ActualHeight, firstMatchIsCommand = ReferenceEquals(firstMatch, command),
                        firstMatchContent = firstMatch?.Content?.ToString(),
                        source = dialog.InspectKeySourceForSmoke(),
                        validation = SmokeVisualDescendants<InfoBar>(dialog).Where(bar => bar.IsOpen).Select(bar => bar.Message).ToArray() }) + "\n");
            }
            dialog.Opened += (_, _) => { Record("opened"); opened.TrySetResult(); };
            dialog.CloseButtonClick += (_, args) =>
            {
                Record("close-command", args.Cancel);
                if (cancel) clicked.TrySetResult();
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                Record("primary-command", args.Cancel);
                if (!cancel) clicked.TrySetResult();
            };
            dialog.Closing += (_, args) => Record("closing-" + args.Result, args.Cancel);
            dialog.Closed += (_, args) => Record("closed-" + args.Result);
            var shown = dialog.ShowAsync().AsTask();
            try
            {
                await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitForStateAsync(() =>
                {
                    command = dialog.GetCommandButtonForSmoke(commandName);
                    return command is { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 };
                }, "private-key dialog command ready: " + scenario);
                await edit(dialog);
                Record("invoke");
                command!.Click += (_, _) => Record("button-click");
                InvokeElementButton(command);
                await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var result = await shown.WaitAsync(TimeSpan.FromSeconds(5));
                if (result != (cancel ? ContentDialogResult.None : ContentDialogResult.Primary))
                    throw new Exception("Private-key editor did not complete the requested action: " + scenario);
                Record("completed-" + result);
            }
            catch (Exception ex)
            {
                Record("failed-" + ex.GetType().Name);
                throw new InvalidOperationException("Private-key dialog failed during " + scenario +
                    ". See profile-key-source-ui.jsonl for command and lifecycle events.", ex);
            }
            finally
            {
                // Cleanup only after a failed assertion; Hide never supplies a
                // successful save/cancel result to this regression.
                if (!shown.IsCompleted)
                {
                    dialog.Hide();
                    try { await shown.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (TimeoutException) { }
                }
            }
        }

        static void InvokeElementButton(Button button)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }
    }

    private async Task VerifyAuthenticationRecoveryAsync(JsonElement fixture)
    {
        var port = fixture.GetProperty("port").GetInt32();
        var keyPath = fixture.GetProperty("clientKey").GetString()!;
        var encryptedKeyPath = fixture.GetProperty("encryptedClientKey").GetString()!;
        var invalidKeyPath = Path.Combine(App.DataDirectory, "invalid-synthetic-key");
        await File.WriteAllTextAsync(invalidKeyPath, "synthetic-invalid-private-key");
        var existingPanes = _panes.ToArray();
        var savedProfiles = _allProfiles.ToArray();
        var originalSelection = SessionTabs.SelectedItem;
        try
        {
            var imported = new ConnectionProfile
            {
                Name = "Imported encrypted key", Host = "127.0.0.1", Port = port, Username = "smoke",
                Authentication = AuthenticationKind.PrivateKey, HasVaultPrivateKey = true, HasSavedCredential = true, AutoReconnect = false
            };
            var keyText = await File.ReadAllTextAsync(encryptedKeyPath);
            if (SshSession.ImportedKeyNeedsPassphrase(await File.ReadAllTextAsync(keyPath)))
                throw new Exception("An unencrypted imported OpenSSH key unexpectedly requires a passphrase");
            var secret = new SavedCredential("", "", keyText);
            var hosts = await _profileRepository.UpsertAsync(imported, secret, null);
            _allProfiles.Clear(); _allProfiles.AddRange(hosts);
            try
            {
                var opening = OpenConnectionAsync(imported);
                var prompt = await WaitForDialogAsync("ConnectionCredentialDialog");
                if (_panes.Any(pane => pane.Profile.Id == imported.Id))
                    throw new Exception("The SSH terminal started before requesting the imported key's passphrase");
                FindDescendantByName<PasswordBox>(prompt, "ConnectSecret")!.Password = "smoke-key-secret";
                InvokeDialogButton(prompt, "PrimaryButton");
                if (await _knownHosts.GetFingerprintAsync(imported.Host, imported.Port) is null)
                    InvokeDialogButton(await WaitForDialogAsync("ServerIdentityDialog"), "SecondaryButton");
                await opening.WaitAsync(TimeSpan.FromSeconds(20));
                var connectedTab = SessionTabs.TabItems.OfType<TabViewItem>()
                    .Single(tab => tab.Content is TerminalPane pane && pane.Profile.Id == imported.Id);
                var connectedPane = (TerminalPane)connectedTab.Content;
                await WaitForTerminalTextAsync(connectedPane, "SMOKE_READY");
                if (connectedPane.State != SessionState.Connected || await _credentialStore.GetAsync(imported.Id) != secret)
                    throw new Exception("First connection with an imported OpenSSH key did not preserve the ask-each-time setting");
                await connectedPane.DisconnectAsync();
                await CloseTabAsync(connectedTab);
            }
            finally
            {
                await _profileRepository.DeleteAsync(imported.Id, imported);
                _allProfiles.RemoveAll(saved => saved.Id == imported.Id);
            }
            foreach (var scenario in new[] { "password", "missing-key", "invalid-key", "passphrase" })
            {
                var profile = new ConnectionProfile
                {
                    Name = "Authentication regression " + scenario, Host = "127.0.0.1", Port = port, Username = "smoke", AutoReconnect = false,
                    Authentication = scenario == "password" ? AuthenticationKind.Password : AuthenticationKind.PrivateKey,
                    PrivateKeyPath = scenario switch { "missing-key" => Path.Combine(App.DataDirectory, "nonexistent-key"), "invalid-key" => invalidKeyPath, "passphrase" => encryptedKeyPath, _ => "" }
                };
                _allProfiles.Add(profile);
                await _profiles.SaveAsync(_allProfiles);
                await _credentialStore.SaveAsync(profile.Id, new SavedCredential("previous-saved-value", ""));
                var credentials = scenario == "password" ? new Credentials("incorrect-password", "") : new Credentials("", "incorrect-passphrase");
                var terminal = new TerminalPane(profile.Clone(), credentials, _knownHosts,
                    (_, _) => Task.FromResult(HostKeyDecision.TrustOnce), ShowDialogAsync, CanTerminalClaimFocus, RecoverTerminalAuthenticationAsync);
                var tab = new TabViewItem { Content = terminal, IsClosable = true };
                terminal.StatusChanged += (_, _) => { UpdateTabHeader(tab); UpdateSessionStatus(); };
                _panes.Add(terminal);
                SessionTabs.TabItems.Add(tab);
                SessionTabs.SelectedItem = tab;
                _showHomeExplicitly = false;
                UpdateSessionStatus();
                var tabsBefore = SessionTabs.TabItems.Count;
                try
                {
                    try { await terminal.ConnectAsync(); throw new Exception("Invalid authentication unexpectedly connected: " + scenario); }
                    catch (SshSessionException) { }
                    await WaitForStateAsync(() => terminal.State == SessionState.Faulted, "authentication failure " + scenario);
                    if (terminal.LastFailure is null || !SshSession.NeedsAuthenticationUpdate(terminal.LastFailure))
                        throw new Exception("Authentication failure was not classified for recovery: " + scenario);

                    if (scenario == "password")
                    {
                        var savedTheme = Root.RequestedTheme;
                        try
                        {
                            Root.RequestedTheme = ElementTheme.Light;
                            ShowError(Localization.Text("Authentication failed. Check your username, password or private key.", "身份验证失败，请检查用户名、密码或私钥。"));
                            await Task.Delay(200);
                            await VerifyWorkspaceMaterialsAsync();
                            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-auth-failed-light.png"));
                        }
                        finally
                        {
                            Notice.IsOpen = false;
                            Notice.Visibility = Visibility.Collapsed;
                            Root.RequestedTheme = savedTheme;
                        }
                        var cancel = terminal.ReconnectAsync();
                        var canceledDialog = await WaitForAuthenticationDialogAsync();
                        await terminal.ReconnectAsync(); // A second entry point must not open a second dialog/session.
                        InvokeDialogButton(canceledDialog, "CloseButton");
                        await cancel;
                        if (terminal.State != SessionState.Faulted || SessionTabs.TabItems.Count != tabsBefore)
                            throw new Exception("Canceling authentication recovery changed the failed terminal");

                        var rejected = terminal.ReconnectAsync();
                        var rejectedDialog = await WaitForAuthenticationDialogAsync();
                        FindDescendantByName<PasswordBox>(rejectedDialog, "AuthSecret")!.Password = "another-wrong-password";
                        FindDescendantByName<CheckBox>(rejectedDialog, "AuthRemember")!.IsChecked = true;
                        InvokeDialogButton(rejectedDialog, "PrimaryButton");
                        try { await rejected; throw new Exception("Rejected recovery password unexpectedly connected"); }
                        catch (SshSessionException) { }
                        if ((await _credentialStore.GetAsync(profile.Id))?.Password != "previous-saved-value")
                            throw new Exception("Rejected recovery credentials replaced the saved password");
                    }

                    var reconnect = terminal.ReconnectAsync();
                    var dialog = await WaitForAuthenticationDialogAsync();
                    if (scenario != "password")
                    {
                        var keySource = FindDescendantByName<TextBox>(dialog, "AuthKeyPath");
                        if (keySource is null || keySource.Visibility != Visibility.Visible)
                            throw new Exception("Private key recovery did not provide a key-source editor");
                        keySource.Text = scenario == "passphrase" ? encryptedKeyPath : keyPath;
                    }
                    FindDescendantByName<PasswordBox>(dialog, "AuthSecret")!.Password = scenario == "password" ? "smoke-password" : scenario == "passphrase" ? "smoke-key-secret" : "";
                    FindDescendantByName<CheckBox>(dialog, "AuthRemember")!.IsChecked = true;
                    InvokeDialogButton(dialog, "PrimaryButton");
                    await reconnect;
                    if (terminal.State != SessionState.Connected || !ReferenceEquals(tab.Content, terminal) || SessionTabs.TabItems.Count != tabsBefore)
                        throw new Exception("Authentication recovery did not reconnect the same terminal: " + scenario);
                    await WaitForTerminalTextAsync(terminal, "SMOKE_READY");
                    await terminal.VerifyServerInformationAsync();
                    if (scenario == "password")
                    {
                        var savedTheme = Root.RequestedTheme;
                        try
                        {
                            Root.RequestedTheme = ElementTheme.Light;
                            await Task.Delay(200);
                            await VerifyWorkspaceMaterialsAsync();
                            await DebugWindowCapture.CaptureAsync(this, Path.Combine(App.DataDirectory, "workspace-auth-recovered-light.png"));
                        }
                        finally { Root.RequestedTheme = savedTheme; }
                    }
                    var saved = await _credentialStore.GetAsync(profile.Id);
                    if (scenario == "password" ? saved?.Password != "smoke-password" : scenario == "passphrase" && saved?.KeyPassphrase != "smoke-key-secret")
                        throw new Exception("Successful recovery did not save the chosen credentials");
                    if (scenario == "password")
                    {
                        var baseline = await _profileRepository.ReadConnectionAsync(_allProfiles.Single(saved => saved.Id == profile.Id));
                        using var canceled = new CancellationTokenSource();
                        await _dialogGate.WaitAsync();
                        try
                        {
                            var waiting = SaveTerminalAuthenticationAsync(terminal.Profile, new Credentials("must-not-save", ""), canceled.Token, baseline, () => true);
                            canceled.Cancel();
                            try { await waiting; throw new Exception("A canceled pending save unexpectedly completed"); }
                            catch (OperationCanceledException) { }
                        }
                        finally { _dialogGate.Release(); }
                        await SaveTerminalAuthenticationAsync(terminal.Profile, new Credentials("must-not-save", ""), CancellationToken.None, baseline, () => false);
                        var edited = baseline.Profile.Clone(); edited.Username = "newly-edited-user";
                        await _profileRepository.UpsertAsync(edited, saved, baseline.Profile);
                        try
                        {
                            var refused = false;
                            try { await SaveTerminalAuthenticationAsync(terminal.Profile, new Credentials("must-not-save", ""), CancellationToken.None, baseline, () => true); }
                            catch (InvalidOperationException) { refused = true; }
                            if (!refused) throw new Exception("A reconnect save overwrote newer authentication settings");
                        }
                        finally
                        {
                            var restored = await _profileRepository.UpsertAsync(baseline.Profile, saved, edited);
                            _allProfiles.Clear(); _allProfiles.AddRange(restored);
                        }
                        if ((await _credentialStore.GetAsync(profile.Id))?.Password != "smoke-password")
                            throw new Exception("Canceled, closed-tab or stale-profile save replaced successful credentials");
                    }
                    await terminal.ReconnectAsync();
                    if (terminal.State != SessionState.Connected || FindAuthenticationDialog() is not null)
                        throw new Exception("A normal reconnect unexpectedly requested new credentials");
                }
                finally
                {
                    SessionTabs.TabItems.Remove(tab);
                    _panes.Remove(terminal);
                    await terminal.DisposeAsync();
                    await _credentialStore.RemoveAsync(profile.Id);
                    _allProfiles.RemoveAll(saved => saved.Id == profile.Id);
                }
            }
            if (existingPanes.Any(existing => !_panes.Contains(existing)))
                throw new Exception("Authentication recovery replaced an unrelated terminal");
        }
        finally
        {
            _allProfiles.Clear(); _allProfiles.AddRange(savedProfiles);
            await _profiles.SaveAsync(_allProfiles);
            SessionTabs.SelectedItem = originalSelection;
            RefreshProfiles(); UpdateSessionStatus();
        }

        ContentDialog? FindAuthenticationDialog() => FindDialog("AuthenticationRecoveryDialog");
        Task<ContentDialog> WaitForAuthenticationDialogAsync() => WaitForDialogAsync("AuthenticationRecoveryDialog");

        ContentDialog? FindDialog(string name) => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
            .Select(popup => popup.Child is ContentDialog candidate ? candidate :
                FindDescendantByName<ContentDialog>(popup.Child, name))
            .FirstOrDefault(dialog => dialog?.Name == name);

        async Task<ContentDialog> WaitForDialogAsync(string name)
        {
            await WaitForStateAsync(() => FindDialog(name) is not null, name);
            var dialog = FindDialog(name)!;
            await WaitForStateAsync(() => FindDescendantByName<Button>(dialog, "PrimaryButton") is not null, "authentication dialog buttons");
            return dialog;
        }

        static void InvokeDialogButton(ContentDialog dialog, string name)
        {
            var button = FindDescendantByName<Button>(dialog, name) ?? throw new Exception("Missing ContentDialog button " + name);
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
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

    private async Task VerifyStartupRecoveryFailureAsync()
    {
        if (App.Storage.Mode != "test") throw new InvalidOperationException("Recovery regression requires isolated test storage");
        var pending = Path.Combine(App.Storage.ConfigDirectory, ".vault-rotation");
        if (Directory.Exists(pending)) throw new InvalidOperationException("Recovery regression found an existing pending generation");
        var profilesPath = Path.Combine(App.Storage.ConfigDirectory, "connections.json");
        var before = File.Exists(profilesPath) ? await File.ReadAllBytesAsync(profilesPath) : null;
        Directory.CreateDirectory(pending);
        var manifest = Path.Combine(pending, "manifest.json");
        const string invalidManifest = "{\"version\":0,\"files\":{}}";
        await File.WriteAllTextAsync(manifest, invalidManifest);
        try
        {
            if (await LoadWorkspaceAsync() || _profilesReady || ProfileList.IsEnabled || AddProfileButton.IsEnabled ||
                !Notice.IsOpen || Notice.Severity != InfoBarSeverity.Error || Notice.ActionButton is not Button)
                throw new InvalidOperationException("Invalid vault recovery was not exposed as a recoverable startup failure");
            await EditProfileAsync(null);
            await OpenConnectionAsync(new ConnectionProfile { Name = "blocked", Host = "127.0.0.1", Username = "synthetic" });
            var after = File.Exists(profilesPath) ? await File.ReadAllBytesAsync(profilesPath) : null;
            if ((before is null) != (after is null) || (before is not null && !before.SequenceEqual(after!)) ||
                await File.ReadAllTextAsync(manifest) != invalidManifest)
                throw new InvalidOperationException("Failed workspace loading modified preserved configuration or recovery files");
        }
        finally
        {
            File.Delete(manifest);
            Directory.Delete(pending);
        }
        if (!await LoadWorkspaceAsync() || !_profilesReady || !ProfileList.IsEnabled || !AddProfileButton.IsEnabled || Notice.ActionButton is not null)
            throw new InvalidOperationException("Workspace retry did not restore normal profile controls");
    }

    private void VerifyContrastPalettes()
    {
        if (PaletteThemeKey(true, ElementTheme.Light) != "HighContrast" ||
            PaletteThemeKey(true, ElementTheme.Dark) != "HighContrast" ||
            PaletteThemeKey(false, ElementTheme.Light) != "Light" || PaletteThemeKey(false, ElementTheme.Dark) != "Dark")
            throw new InvalidOperationException("High contrast does not take precedence over the requested app theme");
        var dictionary = Application.Current.Resources.MergedDictionaries
            .Select(resources => resources.ThemeDictionaries.TryGetValue("HighContrast", out var value) ? value as ResourceDictionary : null)
            .Single(resources => resources is not null && resources.ContainsKey("WorkspaceMutedBrush"))!;
        foreach (var (state, foreground) in new[]
        {
            (SessionState.Connected, "StatusConnectedBrush"),
            (SessionState.Connecting, "StatusConnectingBrush"),
            (SessionState.Reconnecting, "StatusConnectingBrush"),
            (SessionState.Faulted, "StatusErrorBrush"),
            (SessionState.Disconnected, "StatusIdleBrush")
        })
        {
            VerifyBrush(StateBrush(state, highContrast: true), foreground);
        }
        VerifyBrush(ResolveThemeBrush("WorkspaceMutedBrush", Microsoft.UI.Colors.Red, Microsoft.UI.Colors.Blue, highContrast: true), "WorkspaceMutedBrush");

        void VerifyBrush(Microsoft.UI.Xaml.Media.Brush actual, string key)
        {
            if (!ReferenceEquals(actual, dictionary[key]))
                throw new InvalidOperationException($"High contrast palette bypassed system resource {key}");
        }
    }

    private async Task VerifyCanceledConnectionOpeningAsync()
    {
        using var lifetime = new CancellationTokenSource();
        var connection = new TaskCompletionSource<SavedConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var profile = new ConnectionProfile { Name = "canceled", Host = "127.0.0.1", Username = "synthetic" };
        var paneCount = _panes.Count;
        var tabCount = SessionTabs.TabItems.Count;
        var reads = 0;
        var opening = OpenConnectionCoreAsync(profile,
            lifetime.Token, (_, _) => { reads++; return connection.Task; });
        if (reads != 1 || opening.IsCompleted) throw new InvalidOperationException("Credential loading was not suspended");
        lifetime.Cancel();
        await opening.WaitAsync(TimeSpan.FromSeconds(2));
        connection.TrySetResult(new SavedConnection(profile, new SavedCredential("synthetic-password", "")));
        await Task.Yield();
        await OpenConnectionCoreAsync(new ConnectionProfile(), lifetime.Token,
            (_, _) => throw new InvalidOperationException("A closed window started another credential read"));
        if (_panes.Count != paneCount || SessionTabs.TabItems.Count != tabCount || _dialogOpen)
            throw new InvalidOperationException("Canceled credential loading created or prompted for a terminal");
    }

    private async Task VerifyVaultUnlockRetryAsync()
    {
        using var vault = new ConfigVault(Path.Combine(App.DataDirectory, "unlock-regression"));
        const string password = "synthetic-master-password";
        await vault.SetMasterPasswordAsync(password);
        vault.Lock();
        var attempts = new List<ContentDialog>();
        var unlocked = await UnlockVaultAsync(vault, dialog =>
        {
            attempts.Add(dialog);
            var content = (StackPanel)dialog.Content;
            var error = (TextBlock)content.Children[^1];
            if (attempts.Count > 1 && (error.Visibility != Visibility.Visible || string.IsNullOrWhiteSpace(error.Text)))
                throw new InvalidOperationException("Unlock retry did not retain its validation error");
            content.Children.OfType<PasswordBox>().Single().Password = attempts.Count < 3 ? "incorrect-password" : password;
            return Task.FromResult(ContentDialogResult.Primary);
        });
        if (!unlocked || !vault.IsUnlocked || attempts.Count != 3)
            throw new InvalidOperationException("Master-password unlock did not recover after repeated failures");
        if (attempts.Select(dialog => ((StackPanel)dialog.Content).Children[^1]).Distinct().Count() != attempts.Count)
            throw new InvalidOperationException("Unlock attempts reused a visual element");
        vault.Lock();
        if (await UnlockVaultAsync(vault, _ => Task.FromResult(ContentDialogResult.None)) || vault.IsUnlocked)
            throw new InvalidOperationException("Canceling master-password unlock changed the vault state");
    }

    private void VerifyHostSearch(TerminalPane active, ConnectionProfile first, ConnectionProfile second)
    {
        var originalSearch = SearchBox.Text;
        var originalSelection = SelectedProfile?.Id;
        var originalGroup = first.Group;
        try
        {
            first.Group = "search-regression-group";
            foreach (var query in new[] { first.Name.ToUpperInvariant(), first.Host, first.Username, first.Group })
            {
                SearchBox.Text = query;
                RefreshProfiles();
                if (!_visibleProfiles.Any(row => row.Profile.Id == first.Id))
                    throw new InvalidOperationException($"Host search did not match '{query}'");
                VerifyActive();
            }
            SearchBox.Text = "no-matching-host-" + Guid.NewGuid().ToString("N");
            RefreshProfiles();
            if (_visibleProfiles.Count != 0 || NoProfiles.Visibility != Visibility.Visible ||
                EmptyListTitle.Text != Localization.Text("No matching hosts", "没有匹配的主机"))
                throw new InvalidOperationException("Host search did not display its empty result state");
            VerifyActive();
            SearchBox.Text = "";
            RefreshProfiles();
            if (_visibleProfiles.Count != _allProfiles.Count || !_visibleProfiles.Any(row => row.Profile.Id == second.Id))
                throw new InvalidOperationException("Clearing host search did not restore saved hosts");
            VerifyActive();
        }
        finally
        {
            first.Group = originalGroup;
            SearchBox.Text = originalSearch;
            RefreshProfiles(originalSelection);
        }

        void VerifyActive()
        {
            if (!ReferenceEquals(SelectedTerminal, active) || active.State != SessionState.Connected ||
                SessionsView.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Filtering hosts changed the active SSH terminal");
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
