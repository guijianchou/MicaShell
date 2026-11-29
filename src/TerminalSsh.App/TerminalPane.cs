using L = TerminalSsh.App.Localization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using TerminalSsh.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace TerminalSsh.App;

internal sealed class TerminalPane : UserControl, IAsyncDisposable
{
    private readonly WebView2 _web = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SshSession _session;
    private CancellationTokenSource _trustCancellation = new();
    private readonly Grid _workspace = new();
    private readonly Grid _terminalArea = new();
    private readonly Grid _body = new();
    private readonly Border _fileDock = new();
    private readonly Border _monitorDock = new();
    private readonly RowDefinition _fileRow = new();
    private readonly ColumnDefinition _monitorColumn = new();
    private readonly ToggleButton _filesToggle = new();
    private readonly ToggleButton _monitorToggle = new();
    private readonly TextBlock _connectionStatus = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _connectionDot = new() { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly MenuFlyoutItem _reconnectAction = new(), _disconnectAction = new();
    private readonly Button _reconnectButton = new();
    private ServerMonitorPane? _serverMonitor;
    private RemoteToolsPane? _remoteTools;
    private bool _active = true;
    private double _fileHeight = 244;
    private bool _hasTools;
    private bool _initialized;
    private bool _disposed;
    private bool _rendererFailed;
    private int _operation;
    private int _fontSize = 14;
    private string _theme = "dark";
    private AppPreferences _preferences = new();
    public ConnectionProfile Profile { get; }
    public SessionState State => _session.State;
    public string StatusText { get; private set; } = L.Text("Preparing terminal…", "正在准备终端…");
    public event Action<SessionState, string>? StatusChanged;
    public event Action<string>? Error;

    public TerminalPane(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, CancellationToken, Task<HostKeyDecision>> confirmHostKey,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>>? showDialog = null)
    {
        Profile = profile;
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
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
        _workspace.Children.Add(BuildSessionToolbar());
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _monitorColumn.Width = new GridLength(_hasTools ? 232 : 0);
        _body.ColumnDefinitions.Add(_monitorColumn);
        _terminalArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _terminalArea.RowDefinitions.Add(_fileRow);
        _terminalArea.Children.Add(_web);
        _body.Children.Add(_terminalArea);
        if (showDialog is not null)
        {
            _remoteTools = new RemoteToolsPane(profile, credentials, knownHosts, ConfirmTabHostKeyAsync, showDialog);
            _serverMonitor = new ServerMonitorPane(profile, credentials, knownHosts, ConfirmTabHostKeyAsync);
            _fileDock.Child = BuildFileDock(_remoteTools);
            _fileDock.BorderThickness = new Thickness(0, 1, 0, 0);
            _fileDock.BorderBrush = ResourceBrush("WorkspaceDividerBrush");
            _fileDock.Background = ResourceBrush("WorkspaceSurfaceBrush");
            Grid.SetRow(_fileDock, 1);
            _terminalArea.Children.Add(_fileDock);
            _monitorDock.Child = _serverMonitor;
            _monitorDock.BorderThickness = new Thickness(1, 0, 0, 0);
            _monitorDock.BorderBrush = ResourceBrush("WorkspaceDividerBrush");
            _monitorDock.Background = ResourceBrush("WorkspaceSurfaceBrush");
            Grid.SetColumn(_monitorDock, 1);
            _body.Children.Add(_monitorDock);
        }
        Grid.SetRow(_body, 1);
        _workspace.Children.Add(_body);
        var footer = new Grid { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(_connectionDot);
        Grid.SetColumn(_connectionStatus, 1); footer.Children.Add(_connectionStatus);
        var protocol = new TextBlock { Text = profile.UseTmux ? $"SSH 2 · tmux / {profile.TmuxSession}" : $"SSH 2 · UTF-8 · {L.Text("Keepalive", "保活")} {profile.KeepAliveSeconds}s", FontSize = 11, Opacity = .65, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(protocol, 2); footer.Children.Add(protocol);
        var footerBorder = new Border { Child = footer, BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = ResourceBrush("WorkspaceDividerBrush") };
        Grid.SetRow(footerBorder, 2); _workspace.Children.Add(footerBorder);
        Content = _workspace;
        SizeChanged += (_, _) => UpdatePaneLayout();
        _filesToggle.IsChecked = _monitorToggle.IsChecked = _hasTools;
        UpdatePaneLayout();
        _web.DefaultBackgroundColor = Color.FromArgb(255, 17, 20, 24);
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
        ActualThemeChanged += (_, _) => UpdateSurfaceTheme();
        UpdateConnectionControls(SessionState.Disconnected);
    }

    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];

    private Grid BuildSessionToolbar()
    {
        var toolbar = new Grid { Padding = new Thickness(12, 5, 8, 5), ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var endpoint = new TextBlock { Text = $"{Profile.Username}@{Profile.Host}:{Profile.Port}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .8 };
        ToolTipService.SetToolTip(endpoint, endpoint.Text);
        toolbar.Children.Add(endpoint);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        ConfigureToggle(_filesToggle, "\uE8B7", L.Text("Files", "文件"), L.Text("Show or hide remote files", "显示或隐藏远端文件"));
        ConfigureToggle(_monitorToggle, "\uE9D9", L.Text("Server", "服务器"), L.Text("Show or hide server information", "显示或隐藏服务器信息"));
        _filesToggle.Click += (_, _) => UpdatePaneLayout();
        _monitorToggle.Click += (_, _) => UpdatePaneLayout();
        commands.Children.Add(_filesToggle);
        commands.Children.Add(_monitorToggle);
        _reconnectButton.Style = (Style)Application.Current.Resources["WorkspaceToolButtonStyle"];
        _reconnectButton.Content = new FontIcon { Glyph = "\uE72C", FontSize = 14 };
        ToolTipService.SetToolTip(_reconnectButton, L.Text("Reconnect", "重新连接"));
        AutomationProperties.SetName(_reconnectButton, L.Text("Reconnect", "重新连接"));
        _reconnectButton.Click += async (_, _) => await ReconnectFromCommandAsync();
        commands.Children.Add(_reconnectButton);
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Style = (Style)Application.Current.Resources["WorkspaceToolButtonStyle"] };
        ToolTipService.SetToolTip(more, L.Text("Session actions", "会话操作"));
        AutomationProperties.SetName(more, L.Text("Session actions", "会话操作"));
        var menu = new MenuFlyout();
        var clear = new MenuFlyoutItem { Text = L.Text("Clear terminal", "清空终端"), Icon = new FontIcon { Glyph = "\uE75C" } };
        clear.Click += (_, _) => Clear();
        menu.Items.Add(clear);
        menu.Items.Add(new MenuFlyoutSeparator());
        _reconnectAction.Text = L.Text("Reconnect", "重新连接");
        _reconnectAction.Icon = new FontIcon { Glyph = "\uE72C" };
        _reconnectAction.Click += async (_, _) => await ReconnectFromCommandAsync();
        menu.Items.Add(_reconnectAction);
        _disconnectAction.Text = L.Text("Disconnect", "断开连接");
        _disconnectAction.Icon = new FontIcon { Glyph = "\uE71A" };
        _disconnectAction.Click += async (_, _) =>
        {
            try { await DisconnectAsync(); }
            catch (Exception ex) { Error?.Invoke(ex.Message); }
        };
        menu.Items.Add(_disconnectAction);
        more.Flyout = menu;
        commands.Children.Add(more);
        Grid.SetColumn(commands, 1); toolbar.Children.Add(commands);
        return toolbar;
    }

    private void ConfigureToggle(ToggleButton toggle, string glyph, string label, string tooltip)
    {
        toggle.Style = (Style)Application.Current.Resources["WorkspaceToggleButtonStyle"];
        toggle.Visibility = _hasTools ? Visibility.Visible : Visibility.Collapsed;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        content.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        toggle.Content = content;
        ToolTipService.SetToolTip(toggle, tooltip);
        AutomationProperties.SetName(toggle, tooltip);
    }

    private Grid BuildFileDock(RemoteToolsPane files)
    {
        var dock = new Grid();
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var resize = new ResizeThumb { HorizontalAlignment = HorizontalAlignment.Stretch, Background = ResourceBrush("WorkspaceDividerBrush") };
        ToolTipService.SetToolTip(resize, L.Text("Drag to resize the files panel", "拖动调整文件面板高度"));
        AutomationProperties.SetName(resize, L.Text("Resize files panel", "调整文件面板高度"));
        resize.Handle.DragDelta += (_, args) => { _fileHeight = Math.Clamp(_fileHeight - args.VerticalChange, 160, Math.Max(160, _body.ActualHeight - 150)); UpdatePaneLayout(); };
        dock.Children.Add(resize);
        var header = new Grid { Padding = new Thickness(12, 0, 8, 0) };
        header.Children.Add(new TextBlock { Text = L.Text("REMOTE FILES", "远端文件") + "  ·  SFTP", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, CharacterSpacing = 50, VerticalAlignment = VerticalAlignment.Center, Opacity = .8 });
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
        public Thumb Handle { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        public ResizeThumb()
        {
            ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            Content = Handle;
        }
    }

    private void UpdatePaneLayout()
    {
        var files = _hasTools && _filesToggle.IsChecked == true;
        var monitor = _hasTools && _monitorToggle.IsChecked == true;
        _fileDock.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        _monitorDock.Visibility = monitor ? Visibility.Visible : Visibility.Collapsed;
        var bodyHeight = Math.Max(0, ActualHeight - 68);
        _fileRow.Height = new GridLength(files ? Math.Min(_fileHeight, Math.Max(130, bodyHeight - 180)) : 0);
        _monitorColumn.Width = new GridLength(monitor ? (ActualWidth < 800 ? 208 : 232) : 0);
        _remoteTools?.SetActive(_active && files);
        _serverMonitor?.SetActive(_active && monitor);
    }

    public void SetActive(bool active)
    {
        _active = active;
        UpdatePaneLayout();
    }

    private void UpdateSurfaceTheme()
    {
        // C#-built surfaces need to refresh resolved theme brushes explicitly.
        var light = ActualTheme == ElementTheme.Light;
        var surface = new SolidColorBrush(light ? Color.FromArgb(255, 245, 247, 250) : Color.FromArgb(255, 32, 36, 42));
        var divider = new SolidColorBrush(light ? Color.FromArgb(255, 223, 228, 234) : Color.FromArgb(255, 52, 58, 66));
        _fileDock.Background = _monitorDock.Background = surface;
        _fileDock.BorderBrush = _monitorDock.BorderBrush = divider;
    }

    private void UpdateConnectionControls(SessionState state)
    {
        _connectionStatus.Text = state switch
        {
            SessionState.Connected => L.Text("Connected", "已连接"),
            SessionState.Connecting => L.Text("Connecting…", "正在连接…"),
            SessionState.Reconnecting => L.Text("Reconnecting…", "正在重连…"),
            SessionState.Faulted => L.Text("Connection failed", "连接失败"),
            _ => L.Text("Disconnected", "已断开")
        };
        ToolTipService.SetToolTip(_connectionStatus, StatusText);
        _connectionDot.Fill = new SolidColorBrush(state == SessionState.Connected ? Color.FromArgb(255, 32, 165, 125) : state is SessionState.Connecting or SessionState.Reconnecting ? Color.FromArgb(255, 205, 146, 45) : Color.FromArgb(255, 136, 145, 156));
        _reconnectButton.IsEnabled = _reconnectAction.IsEnabled = !_disposed && state is not (SessionState.Connecting or SessionState.Reconnecting);
        _disconnectAction.IsEnabled = !_disposed && state is SessionState.Connected or SessionState.Connecting or SessionState.Reconnecting;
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
        if (_initialized || _disposed) return;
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
                    var clipboard = Clipboard.GetContent();
                    if (clipboard.Contains(StandardDataFormats.Text))
                        Post(new { type = "paste", text = await clipboard.GetTextAsync() });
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
        if (operation == _operation) Post(new { type = "focus" });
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
    public void FocusTerminal() => Post(new { type = "focus" });
    public void SetAppearance(int fontSize, string theme)
    {
        _fontSize = fontSize;
        _theme = theme;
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
        "JSON.stringify({width:document.querySelector('.xterm-screen')?.clientWidth,height:document.querySelector('.xterm-screen')?.clientHeight,input:!!document.querySelector('.xterm-helper-textarea')})");
    internal async Task SendSmokeInputAsync(string text) => await _web.CoreWebView2.ExecuteScriptAsync(
        "window.chrome.webview.postMessage(" + JsonSerializer.Serialize(new { type = "input", data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) }) + ")");
#endif
}
