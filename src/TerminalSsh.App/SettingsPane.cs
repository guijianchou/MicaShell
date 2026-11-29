using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace TerminalSsh.App;

/// <summary>A separate settings surface; the owner keeps session controls mounted behind it.</summary>
internal sealed class SettingsPane : UserControl
{
    private readonly AppStorage _storage;
    private readonly Func<AppPreferences, Task> _save;
    private readonly Func<ContentDialog, Task<ContentDialogResult>> _showDialog;
    private readonly NavigationView _navigation;
    private readonly StackPanel _section = new() { Spacing = 8, MaxWidth = 960, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar _notice = new() { IsClosable = true };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, NavigationViewItem> _sections = [];
    private AppPreferences _preferences;
    private bool _saving;
    private string _active = "general";
    private static string T(string english, string chinese) => Localization.Text(english, chinese);

    public SettingsPane(AppPreferences preferences, AppStorage storage, Func<AppPreferences, Task> save,
        Action back, Func<ContentDialog, Task<ContentDialogResult>> showDialog)
    {
        _preferences = preferences;
        _storage = storage;
        _save = save;
        _showDialog = showDialog;
        Language = Localization.CurrentLanguage;
        var root = new Grid();
        var header = new Grid { ColumnSpacing = 10, Padding = new Thickness(12, 16, 12, 20) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var backButton = new Button { Content = new FontIcon { Glyph = "\uE72B", FontSize = 16 }, Width = 34, Height = 34, Padding = new Thickness(7) };
        AutomationProperties.SetName(backButton, T("Back to workspace", "返回工作区"));
        ToolTipService.SetToolTip(backButton, T("Back to workspace", "返回工作区"));
        backButton.Click += (_, _) => back();
        header.Children.Add(backButton);
        var heading = new TextBlock { Text = T("Settings", "设置"), FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(heading, 1); header.Children.Add(heading);
        var pages = new Grid();
        pages.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pages.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _notice.Margin = new Thickness(28, 12, 28, 0);
        pages.Children.Add(_notice);
        _scroll = new ScrollViewer
        {
            Content = _section, Padding = new Thickness(28, 20, 28, 28),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetRow(_scroll, 1); pages.Children.Add(_scroll);
        _navigation = new NavigationView
        {
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false, PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
            IsPaneOpen = true, OpenPaneLength = 232, CompactPaneLength = 48,
            IsPaneToggleButtonVisible = false, IsTitleBarAutoPaddingEnabled = false,
            AlwaysShowHeader = false, PaneHeader = header, Content = pages
        };
        var footer = new StackPanel { Spacing = 4, Margin = new Thickness(20, 12, 20, 20) };
        footer.Children.Add(new TextBlock { Text = "Terminal SSH", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        footer.Children.Add(Description(T($"Profile · {_storage.ProfileName}", $"配置 · {_storage.ProfileName}")));
        _navigation.PaneFooter = footer;
        AddNavigation("general", T("General", "常规"), "\uE713");
        AddNavigation("appearance", T("Appearance", "外观"), "\uE790");
        AddNavigation("terminal", T("Terminal", "终端"), "\uE756");
        AddNavigation("connections", T("Connection defaults", "连接默认值"), "\uE968");
        AddNavigation("storage", T("Storage & data", "存储与数据"), "\uE8B7");
        AddNavigation("about", T("About", "关于"), "\uE946");
        _navigation.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is NavigationViewItem { Tag: string key })
            {
                _active = key;
                Render();
                _scroll.ChangeView(null, 0, null);
            }
        };
        root.Children.Add(_navigation);
        Content = root;
        _navigation.SelectedItem = _sections[_active];
    }

    public void Update(AppPreferences preferences)
    {
        _preferences = preferences;
        if (!_saving) Render();
    }

    private void AddNavigation(string key, string label, string glyph)
    {
        var item = new NavigationViewItem
        {
            Content = label, Tag = key, Icon = new FontIcon { Glyph = glyph, FontSize = 16 },
            Height = 40, Margin = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetName(item, label);
        ToolTipService.SetToolTip(item, label);
        _sections.Add(key, item);
        _navigation.MenuItems.Add(item);
    }

    private void Render()
    {
        _section.Children.Clear();
        _section.Children.Add(new TextBlock { Text = _sections[_active].Content.ToString(), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        switch (_active)
        {
            case "general": General(); break;
            case "appearance": Appearance(); break;
            case "terminal": Terminal(); break;
            case "connections": Connections(); break;
            case "storage": Storage(); break;
            case "about": About(); break;
        }
    }

    private void General()
    {
        _section.Children.Add(Description(T("Preferences are saved automatically for this workspace profile.", "偏好设置会自动保存到当前工作区配置。")));
        AddChoice(T("Language", "语言"), T("Applied next time Terminal starts. Active sessions keep running.", "下次启动 Terminal 时生效，当前会话会继续运行。"),
            ["English", "简体中文"], _preferences.Language == "zh-CN" ? 1 : 0,
            index => _preferences with { Language = index == 1 ? "zh-CN" : "en-US" }, language: true);
        if (_preferences.Language != Localization.CurrentLanguage)
            _section.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Message = T("Restart Terminal to use the selected language.", "重启 Terminal 后使用所选语言。") });
        AddToggle(T("Minimize to the system tray", "最小化到系统托盘"), T("Hide the window in the tray when you minimize it.", "最小化时将窗口隐藏到系统托盘。"), _preferences.MinimizeToTray,
            value => _preferences with { MinimizeToTray = value });
        AddChoice(T("When closing the window", "关闭窗口时"), T("Choose whether the close button exits or keeps your sessions in the tray.", "选择关闭按钮是退出应用，还是让会话继续在托盘中运行。"),
            [T("Exit Terminal", "退出 Terminal"), T("Keep running in the tray", "继续在托盘中运行")], _preferences.CloseBehavior == "tray" ? 1 : 0,
            index => _preferences with { CloseBehavior = index == 1 ? "tray" : "exit" });
        AddToggle(T("Confirm before exiting", "退出前确认"), T("Ask before closing active connections when exiting the application.", "退出应用且存在活动连接时询问确认。"), _preferences.ConfirmOnExit,
            value => _preferences with { ConfirmOnExit = value });
        AddToggle(T("Remember window size", "记住窗口大小"), T("Restore the last window size when this profile opens.", "打开此配置时恢复上次的窗口大小。"), _preferences.RememberWindowSize,
            value => _preferences with { RememberWindowSize = value });
    }

    private void Appearance()
    {
        AddChoice(T("App theme", "应用主题"), T("Changes apply immediately to the workspace and open terminals.", "立即应用于工作区和已打开的终端。"),
            [T("Dark", "深色"), T("Light", "浅色"), T("Use system setting", "跟随系统")], _preferences.Theme switch { "light" => 1, "system" => 2, _ => 0 },
            index => _preferences with { Theme = index switch { 1 => "light", 2 => "system", _ => "dark" } });
        _section.Children.Add(Card(T("Windows 11 materials", "Windows 11 材质"), T("Mica follows the app theme. Windows may use a solid background when transparency is disabled or the system cannot display Mica.", "Mica 跟随应用主题。关闭透明效果或系统无法显示 Mica 时，Windows 会使用纯色背景。")));
    }

    private void Terminal()
    {
        var family = new TextBlock { Text = "Consolas, 'Courier New', monospace", FontFamily = new FontFamily("Consolas"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        _section.Children.Add(Card(T("Font family", "字体"), T("Consolas is used first. Courier New and the system monospace font are fallbacks.", "优先使用 Consolas，随后回退到 Courier New 和系统等宽字体。"), family));
        AddNumber(T("Font size", "字号"), T("Pixels. Default: 14. Applies to open terminals.", "像素。默认值为 14，应用于已打开的终端。"), _preferences.FontSize, 10, 26, 1,
            value => _preferences with { FontSize = value });
        AddNumber(T("Scrollback lines", "回滚行数"), T("History kept by each terminal. Reducing this limit removes older lines.", "每个终端保留的历史行数。减少此限制会移除较早的内容。"), _preferences.ScrollbackLines, 1000, 100000, 1000,
            value => _preferences with { ScrollbackLines = value });
        AddToggle(T("Blinking cursor", "光标闪烁"), T("Animate the terminal cursor. Windows reduced-motion preferences are respected.", "让终端光标闪烁，并遵循 Windows 减少动态效果的设置。"), _preferences.CursorBlink,
            value => _preferences with { CursorBlink = value });
        AddToggle(T("Copy on selection", "选中即复制"), T("Copy selected terminal text to the clipboard automatically.", "自动将选中的终端文字复制到剪贴板。"), _preferences.CopyOnSelect,
            value => _preferences with { CopyOnSelect = value });
        _section.Children.Add(Card(T("Keyboard shortcuts", "键盘快捷键"),
            T("Ctrl + Shift + C: Copy selection\nCtrl + Shift + V: Paste\nCtrl + C: Send an interrupt to the remote shell\nCtrl + N: New connection", "Ctrl + Shift + C：复制选中内容\nCtrl + Shift + V：粘贴\nCtrl + C：向远端 shell 发送中断\nCtrl + N：新建连接")));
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
        AddFolder(T("Configuration", "配置"), T("Saved connections, trusted host keys and application preferences. Passwords and key passphrases are never written here.", "保存的连接、已信任的主机密钥和应用偏好。此处不会写入密码和私钥口令。"), _storage.ConfigDirectory);
        AddFolder(T("Browser cache", "浏览器缓存"), T("WebView2 browser data is stored separately from your configuration.", "WebView2 浏览器数据与配置分开存储。"), _storage.CacheDirectory);
        AddFolder(T("Logs", "日志"), T("Application diagnostics for this profile. Terminal session output is not recorded automatically.", "当前配置的应用诊断日志，不会自动记录终端会话输出。"), _storage.LogsDirectory);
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
                    Content = T("Restore default app and terminal settings. Saved connections, trusted host keys, files and current sessions are preserved. Language changes apply after restart.", "恢复应用和终端默认设置。保留已保存的连接、信任的主机密钥、文件和当前会话。语言更改在重启后生效。"),
                    PrimaryButtonText = T("Reset preferences", "重置偏好"), CloseButtonText = T("Cancel", "取消"), DefaultButton = ContentDialogButton.Close
                });
                if (result == ContentDialogResult.Primary)
                    await SaveAsync(_ => new AppPreferences { WindowWidth = _preferences.WindowWidth, WindowHeight = _preferences.WindowHeight }, true, true);
            }
            catch (Exception ex) { ShowOperationError(ex); }
        };
        _section.Children.Add(Card(T("Restore defaults", "恢复默认值"), T("Reset only application preferences; saved host profiles are preserved.", "仅重置应用偏好，保留已保存的主机配置。"), reset));
    }

    private void About()
    {
        var identity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        identity.Children.Add(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/logo.png")), Width = 64, Height = 64 });
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.1.0";
        var description = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        description.Children.Add(new TextBlock { Text = "Terminal SSH", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        description.Children.Add(Description(T($"Version {version}", $"版本 {version}")));
        identity.Children.Add(description);
        _section.Children.Add(identity);
        _section.Children.Add(Description(T("A native Windows SSH workspace with terminals, SFTP and Linux system monitoring.", "原生 Windows SSH 工作区，提供终端、SFTP 和 Linux 系统监控。")));
        _section.Children.Add(Card(T("Built with", "使用的组件"), "WinUI 3 · Windows App SDK\nSSH.NET · WebView2 · xterm.js"));
        _section.Children.Add(Card(T("Runtime", "运行环境"), $".NET {Environment.Version}\n{System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}"));
        var notices = new Button { Content = T("Open third-party notices", "打开第三方许可说明") };
        notices.Click += async (_, _) => await OpenFolderAsync(Path.Combine(AppContext.BaseDirectory, "Terminal"));
        _section.Children.Add(Card(T("Open-source components", "开源组件"), T("Bundled component licenses and version details are included with the application in the Terminal folder.", "随应用提供的组件许可与版本信息位于 Terminal 文件夹。"), notices));
        _section.Children.Add(Description(T("Terminal SSH is independent of Microsoft Windows Terminal and FinalShell.", "Terminal SSH 独立于 Microsoft Windows Terminal 和 FinalShell。")));
    }

    private void AddChoice(string title, string detail, string[] choices, int selected, Func<int, AppPreferences> update, bool language = false)
    {
        var control = new ComboBox { HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 180, MaxWidth = 230 };
        foreach (var choice in choices) control.Items.Add(choice);
        control.SelectedIndex = selected;
        AutomationProperties.SetName(control, title);
        control.SelectionChanged += async (_, _) =>
        {
            if (control.SelectedIndex >= 0 && !_saving)
                await SaveAsync(_ => update(control.SelectedIndex), language);
        };
        _section.Children.Add(Card(title, detail, control));
    }

    private void AddToggle(string title, string detail, bool value, Func<bool, AppPreferences> update)
    {
        var control = new ToggleSwitch { IsOn = value, OnContent = T("On", "开启"), OffContent = T("Off", "关闭"), HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 100 };
        AutomationProperties.SetName(control, title);
        control.Toggled += async (_, _) => { if (!_saving) await SaveAsync(_ => update(control.IsOn)); };
        _section.Children.Add(Card(title, detail, control));
    }

    private void AddNumber(string title, string detail, int value, int minimum, int maximum, int increment, Func<int, AppPreferences> update)
    {
        var control = new NumberBox { Value = value, Minimum = minimum, Maximum = maximum, SmallChange = increment, LargeChange = increment * 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 164, HorizontalAlignment = HorizontalAlignment.Right };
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
        _navigation.IsEnabled = false;
        try
        {
            var next = change(_preferences);
            await _save(next);
            _preferences = next;
            _notice.Title = T("Settings saved", "设置已保存");
            _notice.Message = language && next.Language != Localization.CurrentLanguage
                ? T("Restart Terminal to apply the language. Active sessions keep running.", "重启 Terminal 后应用语言设置，当前会话会继续运行。")
                : T("Your preferences were saved for this profile.", "偏好设置已保存到当前配置。");
            _notice.Severity = InfoBarSeverity.Success;
            _notice.IsOpen = true;
            if (rebuild || language) Render();
        }
        catch (Exception ex)
        {
            _notice.Title = T("Could not save settings", "无法保存设置");
            _notice.Message = ex.Message;
            _notice.Severity = InfoBarSeverity.Error;
            _notice.IsOpen = true;
            Render();
        }
        finally { _saving = false; _navigation.IsEnabled = true; }
    }

    private void AddFolder(string title, string detail, string path)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = path, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontFamily = new FontFamily("Consolas") });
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
        _notice.IsOpen = true;
    }

    private static TextBlock Description(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .7 };
    private Border Card(string title, string detail, UIElement? control = null)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var icon = new FontIcon { Glyph = CardGlyph(title, control), FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Opacity = .85 };
        grid.Children.Add(icon);
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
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
                grid.RowSpacing = 12;
                Grid.SetColumnSpan(labels, 2);
                Grid.SetColumn(element, 1); Grid.SetRow(element, 1); Grid.SetColumnSpan(element, 2);
                element.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            grid.Children.Add(element);
        }
        else Grid.SetColumnSpan(labels, 2);
        var border = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Padding='20,16' MinHeight='76' CornerRadius='8' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' />");
        border.Child = grid;
        if (inline && control is FrameworkElement inlineControl)
        {
            border.SizeChanged += (_, args) =>
            {
                var stacked = args.NewSize.Width < 560;
                grid.RowSpacing = stacked ? 12 : 0;
                Grid.SetColumn(inlineControl, stacked ? 1 : 2);
                Grid.SetRow(inlineControl, stacked ? 1 : 0);
                Grid.SetColumnSpan(inlineControl, stacked ? 2 : 1);
                Grid.SetColumnSpan(labels, stacked ? 2 : 1);
                inlineControl.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            };
        }
        return border;
    }

    private string CardGlyph(string title, UIElement? control)
    {
        if (title == T("Language", "语言")) return "\uE8C1";
        if (title == T("Minimize to the system tray", "最小化到系统托盘")) return "\uE921";
        if (title == T("When closing the window", "关闭窗口时")) return "\uE8BB";
        if (title == T("Confirm before exiting", "退出前确认")) return "\uE946";
        if (title == T("Remember window size", "记住窗口大小")) return "\uE740";
        if (title == T("Font size", "字号") || title == T("Font family", "字体")) return "\uE8D2";
        if (title == T("Copy on selection", "选中即复制")) return "\uE8C8";
        if (title == T("Keyboard shortcuts", "键盘快捷键")) return "\uE765";
        if (title == T("Scrollback lines", "回滚行数")) return "\uE81C";
        if (title == T("Reconnect automatically", "自动重连")) return "\uE72C";
        if (title == T("Browser cache", "浏览器缓存")) return "\uE774";
        if (title == T("Logs", "日志")) return "\uE9D9";
        if (title == T("Restore defaults", "恢复默认值")) return "\uE777";
        return _active switch
        {
            "appearance" => "\uE790", "terminal" => "\uE756", "connections" => "\uE968",
            "storage" => "\uE8B7", "about" => "\uE946", _ => control is ToggleSwitch ? "\uE713" : "\uE8A7"
        };
    }

#if DEBUG
    internal async Task VerifySectionsAsync()
    {
        var originalSection = _active;
        var originalPreferences = _preferences;
        foreach (var pair in _sections)
        {
            _navigation.SelectedItem = pair.Value;
            await Task.Yield();
            UpdateLayout();
            if (_section.Children.Count < 2 || _section.Children[0] is not TextBlock { Text.Length: > 0 })
                throw new InvalidOperationException($"Settings section {pair.Key} did not render.");
        }
        var expectedVersion = Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3);
        if (!Descendants<TextBlock>(_section).Any(text => text.Text.Contains(expectedVersion, StringComparison.Ordinal)))
            throw new InvalidOperationException($"About does not show version {expectedVersion}.");

        _navigation.SelectedItem = _sections["appearance"];
        await Task.Yield();
        UpdateLayout();
        var theme = Descendants<ComboBox>(_section).Single();
        var target = originalPreferences.Theme == "light" ? 0 : 1;
        theme.SelectedIndex = target;
        await WaitForSaveAsync();
        if (_preferences.Theme != (target == 1 ? "light" : "dark"))
            throw new InvalidOperationException("Theme control did not persist its value.");
        theme.SelectedIndex = originalPreferences.Theme switch { "light" => 1, "system" => 2, _ => 0 };
        await WaitForSaveAsync();

        _navigation.SelectedItem = _sections["terminal"];
        await Task.Yield();
        UpdateLayout();
        var copy = Descendants<ToggleSwitch>(_section).Last();
        copy.IsOn = !originalPreferences.CopyOnSelect;
        await WaitForSaveAsync();
        if (_preferences.CopyOnSelect != !originalPreferences.CopyOnSelect)
            throw new InvalidOperationException("Copy-on-select control did not persist its value.");
        copy.IsOn = originalPreferences.CopyOnSelect;
        await WaitForSaveAsync();
        _navigation.SelectedItem = _sections[originalSection];
    }

    private async Task WaitForSaveAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_saving && DateTime.UtcNow < deadline) await Task.Delay(25);
        if (_saving) throw new TimeoutException("Settings save did not complete.");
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
