using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Renci.SshNet.Common;
using System.Net.Sockets;
using TerminalSsh.Core;

namespace TerminalSsh.App;

/// <summary>A read-only inspector with its own SSH exec connection and visible-only polling.</summary>
internal sealed class ServerMonitorPane : UserControl, IAsyncDisposable
{
    private readonly ConnectionProfile _profile;
    private Credentials _credentials;
    private readonly KnownHostsStore _knownHosts;
    private readonly Func<HostKeyChallenge, Task<HostKeyDecision>> _confirmHostKey;
    private readonly TextBlock _status = Label("", 11);
    private readonly TextBlock _hostname = Label("—", 14);
    private readonly TextBlock _operatingSystem = Label("—", 12);
    private readonly TextBlock _kernel = Label("—", 11);
    private readonly TextBlock _cpuModel = Label("—", 12);
    private readonly TextBlock _cpuCores = Label("—", 11);
    private readonly TextBlock _uptime = Label("—", 12);
    private readonly TextBlock _load = Label("—", 12);
    private readonly TextBlock _cpu = Value();
    private readonly TextBlock _memory = Value();
    private readonly TextBlock _swap = Value();
    private readonly TextBlock _disk = Value();
    private readonly TextBlock _memoryDetail = Label("—", 11);
    private readonly TextBlock _swapDetail = Label("—", 11);
    private readonly TextBlock _diskDetail = Label("—", 11);
    private readonly TextBlock _receive = Label("—", 13);
    private readonly TextBlock _send = Label("—", 13);
    private readonly TextBlock _updated = Label("", 11);
    private readonly TextBlock _unavailable = Label("", 12);
    private readonly ProgressBar _cpuBar = Bar(), _memoryBar = Bar(), _swapBar = Bar(), _diskBar = Bar();
    private readonly Polyline _cpuLine;
    private readonly Polygon _cpuArea;
    private readonly Grid _graph = new() { Height = 34, Margin = new Thickness(0, 4, 0, 2) };
    private readonly Queue<double> _cpuHistory = new();
    private readonly HashSet<Task> _workers = [];
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private CancellationTokenSource? _pollCancellation;
    private TaskCompletionSource _visibilityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SessionState _connectionState = SessionState.Disconnected;
    private bool _active = true;
    private bool _loaded;
    private bool _disposed;
    private int _generation;
    private int _visibilityRevision;
    private int _serviceStarts;
    private int _requestsStarted;
    private int _samples;
    private int _consecutiveFailures;
    private string? _failureLatch;
    private string? _failureDetail;
    private RemoteSystemInfo? _latest;
    private static string T(string english, string chinese) => Localization.Text(english, chinese);

    public ServerMonitorPane(ConnectionProfile profile, Credentials credentials, KnownHostsStore knownHosts,
        Func<HostKeyChallenge, Task<HostKeyDecision>> confirmHostKey)
    {
        _profile = profile;
        _credentials = credentials;
        _knownHosts = knownHosts;
        _confirmHostKey = confirmHostKey;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Language = Localization.CurrentLanguage;
        AutomationProperties.SetName(this, T("Server overview", "服务器概览"));

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(12, 10, 12, 12) };
        var header = new Grid { ColumnSpacing = 8, Margin = new Thickness(2, 0, 2, 2) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(new FontIcon { Glyph = "\uE968", FontSize = 14, Opacity = .85 });
        var title = Label(T("SERVER", "服务器"), 11);
        title.CharacterSpacing = 100;
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1); header.Children.Add(title);
        body.Children.Add(header);

        var identity = new StackPanel { Spacing = 4 };
        _hostname.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _hostname.TextWrapping = TextWrapping.Wrap;
        identity.Children.Add(_hostname);
        identity.Children.Add(_operatingSystem);
        _kernel.Opacity = .58;
        identity.Children.Add(_kernel);
        _status.Opacity = .72;
        identity.Children.Add(_status);
        _unavailable.TextWrapping = TextWrapping.Wrap;
        _unavailable.Opacity = .75;
        _unavailable.Visibility = Visibility.Collapsed;
        identity.Children.Add(_unavailable);
        body.Children.Add(Card(identity));

        var cpuSection = Metric(T("CPU", "CPU"), _cpu, _cpuBar);
        _cpuArea = (Polygon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Polygon xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Fill='{ThemeResource SkySubtleBrush}' IsHitTestVisible='False' />");
        _cpuArea.Points = new PointCollection();
        _cpuLine = (Polyline)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Polyline xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Stroke='{ThemeResource WorkspaceAccentBrush}' StrokeThickness='1.8' StrokeLineJoin='Round' IsHitTestVisible='False' />");
        _cpuLine.Points = new PointCollection();
        _graph.Children.Add(_cpuArea);
        _graph.Children.Add(_cpuLine);
        _graph.SizeChanged += (_, _) => DrawHistory();
        ToolTipService.SetToolTip(_graph, T("Recent CPU samples; updates every 3 seconds while this tab is visible.", "最近的 CPU 采样，当前标签可见时每 3 秒更新。"));
        cpuSection.Children.Add(_graph);
        _cpuModel.Opacity = .72;
        _cpuModel.TextWrapping = TextWrapping.Wrap;
        cpuSection.Children.Add(_cpuModel);
        _cpuCores.Opacity = .58;
        cpuSection.Children.Add(_cpuCores);
        body.Children.Add(Card(cpuSection));

        var resources = new StackPanel { Spacing = 10 };
        var memorySection = Metric(T("MEMORY", "内存"), _memory, _memoryBar);
        _memoryDetail.Opacity = .68;
        memorySection.Children.Add(_memoryDetail);
        resources.Children.Add(memorySection);
        var swapSection = Metric(T("SWAP", "交换空间"), _swap, _swapBar);
        _swapDetail.Opacity = .68;
        swapSection.Children.Add(_swapDetail);
        resources.Children.Add(swapSection);
        var diskSection = Metric(T("ROOT DISK", "根目录磁盘"), _disk, _diskBar);
        _diskDetail.Opacity = .68;
        diskSection.Children.Add(_diskDetail);
        resources.Children.Add(diskSection);
        body.Children.Add(Card(resources));

        var network = new StackPanel { Spacing = 8 };
        network.Children.Add(SectionLabel(T("NETWORK", "网络")));
        network.Children.Add(DetailRow(T("↓ Receive", "↓ 接收"), _receive));
        network.Children.Add(DetailRow(T("↑ Send", "↑ 发送"), _send));
        ToolTipService.SetToolTip(network, T("Total receive and send rates across remote non-loopback interfaces.", "远端所有非回环网络接口的接收和发送总速率。"));
        body.Children.Add(Card(network));

        var system = new StackPanel { Spacing = 8 };
        system.Children.Add(DetailRow(T("Uptime", "运行时间"), _uptime));
        system.Children.Add(DetailRow(T("Load", "负载"), _load));
        ToolTipService.SetToolTip(_load, T("System load average over 1, 5 and 15 minutes.", "过去 1、5、15 分钟的系统平均负载。"));
        body.Children.Add(Card(system));
        _updated.Opacity = .52;
        _updated.Margin = new Thickness(4, 0, 4, 0);
        _updated.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(_updated);
        ActualThemeChanged += (_, _) => ApplyMetricPalette();
        ApplyMetricPalette();
        Content = new ScrollViewer
        {
            Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ClearMetrics(T("Connect to view server details", "连接后显示服务器详情"));
    }

    public void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        SignalVisibilityChange();
        ReconcilePolling();
    }

    public void SetConnectionState(SessionState state)
    {
        if (_disposed || _connectionState == state) return;
        _connectionState = state;
        // Only a terminal connection transition clears a permanent monitor failure.
        // Hiding/showing the inspector must not repeat rejected authentication.
        _failureLatch = _failureDetail = null;
        _consecutiveFailures = 0;
        StopPolling();
        ClearMetrics(state switch
        {
            SessionState.Connected => T("Reading server details…", "正在读取服务器详情…"),
            SessionState.Connecting => T("Connecting…", "正在连接…"),
            SessionState.Reconnecting => T("Reconnecting…", "正在重连…"),
            SessionState.Faulted => T("Connection unavailable", "连接不可用"),
            _ => T("Disconnected", "已断开")
        });
        ReconcilePolling();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) { _loaded = true; SignalVisibilityChange(); ReconcilePolling(); }
    private void OnUnloaded(object sender, RoutedEventArgs e) { _loaded = false; SignalVisibilityChange(); ReconcilePolling(); }

    private void SignalVisibilityChange()
    {
        ++_visibilityRevision;
        var previous = _visibilityChanged;
        _visibilityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private void ReconcilePolling()
    {
        if (_disposed || _connectionState != SessionState.Connected)
        {
            StopPolling();
            return;
        }
        if (_failureLatch is not null)
        {
            if (_active && _loaded) ShowLatchedFailure();
            return;
        }
        if (!_active || !_loaded)
        {
            // Visibility is not a connection lifecycle boundary. Keep the service,
            // parser baselines and rendered snapshot while scheduling is paused.
            _status.Text = T("Paused · last snapshot retained", "已暂停 · 保留上次快照");
            return;
        }
        _status.Text = _latest is null ? T("Reading server details…", "正在读取服务器详情…") : T("Live · every 3 seconds", "实时 · 每 3 秒更新");
        if (_pollCancellation is not null) return;
        var generation = ++_generation;
        var cancellation = new CancellationTokenSource();
        _pollCancellation = cancellation;
        var worker = PollAsync(generation, cancellation);
        _workers.Add(worker);
        _ = ObserveWorkerAsync(worker);
    }

    private async Task ObserveWorkerAsync(Task worker)
    {
        try { await worker; }
        catch (Exception ex) { App.LogException(ex); }
        finally { _workers.Remove(worker); }
    }

    private void StopPolling()
    {
        ++_generation;
        var previous = _pollCancellation;
        _pollCancellation = null;
        previous?.Cancel();
    }

    private bool IsCurrent(int generation, CancellationToken ct) =>
        !_disposed && _connectionState == SessionState.Connected && generation == _generation && !ct.IsCancellationRequested;

    private async Task WaitUntilVisibleAsync(CancellationToken ct)
    {
        while (!_active || !_loaded) await _visibilityChanged.Task.WaitAsync(ct);
    }

    private async Task WaitForNextPollAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await _visibilityChanged.Task.WaitAsync(delay, ct); }
        catch (TimeoutException) { }
    }

    private async Task PollAsync(int generation, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        RemoteWorkspaceService? remote = null;
        var entered = false;
        try
        {
            // A newly visible generation must wait for its predecessor to close the
            // SSH connection, including any cancelled authentication or exec request.
            await _pollGate.WaitAsync(ct);
            entered = true;
            if (!IsCurrent(generation, ct)) return;
            remote = new RemoteWorkspaceService(_profile, _credentials, _knownHosts, _confirmHostKey);
            ++_serviceStarts;
            while (IsCurrent(generation, ct))
            {
                await WaitUntilVisibleAsync(ct);
                if (!IsCurrent(generation, ct)) return;
                var visibilityRevision = _visibilityRevision;
                var nextDelay = TimeSpan.FromSeconds(3);
                var retrying = false;
                try
                {
                    // Monitoring opens an SSH exec connection; it does not require an SFTP subsystem.
                    ++_requestsStarted;
                    var info = await remote.GetSystemInfoAsync(ct);
                    if (!IsCurrent(generation, ct)) return;
                    _consecutiveFailures = 0;
                    // Let an already running request finish without cancelling its
                    // SSH transport. Results from before a visibility change do not
                    // replace the retained snapshot or append misleading history.
                    if (!_active || !_loaded || visibilityRevision != _visibilityRevision) continue;
                    if (!info.IsSupported)
                    {
                        LatchFailure((string.IsNullOrWhiteSpace(info.Message)
                            ? T("Server metrics are unavailable on this host.", "此主机无法提供服务器指标。") : info.Message)
                            + T(" Reconnect SSH to try again.", " 重新连接 SSH 后重试。"));
                        return;
                    }
                    RenderSample(info);
                    if (_samples == 1 && (info.CpuPercent is null || info.NetworkReceiveBytesPerSecond is null || info.NetworkSendBytesPerSecond is null))
                        nextDelay = TimeSpan.FromSeconds(1);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    if (!IsCurrent(generation, ct)) return;
                    var canRender = _active && _loaded && visibilityRevision == _visibilityRevision;
                    ++_consecutiveFailures;
                    if (!TryGetRetryDelay(ex, _consecutiveFailures, out nextDelay))
                    {
                        var reason = ex switch
                        {
                            HostKeyRejectedException => T("Server identity could not be verified. Check the host key, then reconnect SSH to retry monitoring.", "无法验证服务器身份。请核对主机密钥，然后重新连接 SSH 以重试监控。"),
                            SshAuthenticationException => T("Monitoring authentication failed. Check the credentials, then reconnect SSH to retry.", "监控身份验证失败。请检查凭据，然后重新连接 SSH 重试。"),
                            ArgumentException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or SshPassPhraseNullOrEmptyException =>
                                T("The monitor configuration or private key is invalid. Correct it, then reconnect SSH to retry.", "监控配置或私钥无效。请修正后重新连接 SSH 重试。"),
                            _ => T("Monitoring stopped after a connection error. Reconnect SSH to try again.", "连接错误后监控已停止。请重新连接 SSH 后重试。")
                        };
                        LatchFailure(reason, ex.Message, canRender);
                        return;
                    }
                    retrying = true;
                    if (canRender)
                    {
                        ShowUnavailable(T($"Server details could not be read. Retrying in {nextDelay.TotalSeconds:0}s ({_consecutiveFailures}/3).",
                            $"无法读取服务器详情，{nextDelay.TotalSeconds:0} 秒后重试（{_consecutiveFailures}/3）。"));
                        ToolTipService.SetToolTip(_unavailable, ex.Message);
                    }
                }
                // Switching pages must not shorten transport-error backoff.
                if (retrying) await Task.Delay(nextDelay, ct);
                else await WaitForNextPollAsync(nextDelay, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            try { if (remote is not null) await remote.DisposeAsync(); }
            catch (Exception ex) { App.LogException(ex); }
            if (entered) _pollGate.Release();
            if (ReferenceEquals(_pollCancellation, cancellation)) _pollCancellation = null;
            cancellation.Dispose();
        }
    }

    private static bool TryGetRetryDelay(Exception error, int consecutiveFailures, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (error is HostKeyRejectedException or SshAuthenticationException or ArgumentException
            or InvalidDataException or FileNotFoundException or DirectoryNotFoundException
            or UnauthorizedAccessException or SshPassPhraseNullOrEmptyException)
            return false;
        if (consecutiveFailures is < 1 or > 3 || error is not (SocketException or IOException or TimeoutException or SshOperationTimeoutException or SshConnectionException))
            return false;
        delay = TimeSpan.FromSeconds(3 * (1 << (consecutiveFailures - 1)));
        return true;
    }

    private void LatchFailure(string message, string? detail = null, bool updateUi = true)
    {
        _failureLatch = message;
        _failureDetail = detail;
        if (updateUi) ShowLatchedFailure();
    }

    private void ShowLatchedFailure()
    {
        ShowUnavailable(_failureLatch!);
        ToolTipService.SetToolTip(_unavailable, _failureDetail);
    }

    private void RenderSample(RemoteSystemInfo info)
    {
        _latest = info;
        ++_samples;
        _unavailable.Visibility = Visibility.Collapsed;
        _status.Text = T("Live · every 3 seconds", "实时 · 每 3 秒更新");
        SetText(_hostname, info.Hostname);
        SetText(_operatingSystem, info.OperatingSystem);
        SetText(_kernel, string.Join(" · ", new[] { info.Kernel, info.Architecture }.Where(value => !string.IsNullOrWhiteSpace(value))));
        SetText(_cpuModel, info.CpuModel);
        SetText(_cpuCores, info.CpuCores is { } cores ? T($"{cores} logical {(cores == 1 ? "processor" : "processors")}", $"{cores} 个逻辑处理器") : "");
        SetText(_uptime, info.Uptime);
        SetText(_load, info.LoadAverage);
        if (info.CpuPercent is { } cpu && double.IsFinite(cpu))
        {
            var value = Math.Clamp(cpu, 0, 100);
            _cpu.Text = $"{value:F1}%";
            SetBar(_cpuBar, value);
            _cpuHistory.Enqueue(value);
            while (_cpuHistory.Count > 30) _cpuHistory.Dequeue();
            DrawHistory();
        }
        else
        {
            _cpu.Text = T("Sampling…", "采样中…");
            _cpu.FontSize = 13;
            SetBar(_cpuBar, null);
        }
        if (info.CpuPercent is not null) _cpu.FontSize = 20;
        SetCapacity(_memory, _memoryDetail, _memoryBar, info.MemoryUsedBytes, info.MemoryTotalBytes);
        if (info.SwapTotalBytes == 0)
        {
            _swap.Text = T("Not configured", "未配置");
            _swap.FontSize = 12;
            _swapDetail.Text = T("No swap space on this host", "此主机未配置交换空间");
            SetBar(_swapBar, null);
        }
        else
        {
            _swap.FontSize = 20;
            SetCapacity(_swap, _swapDetail, _swapBar, info.SwapUsedBytes, info.SwapTotalBytes);
        }
        SetCapacity(_disk, _diskDetail, _diskBar, info.DiskUsedBytes, info.DiskTotalBytes);
        _receive.Text = FormatRate(info.NetworkReceiveBytesPerSecond);
        _send.Text = FormatRate(info.NetworkSendBytesPerSecond);
        _updated.Text = T($"Updated {DateTime.Now:T}", $"更新于 {DateTime.Now:T}");
        ApplyMetricPalette();
    }

    private void ApplyMetricPalette()
    {
        var light = ActualTheme == ElementTheme.Light;
        var cpuBase = light ? Windows.UI.Color.FromArgb(255, 2, 132, 199) : Windows.UI.Color.FromArgb(255, 56, 189, 248);
        var memBase = light ? Windows.UI.Color.FromArgb(255, 124, 58, 237) : Windows.UI.Color.FromArgb(255, 167, 139, 250);
        var swapBase = light ? Windows.UI.Color.FromArgb(255, 217, 119, 6) : Windows.UI.Color.FromArgb(255, 251, 191, 36);
        var diskBase = light ? Windows.UI.Color.FromArgb(255, 5, 150, 105) : Windows.UI.Color.FromArgb(255, 52, 211, 153);
        var warn = light ? Windows.UI.Color.FromArgb(255, 217, 119, 6) : Windows.UI.Color.FromArgb(255, 251, 191, 36);
        var danger = light ? Windows.UI.Color.FromArgb(255, 225, 29, 72) : Windows.UI.Color.FromArgb(255, 251, 113, 133);

        Windows.UI.Color Threshold(double value, Windows.UI.Color normal, double warnAt, double dangerAt) =>
            value >= dangerAt ? danger : value >= warnAt ? warn : normal;

        var cpuColor = Threshold(_cpuBar.Value, cpuBase, 72, 88);
        var memColor = Threshold(_memoryBar.Value, memBase, 75, 90);
        var diskColor = Threshold(_diskBar.Value, diskBase, 80, 92);

        _cpuBar.Foreground = new SolidColorBrush(cpuColor);
        _cpu.Foreground = new SolidColorBrush(cpuColor);
        _cpuLine.Stroke = new SolidColorBrush(cpuColor);
        _cpuArea.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(light ? (byte)32 : (byte)42, cpuColor.R, cpuColor.G, cpuColor.B));

        _memoryBar.Foreground = new SolidColorBrush(memColor);
        _memory.Foreground = new SolidColorBrush(memColor);
        _swapBar.Foreground = new SolidColorBrush(swapBase);
        _diskBar.Foreground = new SolidColorBrush(diskColor);
        _disk.Foreground = new SolidColorBrush(diskColor);

        _receive.Foreground = new SolidColorBrush(diskBase);
        _send.Foreground = new SolidColorBrush(cpuBase);
    }

    private void ShowUnavailable(string detail)
    {
        ClearMetrics(T("Unavailable", "不可用"));
        _unavailable.Text = detail;
        _unavailable.Visibility = Visibility.Visible;
    }

    private void ClearMetrics(string status)
    {
        _latest = null;
        _samples = 0;
        _status.Text = status;
        foreach (var text in new[] { _hostname, _operatingSystem, _kernel, _cpuModel, _cpuCores, _uptime, _load, _cpu, _memory, _swap, _disk, _memoryDetail, _swapDetail, _diskDetail, _receive, _send })
        {
            text.Text = "—";
            if (text != _load) ToolTipService.SetToolTip(text, null);
        }
        _cpu.FontSize = 20;
        _swap.FontSize = 20;
        _updated.Text = "";
        _unavailable.Text = "";
        ToolTipService.SetToolTip(_unavailable, null);
        _unavailable.Visibility = Visibility.Collapsed;
        foreach (var bar in new[] { _cpuBar, _memoryBar, _swapBar, _diskBar }) SetBar(bar, null);
        _cpuHistory.Clear();
        _cpuLine.Points.Clear();
        _cpuArea.Points.Clear();
    }

    private void DrawHistory()
    {
        var points = new PointCollection();
        var areaPoints = new PointCollection();
        var samples = _cpuHistory.ToArray();
        if (samples.Length >= 2)
        {
            var width = Math.Max(1, _graph.ActualWidth - 2);
            areaPoints.Add(new Windows.Foundation.Point(1, 32));
            for (var i = 0; i < samples.Length; i++)
            {
                var pt = new Windows.Foundation.Point(1 + width * i / (samples.Length - 1), 31 - samples[i] * .29);
                points.Add(pt);
                areaPoints.Add(pt);
            }
            areaPoints.Add(new Windows.Foundation.Point(1 + width, 32));
        }
        _cpuLine.Points = points;
        _cpuArea.Points = areaPoints;
        AutomationProperties.SetName(_graph, T($"CPU history: {samples.Length} samples", $"CPU 历史：{samples.Length} 次采样"));
    }

    private static void SetCapacity(TextBlock value, TextBlock detail, ProgressBar bar, long? used, long? total)
    {
        if (used is { } usage && total is > 0)
        {
            var percent = Math.Clamp(100d * usage / total.Value, 0, 100);
            value.Text = $"{percent:F0}%";
            detail.Text = $"{FormatBytes(usage)} / {FormatBytes(total.Value)}";
            SetBar(bar, percent);
        }
        else { value.Text = detail.Text = "—"; SetBar(bar, null); }
    }

    private static void SetBar(ProgressBar bar, double? value)
    {
        bar.Value = value ?? 0;
        bar.Opacity = value is null ? .25 : 1;
    }

    private static string FormatRate(double? value) => value is { } rate && double.IsFinite(rate) && rate >= 0 ? FormatBytes(rate) + "/s" : "—";
    private static string FormatBytes(double value) => value >= 1073741824 ? $"{value / 1073741824:F1} GB" : value >= 1048576 ? $"{value / 1048576:F1} MB" : value >= 1024 ? $"{value / 1024:F1} KB" : $"{value:F0} B";
    private static void SetText(TextBlock target, string? value)
    {
        target.Text = string.IsNullOrWhiteSpace(value) ? "—" : value;
        ToolTipService.SetToolTip(target, target.Text == "—" ? null : target.Text);
    }
    private static TextBlock Label(string text, double size) => new() { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
    private static TextBlock Value() => new() { Text = "—", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private static TextBlock SectionLabel(string text) => new() { Text = text, FontSize = 11, CharacterSpacing = 60, Opacity = .65, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private static ProgressBar Bar() => new() { Minimum = 0, Maximum = 100, Value = 0, Height = 4, IsIndeterminate = false, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static Border Card(UIElement child)
    {
        var border = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource WorkspaceCardBrush}' BorderBrush='{ThemeResource WorkspaceSubtleStrokeBrush}' BorderThickness='1' CornerRadius='8' Padding='12,10' />");
        border.Child = child;
        return border;
    }
    private static StackPanel Metric(string label, TextBlock value, ProgressBar bar)
    {
        var panel = new StackPanel { Spacing = 7 };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = SectionLabel(label); title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        Grid.SetColumn(value, 1); header.Children.Add(value);
        AutomationProperties.SetName(bar, label);
        panel.Children.Add(header); panel.Children.Add(bar);
        return panel;
    }
    private static Grid DetailRow(string name, TextBlock value)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Label(name, 12); label.Opacity = .65;
        row.Children.Add(label);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(value, 1); row.Children.Add(value);
        AutomationProperties.SetName(value, name);
        return row;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        StopPolling();
        _credentials = new Credentials("", "");
        var workers = _workers.ToArray();
        foreach (var worker in workers)
        {
            try { await worker; }
            catch (Exception ex) { App.LogException(ex); }
        }
        _workers.Clear();
        _pollGate.Dispose();
    }

#if DEBUG
    internal async Task VerifySmokeAsync()
    {
        // Deliberately do not invoke refresh: success requires automatic, visible-only polling.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (_samples >= 3 && _latest is { IsSupported: true, CpuPercent: not null, MemoryTotalBytes: > 0, DiskTotalBytes: > 0,
                    CpuCores: > 0, NetworkReceiveBytesPerSecond: not null, NetworkSendBytesPerSecond: not null, SwapTotalBytes: not null, SwapUsedBytes: not null }
                && !string.IsNullOrWhiteSpace(_latest.Hostname) && !string.IsNullOrWhiteSpace(_latest.OperatingSystem)
                && !string.IsNullOrWhiteSpace(_latest.CpuModel) && !string.IsNullOrWhiteSpace(_latest.LoadAverage)) return;
            if (_failureLatch is not null) break;
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"Automatic server monitoring did not populate: state={_connectionState}, active={_active}, loaded={_loaded}, samples={_samples}, status={_status.Text}, detail={_unavailable.Text}");
    }

    internal sealed record PreservationSnapshot(int Generation, int ServiceStarts, int RequestsStarted, int Samples, double[] History, string[] Values);

    internal PreservationSnapshot CapturePreservationSnapshot()
    {
        if (_latest is null || _samples < 2) throw new InvalidOperationException("Capture monitor preservation only after automatic metrics are populated.");
        return new(_generation, _serviceStarts, _requestsStarted, _samples, _cpuHistory.ToArray(), SnapshotValues());
    }

    internal void VerifyPausedSnapshot(PreservationSnapshot snapshot)
    {
        if (_active && _loaded) throw new InvalidOperationException("Monitor is not paused.");
        if (_generation != snapshot.Generation || _serviceStarts != snapshot.ServiceStarts || _requestsStarted != snapshot.RequestsStarted)
            throw new InvalidOperationException("Pausing the inspector restarted its service or requested new metrics.");
        if (_samples != snapshot.Samples || !_cpuHistory.SequenceEqual(snapshot.History) || !SnapshotValues().SequenceEqual(snapshot.Values))
            throw new InvalidOperationException("Pausing the inspector changed or cleared the rendered snapshot/history.");
    }

    internal async Task VerifyPreservedAsync(PreservationSnapshot snapshot)
    {
        if (_generation != snapshot.Generation || _serviceStarts != snapshot.ServiceStarts)
            throw new InvalidOperationException("Showing the inspector recreated its connection epoch/service.");
        if (_latest is null || _samples < snapshot.Samples || _cpuHistory.Count < Math.Min(snapshot.History.Length, 30)
            || _cpu.Text is "—" or "Sampling…" or "采样中…")
            throw new InvalidOperationException("Showing the inspector cleared metrics or their history.");
        if (_samples == snapshot.Samples && (!SnapshotValues().SequenceEqual(snapshot.Values) || !_cpuHistory.SequenceEqual(snapshot.History)))
            throw new InvalidOperationException("The retained monitor snapshot changed before a fresh sample.");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_samples <= snapshot.Samples && DateTime.UtcNow < deadline) await Task.Delay(100);
        if (_samples <= snapshot.Samples || _serviceStarts != snapshot.ServiceStarts || _generation != snapshot.Generation)
            throw new InvalidOperationException("Monitor did not resume polling on its preserved service.");
        if (_latest?.SwapTotalBytes == 0 && _swap.Text != T("Not configured", "未配置"))
            throw new InvalidOperationException("Zero swap capacity was not displayed as unconfigured.");
    }

    private string[] SnapshotValues() => [_hostname.Text, _operatingSystem.Text, _cpu.Text, _memoryDetail.Text, _swap.Text, _swapDetail.Text, _diskDetail.Text, _receive.Text, _send.Text, _updated.Text];

    internal object InspectMonitor() => new
    {
        active = _active, loaded = _loaded, state = _connectionState.ToString(), samples = _samples,
        hostname = _hostname.Text, operatingSystem = _operatingSystem.Text, cpu = _cpu.Text,
        memory = _memoryDetail.Text, swap = _swapDetail.Text, swapValue = _swap.Text, disk = _diskDetail.Text, receive = _receive.Text, send = _send.Text,
        historySamples = _cpuHistory.Count, status = _status.Text, width = ActualWidth, height = ActualHeight,
        failureLatched = _failureLatch is not null, consecutiveFailures = _consecutiveFailures,
        generation = _generation, serviceStarts = _serviceStarts, requestsStarted = _requestsStarted
    };
#endif
}
