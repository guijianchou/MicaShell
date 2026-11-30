using L = TerminalSsh.App.Localization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;
using Windows.UI;

namespace TerminalSsh.App;

public sealed partial class MainWindow : Window
{
    private readonly ConfigVault _vault = ConfigVault.ForDirectory(App.Storage.ConfigDirectory);
    private readonly ProfileStore _profiles;
    private readonly KnownHostsStore _knownHosts;
    private readonly CredentialStore _credentialStore;
    private readonly List<ConnectionProfile> _allProfiles = [];
    private readonly ObservableCollection<ProfileRow> _visibleProfiles = [];
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private bool _closing;
    private bool _allowClose;
    private bool _loaded;
    private bool _exitRequested;
    private bool _closePromptPending;
    private bool _hiddenToTray;
    private bool _sidebarOpen = true;
    private bool _showHomeExplicitly;
    private bool _dialogOpen;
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
        _profiles = new(App.Storage.ConfigDirectory, _vault);
        _knownHosts = new(App.Storage.ConfigDirectory, _vault);
        _credentialStore = new(App.Storage.ConfigDirectory, _vault);
        InitializeComponent();
        Root.Language = L.CurrentLanguage;
        Title = L.Text("MicaShell · SSH Workspace", "MicaShell · SSH 工作空间") + (App.Storage.ProfileName == "default" ? "" : $" · {App.Storage.ProfileName}") + (App.Storage.IsDevelopment ? " [Dev]" : "");
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(_preferences.WindowWidth, _preferences.WindowHeight));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        ApplyPreferences();
        UpdateVaultBadge();
        ProfileList.ItemsSource = _visibleProfiles;
        QuickLaunchRepeater.ItemsSource = _visibleProfiles;
        SessionTabs.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SessionTabs_PointerReleased), handledEventsToo: true);
        Root.Loaded += OnLoaded;
        Root.SizeChanged += (_, _) => UpdateSidebarWidth();
        Root.ActualThemeChanged += (_, _) => UpdateAppearance();
        AppWindow.Closing += OnWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (_, _) => { _windowClosed = true; _vault.Lock(); _tray?.Dispose(); _tray = null; };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        EnsureTray();
        UpdateSidebarWidth();
        UpdateVaultBadge();
        if (_vault.RequiresPassphrase && !_vault.IsUnlocked)
        {
            if (!await EnsureVaultUnlockedAsync())
            {
                _allowClose = true;
                Close();
                return;
            }
        }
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

    private void UpdateVaultBadge()
    {
        if (VaultStatusText is null) return;
        var master = _vault.ProtectionMode == VaultProtectionMode.Passphrase;
        VaultStatusText.Text = master ? L.Text("Master key", "主密码") : L.Text("Encrypted", "已加密");
        ToolTipService.SetToolTip(VaultStatusBadge, master
            ? L.Text("Config & saved credentials encrypted with Master Password (PBKDF2-SHA256 + AES-256-GCM)", "配置与已保存凭据使用主密码加密（PBKDF2-SHA256 + AES-256-GCM）")
            : L.Text("Config & saved credentials encrypted with Windows DPAPI + AES-256-GCM", "配置与已保存凭据使用 Windows DPAPI + AES-256-GCM 加密"));
    }

    private async Task<bool> EnsureVaultUnlockedAsync()
    {
        var errorText = new TextBlock { FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, Foreground = StateBrush(SessionState.Faulted) };
        while (!_vault.IsUnlocked && !_windowClosed && !_closing)
        {
            var passwordBox = new PasswordBox { Header = L.Text("Master password", "主密码"), MinWidth = 320 };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = L.Text("Your SSH connections and saved credentials are encrypted with a master password. Enter it to unlock this workspace.",
                    "您的 SSH 连接配置与凭据已使用主密码加密，请输入主密码解锁工作空间。"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = .8
            });
            content.Children.Add(passwordBox);
            content.Children.Add(errorText);
            var dialog = new ContentDialog
            {
                Title = L.Text("Unlock encrypted configuration", "解锁加密配置"),
                Content = content,
                PrimaryButtonText = L.Text("Unlock", "解锁"),
                CloseButtonText = L.Text("Exit", "退出"),
                DefaultButton = ContentDialogButton.Primary
            };
            dialog.Opened += (_, _) => passwordBox.Focus(FocusState.Programmatic);
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return false;
            try
            {
                var ok = await _vault.TryUnlockAsync(passwordBox.Password);
                passwordBox.Password = "";
                if (ok) return true;
                errorText.Text = L.Text("Incorrect master password. Please try again.", "主密码不正确，请重试。");
                errorText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                passwordBox.Password = "";
                errorText.Text = ex.Message;
                errorText.Visibility = Visibility.Visible;
            }
        }
        return _vault.IsUnlocked;
    }

    private void UpdateSidebarWidth()
    {
        if (SidebarColumn is null || SidebarPane is null) return;
        if (!_sidebarOpen)
        {
            SidebarPane.Visibility = Visibility.Collapsed;
            SidebarColumn.Width = new GridLength(0);
            return;
        }
        SidebarPane.Visibility = Visibility.Visible;
        var width = Root.ActualWidth > 0 && Root.ActualWidth < 1120 ? 244 : 264;
        SidebarColumn.Width = new GridLength(width);
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarOpen = !_sidebarOpen;
        UpdateSidebarWidth();
    }

    private void ShowHome_Click(object sender, RoutedEventArgs e)
    {
        _showHomeExplicitly = true;
        UpdateSessionStatus();
    }

    private void ShowSessions_Click(object sender, RoutedEventArgs e)
    {
        if (_panes.Count == 0) return;
        _showHomeExplicitly = false;
        UpdateSessionStatus();
        DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private void RefreshProfiles(string? selectId = null)
    {
        selectId ??= SelectedProfile?.Id;
        var search = SearchBox.Text.Trim();
        _visibleProfiles.Clear();
        foreach (var profile in _allProfiles.Where(p => string.IsNullOrEmpty(search) ||
            $"{p.Name} {p.Host} {p.Username} {p.Group}".Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Group).ThenBy(p => p.Name))
        {
            var row = new ProfileRow(profile);
            UpdateRowSessionState(row);
            _visibleProfiles.Add(row);
        }
        NoProfiles.Visibility = _visibleProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickLaunchSection.Visibility = _visibleProfiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyListTitle.Text = string.IsNullOrEmpty(search) ? L.Text("Start with your first host", "从第一台主机开始") : L.Text("No matching hosts", "没有匹配的主机");
        EmptyListDescription.Text = string.IsNullOrEmpty(search) ? L.Text("Save a host and connect with one click.", "保存地址与偏好，一键进入终端。") : L.Text("Try a host name, address, username or group.", "试试主机名、地址、用户名或分组。");
        ProfileCountText.Text = L.Text($"{_allProfiles.Count} {(_allProfiles.Count == 1 ? "host" : "hosts")}", $"{_allProfiles.Count} 台主机");
        SidebarHostCount.Text = _allProfiles.Count.ToString();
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
        UpdateQuickConnectCard();
    }

    private void UpdateQuickConnectCard()
    {
        if (QuickConnectCard is null) return;
        var p = SelectedProfile;
        var showingSessions = SessionsView.Visibility == Visibility.Visible;
        var hasOpenTab = p is not null && _panes.Any(pane => pane.Profile.Id == p.Id);
        if (showingSessions && p is not null && !hasOpenTab)
        {
            QuickConnectName.Text = p.Name;
            QuickConnectAddress.Text = $"{p.Username}@{p.Host}:{p.Port}";
            QuickConnectCard.Visibility = Visibility.Visible;
        }
        else
        {
            QuickConnectCard.Visibility = Visibility.Collapsed;
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    { if (_loaded && args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) RefreshProfiles(); }
    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    private void ProfileList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ProfileRow row) return;
        var matchingTabs = FindTabsForProfile(row.Profile.Id);
        if (matchingTabs.Count > 0)
        {
            // Jump directly to an existing session for this host (or cycle if multiple).
            var currentIndex = SessionTabs.SelectedItem is TabViewItem current ? matchingTabs.IndexOf(current) : -1;
            var targetTab = currentIndex >= 0 && matchingTabs.Count > 1
                ? matchingTabs[(currentIndex + 1) % matchingTabs.Count]
                : matchingTabs.FirstOrDefault(t => (t.Content as TerminalPane)?.State == SessionState.Connected) ?? matchingTabs[0];
            _showHomeExplicitly = false;
            SessionTabs.SelectedItem = targetTab;
            UpdateSessionStatus();
            DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
        }
    }

    private async void ProfileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (SelectedProfile is { } p) await OpenConnectionAsync(p);
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) { if (SelectedProfile is { } p) await OpenConnectionAsync(p); }
    private async void AddProfile_Click(object sender, RoutedEventArgs e) => await EditProfileAsync(null);
    private async void EditProfile_Click(object sender, RoutedEventArgs e) { if (SelectedProfile is { } p) await EditProfileAsync(p); }

    private async void RowConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProfileRow row }) await OpenConnectionAsync(row.Profile);
    }

    private async void RowNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProfileRow row }) await OpenConnectionAsync(row.Profile);
    }

    private async void RowDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProfileRow row }) return;
        var active = _panes.Where(p => p.Profile.Id == row.Profile.Id &&
            p.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting).ToArray();
        foreach (var pane in active)
        {
            try { await pane.DisconnectAsync(); }
            catch (Exception ex) { ShowError(ex.Message); }
        }
    }

    private async void RowReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProfileRow row }) return;
        var tabs = FindTabsForProfile(row.Profile.Id);
        var tab = tabs.FirstOrDefault(t => t.Content is TerminalPane { State: SessionState.Disconnected or SessionState.Faulted }) ?? tabs.FirstOrDefault();
        if (tab?.Content is not TerminalPane pane)
        {
            await OpenConnectionAsync(row.Profile);
            return;
        }
        _showHomeExplicitly = false;
        SessionTabs.SelectedItem = tab;
        UpdateSessionStatus();
        try { await pane.ReconnectAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void RowCloseTabs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProfileRow row }) return;
        var tabs = FindTabsForProfile(row.Profile.Id);
        foreach (var tab in tabs) await CloseTabAsync(tab);
    }

    private async void QuickCardConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProfileRow row }) return;
        var tabs = FindTabsForProfile(row.Profile.Id);
        if (tabs.Count > 0)
        {
            _showHomeExplicitly = false;
            SessionTabs.SelectedItem = tabs[0];
            UpdateSessionStatus();
            DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
            return;
        }
        await OpenConnectionAsync(row.Profile);
    }

    private async void QuickCardEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProfileRow row }) await EditProfileAsync(row.Profile);
    }

    private void ProfileContextMenu_Opening(object? sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        // Flyouts live outside the row's visual tree. Resolve their actual target
        // when opened instead of inheriting context or using the selected host.
        var id = menu.Target switch
        {
            ListViewItem { Content: ProfileRow row } => row.Profile.Id,
            TabViewItem { Content: TerminalPane terminal } => terminal.Profile.Id,
            _ => (menu.Target?.DataContext as ProfileRow)?.Profile.Id
        };
        var profile = _allProfiles.FirstOrDefault(p => p.Id == id);
        foreach (var action in menu.Items.OfType<MenuFlyoutItem>())
        {
            action.Tag = profile;
            action.IsEnabled = profile is not null && !_closing && !_windowClosed;
        }
    }

    private async void ConnectProfileContext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ConnectionProfile profile }) await OpenConnectionAsync(profile);
    }

    private async void EditProfileContext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ConnectionProfile profile }) await EditProfileAsync(profile);
    }

    private async void DeleteProfileContext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ConnectionProfile profile }) await DeleteProfileAsync(profile);
    }

    private void AttachTabContextMenu(TabViewItem tab)
    {
        var menu = new MenuFlyout();
        var reconnect = new MenuFlyoutItem { Text = L.Text("Reconnect", "重新连接"), Icon = new FontIcon { Glyph = "\uE72C" } };
        var disconnect = new MenuFlyoutItem { Text = L.Text("Disconnect", "断开连接"), Icon = new FontIcon { Glyph = "\uE7E8" } };
        var closeTab = new MenuFlyoutItem { Text = L.Text("Close tab", "关闭标签"), Icon = new FontIcon { Glyph = "\uE711" } };
        var edit = new MenuFlyoutItem { Text = L.Text("Edit", "编辑"), Icon = new SymbolIcon(Symbol.Edit) };
        var delete = new MenuFlyoutItem { Text = L.Text("Delete", "删除"), Icon = new SymbolIcon(Symbol.Delete) };
        reconnect.Click += async (_, _) =>
        {
            if (tab.Content is TerminalPane pane)
            {
                try { await pane.ReconnectAsync(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { ShowError(ex.Message); }
            }
        };
        disconnect.Click += async (_, _) =>
        {
            if (tab.Content is TerminalPane pane)
            {
                try { await pane.DisconnectAsync(); }
                catch (Exception ex) { ShowError(ex.Message); }
            }
        };
        closeTab.Click += async (_, _) => await CloseTabAsync(tab);
        edit.Click += EditProfileContext_Click;
        delete.Click += DeleteProfileContext_Click;
        menu.Items.Add(reconnect);
        menu.Items.Add(disconnect);
        menu.Items.Add(closeTab);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(edit);
        menu.Items.Add(delete);
        menu.Opening += (_, _) =>
        {
            var pane = tab.Content as TerminalPane;
            var profile = pane is not null ? _allProfiles.FirstOrDefault(p => p.Id == pane.Profile.Id) : null;
            var canAct = pane is not null && !_closing && !_windowClosed;
            reconnect.Tag = profile;
            disconnect.Tag = profile;
            closeTab.Tag = profile;
            edit.Tag = profile;
            delete.Tag = profile;
            reconnect.IsEnabled = canAct && pane!.State is not (SessionState.Connecting or SessionState.Reconnecting);
            disconnect.IsEnabled = canAct && pane!.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting;
            closeTab.IsEnabled = canAct;
            edit.IsEnabled = profile is not null && !_closing && !_windowClosed;
            delete.IsEnabled = profile is not null && !_closing && !_windowClosed;
        };
        tab.ContextFlyout = menu;
    }

    private async Task EditProfileAsync(ConnectionProfile? profile)
    {
        await _dialogGate.WaitAsync();
        _dialogOpen = true;
        try
        {
            if (_windowClosed || _closing) return;
            SavedCredential? existingSecret = null;
            if (profile is not null)
            {
                profile = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
                if (profile is null) return;
                existingSecret = await _credentialStore.GetAsync(profile.Id);
            }
            var dialog = new ProfileDialog(WinRT.Interop.WindowNative.GetWindowHandle(this), profile, _preferences, existingSecret, _vault.ProtectionMode) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Profile is not { } updated) return;
            var proposed = _allProfiles.Where(p => p.Id != updated.Id).Append(updated).ToList();
            await _profiles.SaveAsync(proposed);
            if (dialog.SecretToSave is { } secret) await _credentialStore.SaveAsync(updated.Id, secret);
            else if (dialog.ClearSavedSecret) await _credentialStore.RemoveAsync(updated.Id);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            RefreshProfiles(updated.Id);
            ShowNotice(L.Text("Connection saved (encrypted)", "连接已加密保存"), L.Text($"{updated.Name} · Click its Connect button or double-click in the sidebar.", $"{updated.Name} · 点击右侧连接按钮或双击主机即可连接。"), InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowError(L.Text($"Could not save the connection: {ex.Message}", $"保存失败：{ex.Message}")); }
        finally { _dialogOpen = false; _dialogGate.Release(); }
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is { } profile) await DeleteProfileAsync(profile);
    }

    private async Task DeleteProfileAsync(ConnectionProfile profile)
    {
        await _dialogGate.WaitAsync();
        _dialogOpen = true;
        try
        {
            if (_windowClosed || _closing) return;
            var current = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
            if (current is null) return;
            var dialog = new ContentDialog { Title = L.Text("Delete connection", "删除连接"), Content = L.Text($"Delete the saved profile and any encrypted credentials for {current.Name}? Open sessions will keep running.", $"删除「{current.Name}」的加密配置及已保存凭据？已打开的会话会继续运行。"), PrimaryButtonText = L.Text("Delete", "删除"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            // Hold the same gate as Edit through persistence and list refresh.
            // Otherwise an editor can reopen a profile while its delete is saving.
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var proposed = _allProfiles.Where(x => x.Id != profile.Id).ToList();
            await _profiles.SaveAsync(proposed);
            await _credentialStore.RemoveAsync(profile.Id);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            RefreshProfiles();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _dialogOpen = false; _dialogGate.Release(); }
    }

    private async Task OpenConnectionAsync(ConnectionProfile profile, bool forcePrompt = false, string? promptHint = null)
    {
        try
        {
            var saved = await _credentialStore.GetAsync(profile.Id);
            Credentials? credentials = null;
            var usedSaved = false;

            if (!forcePrompt && saved is not null)
            {
                if (profile.Authentication == AuthenticationKind.Password && !string.IsNullOrEmpty(saved.Password))
                {
                    credentials = new Credentials(saved.Password, "");
                    usedSaved = true;
                }
                else if (profile.Authentication == AuthenticationKind.PrivateKey)
                {
                    var keyContent = saved.PrivateKeyContent ?? "";
                    var hasKeySource = !string.IsNullOrEmpty(keyContent) || !string.IsNullOrWhiteSpace(profile.PrivateKeyPath);
                    var keyNeedsPassphrase = !string.IsNullOrEmpty(keyContent) &&
                        (keyContent.Contains("ENCRYPTED", StringComparison.Ordinal) || keyContent.Contains("bcrypt", StringComparison.Ordinal));
                    if (hasKeySource && (!string.IsNullOrEmpty(saved.KeyPassphrase) || (profile.HasVaultPrivateKey && !keyNeedsPassphrase)))
                    {
                        credentials = new Credentials("", saved.KeyPassphrase, keyContent);
                        usedSaved = true;
                    }
                }
            }

            if (credentials is null)
            {
                var secret = new PasswordBox
                {
                    Header = profile.Authentication == AuthenticationKind.Password ? L.Text("Password", "密码") : L.Text("Key passphrase (leave blank for an unencrypted key)", "私钥口令（未加密私钥可留空）"),
                    MinWidth = 340
                };
                var remember = new CheckBox
                {
                    Content = L.Text("Save in encrypted vault", "加密保存到本机保险库"),
                    IsChecked = profile.HasSavedCredential && forcePrompt
                };
                var content = new StackPanel { Spacing = 14 };
                content.Children.Add(new TextBlock { Text = $"{profile.Username}@{profile.Host}:{profile.Port}", TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(promptHint))
                    content.Children.Add(new TextBlock { Text = promptHint, Foreground = StateBrush(SessionState.Faulted), FontSize = 12, TextWrapping = TextWrapping.Wrap });
                content.Children.Add(secret);
                content.Children.Add(remember);
                content.Children.Add(new TextBlock
                {
                    Text = _vault.ProtectionMode == VaultProtectionMode.Passphrase
                        ? L.Text("If saved, credentials are encrypted with your Master Password + AES-256-GCM.", "若选择保存，将使用主密码 + AES-256-GCM 加密存储。")
                        : L.Text("Unchecked keeps credentials in memory only. Checked encrypts them on disk with AES-256-GCM (Windows DPAPI).", "不勾选则仅保留在当前标签内存中；勾选后将使用 AES-256-GCM（Windows DPAPI）加密存储。"),
                    FontSize = 11.5, Opacity = .68, TextWrapping = TextWrapping.Wrap
                });
                var prompt = new ContentDialog { Title = L.Text($"Connect to {profile.Name}", $"连接到 {profile.Name}"), Content = content, PrimaryButtonText = L.Text("Connect", "连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Primary };
                prompt.Opened += (_, _) => secret.Focus(FocusState.Programmatic);
                if (await ShowDialogAsync(prompt) != ContentDialogResult.Primary) return;

                var existingKeyContent = saved?.PrivateKeyContent ?? "";
                credentials = profile.Authentication == AuthenticationKind.Password
                    ? new Credentials(secret.Password, "")
                    : new Credentials("", secret.Password, existingKeyContent);
                var shouldSave = remember.IsChecked == true;
                secret.Password = "";

                if (shouldSave)
                {
                    var updatedSecret = profile.Authentication == AuthenticationKind.Password
                        ? new SavedCredential(credentials.Password, "")
                        : new SavedCredential("", credentials.KeyPassphrase, existingKeyContent);
                    if (updatedSecret.HasAnySecret)
                    {
                        await _credentialStore.SaveAsync(profile.Id, updatedSecret);
                        var liveProfile = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
                        if (liveProfile is not null && !liveProfile.HasSavedCredential)
                        {
                            liveProfile.HasSavedCredential = true;
                            await _profiles.SaveAsync(_allProfiles);
                            RefreshProfiles(profile.Id);
                        }
                    }
                }
            }

            // Freeze settings for an open tab; editing a saved profile affects future sessions.
            var snapshot = JsonSerializer.Deserialize<ConnectionProfile>(JsonSerializer.Serialize(profile))!;
            var terminal = new TerminalPane(snapshot, credentials, _knownHosts, ConfirmHostKeyAsync, ShowDialogAsync, CanTerminalClaimFocus);
            var tab = new TabViewItem { Content = terminal, IsClosable = true };
            AttachTabContextMenu(tab);
            terminal.CloseRequested += async () => await CloseTabAsync(tab);
            terminal.StatusChanged += (state, message) =>
            {
                UpdateTabHeader(tab);
                ToolTipService.SetToolTip(tab, $"{snapshot.Username}@{snapshot.Host}:{snapshot.Port}\n{message}");
                UpdateSessionStatus();
            };
            terminal.Error += ShowError;
            terminal.SetAppearance(TerminalFontSize, TerminalTheme);
            terminal.ApplyPreferences(_preferences);
            _panes.Add(terminal);
            SessionTabs.TabItems.Add(tab);
            SessionTabs.SelectedItem = tab;
            UpdateAllTabHeaders();
            _showHomeExplicitly = false;
            DismissNotice();
            UpdateSessionStatus();
            try
            {
                await terminal.ConnectAsync();
            }
            catch (SshSessionException ex) when (usedSaved && ex.InnerException is Renci.SshNet.Common.SshAuthenticationException or Renci.SshNet.Common.SshPassPhraseNullOrEmptyException)
            {
                SessionTabs.TabItems.Remove(tab);
                _panes.Remove(terminal);
                UpdateSessionStatus();
                await terminal.DisposeAsync();
                await OpenConnectionAsync(profile, forcePrompt: true, promptHint: L.Text("Saved credentials were rejected or a key passphrase is required. Enter updated credentials:", "已保存的凭据验证失败或私钥需要口令，请重新输入："));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(L.Text($"Connection failed: {ex.Message}", $"连接失败：{ex.Message}")); }
    }

    private bool CanTerminalClaimFocus() =>
        !_dialogOpen && !_closing && !_windowClosed && !_hiddenToTray &&
        SettingsHost.Visibility != Visibility.Visible && SessionsView.Visibility == Visibility.Visible;

    private void UpdateAllTabHeaders()
    {
        foreach (var tab in SessionTabs.TabItems.OfType<TabViewItem>())
            UpdateTabHeader(tab);
    }

    private void UpdateTabHeader(TabViewItem tab)
    {
        if (tab.Content is not TerminalPane pane) return;
        var selected = ReferenceEquals(SessionTabs.SelectedItem, tab);
        var state = pane.State;

        var grid = new Grid { Padding = new Thickness(0, 1, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = StateBrush(state),
            VerticalAlignment = VerticalAlignment.Center
        };
        var title = new TextBlock
        {
            Text = pane.Profile.Name,
            FontSize = 12.5,
            FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Opacity = selected ? 1.0 : 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(dot);
        row.Children.Add(title);
        grid.Children.Add(row);

        var indicatorColor = state == SessionState.Disconnected ? SessionState.Connected : state;
        var accentBar = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(0, 6, 0, -5),
            Background = StateBrush(indicatorColor),
            Opacity = selected ? 0.95 : 0.0
        };
        Grid.SetRow(accentBar, 1);
        grid.Children.Add(accentBar);

        tab.IconSource = null;
        tab.Header = grid;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, pane.Profile.Name);
    }

    private Brush StateBrush(SessionState state)
    {
        var light = Root.ActualTheme == ElementTheme.Light;
        var color = state switch
        {
            SessionState.Connected => light ? Color.FromArgb(255, 14, 143, 107) : Color.FromArgb(255, 52, 211, 153),
            SessionState.Connecting or SessionState.Reconnecting => light ? Color.FromArgb(255, 184, 122, 10) : Color.FromArgb(255, 240, 180, 59),
            SessionState.Faulted => light ? Color.FromArgb(255, 196, 43, 62) : Color.FromArgb(255, 242, 109, 125),
            _ => light ? Color.FromArgb(255, 104, 118, 134) : Color.FromArgb(255, 138, 150, 166)
        };
        return new SolidColorBrush(color);
    }

    private Brush StateFillBrush(SessionState state)
    {
        var light = Root.ActualTheme == ElementTheme.Light;
        var color = state switch
        {
            SessionState.Connected => light ? Color.FromArgb(30, 14, 143, 107) : Color.FromArgb(34, 52, 211, 153),
            SessionState.Connecting or SessionState.Reconnecting => light ? Color.FromArgb(30, 184, 122, 10) : Color.FromArgb(34, 240, 180, 59),
            SessionState.Faulted => light ? Color.FromArgb(28, 196, 43, 62) : Color.FromArgb(36, 242, 109, 125),
            _ => light ? Color.FromArgb(24, 104, 118, 134) : Color.FromArgb(34, 138, 150, 166)
        };
        return new SolidColorBrush(color);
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
        _dialogOpen = true;
        try
        {
            if (_windowClosed || _closing) return ContentDialogResult.None;
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.ActualTheme;
            ct.ThrowIfCancellationRequested();
            using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
            return await dialog.ShowAsync();
        }
        finally { _dialogOpen = false; _dialogGate.Release(); }
    }

    private MenuFlyout BuildAddTabFlyout()
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var profile in _allProfiles.OrderBy(p => p.Group).ThenBy(p => p.Name))
        {
            var connected = _panes.Any(pane => pane.Profile.Id == profile.Id && pane.State == SessionState.Connected);
            var label = connected
                ? L.Text($"{profile.Name}  ·  Connected ({profile.Username}@{profile.Host})", $"{profile.Name}  ·  已连接（{profile.Username}@{profile.Host}）")
                : $"{profile.Name}  ·  {profile.Username}@{profile.Host}";
            var item = new MenuFlyoutItem
            {
                Text = label,
                Tag = profile,
                Icon = new FontIcon
                {
                    Glyph = connected ? "\uE73E" : "\uE968",
                    Foreground = connected ? StateBrush(SessionState.Connected) : null
                }
            };
            item.Click += async (_, _) => await OpenConnectionAsync(profile);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = L.Text("New connection…", "新建连接…"), Icon = new FontIcon { Glyph = "\uE710" } };
        create.Click += async (_, _) => await EditProfileAsync(null);
        menu.Items.Add(create);
        var overview = new MenuFlyoutItem { Text = L.Text("Workspace overview", "工作台概览"), Icon = new FontIcon { Glyph = "\uE80F" } };
        overview.Click += (_, _) => { _showHomeExplicitly = true; UpdateSessionStatus(); };
        menu.Items.Add(overview);
        return menu;
    }

    private async void SessionTabs_AddTabButtonClick(TabView sender, object args)
    {
        if (_allProfiles.Count == 0)
        {
            await EditProfileAsync(null);
            return;
        }
        var flyout = BuildAddTabFlyout();
        var anchor = FindDescendantByName<FrameworkElement>(SessionTabs, "AddButton") ?? (FrameworkElement)SessionTabs;
        flyout.ShowAt(anchor);
    }

    private void SessionTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAllTabHeaders();
        UpdateSessionStatus();
        if (SelectedTerminal is { } terminal)
        {
            terminal.PlaySwitchTransition();
            DispatcherQueue.TryEnqueue(() => terminal.FocusTerminal());
        }
    }

    private void SessionTabs_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideTabStripItem(e.OriginalSource as DependencyObject))
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => SelectedTerminal?.FocusTerminal());
    }

    private async void SessionTabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        await CloseTabAsync(args.Tab);
    }

    private async Task CloseTabAsync(TabViewItem tab)
    {
        if (tab.Content is not TerminalPane pane) return;
        if (!SessionTabs.TabItems.Contains(tab)) return;
        try
        {
            if (pane.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting)
            {
                var dialog = new ContentDialog { Title = L.Text("Close terminal", "关闭终端"), Content = L.Text($"Disconnect from {pane.Profile.Name} and close this tab? Remote programs may end unless they are running in tmux.", $"断开「{pane.Profile.Name}」并关闭此标签？未启用 tmux 的远端程序可能随连接结束。"), PrimaryButtonText = L.Text("Close connection", "关闭连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (!SessionTabs.TabItems.Contains(tab)) return;
            SessionTabs.TabItems.Remove(tab);
            _panes.Remove(pane);
            if (_panes.Count == 0) _showHomeExplicitly = false;
            UpdateSessionStatus();
            await pane.DisposeAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateSessionStatus()
    {
        if (SessionTabs is null || GlobalStatusText is null) return;
        var count = _panes.Count(p => p.State == SessionState.Connected);
        var hasSessions = _panes.Count > 0;
        if (!hasSessions) _showHomeExplicitly = false;
        var showSessions = hasSessions && !_showHomeExplicitly;

        GlobalStatusText.Text = !hasSessions
            ? L.Text("Ready · Profiles stay local", "就绪 · 连接保存在本机")
            : L.Text($"{count} connected · {_panes.Count} {(_panes.Count == 1 ? "terminal" : "terminals")}", $"{count} 个在线 · {_panes.Count} 个终端");
        StatusDot.Fill = StateBrush(count > 0 ? SessionState.Connected : hasSessions ? SessionState.Disconnected : SessionState.Connected);

        HomeView.Visibility = showSessions ? Visibility.Collapsed : Visibility.Visible;
        SessionsView.Visibility = showSessions ? Visibility.Visible : Visibility.Collapsed;

        SessionsNavButton.IsEnabled = hasSessions;
        SessionCountPill.Visibility = hasSessions ? Visibility.Visible : Visibility.Collapsed;
        SessionCountBadge.Text = _panes.Count.ToString();
        HomeNavButton.Style = (Style)Application.Current.Resources[showSessions ? "WorkspaceToolButtonStyle" : "WorkspaceActionButtonStyle"];
        SessionsNavButton.Style = (Style)Application.Current.Resources[showSessions ? "WorkspaceActionButtonStyle" : "WorkspaceToolButtonStyle"];

        ActiveSessionsBanner.Visibility = hasSessions && !showSessions ? Visibility.Visible : Visibility.Collapsed;
        if (hasSessions && !showSessions)
        {
            ActiveSessionsBannerText.Text = L.Text(
                $"{count} connected · {_panes.Count} open {(_panes.Count == 1 ? "terminal" : "terminals")} running in the background",
                $"{count} 个连接在线 · {_panes.Count} 个终端正在后台运行");
        }

        SyncProfileRowStates();
        UpdateQuickConnectCard();
        UpdateActivePane();
    }

    private void SyncProfileRowStates()
    {
        foreach (var row in _visibleProfiles) UpdateRowSessionState(row);
    }

    private void UpdateRowSessionState(ProfileRow row)
    {
        var matching = _panes.Where(p => p.Profile.Id == row.Profile.Id).ToArray();
        var active = matching.Count(p => p.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting);
        var best = matching.Any(p => p.State == SessionState.Connected) ? SessionState.Connected
            : matching.Any(p => p.State is SessionState.Connecting or SessionState.Reconnecting) ? SessionState.Connecting
            : matching.Any(p => p.State == SessionState.Faulted) ? SessionState.Faulted
            : SessionState.Disconnected;
        var (hostFg, hostFill, hostBorder) = HostAccentPalette(row.Profile);
        var (authFg, authFill) = AuthTagPalette(row.Profile.Authentication);
        row.UpdateSession(matching.Length, active, best, StateBrush(best), StateFillBrush(best),
            hostFg, hostFill, hostBorder, authFg, authFill);
    }

    private (Brush Foreground, Brush Fill, Brush Border) HostAccentPalette(ConnectionProfile profile)
    {
        var light = Root.ActualTheme == ElementTheme.Light;
        var darkColors = new[]
        {
            Color.FromArgb(255, 56, 189, 248),  // Sky Azure
            Color.FromArgb(255, 167, 139, 250), // Violet
            Color.FromArgb(255, 52, 211, 153),  // Emerald
            Color.FromArgb(255, 251, 191, 36),  // Amber
            Color.FromArgb(255, 251, 113, 133), // Rose
            Color.FromArgb(255, 34, 211, 238)   // Cyan
        };
        var lightColors = new[]
        {
            Color.FromArgb(255, 2, 132, 199),
            Color.FromArgb(255, 124, 58, 237),
            Color.FromArgb(255, 5, 150, 105),
            Color.FromArgb(255, 217, 119, 6),
            Color.FromArgb(255, 225, 29, 72),
            Color.FromArgb(255, 8, 145, 178)
        };
        var key = $"{profile.Name}:{profile.Host}";
        uint hash = 2166136261;
        foreach (var ch in key) hash = (hash ^ ch) * 16777619;
        var palette = light ? lightColors : darkColors;
        var c = palette[hash % (uint)palette.Length];
        return (
            new SolidColorBrush(c),
            new SolidColorBrush(Color.FromArgb(light ? (byte)28 : (byte)36, c.R, c.G, c.B)),
            new SolidColorBrush(Color.FromArgb(light ? (byte)76 : (byte)90, c.R, c.G, c.B))
        );
    }

    private (Brush Foreground, Brush Fill) AuthTagPalette(AuthenticationKind kind)
    {
        var light = Root.ActualTheme == ElementTheme.Light;
        var c = kind == AuthenticationKind.PrivateKey
            ? (light ? Color.FromArgb(255, 180, 83, 9) : Color.FromArgb(255, 252, 211, 77))
            : (light ? Color.FromArgb(255, 3, 105, 161) : Color.FromArgb(255, 125, 211, 252));
        return (new SolidColorBrush(c), new SolidColorBrush(Color.FromArgb(light ? (byte)26 : (byte)36, c.R, c.G, c.B)));
    }

    private List<TabViewItem> FindTabsForProfile(string profileId) =>
        SessionTabs.TabItems.OfType<TabViewItem>()
            .Where(t => t.Content is TerminalPane pane && pane.Profile.Id == profileId)
            .ToList();

    private void UpdateActivePane()
    {
        var sessionsVisible = SessionsView.Visibility == Visibility.Visible && SettingsHost.Visibility != Visibility.Visible && !_hiddenToTray;
        foreach (var pane in _panes)
            pane.SetActive(sessionsVisible && ReferenceEquals(pane, SelectedTerminal));
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void SettingsBack_Click(object sender, RoutedEventArgs e) => CloseSettings();

    private void OpenSettings()
    {
        if (_closing || _windowClosed) return;
        _settingsPane ??= new SettingsPane(_preferences, App.Storage, _vault, _credentialStore, SavePreferencesAsync, CloseSettings, ShowDialogAsync, OnVaultChangedAsync);
        _settingsPane.Update(_preferences);
        if (SettingsHost.Children.Count == 0) SettingsHost.Children.Add(_settingsPane);
        SettingsHost.Visibility = Visibility.Visible;
        WorkspaceView.Visibility = Visibility.Collapsed;
        SidebarToggleButton.Visibility = Visibility.Collapsed;
        SettingsBackButton.Visibility = Visibility.Visible;
        TitleSettingsBreadcrumb.Visibility = Visibility.Visible;
        UpdateActivePane();
    }

    private async Task OnVaultChangedAsync()
    {
        UpdateVaultBadge();
        var secretCount = await _credentialStore.CountAsync();
        if (secretCount == 0 && _allProfiles.Any(p => p.HasSavedCredential || p.HasVaultPrivateKey))
        {
            foreach (var p in _allProfiles)
            {
                p.HasSavedCredential = false;
                if (p.HasVaultPrivateKey && string.IsNullOrWhiteSpace(p.PrivateKeyPath))
                {
                    p.HasVaultPrivateKey = false;
                    p.Authentication = AuthenticationKind.Password;
                }
            }
            try { await _profiles.SaveAsync(_allProfiles); }
            catch (Exception ex) { App.LogException(ex); }
            RefreshProfiles();
        }
    }

    private void CloseSettings()
    {
        SettingsHost.Visibility = Visibility.Collapsed;
        WorkspaceView.Visibility = Visibility.Visible;
        SettingsBackButton.Visibility = Visibility.Collapsed;
        TitleSettingsBreadcrumb.Visibility = Visibility.Collapsed;
        SidebarToggleButton.Visibility = Visibility.Visible;
        UpdateActivePane();
        DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private async Task SavePreferencesAsync(AppPreferences preferences)
    {
        await _preferencesGate.WaitAsync();
        try
        {
            preferences = preferences with { UseSystemTray = preferences.KeepInTray, RememberWindowSize = true };
            if (preferences.Validate() is { } error) throw new ArgumentException(error);
            if (preferences.KeepInTray && !EnsureTray())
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
        UpdateAllTabHeaders();
        SyncProfileRowStates();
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
        if (_preferences.KeepInTray && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) HideToTray();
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
    {
        Notice.Title = title;
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.Visibility = Visibility.Visible;
        Notice.IsOpen = true;
    }

    private void DismissNotice()
    {
        Notice.IsOpen = false;
        Notice.Visibility = Visibility.Collapsed;
    }

    private void Notice_Closed(InfoBar sender, InfoBarClosedEventArgs args) => Notice.Visibility = Visibility.Collapsed;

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
            if (!_exitRequested && _preferences.KeepInTray) { HideToTray(); return; }
            if (_preferences.ConfirmOnExit && _panes.Any(p => p.State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting))
            {
                var dialog = new ContentDialog { Title = L.Text("Close workspace", "关闭工作空间"), Content = L.Text("All SSH connections will close. Remote programs may end with the connection unless they are running in tmux.", "所有 SSH 连接将断开。未启用 tmux 的远端程序可能随连接结束。"), PrimaryButtonText = L.Text("Disconnect and exit", "断开并退出"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) { _exitRequested = false; return; }
            }
            _closing = true;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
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

    private static bool IsInsideButton(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ButtonBase) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private static bool IsInsideTabStripItem(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is TerminalPane or ButtonBase) return false;
            if (element is TabViewItem) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T element && element.Name == name) return element;
            if (FindDescendantByName<T>(child, name) is { } match) return match;
        }
        return null;
    }

    public sealed class ProfileRow(ConnectionProfile profile) : INotifyPropertyChanged
    {
        private int _sessionCount;
        private int _activeCount;
        private SessionState _state = SessionState.Disconnected;
        private Brush _statusBrush = new SolidColorBrush(Color.FromArgb(255, 138, 150, 166));
        private Brush _statusFillBrush = new SolidColorBrush(Color.FromArgb(34, 138, 150, 166));
        private Brush _hostAccentBrush = new SolidColorBrush(Color.FromArgb(255, 56, 189, 248));
        private Brush _hostAccentFillBrush = new SolidColorBrush(Color.FromArgb(36, 56, 189, 248));
        private Brush _hostAccentBorderBrush = new SolidColorBrush(Color.FromArgb(88, 56, 189, 248));
        private Brush _authTagForegroundBrush = new SolidColorBrush(Color.FromArgb(255, 125, 211, 252));
        private Brush _authTagFillBrush = new SolidColorBrush(Color.FromArgb(36, 56, 189, 248));

        public ConnectionProfile Profile { get; } = profile;
        public string Name => Profile.Name;
        public string Endpoint => Profile.Port == 22 ? $"{Profile.Username}@{Profile.Host}" : $"{Profile.Username}@{Profile.Host}:{Profile.Port}";
        public string Subtitle => string.IsNullOrWhiteSpace(Profile.Group) ||
            Profile.Group.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
            Profile.Group.Equals("General", StringComparison.OrdinalIgnoreCase) ||
            Profile.Group == "默认分组"
            ? Endpoint
            : $"{Profile.Group} · {Endpoint}";
        public string AuthTag => Profile.Authentication == AuthenticationKind.PrivateKey
            ? (Profile.HasVaultPrivateKey ? L.Text("Vault key", "加密私钥") : L.Text("SSH key", "私钥"))
            : L.Text("Password", "密码");
        public string TmuxTag => $"tmux · {Profile.TmuxSession}";
        public Visibility TmuxTagVisibility => Profile.UseTmux ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SavedSecretVisibility => Profile.HasSavedCredential || Profile.HasVaultPrivateKey ? Visibility.Visible : Visibility.Collapsed;

        public Visibility StatusBadgeVisibility => _sessionCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Brush StatusBadgeBrush => _statusBrush;
        public Brush StatusPillFillBrush => _statusFillBrush;
        public Brush HostAccentBrush => _hostAccentBrush;
        public Brush HostAccentFillBrush => _hostAccentFillBrush;
        public Brush HostAccentBorderBrush => _hostAccentBorderBrush;
        public Brush AuthTagForegroundBrush => _authTagForegroundBrush;
        public Brush AuthTagFillBrush => _authTagFillBrush;
        public Visibility SessionCountVisibility => _sessionCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        public string SessionCountText => $"×{_sessionCount}";
        public Visibility ConnectActionVisibility => _sessionCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActiveActionsVisibility => _activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility StoppedActionsVisibility => _sessionCount > 0 && _activeCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        public string StatusLabel => _state switch
        {
            SessionState.Connected => L.Text("Connected", "已连接"),
            SessionState.Connecting => L.Text("Connecting", "连接中"),
            SessionState.Reconnecting => L.Text("Reconnecting", "重连中"),
            SessionState.Faulted => L.Text("Failed", "失败"),
            _ => L.Text("Disconnected", "已断开")
        };
        public string PrimaryCardActionText => _sessionCount > 0 ? L.Text("Open terminal", "打开终端") : L.Text("Connect", "连接");

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void UpdateSession(int sessionCount, int activeCount, SessionState state, Brush statusBrush, Brush statusFillBrush,
            Brush hostAccentBrush, Brush hostAccentFillBrush, Brush hostAccentBorderBrush,
            Brush authTagForegroundBrush, Brush authTagFillBrush)
        {
            _sessionCount = sessionCount;
            _activeCount = activeCount;
            _state = state;
            _statusBrush = statusBrush;
            _statusFillBrush = statusFillBrush;
            _hostAccentBrush = hostAccentBrush;
            _hostAccentFillBrush = hostAccentFillBrush;
            _hostAccentBorderBrush = hostAccentBorderBrush;
            _authTagForegroundBrush = authTagForegroundBrush;
            _authTagFillBrush = authTagFillBrush;
            Notify(nameof(StatusBadgeVisibility));
            Notify(nameof(StatusBadgeBrush));
            Notify(nameof(StatusPillFillBrush));
            Notify(nameof(HostAccentBrush));
            Notify(nameof(HostAccentFillBrush));
            Notify(nameof(HostAccentBorderBrush));
            Notify(nameof(AuthTagForegroundBrush));
            Notify(nameof(AuthTagFillBrush));
            Notify(nameof(SavedSecretVisibility));
            Notify(nameof(SessionCountVisibility));
            Notify(nameof(SessionCountText));
            Notify(nameof(ConnectActionVisibility));
            Notify(nameof(ActiveActionsVisibility));
            Notify(nameof(StoppedActionsVisibility));
            Notify(nameof(StatusLabel));
            Notify(nameof(PrimaryCardActionText));
        }

        private void Notify([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
