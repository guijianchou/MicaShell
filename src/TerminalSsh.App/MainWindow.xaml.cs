using L = TerminalSsh.App.Localization;
using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;
using Windows.System;

namespace TerminalSsh.App;

public sealed partial class MainWindow : Window
{
    private readonly ProfileStore _profiles = new(App.Storage.ConfigDirectory);
    private readonly KnownHostsStore _knownHosts = new(App.Storage.ConfigDirectory);
    private readonly List<ConnectionProfile> _allProfiles = [];
    private readonly ObservableCollection<ProfileRow> _visibleProfiles = [];
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private bool _closing;
    private bool _allowClose;
    private bool _loaded;
    private bool _exitRequested;
    private bool _closePromptPending;
    private bool _hiddenToTray;
    private TrayIconService? _tray;
    private SettingsPane? _settingsPane;
    private AppPreferences _preferences = App.Preferences;
    private readonly SemaphoreSlim _preferencesGate = new(1, 1);
    private bool _windowClosed;
    private readonly HashSet<TerminalPane> _panes = [];
    private ConnectionProfile? SelectedProfile => (ProfileList.SelectedItem as ProfileRow)?.Profile;
    private TerminalPane? SelectedTerminal => (SessionTabs.SelectedItem as TabViewItem)?.Content as TerminalPane;
    private int TerminalFontSize => _preferences.FontSize;
    private string TerminalTheme => Root.ActualTheme == ElementTheme.Light ? "light" : "dark";

    public MainWindow()
    {
        InitializeComponent();
        Root.Language = L.CurrentLanguage;
        Title = L.Text("Terminal · SSH Workspace", "Terminal · SSH 工作空间") + (App.Storage.ProfileName == "default" ? "" : $" · {App.Storage.ProfileName}") + (App.Storage.IsDevelopment ? " [Dev]" : "");
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(_preferences.RememberWindowSize ? _preferences.WindowWidth : 1280, _preferences.RememberWindowSize ? _preferences.WindowHeight : 860));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        ApplyPreferences();
        ProfileList.ItemsSource = _visibleProfiles;
        Root.Loaded += OnLoaded;
        Root.ActualThemeChanged += (_, _) => UpdateAppearance();
        var newConnection = new KeyboardAccelerator { Key = VirtualKey.N, Modifiers = VirtualKeyModifiers.Control };
        newConnection.Invoked += async (_, args) => { args.Handled = true; await EditProfileAsync(null); };
        Root.KeyboardAccelerators.Add(newConnection);
        var settingsShortcut = new KeyboardAccelerator { Key = (VirtualKey)188, Modifiers = VirtualKeyModifiers.Control };
        settingsShortcut.Invoked += (_, args) => { args.Handled = true; OpenSettings(); };
        Root.KeyboardAccelerators.Add(settingsShortcut);
        var backShortcut = new KeyboardAccelerator { Key = VirtualKey.Escape };
        backShortcut.Invoked += (_, args) => { if (SettingsHost.Visibility == Visibility.Visible) { CloseSettings(); args.Handled = true; } };
        Root.KeyboardAccelerators.Add(backShortcut);
        AppWindow.Closing += OnWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (_, _) => { _windowClosed = true; _tray?.Dispose(); _tray = null; };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        EnsureTray();
        try
        {
            _allProfiles.AddRange(await _profiles.LoadAsync());
            RefreshProfiles();
        }
        catch (Exception ex) { ShowError(L.Text($"Could not read host profiles: {ex.Message}", $"读取主机配置失败：{ex.Message}")); }
        if (App.StartupWarning is { } warning) ShowError(warning);
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--ui-smoke")) await RunUiSmokeAsync();
#endif
    }

    private void RefreshProfiles(string? selectId = null)
    {
        selectId ??= SelectedProfile?.Id;
        var search = SearchBox.Text.Trim();
        _visibleProfiles.Clear();
        foreach (var profile in _allProfiles.Where(p => string.IsNullOrEmpty(search) ||
            $"{p.Name} {p.Host} {p.Username} {p.Group}".Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Group).ThenBy(p => p.Name)) _visibleProfiles.Add(new ProfileRow(profile));
        NoProfiles.Visibility = _visibleProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyListTitle.Text = string.IsNullOrEmpty(search) ? L.Text("Start with your first host", "从第一台主机开始") : L.Text("No matching hosts", "没有匹配的主机");
        EmptyListDescription.Text = string.IsNullOrEmpty(search) ? L.Text("Save a host and your preferences. Connect again with a double-click.", "保存地址与连接偏好，下次一键进入终端。") : L.Text("Try a host name, address, username or group.", "试试主机名、地址、用户名或分组。");
        ProfileCountText.Text = L.Text($"{_allProfiles.Count} {(_allProfiles.Count == 1 ? "host" : "hosts")}", $"{_allProfiles.Count} 台主机");
        ProfileList.SelectedItem = _visibleProfiles.FirstOrDefault(p => p.Profile.Id == selectId);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (DetailEditButton is null) return;
        var p = SelectedProfile;
        DetailEditButton.IsEnabled = DeleteButton.IsEnabled = ConnectButton.IsEnabled = p is not null;
        SelectedNameText.Text = p?.Name ?? L.Text("No host selected", "尚未选择主机");
        SelectedDetailsText.Text = p is null ? L.Text("Profiles stay on this device. Passwords and key passphrases are kept only for the current session.", "连接信息保存在本机，密码和私钥口令仅在当前会话中使用。") :
            $"{p.Username}@{p.Host}:{p.Port}  ·  {p.Group}\n{(p.Authentication == AuthenticationKind.PrivateKey ? L.Text("Private key", "私钥认证") : L.Text("Password", "密码认证"))}  ·  {L.Text($"Keepalive {p.KeepAliveSeconds}s", $"{p.KeepAliveSeconds} 秒保活")}  ·  {(p.AutoReconnect ? L.Text("Automatic reconnect", "自动重连") : L.Text("Manual reconnect", "手动重连"))}{(p.UseTmux ? $"  ·  tmux: {p.TmuxSession}" : "")}";
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    { if (_loaded && args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) RefreshProfiles(); }
    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();
    private void ProfileList_ItemClick(object sender, ItemClickEventArgs e) { }
    private async void ProfileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) { if (SelectedProfile is { } p) await OpenConnectionAsync(p); }
    private async void Connect_Click(object sender, RoutedEventArgs e) { if (SelectedProfile is { } p) await OpenConnectionAsync(p); }
    private async void AddProfile_Click(object sender, RoutedEventArgs e) => await EditProfileAsync(null);
    private async void EditProfile_Click(object sender, RoutedEventArgs e) { if (SelectedProfile is { } p) await EditProfileAsync(p); }

    private void ProfileContextMenu_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        // Flyouts live outside the row's visual tree. Resolve their actual target
        // when opened instead of inheriting context or using the selected host.
        var row = menu.Target is ListViewItem { Content: ProfileRow item } ? item : menu.Target?.DataContext as ProfileRow;
        var profile = row is null ? null : _allProfiles.FirstOrDefault(p => p.Id == row.Profile.Id);
        foreach (var action in menu.Items.OfType<MenuFlyoutItem>())
        {
            action.Tag = profile;
            action.IsEnabled = profile is not null && !_closing && !_windowClosed;
        }
    }

    private async void EditProfileContext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ConnectionProfile profile }) await EditProfileAsync(profile);
    }

    private async void DeleteProfileContext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ConnectionProfile profile }) await DeleteProfileAsync(profile);
    }

    private async Task EditProfileAsync(ConnectionProfile? profile)
    {
        await _dialogGate.WaitAsync();
        try
        {
            if (_windowClosed || _closing) return;
            if (profile is not null)
            {
                profile = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
                if (profile is null) return;
            }
            var dialog = new ProfileDialog(WinRT.Interop.WindowNative.GetWindowHandle(this), profile, _preferences) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Profile is not { } updated) return;
            var proposed = _allProfiles.Where(p => p.Id != updated.Id).Append(updated).ToList();
            await _profiles.SaveAsync(proposed);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            RefreshProfiles(updated.Id);
            ShowNotice(L.Text("Connection saved", "连接已保存"), L.Text($"{updated.Name} · Double-click the host in the sidebar to connect.", $"{updated.Name} · 双击左侧主机即可连接。"), InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowError(L.Text($"Could not save the connection: {ex.Message}", $"保存失败：{ex.Message}")); }
        finally { _dialogGate.Release(); }
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is { } profile) await DeleteProfileAsync(profile);
    }

    private async Task DeleteProfileAsync(ConnectionProfile profile)
    {
        await _dialogGate.WaitAsync();
        try
        {
            if (_windowClosed || _closing) return;
            var current = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
            if (current is null) return;
            var dialog = new ContentDialog { Title = L.Text("Delete connection", "删除连接"), Content = L.Text($"Delete the saved profile for {current.Name}? Open sessions will keep running.", $"删除「{current.Name}」的本地连接配置？已打开的会话会继续运行。"), PrimaryButtonText = L.Text("Delete", "删除"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            // Hold the same gate as Edit through persistence and list refresh.
            // Otherwise an editor can reopen a profile while its delete is saving.
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var proposed = _allProfiles.Where(x => x.Id != profile.Id).ToList();
            await _profiles.SaveAsync(proposed);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            RefreshProfiles();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _dialogGate.Release(); }
    }

    private async Task OpenConnectionAsync(ConnectionProfile profile)
    {
        try
        {
            var secret = new PasswordBox
            {
                Header = profile.Authentication == AuthenticationKind.Password ? L.Text("Password", "密码") : L.Text("Key passphrase (leave blank for an unencrypted key)", "私钥口令（未加密私钥可留空）"),
                MinWidth = 340
            };
            var content = new StackPanel { Spacing = 16 };
            content.Children.Add(new TextBlock { Text = $"{profile.Username}@{profile.Host}:{profile.Port}", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(secret);
            content.Children.Add(new TextBlock { Text = L.Text("Credentials are kept in memory for this tab and released when the tab closes.", "凭据只在此标签的内存中保留，关闭标签后释放。"), FontSize = 12, Opacity = .65, TextWrapping = TextWrapping.Wrap });
            var prompt = new ContentDialog { Title = L.Text($"Connect to {profile.Name}", $"连接到 {profile.Name}"), Content = content, PrimaryButtonText = L.Text("Connect", "连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Primary };
            prompt.Opened += (_, _) => secret.Focus(FocusState.Programmatic);
            if (await ShowDialogAsync(prompt) != ContentDialogResult.Primary) return;
            var credentials = profile.Authentication == AuthenticationKind.Password ? new Credentials(secret.Password, "") : new Credentials("", secret.Password);
            secret.Password = "";
            // Freeze settings for an open tab; editing a saved profile affects future sessions.
            var snapshot = JsonSerializer.Deserialize<ConnectionProfile>(JsonSerializer.Serialize(profile))!;
            var terminal = new TerminalPane(snapshot, credentials, _knownHosts, ConfirmHostKeyAsync, ShowDialogAsync);
            var tab = new TabViewItem { Header = profile.Name, IconSource = new FontIconSource { Glyph = "\uE968" }, Content = terminal, IsClosable = true };
            terminal.StatusChanged += (state, message) =>
            {
                tab.IconSource = new FontIconSource { Glyph = state switch { SessionState.Connected => "\uE73E", SessionState.Faulted => "\uE783", SessionState.Reconnecting => "\uE72C", _ => "\uE968" } };
                ToolTipService.SetToolTip(tab, $"{snapshot.Username}@{snapshot.Host}\n{message}");
                UpdateSessionStatus();
            };
            terminal.Error += ShowError;
            terminal.SetAppearance(TerminalFontSize, TerminalTheme);
            terminal.ApplyPreferences(_preferences);
            _panes.Add(terminal);
            SessionTabs.TabItems.Add(tab);
            SessionTabs.SelectedItem = tab;
            HomeView.Visibility = Visibility.Collapsed;
            SessionsView.Visibility = Visibility.Visible;
            Notice.IsOpen = false;
            UpdateSessionStatus();
            await terminal.ConnectAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(L.Text($"Connection failed: {ex.Message}", $"连接失败：{ex.Message}")); }
    }

    private Task<HostKeyDecision> ConfirmHostKeyAsync(HostKeyChallenge challenge, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<HostKeyDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var panel = new StackPanel { Spacing = 16, MaxWidth = 450 };
                panel.Children.Add(new TextBlock { Text = L.Text($"This is your first connection to {challenge.Host}:{challenge.Port}. Verify the server key fingerprint with your administrator.", $"首次连接到 {challenge.Host}:{challenge.Port}。请向管理员核对服务器公钥指纹。"), TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(new TextBlock { Text = challenge.KeyType, Opacity = .65 });
                panel.Children.Add(new TextBlock { Text = challenge.Fingerprint, FontFamily = new FontFamily("Cascadia Mono, Consolas"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
                var dialog = new ContentDialog { Title = L.Text("Verify server identity", "确认服务器身份"), Content = panel, PrimaryButtonText = L.Text("Trust and save", "信任并保存"), SecondaryButtonText = L.Text("Trust once", "仅本次信任"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                var result = await ShowDialogAsync(dialog, ct);
                completion.TrySetResult(result switch { ContentDialogResult.Primary => HostKeyDecision.TrustAndSave, ContentDialogResult.Secondary => HostKeyDecision.TrustOnce, _ => HostKeyDecision.Reject });
            }
            catch { completion.TrySetResult(HostKeyDecision.Reject); }
        })) completion.TrySetResult(HostKeyDecision.Reject);
        return completion.Task;
    }

    private Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) => ShowDialogAsync(dialog, CancellationToken.None);

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken ct)
    {
        await _dialogGate.WaitAsync(ct);
        try
        {
            if (_windowClosed || _closing) return ContentDialogResult.None;
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.ActualTheme;
            ct.ThrowIfCancellationRequested();
            using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            return await dialog.ShowAsync();
        }
        finally { _dialogGate.Release(); }
    }

    private async void SessionTabs_AddTabButtonClick(TabView sender, object args)
    {
        if (SelectedProfile is { } p) await OpenConnectionAsync(p);
        else await EditProfileAsync(null);
    }
    private void SessionTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSessionStatus();
        DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private async void SessionTabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Tab.Content is not TerminalPane pane) return;
        try
        {
            if (pane.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting)
            {
                var dialog = new ContentDialog { Title = L.Text("Close terminal", "关闭终端"), Content = L.Text($"Disconnect from {pane.Profile.Name} and close this tab? Remote programs may end unless they are running in tmux.", $"断开「{pane.Profile.Name}」并关闭此标签？未启用 tmux 的远端程序可能随连接结束。"), PrimaryButtonText = L.Text("Close connection", "关闭连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            SessionTabs.TabItems.Remove(args.Tab);
            _panes.Remove(pane);
            UpdateSessionStatus();
            await pane.DisposeAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateSessionStatus()
    {
        if (SessionTabs is null || GlobalStatusText is null) return;
        var count = _panes.Count(p => p.State == SessionState.Connected);
        GlobalStatusText.Text = _panes.Count == 0 ? L.Text("Ready · Connection profiles stay on this device", "就绪 · 所有连接信息保存在本机") : L.Text($"{count} connected · {_panes.Count} {(_panes.Count == 1 ? "terminal" : "terminals")}", $"{count} 个连接在线 · {_panes.Count} 个终端");
        HomeView.Visibility = _panes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SessionsView.Visibility = _panes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateActivePane();
    }

    private void UpdateActivePane()
    {
        foreach (var pane in _panes)
            pane.SetActive(ReferenceEquals(pane, SelectedTerminal) && SettingsHost.Visibility != Visibility.Visible && !_hiddenToTray);
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        if (_closing || _windowClosed) return;
        _settingsPane ??= new SettingsPane(_preferences, App.Storage, SavePreferencesAsync, CloseSettings, ShowDialogAsync);
        _settingsPane.Update(_preferences);
        if (SettingsHost.Children.Count == 0) SettingsHost.Children.Add(_settingsPane);
        SettingsHost.Visibility = Visibility.Visible;
        WorkspaceView.Visibility = Visibility.Collapsed;
        UpdateActivePane();
    }

    private void CloseSettings()
    {
        SettingsHost.Visibility = Visibility.Collapsed;
        WorkspaceView.Visibility = Visibility.Visible;
        UpdateActivePane();
        DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private async Task SavePreferencesAsync(AppPreferences preferences)
    {
        await _preferencesGate.WaitAsync();
        try
        {
            if (preferences.Validate() is { } error) throw new ArgumentException(error);
            if ((preferences.MinimizeToTray || preferences.CloseBehavior == "tray") && !EnsureTray())
                throw new InvalidOperationException(L.Text("The notification icon is unavailable. Keep the window on the taskbar and try again.", "托盘图标不可用。请保留任务栏窗口后重试。"));
            await App.PreferenceStore.SaveAsync(preferences);
            _preferences = preferences;
            App.AcceptPreferences(preferences);
            ApplyPreferences();
        }
        finally { _preferencesGate.Release(); }
    }

    private void ApplyPreferences()
    {
        Root.RequestedTheme = _preferences.Theme switch { "light" => ElementTheme.Light, "system" => ElementTheme.Default, _ => ElementTheme.Dark };
        UpdateAppearance();
    }

    private void UpdateAppearance()
    {
        if (Root is null) return;
        foreach (var pane in _panes)
        {
            pane.SetAppearance(TerminalFontSize, TerminalTheme);
            pane.ApplyPreferences(_preferences);
        }
        ApplyTitleBarTheme();
    }

    private bool EnsureTray()
    {
        if (_tray?.IsAvailable == true) return true;
        _tray?.Dispose();
        try
        {
            _tray = new TrayIconService(WinRT.Interop.WindowNative.GetWindowHandle(this), Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"), L.Text);
            _tray.RestoreRequested += () => DispatcherQueue.TryEnqueue(RestoreFromExternalActivation);
            _tray.SettingsRequested += () => DispatcherQueue.TryEnqueue(() => { RestoreFromExternalActivation(); OpenSettings(); });
            _tray.ExitRequested += () => DispatcherQueue.TryEnqueue(async () => { RestoreFromExternalActivation(); _exitRequested = true; await RequestWindowCloseAsync(); });
            return _tray.IsAvailable;
        }
        catch (Exception ex) { App.LogException(ex); return false; }
    }

    private bool HideToTray()
    {
        if (!EnsureTray())
        {
            RestoreFromExternalActivation();
            ShowError(L.Text("The notification icon is unavailable; the window remains visible.", "托盘图标不可用，窗口保持可见。"));
            return false;
        }
        _hiddenToTray = true;
        UpdateActivePane();
        AppWindow.Hide();
        return true;
    }

    internal void RestoreFromExternalActivation()
    {
        if (_windowClosed || _closing) return;
        _hiddenToTray = false;
        UpdateActivePane();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_loaded || _closing || _hiddenToTray) return;
        if (_preferences.MinimizeToTray && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) HideToTray();
    }
    private void ApplyTitleBarTheme()
    {
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = Root.ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Root.ActualTheme == ElementTheme.Light ? ColorHelper.FromArgb(35, 0, 0, 0) : ColorHelper.FromArgb(35, 255, 255, 255);
    }
    private void ShowError(string message) => ShowNotice(L.Text("Attention needed", "需要注意"), message, InfoBarSeverity.Error);
    private void ShowNotice(string title, string message, InfoBarSeverity severity)
    { Notice.Title = title; Notice.Message = message; Notice.Severity = severity; Notice.IsOpen = true; }

    private async void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        await RequestWindowCloseAsync();
    }

    private async Task RequestWindowCloseAsync()
    {
        if (_closing || _closePromptPending) return;
        _closePromptPending = true;
        try
        {
            if (!_exitRequested && _preferences.CloseBehavior == "tray") { HideToTray(); return; }
            if (_preferences.ConfirmOnExit && _panes.Any(p => p.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting))
            {
                var dialog = new ContentDialog { Title = L.Text("Close workspace", "关闭工作空间"), Content = L.Text("All SSH connections will close. Remote programs may end with the connection unless they are running in tmux.", "所有 SSH 连接将断开。未启用 tmux 的远端程序可能随连接结束。"), PrimaryButtonText = L.Text("Disconnect and exit", "断开并退出"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) { _exitRequested = false; return; }
            }
            _closing = true;
            if (_preferences.RememberWindowSize && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            {
                try { await SavePreferencesAsync(_preferences with { WindowWidth = Math.Clamp(AppWindow.Size.Width, 800, 7680), WindowHeight = Math.Clamp(AppWindow.Size.Height, 500, 4320) }); }
                catch (Exception ex) { App.LogException(ex); }
            }
            foreach (var pane in _panes.ToArray()) await pane.DisposeAsync();
            _panes.Clear();
            _allowClose = true;
            Close();
        }
        catch (Exception ex) { _closing = false; _exitRequested = false; _allowClose = false; ShowError(L.Text($"Could not close connections: {ex.Message}", $"关闭连接失败：{ex.Message}")); }
        finally { _closePromptPending = false; }
    }

    private sealed record ProfileRow(ConnectionProfile Profile)
    {
        public string Name => Profile.Name;
        public string Subtitle => $"{Profile.Group} · {Profile.Username}@{Profile.Host}";
    }

}
