using L = TerminalSsh.App.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TerminalSsh.Core;
using Windows.Storage.Pickers;

namespace TerminalSsh.App;

internal sealed class ProfileDialog : ContentDialog
{
    private readonly TextBox _name = new() { Header = L.Text("Connection name", "连接名称"), PlaceholderText = L.Text("For example: Development server", "例如：开发服务器"), MaxLength = 80 };
    private readonly TextBox _host = new() { Header = L.Text("Host address", "主机地址"), PlaceholderText = L.Text("IP address or hostname", "IP 地址或域名") };
    private readonly NumberBox _port = new() { Header = L.Text("Port", "端口"), Value = 22, Minimum = 1, Maximum = 65535, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly TextBox _username = new() { Header = L.Text("Username", "用户名"), PlaceholderText = L.Text("For example: ubuntu", "例如：ubuntu") };
    private readonly TextBox _group = new() { Header = L.Text("Group", "分组"), Text = L.Text("Default", "默认分组") };
    private readonly ComboBox _auth = new() { Header = L.Text("Authentication", "身份验证"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _key = new() { Header = L.Text("Private key file", "私钥文件"), PlaceholderText = L.Text("Select an OpenSSH / PEM private key", "选择 OpenSSH / PEM 私钥"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly NumberBox _keepAlive = new() { Header = L.Text("SSH keepalive interval (seconds)", "SSH 保活间隔（秒）"), Value = 20, Minimum = 5, Maximum = 300, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
    private readonly NumberBox _retryCount = new() { Header = L.Text("Reconnect attempts", "重连次数"), Value = 5, Minimum = 0, Maximum = 20, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
    private readonly ToggleSwitch _reconnect = new() { Header = L.Text("Reconnect automatically", "断线自动重连"), IsOn = true, OnContent = L.Text("Up to 5 retries", "最多重试 5 次"), OffContent = L.Text("Off", "关闭") };
    private readonly ToggleSwitch _tmux = new() { Header = L.Text("Restore tmux session", "恢复 tmux 会话"), OnContent = L.Text("On", "启用"), OffContent = L.Text("Off", "关闭") };
    private readonly TextBox _tmuxName = new() { Header = L.Text("tmux session name", "tmux 会话名"), Text = "main", IsEnabled = false };
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = false };
    private readonly string _id;
    private readonly nint _hwnd;
    public ConnectionProfile? Profile { get; private set; }

    public ProfileDialog(nint hwnd, ConnectionProfile? existing = null, AppPreferences? defaults = null)
    {
        _hwnd = hwnd;
        _id = existing?.Id ?? Guid.NewGuid().ToString("N");
        Title = existing is null ? L.Text("New SSH connection", "新建 SSH 连接") : L.Text("Edit SSH connection", "编辑 SSH 连接");
        PrimaryButtonText = L.Text("Save connection", "保存连接");
        CloseButtonText = L.Text("Cancel", "取消");
        DefaultButton = ContentDialogButton.Primary;
        _auth.Items.Add(L.Text("Password", "密码"));
        _auth.Items.Add(L.Text("Private key file", "私钥文件"));
        var keyPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        keyPanel.Children.Add(_key);
        var browse = new Button { Content = L.Text("Browse for a private key…", "浏览私钥文件…") };
        browse.Click += BrowseKey_Click;
        keyPanel.Children.Add(browse);
        _auth.SelectionChanged += (_, _) => keyPanel.Visibility = _auth.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _auth.SelectedIndex = 0;
        _tmux.Toggled += (_, _) => _tmuxName.IsEnabled = _tmux.IsOn;
        var address = new Grid { ColumnSpacing = 12 };
        address.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        address.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        address.Children.Add(_host);
        Grid.SetColumn(_port, 1);
        address.Children.Add(_port);
        var resilience = new StackPanel { Spacing = 14 };
        resilience.Children.Add(_keepAlive);
        resilience.Children.Add(_reconnect);
        resilience.Children.Add(_retryCount);
        _reconnect.OnContent = L.Text("Enabled", "已启用");
        resilience.Children.Add(_tmux);
        resilience.Children.Add(_tmuxName);
        resilience.Children.Add(new TextBlock { Text = L.Text("Requires tmux on the remote Linux or Unix host. Reconnecting creates a new SSH connection; tmux keeps the remote session running.", "tmux 适用于已安装 tmux 的 Linux / Unix 主机。断线重连会创建新 SSH 连接，只有 tmux 能继续保留远端会话。"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        var advanced = new Expander { Header = L.Text("Keepalive and session recovery", "连接保活与会话恢复"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = resilience };
        var panel = new StackPanel { Spacing = 14, MinWidth = 400, MaxWidth = 480 };
        foreach (var child in new UIElement[] { _error, _name, address, _username, _group, _auth, keyPanel, advanced }) panel.Children.Add(child);
        Content = new ScrollViewer { Content = panel, MaxHeight = 580, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) };
        if (existing is not null)
        {
            _name.Text = existing.Name; _host.Text = existing.Host; _port.Value = existing.Port;
            _username.Text = existing.Username; _group.Text = existing.Group;
            _auth.SelectedIndex = existing.Authentication == AuthenticationKind.PrivateKey ? 1 : 0;
            _key.Text = existing.PrivateKeyPath; _keepAlive.Value = existing.KeepAliveSeconds;
            _reconnect.IsOn = existing.AutoReconnect; _retryCount.Value = existing.ReconnectAttempts; _tmux.IsOn = existing.UseTmux; _tmuxName.Text = existing.TmuxSession;
        }
        else if (defaults is not null)
        {
            _keepAlive.Value = defaults.DefaultKeepAliveSeconds;
            _reconnect.IsOn = defaults.DefaultAutoReconnect;
            _retryCount.Value = defaults.DefaultReconnectAttempts;
        }
        PrimaryButtonClick += OnSave;
    }

    private async void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add("*");
            var file = await picker.PickSingleFileAsync();
            if (file is not null) _key.Text = file.Path;
        }
        catch (Exception ex) { _error.Message = ex.Message; _error.IsOpen = true; }
    }

    private void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Profile = new ConnectionProfile
        {
            Id = _id, Name = _name.Text.Trim(), Host = _host.Text.Trim(), Port = double.IsFinite(_port.Value) ? (int)_port.Value : 0,
            Username = _username.Text.Trim(), Group = string.IsNullOrWhiteSpace(_group.Text) ? L.Text("Default", "默认分组") : _group.Text.Trim(),
            Authentication = _auth.SelectedIndex == 1 ? AuthenticationKind.PrivateKey : AuthenticationKind.Password,
            PrivateKeyPath = _key.Text.Trim(), KeepAliveSeconds = double.IsFinite(_keepAlive.Value) ? (int)_keepAlive.Value : 0,
            AutoReconnect = _reconnect.IsOn, ReconnectAttempts = double.IsFinite(_retryCount.Value) ? (int)_retryCount.Value : -1, UseTmux = _tmux.IsOn, TmuxSession = _tmuxName.Text.Trim()
        };
        var error = Profile.Validate();
        if (error is not null) { _error.Message = error; _error.IsOpen = true; args.Cancel = true; }
    }
}
