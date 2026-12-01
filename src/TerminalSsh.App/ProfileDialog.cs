using L = TerminalSsh.App.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TerminalSsh.Core;
using Windows.Storage.Pickers;

namespace TerminalSsh.App;

internal sealed class ProfileDialog : ContentDialog
{
    private const long MaxPrivateKeyBytes = 256 * 1024;
    private readonly TextBox _name = new() { Header = L.Text("Connection name", "连接名称"), PlaceholderText = L.Text("For example: Development server", "例如：开发服务器"), MaxLength = 80 };
    private readonly TextBox _host = new() { Header = L.Text("Host address", "主机地址"), PlaceholderText = L.Text("IP address or hostname", "IP 地址或域名") };
    private readonly NumberBox _port = new() { Header = L.Text("Port", "端口"), Value = 22, Minimum = 1, Maximum = 65535, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly TextBox _username = new() { Header = L.Text("Username", "用户名"), PlaceholderText = L.Text("For example: ubuntu", "例如：ubuntu") };
    private readonly TextBox _group = new() { Header = L.Text("Group", "分组"), Text = L.Text("Default", "默认分组") };
    private readonly ComboBox _auth = new() { Header = L.Text("Authentication", "身份验证"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ToggleSwitch _savePassword = new() { Header = L.Text("Save password in encrypted config", "加密保存密码到本地保险库"), OnContent = L.Text("Saved", "保存"), OffContent = L.Text("Ask each time", "每次连接输入") };
    private readonly PasswordBox _passwordBox = new() { Header = L.Text("SSH password", "SSH 密码"), Visibility = Visibility.Collapsed };
    private readonly TextBox _key = new() { Name = "ProfileKeyPath", Header = L.Text("Private key file path", "私钥文件路径"), PlaceholderText = L.Text("Select an OpenSSH / PEM private key", "选择 OpenSSH / PEM 私钥文件"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _importedKeyStatus = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _clearImportedKey = new() { Content = L.Text("Remove", "移除"), Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch _savePassphrase = new() { Header = L.Text("Save key passphrase in encrypted config", "加密保存私钥口令"), OnContent = L.Text("Saved", "保存"), OffContent = L.Text("Ask each time", "每次连接输入") };
    private readonly PasswordBox _passphraseBox = new() { Header = L.Text("Key passphrase (leave blank if unencrypted)", "私钥口令（未加密私钥可留空）"), Visibility = Visibility.Collapsed };
    private readonly NumberBox _keepAlive = new() { Header = L.Text("SSH keepalive interval (seconds)", "SSH 保活间隔（秒）"), Value = 20, Minimum = 5, Maximum = 300, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
    private readonly NumberBox _retryCount = new() { Header = L.Text("Reconnect attempts", "重连次数"), Value = 5, Minimum = 0, Maximum = 20, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
    private readonly ToggleSwitch _reconnect = new() { Header = L.Text("Reconnect automatically", "断线自动重连"), IsOn = true, OnContent = L.Text("Enabled", "已启用"), OffContent = L.Text("Off", "关闭") };
    private readonly ToggleSwitch _tmux = new() { Header = L.Text("Restore tmux session", "恢复 tmux 会话"), OnContent = L.Text("On", "启用"), OffContent = L.Text("Off", "关闭") };
    private readonly TextBox _tmuxName = new() { Header = L.Text("tmux session name", "tmux 会话名"), Text = "main", IsEnabled = false };
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = false };
    private readonly string _id;
    private readonly nint _hwnd;
    private readonly SavedCredential? _existingSecret;
    private string _importedKeyContent = "";
    private bool _hasImportedKey;
    private bool _updatingKeySource;
    private readonly Func<Task<string?>>? _chooseKeyPath;

    public ConnectionProfile? Profile { get; private set; }
    public SavedCredential? SecretToSave { get; private set; }
    public bool ClearSavedSecret { get; private set; }

    public ProfileDialog(nint hwnd, ConnectionProfile? existing = null, AppPreferences? defaults = null,
        SavedCredential? existingSecret = null, VaultProtectionMode protectionMode = VaultProtectionMode.Dpapi,
        Func<Task<string?>>? chooseKeyPath = null)
    {
        _hwnd = hwnd;
        _existingSecret = existingSecret;
        _chooseKeyPath = chooseKeyPath;
        _id = existing?.Id ?? Guid.NewGuid().ToString("N");
        Title = existing is null ? L.Text("New SSH connection", "新建 SSH 连接") : L.Text("Edit SSH connection", "编辑 SSH 连接");
        PrimaryButtonText = L.Text("Save connection", "保存连接");
        CloseButtonText = L.Text("Cancel", "取消");
        DefaultButton = ContentDialogButton.Primary;

        _auth.Items.Add(L.Text("Password", "密码"));
        _auth.Items.Add(L.Text("Private key", "SSH 私钥"));

        var passwordPanel = new StackPanel { Spacing = 10 };
        passwordPanel.Children.Add(_savePassword);
        passwordPanel.Children.Add(_passwordBox);

        var keyPanel = new StackPanel { Spacing = 10, Visibility = Visibility.Collapsed };
        keyPanel.Children.Add(_key);
        var keyActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var browse = new Button { Name = "ProfileBrowseKey", Content = L.Text("Browse key file…", "选择私钥路径…") };
        browse.Click += BrowseKey_Click;
        var importKey = new Button { Name = "ProfileImportKey", Content = L.Text("Import & encrypt key…", "导入并加密保存私钥…") };
        importKey.Click += ImportKey_Click;
        keyActions.Children.Add(browse);
        keyActions.Children.Add(importKey);
        keyPanel.Children.Add(keyActions);

        var importedRow = new Grid { ColumnSpacing = 8 };
        importedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        importedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        importedRow.Children.Add(_importedKeyStatus);
        Grid.SetColumn(_clearImportedKey, 1);
        _clearImportedKey.Click += (_, _) => { _importedKeyContent = ""; _hasImportedKey = false; UpdateImportedKeyUi(); };
        importedRow.Children.Add(_clearImportedKey);
        keyPanel.Children.Add(importedRow);
        keyPanel.Children.Add(_savePassphrase);
        keyPanel.Children.Add(_passphraseBox);

        _auth.SelectionChanged += (_, _) =>
        {
            var isKey = _auth.SelectedIndex == 1;
            passwordPanel.Visibility = isKey ? Visibility.Collapsed : Visibility.Visible;
            keyPanel.Visibility = isKey ? Visibility.Visible : Visibility.Collapsed;
        };
        _savePassword.Toggled += (_, _) => _passwordBox.Visibility = _savePassword.IsOn ? Visibility.Visible : Visibility.Collapsed;
        _savePassphrase.Toggled += (_, _) => _passphraseBox.Visibility = _savePassphrase.IsOn ? Visibility.Visible : Visibility.Collapsed;
        _auth.SelectedIndex = 0;
        _tmux.Toggled += (_, _) => _tmuxName.IsEnabled = _tmux.IsOn;
        _key.TextChanged += (_, _) =>
        {
            if (!_updatingKeySource && !string.IsNullOrWhiteSpace(_key.Text) && _hasImportedKey) UseFileKey(_key.Text);
        };

        var vaultNote = new TextBlock
        {
            Text = protectionMode == VaultProtectionMode.Passphrase
                ? L.Text("Protected with AES-256-GCM + Master Password. Host, username, key and saved secrets stay encrypted on disk.",
                    "已启用 AES-256-GCM + 主密码加密，主机、用户名、私钥及已保存密码均以密文落盘。")
                : L.Text("Encrypted on disk with AES-256-GCM (Windows DPAPI). Set a Master Password in Settings → Storage & data to also block other local apps.",
                    "配置文件与已保存凭据使用 AES-256-GCM（Windows DPAPI）加密落盘。可在「设置 → 存储与数据」设置主密码以隔离本机其他程序。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = .72
        };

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
        resilience.Children.Add(_tmux);
        resilience.Children.Add(_tmuxName);
        resilience.Children.Add(new TextBlock { Text = L.Text("Requires tmux on the remote Linux or Unix host. Reconnecting creates a new SSH connection; tmux keeps the remote session running.", "tmux 适用于已安装 tmux 的 Linux / Unix 主机。断线重连会创建新 SSH 连接，只有 tmux 能继续保留远端会话。"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        var advanced = new Expander { Header = L.Text("Keepalive and session recovery", "连接保活与会话恢复"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = resilience };

        var panel = new StackPanel { Spacing = 14, MinWidth = 420, MaxWidth = 500 };
        foreach (var child in new UIElement[] { _error, _name, address, _username, _group, _auth, passwordPanel, keyPanel, vaultNote, advanced })
            panel.Children.Add(child);
        Content = new ScrollViewer { Content = panel, MaxHeight = 600, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) };

        if (existing is not null)
        {
            _name.Text = existing.Name; _host.Text = existing.Host; _port.Value = existing.Port;
            _username.Text = existing.Username; _group.Text = existing.Group;
            _auth.SelectedIndex = existing.Authentication == AuthenticationKind.PrivateKey ? 1 : 0;
            _key.Text = existing.PrivateKeyPath; _keepAlive.Value = existing.KeepAliveSeconds;
            _reconnect.IsOn = existing.AutoReconnect; _retryCount.Value = existing.ReconnectAttempts;
            _tmux.IsOn = existing.UseTmux; _tmuxName.Text = existing.TmuxSession;

            var hasSavedPassword = !string.IsNullOrEmpty(existingSecret?.Password);
            var hasSavedPassphrase = !string.IsNullOrEmpty(existingSecret?.KeyPassphrase);
            _hasImportedKey = !string.IsNullOrEmpty(existingSecret?.PrivateKeyContent) || existing.HasVaultPrivateKey;
            _importedKeyContent = existingSecret?.PrivateKeyContent ?? "";
            if (!string.IsNullOrEmpty(_importedKeyContent)) UseImportedKey(_importedKeyContent);

            _savePassword.IsOn = hasSavedPassword;
            _passwordBox.PlaceholderText = hasSavedPassword
                ? L.Text("Saved in encrypted vault — leave blank to keep", "已加密保存，留空则保持不变")
                : L.Text("Enter SSH password", "输入 SSH 密码");

            _savePassphrase.IsOn = hasSavedPassphrase;
            _passphraseBox.PlaceholderText = hasSavedPassphrase
                ? L.Text("Saved in encrypted vault — leave blank to keep", "已加密保存，留空则保持不变")
                : L.Text("Enter key passphrase", "输入私钥口令");
        }
        else
        {
            _passwordBox.PlaceholderText = L.Text("Enter SSH password", "输入 SSH 密码");
            _passphraseBox.PlaceholderText = L.Text("Enter key passphrase", "输入私钥口令");
            if (defaults is not null)
            {
                _keepAlive.Value = defaults.DefaultKeepAliveSeconds;
                _reconnect.IsOn = defaults.DefaultAutoReconnect;
                _retryCount.Value = defaults.DefaultReconnectAttempts;
            }
        }
        UpdateImportedKeyUi();
        PrimaryButtonClick += OnSave;
    }

    private void UpdateImportedKeyUi()
    {
        if (_hasImportedKey)
        {
            _importedKeyStatus.Text = L.Text("Private key content is stored encrypted inside the local vault.", "私钥内容已加密存入本机安全保险库（无需保留明文路径）。");
            _importedKeyStatus.Visibility = Visibility.Visible;
            _clearImportedKey.Visibility = Visibility.Visible;
        }
        else
        {
            _importedKeyStatus.Text = "";
            _importedKeyStatus.Visibility = Visibility.Collapsed;
            _clearImportedKey.Visibility = Visibility.Collapsed;
        }
    }

#if DEBUG
    // Dialog content can contain other controls with a "CloseButton" template
    // part. Resolve commands in this dialog's template namescope for UI smoke.
    internal Button? GetCommandButtonForSmoke(string name) => GetTemplateChild(name) as Button;
    internal object InspectKeySourceForSmoke() => new
    {
        authentication = _auth.SelectedIndex == 1 ? "PrivateKey" : "Password",
        pathPresent = !string.IsNullOrWhiteSpace(_key.Text),
        hasImportedKey = _hasImportedKey,
        importedContentPresent = !string.IsNullOrEmpty(_importedKeyContent),
        savePassphrase = _savePassphrase.IsOn,
        passphraseInputPresent = !string.IsNullOrEmpty(_passphraseBox.Password),
        existingPassphrasePresent = !string.IsNullOrEmpty(_existingSecret?.KeyPassphrase)
    };
#endif

    private void UseFileKey(string path)
    {
        _updatingKeySource = true;
        try
        {
            _importedKeyContent = "";
            _hasImportedKey = false;
            _key.Text = path;
            UpdateImportedKeyUi();
        }
        finally { _updatingKeySource = false; }
    }

    private void UseImportedKey(string content)
    {
        _updatingKeySource = true;
        try
        {
            _importedKeyContent = content;
            _hasImportedKey = true;
            _key.Text = "";
            UpdateImportedKeyUi();
        }
        finally { _updatingKeySource = false; }
    }

    private async Task<string?> ChooseKeyPathAsync()
    {
        if (_chooseKeyPath is not null) return await _chooseKeyPath();
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await ChooseKeyPathAsync();
            if (path is not null) UseFileKey(path);
        }
        catch (Exception ex) { _error.Message = ex.Message; _error.IsOpen = true; }
    }

    private async void ImportKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await ChooseKeyPathAsync();
            if (path is null) return;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxPrivateKeyBytes)
            {
                _error.Message = L.Text("Choose a valid OpenSSH or PEM private key file (under 256 KB).", "请选择有效的 OpenSSH / PEM 私钥文件（小于 256 KB）。");
                _error.IsOpen = true;
                return;
            }
            var content = await File.ReadAllTextAsync(path);
            if (!content.Contains("PRIVATE KEY", StringComparison.Ordinal))
            {
                _error.Message = L.Text("The selected file does not appear to be an OpenSSH or PEM private key.", "所选文件看起来不是有效的 OpenSSH / PEM 私钥。");
                _error.IsOpen = true;
                return;
            }
            UseImportedKey(content);
            _error.IsOpen = false;
        }
        catch (Exception ex) { _error.Message = ex.Message; _error.IsOpen = true; }
    }

    private void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var authKind = _auth.SelectedIndex == 1 ? AuthenticationKind.PrivateKey : AuthenticationKind.Password;
        // TextChanged can still be queued when Save is invoked. Resolve from the
        // latest visible source as well, so a typed path cannot save the old key.
        if (authKind == AuthenticationKind.PrivateKey && !string.IsNullOrWhiteSpace(_key.Text)) UseFileKey(_key.Text);
        var effectivePassword = "";
        var effectivePassphrase = "";
        var effectiveKeyContent = "";

        if (authKind == AuthenticationKind.Password)
        {
            if (_savePassword.IsOn)
            {
                effectivePassword = !string.IsNullOrEmpty(_passwordBox.Password)
                    ? _passwordBox.Password
                    : _existingSecret?.Password ?? "";
                if (string.IsNullOrEmpty(effectivePassword))
                {
                    _error.Message = L.Text("Enter a password to save, or turn off saved password.", "请输入要保存的密码，或关闭“加密保存密码”。");
                    _error.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
            }
        }
        else
        {
            if (_hasImportedKey)
            {
                effectiveKeyContent = !string.IsNullOrEmpty(_importedKeyContent)
                    ? _importedKeyContent
                    : _existingSecret?.PrivateKeyContent ?? "";
            }
            if (_savePassphrase.IsOn)
            {
                effectivePassphrase = !string.IsNullOrEmpty(_passphraseBox.Password)
                    ? _passphraseBox.Password
                    : _existingSecret?.KeyPassphrase ?? "";
            }
        }

        var secret = new SavedCredential(effectivePassword, effectivePassphrase, effectiveKeyContent);
        var hasVaultKey = authKind == AuthenticationKind.PrivateKey && !string.IsNullOrEmpty(effectiveKeyContent);

        Profile = new ConnectionProfile
        {
            Id = _id,
            Name = _name.Text.Trim(),
            Host = _host.Text.Trim(),
            Port = double.IsFinite(_port.Value) ? (int)_port.Value : 0,
            Username = _username.Text.Trim(),
            Group = string.IsNullOrWhiteSpace(_group.Text) ? L.Text("Default", "默认分组") : _group.Text.Trim(),
            Authentication = authKind,
            PrivateKeyPath = hasVaultKey ? "" : _key.Text.Trim(),
            HasVaultPrivateKey = hasVaultKey,
            HasSavedCredential = secret.HasAnySecret,
            KeepAliveSeconds = double.IsFinite(_keepAlive.Value) ? (int)_keepAlive.Value : 0,
            AutoReconnect = _reconnect.IsOn,
            ReconnectAttempts = double.IsFinite(_retryCount.Value) ? (int)_retryCount.Value : -1,
            UseTmux = _tmux.IsOn,
            TmuxSession = _tmuxName.Text.Trim()
        };

        var error = Profile.Validate();
        if (error is not null)
        {
            _error.Message = error;
            _error.IsOpen = true;
            args.Cancel = true;
            return;
        }

        if (secret.HasAnySecret)
        {
            SecretToSave = secret;
            ClearSavedSecret = false;
        }
        else
        {
            SecretToSave = null;
            ClearSavedSecret = true;
        }
        _passwordBox.Password = "";
        _passphraseBox.Password = "";
    }
}
