using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TerminalSsh.Core;
using Windows.Storage.Pickers;
using Windows.System;

namespace TerminalSsh.App;

/// <summary>A compact SFTP dock whose connection follows its owning SSH terminal.</summary>
internal sealed class RemoteToolsPane : UserControl, IAsyncDisposable
{
    private Func<RemoteWorkspaceService>? _createRemote;
    private RemoteWorkspaceService _remote;
    private readonly Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> _showDialog;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _connectionLifetime = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private IReadOnlyList<FileRow> _files = [];
    private readonly ListView _list;
    private readonly TextBox _path;
    private readonly Button _up, _home, _refresh, _upload, _newFolder, _download, _more, _cancel;
    private readonly TextBlock _footer, _emptyTitle, _emptyDetail, _selection;
    private readonly FrameworkElement _empty;
    private readonly FontIcon _statusIcon;
    private readonly ProgressRing _progress;
    private readonly List<MenuFlyout> _openMenus = [];
    private CancellationTokenSource? _activeOperation;
    private Task _resetTask = Task.CompletedTask;
    private SessionState _connectionState;
    private bool _connected, _busy, _disposed, _active = true, _loaded, _hasListing, _autoLoadAttempted, _autoLoadPending;
    private int _generation;
    private string _currentPath = "/";
    private string? _lastError;
    private static string T(string english, string chinese) => Localization.Text(english, chinese);

    public RemoteToolsPane(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirmHostKey,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog,
        RemoteUploadCleanupLedger? uploadCleanup = null)
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        var cleanup = uploadCleanup ?? new RemoteUploadCleanupLedger();
        _createRemote = () => new RemoteWorkspaceService(profile, credentials, knownHosts, confirmHostKey, cleanup);
        _remote = _createRemote();
        _showDialog = showDialog;
        var root = (Grid)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                  xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                  Padding="12,6,12,4" RowSpacing="3" Background="Transparent">
              <Grid.RowDefinitions>
                <RowDefinition Height="32"/><RowDefinition Height="32"/><RowDefinition Height="24"/>
                <RowDefinition Height="*"/><RowDefinition Height="23"/>
              </Grid.RowDefinitions>
              <Grid ColumnSpacing="4">
                <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                <Button x:Name="Up" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="6" Width="30"><FontIcon Glyph="&#xE74A;" FontSize="14"/></Button>
                <Button x:Name="Home" Grid.Column="1" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="6" Width="30"><FontIcon Glyph="&#xE80F;" FontSize="14"/></Button>
                <TextBox x:Name="Path" Grid.Column="2" PlaceholderText="/" MinWidth="100" MinHeight="30" Padding="8,3" FontSize="12" VerticalContentAlignment="Center" FontFamily="Cascadia Mono, Consolas"/>
                <Button x:Name="Refresh" Grid.Column="3" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="6" Width="30"><FontIcon Glyph="&#xE72C;" FontSize="14"/></Button>
              </Grid>
              <Grid Grid.Row="1">
                <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                <Button x:Name="Upload" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="8,4"/>
                <Button x:Name="NewFolder" Grid.Column="1" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="8,4"/>
                <TextBlock x:Name="Selection" Grid.Column="2" Margin="8,0" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" HorizontalAlignment="Right"/>
                <Button x:Name="Download" Grid.Column="3" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="6" Width="30"><FontIcon Glyph="&#xE896;" FontSize="14"/></Button>
                <Button x:Name="More" Grid.Column="4" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="6" Width="30"><FontIcon Glyph="&#xE712;" FontSize="14"/></Button>
              </Grid>
              <Border Grid.Row="2" BorderBrush="{ThemeResource WorkspaceDividerBrush}" BorderThickness="0,0,0,1" Padding="8,0,20,3">
                <Grid ColumnSpacing="12"><Grid.ColumnDefinitions><ColumnDefinition Width="*" MinWidth="100"/><ColumnDefinition Width="72"/><ColumnDefinition Width="130"/></Grid.ColumnDefinitions>
                  <TextBlock x:Name="NameHeading" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" VerticalAlignment="Center"/>
                  <TextBlock x:Name="SizeHeading" Grid.Column="1" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" VerticalAlignment="Center"/>
                  <TextBlock x:Name="ModifiedHeading" Grid.Column="2" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" VerticalAlignment="Center"/>
                </Grid>
              </Border>
              <Grid Grid.Row="3">
                <ListView x:Name="Files" SelectionMode="Single" ScrollViewer.HorizontalScrollMode="Disabled" ScrollViewer.HorizontalScrollBarVisibility="Disabled"/>
                <StackPanel x:Name="Empty" VerticalAlignment="Center" HorizontalAlignment="Center" Spacing="3" IsHitTestVisible="False" Margin="12,2">
                  <TextBlock x:Name="EmptyTitle" FontSize="12" HorizontalAlignment="Center"/>
                  <TextBlock x:Name="EmptyDetail" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" TextWrapping="Wrap" TextAlignment="Center" MaxWidth="420"/>
                </StackPanel>
              </Grid>
              <Grid Grid.Row="4" ColumnSpacing="7" BorderBrush="{ThemeResource WorkspaceDividerBrush}" BorderThickness="0,1,0,0" Padding="2,3,0,0">
                <Grid.ColumnDefinitions><ColumnDefinition Width="16"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                <FontIcon x:Name="StatusIcon" Glyph="&#xE946;" FontSize="12" Foreground="{ThemeResource WorkspaceMutedBrush}"/>
                <ProgressRing x:Name="Progress" Width="14" Height="14" IsActive="False" Visibility="Collapsed"/>
                <TextBlock x:Name="Footer" Grid.Column="1" FontSize="11" Foreground="{ThemeResource WorkspaceMutedBrush}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
                <Button x:Name="Cancel" Grid.Column="2" Style="{StaticResource WorkspaceToolButtonStyle}" Padding="4,0" MinWidth="22" MinHeight="18" Visibility="Collapsed"><FontIcon Glyph="&#xE711;" FontSize="10"/></Button>
              </Grid>
            </Grid>
            """);
        _list = (ListView)root.FindName("Files");
        _path = (TextBox)root.FindName("Path");
        _up = (Button)root.FindName("Up"); _home = (Button)root.FindName("Home"); _refresh = (Button)root.FindName("Refresh");
        _upload = (Button)root.FindName("Upload"); _newFolder = (Button)root.FindName("NewFolder");
        _download = (Button)root.FindName("Download"); _more = (Button)root.FindName("More"); _cancel = (Button)root.FindName("Cancel");
        _footer = (TextBlock)root.FindName("Footer"); _selection = (TextBlock)root.FindName("Selection");
        _empty = (FrameworkElement)root.FindName("Empty"); _emptyTitle = (TextBlock)root.FindName("EmptyTitle"); _emptyDetail = (TextBlock)root.FindName("EmptyDetail");
        _statusIcon = (FontIcon)root.FindName("StatusIcon"); _progress = (ProgressRing)root.FindName("Progress");
        ((TextBlock)root.FindName("NameHeading")).Text = T("Name", "名称");
        ((TextBlock)root.FindName("SizeHeading")).Text = T("Size", "大小");
        ((TextBlock)root.FindName("ModifiedHeading")).Text = T("Modified", "修改时间");
        Label(_up, T("Parent directory", "上级目录")); Label(_home, T("Home directory", "主目录"));
        Label(_refresh, T("Refresh files", "刷新文件")); Label(_upload, T("Upload file", "上传文件"));
        Label(_newFolder, T("New folder", "新建文件夹")); Label(_download, T("Download selected file", "下载选中文件"));
        Label(_more, T("More file actions", "更多文件操作")); Label(_cancel, T("Cancel operation", "取消操作"));
        Label(_path, T("Remote directory · Enter to open", "远端目录 · 按 Enter 打开"));
        AutomationProperties.SetName(_list, T("Remote files", "远端文件"));
        _upload.Content = ButtonContent("\uE898", T("Upload", "上传"));
        _newFolder.Content = ButtonContent("\uE8F4", T("New folder", "新建文件夹"));
        _up.Click += async (_, _) => await RunAsync(ct => LoadDirectoryAsync(ParentPath(_currentPath), ct), T("Opening parent directory…", "正在打开上级目录…"));
        _home.Click += async (_, _) => await RunAsync(async ct => await LoadDirectoryAsync(await _remote.GetHomeDirectoryAsync(ct), ct), T("Opening home directory…", "正在打开主目录…"));
        _refresh.Click += async (_, _) => await RunAsync(ct => _hasListing ? LoadDirectoryAsync(_currentPath, ct) : LoadHomeAsync(ct), T("Refreshing files…", "正在刷新文件…"));
        _upload.Click += async (_, _) => await RunAsync(UploadAsync);
        _newFolder.Click += async (_, _) => await RunAsync(NewFolderAsync);
        _download.Click += async (_, _) =>
        {
            if (_list.SelectedItem is FileRow { Entry.CanDownload: true } row)
                await RunAsync(ct => DownloadAsync(row.Entry, ct));
        };
        _cancel.Click += (_, _) => _activeOperation?.Cancel();
        _path.KeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            await OpenTypedPathAsync();
        };
        _path.LostFocus += (_, _) => _path.Text = _hasListing ? _currentPath : "";
        var rowStyle = new Style(typeof(ListViewItem));
        rowStyle.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        rowStyle.Setters.Add(new Setter(MinHeightProperty, 28d));
        rowStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 2, 8, 2)));
        _list.ItemContainerStyle = rowStyle;
        _list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Grid ColumnSpacing="12" MinHeight="24"><Grid.ColumnDefinitions><ColumnDefinition Width="*" MinWidth="100"/><ColumnDefinition Width="72"/><ColumnDefinition Width="130"/></Grid.ColumnDefinitions>
                <Grid ColumnSpacing="9"><Grid.ColumnDefinitions><ColumnDefinition Width="16"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                  <FontIcon Glyph="{Binding Glyph}" FontSize="14" Foreground="{ThemeResource WorkspaceAccentBrush}"/>
                  <TextBlock Grid.Column="1" Text="{Binding Name}" FontSize="12" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" ToolTipService.ToolTip="{Binding Detail}"/>
                </Grid>
                <TextBlock Grid.Column="1" Text="{Binding Size}" Foreground="{ThemeResource WorkspaceMutedBrush}" FontSize="11" VerticalAlignment="Center"/>
                <TextBlock Grid.Column="2" Text="{Binding Modified}" Foreground="{ThemeResource WorkspaceMutedBrush}" FontSize="11" VerticalAlignment="Center"/>
              </Grid>
            </DataTemplate>
            """);
        _list.ContainerContentChanging += (_, e) =>
        {
            var container = e.ItemContainer;
            if (!e.InRecycleQueue && container.ContextFlyout is null)
                container.ContextFlyout = CreateFileMenu(() => container.Content as FileRow);
        };
        _more.Flyout = CreateFileMenu(() => _list.SelectedItem as FileRow);
        _list.SelectionChanged += (_, _) => UpdateControls();
        _list.DoubleTapped += async (_, e) =>
        {
            if (FindRow(e.OriginalSource as DependencyObject) is { Entry.IsDirectory: true } row)
                await RunAsync(ct => LoadDirectoryAsync(row.Entry.FullPath, ct));
        };
        _list.KeyDown += async (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _list.SelectedItem is FileRow { Entry.IsDirectory: true } row)
            {
                e.Handled = true;
                await RunAsync(ct => LoadDirectoryAsync(row.Entry.FullPath, ct));
            }
        };
        Content = root;
        Loaded += (_, _) => { _loaded = true; UpdateControls(); _ = TryLoadHomeAsync(); };
        Unloaded += (_, _) => { _loaded = false; CloseMenus(); };
        SetStatus(T("Connect to browse remote files", "连接后浏览远端文件"));
        UpdateControls();
    }

    private bool CanOperate => !_disposed && _active && _loaded && _connectionState == SessionState.Connected;

    public void SetConnectionState(SessionState state)
    {
        if (_disposed || _connectionState == state) return;
        _connectionState = state;
        if (state != SessionState.Connected)
        {
            _generation++;
            _connectionLifetime.Cancel();
            _connectionLifetime.Dispose();
            _connectionLifetime = new CancellationTokenSource();
            _connected = _hasListing = _autoLoadAttempted = false;
            _lastError = null;
            _files = [];
            _list.ItemsSource = _files;
            _currentPath = "/";
            _path.Text = "";
            CloseMenus();
            SetStatus(state is SessionState.Connecting or SessionState.Reconnecting
                ? T("Waiting for SSH connection…", "正在等待 SSH 连接…")
                : T("Disconnected · Files are unavailable", "连接已断开 · 文件暂不可用"));
            _resetTask = ResetRemoteAsync();
        }
        UpdateControls();
        if (state == SessionState.Connected) _ = TryLoadHomeAsync();
    }

    internal void SetActive(bool active)
    {
        if (_disposed) return;
        _active = active;
        if (!active) CloseMenus();
        UpdateControls();
        if (active) _ = TryLoadHomeAsync();
    }

    private async Task ResetRemoteAsync()
    {
        await _operations.WaitAsync();
        try
        {
            await _remote.DisposeAsync();
            if (!_disposed) _remote = _createRemote!();
        }
        catch (Exception ex) { App.LogException(ex); }
        finally { _operations.Release(); }
    }

    private async Task TryLoadHomeAsync()
    {
        if (!CanOperate || _busy || _hasListing || _autoLoadAttempted || _autoLoadPending) return;
        _autoLoadPending = true;
        try
        {
            await _resetTask;
            if (!CanOperate || _busy || _hasListing || _autoLoadAttempted) return;
            _autoLoadAttempted = true;
            await RunAsync(LoadHomeAsync, T("Loading home directory…", "正在加载主目录…"));
        }
        finally
        {
            _autoLoadPending = false;
            // A disconnect/reconnect can replace the generation while the first
            // automatic listing is being canceled. Resume only that new generation.
            if (CanOperate && !_hasListing && !_autoLoadAttempted)
                DispatcherQueue.TryEnqueue(() => _ = TryLoadHomeAsync());
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _remote.ConnectAsync(ct);
        ct.ThrowIfCancellationRequested();
        _connected = true;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, string? activity = null)
    {
        if (!CanOperate || _busy) return;
        _busy = true;
        var generation = _generation;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _connectionLifetime.Token);
        _activeOperation = operation;
        UpdateControls();
        var acquired = false;
        try
        {
            await _resetTask.WaitAsync(operation.Token);
            await _operations.WaitAsync(operation.Token);
            acquired = true;
            operation.Token.ThrowIfCancellationRequested();
            _lastError = null;
            SetStatus(activity ?? T("Working…", "正在处理…"));
            await EnsureConnectedAsync(operation.Token);
            await action(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && generation == _generation)
            {
                _connected = false;
                SetStatus(T("Operation canceled", "操作已取消"));
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _generation)
            {
                _connected = false;
                _lastError = ex.Message;
                SetStatus(T($"Could not complete operation · {ex.Message}", $"操作失败 · {ex.Message}"), error: true);
            }
        }
        finally
        {
            if (acquired) _operations.Release();
            _activeOperation = null;
            _busy = false;
            if (!_disposed)
            {
                UpdateControls();
                if (generation != _generation) _ = TryLoadHomeAsync();
            }
        }
    }

    private async Task LoadHomeAsync(CancellationToken ct) => await LoadDirectoryAsync(await _remote.GetHomeDirectoryAsync(ct), ct);

    private async Task OpenTypedPathAsync()
    {
        var requested = _path.Text;
        try { await RunAsync(ct => LoadDirectoryAsync(requested, ct), T("Opening directory…", "正在打开目录…")); }
        finally { _path.Text = _hasListing ? _currentPath : ""; }
    }

    private async Task LoadDirectoryAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) { SetStatus(T("Enter a remote directory", "请输入远端目录")); return; }
        path = NormalizePath(path.StartsWith('/') ? path : JoinPath(_currentPath, path));
        var entries = await _remote.ListDirectoryAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        _currentPath = path;
        _path.Text = path;
        _files = entries.Select(entry => new FileRow(entry)).ToArray();
        _list.ItemsSource = _files;
        _hasListing = true;
        SetStatus(T($"{_files.Count} items · SFTP", $"{_files.Count} 项 · SFTP"));
    }

    private nint WindowHandle => Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private async Task UploadAsync(CancellationToken ct)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        picker.FileTypeFilter.Add("*");
        var file = await picker.PickSingleFileAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();
        if (file is null) { SetStatus(T("Upload canceled", "已取消上传")); return; }
        var existing = _files.FirstOrDefault(f => f.Name == file.Name)?.Entry;
        var overwrite = false;
        if (existing is not null)
        {
            if (existing.IsSymbolicLink) throw new IOException(T("An upload cannot replace a symbolic link. Choose a different name.", "上传不能替换符号链接。请选择其他文件名。"));
            if (existing.IsDirectory) throw new IOException(T("A directory already has that name.", "已存在同名目录。"));
            if (!await ConfirmAsync(T("Replace remote file?", "覆盖远端文件？"), JoinPath(_currentPath, file.Name), T("Replace", "覆盖"), ct)) return;
            overwrite = true;
        }
        SetStatus(T($"Uploading {file.Name}…", $"正在上传 {file.Name}…"));
        await _remote.UploadAsync(file.Path, JoinPath(_currentPath, file.Name), overwrite, ct);
        ct.ThrowIfCancellationRequested();
        await LoadDirectoryAsync(_currentPath, ct);
        SetStatus(T($"Upload complete · {file.Name}", $"上传完成 · {file.Name}"));
    }

    private async Task DownloadAsync(RemoteFileEntry entry, CancellationToken ct)
    {
        if (!entry.CanDownload) return;
        if (entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || entry.Name.EndsWith('.') || entry.Name.EndsWith(' '))
            throw new IOException(T("This remote filename is not valid on Windows. Rename it before downloading.", "此远端文件名不适用于 Windows。请重命名后下载。"));
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads, CommitButtonText = T("Download here", "下载到此处") };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();
        if (folder is null) { SetStatus(T("Download canceled", "已取消下载")); return; }
        var localPath = Path.Combine(folder.Path, entry.Name);
        var overwrite = File.Exists(localPath);
        if (overwrite && !await ConfirmAsync(T("Replace local file?", "覆盖本地文件？"), localPath, T("Replace", "覆盖"), ct)) return;
        SetStatus(T($"Downloading {entry.Name}…", $"正在下载 {entry.Name}…"));
        await _remote.DownloadAsync(entry.FullPath, localPath, overwrite, ct);
        ct.ThrowIfCancellationRequested();
        SetStatus(T($"Download complete · {localPath}", $"下载完成 · {localPath}"));
    }

    private async Task NewFolderAsync(CancellationToken ct)
    {
        var name = await AskNameAsync(T("New remote folder", "新建远端文件夹"), "", ct);
        if (name is null) return;
        await _remote.CreateDirectoryAsync(JoinPath(_currentPath, name), ct);
        await LoadDirectoryAsync(_currentPath, ct);
    }

    private async Task RenameAsync(RemoteFileEntry entry, CancellationToken ct)
    {
        var name = await AskNameAsync(T("Rename remote item", "重命名远端项目"), entry.Name, ct);
        if (name is null) return;
        if (name == entry.Name) { SetStatus(T("Name unchanged", "名称未更改")); return; }
        if (_files.Any(f => f.Name == name)) throw new IOException(T("That name already exists.", "已存在同名项目。"));
        await _remote.RenameAsync(entry.FullPath, JoinPath(ParentPath(entry.FullPath), name), ct);
        await LoadDirectoryAsync(_currentPath, ct);
    }

    private async Task DeleteAsync(RemoteFileEntry entry, CancellationToken ct)
    {
        var warning = entry.IsSymbolicLink
            ? T("Only this symbolic link will be deleted. Its target will be kept.", "只删除此符号链接，其指向的目标将保留。")
            : T("This cannot be undone. Only empty folders can be deleted.", "此操作无法撤销。只能删除空文件夹。");
        if (!await ConfirmAsync(T("Delete remote item?", "删除远端项目？"), entry.FullPath + "\n\n" + warning, T("Delete", "删除"), ct)) return;
        await _remote.DeleteAsync(entry.FullPath, entry.IsDirectory, ct);
        await LoadDirectoryAsync(_currentPath, ct);
    }

    private async Task<string?> AskNameAsync(string title, string current, CancellationToken ct)
    {
        var input = new TextBox { Text = current, Header = T("Name", "名称"), MinWidth = 300 };
        var dialog = new ContentDialog { Title = title, Content = input, PrimaryButtonText = T("Save", "保存"), CloseButtonText = T("Cancel", "取消"), DefaultButton = ContentDialogButton.Primary };
        if (await _showDialog(dialog, ct) != ContentDialogResult.Primary) { ct.ThrowIfCancellationRequested(); SetStatus(T("Operation canceled", "操作已取消")); return null; }
        ct.ThrowIfCancellationRequested();
        var name = input.Text.Trim();
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException(T("Enter a single valid file or folder name.", "请输入有效的单个文件或文件夹名称。"));
        return name;
    }

    private async Task<bool> ConfirmAsync(string title, string detail, string primary, CancellationToken ct)
    {
        var confirmed = await _showDialog(new ContentDialog { Title = title, Content = detail, PrimaryButtonText = primary, CloseButtonText = T("Cancel", "取消"), DefaultButton = ContentDialogButton.Close }, ct) == ContentDialogResult.Primary;
        ct.ThrowIfCancellationRequested();
        if (!confirmed) SetStatus(T("Operation canceled", "操作已取消"));
        return confirmed;
    }

    private MenuFlyout CreateFileMenu(Func<FileRow?> resolveRow)
    {
        var menu = new MenuFlyout();
        var download = MenuAction(T("Download", "下载"), Symbol.Download, DownloadAsync);
        var rename = MenuAction(T("Rename", "重命名"), Symbol.Edit, RenameAsync);
        var delete = MenuAction(T("Delete", "删除"), Symbol.Delete, DeleteAsync);
        menu.Items.Add(download); menu.Items.Add(rename); menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(delete);
        menu.Opening += (_, _) =>
        {
            var entry = resolveRow()?.Entry;
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                item.Tag = entry;
                item.IsEnabled = CanOperate && !_busy && entry is not null;
            }
            download.IsEnabled &= entry?.CanDownload == true;
            _openMenus.Add(menu);
        };
        menu.Closed += (_, _) => _openMenus.Remove(menu);
        return menu;
    }

    private MenuFlyoutItem MenuAction(string text, Symbol icon, Func<RemoteFileEntry, CancellationToken, Task> action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new SymbolIcon(icon) };
        AutomationProperties.SetName(item, text);
        item.Click += async (_, _) =>
        {
            if (item.Tag is RemoteFileEntry entry) await RunAsync(ct => action(entry, ct));
        };
        return item;
    }

    private static FileRow? FindRow(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ListViewItem { Content: FileRow row }) return row;
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private void UpdateControls()
    {
        var enabled = CanOperate && !_busy;
        _up.IsEnabled = enabled && _hasListing && _currentPath != "/";
        _home.IsEnabled = _refresh.IsEnabled = _path.IsEnabled = enabled;
        _upload.IsEnabled = _newFolder.IsEnabled = enabled && _hasListing;
        _list.IsEnabled = enabled;
        var selected = (_list.SelectedItem as FileRow)?.Entry;
        _download.IsEnabled = enabled && selected is { CanDownload: true };
        _more.IsEnabled = enabled && selected is not null;
        _selection.Text = selected is null ? "" : new FileRow(selected).Detail;
        _progress.IsActive = _busy;
        _progress.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        _statusIcon.Visibility = _busy ? Visibility.Collapsed : Visibility.Visible;
        _cancel.Visibility = _busy && _connectionState == SessionState.Connected ? Visibility.Visible : Visibility.Collapsed;
        _empty.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_connectionState != SessionState.Connected)
        {
            _emptyTitle.Text = T("Remote files", "远端文件");
            _emptyDetail.Text = T("Files will appear when the SSH connection is ready.", "SSH 连接就绪后显示文件。");
        }
        else if (_busy)
        {
            _emptyTitle.Text = T("Loading files…", "正在加载文件…");
            _emptyDetail.Text = T("Opening your remote directory", "正在打开远端目录");
        }
        else if (_lastError is not null)
        {
            _emptyTitle.Text = T("Could not load this directory", "无法加载此目录");
            _emptyDetail.Text = T("Use Refresh to try again. Details are in the status bar.", "点击刷新重试，详情见下方状态栏。");
        }
        else
        {
            _emptyTitle.Text = _hasListing ? T("This folder is empty", "此文件夹为空") : T("Remote files", "远端文件");
            _emptyDetail.Text = _hasListing ? T("Upload a file or create a folder to get started.", "上传文件或新建文件夹。") : T("Open the file dock to browse your host.", "展开文件面板即可浏览主机。");
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        _footer.Text = text;
        _statusIcon.Glyph = error ? "\uE783" : "\uE946";
        ToolTipService.SetToolTip(_footer, text);
        AutomationProperties.SetName(_footer, text);
    }

    private void CloseMenus() { foreach (var menu in _openMenus.ToArray()) menu.Hide(); _openMenus.Clear(); }
    private static void Label(FrameworkElement element, string text) { ToolTipService.SetToolTip(element, text); AutomationProperties.SetName(element, text); }
    private static StackPanel ButtonContent(string glyph, string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }
    private static string JoinPath(string directory, string name) => directory.TrimEnd('/') + "/" + name;
    private static string ParentPath(string path) { var index = path.TrimEnd('/').LastIndexOf('/'); return index <= 0 ? "/" : path[..index]; }
    private static string NormalizePath(string path)
    {
        var components = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (components.Count > 0) components.RemoveAt(components.Count - 1); }
            else components.Add(part);
        }
        return "/" + string.Join('/', components);
    }
    private static string FormatBytes(long bytes) => bytes >= 1073741824 ? $"{bytes / 1073741824d:F1} GB" : bytes >= 1048576 ? $"{bytes / 1048576d:F1} MB" : bytes >= 1024 ? $"{bytes / 1024d:F1} KB" : $"{bytes} B";
    private sealed record FileRow(RemoteFileEntry Entry)
    {
        public string Name => Entry.Name;
        public string Glyph => Entry.IsSymbolicLink ? "\uE71B" : Entry.IsDirectory ? "\uE8B7" : "\uE7C3";
        public string Size => Entry.IsDirectory || !Entry.CanDownload ? "—" : FormatBytes(Entry.Size);
        public string Detail => !Entry.IsSymbolicLink ? Entry.Name : Entry.Name + " · " + (Entry.LinkTargetKind switch
        {
            RemoteLinkTargetKind.Directory => T("Directory link", "目录链接"),
            RemoteLinkTargetKind.File => T("File link", "文件链接"),
            RemoteLinkTargetKind.Missing => T("Broken link · target missing", "失效链接 · 目标不存在"),
            RemoteLinkTargetKind.PermissionDenied => T("Link · target permission denied", "链接 · 无权访问目标"),
            _ => T("Link · target unavailable", "链接 · 目标不可用")
        });
        public string Modified => Entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _createRemote = null; // Release the factory's in-memory credential capture.
        _generation++;
        CloseMenus();
        await _lifetime.CancelAsync();
        await _connectionLifetime.CancelAsync();
        await _resetTask;
        await _operations.WaitAsync();
        try { await _remote.DisposeAsync(); }
        finally { _operations.Release(); _lifetime.Dispose(); _connectionLifetime.Dispose(); }
    }

#if DEBUG
    internal async Task VerifySmokeAsync()
    {
        var timeout = DateTime.UtcNow.AddSeconds(15);
        while ((!_hasListing || _busy) && _lastError is null && DateTime.UtcNow < timeout) await Task.Delay(100);
        if (_connectionState != SessionState.Connected || !_connected || !_hasListing)
            throw new Exception("The file dock did not automatically load after SSH connected: " + (_lastError ?? _footer.Text));
        if (_lastError is not null) throw new Exception(_lastError);
        if (_files.Count == 0) throw new Exception("The automatic SFTP fixture listing was empty");
        if (_list.ActualWidth < 300 || _list.ActualHeight < 40)
            throw new Exception($"The file dock has no useful native list viewport: {_list.ActualWidth} x {_list.ActualHeight}");
        var directory = _currentPath;
        var listing = _files;
        _path.Text = JoinPath(directory, "fixture-missing-" + Guid.NewGuid().ToString("N"));
        await OpenTypedPathAsync();
        if (_lastError is null || _path.Text != directory || _currentPath != directory ||
            !ReferenceEquals(listing, _files) || !_upload.IsEnabled || !_newFolder.IsEnabled)
            throw new Exception("Failed SFTP navigation left a mismatched address, listing or mutation target.");
        await RunAsync(ct => LoadDirectoryAsync(directory, ct));
        if (_lastError is not null) throw new Exception(_lastError);
        await VerifyFileContextMenuAsync();
    }

    private async Task VerifyFileContextMenuAsync()
    {
        if (_files.Count < 2) throw new Exception("The SFTP fixture needs two files to verify context targeting");
        var previousSelection = _list.SelectedItem;
        var selected = _files[0];
        var target = _files[1];
        MenuFlyout? menu = null;
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object? sender, object args) => opened.TrySetResult();
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        try
        {
            _list.SelectedItem = selected;
            _list.ScrollIntoView(target);
            _list.UpdateLayout();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (_list.ContainerFromItem(target) is not ListViewItem && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            var container = _list.ContainerFromItem(target) as ListViewItem
                ?? throw new Exception("The SFTP context-target row did not realize");
            menu = container.ContextFlyout as MenuFlyout
                ?? throw new Exception("The remote file row has no native context menu");
            menu.Opened += OnOpened;
            menu.Closed += OnClosed;
            // Open the row's real ContextFlyout, without synthetic mouse input or
            // invoking any operation, picker, confirmation, or remote mutation.
            menu.ShowAt(container);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var actions = menu.Items.OfType<MenuFlyoutItem>().ToArray();
            if (actions.Length != 3 || actions[0].Text != T("Download", "下载") ||
                actions[1].Text != T("Rename", "重命名") || actions[2].Text != T("Delete", "删除"))
                throw new Exception("The SFTP menu lacks its localized Download/Rename/Delete actions");
            if (!ReferenceEquals(menu.Target, container) ||
                actions.Any(action => !ReferenceEquals(action.Tag, target.Entry)))
                throw new Exception("SFTP context actions targeted the selected row instead of the opened row");
            if (actions[0].IsEnabled != target.Entry.CanDownload || !actions[1].IsEnabled || !actions[2].IsEnabled)
                throw new Exception("The SFTP menu enabled incompatible operations for its target type");
            if (!ReferenceEquals(_list.SelectedItem, selected))
                throw new Exception("Opening another SFTP row's context menu changed the existing selection");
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
            _list.SelectedItem = previousSelection;
            if (_files.Count != 0) _list.ScrollIntoView(previousSelection ?? _files[0]);
        }
    }
#endif
}
