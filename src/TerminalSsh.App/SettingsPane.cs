using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using TerminalSsh.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.ViewManagement;

namespace TerminalSsh.App;

/// <summary>A settings surface on the window's Mica backdrop. The owner keeps session controls mounted behind it.</summary>
internal sealed class SettingsPane : UserControl
{
    private readonly AppStorage _storage;
    private readonly ConfigVault _vault;
    private readonly CredentialStore _credentialStore;
    private readonly Func<Task>? _onVaultChanged;
    private readonly Func<AppPreferences, Task> _save;
    private readonly Func<ContentDialog, Task<ContentDialogResult>> _showDialog;
    private readonly ColumnDefinition _navColumn = new() { Width = new GridLength(228) };
    private readonly ListView _navList;
    private readonly Grid _scrollHost = new() { Padding = new Thickness(28, 22, 28, 28), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _section = new() { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TranslateTransform _sectionTransform = new();
    private readonly UISettings _uiSettings = new();
    private Storyboard? _sectionStoryboard;
    private readonly InfoBar _notice = new() { IsClosable = true, Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, ListViewItem> _sections = [];
    private readonly Dictionary<string, string> _sectionLabels = [];
    private readonly TextBlock _saveStatus = new() { FontSize = 11, Opacity = .65 };
    private readonly DispatcherTimer _saveStatusTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private AppPreferences _preferences;
    private bool _saving;
    private int _pendingChoiceSaves;
    private readonly Dictionary<string, int> _choiceVersions = [];
#if DEBUG
    private Func<string, int, Task>? _beforeChoiceCommit;
#endif
    private string _active = "general";
    private static string T(string english, string chinese) => Localization.Text(english, chinese);

    public SettingsPane(AppPreferences preferences, AppStorage storage, ConfigVault vault, CredentialStore credentialStore,
        Func<AppPreferences, Task> save, Action back, Func<ContentDialog, Task<ContentDialogResult>> showDialog,
        Func<Task>? onVaultChanged = null)
    {
        _preferences = preferences;
        _storage = storage;
        _vault = vault;
        _credentialStore = credentialStore;
        _onVaultChanged = onVaultChanged;
        _save = save;
        ApplySettingsControlResources(this);
        _showDialog = dialog =>
        {
            // ContentDialog is hosted in a popup, outside the settings visual tree.
            ApplySettingsControlResources(dialog);
            return showDialog(dialog);
        };
        Language = Localization.CurrentLanguage;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        var root = new Grid();
        root.ColumnDefinitions.Add(_navColumn);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Let the window's Mica show through the navigation column.
        var sidebar = new Grid { Padding = new Thickness(2, 4, 10, 2), RowSpacing = 8 };
        sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new TextBlock
        {
            Text = T("Settings", "设置"),
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(12, 8, 8, 6)
        };
        sidebar.Children.Add(heading);

        _navList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false
        };
        _navList.Resources["ListViewItemCornerRadius"] = new CornerRadius(6);
        Grid.SetRow(_navList, 1);
        sidebar.Children.Add(_navList);

        var footer = new StackPanel { Spacing = 4, Margin = new Thickness(12, 8, 8, 6) };
        var footerDivider = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Height='1' Background='{ThemeResource WorkspaceDividerBrush}' Margin='0,0,0,8'/>");
        footer.Children.Add(footerDivider);
        footer.Children.Add(new TextBlock { Text = "MicaShell", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        footer.Children.Add(Description(T($"Profile · {_storage.ProfileName}", $"配置 · {_storage.ProfileName}")));
        footer.Children.Add(_saveStatus);
        Grid.SetRow(footer, 2);
        sidebar.Children.Add(footer);
        root.Children.Add(sidebar);

        // Keep the page on the window's Mica surface; one divider separates navigation.
        var surface = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' BorderBrush='{ThemeResource WorkspaceDividerBrush}' BorderThickness='1,0,0,0'/>");
        var pages = new Grid();
        pages.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pages.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _notice.Margin = new Thickness(24, 14, 24, 0);
        _notice.Closed += (_, _) => _notice.Visibility = Visibility.Collapsed;
        pages.Children.Add(_notice);

        _section.RenderTransform = _sectionTransform;
        _scrollHost.Children.Add(_section);
        _scroll = new ScrollViewer
        {
            Content = _scrollHost,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        _scroll.SizeChanged += (_, _) => UpdateContentWidth();
        Grid.SetRow(_scroll, 1);
        pages.Children.Add(_scroll);
        surface.Child = pages;
        Grid.SetColumn(surface, 1);
        root.Children.Add(surface);

        _saveStatusTimer.Tick += (_, _) => { _saveStatusTimer.Stop(); _saveStatus.Text = ""; };
        Unloaded += (_, _) => { _saveStatusTimer.Stop(); _saveStatus.Text = ""; _sectionStoryboard?.Stop(); };
        SizeChanged += (_, _) =>
        {
            _navColumn.Width = new GridLength(ActualWidth > 0 && ActualWidth < 940 ? 196 : 228);
            UpdateContentWidth();
        };

        AddNavigation("general", T("General", "常规"));
        AddNavigation("appearance", T("Appearance", "外观"));
        AddNavigation("terminal", T("Terminal", "终端"));
        AddNavigation("connections", T("Connection defaults", "连接默认值"));
        AddNavigation("storage", T("Storage & data", "存储与数据"));
        AddNavigation("about", T("About", "关于"));

        _navList.SelectionChanged += (_, _) =>
        {
            if (_navList.SelectedItem is ListViewItem { Tag: string key } && key != _active)
            {
                _active = key;
                Render(animate: true);
                _scroll.ChangeView(0, 0, null, disableAnimation: true);
            }
        };

        Content = root;
        _navList.SelectedItem = _sections[_active];
        Render(animate: false);
    }

    private static void ApplySettingsControlResources(FrameworkElement scope) =>
        scope.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("ms-appx:///Themes/SettingsControlResources.xaml")
        });

    public void Update(AppPreferences preferences)
    {
        _preferences = preferences;
        if (!_saving) Render(animate: false);
    }

    public void SelectSection(string key)
    {
        if (!_sections.TryGetValue(key, out var item)) return;
        _active = key;
        _navList.SelectedItem = item;
        Render(animate: false);
        _scroll.ChangeView(0, 0, null, disableAnimation: true);
    }

    private void UpdateContentWidth()
    {
        var viewport = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : _scroll.ActualWidth;
        if (viewport <= 0) return;
        var padX = viewport < 620 ? 18 : 28;
        var padTop = viewport < 620 ? 16 : 22;
        _scrollHost.Padding = new Thickness(padX, padTop, padX, 28);
        var available = Math.Max(220, viewport - padX * 2);
        _section.Width = Math.Min(available, 960);
    }

    private void AddNavigation(string key, string label)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(SettingsIcon.Create(key, 18));
        content.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new ListViewItem
        {
            Content = content,
            Tag = key,
            MinHeight = 40,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 2, 0, 2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(item, label);
        ToolTipService.SetToolTip(item, label);
        _sections.Add(key, item);
        _sectionLabels.Add(key, label);
        _navList.Items.Add(item);
    }

    private void Render(bool animate = false)
    {
        _section.Children.Clear();
        _section.Children.Add(new TextBlock
        {
            Text = _sectionLabels[_active],
            FontSize = 24,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        switch (_active)
        {
            case "general": General(); break;
            case "appearance": Appearance(); break;
            case "terminal": Terminal(); break;
            case "connections": Connections(); break;
            case "storage": Storage(); break;
            case "about": About(); break;
        }
        UpdateContentWidth();
        if (animate && _uiSettings.AnimationsEnabled) PlaySectionTransition();
    }

    private void PlaySectionTransition()
    {
        _sectionStoryboard?.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation { From = 0.72, To = 1.0, Duration = TimeSpan.FromMilliseconds(140), EasingFunction = ease };
        var slide = new DoubleAnimation { From = 8.0, To = 0.0, Duration = TimeSpan.FromMilliseconds(150), EasingFunction = ease };
        Storyboard.SetTarget(fade, _section);
        Storyboard.SetTargetProperty(fade, "Opacity");
        Storyboard.SetTarget(slide, _sectionTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        _sectionStoryboard = storyboard;
        storyboard.Begin();
    }

    private void General()
    {
        AddGroup(T("Language", "语言"));
        AddChoice(T("Language", "语言"), T("Applied next time MicaShell starts. Active sessions keep running.", "下次启动 MicaShell 时生效，当前会话会继续运行。"),
            ["English", "简体中文"], _preferences.Language == "zh-CN" ? 1 : 0,
            index => _preferences with { Language = index == 1 ? "zh-CN" : "en-US" }, language: true);
        if (_preferences.Language != Localization.CurrentLanguage)
            _section.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Message = T("Restart MicaShell to use the selected language.", "重启 MicaShell 后使用所选语言。") });
        AddGroup(T("Window behavior", "窗口行为"));
        AddToggle(T("Close to system tray", "关闭时收起到系统托盘"), T("Clicking the close button (×) hides MicaShell to the system tray and keeps SSH sessions running. Minimize (-) stays on the taskbar; use Exit in the tray menu to quit.", "点击右上角关闭按钮 (×) 时隐藏到系统托盘并保持 SSH 会话运行；最小化按钮 (-) 正常收起到任务栏。通过托盘菜单中的“退出”结束应用。"), _preferences.KeepInTray,
            value => _preferences with { UseSystemTray = value });
        AddToggle(T("Confirm before exiting", "退出前确认"), T("Ask before closing active connections when exiting the application.", "退出应用且存在活动连接时询问确认。"), _preferences.ConfirmOnExit,
            value => _preferences with { ConfirmOnExit = value });
    }

    private void Appearance()
    {
        AddChoice(T("App theme", "应用主题"), T("Changes apply immediately to the workspace and open terminals.", "立即应用于工作区和已打开的终端。"),
            [T("Dark", "深色"), T("Light", "浅色"), T("Use system setting", "跟随系统")], _preferences.Theme switch { "light" => 1, "system" => 2, _ => 0 },
            index => _preferences with { Theme = index switch { 1 => "light", 2 => "system", _ => "dark" } });
        AddChoice(T("Interface font", "界面字体"),
            T("Applies immediately to the app interface. System Default uses Windows UI fonts for the current app language; Noto Sans SC falls back to those fonts when unavailable. SSH terminal text keeps its monospace font.",
                "立即应用于应用界面。系统默认按当前应用语言使用 Windows 界面字体；未安装 Noto Sans SC 时回退到系统字体。SSH 终端保持等宽字体。"),
            [T("System Default", "系统默认"), "Noto Sans SC"],
            _preferences.GuiFontFamily == "noto-sans-sc" ? 1 : 0,
            index => _preferences with { GuiFontFamily = index == 1 ? "noto-sans-sc" : "system" });
    }

    private void Terminal()
    {
        AddGroup(T("Text and cursor", "文字与光标"));
        AddNumber(T("Font size", "字号"), T("Pixels. Default: 14. Applies to open terminals.", "像素。默认值为 14，应用于已打开的终端。"), _preferences.FontSize, 10, 26, 1,
            value => _preferences with { FontSize = value });
        AddToggle(T("Blinking cursor", "光标闪烁"), T("Animate the terminal cursor. Windows reduced-motion preferences are respected.", "让终端光标闪烁，并遵循 Windows 减少动态效果的设置。"), _preferences.CursorBlink,
            value => _preferences with { CursorBlink = value });
        AddGroup(T("History and selection", "历史与选择"));
        AddNumber(T("Scrollback lines", "回滚行数"), T("History kept by each terminal. Reducing this limit removes older lines.", "每个终端保留的历史行数。减少此限制会移除较早的内容。"), _preferences.ScrollbackLines, 1000, 100000, 1000,
            value => _preferences with { ScrollbackLines = value });
        AddToggle(T("Copy on selection", "选中即复制"), T("Copy selected terminal text to the clipboard automatically.", "自动将选中的终端文字复制到剪贴板。"), _preferences.CopyOnSelect,
            value => _preferences with { CopyOnSelect = value });
    }

    private void Connections()
    {
        _section.Children.Add(Description(T("Used when creating a new connection. Existing saved hosts retain their own settings.", "用于新建连接，已保存的主机会保留各自的设置。")));
        AddNumber(T("SSH keepalive interval", "SSH 保活间隔"), T("Seconds between keepalive messages. Default: 20 seconds.", "保活消息的间隔秒数，默认为 20 秒。"), _preferences.DefaultKeepAliveSeconds, 5, 300, 5,
            value => _preferences with { DefaultKeepAliveSeconds = value });
        AddToggle(T("Reconnect automatically", "自动重连"), T("Retry interrupted connections with increasing delays.", "连接中断后按逐渐增加的间隔重试。"), _preferences.DefaultAutoReconnect,
            value => _preferences with { DefaultAutoReconnect = value });
        AddNumber(T("Maximum reconnect attempts", "最大重试次数"), T("0 disables automatic retries. Default: 5 attempts.", "0 表示不自动重试，默认为 5 次。"), _preferences.DefaultReconnectAttempts, 0, 20, 1,
            value => _preferences with { DefaultReconnectAttempts = value });
        _section.Children.Add(Card(T("Keep remote work running", "保持远端任务运行"), T("Reconnecting creates a new SSH connection. Enable tmux in an individual host profile to restore the remote session; tmux must be installed on that host.", "重连会创建新的 SSH 连接。可以在单个主机配置中启用 tmux 来恢复远端会话，远端主机需先安装 tmux。")));
    }

    private void Storage()
    {
        _section.Children.Add(Description(T($"Profile: {_storage.ProfileName}", $"配置：{_storage.ProfileName}")));
        AddEncryptionCard();
        AddFolder(T("Configuration", "配置"), T("Encrypted host profiles (hosts, usernames, SSH key paths), known hosts, optional saved credentials/keys (AES-256-GCM), and UI preferences.", "使用 AES-256-GCM 加密保存的主机配置（地址、用户名、私钥路径）、已知主机、可选加密保存的密码/私钥以及界面偏好。"), _storage.ConfigDirectory);
        AddFolder(T("Browser cache", "浏览器缓存"), T("WebView2 browser data is stored separately from your configuration.", "WebView2 浏览器数据与配置分开存储。"), _storage.CacheDirectory);
        AddFolder(T("Logs", "日志"), T("Optional application diagnostics for troubleshooting. Terminal session output and secrets are never recorded.", "可选的应用诊断日志，用于排查问题，绝不记录终端输出与密码/私钥。"), _storage.LogsDirectory, diagnosticLogging: true);
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(Description(T($"Root: {_storage.RootDirectory}\nMode: {_storage.Mode}\nDevelopment: {(_storage.IsDevelopment ? "Yes" : "No")}", $"根目录：{_storage.RootDirectory}\n模式：{_storage.Mode}\n开发模式：{(_storage.IsDevelopment ? "是" : "否")}")));
        details.Children.Add(Description(T("Use --profile to select a separate workspace profile, --data-dir to set a data root, or portable.flag beside the executable to use portable storage. These choices apply when the app starts.", "使用 --profile 选择独立工作区配置，使用 --data-dir 指定数据根目录，或在程序旁放置 portable.flag 启用便携存储。这些选项在启动应用时生效。")));
        _section.Children.Add(new Expander { Header = T("Storage details", "存储详情"), Content = details, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        var reset = new Button { Content = T("Reset application preferences", "重置应用偏好") };
        AutomationProperties.SetName(reset, T("Reset application preferences", "重置应用偏好"));
        reset.Click += async (_, _) =>
        {
            if (_saving) return;
            try
            {
                var result = await _showDialog(new ContentDialog
                {
                    Title = T("Reset application preferences?", "重置应用偏好？"),
                    Content = T("Restore default app and terminal settings. Saved connections, encrypted credentials, trusted host keys, files and current sessions are preserved. Language changes apply after restart.", "恢复应用和终端默认设置。保留已保存的连接、加密凭据、信任的主机密钥、文件和当前会话。语言更改在重启后生效。"),
                    PrimaryButtonText = T("Reset preferences", "重置偏好"), CloseButtonText = T("Cancel", "取消"), DefaultButton = ContentDialogButton.Close
                });
                if (result == ContentDialogResult.Primary)
                    await SaveAsync(_ => new AppPreferences { WindowWidth = _preferences.WindowWidth, WindowHeight = _preferences.WindowHeight }, true, true);
            }
            catch (Exception ex) { ShowOperationError(ex); }
        };
        _section.Children.Add(Card(T("Restore defaults", "恢复默认值"), T("Reset only application preferences; saved host profiles and encrypted credentials are preserved.", "仅重置应用偏好，保留已保存的主机配置和加密凭据。"), reset));
    }

    private void AddEncryptionCard()
    {
        var isMaster = _vault.ProtectionMode == VaultProtectionMode.Passphrase;
        var panel = new StackPanel { Spacing = 10 };

        var badge = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SubtleFillColorSecondaryBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='12' Padding='10,3' HorizontalAlignment='Left'/>");
        var badgeText = new TextBlock
        {
            Text = isMaster
                ? T("Master password · PBKDF2-SHA256 (600,000) + AES-256-GCM", "主密码保护 · PBKDF2-SHA256 (60万次) + AES-256-GCM")
                : T("Windows account (DPAPI) · AES-256-GCM", "Windows 账户保护 (DPAPI) · AES-256-GCM"),
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        badge.Child = badgeText;
        panel.Children.Add(badge);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (!isMaster)
        {
            var enable = new Button { Content = T("Set master password", "设置主密码"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            enable.Click += async (_, _) => await PromptSetMasterPasswordAsync(changing: false);
            actions.Children.Add(enable);
        }
        else
        {
            var change = new Button { Content = T("Change master password", "修改主密码") };
            change.Click += async (_, _) => await PromptSetMasterPasswordAsync(changing: true);
            var remove = new Button { Content = T("Remove master password", "取消主密码") };
            remove.Click += async (_, _) => await PromptRemoveMasterPasswordAsync();
            actions.Children.Add(change);
            actions.Children.Add(remove);
        }

        var clearSecrets = new Button { Content = T("Clear saved passwords & keys", "清除已保存密码与私钥") };
        clearSecrets.Click += async (_, _) => await PromptClearSecretsAsync();
        actions.Children.Add(clearSecrets);
        panel.Children.Add(actions);

        var detail = isMaster
            ? T("All connection profiles (hosts, usernames, key paths), known hosts, and saved passwords or imported SSH keys are encrypted with your master password. Other local apps running under your Windows account cannot read them without unlocking.",
                "所有主机配置（地址、用户名、私钥路径）、已知主机以及保存的密码/私钥均使用主密码加密。即使运行在您同一 Windows 账户下的其他程序也无法解密读取。")
            : T("Connection profiles (hosts, usernames, key paths), known hosts, and saved passwords or imported SSH keys are encrypted on disk with AES-256-GCM bound to your Windows login. Set a master password to also block other apps running under your Windows account.",
                "所有主机配置（地址、用户名、私钥路径）、已知主机及已保存密码/私钥均使用 AES-256-GCM 绑定当前 Windows 账户加密落盘。设置主密码后可进一步阻止同一 Windows 账户下的其他程序读取。");

        _section.Children.Add(Card(T("Configuration encryption", "配置加密与安全"), detail, panel));
    }

    private async Task PromptSetMasterPasswordAsync(bool changing)
    {
        var currentBox = new PasswordBox { Header = T("Current master password", "当前主密码"), MinWidth = 320 };
        var newBox = new PasswordBox { Header = T("New master password (at least 6 characters)", "新主密码（至少 6 位）"), MinWidth = 320 };
        var confirmBox = new PasswordBox { Header = T("Confirm master password", "确认主密码"), MinWidth = 320 };
        var content = new StackPanel { Spacing = 12 };
        if (changing) content.Children.Add(currentBox);
        content.Children.Add(newBox);
        content.Children.Add(confirmBox);
        content.Children.Add(Description(T(
            "A new 256-bit encryption key will be generated and all config files will be re-encrypted. If you forget this password, encrypted config files cannot be recovered.",
            "将生成全新 256 位密钥并重新加密全部配置文件。主密码无法找回，遗忘后只能重置配置文件。")));

        var dialog = new ContentDialog
        {
            Title = changing ? T("Change master password", "修改主密码") : T("Set master password", "设置主密码"),
            Content = content,
            PrimaryButtonText = T("Encrypt config", "启用加密"),
            CloseButtonText = T("Cancel", "取消"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await _showDialog(dialog) != ContentDialogResult.Primary) return;
        try
        {
            if (newBox.Password.Length < 6)
                throw new ArgumentException(T("Master password must be at least 6 characters.", "主密码长度至少为 6 个字符。"));
            if (newBox.Password != confirmBox.Password)
                throw new ArgumentException(T("The two passwords do not match.", "两次输入的主密码不一致。"));
            try { await _vault.SetMasterPasswordAsync(newBox.Password, changing ? currentBox.Password : null); }
            finally { if (_onVaultChanged is not null) await _onVaultChanged(); }
            _notice.Title = T("Configuration encryption updated", "配置加密已更新");
            _notice.Message = T("All sensitive config files were re-encrypted with your master password.", "所有敏感配置文件已使用新密钥与主密码重新加密。");
            _notice.Severity = InfoBarSeverity.Success;
            _notice.Visibility = Visibility.Visible;
            _notice.IsOpen = true;
            Render(animate: false);
        }
        catch (Exception ex) { ShowOperationError(ex); }
        finally { currentBox.Password = ""; newBox.Password = ""; confirmBox.Password = ""; }
    }

    private async Task PromptRemoveMasterPasswordAsync()
    {
        var currentBox = new PasswordBox { Header = T("Current master password", "当前主密码"), MinWidth = 320 };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(currentBox);
        content.Children.Add(Description(T(
            "Config files will remain encrypted on disk using Windows account protection (DPAPI + AES-256-GCM), without prompting on launch.",
            "取消主密码后，配置文件仍会以 Windows 账户保护（DPAPI + AES-256-GCM）加密存储，但启动时不再要求输入主密码。")));
        var dialog = new ContentDialog
        {
            Title = T("Remove master password", "取消主密码"),
            Content = content,
            PrimaryButtonText = T("Switch to Windows DPAPI", "切换回 Windows 账户保护"),
            CloseButtonText = T("Cancel", "取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await _showDialog(dialog) != ContentDialogResult.Primary) return;
        try
        {
            try { await _vault.RemoveMasterPasswordAsync(currentBox.Password); }
            finally { if (_onVaultChanged is not null) await _onVaultChanged(); }
            _notice.Title = T("Master password removed", "已取消主密码");
            _notice.Message = T("Config files were re-encrypted with Windows account (DPAPI) protection.", "配置文件已重新加密并切换为 Windows 账户（DPAPI）保护。");
            _notice.Severity = InfoBarSeverity.Informational;
            _notice.Visibility = Visibility.Visible;
            _notice.IsOpen = true;
            Render(animate: false);
        }
        catch (Exception ex) { ShowOperationError(ex); }
        finally { currentBox.Password = ""; }
    }

    private async Task PromptClearSecretsAsync()
    {
        try
        {
            var count = await _credentialStore.CountAsync();
            if (count == 0)
            {
                _notice.Title = T("No saved secrets", "没有已保存的密码或私钥");
                _notice.Message = T("No passwords, passphrases or imported private keys are currently saved in the vault.", "本地加密保险库中当前没有保存任何密码、口令或私钥内容。");
                _notice.Severity = InfoBarSeverity.Informational;
                _notice.Visibility = Visibility.Visible;
                _notice.IsOpen = true;
                return;
            }
            var dialog = new ContentDialog
            {
                Title = T("Clear all saved secrets?", "清除所有已保存密码与私钥？"),
                Content = T($"Delete saved passwords, passphrases and imported SSH keys for {count} host(s)? Host profiles remain saved and open terminals keep running.",
                    $"删除 {count} 台主机已保存的密码、口令及导入的私钥内容？主机列表将保留，已打开的终端会继续运行。"),
                PrimaryButtonText = T("Clear secrets", "确认清除"),
                CloseButtonText = T("Cancel", "取消"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await _showDialog(dialog) != ContentDialogResult.Primary) return;
            try { await new ProfileRepository(_storage.ConfigDirectory, _vault).ClearSavedCredentialsAsync(); }
            finally
            {
                // A published commit may need forward recovery even when the
                // initial replace failed. Reload the workspace on either result.
                if (_onVaultChanged is not null) await _onVaultChanged();
            }
            _notice.Title = T("Saved secrets cleared", "已清除保存的凭据");
            _notice.Message = T("All saved passwords, passphrases and imported keys were removed from the encrypted vault.", "所有保存的密码、口令和导入的私钥已从加密保险库中删除。");
            _notice.Severity = InfoBarSeverity.Success;
            _notice.Visibility = Visibility.Visible;
            _notice.IsOpen = true;
            Render(animate: false);
        }
        catch (Exception ex) { ShowOperationError(ex); }
    }

    private void About()
    {
        var identity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 0, 0, 4) };
        identity.Children.Add(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/logo.png")), Width = 56, Height = 56 });
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        var description = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        description.Children.Add(new TextBlock { Text = "MicaShell", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        description.Children.Add(Description(T($"Version {version}", $"版本 {version}")));
        identity.Children.Add(description);
        _section.Children.Add(identity);
        _section.Children.Add(Description(T("A native Windows 11 encrypted SSH workspace with tabbed terminals, SFTP and Linux system monitoring.", "原生 Windows 11 加密 SSH 工作区，提供多标签终端、SFTP 文件和 Linux 实时监控。")));
        _section.Children.Add(Card(T("Built with", "使用的组件"), "WinUI 3 · Windows App SDK\nSSH.NET · WebView2 · xterm.js"));
        _section.Children.Add(Card(T("Runtime", "运行环境"), $".NET {Environment.Version}\n{System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}"));
        var notices = new Button { Content = T("Open third-party notices", "打开第三方许可说明") };
        notices.Click += async (_, _) => await OpenFolderAsync(Path.Combine(AppContext.BaseDirectory, "Terminal"));
        _section.Children.Add(Card(T("Open-source components", "开源组件"), T("Bundled component licenses and version details are included with the application in the Terminal folder.", "随应用提供的组件许可与版本信息位于 Terminal 文件夹。"), notices));
        _section.Children.Add(Description(T("MicaShell is independent of Microsoft Windows Terminal and FinalShell.", "MicaShell 独立于 Microsoft Windows Terminal 和 FinalShell。")));
    }

    private void AddChoice(string title, string detail, string[] choices, int selected, Func<int, AppPreferences> update, bool language = false)
    {
        var control = new ComboBox { HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 156, MaxWidth = 220 };
        foreach (var choice in choices) control.Items.Add(choice);
        control.SelectedIndex = selected;
        AutomationProperties.SetName(control, title);
        int? pendingIndex = null;
        var pendingVersion = 0;
        var commitQueued = false;
        var detached = false;
        void QueueChoiceSave()
        {
            if (commitQueued || pendingIndex is null || control.IsDropDownOpen && !detached) return;
            commitQueued = true;
            // Native selection must finish and close its popup before SaveAsync
            // disables the settings surface. Multiple pending changes use the last index.
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    while (_saving) await Task.Delay(25);
                    if (control.IsDropDownOpen && !detached || pendingIndex is not { } index) return;
                    var version = pendingVersion;
#if DEBUG
                    if (_beforeChoiceCommit is not null) await _beforeChoiceCommit(title, index);
#endif
                    while (_saving) await Task.Delay(25);
                    pendingIndex = null;
                    _pendingChoiceSaves--;
                    if (_choiceVersions.GetValueOrDefault(title) != version) return;
                    await SaveAsync(_ => update(index), language);
                }
                finally
                {
                    commitQueued = false;
                    QueueChoiceSave();
                }
            }))
            {
                commitQueued = false;
                pendingIndex = null;
                _pendingChoiceSaves--;
            }
        }
        control.SelectionChanged += (_, _) =>
        {
            var index = control.SelectedIndex;
            if (index < 0 || _saving) return;
            if (pendingIndex is null) _pendingChoiceSaves++;
            pendingIndex = index;
            pendingVersion = _choiceVersions[title] = _choiceVersions.GetValueOrDefault(title) + 1;
            QueueChoiceSave();
        };
        control.DropDownClosed += (_, _) => QueueChoiceSave();
        control.Loaded += (_, _) => detached = false;
        control.Unloaded += (_, _) => { detached = true; QueueChoiceSave(); };
        _section.Children.Add(Card(title, detail, control));
    }

    private void AddToggle(string title, string detail, bool value, Func<bool, AppPreferences> update)
    {
        var control = new ToggleSwitch { IsOn = value, OnContent = T("On", "开启"), OffContent = T("Off", "关闭"), HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 0 };
        AutomationProperties.SetName(control, title);
        control.Toggled += async (_, _) => { if (!_saving) await SaveAsync(_ => update(control.IsOn)); };
        _section.Children.Add(Card(title, detail, control));
    }

    private void AddNumber(string title, string detail, int value, int minimum, int maximum, int increment, Func<int, AppPreferences> update)
    {
        var control = new NumberBox { Value = value, Minimum = minimum, Maximum = maximum, SmallChange = increment, LargeChange = increment * 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 148, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetName(control, title);
        control.ValueChanged += async (_, args) =>
        {
            if (!_saving && double.IsFinite(args.NewValue))
                await SaveAsync(_ => update((int)Math.Clamp(Math.Round(args.NewValue), minimum, maximum)));
        };
        _section.Children.Add(Card(title, detail, control));
    }

    private async Task SaveAsync(Func<AppPreferences, AppPreferences> change, bool language = false, bool rebuild = false)
    {
        if (_saving) return;
        _saving = true;
        _navList.IsEnabled = false;
        _scroll.IsEnabled = false;
        _saveStatusTimer.Stop();
        _saveStatus.Text = T("Saving…", "正在保存…");
        try
        {
            var next = change(_preferences);
            await _save(next);
            _preferences = next;
            _notice.Severity = InfoBarSeverity.Informational;
            _notice.IsOpen = false;
            _notice.Visibility = Visibility.Collapsed;
            _saveStatus.Text = T("Saved", "已保存");
            _saveStatusTimer.Start();
            if (rebuild || language) Render(animate: false);
        }
        catch (Exception ex)
        {
            _notice.Title = T("Could not save settings", "无法保存设置");
            _notice.Message = ex.Message;
            _notice.Severity = InfoBarSeverity.Error;
            _notice.Visibility = Visibility.Visible;
            _notice.IsOpen = true;
            _saveStatus.Text = T("Not saved", "未保存");
            Render(animate: false);
        }
        finally { _saving = false; _navList.IsEnabled = true; _scroll.IsEnabled = true; }
    }

    private void AddFolder(string title, string detail, string path, bool diagnosticLogging = false)
    {
        var panel = new StackPanel { Spacing = 10 };
        if (diagnosticLogging)
        {
            var toggleRow = new Grid { ColumnSpacing = 12 };
            toggleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            toggleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            toggleRow.Children.Add(new TextBlock { Text = T("Write diagnostic logs", "记录诊断日志"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var logging = new ToggleSwitch { IsOn = _preferences.EnableDiagnosticLogging, OnContent = T("On", "开启"), OffContent = T("Off", "关闭"), MinWidth = 0 };
            AutomationProperties.SetName(logging, T("Write diagnostic logs", "记录诊断日志"));
            logging.Toggled += async (_, _) => { if (!_saving) await SaveAsync(value => value with { EnableDiagnosticLogging = logging.IsOn }); };
            Grid.SetColumn(logging, 1); toggleRow.Children.Add(logging);
            panel.Children.Add(toggleRow);
        }
        var pathBox = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SubtleFillColorSecondaryBrush}' CornerRadius='6' Padding='10,7'/>");
        pathBox.Child = new TextBlock { Text = path, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontFamily = new FontFamily("Consolas") };
        panel.Children.Add(pathBox);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var open = new Button { Content = T("Open folder", "打开文件夹") };
        AutomationProperties.SetName(open, T($"Open {title} folder", $"打开{title}文件夹"));
        open.Click += async (_, _) => await OpenFolderAsync(path);
        var copy = new Button { Content = T("Copy path", "复制路径") };
        AutomationProperties.SetName(copy, T($"Copy {title} path", $"复制{title}路径"));
        copy.Click += (_, _) =>
        {
            try { var data = new DataPackage(); data.SetText(path); Clipboard.SetContent(data); }
            catch (Exception ex) { ShowOperationError(ex); }
        };
        buttons.Children.Add(open); buttons.Children.Add(copy); panel.Children.Add(buttons);
        _section.Children.Add(Card(title, detail, panel));
    }

    private async Task OpenFolderAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            if (!await Launcher.LaunchFolderPathAsync(path))
                throw new IOException(T("Windows could not open this folder.", "Windows 无法打开此文件夹。"));
        }
        catch (Exception ex) { ShowOperationError(ex); }
    }

    private void ShowOperationError(Exception ex)
    {
        _notice.Title = T("Action failed", "操作失败");
        _notice.Message = ex.Message;
        _notice.Severity = InfoBarSeverity.Error;
        _notice.Visibility = Visibility.Visible;
        _notice.IsOpen = true;
    }

    private static TextBlock Description(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .7 };
    private void AddGroup(string title) => _section.Children.Add(new TextBlock
    {
        Text = title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, _section.Children.Count > 1 ? 14 : 0, 0, 4)
    });

    private Border Card(string title, string detail, UIElement? control = null)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var icon = SettingsIcon.Create(CardIcon(title), 18);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Opacity = .85;
        grid.Children.Add(icon);
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(detail)) labels.Children.Add(Description(detail));
        Grid.SetColumn(labels, 1); grid.Children.Add(labels);
        var inline = control is ComboBox or ToggleSwitch or NumberBox or Button;
        if (control is FrameworkElement element)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            if (inline)
            {
                Grid.SetColumn(element, 2);
                element.HorizontalAlignment = HorizontalAlignment.Right;
            }
            else
            {
                grid.RowSpacing = 10;
                Grid.SetColumnSpan(labels, 2);
                Grid.SetColumn(element, 1); Grid.SetRow(element, 1); Grid.SetColumnSpan(element, 2);
                element.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            grid.Children.Add(element);
        }
        else Grid.SetColumnSpan(labels, 2);
        var border = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Padding='18,14' MinHeight='68' CornerRadius='8' Background='{ThemeResource SettingsCardBrush}' BorderBrush='{ThemeResource WorkspaceSubtleStrokeBrush}' BorderThickness='1' HorizontalAlignment='Stretch' />");
        border.Child = grid;
        if (inline && control is FrameworkElement inlineControl)
        {
            border.SizeChanged += (_, args) =>
            {
                var stacked = args.NewSize.Width < 540;
                grid.RowSpacing = stacked ? 10 : 0;
                Grid.SetColumn(inlineControl, stacked ? 1 : 2);
                Grid.SetRow(inlineControl, stacked ? 1 : 0);
                Grid.SetColumnSpan(inlineControl, stacked ? 2 : 1);
                Grid.SetColumnSpan(labels, stacked ? 2 : 1);
                inlineControl.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            };
        }
        return border;
    }

    private string CardIcon(string title)
    {
        if (title == T("Language", "语言")) return "language";
        if (title == T("Minimize or close to tray", "最小化或关闭时收起到托盘")) return "tray";
        if (title == T("Confirm before exiting", "退出前确认")) return "confirm";
        if (title == T("Font size", "字号") || title == T("Interface font", "界面字体")) return "font";
        if (title == T("Blinking cursor", "光标闪烁")) return "cursor";
        if (title == T("Copy on selection", "选中即复制")) return "copy";
        if (title == T("Scrollback lines", "回滚行数")) return "history";
        if (title == T("Reconnect automatically", "自动重连")) return "refresh";
        if (title == T("SSH keepalive interval", "SSH 保活间隔")) return "timer";
        if (title == T("Configuration encryption", "配置加密与安全")) return "security";
        if (title == T("Browser cache", "浏览器缓存")) return "cache";
        if (title == T("Logs", "日志")) return "logs";
        if (title == T("Restore defaults", "恢复默认值")) return "reset";
        if (title == T("Runtime", "运行环境")) return "runtime";
        if (title == T("Built with", "使用的组件")) return "components";
        return _active;
    }

#if DEBUG
    internal static async Task VerifySaveAndCredentialErrorsForSmokeAsync(AppStorage storage)
    {
        var directory = Path.Combine(storage.RootDirectory, "settings-regression");
        using var vault = new ConfigVault(directory);
        var store = new PreferencesStore(directory);
        var releaseFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saves = 0;
        var preferences = new AppPreferences { UseSystemTray = false };
        var settings = new SettingsPane(preferences, storage, vault, new CredentialStore(directory, vault),
            async next =>
            {
                if (++saves == 1) await releaseFirstSave.Task;
                await store.SaveAsync(next);
            }, () => { }, _ => throw new InvalidOperationException("Unexpected dialog in settings regression"));
        var toggles = settings._section.Children.OfType<Border>()
            .SelectMany(card => ((Grid)card.Child).Children).OfType<ToggleSwitch>().ToArray();
        if (toggles.Length != 2) throw new InvalidOperationException("Expected both General setting toggles");
        try
        {
            toggles[0].IsOn = true;
            if (!settings._saving || settings._scroll.IsEnabled || settings._navList.IsEnabled)
                throw new InvalidOperationException("Settings remain editable while a save is pending");
        }
        finally { releaseFirstSave.TrySetResult(); }
        await settings.WaitForSaveAsync();
        if (!settings._scroll.IsEnabled || !settings._navList.IsEnabled)
            throw new InvalidOperationException("Settings did not become editable after saving");
        toggles[1].IsOn = false;
        await settings.WaitForSaveAsync();
        var restored = await store.LoadAsync();
        if (saves != 2 || !restored.KeepInTray || restored.ConfirmOnExit)
            throw new InvalidOperationException("Consecutive setting changes did not both persist");

        settings.SelectSection("appearance");
        var oldChoice = settings._section.Children.OfType<Border>()
            .SelectMany(card => ((Grid)card.Child).Children).OfType<ComboBox>().Last();
        oldChoice.SelectedIndex = 1;
        await settings.WaitForSaveAsync();
        var oldCommitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings._beforeChoiceCommit = async (title, index) =>
        {
            if (title == T("Interface font", "界面字体") && index == 0)
            {
                oldCommitEntered.TrySetResult();
                await releaseOldCommit.Task;
            }
            else if (title == T("Interface font", "界面字体") && index == 1)
                replacementCommitted.TrySetResult();
        };
        try
        {
            oldChoice.SelectedIndex = 0;
            await oldCommitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            settings.Render(animate: false);
            var newChoice = settings._section.Children.OfType<Border>()
                .SelectMany(card => ((Grid)card.Child).Children).OfType<ComboBox>().Last();
            newChoice.SelectedIndex = 0;
            newChoice.SelectedIndex = 1;
            await replacementCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while ((settings._preferences.GuiFontFamily != "noto-sans-sc" || settings._saving) && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            if (settings._preferences.GuiFontFamily != "noto-sans-sc")
                throw new InvalidOperationException("The replacement font control did not commit while an old choice was delayed");
        }
        finally { releaseOldCommit.TrySetResult(); }
        await settings.WaitForSaveAsync();
        settings._beforeChoiceCommit = null;
        if (settings._preferences.GuiFontFamily != "noto-sans-sc" || (await store.LoadAsync()).GuiFontFamily != "noto-sans-sc")
            throw new InvalidOperationException("An old settings control overwrote a newer font choice after navigation");

        const string corruptContents = "invalid-synthetic-credential-store";
        var credentialsPath = Path.Combine(directory, "credentials.vault");
        await File.WriteAllTextAsync(credentialsPath, corruptContents);
        await settings.PromptClearSecretsAsync();
        if (!settings._notice.IsOpen || settings._notice.Severity != InfoBarSeverity.Error ||
            await File.ReadAllTextAsync(credentialsPath) != corruptContents)
            throw new InvalidOperationException("A corrupt credential store was not reported and preserved");
        settings._saveStatusTimer.Stop();
    }

    internal async Task SelectSectionForSmokeAsync(string key)
    {
        if (!_sections.TryGetValue(key, out var section)) throw new ArgumentOutOfRangeException(nameof(key));
        _navList.SelectedItem = section;
        await Task.Yield();
        UpdateLayout();
        UpdateContentWidth();
        UpdateLayout();
        _scroll.ChangeView(0, 0, null, disableAnimation: true);
    }

    internal async Task VerifyInputMaterialsForSmokeAsync(Func<string, Task> capture)
    {
        var observations = new Dictionary<string, string>();
        foreach (var (mode, index, theme) in new[] { ("light", 1, ElementTheme.Light), ("dark", 0, ElementTheme.Dark) })
        {
            await SelectSectionForSmokeAsync("appearance");
            var themeChoice = Descendants<ComboBox>(_section).First();
            themeChoice.SelectedIndex = index;
            await WaitForSaveAsync();
            UpdateLayout();
            if (ActualTheme != theme || App.Preferences.Theme != mode)
                throw new InvalidOperationException($"Changing the settings theme did not apply {mode}");

            var fontChoice = Descendants<ComboBox>(_section).Last();
            _navList.Focus(FocusState.Programmatic);
            await Task.Delay(150);
            var comboFace = TemplatePart<Border>(fontChoice, "Background");
            var halo = TemplatePart<Border>(fontChoice, "HighlightBackground");
            RecordFill(mode + ".combo.normal", comboFace.Background);
            fontChoice.IsEnabled = false;
            await Task.Delay(150);
            RecordFill(mode + ".combo.disabled", comboFace.Background);
            fontChoice.IsEnabled = true;
            if (!fontChoice.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus font ComboBox");
            await Task.Delay(150);
            var pill = TemplatePart<Microsoft.UI.Xaml.Shapes.Rectangle>(fontChoice, "Pill");
            if (fontChoice.FocusState != FocusState.Keyboard || pill.Opacity <= 0 || !VisibleBrush(pill.Fill))
                throw new InvalidOperationException($"No visible keyboard focus indicator on the {mode} ComboBox");
            RecordFill(mode + ".combo.focused", comboFace.Background);
            if (halo.Opacity > 0) RecordFill(mode + ".combo.focusOverlay", halo.Background);
            await capture($"settings-appearance-{mode}.png");

            await SelectSectionForSmokeAsync("terminal");
            var number = Descendants<NumberBox>(_section).First();
            var editor = TemplatePart<TextBox>(number, "InputBox");
            var outline = TemplatePart<Border>(editor, "BorderElement");
            _navList.Focus(FocusState.Programmatic);
            await Task.Delay(150);
            RecordFill(mode + ".number.normal", outline.Background);
            number.IsEnabled = false;
            await Task.Delay(150);
            RecordFill(mode + ".number.disabled", outline.Background);
            number.IsEnabled = true;
            if (Descendants<TextBox>(_section).Any(input => input.FocusState != FocusState.Unfocused))
                throw new InvalidOperationException("An input still has focus in the terminal settings normal-state capture");
            await capture($"settings-terminal-{mode}-normal.png");
            var normalStroke = outline.BorderBrush;
            var normalThickness = outline.BorderThickness;
            if (!editor.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Could not focus NumberBox editor");
            await Task.Delay(150);
            RecordFill(mode + ".number.focused", outline.Background);
            if (editor.FocusState != FocusState.Keyboard || !VisibleBrush(outline.BorderBrush) ||
                outline.BorderThickness.Bottom <= 0 ||
                (Equals(outline.BorderBrush, normalStroke) && outline.BorderThickness.Equals(normalThickness)))
                throw new InvalidOperationException($"No visible focus border on the {mode} NumberBox editor");
            await capture($"settings-terminal-{mode}.png");

            await SelectSectionForSmokeAsync("storage");
            var plainButton = Descendants<Button>(_section).Single(button =>
                Equals(button.Content, T("Clear saved passwords & keys", "清除已保存密码与私钥")));
            RecordFill(mode + ".button.normal", TemplatePart<ContentPresenter>(plainButton, "ContentPresenter").Background);
            var open = PromptSetMasterPasswordAsync(changing: false);
            ContentDialog? passwordDialog = null;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (passwordDialog is null && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                    passwordDialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                        .Select(popup => popup.Child is ContentDialog direct ? direct : Descendants<ContentDialog>(popup.Child).FirstOrDefault())
                        .FirstOrDefault(dialog => dialog?.Content is StackPanel panel && panel.Children.OfType<PasswordBox>().Any());
                }
                if (passwordDialog is null) throw new TimeoutException("Master password dialog did not open");
                var boxes = ((StackPanel)passwordDialog.Content).Children.OfType<PasswordBox>().ToArray();
                if (boxes.Length != 2 || boxes.Any(box => box.ActualTheme != theme))
                    throw new InvalidOperationException("Master-password fields did not open in the current theme");
                // Popup enumeration can return the dialog before WinUI finishes opening
                // it and attaches the fields to the keyboard focus scope.
                var focusDeadline = DateTime.UtcNow.AddSeconds(5);
                while (boxes[1].FocusState != FocusState.Keyboard && DateTime.UtcNow < focusDeadline)
                {
                    await Task.Delay(50);
                    if (boxes.All(box => box.IsLoaded && box.ActualWidth > 0 && box.ActualHeight > 0))
                        boxes[1].Focus(FocusState.Keyboard);
                }
                if (boxes[1].FocusState != FocusState.Keyboard) throw new TimeoutException("Master-password confirmation field did not gain keyboard focus");
                await Task.Delay(150);
                RecordFill(mode + ".dialog.password.normal", TemplatePart<Border>(boxes[0], "BorderElement").Background);
                RecordFill(mode + ".dialog.password.focused", TemplatePart<Border>(boxes[1], "BorderElement").Background);
                await capture($"settings-master-password-{mode}.png");
            }
            finally
            {
                if (passwordDialog is not null) { passwordDialog.Hide(); await open; }
            }
            if (_vault.RequiresPassphrase) throw new InvalidOperationException("Dismissing the dialog changed vault protection");
        }
        await File.WriteAllTextAsync(Path.Combine(_storage.RootDirectory, "settings-input-materials.json"),
            System.Text.Json.JsonSerializer.Serialize(observations, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        static T TemplatePart<T>(Control control, string name) where T : FrameworkElement
        {
            control.ApplyTemplate();
            control.UpdateLayout();
            return Descendants<T>(control).FirstOrDefault(part => part.Name == name && part.ActualWidth > 0)
                ?? throw new InvalidOperationException($"Missing visible {control.GetType().Name} template part {name}");
        }
        void RecordFill(string state, Brush? brush)
        {
            if (brush is not SolidColorBrush solid)
                throw new InvalidOperationException($"{state} has an unexpected fill: {brush?.GetType().Name}");
            var color = solid.Color;
            var alpha = color.A * solid.Opacity;
            if (alpha >= 128)
                throw new InvalidOperationException($"{state} masks the backdrop: {color} opacity={solid.Opacity}");
            if (color.R != color.G || color.G != color.B)
                throw new InvalidOperationException($"{state} adds a color tint to the system backdrop: {color}");
            observations.Add(state, $"{color} opacity={solid.Opacity}");
        }
        static bool VisibleBrush(Brush? brush) => brush switch
        {
            SolidColorBrush solid => solid.Opacity > 0 && solid.Color.A > 0,
            GradientBrush gradient => gradient.Opacity > 0 && gradient.GradientStops.Any(stop => stop.Color.A > 0),
            _ => false
        };
    }

    internal void VerifyLayoutBounds(string phase)
    {
        UpdateContentWidth();
        UpdateLayout();
        if (_scroll.ActualWidth <= 0) throw new InvalidOperationException($"Settings scroll viewport collapsed during {phase}");
        var sectionOrigin = _section.TransformToVisual(_scroll).TransformPoint(new Windows.Foundation.Point(0, 0));
        var sectionRight = sectionOrigin.X + _section.ActualWidth;
        var leftGap = sectionOrigin.X;
        var rightGap = _scroll.ActualWidth - sectionRight;
        if (sectionOrigin.X < 14)
            throw new InvalidOperationException($"Settings content clipped left edge during {phase}: left={sectionOrigin.X:F1}px");
        if (sectionRight > _scroll.ActualWidth + 1.5)
            throw new InvalidOperationException($"Settings content overflowed right edge during {phase}: right={sectionRight:F1}px > viewport={_scroll.ActualWidth:F1}px");
        if (Math.Abs(leftGap - rightGap) > 20)
            throw new InvalidOperationException($"Settings content is not balanced/centered during {phase}: leftGap={leftGap:F1}px, rightGap={rightGap:F1}px");
        foreach (var child in Descendants<FrameworkElement>(_section))
        {
            if (child.Visibility != Visibility.Visible || child.ActualWidth <= 0) continue;
            var right = child.TransformToVisual(_scroll).TransformPoint(new Windows.Foundation.Point(child.ActualWidth, 0)).X;
            if (right > _scroll.ActualWidth + 2)
                throw new InvalidOperationException($"Settings element {child.GetType().Name} overflowed right edge during {phase}: right={right:F1}px > viewport={_scroll.ActualWidth:F1}px");
        }
    }

    internal async Task VerifySectionsAsync(Func<string, Task>? verifyGuiFont = null)
    {
        var originalSection = _active;
        var originalPreferences = _preferences;
        foreach (var pair in _sections)
        {
            _navList.SelectedItem = pair.Value;
            await Task.Yield();
            UpdateLayout();
            UpdateContentWidth();
            UpdateLayout();
            if (_section.Children.Count < 2 || _section.Children[0] is not TextBlock { Text.Length: > 0 })
                throw new InvalidOperationException($"Settings section {pair.Key} did not render.");
            VerifyLayoutBounds($"section {pair.Key}");
        }
        var expectedVersion = Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3);
        if (!Descendants<TextBlock>(_section).Any(text => text.Text.Contains(expectedVersion, StringComparison.Ordinal)))
            throw new InvalidOperationException($"About does not show version {expectedVersion}.");

        _navList.SelectedItem = _sections["appearance"];
        await Task.Yield();
        UpdateLayout();
        var theme = Descendants<ComboBox>(_section).First();
        var target = originalPreferences.Theme == "light" ? 0 : 1;
        theme.SelectedIndex = target;
        await WaitForSaveAsync();
        if (_preferences.Theme != (target == 1 ? "light" : "dark"))
            throw new InvalidOperationException("Theme control did not persist its value.");
        theme.SelectedIndex = originalPreferences.Theme switch { "light" => 1, "system" => 2, _ => 0 };
        await WaitForSaveAsync();

        _navList.SelectedItem = _sections["appearance"];
        await Task.Yield();
        UpdateLayout();
        var family = Descendants<ComboBox>(_section).Last();
        void FontStep(string phase)
        {
            if (_storage.Mode != "test" || !Environment.GetCommandLineArgs().Contains("--ui-smoke"))
                throw new InvalidOperationException("Font popup diagnostics require isolated UI smoke storage");
            var entry = new
            {
                time = DateTimeOffset.Now, phase, index = family.SelectedIndex, item = family.SelectedItem?.ToString(),
                dropDown = family.IsDropDownOpen, enabled = family.IsEnabled, saving = _saving, pending = _pendingChoiceSaves,
                preference = _preferences.GuiFontFamily, appPreference = App.Preferences.GuiFontFamily
            };
            File.AppendAllText(Path.Combine(App.DataDirectory, "gui-font-popup-events.jsonl"), System.Text.Json.JsonSerializer.Serialize(entry) + "\n");
        }
        void OnFontSelectionChanged(object sender, SelectionChangedEventArgs args) => FontStep("SelectionChanged after production handler");
        void OnFontDropDownClosed(object? sender, object args) => FontStep("DropDownClosed");
        family.SelectionChanged += OnFontSelectionChanged;
        family.DropDownClosed += OnFontDropDownClosed;
        try
        {
            foreach (var (index, expected) in new[] { (1, "noto-sans-sc"), (0, "system") })
            {
                FontStep("before popup " + expected);
                var comboPeer = (Microsoft.UI.Xaml.Automation.Peers.ComboBoxAutomationPeer)
                    Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(family);
                var expand = (Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider)
                    comboPeer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.ExpandCollapse);
                expand.Expand();
                await UntilFontPopupAsync(() => family.IsDropDownOpen && family.ContainerFromIndex(index) is ComboBoxItem, "font option realization");
                FontStep("popup opened " + expected);
                // The visual ComboBoxItem peer exposes its content. Selection belongs
                // to the data peer, which must carry its parent ComboBox identity.
                if (index == 1)
                {
                    var interim = new Microsoft.UI.Xaml.Automation.Peers.ComboBoxItemDataAutomationPeer(family.Items[0], comboPeer);
                    interim.Select();
                    FontStep("intermediate native selection before final interface font");
                }
                var itemPeer = new Microsoft.UI.Xaml.Automation.Peers.ComboBoxItemDataAutomationPeer(family.Items[index], comboPeer);
                itemPeer.Select();
                FontStep("selection provider returned " + expected);
                if (!family.IsEnabled || _saving)
                    throw new InvalidOperationException("Saving disabled the font selector before the native selection finished");
                // UIA selection can leave the popup open until collapse; closing commits
                // the same native popup path used by pointer/keyboard selection.
                if (family.IsDropDownOpen) expand.Collapse();
                await UntilFontPopupAsync(() => !family.IsDropDownOpen, "font popup close");
                await WaitForSaveAsync();
                var persisted = await new PreferencesStore(_storage.ConfigDirectory).LoadAsync();
                FontStep("save finished " + expected + " disk=" + persisted.GuiFontFamily);
                if (family.SelectedIndex != index || _preferences.GuiFontFamily != expected || persisted.GuiFontFamily != expected ||
                    _preferences.FontSize != originalPreferences.FontSize)
                    throw new InvalidOperationException("Native font popup selection did not persist independently of font size: " + expected);
                if (verifyGuiFont is not null) await verifyGuiFont(expected);
            }
            family.SelectedIndex = originalPreferences.GuiFontFamily == "noto-sans-sc" ? 1 : 0;
            await WaitForSaveAsync();
        }
        finally
        {
            family.SelectionChanged -= OnFontSelectionChanged;
            family.DropDownClosed -= OnFontDropDownClosed;
        }

        static async Task UntilFontPopupAsync(Func<bool> predicate, string phase)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(25);
            if (!predicate()) throw new TimeoutException("Native font popup failed: " + phase);
        }
        _navList.SelectedItem = _sections["terminal"];
        await Task.Yield();
        UpdateLayout();
        var copy = Descendants<ToggleSwitch>(_section).Last();
        copy.IsOn = !originalPreferences.CopyOnSelect;
        await WaitForSaveAsync();
        if (_preferences.CopyOnSelect != !originalPreferences.CopyOnSelect)
            throw new InvalidOperationException("Copy-on-select control did not persist its value.");
        copy.IsOn = originalPreferences.CopyOnSelect;
        await WaitForSaveAsync();
        _navList.SelectedItem = _sections[originalSection];
    }

    private async Task WaitForSaveAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((_saving || _pendingChoiceSaves > 0) && DateTime.UtcNow < deadline) await Task.Delay(25);
        if (_saving || _pendingChoiceSaves > 0) throw new TimeoutException("Settings save did not complete, including queued choices.");
        if (_notice.Severity == InfoBarSeverity.Error) throw new InvalidOperationException(_notice.Message);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
#endif
}
