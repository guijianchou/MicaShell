using L = TerminalSsh.App.Localization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using TerminalSsh.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TerminalSsh.App;

internal sealed class TerminalPane : UserControl, IAsyncDisposable
{
    private readonly WebView2 _web = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SshSession _session;
    private CancellationTokenSource _trustCancellation = new();
    private readonly Grid _workspace = new();
    private readonly Grid _terminalArea = new();
    private readonly Border _terminalBackdrop = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
        "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource TerminalSurfaceBrush}'/>");
    private readonly Grid _body = new();
    private readonly Border _toolbarBorder = ThemedDock("WorkspaceElevatedBrush", "0,0,0,1");
    private readonly TranslateTransform _switchTransform = new();
    private readonly UISettings _uiSettings = new();
    private Storyboard? _switchStoryboard;
    private readonly Func<bool> _canClaimFocus;
    private int _focusGeneration;
    private readonly Border _fileDock = ThemedDock("WorkspacePanelBrush", "0,1,0,0");
    private readonly Border _monitorDock = ThemedDock("WorkspaceInspectorBrush", "1,0,0,0");
    private readonly RowDefinition _fileRow = new();
    private readonly ColumnDefinition _monitorColumn = new();
    private readonly ToggleButton _filesToggle = new();
    private readonly ToggleButton _monitorToggle = new();
    private readonly TextBlock _connectionStatus = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _connectionDot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _statusPill = new() { CornerRadius = new CornerRadius(11), Padding = new Thickness(9, 3, 9, 3), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _toolbarDot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _toolbarStatus = new() { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly MenuFlyoutItem _reconnectAction = new(), _disconnectAction = new();
    private readonly Button _reconnectButton = new();
    private readonly TextBlock _reconnectLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _disconnectButton = new();
    private readonly TextBlock _disconnectLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _closeButton = new();
    private readonly TextBlock _closeLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private ServerMonitorPane? _serverMonitor;
    private RemoteToolsPane? _remoteTools;
    private bool _active = true;
    private double _fileHeight = 236;
    private bool _hasTools;
    private bool _initialized;
    private bool _disposed;
    private bool _rendererFailed;
    private int _operation;
    private int _fontSize = 14;
    private string _theme = "dark";
    private AppPreferences _preferences = new();
    public ConnectionProfile Profile { get; }
    public SessionState State => _session?.State ?? SessionState.Disconnected;
    public string StatusText { get; private set; } = L.Text("Preparing terminal…", "正在准备终端…");
    public event Action<SessionState, string>? StatusChanged;
    public event Action<string>? Error;
    public event Action? CloseRequested;

    public TerminalPane(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, CancellationToken, Task<HostKeyDecision>> confirmHostKey,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>>? showDialog = null,
        Func<bool>? canClaimFocus = null)
    {
        Profile = profile;
        _canClaimFocus = canClaimFocus ?? (() => true);
        // All channels belonging to this tab share one explicit trust decision.
        // A new channel may reuse only the exact approved server key.
        var trustGate = new SemaphoreSlim(1, 1);
        HostKeyChallenge? trustedKey = null;
        async Task<HostKeyDecision> ConfirmTabHostKeyAsync(HostKeyChallenge challenge)
        {
            var token = _trustCancellation.Token;
            await trustGate.WaitAsync(token);
            try
            {
                if (_disposed) return HostKeyDecision.Reject;
                if (trustedKey is not null)
                    return trustedKey.Host == challenge.Host && trustedKey.Port == challenge.Port &&
                        trustedKey.KeyType == challenge.KeyType && trustedKey.Fingerprint == challenge.Fingerprint
                        ? HostKeyDecision.TrustOnce : HostKeyDecision.Reject;
                var decision = await confirmHostKey(challenge, token);
                token.ThrowIfCancellationRequested();
                if (!_disposed && decision is HostKeyDecision.TrustOnce or HostKeyDecision.TrustAndSave) trustedKey = challenge;
                return _disposed ? HostKeyDecision.Reject : decision;
            }
            finally { trustGate.Release(); }
        }
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _hasTools = showDialog is not null;
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        _workspace.RenderTransform = _switchTransform;
        _toolbarBorder.Child = BuildSessionToolbar();
        _workspace.Children.Add(_toolbarBorder);
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _monitorColumn.Width = new GridLength(_hasTools ? 244 : 0);
        _body.ColumnDefinitions.Add(_monitorColumn);
        _terminalArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _terminalArea.RowDefinitions.Add(_fileRow);
        _terminalArea.Children.Add(_terminalBackdrop);
        _terminalArea.Children.Add(_web);
        _web.Loaded += (_, _) => { if (_active) FocusTerminal(); };
        _body.Children.Add(_terminalArea);
        if (showDialog is not null)
        {
            _remoteTools = new RemoteToolsPane(profile, credentials, knownHosts, ConfirmTabHostKeyAsync, showDialog);
            _serverMonitor = new ServerMonitorPane(profile, credentials, knownHosts, ConfirmTabHostKeyAsync);
            _fileDock.Child = BuildFileDock(_remoteTools);
            Grid.SetRow(_fileDock, 1);
            _terminalArea.Children.Add(_fileDock);
            _monitorDock.Child = _serverMonitor;
            Grid.SetColumn(_monitorDock, 1);
            _body.Children.Add(_monitorDock);
        }
        Grid.SetRow(_body, 1);
        _workspace.Children.Add(_body);
        var footerBorder = ThemedDock("WorkspaceFooterBrush", "0,1,0,0");
        footerBorder.CornerRadius = new CornerRadius(0, 0, 10, 10);
        footerBorder.Child = BuildSessionFooter(profile);
        Grid.SetRow(footerBorder, 2); _workspace.Children.Add(footerBorder);
        Content = _workspace;
        SizeChanged += (_, _) => UpdatePaneLayout();
        _filesToggle.IsChecked = _monitorToggle.IsChecked = _hasTools;
        UpdatePaneLayout();
        _web.DefaultBackgroundColor = Color.FromArgb(255, 17, 22, 29);
        _session = new SshSession(profile, credentials, knownHosts, ConfirmTabHostKeyAsync);
        _session.OutputReceived += bytes =>
        {
            var encoded = Convert.ToBase64String(bytes.Span);
            DispatcherQueue.TryEnqueue(() => Post(new { type = "output", data = encoded }));
        };
        _session.StateChanged += (state, message) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            StatusText = message;
            _remoteTools?.SetConnectionState(state);
            _serverMonitor?.SetConnectionState(state);
            UpdateConnectionControls(state);
            if (state == SessionState.Connected) Post(new { type = "reset" });
            StatusChanged?.Invoke(state, message);
            if (state is SessionState.Reconnecting or SessionState.Faulted or SessionState.Disconnected)
                Post(new { type = "message", text = message });
        });
        Loaded += OnLoaded;
        UpdateConnectionControls(SessionState.Disconnected);
    }

    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static Border ThemedDock(string background, string border) => (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
        $"<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{{ThemeResource {background}}}' BorderBrush='{{ThemeResource WorkspaceDividerBrush}}' BorderThickness='{border}'/>");

    private Grid BuildSessionToolbar()
    {
        var toolbar = new Grid { Padding = new Thickness(12, 6, 10, 6), ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left: Live status pill + host endpoint + optional tmux tag
        var info = new Grid { ColumnSpacing = 10 };
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pillContent.Children.Add(_toolbarDot);
        pillContent.Children.Add(_toolbarStatus);
        _statusPill.Child = pillContent;
        info.Children.Add(_statusPill);

        var endpoint = new TextBlock
        {
            Text = $"{Profile.Username}@{Profile.Host}:{Profile.Port}",
            FontSize = 12,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = .82
        };
        ToolTipService.SetToolTip(endpoint, endpoint.Text);
        Grid.SetColumn(endpoint, 1);
        info.Children.Add(endpoint);

        if (Profile.UseTmux)
        {
            var tmuxBadge = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource VioletSubtleBrush}' BorderBrush='{ThemeResource VioletBorderBrush}' BorderThickness='1' CornerRadius='4' Padding='6,1' VerticalAlignment='Center'/>");
            tmuxBadge.Child = (TextBlock)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                $"<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='tmux · {System.Security.SecurityElement.Escape(Profile.TmuxSession)}' FontSize='10.5' FontWeight='SemiBold' Foreground='{{ThemeResource VioletAccentBrush}}'/>");
            Grid.SetColumn(tmuxBadge, 2);
            info.Children.Add(tmuxBadge);
        }
        toolbar.Children.Add(info);

        // Right: Direct 1-click connection controls + panel toggles + overflow utilities
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var reconnectContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        reconnectContent.Children.Add(new FontIcon { Glyph = "\uE72C", FontSize = 12 });
        _reconnectLabel.Text = L.Text("Reconnect", "重连");
        reconnectContent.Children.Add(_reconnectLabel);
        _reconnectButton.Content = reconnectContent;
        ToolTipService.SetToolTip(_reconnectButton, L.Text("Reconnect SSH session", "重新连接 SSH 会话"));
        AutomationProperties.SetName(_reconnectButton, L.Text("Reconnect", "重新连接"));
        _reconnectButton.Click += async (_, _) => await ReconnectFromCommandAsync();
        commands.Children.Add(_reconnectButton);

        var disconnectContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        disconnectContent.Children.Add(new FontIcon { Glyph = "\uE7E8", FontSize = 13 });
        _disconnectLabel.Text = L.Text("Disconnect", "断开");
        disconnectContent.Children.Add(_disconnectLabel);
        _disconnectButton.Style = (Style)Application.Current.Resources["WorkspaceDangerButtonStyle"];
        _disconnectButton.Content = disconnectContent;
        ToolTipService.SetToolTip(_disconnectButton, L.Text("Disconnect this SSH session", "断开当前 SSH 连接"));
        AutomationProperties.SetName(_disconnectButton, L.Text("Disconnect", "断开连接"));
        _disconnectButton.Click += async (_, _) =>
        {
            try { await DisconnectAsync(); }
            catch (Exception ex) { Error?.Invoke(ex.Message); }
        };
        commands.Children.Add(_disconnectButton);

        var closeContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        closeContent.Children.Add(new FontIcon { Glyph = "\uE711", FontSize = 11 });
        _closeLabel.Text = L.Text("Close", "关闭");
        closeContent.Children.Add(_closeLabel);
        _closeButton.Style = (Style)Application.Current.Resources["WorkspaceToolButtonStyle"];
        _closeButton.Content = closeContent;
        ToolTipService.SetToolTip(_closeButton, L.Text("Close this terminal tab", "关闭此终端标签"));
        AutomationProperties.SetName(_closeButton, L.Text("Close tab", "关闭标签"));
        _closeButton.Click += (_, _) => CloseRequested?.Invoke();
        commands.Children.Add(_closeButton);

        if (_hasTools)
        {
            var sep = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='1' Height='18' Margin='2,0' Background='{ThemeResource WorkspaceDividerBrush}' VerticalAlignment='Center'/>");
            commands.Children.Add(sep);
        }

        ConfigureToggle(_filesToggle, "\uE8B7", L.Text("Files", "文件"), L.Text("Show or hide remote files", "显示或隐藏远端文件"));
        ConfigureToggle(_monitorToggle, "\uE9D9", L.Text("Server", "服务器"), L.Text("Show or hide server information", "显示或隐藏服务器信息"), violetAccent: true);
        _filesToggle.Click += (_, _) => UpdatePaneLayout();
        _monitorToggle.Click += (_, _) => UpdatePaneLayout();
        commands.Children.Add(_filesToggle);
        commands.Children.Add(_monitorToggle);

        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 15 }, Style = (Style)Application.Current.Resources["WorkspaceToolButtonStyle"] };
        ToolTipService.SetToolTip(more, L.Text("Terminal actions", "终端操作"));
        AutomationProperties.SetName(more, L.Text("Terminal actions", "终端操作"));
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = L.Text("Copy selection", "复制选中内容"), Icon = new SymbolIcon(Symbol.Copy) };
        copy.Click += (_, _) => Post(new { type = "copy-selection" });
        var paste = new MenuFlyoutItem { Text = L.Text("Paste", "粘贴"), Icon = new SymbolIcon(Symbol.Paste) };
        paste.Click += async (_, _) => await PasteClipboardAsync();
        menu.Opening += (_, _) => paste.IsEnabled = State == SessionState.Connected;
        menu.Items.Add(copy); menu.Items.Add(paste); menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = L.Text("Clear terminal", "清空终端"), Icon = new FontIcon { Glyph = "\uE75C" } };
        clear.Click += (_, _) => Clear();
        menu.Items.Add(clear);
        menu.Items.Add(new MenuFlyoutSeparator());
        _reconnectAction.Text = L.Text("Reconnect", "重新连接");
        _reconnectAction.Icon = new FontIcon { Glyph = "\uE72C" };
        _reconnectAction.Click += async (_, _) => await ReconnectFromCommandAsync();
        menu.Items.Add(_reconnectAction);
        _disconnectAction.Text = L.Text("Disconnect", "断开连接");
        _disconnectAction.Icon = new FontIcon { Glyph = "\uE7E8" };
        _disconnectAction.Click += async (_, _) =>
        {
            try { await DisconnectAsync(); }
            catch (Exception ex) { Error?.Invoke(ex.Message); }
        };
        menu.Items.Add(_disconnectAction);
        var closeAction = new MenuFlyoutItem { Text = L.Text("Close tab", "关闭标签"), Icon = new FontIcon { Glyph = "\uE711" } };
        closeAction.Click += (_, _) => CloseRequested?.Invoke();
        menu.Items.Add(closeAction);
        more.Flyout = menu;
        commands.Children.Add(more);
        Grid.SetColumn(commands, 1); toolbar.Children.Add(commands);
        return toolbar;
    }

    private Grid BuildSessionFooter(ConnectionProfile profile)
    {
        var footer = new Grid { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        footer.Children.Add(_connectionDot);
        _connectionStatus.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        Grid.SetColumn(_connectionStatus, 1);
        footer.Children.Add(_connectionStatus);

        var rightPills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        // Auth badge (Private key = Amber, Password = Sky)
        var isKey = profile.Authentication == AuthenticationKind.PrivateKey;
        var authBg = isKey ? "AmberSubtleBrush" : "SkySubtleBrush";
        var authFg = isKey ? "AmberAccentBrush" : "SkyAccentBrush";
        var authLabel = isKey
            ? (profile.HasVaultPrivateKey ? L.Text("Vault Key", "加密私钥") : L.Text("SSH Key", "私钥"))
            : L.Text("Password", "密码");
        rightPills.Children.Add(FooterPill(authLabel, authBg, authFg));

        // Encryption badge (Indigo)
        rightPills.Children.Add(FooterPill("AES-256-GCM", "VaultBadgeFillBrush", "VaultBadgeForegroundBrush", "\uE72E"));

        // tmux or keepalive badge (Violet / Sky)
        if (profile.UseTmux)
            rightPills.Children.Add(FooterPill($"tmux · {profile.TmuxSession}", "VioletSubtleBrush", "VioletAccentBrush"));
        else
            rightPills.Children.Add(FooterPill($"{L.Text("Keepalive", "保活")} {profile.KeepAliveSeconds}s", "SubtleFillColorSecondaryBrush", "WorkspaceMutedBrush"));

        rightPills.Children.Add(new TextBlock
        {
            Text = "SSH-2 · UTF-8",
            FontSize = 10.5,
            Opacity = .66,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0)
        });

        Grid.SetColumn(rightPills, 2);
        footer.Children.Add(rightPills);
        return footer;
    }

    private static Border FooterPill(string text, string backgroundKey, string foregroundKey, string? glyph = null)
    {
        var border = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{{ThemeResource {backgroundKey}}}' CornerRadius='4' Padding='6,1.5' VerticalAlignment='Center'/>");
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (glyph is not null)
        {
            var icon = (FontIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                $"<FontIcon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Glyph='{glyph}' FontSize='9.5' Foreground='{{ThemeResource {foregroundKey}}}'/>");
            stack.Children.Add(icon);
        }
        var label = (TextBlock)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='{System.Security.SecurityElement.Escape(text)}' FontSize='10.5' FontWeight='SemiBold' Foreground='{{ThemeResource {foregroundKey}}}'/>");
        stack.Children.Add(label);
        border.Child = stack;
        return border;
    }

    private void ConfigureToggle(ToggleButton toggle, string glyph, string label, string tooltip, bool violetAccent = false)
    {
        toggle.Style = (Style)Application.Current.Resources["WorkspaceToggleButtonStyle"];
        toggle.Visibility = _hasTools ? Visibility.Visible : Visibility.Collapsed;
        if (violetAccent) ApplyMonitorToggleAccent();
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        content.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        toggle.Content = content;
        ToolTipService.SetToolTip(toggle, tooltip);
        AutomationProperties.SetName(toggle, tooltip);
    }

    private void ApplyMonitorToggleAccent()
    {
        if (_monitorToggle.Resources.ThemeDictionaries.Count == 0)
        {
            var dict = (ResourceDictionary)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
                <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <ResourceDictionary.ThemeDictionaries>
                    <ResourceDictionary x:Key="Dark">
                      <SolidColorBrush x:Key="ToggleButtonBackgroundChecked" Color="#28A78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPointerOver" Color="#3AA78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPressed" Color="#1EA78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushChecked" Color="#60A78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPointerOver" Color="#84A78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPressed" Color="#4CA78BFA"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundChecked" Color="#DDD6FE"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPointerOver" Color="#EDE9FE"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPressed" Color="#C4B5FD"/>
                    </ResourceDictionary>
                    <ResourceDictionary x:Key="Light">
                      <SolidColorBrush x:Key="ToggleButtonBackgroundChecked" Color="#1F7C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPointerOver" Color="#2E7C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPressed" Color="#177C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushChecked" Color="#567C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPointerOver" Color="#787C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPressed" Color="#447C3AED"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundChecked" Color="#5B21B6"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPointerOver" Color="#4C1D95"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPressed" Color="#5B21B6"/>
                    </ResourceDictionary>
                    <ResourceDictionary x:Key="HighContrast">
                      <SolidColorBrush x:Key="ToggleButtonBackgroundChecked" Color="{ThemeResource SystemColorHighlightColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPointerOver" Color="{ThemeResource SystemColorHighlightColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonBackgroundCheckedPressed" Color="{ThemeResource SystemColorHighlightColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushChecked" Color="{ThemeResource SystemColorWindowTextColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPointerOver" Color="{ThemeResource SystemColorWindowTextColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonBorderBrushCheckedPressed" Color="{ThemeResource SystemColorWindowTextColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundChecked" Color="{ThemeResource SystemColorHighlightTextColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPointerOver" Color="{ThemeResource SystemColorHighlightTextColor}"/>
                      <SolidColorBrush x:Key="ToggleButtonForegroundCheckedPressed" Color="{ThemeResource SystemColorHighlightTextColor}"/>
                    </ResourceDictionary>
                  </ResourceDictionary.ThemeDictionaries>
                </ResourceDictionary>
                """);
            _monitorToggle.Resources.MergedDictionaries.Add(dict);
        }
    }

    private Grid BuildFileDock(RemoteToolsPane files)
    {
        var dock = new Grid();
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(7) });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var resize = new ResizeThumb { HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTipService.SetToolTip(resize, L.Text("Drag to resize the files panel", "拖动调整文件面板高度"));
        AutomationProperties.SetName(resize, L.Text("Resize files panel", "调整文件面板高度"));
        resize.Handle.DragDelta += (_, args) => { _fileHeight = Math.Clamp(_fileHeight - args.VerticalChange, 156, Math.Max(156, _body.ActualHeight - 160)); UpdatePaneLayout(); };
        dock.Children.Add(resize);
        var header = new Grid { Padding = new Thickness(14, 0, 8, 0) };
        header.Children.Add(new TextBlock { Text = L.Text("REMOTE FILES", "远端文件") + "  ·  SFTP", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, CharacterSpacing = 50, VerticalAlignment = VerticalAlignment.Center, Opacity = .78 });
        var hide = new Button { Content = new FontIcon { Glyph = "\uE70D", FontSize = 12 }, HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)Application.Current.Resources["WorkspaceToolButtonStyle"], MinHeight = 24, Height = 24 };
        hide.Click += (_, _) => { _filesToggle.IsChecked = false; UpdatePaneLayout(); };
        ToolTipService.SetToolTip(hide, L.Text("Hide files panel", "隐藏文件面板"));
        AutomationProperties.SetName(hide, L.Text("Hide files panel", "隐藏文件面板"));
        header.Children.Add(hide);
        Grid.SetRow(header, 1); dock.Children.Add(header);
        Grid.SetRow(files, 2); dock.Children.Add(files);
        return dock;
    }

    private sealed class ResizeThumb : UserControl
    {
        public Thumb Handle { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Opacity = 0 };
        public ResizeThumb()
        {
            ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            var host = new Grid { Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) };
            var pill = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='36' Height='3' CornerRadius='2' Background='{ThemeResource WorkspaceDividerBrush}' HorizontalAlignment='Center' VerticalAlignment='Center' IsHitTestVisible='False'/>");
            host.Children.Add(pill);
            host.Children.Add(Handle);
            Content = host;
        }
    }

    private void UpdatePaneLayout()
    {
        var files = _hasTools && _filesToggle.IsChecked == true;
        var monitor = _hasTools && _monitorToggle.IsChecked == true;
        _fileDock.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        _monitorDock.Visibility = monitor ? Visibility.Visible : Visibility.Collapsed;
        var bodyHeight = Math.Max(0, ActualHeight - 74);
        _fileRow.Height = new GridLength(files ? Math.Min(_fileHeight, Math.Max(130, bodyHeight - 180)) : 0);
        _monitorColumn.Width = new GridLength(monitor ? (ActualWidth < 780 ? 212 : 244) : 0);
        var compactToolbar = ActualWidth > 0 && ActualWidth < 680;
        var disconnected = State is SessionState.Disconnected or SessionState.Faulted;
        _reconnectLabel.Visibility = compactToolbar && !disconnected ? Visibility.Collapsed : Visibility.Visible;
        _disconnectLabel.Visibility = compactToolbar ? Visibility.Collapsed : Visibility.Visible;
        _closeLabel.Visibility = disconnected && !compactToolbar ? Visibility.Visible : Visibility.Collapsed;
        _remoteTools?.SetActive(_active && files);
        _serverMonitor?.SetActive(_active && monitor);
    }

    public void SetActive(bool active)
    {
        _active = active;
        UpdatePaneLayout();
    }

    private void UpdateConnectionControls(SessionState state)
    {
        var shortStatus = state switch
        {
            SessionState.Connected => L.Text("Connected", "已连接"),
            SessionState.Connecting => L.Text("Connecting…", "连接中…"),
            SessionState.Reconnecting => L.Text("Reconnecting…", "重连中…"),
            SessionState.Faulted => L.Text("Failed", "连接失败"),
            _ => L.Text("Disconnected", "已断开")
        };
        _toolbarStatus.Text = shortStatus;
        _connectionStatus.Text = state == SessionState.Connected ? StatusText : shortStatus;
        ToolTipService.SetToolTip(_connectionStatus, StatusText);
        ToolTipService.SetToolTip(_statusPill, StatusText);

        var light = _theme == "light";
        var (dotColor, pillBg, pillBorder) = state switch
        {
            SessionState.Connected => light
                ? (Color.FromArgb(255, 14, 143, 107), Color.FromArgb(28, 14, 143, 107), Color.FromArgb(72, 14, 143, 107))
                : (Color.FromArgb(255, 52, 211, 153), Color.FromArgb(32, 52, 211, 153), Color.FromArgb(84, 52, 211, 153)),
            SessionState.Connecting or SessionState.Reconnecting => light
                ? (Color.FromArgb(255, 184, 122, 10), Color.FromArgb(28, 184, 122, 10), Color.FromArgb(72, 184, 122, 10))
                : (Color.FromArgb(255, 240, 180, 59), Color.FromArgb(32, 240, 180, 59), Color.FromArgb(84, 240, 180, 59)),
            SessionState.Faulted => light
                ? (Color.FromArgb(255, 196, 43, 62), Color.FromArgb(26, 196, 43, 62), Color.FromArgb(72, 196, 43, 62))
                : (Color.FromArgb(255, 242, 109, 125), Color.FromArgb(34, 242, 109, 125), Color.FromArgb(84, 242, 109, 125)),
            _ => light
                ? (Color.FromArgb(255, 104, 118, 134), Color.FromArgb(22, 104, 118, 134), Color.FromArgb(56, 104, 118, 134))
                : (Color.FromArgb(255, 138, 150, 166), Color.FromArgb(30, 138, 150, 166), Color.FromArgb(68, 138, 150, 166))
        };

        var dotBrush = new SolidColorBrush(dotColor);
        _connectionDot.Fill = dotBrush;
        _connectionStatus.Foreground = dotBrush;
        _toolbarDot.Fill = dotBrush;
        _toolbarStatus.Foreground = dotBrush;
        _statusPill.Background = new SolidColorBrush(pillBg);
        _statusPill.BorderBrush = new SolidColorBrush(pillBorder);

        var isConnecting = state is SessionState.Connecting or SessionState.Reconnecting;
        var canDisconnect = !_disposed && (state == SessionState.Connected || isConnecting);
        var isStopped = state is SessionState.Disconnected or SessionState.Faulted;

        _reconnectButton.IsEnabled = _reconnectAction.IsEnabled = !_disposed && !isConnecting;
        _reconnectButton.Style = (Style)Application.Current.Resources[isStopped ? "AccentButtonStyle" : "WorkspaceActionButtonStyle"];
        _reconnectLabel.Text = isStopped ? L.Text("Reconnect", "重新连接") : L.Text("Reconnect", "重连");
        _disconnectButton.Visibility = canDisconnect ? Visibility.Visible : Visibility.Collapsed;
        _disconnectButton.IsEnabled = _disconnectAction.IsEnabled = canDisconnect;
        _closeButton.Style = (Style)Application.Current.Resources[isStopped ? "WorkspaceActionButtonStyle" : "WorkspaceToolButtonStyle"];
        UpdatePaneLayout();
    }

    private async Task ReconnectFromCommandAsync()
    {
        _reconnectButton.IsEnabled = _reconnectAction.IsEnabled = false;
        try { await ReconnectAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error?.Invoke(ex.Message); }
        finally { UpdateConnectionControls(State); }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        if (_initialized)
        {
            // When TabView swaps back to an already-initialized tab, re-mount focus
            // and play a subtle transition without recreating WebView2.
            if (_active)
            {
                PlaySwitchTransition();
                FocusTerminal();
            }
            return;
        }
        _initialized = true;
        try
        {
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null,
                Path.Combine(App.Storage.CacheDirectory, "WebView2"), null);
            await _web.EnsureCoreWebView2Async(environment);
            if (_disposed) return;
            var core = _web.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping("terminal.local", Path.Combine(AppContext.BaseDirectory, "Terminal"),
                CoreWebView2HostResourceAccessKind.DenyCors);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                    uri.Scheme != "https" || uri.Host != "terminal.local" || uri.AbsolutePath != "/index.html")
                    args.Cancel = true;
            };
            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess) _ready.TrySetException(new InvalidOperationException(L.Text($"The terminal could not load: {args.WebErrorStatus}", $"终端加载失败：{args.WebErrorStatus}")));
            };
            core.ProcessFailed += (_, _) =>
            {
                _rendererFailed = true;
                _ready.TrySetException(new InvalidOperationException(L.Text("The terminal renderer stopped. Close this tab and open a new connection.", "终端渲染进程已退出。请关闭此标签后重新连接。")));
                Error?.Invoke(L.Text("The terminal renderer stopped. Close this tab and open a new connection.", "终端渲染进程已退出。请关闭此标签后重新连接。"));
                _ = DisconnectAsync();
            };
            _web.Source = new Uri("https://terminal.local/index.html");
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
            Error?.Invoke(L.Text($"The terminal could not initialize: {ex.Message}", $"终端初始化失败：{ex.Message}"));
        }
    }

    private async void OnWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || !args.Source.Equals("https://terminal.local/index.html", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var json = JsonDocument.Parse(args.WebMessageAsJson);
            var root = json.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _ready.TrySetResult();
                    SetAppearance(_fontSize, _theme);
                    ApplyPreferences(_preferences);
                    Post(new { type = "language", language = L.CurrentLanguage });
                    break;
                case "input":
                    if (_session.State == SessionState.Connected)
                        await _session.SendAsync(Convert.FromBase64String(root.GetProperty("data").GetString()!));
                    break;
                case "resize":
                    _session.Resize((uint)Math.Clamp(root.GetProperty("columns").GetInt32(), 2, 1000),
                        (uint)Math.Clamp(root.GetProperty("rows").GetInt32(), 2, 500));
                    break;
                case "copy":
                    var content = new DataPackage();
                    content.SetText(root.GetProperty("text").GetString() ?? "");
                    Clipboard.SetContent(content);
                    break;
                case "paste-request":
                    await PasteClipboardAsync();
                    break;
            }
        }
        catch (Exception ex) { Error?.Invoke(L.Text($"Terminal operation failed: {ex.Message}", $"终端操作失败：{ex.Message}")); }
    }

    public async Task ConnectAsync()
    {
        if (_rendererFailed) throw new InvalidOperationException(L.Text("The terminal renderer stopped. Close this tab and open a new connection.", "终端渲染进程已退出。请关闭此标签后重新连接。"));
        var operation = ++_operation;
        if (_trustCancellation.IsCancellationRequested)
        {
            _trustCancellation.Dispose();
            _trustCancellation = new CancellationTokenSource();
        }
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (_disposed || operation != _operation) return;
        await _session.ConnectAsync();
        if (operation == _operation) FocusTerminal();
    }

    public async Task ReconnectAsync()
    {
        var operation = ++_operation;
        _trustCancellation.Cancel();
        await _session.DisconnectAsync();
        if (!_disposed && operation == _operation) await ConnectAsync();
    }

    public async Task DisconnectAsync()
    {
        ++_operation;
        _trustCancellation.Cancel();
        _remoteTools?.SetConnectionState(SessionState.Disconnected);
        _serverMonitor?.SetConnectionState(SessionState.Disconnected);
        await _session.DisconnectAsync();
    }
    public void Clear() => Post(new { type = "clear" });
    private async Task PasteClipboardAsync()
    {
        try
        {
            if (State != SessionState.Connected) return;
            var clipboard = Clipboard.GetContent();
            if (clipboard.Contains(StandardDataFormats.Text))
                Post(new { type = "paste", text = await clipboard.GetTextAsync() });
        }
        catch (Exception ex) { Error?.Invoke(ex.Message); }
    }
    public void PlaySwitchTransition()
    {
        if (_disposed || !_uiSettings.AnimationsEnabled) return;
        _switchStoryboard?.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation { From = 0.84, To = 1.0, Duration = TimeSpan.FromMilliseconds(160), EasingFunction = ease };
        var slide = new DoubleAnimation { From = 6.0, To = 0.0, Duration = TimeSpan.FromMilliseconds(170), EasingFunction = ease };
        Storyboard.SetTarget(fade, _workspace);
        Storyboard.SetTargetProperty(fade, "Opacity");
        Storyboard.SetTarget(slide, _switchTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        _switchStoryboard = storyboard;
        storyboard.Begin();
    }

    public void FocusTerminal()
    {
        if (_disposed || !_active || !_canClaimFocus()) return;
        var generation = ++_focusGeneration;
        void ApplyFocus()
        {
            if (_disposed || !_active || generation != _focusGeneration || !_canClaimFocus()) return;
            if (_web.IsLoaded && _web.Visibility == Visibility.Visible)
            {
                _web.Focus(FocusState.Programmatic);
                Post(new { type = "focus" });
            }
        }
        ApplyFocus();
        // TabViewItem pointer release and content swapping can reclaim XAML focus
        // right after SelectionChanged. Re-apply once layout and pointer settle.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ApplyFocus();
            _ = RefocusAfterSettleAsync(generation);
        });
    }

    private async Task RefocusAfterSettleAsync(int generation)
    {
        await Task.Delay(70);
        if (_disposed || !_active || generation != _focusGeneration || !_canClaimFocus()) return;
        if (_web.IsLoaded && _web.Visibility == Visibility.Visible)
        {
            _web.Focus(FocusState.Programmatic);
            Post(new { type = "focus" });
        }
    }
    public void SetAppearance(int fontSize, string theme)
    {
        _fontSize = fontSize;
        _theme = theme;
        _web.DefaultBackgroundColor = theme == "light" ? Color.FromArgb(255, 250, 251, 253) : Color.FromArgb(255, 17, 22, 29);
        ApplyMonitorToggleAccent();
        UpdateConnectionControls(State);
        Post(new { type = "font", size = fontSize });
        Post(new { type = "theme", theme });
    }
    public void ApplyPreferences(AppPreferences preferences)
    {
        _preferences = preferences;
        Post(new { type = "preferences", scrollback = preferences.ScrollbackLines, cursorBlink = preferences.CursorBlink, copyOnSelect = preferences.CopyOnSelect });
    }

    private void Post(object message)
    {
        if (_disposed || !_ready.Task.IsCompletedSuccessfully) return;
        try { _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception ex) { App.LogException(ex); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _switchStoryboard?.Stop();
        _switchStoryboard = null;
        _trustCancellation.Cancel();
        ++_operation;
        _ready.TrySetCanceled();
        Loaded -= OnLoaded;
        var sshDispose = _session.DisposeAsync().AsTask();
        if (_remoteTools is not null) await _remoteTools.DisposeAsync();
        if (_serverMonitor is not null) await _serverMonitor.DisposeAsync();
        _remoteTools = null;
        _serverMonitor = null;
        await sshDispose;
        _web.Close();
        _trustCancellation.Dispose();
    }

#if DEBUG
    internal ServerMonitorPane.PreservationSnapshot CaptureMonitorSnapshot() =>
        (_serverMonitor ?? throw new InvalidOperationException("Missing server inspector")).CapturePreservationSnapshot();
    internal void VerifyMonitorPaused(ServerMonitorPane.PreservationSnapshot snapshot) =>
        (_serverMonitor ?? throw new InvalidOperationException("Missing server inspector")).VerifyPausedSnapshot(snapshot);
    internal Task VerifyMonitorResumedAsync(ServerMonitorPane.PreservationSnapshot snapshot) =>
        (_serverMonitor ?? throw new InvalidOperationException("Missing server inspector")).VerifyPreservedAsync(snapshot);

    internal void VerifyToolbarLifecycleControls()
    {
        if (_reconnectButton.Visibility != Visibility.Visible || _closeButton.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Session toolbar must visibly expose Reconnect and Close controls");
        var shouldShowDisconnect = State is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting;
        if ((_disconnectButton.Visibility == Visibility.Visible) != shouldShowDisconnect)
            throw new InvalidOperationException($"Disconnect button visibility mismatch for state {State}");
    }

    internal async Task VerifyNativeViewportAsync(string phase)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            UpdateLayout();
            var available = _terminalArea.ActualHeight - (_fileDock.Visibility == Visibility.Visible ? _fileDock.ActualHeight : 0);
            if (_web.ActualWidth >= 300 && _web.ActualHeight >= 150 && available > 0 && _web.ActualHeight >= available - 2)
                return;
            await Task.Delay(100);
        } while (DateTime.UtcNow < deadline);
        throw new InvalidOperationException($"The native terminal viewport is not visible during {phase}: {JsonSerializer.Serialize(InspectNativeLayout())}");
    }
    internal object InspectNativeLayout()
    {
        var workspace = (Grid)Content;
        var ancestors = new List<object>();
        for (DependencyObject? item = this; item is not null; item = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(item))
        {
            if (item is FrameworkElement element)
                ancestors.Add(new { type = item.GetType().Name, element.Name, element.ActualWidth, element.ActualHeight, horizontal = element.HorizontalAlignment.ToString(), vertical = element.VerticalAlignment.ToString(), contentVertical = (item as Control)?.VerticalContentAlignment.ToString() });
        }
        return new { paneWidth = ActualWidth, paneHeight = ActualHeight, webWidth = _web.ActualWidth, webHeight = _web.ActualHeight, workspaceHeight = workspace.ActualHeight, filesHeight = _fileDock.ActualHeight, monitorWidth = _monitorDock.ActualWidth, rows = workspace.RowDefinitions.Select(r => r.ActualHeight).ToArray(), ancestors };
    }
    internal async Task VerifyRemoteToolsAsync()
    {
        if (_remoteTools is null || _serverMonitor is null || _fileDock.Visibility != Visibility.Visible || _monitorDock.Visibility != Visibility.Visible) throw new Exception("Server information and files must be visible by default");
        await _remoteTools.VerifySmokeAsync();
        await _serverMonitor.VerifySmokeAsync();
        await VerifyNativeViewportAsync("expanded file panel");
        _filesToggle.IsChecked = false; UpdatePaneLayout();
        await VerifyNativeViewportAsync("collapsed file panel");
        _filesToggle.IsChecked = true; UpdatePaneLayout();
        _monitorToggle.IsChecked = false; UpdatePaneLayout();
        await VerifyNativeViewportAsync("hidden server inspector");
        _monitorToggle.IsChecked = true; UpdatePaneLayout();
    }
    internal async Task VerifyServerInformationAsync()
    {
        if (_serverMonitor is null) throw new Exception("Missing server inspector");
        await _serverMonitor.VerifySmokeAsync();
        await File.WriteAllTextAsync(Path.Combine(App.DataDirectory, "server-overview.json"), JsonSerializer.Serialize(_serverMonitor.InspectMonitor(), new JsonSerializerOptions { WriteIndented = true }));
    }
    internal async Task<string> InspectTerminalAsync() => JsonSerializer.Deserialize<string>(
        await _web.CoreWebView2.ExecuteScriptAsync("Array.from(document.querySelectorAll('.xterm-accessibility-tree [role=listitem]'), e => e.textContent).join('\\n')")) ?? "";
    internal async Task<string> InspectLayoutAsync() => await _web.CoreWebView2.ExecuteScriptAsync(
        "(() => { const s = document.querySelector('.xterm-screen'); const h = document.getElementById('terminal'); const sr = s?.getBoundingClientRect(); const hr = h?.getBoundingClientRect(); return JSON.stringify({ width: s?.clientWidth ?? 0, height: s?.clientHeight ?? 0, screenBottom: sr?.bottom ?? 0, hostBottom: hr?.bottom ?? 0, viewportHeight: window.innerHeight, screenRight: sr?.right ?? 0, hostRight: hr?.right ?? 0, viewportWidth: window.innerWidth, input: !!document.querySelector('.xterm-helper-textarea') }); })()");
    internal async Task VerifyKeyboardFocusAsync(string phase)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        string? lastState = null;
        while (DateTime.UtcNow < deadline)
        {
            var focused = FocusManager.GetFocusedElement(XamlRoot);
            var nativeFocused = ReferenceEquals(focused, _web);
            var domFocused = _ready.Task.IsCompletedSuccessfully &&
                await _web.CoreWebView2.ExecuteScriptAsync("document.activeElement?.classList?.contains('xterm-helper-textarea') === true") == "true";
            lastState = $"nativeFocused={nativeFocused} ({focused?.GetType().Name ?? "null"}), domFocused={domFocused}";
            if (nativeFocused && domFocused) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException($"Terminal did not acquire keyboard focus during {phase}: {lastState}");
    }
    internal async Task SendSmokeInputAsync(string text) => await _web.CoreWebView2.ExecuteScriptAsync(
        "window.chrome.webview.postMessage(" + JsonSerializer.Serialize(new { type = "input", data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) }) + ")");
#endif
}
