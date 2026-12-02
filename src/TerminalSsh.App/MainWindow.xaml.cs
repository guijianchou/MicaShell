using L = TerminalSsh.App.Localization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TerminalSsh.App;

public sealed partial class MainWindow : Window
{
    private readonly ConfigVault _vault = ConfigVault.ForDirectory(App.Storage.ConfigDirectory);
    private readonly ProfileStore _profiles;
    private readonly KnownHostsStore _knownHosts;
    private readonly CredentialStore _credentialStore;
    private readonly ProfileRepository _profileRepository;
    private readonly List<ConnectionProfile> _allProfiles = [];
    private readonly ObservableCollection<ProfileRow> _visibleProfiles = [];
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly UISettings _systemUiSettings = new();
    private bool _systemColorEventsRegistered;
    private CancellationTokenSource _windowLifetime = new();
    private bool _closing;
    private bool _allowClose;
    private bool _loaded;
    private bool _profilesReady;
    private bool _loadingWorkspace;
    private bool _vaultUsesMasterPassword;
    private bool _exitRequested;
    private bool _closePromptPending;
    private bool _hiddenToTray;
    private bool _minimizedToTaskbar;
    private bool _sidebarOpen = true;
    private string _profileFilter = "";
    private string? _selectionBeforeSearch;
    private bool _showHomeExplicitly;
    private bool _syncingProfileSelection;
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
        _profileRepository = new(App.Storage.ConfigDirectory, _vault);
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
        SetWorkspaceReady(false);
        ProfileList.ItemsSource = _visibleProfiles;
        QuickLaunchRepeater.ItemsSource = _visibleProfiles;
        SessionTabs.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SessionTabs_PointerReleased), handledEventsToo: true);
        Root.Loaded += OnLoaded;
        Root.SizeChanged += (_, _) => UpdateSidebarWidth();
        Root.ActualThemeChanged += (_, _) => UpdateAppearance();
        // AccessibilitySettings.HighContrastChanged can fail with ERROR_NOT_FOUND
        // in an unpackaged desktop process. UISettings supplies desktop color changes.
        try
        {
            _systemUiSettings.ColorValuesChanged += OnSystemColorsChanged;
            _systemColorEventsRegistered = true;
        }
        catch (System.Runtime.InteropServices.COMException ex) { App.LogException(ex); }
        Activated += (_, _) => { if (!_windowClosed) UpdateAppearance(); };
        AppWindow.Closing += OnWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (_, _) => { _windowClosed = true; _windowLifetime.Cancel(); _windowLifetime.Dispose(); if (_systemColorEventsRegistered) _systemUiSettings.ColorValuesChanged -= OnSystemColorsChanged; _vault.Lock(); _tray?.Dispose(); _tray = null; };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        EnsureTray();
        UpdateSidebarWidth();
        if (!await LoadWorkspaceAsync()) return;
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--ui-smoke")) await RunUiSmokeAsync();
#endif
    }

    private async Task<bool> LoadWorkspaceAsync()
    {
        if (_loadingWorkspace || _closing || _windowClosed) return false;
        _loadingWorkspace = true;
        SetWorkspaceReady(false);
        try
        {
            _vaultUsesMasterPassword = _vault.ProtectionMode == VaultProtectionMode.Passphrase;
            UpdateVaultBadge();
            if (_vaultUsesMasterPassword && !_vault.IsUnlocked && !await EnsureVaultUnlockedAsync())
            {
                _allowClose = true;
                Close();
                return false;
            }
            var profiles = await _profileRepository.LoadAsync(_windowLifetime.Token);
            if (_closing || _windowClosed) return false;
            _allProfiles.Clear();
            _allProfiles.AddRange(profiles);
            SetWorkspaceReady(true);
            RefreshProfiles();
            DismissNotice();
            if (App.StartupWarning is { } warning) ShowError(warning);
            return true;
        }
        catch (Exception ex)
        {
            if (_closing || _windowClosed) return false;
            SetWorkspaceReady(false);
            ShowError(L.Text($"Could not open this workspace. Original configuration was preserved: {ex.Message}", $"无法打开工作区，原有配置已保留：{ex.Message}"));
            var retry = new Button { Content = L.Text("Retry", "重试") };
            retry.Click += async (_, _) => await LoadWorkspaceAsync();
            Notice.ActionButton = retry;
            return false;
        }
        finally { _loadingWorkspace = false; }
    }

    private void SetWorkspaceReady(bool ready)
    {
        _profilesReady = ready;
        ProfileList.IsEnabled = SearchBox.IsEnabled = SettingsButton.IsEnabled =
            AddProfileButton.IsEnabled = HomeView.IsEnabled = ready;
    }

    private Task<bool> EnsureVaultUnlockedAsync() => UnlockVaultAsync(_vault, ShowDialogAsync);

    private async Task<bool> UnlockVaultAsync(ConfigVault vault, Func<ContentDialog, Task<ContentDialogResult>> showDialog)
    {
        var errorMessage = "";
        while (!vault.IsUnlocked && !_windowClosed && !_closing)
        {
            var passwordBox = new PasswordBox { Header = L.Text("Master password", "主密码"), MinWidth = 320 };
            var errorText = new TextBlock
            {
                Text = errorMessage, FontSize = 12,
                Visibility = string.IsNullOrEmpty(errorMessage) ? Visibility.Collapsed : Visibility.Visible,
                TextWrapping = TextWrapping.Wrap, Foreground = StateBrush(SessionState.Faulted)
            };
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
            if (await showDialog(dialog) != ContentDialogResult.Primary) return false;
            try
            {
                var ok = await vault.TryUnlockAsync(passwordBox.Password);
                passwordBox.Password = "";
                if (ok) return true;
                errorMessage = L.Text("Incorrect master password. Please try again.", "主密码不正确，请重试。");
            }
            catch (Exception ex)
            {
                passwordBox.Password = "";
                errorMessage = ex.Message;
            }
        }
        return vault.IsUnlocked;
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
        var width = Root.ActualWidth switch
        {
            > 0 and < 940 => 222,
            > 0 and < 1160 => 240,
            _ => 264
        };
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
        SyncSidebarSelectionToActiveTab();
        UpdateSessionStatus();
        DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private void SyncSidebarSelectionToActiveTab()
    {
        if (SelectedTerminal is not { } terminal) return;
        var row = _visibleProfiles.FirstOrDefault(r => r.Profile.Id == terminal.Profile.Id);
        if (row is null || ReferenceEquals(ProfileList.SelectedItem, row)) return;
        _syncingProfileSelection = true;
        try
        {
            ProfileList.SelectedItem = row;
            UpdateSelection();
        }
        finally { _syncingProfileSelection = false; }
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
        ProfileCountText.Text = L.Text($"{_visibleProfiles.Count} {(_visibleProfiles.Count == 1 ? "host" : "hosts")}", $"{_visibleProfiles.Count} 台主机");
        SidebarHostCount.Text = search.Length == 0 ? _allProfiles.Count.ToString() : $"{_visibleProfiles.Count} / {_allProfiles.Count}";
        _syncingProfileSelection = true;
        try
        {
            ProfileList.SelectedItem = _visibleProfiles.FirstOrDefault(p => p.Profile.Id == selectId) ?? _visibleProfiles.FirstOrDefault();
        }
        finally { _syncingProfileSelection = false; }
        UpdateSelection();
        UpdateOverviewStatusTiles();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_windowClosed) App.ApplyGuiFont(Root, _preferences);
        });
    }

    private void UpdateVaultBadge()
    {
        if (VaultStatusText is null) return;
        VaultStatusText.Text = _vaultUsesMasterPassword ? L.Text("Master key", "主密码") : L.Text("Encrypted", "已加密");
        ToolTipService.SetToolTip(VaultStatusBadge, _vaultUsesMasterPassword
            ? L.Text("Config & saved credentials encrypted with Master Password (PBKDF2-SHA256 + AES-256-GCM)", "配置与已保存凭据使用主密码加密（PBKDF2-SHA256 + AES-256-GCM）")
            : L.Text("Config & saved credentials encrypted with Windows DPAPI + AES-256-GCM", "配置与已保存凭据使用 Windows DPAPI + AES-256-GCM 加密"));
    }

    private void UpdateSelection()
    {
        if (DetailEditButton is null) return;
        var p = SelectedProfile;
        var hasSelection = p is not null;
        DetailConnectButton.IsEnabled = DetailEditButton.IsEnabled = DeleteButton.IsEnabled = hasSelection;
        SelectedHostCard.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        var filtered = !string.IsNullOrWhiteSpace(SearchBox.Text);
        EmptyWelcomeCard.Visibility = !hasSelection && !filtered && _allProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoSearchResultsCard.Visibility = !hasSelection && filtered && _visibleProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (p is null)
        {
            SelectedNameText.Text = L.Text("No host selected", "尚未选择主机");
            SelectedEndpointText.Text = "";
            SelectedHostMetadata.Text = "";
            SelectedHostChips.Children.Clear();
            SelectedHostStatusPill.Visibility = Visibility.Collapsed;
            UpdateQuickConnectCard();
            return;
        }

        SelectedNameText.Text = p.Name;
        SelectedEndpointText.Text = $"{p.Username}@{p.Host}:{p.Port}";
        CopyEndpointIcon.Glyph = "\uE8C8";
        var (hostFg, hostFill, hostBorder) = HostAccentPalette(p);
        SelectedHostAccentStrip.Background = hostFg;
        HostIdentityTile.Background = hostFill;
        HostIdentityTile.BorderBrush = hostBorder;
        HostIdentityIcon.Foreground = hostFg;

        ToolTipService.SetToolTip(SelectedNameText, p.Name);
        ToolTipService.SetToolTip(SelectedEndpointText, SelectedEndpointText.Text);
        SelectedHostGroup.Text = p.Group;
        SelectedGroupLine.Visibility = string.IsNullOrWhiteSpace(p.Group) ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(SelectedHostGroup, p.Group);
        BuildSelectedHostChips(p);
        SelectedHostMetadata.Text = DescribeConnectionOptions(p);
        UpdateSelectedHostStatusBadge();
        UpdateQuickConnectCard();
        SyncProfileRowStates();
    }

    private void BuildSelectedHostChips(ConnectionProfile p)
    {
        SelectedHostChips.Children.Clear();
        var (authFg, authFill) = AuthTagPalette(p.Authentication);
        var authLabel = p.Authentication == AuthenticationKind.PrivateKey
            ? (p.HasVaultPrivateKey ? L.Text("Vault key", "加密私钥") : L.Text("SSH key", "私钥认证"))
            : L.Text("Password", "密码认证");
        SelectedHostChips.Children.Add(OverviewChip(authLabel, authFill, authFg));

        if (p.HasSavedCredential || p.HasVaultPrivateKey)
        {
            SelectedHostChips.Children.Add(OverviewChip(
                L.Text("Saved", "已加密保存"),
                ResolveThemeBrush("VaultBadgeFillBrush", Color.FromArgb(24, 79, 70, 229), Color.FromArgb(36, 129, 140, 248)),
                ResolveThemeBrush("VaultBadgeForegroundBrush", Color.FromArgb(255, 67, 56, 202), Color.FromArgb(255, 165, 180, 252)),
                "\uE72E"));
        }

        if (p.UseTmux)
        {
            SelectedHostChips.Children.Add(OverviewChip(
                $"tmux · {p.TmuxSession}",
                ResolveThemeBrush("VioletSubtleBrush", Color.FromArgb(24, 124, 58, 237), Color.FromArgb(36, 167, 139, 250)),
                ResolveThemeBrush("VioletAccentBrush", Color.FromArgb(255, 109, 40, 217), Color.FromArgb(255, 196, 181, 253))));
        }
        App.ApplyGuiFont(SelectedHostChips, _preferences);
    }

    private static Border OverviewChip(string text, Brush background, Brush foreground, string? glyph = null)
    {
        UIElement content;
        if (glyph is not null)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new FontIcon { Glyph = glyph, FontSize = 9.5, Foreground = foreground });
            stack.Children.Add(new TextBlock { Text = text, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = foreground });
            content = stack;
        }
        else
        {
            content = new TextBlock { Text = text, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = foreground };
        }
        return new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Child = content
        };
    }

    private bool IsHighContrast => _accessibilitySettings.HighContrast;

    private void OnSystemColorsChanged(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() => { if (!_windowClosed) UpdateAppearance(); });

    private static string PaletteThemeKey(bool highContrast, ElementTheme theme) =>
        highContrast ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Dark";

    private Brush ResolveThemeBrush(string key, Color lightFallback, Color darkFallback, bool? highContrast = null)
    {
        var themeKey = PaletteThemeKey(highContrast ?? IsHighContrast, Root.ActualTheme);
        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var entry) &&
                entry is ResourceDictionary themeDict &&
                themeDict.TryGetValue(key, out var found) &&
                found is Brush brush)
                return brush;
        }
        return new SolidColorBrush(Root.ActualTheme == ElementTheme.Light ? lightFallback : darkFallback);
    }

    private static string DescribeConnectionOptions(ConnectionProfile profile)
    {
        var details = new List<string>
        {
            L.Text($"Keepalive {profile.KeepAliveSeconds}s", $"保活 {profile.KeepAliveSeconds}s"),
            profile.AutoReconnect ? L.Text("Auto-reconnect", "自动重连") : L.Text("Manual reconnect", "手动重连")
        };
        return string.Join("  ·  ", details);
    }

    private void ClearOverviewSearch_Click(object sender, RoutedEventArgs args)
    {
        SearchBox.Text = "";
        if (SidebarPane.Visibility == Visibility.Visible) SearchBox.Focus(FocusState.Programmatic);
        else NewConnectionButton.Focus(FocusState.Programmatic);
    }

    private void SelectedHostLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 620;
        Grid.SetColumnSpan(SelectedHostDetails, compact ? 2 : 1);
        Grid.SetColumn(SelectedHostActions, compact ? 0 : 1);
        Grid.SetColumnSpan(SelectedHostActions, compact ? 2 : 1);
        Grid.SetRow(SelectedHostActions, compact ? 1 : 0);
        SelectedHostActions.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SelectedHostActions.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }

    private void OverviewSummary_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var grid = (Grid)sender;
        var stacked = args.NewSize.Width < 640;
        var index = 0;
        foreach (var tile in grid.Children.OfType<Button>())
        {
            Grid.SetRow(tile, stacked ? index : 0);
            Grid.SetColumn(tile, stacked ? 0 : index);
            Grid.SetColumnSpan(tile, stacked ? 3 : 1);
            index++;
        }
    }

    private void UpdateSelectedHostStatusBadge()
    {
        if (SelectedHostStatusPill is null) return;
        var p = SelectedProfile;
        if (p is null)
        {
            SelectedHostStatusPill.Visibility = Visibility.Collapsed;
            return;
        }
        var tabs = FindTabsForProfile(p.Id);
        ApplySelectedHostSessionStatus(tabs.Select(tab => ((TerminalPane)tab.Content).State).ToArray());
    }

    private void ApplySelectedHostSessionStatus(IReadOnlyCollection<SessionState> states)
    {
        var connected = states.Count(state => state == SessionState.Connected);
        var state = ReduceSessionStates(states);
        SelectedHostStatusPill.Visibility = Visibility.Visible;
        var stateBrush = StateBrush(state);
        SelectedHostStatusDot.Fill = stateBrush;
        SelectedHostStatusPill.Background = StateFillBrush(state);
        if (states.Count > 0)
        {
            SelectedHostStatusText.Text = connected > 0
                ? L.Text($"Connected ({connected})", $"已连接 ({connected})") : SessionStateLabel(state);
            if (state == SessionState.Disconnected)
                SelectedHostStatusText.ClearValue(TextBlock.ForegroundProperty);
            else
                SelectedHostStatusText.Foreground = stateBrush;
            if (state == SessionState.Connected)
                SelectedHostStatusPill.BorderBrush = ResolveThemeBrush("AccentMintBorderBrush", Color.FromArgb(72, 5, 150, 105), Color.FromArgb(92, 52, 211, 153));
            else
                SelectedHostStatusPill.ClearValue(Border.BorderBrushProperty);
            DetailConnectLabel.Text = L.Text("Open terminal", "打开终端");
            DetailConnectIcon.Glyph = "\uE756";
            DetailNewTabButton.Visibility = Visibility.Visible;
        }
        else
        {
            SelectedHostStatusText.Text = L.Text("Not connected", "未连接");
            SelectedHostStatusText.ClearValue(TextBlock.ForegroundProperty);
            SelectedHostStatusPill.ClearValue(Border.BorderBrushProperty);
            DetailConnectLabel.Text = L.Text("Connect", "连接");
            DetailConnectIcon.Glyph = "\uE768";
            DetailNewTabButton.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateOverviewStatusTiles()
    {
        if (OverviewHostsValue is null) return;
        var open = _panes.Count;
        var connected = _panes.Count(p => p.State == SessionState.Connected);
        OverviewHostsValue.Text = open > 0
            ? L.Text($"{open} open · {connected} connected", $"{open} 个已打开 · {connected} 个在线")
            : L.Text("No open terminals", "没有已打开的终端");

        OverviewVaultValue.Text = _vaultUsesMasterPassword
            ? L.Text("AES-256-GCM · Master key", "AES-256-GCM · 主密码")
            : L.Text("AES-256-GCM · DPAPI", "AES-256-GCM · DPAPI");

        var modeLabel = App.Storage.Mode switch
        {
            "portable" => L.Text("Portable", "便携模式"),
            "custom" => L.Text("Custom", "自定义目录"),
            _ => App.Storage.IsDevelopment ? L.Text("Dev local", "开发隔离") : L.Text("Local", "本机存储")
        };
        OverviewProfileValue.Text = $"{App.Storage.ProfileName} · {modeLabel}";

        if (OverviewHeroSubtitle is not null)
        {
            var hostCount = _allProfiles.Count;
            OverviewHeroSubtitle.Text = hostCount > 0
                ? L.Text($"{hostCount} saved {(hostCount == 1 ? "host" : "hosts")} · AES-256-GCM encrypted", $"{hostCount} 台已保存主机 · AES-256-GCM 加密保护")
                : L.Text("Encrypted Windows 11 SSH workspace", "原生 Windows 11 加密 SSH 工作空间");
        }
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
    {
        var filter = sender.Text.Trim();
        if (!_loaded || filter == _profileFilter) return;
        if (_profileFilter.Length == 0) _selectionBeforeSearch = SelectedProfile?.Id;
        _profileFilter = filter;
        RefreshProfiles(filter.Length == 0 ? _selectionBeforeSearch : null);
        if (filter.Length == 0) _selectionBeforeSearch = null;
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelection();
        if (_syncingProfileSelection || !_loaded || SelectedProfile is not { } profile) return;
        ActivateHostView(profile, cycleIfAlreadySelected: false);
    }

    private void ProfileList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ProfileRow row) return;
        // Handles clicking an already-selected host (when SelectionChanged does not fire)
        // or cycling between multiple open terminals for the same host.
        if (ReferenceEquals(ProfileList.SelectedItem, row))
            ActivateHostView(row.Profile, cycleIfAlreadySelected: true);
    }

    private void ActivateHostView(ConnectionProfile profile, bool cycleIfAlreadySelected)
    {
        var matchingTabs = FindTabsForProfile(profile.Id);
        if (matchingTabs.Count > 0)
        {
            var currentTab = SessionTabs.SelectedItem as TabViewItem;
            TabViewItem targetTab;
            if (cycleIfAlreadySelected && !_showHomeExplicitly && currentTab is not null && matchingTabs.Count > 1 && matchingTabs.Contains(currentTab))
                targetTab = matchingTabs[(matchingTabs.IndexOf(currentTab) + 1) % matchingTabs.Count];
            else if (currentTab is not null && matchingTabs.Contains(currentTab))
                targetTab = currentTab;
            else
                targetTab = matchingTabs.FirstOrDefault(t => (t.Content as TerminalPane)?.State == SessionState.Connected) ?? matchingTabs[0];
            _showHomeExplicitly = false;
            SessionTabs.SelectedItem = targetTab;
            UpdateSessionStatus();
            DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
        }
        else
        {
            // No open session for this host: switch main area to Overview so the UI matches the selected host.
            _showHomeExplicitly = true;
            UpdateSessionStatus();
        }
    }

    private async void ProfileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (SelectedProfile is { } p) await OpenConnectionAsync(p);
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) { if (SelectedProfile is { } p) await OpenConnectionAsync(p); }

    private async void DetailConnect_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } p) return;
        var tabs = FindTabsForProfile(p.Id);
        if (tabs.Count > 0)
        {
            ActivateHostView(p, cycleIfAlreadySelected: false);
            return;
        }
        await OpenConnectionAsync(p);
    }

    private async void CopySelectedEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } p) return;
        try
        {
            var pkg = new DataPackage();
            pkg.SetText($"{p.Username}@{p.Host}:{p.Port}");
            Clipboard.SetContent(pkg);
            CopyEndpointIcon.Glyph = "\uE73E";
            await Task.Delay(1200);
            if (!_windowClosed) CopyEndpointIcon.Glyph = "\uE8C8";
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OverviewHostsTile_Click(object sender, RoutedEventArgs e)
    {
        if (_panes.Count > 0) ShowSessions_Click(sender, e);
        else await EditProfileAsync(null);
    }

    private void OverviewVaultTile_Click(object sender, RoutedEventArgs e) => OpenSettings("storage");
    private void OverviewProfileTile_Click(object sender, RoutedEventArgs e) => OpenSettings("storage");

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

    private void QuickCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (sender is FrameworkElement { Tag: ProfileRow row } && !ReferenceEquals(ProfileList.SelectedItem, row))
            ProfileList.SelectedItem = row;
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
        App.ApplyGuiFont(menu, _preferences);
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
            App.ApplyGuiFont(menu, _preferences);
        };
        tab.ContextFlyout = menu;
    }

    private async Task EditProfileAsync(ConnectionProfile? profile)
    {
        await _dialogGate.WaitAsync();
        _dialogOpen = true;
        try
        {
            if (_windowClosed || _closing || !_profilesReady) return;
            var windowToken = _windowLifetime.Token;
            SavedCredential? existingSecret = null;
            ConnectionProfile? baseline = null;
            if (profile is not null)
            {
                profile = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
                if (profile is null) return;
                baseline = profile.Clone();
                existingSecret = await _credentialStore.GetAsync(profile.Id).WaitAsync(windowToken);
            }
            windowToken.ThrowIfCancellationRequested();
            var dialog = new ProfileDialog(WinRT.Interop.WindowNative.GetWindowHandle(this), profile, _preferences, existingSecret, _vault.ProtectionMode) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            App.ApplyGuiFont(dialog, _preferences);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Profile is not { } updated) return;
            var proposed = await _profileRepository.UpsertAsync(updated, dialog.SecretToSave, baseline, windowToken);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            if (_closing || _windowClosed) return;
            RefreshProfiles(updated.Id);
            ShowNotice(L.Text("Connection saved (encrypted)", "连接已加密保存"), L.Text($"{updated.Name} · Click its Connect button or double-click in the sidebar.", $"{updated.Name} · 点击右侧连接按钮或双击主机即可连接。"), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            if (await ReloadProfilesAfterMutationFailureAsync(ex) && !_closing && !_windowClosed)
                ShowError(L.Text($"Could not save the connection: {ex.Message}", $"保存失败：{ex.Message}"));
        }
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
            if (_windowClosed || _closing || !_profilesReady) return;
            var windowToken = _windowLifetime.Token;
            var current = _allProfiles.FirstOrDefault(p => p.Id == profile.Id);
            if (current is null) return;
            var baseline = current.Clone();
            var dialog = new ContentDialog { Title = L.Text("Delete connection", "删除连接"), Content = L.Text($"Delete the saved profile and any encrypted credentials for {current.Name}? Open sessions will keep running.", $"删除「{current.Name}」的加密配置及已保存凭据？已打开的会话会继续运行。"), PrimaryButtonText = L.Text("Delete", "删除"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            App.ApplyGuiFont(dialog, _preferences);
            // Hold the same gate as Edit through persistence and list refresh.
            // Otherwise an editor can reopen a profile while its delete is saving.
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var proposed = await _profileRepository.DeleteAsync(profile.Id, baseline, windowToken);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            if (!_closing && !_windowClosed) RefreshProfiles();
        }
        catch (Exception ex)
        {
            if (await ReloadProfilesAfterMutationFailureAsync(ex) && !_closing && !_windowClosed) ShowError(ex.Message);
        }
        finally { _dialogOpen = false; _dialogGate.Release(); }
    }

    private Task OpenConnectionAsync(ConnectionProfile profile, bool forcePrompt = false, string? promptHint = null) =>
        _closing || _windowClosed || !_profilesReady ? Task.CompletedTask :
        OpenConnectionCoreAsync(profile, _windowLifetime.Token, _profileRepository.ReadConnectionAsync, forcePrompt, promptHint);

    private async Task OpenConnectionCoreAsync(ConnectionProfile profile, CancellationToken windowToken,
        Func<ConnectionProfile, CancellationToken, Task<SavedConnection>> readConnection, bool forcePrompt = false, string? promptHint = null)
    {
        try
        {
            windowToken.ThrowIfCancellationRequested();
            var baseline = await readConnection(profile, windowToken).WaitAsync(windowToken);
            profile = baseline.Profile;
            var saved = baseline.Credential;
            Credentials? credentials = null;
            var saveAfterConnect = false;

            if (!forcePrompt && saved is not null)
            {
                if (profile.Authentication == AuthenticationKind.Password && !string.IsNullOrEmpty(saved.Password))
                {
                    credentials = new Credentials(saved.Password, "");
                }
                else if (profile.Authentication == AuthenticationKind.PrivateKey)
                {
                    var keyContent = saved.PrivateKeyContent ?? "";
                    var hasKeySource = !string.IsNullOrEmpty(keyContent) || !string.IsNullOrWhiteSpace(profile.PrivateKeyPath);
                    if (hasKeySource && (!string.IsNullOrEmpty(saved.KeyPassphrase) ||
                        (profile.HasVaultPrivateKey && !await Task.Run(() => SshSession.ImportedKeyNeedsPassphrase(keyContent), windowToken))))
                    {
                        credentials = new Credentials("", saved.KeyPassphrase, keyContent);
                    }
                }
            }

            if (credentials is null)
            {
                var secret = new PasswordBox
                {
                    Name = "ConnectSecret",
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
                var prompt = new ContentDialog { Name = "ConnectionCredentialDialog", Title = L.Text($"Connect to {profile.Name}", $"连接到 {profile.Name}"), Content = content, PrimaryButtonText = L.Text("Connect", "连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Primary };
                prompt.Opened += (_, _) => secret.Focus(FocusState.Programmatic);
                if (await ShowDialogAsync(prompt, windowToken) != ContentDialogResult.Primary) return;
                windowToken.ThrowIfCancellationRequested();

                var existingKeyContent = saved?.PrivateKeyContent ?? "";
                credentials = profile.Authentication == AuthenticationKind.Password
                    ? new Credentials(secret.Password, "")
                    : new Credentials("", secret.Password, existingKeyContent);
                saveAfterConnect = remember.IsChecked == true;
                secret.Password = "";
            }

            // Freeze settings for an open tab; editing a saved profile affects future sessions.
            windowToken.ThrowIfCancellationRequested();
            var snapshot = profile.Clone();
            var terminal = new TerminalPane(snapshot, credentials, _knownHosts, ConfirmHostKeyAsync, ShowDialogAsync, CanTerminalClaimFocus, RecoverTerminalAuthenticationAsync);
            var tab = new TabViewItem { Content = terminal, IsClosable = true };
            AttachTabContextMenu(tab);
            terminal.CloseRequested += async () => await CloseTabAsync(tab);
            terminal.StatusChanged += (state, message) =>
            {
                UpdateTabHeader(tab);
                ToolTipService.SetToolTip(tab, $"{terminal.Profile.Username}@{terminal.Profile.Host}:{terminal.Profile.Port}\n{message}");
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
            SyncSidebarSelectionToActiveTab();
            DismissNotice();
            UpdateSessionStatus();
            await terminal.ConnectAsync().WaitAsync(windowToken);
            if (saveAfterConnect && _panes.Contains(terminal) && terminal.State == SessionState.Connected)
                await SaveTerminalAuthenticationAsync(snapshot, credentials, windowToken, baseline,
                    () => _panes.Contains(terminal) && terminal.State == SessionState.Connected);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!windowToken.IsCancellationRequested) ShowError(L.Text($"Connection failed: {ex.Message}", $"连接失败：{ex.Message}")); }
    }

    private bool CanTerminalClaimFocus() =>
        !_dialogOpen && !_closing && !_windowClosed && !_hiddenToTray && !_minimizedToTaskbar &&
        SettingsHost.Visibility != Visibility.Visible && SessionsView.Visibility == Visibility.Visible;

    private async Task<TerminalAuthentication?> RecoverTerminalAuthenticationAsync(TerminalPane terminal, Exception failure, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _windowLifetime.Token);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        var profile = terminal.Profile.Clone();
        var listed = _allProfiles.FirstOrDefault(saved => saved.Id == profile.Id);
        var savedBaseline = listed is not null && listed.Host == profile.Host && listed.Port == profile.Port
            ? await _profileRepository.ReadConnectionAsync(listed, token) : null;
        var previousCredentials = terminal.CurrentCredentials;
        var username = new TextBox { Name = "AuthUsername", Header = L.Text("Username", "用户名"), Text = profile.Username };
        var method = new ComboBox { Name = "AuthMethod", Header = L.Text("Authentication", "身份验证"), HorizontalAlignment = HorizontalAlignment.Stretch };
        method.Items.Add(L.Text("Password", "密码"));
        method.Items.Add(L.Text("Private key", "SSH 私钥"));
        method.SelectedIndex = profile.Authentication == AuthenticationKind.PrivateKey ? 1 : 0;
        var secret = new PasswordBox { Name = "AuthSecret", Header = L.Text("Password", "密码") };
        var keyPath = new TextBox { Name = "AuthKeyPath", Header = L.Text("Private key file path", "私钥文件路径"), Text = profile.PrivateKeyPath, MinWidth = 320 };
        var storedKey = new CheckBox
        {
            Name = "AuthUseStoredKey", Content = L.Text("Use the imported encrypted key", "使用已导入的加密私钥"),
            Visibility = string.IsNullOrEmpty(previousCredentials.PrivateKeyContent) ? Visibility.Collapsed : Visibility.Visible,
            IsChecked = !string.IsNullOrEmpty(previousCredentials.PrivateKeyContent)
        };
        var browse = new Button { Content = L.Text("Choose a different key…", "选择其他私钥…") };
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file is not null) { keyPath.Text = file.Path; storedKey.IsChecked = false; }
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        var keyOptions = new StackPanel { Spacing = 8 };
        keyOptions.Children.Add(storedKey);
        keyOptions.Children.Add(keyPath);
        keyOptions.Children.Add(browse);
        void UpdateAuthenticationControls()
        {
            var isKey = method.SelectedIndex == 1;
            keyOptions.Visibility = isKey ? Visibility.Visible : Visibility.Collapsed;
            keyPath.IsEnabled = storedKey.IsChecked != true;
            secret.Header = isKey ? L.Text("Key passphrase (blank for an unencrypted key)", "私钥口令（未加密私钥可留空）") : L.Text("Password", "密码");
        }
        method.SelectionChanged += (_, _) => UpdateAuthenticationControls();
        storedKey.Checked += (_, _) => UpdateAuthenticationControls();
        storedKey.Unchecked += (_, _) => UpdateAuthenticationControls();
        UpdateAuthenticationControls();
        var remember = new CheckBox { Name = "AuthRemember", Content = L.Text("Save these details after a successful connection", "连接成功后保存这些设置与凭据") };
        var error = new TextBlock { Name = "AuthError", TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Foreground = StateBrush(SessionState.Faulted) };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = L.Text("Authentication failed. Update the credentials for this terminal, then reconnect.", "身份验证失败。请更新当前终端的凭据后重新连接。"),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock { Text = $"{profile.Host}:{profile.Port}", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(username); content.Children.Add(method); content.Children.Add(keyOptions); content.Children.Add(secret);
        content.Children.Add(remember); content.Children.Add(error);
        var dialog = new ContentDialog
        {
            Name = "AuthenticationRecoveryDialog", Title = L.Text("Update authentication", "更新身份验证"),
            Content = new ScrollViewer { Content = content, MaxHeight = 580 },
            PrimaryButtonText = L.Text("Reconnect", "重新连接"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Primary
        };
        ConnectionProfile? updated = null;
        Credentials? credentials = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var proposed = profile.Clone();
            proposed.Username = username.Text.Trim();
            proposed.Authentication = method.SelectedIndex == 1 ? AuthenticationKind.PrivateKey : AuthenticationKind.Password;
            var useStoredKey = proposed.Authentication == AuthenticationKind.PrivateKey && storedKey.IsChecked == true;
            proposed.PrivateKeyPath = proposed.Authentication == AuthenticationKind.PrivateKey && !useStoredKey ? keyPath.Text.Trim() : "";
            proposed.HasVaultPrivateKey = useStoredKey;
            var validation = proposed.Validate();
            if (validation is not null)
            {
                error.Text = validation; error.Visibility = Visibility.Visible; args.Cancel = true; return;
            }
            updated = proposed;
            credentials = proposed.Authentication == AuthenticationKind.Password
                ? new Credentials(secret.Password, "")
                : new Credentials("", secret.Password, useStoredKey ? previousCredentials.PrivateKeyContent : "");
        };
        try
        {
            if (await ShowDialogAsync(dialog, token) != ContentDialogResult.Primary || updated is null || credentials is null) return null;
            token.ThrowIfCancellationRequested();
            var savedProfile = updated;
            var savedCredentials = credentials;
            return new(savedProfile, savedCredentials, remember.IsChecked == true
                ? () => SaveTerminalAuthenticationAsync(savedProfile, savedCredentials, ct, savedBaseline,
                    () => _panes.Contains(terminal) && terminal.State == SessionState.Connected) : null);
        }
        finally { secret.Password = ""; }
    }

    private async Task SaveTerminalAuthenticationAsync(ConnectionProfile snapshot, Credentials credentials, CancellationToken ct,
        SavedConnection? baseline, Func<bool> canSave)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _windowLifetime.Token);
        var token = lifetime.Token;
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!canSave()) return;
            var current = _allProfiles.FirstOrDefault(profile => profile.Id == snapshot.Id);
            if (current is null || current.Host != snapshot.Host || current.Port != snapshot.Port)
                return; // A deleted or repointed saved host cannot receive credentials from an older open tab.
            if (baseline is null) return;
            var proposed = await _profileRepository.SaveAuthenticationAsync(baseline, snapshot, credentials, token);
            _allProfiles.Clear(); _allProfiles.AddRange(proposed);
            if (!_closing && !_windowClosed) RefreshProfiles(snapshot.Id);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            if (!await ReloadProfilesAfterMutationFailureAsync(ex))
                throw new IOException(Notice.Message, ex);
            throw;
        }
        finally { _dialogGate.Release(); }
    }

    private async Task<bool> ReloadProfilesAfterMutationFailureAsync(Exception original)
    {
        if (_windowClosed || _closing) return true;
        try
        {
            var profiles = await _profileRepository.LoadAsync();
            _allProfiles.Clear(); _allProfiles.AddRange(profiles);
            if (_closing || _windowClosed) return true;
            SetWorkspaceReady(true);
            RefreshProfiles();
            return true;
        }
        catch (Exception recovery)
        {
            if (_closing || _windowClosed) return true;
            SetWorkspaceReady(false);
            ShowError(L.Text($"Configuration recovery is pending. Close programs holding configuration files, then retry. {recovery.Message}",
                $"配置恢复尚未完成。请关闭占用配置文件的程序后重试。{recovery.Message}"));
            var retry = new Button { Content = L.Text("Retry", "重试") };
            retry.Click += async (_, _) => await LoadWorkspaceAsync();
            Notice.ActionButton = retry;
            App.LogException(new AggregateException(original, recovery));
            return false;
        }
    }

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
        if (IsHighContrast && selected)
            dot.Fill = ResolveThemeBrush("TabViewItemHeaderForegroundSelected", Colors.Black, Colors.White);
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
        App.ApplyGuiFont(grid, _preferences);

        tab.IconSource = null;
        tab.Header = grid;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, pane.Profile.Name);
    }

    private Brush StateBrush(SessionState state, bool? highContrast = null)
    {
        var key = state switch
        {
            SessionState.Connected => "StatusConnectedBrush",
            SessionState.Connecting or SessionState.Reconnecting => "StatusConnectingBrush",
            SessionState.Faulted => "StatusErrorBrush",
            _ => "StatusIdleBrush"
        };
        return ResolveThemeBrush(key, Colors.Black, Colors.White, highContrast);
    }

    private Brush StateFillBrush(SessionState state, bool? highContrast = null)
    {
        var key = state switch
        {
            SessionState.Connected => "StatusConnectedFillBrush",
            SessionState.Connecting or SessionState.Reconnecting => "StatusConnectingFillBrush",
            SessionState.Faulted => "StatusErrorFillBrush",
            _ => "StatusIdleFillBrush"
        };
        return ResolveThemeBrush(key, Color.FromArgb(24, 100, 116, 139), Color.FromArgb(32, 148, 163, 184), highContrast);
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
                var dialog = new ContentDialog { Name = "ServerIdentityDialog", Title = L.Text("Verify server identity", "确认服务器身份"), Content = panel, PrimaryButtonText = L.Text("Trust and save", "信任并保存"), SecondaryButtonText = L.Text("Trust once", "仅本次信任"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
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
            App.ApplyGuiFont(dialog, _preferences);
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
        menu.Opening += (_, _) => App.ApplyGuiFont(menu, _preferences);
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
        if (!_showHomeExplicitly && e.RemovedItems.Count > 0) SyncSidebarSelectionToActiveTab();
        UpdateSessionStatus();
        if (!_showHomeExplicitly && SelectedTerminal is { } terminal)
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

        SidebarSessionStatus.Visibility = hasSessions ? Visibility.Visible : Visibility.Collapsed;
        if (hasSessions)
        {
            GlobalStatusText.Text = L.Text(
                $"{count} connected · {_panes.Count} {(_panes.Count == 1 ? "terminal" : "terminals")}",
                $"{count} 个在线 · {_panes.Count} 个终端");
            StatusDot.Fill = StateBrush(ReduceSessionStates(_panes.Select(pane => pane.State)));
        }

        HomeView.Visibility = showSessions ? Visibility.Collapsed : Visibility.Visible;
        SessionsView.Visibility = showSessions ? Visibility.Visible : Visibility.Collapsed;

        SessionsNavButton.IsEnabled = hasSessions;
        SessionCountPill.Visibility = hasSessions ? Visibility.Visible : Visibility.Collapsed;
        SessionCountBadge.Text = _panes.Count.ToString();
        HomeNavButton.Style = (Style)Application.Current.Resources[showSessions ? "WorkspaceNavigationStyle" : "OverviewSelectedNavigationStyle"];
        SessionsNavButton.Style = (Style)Application.Current.Resources[showSessions ? "OverviewSelectedNavigationStyle" : "WorkspaceNavigationStyle"];

        ActiveSessionsBanner.Visibility = hasSessions && !showSessions ? Visibility.Visible : Visibility.Collapsed;
        if (hasSessions && !showSessions)
        {
            ActiveSessionsBannerText.Text = L.Text(
                $"{count} connected · {_panes.Count} open {(_panes.Count == 1 ? "terminal" : "terminals")} running in the background",
                $"{count} 个连接在线 · {_panes.Count} 个终端正在后台运行");
        }

        SyncProfileRowStates();
        UpdateSelectedHostStatusBadge();
        UpdateOverviewStatusTiles();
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
        var best = ReduceSessionStates(matching.Select(pane => pane.State));
        var (hostFg, hostFill, hostBorder) = HostAccentPalette(row.Profile);
        var (authFg, authFill) = AuthTagPalette(row.Profile.Authentication);
        var isSelected = SelectedProfile is { } selected && selected.Id == row.Profile.Id;
        var cardBorder = isSelected
            ? hostBorder
            : ResolveThemeBrush("WorkspaceSubtleStrokeBrush", Color.FromArgb(26, 15, 23, 42), Color.FromArgb(30, 226, 232, 240));
        row.UpdateSession(matching.Length, active, best, StateBrush(best), StateFillBrush(best),
            hostFg, hostFill, hostBorder, authFg, authFill, cardBorder);
    }

    private (Brush Foreground, Brush Fill, Brush Border) HostAccentPalette(ConnectionProfile profile)
    {
        if (IsHighContrast)
        {
            var fg = ResolveThemeBrush("WorkspaceAccentBrush", Colors.Black, Colors.White, highContrast: true);
            var bg = ResolveThemeBrush("WorkspaceCardBrush", Colors.White, Colors.Black, highContrast: true);
            var bd = ResolveThemeBrush("WorkspaceDividerBrush", Colors.Black, Colors.White, highContrast: true);
            return (fg, bg, bd);
        }
        var light = Root.ActualTheme == ElementTheme.Light;
        var darkColors = new[]
        {
            Color.FromArgb(255, 56, 189, 248),  // Sky Azure
            Color.FromArgb(255, 129, 140, 248), // Indigo Iris
            Color.FromArgb(255, 52, 211, 153),  // Jade Mint
            Color.FromArgb(255, 192, 132, 252), // Amethyst Violet
            Color.FromArgb(255, 45, 212, 191),  // Ocean Teal
            Color.FromArgb(255, 251, 191, 36)   // Warm Amber
        };
        var lightColors = new[]
        {
            Color.FromArgb(255, 2, 132, 199),   // Deep Sky
            Color.FromArgb(255, 79, 70, 229),   // Royal Indigo
            Color.FromArgb(255, 5, 150, 105),   // Emerald Jade
            Color.FromArgb(255, 124, 58, 237),  // Deep Violet
            Color.FromArgb(255, 13, 148, 136),  // Ocean Teal
            Color.FromArgb(255, 217, 119, 6)    // Rich Amber
        };
        var key = $"{profile.Name}:{profile.Host}";
        uint hash = 2166136261;
        foreach (var ch in key) hash = (hash ^ ch) * 16777619;
        var palette = light ? lightColors : darkColors;
        var c = palette[hash % (uint)palette.Length];
        return (
            new SolidColorBrush(c),
            new SolidColorBrush(Color.FromArgb(light ? (byte)22 : (byte)32, c.R, c.G, c.B)),
            new SolidColorBrush(Color.FromArgb(light ? (byte)64 : (byte)86, c.R, c.G, c.B))
        );
    }

    private (Brush Foreground, Brush Fill) AuthTagPalette(AuthenticationKind kind)
    {
        if (IsHighContrast)
        {
            return (
                ResolveThemeBrush("WorkspaceMutedBrush", Colors.Black, Colors.White, highContrast: true),
                ResolveThemeBrush("WorkspaceCardBrush", Colors.White, Colors.Black, highContrast: true)
            );
        }
        var light = Root.ActualTheme == ElementTheme.Light;
        var c = kind == AuthenticationKind.PrivateKey
            ? (light ? Color.FromArgb(255, 180, 83, 9) : Color.FromArgb(255, 252, 211, 77))
            : (light ? Color.FromArgb(255, 3, 105, 161) : Color.FromArgb(255, 125, 211, 252));
        return (new SolidColorBrush(c), new SolidColorBrush(Color.FromArgb(light ? (byte)24 : (byte)34, c.R, c.G, c.B)));
    }

    private static SessionState ReduceSessionStates(IEnumerable<SessionState> states)
    {
        var current = states.ToArray();
        foreach (var candidate in new[] { SessionState.Connected, SessionState.Reconnecting, SessionState.Connecting, SessionState.Faulted })
            if (current.Contains(candidate)) return candidate;
        return SessionState.Disconnected;
    }

    private static string SessionStateLabel(SessionState state) => state switch
    {
        SessionState.Connected => L.Text("Connected", "已连接"),
        SessionState.Connecting => L.Text("Connecting", "连接中"),
        SessionState.Reconnecting => L.Text("Reconnecting", "重连中"),
        SessionState.Faulted => L.Text("Failed", "失败"),
        _ => L.Text("Disconnected", "已断开")
    };

    private List<TabViewItem> FindTabsForProfile(string profileId) =>
        SessionTabs.TabItems.OfType<TabViewItem>()
            .Where(t => t.Content is TerminalPane pane && pane.Profile.Id == profileId)
            .ToList();

    private void UpdateActivePane()
    {
        var sessionsVisible = SessionsView.Visibility == Visibility.Visible && SettingsHost.Visibility != Visibility.Visible && !_hiddenToTray && !_minimizedToTaskbar;
        foreach (var pane in _panes)
            pane.SetActive(sessionsVisible && ReferenceEquals(pane, SelectedTerminal));
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void SettingsBack_Click(object sender, RoutedEventArgs e) => CloseSettings();

    private void OpenSettings(string? section = null)
    {
        if (_closing || _windowClosed || !_profilesReady) return;
        _settingsPane ??= new SettingsPane(_preferences, App.Storage, _vault, _credentialStore, SavePreferencesAsync, CloseSettings, ShowDialogAsync, OnVaultChangedAsync);
        _settingsPane.Update(_preferences);
        App.ApplyGuiFont(_settingsPane, _preferences);
        if (!string.IsNullOrEmpty(section)) _settingsPane.SelectSection(section);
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
        await _dialogGate.WaitAsync(_windowLifetime.Token);
        try
        {
            var profiles = await _profileRepository.LoadAsync(_windowLifetime.Token);
            _allProfiles.Clear(); _allProfiles.AddRange(profiles);
            if (!_closing && !_windowClosed)
            {
                _vaultUsesMasterPassword = _vault.ProtectionMode == VaultProtectionMode.Passphrase;
                UpdateVaultBadge();
                RefreshProfiles();
            }
        }
        catch (Exception ex) { await ReloadProfilesAfterMutationFailureAsync(ex); throw; }
        finally { _dialogGate.Release(); }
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
            var fontChanged = _preferences.GuiFontFamily != preferences.GuiFontFamily;
            _preferences = preferences;
            App.AcceptPreferences(preferences);
            ApplyPreferences();
            if (fontChanged) App.LogDiagnostic($"GUI font preference saved: choice={preferences.GuiFontFamily}");
        }
        finally { _preferencesGate.Release(); }
    }

    private void ApplyPreferences()
    {
        App.UpdateGuiFontResources(_preferences);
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
        UpdateVaultBadge();
        UpdateSelection();
        UpdateOverviewStatusTiles();
        ApplyTitleBarTheme();
        App.ApplyGuiFont(Root, _preferences);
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
        _minimizedToTaskbar = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        AppWindow.Show();
        Activate();
        UpdateActivePane();
        if (SessionsView.Visibility == Visibility.Visible && SettingsHost.Visibility != Visibility.Visible && !_dialogOpen)
            DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_loaded || _closing || _hiddenToTray) return;
        var minimized = sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized == _minimizedToTaskbar) return;
        _minimizedToTaskbar = minimized;
        UpdateActivePane();
        if (!minimized && SessionsView.Visibility == Visibility.Visible && SettingsHost.Visibility != Visibility.Visible && !_dialogOpen)
            DispatcherQueue.TryEnqueue(() => SelectedTerminal?.FocusTerminal());
    }

    private void ApplyTitleBarTheme()
    {
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = IsHighContrast ? null : Root.ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = IsHighContrast ? null : Root.ActualTheme == ElementTheme.Light ? ColorHelper.FromArgb(35, 0, 0, 0) : ColorHelper.FromArgb(35, 255, 255, 255);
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
        Notice.ActionButton = null;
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
                var dialog = new ContentDialog { Title = L.Text("Close workspace", "关闭工作空间"), Content = L.Text("All SSH connections will close. Remote programs may end unless they are running in tmux.", "所有 SSH 连接将断开。未启用 tmux 的远端程序可能随连接结束。"), PrimaryButtonText = L.Text("Disconnect and exit", "断开并退出"), CloseButtonText = L.Text("Cancel", "取消"), DefaultButton = ContentDialogButton.Close };
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) { _exitRequested = false; return; }
            }
            _closing = true;
            _windowLifetime.Cancel();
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
        catch (Exception ex)
        {
            _closing = false; _exitRequested = false; _allowClose = false;
            _windowLifetime.Dispose();
            _windowLifetime = new();
            ShowError(L.Text($"Could not close connections: {ex.Message}", $"关闭连接失败：{ex.Message}"));
        }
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
        private Brush _statusFillBrush = new SolidColorBrush(Color.FromArgb(28, 138, 150, 166));
        private Brush _hostAccentBrush = new SolidColorBrush(Color.FromArgb(255, 56, 189, 248));
        private Brush _hostAccentFillBrush = new SolidColorBrush(Color.FromArgb(32, 56, 189, 248));
        private Brush _hostAccentBorderBrush = new SolidColorBrush(Color.FromArgb(80, 56, 189, 248));
        private Brush _authTagBrush = new SolidColorBrush(Color.FromArgb(255, 125, 211, 252));
        private Brush _authTagFillBrush = new SolidColorBrush(Color.FromArgb(32, 56, 189, 248));
        private Brush _cardBorderBrush = new SolidColorBrush(Color.FromArgb(30, 226, 232, 240));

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
        public Brush AuthTagForegroundBrush => _authTagBrush;
        public Brush AuthTagFillBrush => _authTagFillBrush;
        public string TmuxTag => $"tmux · {Profile.TmuxSession}";
        public Visibility TmuxTagVisibility => Profile.UseTmux ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SavedSecretVisibility => Profile.HasSavedCredential || Profile.HasVaultPrivateKey ? Visibility.Visible : Visibility.Collapsed;

        public Brush HostAccentBrush => _hostAccentBrush;
        public Brush HostAccentFillBrush => _hostAccentFillBrush;
        public Brush HostAccentBorderBrush => _hostAccentBorderBrush;
        public Brush CardBorderBrush => _cardBorderBrush;
        public Visibility StatusBadgeVisibility => _sessionCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Brush StatusBadgeBrush => _statusBrush;
        public Brush StatusPillFillBrush => _statusFillBrush;
        public Visibility SessionCountVisibility => _sessionCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        public string SessionCountText => $"×{_sessionCount}";
        public Visibility ConnectActionVisibility => _sessionCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActiveActionsVisibility => _activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility StoppedActionsVisibility => _sessionCount > 0 && _activeCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        public string StatusLabel => SessionStateLabel(_state);
        public string PrimaryCardActionText => _sessionCount > 0 ? L.Text("Open terminal", "打开终端") : L.Text("Connect", "连接");

        public string QuickConnectActionName => $"{PrimaryCardActionText} · {Name}";

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void UpdateSession(int sessionCount, int activeCount, SessionState state, Brush statusBrush,
            Brush? statusFillBrush = null, Brush? hostAccentBrush = null, Brush? hostAccentFillBrush = null,
            Brush? hostAccentBorderBrush = null, Brush? authTagBrush = null, Brush? authTagFillBrush = null,
            Brush? cardBorderBrush = null)
        {
            _sessionCount = sessionCount;
            _activeCount = activeCount;
            _state = state;
            _statusBrush = statusBrush;
            if (statusFillBrush is not null) _statusFillBrush = statusFillBrush;
            if (hostAccentBrush is not null) _hostAccentBrush = hostAccentBrush;
            if (hostAccentFillBrush is not null) _hostAccentFillBrush = hostAccentFillBrush;
            if (hostAccentBorderBrush is not null) _hostAccentBorderBrush = hostAccentBorderBrush;
            if (authTagBrush is not null) _authTagBrush = authTagBrush;
            if (authTagFillBrush is not null) _authTagFillBrush = authTagFillBrush;
            if (cardBorderBrush is not null) _cardBorderBrush = cardBorderBrush;
            Notify(nameof(StatusBadgeVisibility));
            Notify(nameof(StatusBadgeBrush));
            Notify(nameof(StatusPillFillBrush));
            Notify(nameof(HostAccentBrush));
            Notify(nameof(HostAccentFillBrush));
            Notify(nameof(HostAccentBorderBrush));
            Notify(nameof(CardBorderBrush));
            Notify(nameof(AuthTag));
            Notify(nameof(AuthTagForegroundBrush));
            Notify(nameof(AuthTagFillBrush));
            Notify(nameof(TmuxTag));
            Notify(nameof(TmuxTagVisibility));
            Notify(nameof(SavedSecretVisibility));
            Notify(nameof(SessionCountVisibility));
            Notify(nameof(SessionCountText));
            Notify(nameof(ConnectActionVisibility));
            Notify(nameof(ActiveActionsVisibility));
            Notify(nameof(StoppedActionsVisibility));
            Notify(nameof(StatusLabel));
            Notify(nameof(PrimaryCardActionText));
            Notify(nameof(QuickConnectActionName));
        }

        private void Notify([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
