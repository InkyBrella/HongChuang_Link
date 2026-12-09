using System.Diagnostics;
using System.Runtime.InteropServices;
using HongChuangLink.App.Dialogs;
using HongChuangLink.App.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace HongChuangLink.App;

public sealed partial class MainWindow : Window
{
    private readonly DiagnosticsHostService _diagnostics = new();
    private readonly string _receiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HongChuangLink");
    private ScreenShareWindow? _screenShareWindow;
    private bool _isClosingCleanedUp;
    private bool _pairDialogOpen;
    private string? _pendingShareFilePath;
    private string _pendingShareFileName = string.Empty;
    private long _pendingShareFileSize;
    private bool _shareBusy;
    private bool _hadActiveShareLastRefresh;
    private string _reverseShareNotice = string.Empty;
    private bool _reverseShareNoticeIsError;
    private bool _discoveryBusy;
    private bool _suppressDiscoverySettingsEvents;
    private bool _discoveryRefreshQueued;
    private string? _connectingDeviceId;
    private IReadOnlyList<PendingPairRequestSnapshot> _pendingPairRequests = [];
    private IReadOnlyList<DiscoveredDeviceSnapshot> _discoveredDevices = [];
    private IReadOnlyList<PairedDeviceSnapshot> _pairedDevices = [];
    private ConnectionPreferencesSnapshot _connectionPreferences =
        new(false, true, "defaultOnly");
    private readonly Dictionary<string, (string Name, bool IsOnline)> _previousDeviceStates = new(StringComparer.Ordinal);
    private bool _deviceStatesInitialized;
    private readonly DispatcherTimer _connectionNoticeTimer = new();
    private readonly DispatcherTimer _discoveryPruneTimer = new();

    public MainWindow()
    {
        InitializeComponent();
        ApplyBrandIcons();
        AppWindow.Resize(new SizeInt32(1160, 820));

        _connectionNoticeTimer.Interval = TimeSpan.FromSeconds(4);
        _connectionNoticeTimer.Tick += OnConnectionNoticeTimerTick;

        _discoveryPruneTimer.Interval = TimeSpan.FromSeconds(4);
        _discoveryPruneTimer.Tick += OnDiscoveryPruneTimerTick;
        _discoveryPruneTimer.Start();

        var candidates = DiagnosticsHostService.GetCandidateIpv4Addresses();
        NetworkInterfaceComboBox.ItemsSource = candidates;
        NetworkInterfaceComboBox.SelectedIndex = candidates.Count > 1 ? 1 : 0;

        PcNameTextBox.Text = Environment.MachineName;
        SyncDeviceName();
        SaveFolderTextBox.Text = Path.Combine(_receiveRoot, "inbox");

        AutoConnectModeComboBox.ItemsSource = new[]
        {
            "从不自动连接",
            "仅默认设备自动连接（推荐）",
            "所有已配对设备均自动连接",
        };

        Closed += OnMainWindowClosed;
        MainNavView.SelectedItem = NavDevicesItem;
        RefreshReceivedFiles();
        RefreshProbeUi();

        DiscoveryControlBridge.TrySubscribeStateChanged(_diagnostics, OnDevicesStateChanged);
        RefreshDiscoveryUi();
        RefreshDiscoverySettingsUi();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosingCleanedUp && _connectionPreferences.AutoScanEnabled)
            {
                _ = EnsureReceiveHostAsync();
            }
        });
    }

    private void ApplyBrandIcons()
    {
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }

            var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.png");
            if (File.Exists(pngPath))
            {
                BrandLogoImage.Source = new BitmapImage(new Uri(pngPath));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            // Keep window startup resilient if local icon assets are unavailable or locked.
        }
    }

    public void SelectNavSection(string tag)
    {
        DevicesSection.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        TransfersSection.Visibility = tag == "transfers" ? Visibility.Visible : Visibility.Collapsed;
        InboxSection.Visibility = tag == "inbox" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSection.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "inbox")
        {
            RefreshReceivedFiles();
        }
        else if (tag == "transfers")
        {
            RefreshReceivedFiles();
            RefreshReverseShareUi();
        }
        else if (tag == "devices")
        {
            RefreshReverseShareUi();
            RefreshDiscoveryUi();
        }
        else if (tag == "settings")
        {
            RefreshDiscoverySettingsUi();
        }
    }

    private static bool TryCopyTextToClipboard(string text, out string errorReason)
    {
        errorReason = string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            errorReason = "内容为空";
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(text);
                Clipboard.SetContent(pkg);
                return true;
            }
            catch (COMException ex)
            {
                errorReason = $"剪贴板正忙 0x{ex.HResult:X8}";
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                errorReason = ex.Message;
                return false;
            }
        }

        return false;
    }

    private void RefreshProbeUi()
    {
        ProbeStatusText.Text = _diagnostics.StatusMessage;
        ProbeCaTextBox.Text = _diagnostics.CaDerBase64;
        ProbePinTextBox.Text = _diagnostics.ServerPublicKeyPin;
        StartProbeButton.IsEnabled = !_diagnostics.IsRunning && !_shareBusy;
        StopProbeButton.IsEnabled = _diagnostics.IsRunning && !_shareBusy;
        StopSessionQuickButton.IsEnabled = _diagnostics.IsRunning && !_shareBusy;
        CheckProbeHealthButton.IsEnabled = _diagnostics.IsRunning && !_shareBusy;
        ProbeStateBadgeText.Text = _diagnostics.IsRunning ? $"运行中 ({_diagnostics.EndpointText})" : "未运行";

        var pairedDevices = DiscoveryControlBridge.GetPairedDevices(_diagnostics);
        var onlineDevices = pairedDevices.Where(d => d.IsOnline).ToList();
        var qrSessionPaired = _diagnostics.IsRunning && _diagnostics.Pairing is { IsPaired: true };

        if (!_diagnostics.IsRunning)
        {
            PairingSessionSummaryText.Text = "当前连接会话：未启动（点击「生成配对二维码」即可开启收发会话）";
            ScenarioBannerText.Text = "未启动连接会话 · 点击「配对二维码」开始连接鸿蒙手机";
        }
        else if (_diagnostics.Pairing is null)
        {
            PairingSessionSummaryText.Text = $"当前连接会话：仅诊断探针运行中（{_diagnostics.EndpointText}），如需配对收发请先点击「停止连接会话」。";
            ScenarioBannerText.Text = $"开发诊断探针运行中（{_diagnostics.EndpointText}）";
        }
        else if (onlineDevices.Count > 0)
        {
            var primaryName = string.IsNullOrWhiteSpace(onlineDevices[0].DeviceName)
                ? "鸿蒙手机"
                : onlineDevices[0].DeviceName;
            PairingSessionSummaryText.Text =
                $"已在线连接 {primaryName}（{_diagnostics.EndpointText}）· 可双向收发文件";
            ScenarioBannerText.Text =
                $"已在线连接 {primaryName}（{_diagnostics.EndpointText}）· 可双向收发文件";
        }
        else if (pairedDevices.Count > 0 || qrSessionPaired)
        {
            PairingSessionSummaryText.Text =
                $"已保存 {Math.Max(pairedDevices.Count, 1)} 台已授权手机（监听 {_diagnostics.EndpointText}），打开手机端应用将自动恢复在线连接，当前也可直接传输文件。";
            ScenarioBannerText.Text =
                $"已保存 {Math.Max(pairedDevices.Count, 1)} 台已授权手机（{_diagnostics.EndpointText}）· 待重连";
        }
        else
        {
            PairingSessionSummaryText.Text = $"当前连接会话：已监听 {_diagnostics.EndpointText}，等待鸿蒙手机扫码确认配对。";
            ScenarioBannerText.Text = $"监听中（{_diagnostics.EndpointText}）· 等待鸿蒙手机扫码确认";
        }

        RefreshReverseShareUi();
        RefreshDiscoveryUi();
    }

    private bool HasAuthorizedPairedDevice()
    {
        try
        {
            return DiscoveryControlBridge.GetPreferences(_diagnostics).HasAuthorizedPairedDevice;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return _diagnostics.IsRunning && _diagnostics.Pairing is { IsPaired: true };
        }
    }

    private void OnDevicesStateChanged()
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        if (_discoveryRefreshQueued)
        {
            return;
        }

        _discoveryRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _discoveryRefreshQueued = false;
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoveryUi();
                RefreshReverseShareUi();
            }
        });
    }

    private void SyncDeviceName()
    {
        var name = PcNameTextBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(name))
        {
            _diagnostics.DeviceName = name;
        }
    }

    private async Task EnsureReceiveHostAsync()
    {
        if (_isClosingCleanedUp || _shareBusy || _discoveryBusy)
        {
            return;
        }

        if (_diagnostics.IsRunning)
        {
            return;
        }

        SyncDeviceName();

        var ip = NetworkInterfaceComboBox.SelectedItem as string ?? "127.0.0.1";
        var portText = ProbePortTextBox.Text.Trim();
        var port = 8443;
        if (!int.TryParse(portText, out port) || port is < 1 or > 65535)
        {
            port = 8443;
            ProbePortTextBox.Text = "8443";
        }

        _discoveryBusy = true;
        try
        {
            await _diagnostics.StartAsync(ip, port, _receiveRoot);
        }
        finally
        {
            _discoveryBusy = false;
        }

        RefreshProbeUi();
        RefreshDiscoveryUi();
    }

    private void RefreshDiscoveryUi()
    {
        _connectionPreferences = DiscoveryControlBridge.GetPreferences(_diagnostics);

        _pendingPairRequests = DiscoveryControlBridge.GetPendingPairRequests(_diagnostics);
        _discoveredDevices = DiscoveryControlBridge.GetDiscoveredDevices(_diagnostics);
        _pairedDevices = DiscoveryControlBridge.GetPairedDevices(_diagnostics);

        if (_connectingDeviceId is not null &&
            _pairedDevices.Any(d => string.Equals(d.DeviceId, _connectingDeviceId, StringComparison.Ordinal) && d.IsOnline))
        {
            _connectingDeviceId = null;
        }

        UpdateConnectionNotices();

        RenderPendingPairRequests();
        RenderDiscoveredDevices();
        RenderPairedDevices();
    }

    private void UpdateConnectionNotices()
    {
        if (!_deviceStatesInitialized)
        {
            _previousDeviceStates.Clear();
            foreach (var device in _pairedDevices)
            {
                _previousDeviceStates[device.DeviceId] = (ResolveDeviceName(device), device.IsOnline);
            }
            _deviceStatesInitialized = true;

            var firstOnline = _pairedDevices.FirstOrDefault(device => device.IsOnline);
            if (firstOnline is not null)
            {
                var name = ResolveDeviceName(firstOnline);
                var ip = string.IsNullOrWhiteSpace(firstOnline.LastKnownIp) ? "地址未知" : firstOnline.LastKnownIp;
                ShowConnectionNotice(
                    "已连接",
                    BrushOf(0x1E, 0x8E, 0x3E),
                    $"手机已在线连接：{name}（{ip}）",
                    "已自动建立安全控制通道，可直接双向收发文件。");
            }

            return;
        }

        foreach (var device in _pairedDevices)
        {
            var name = ResolveDeviceName(device);
            if (!_previousDeviceStates.TryGetValue(device.DeviceId, out var previous))
            {
                if (device.IsOnline)
                {
                    var ip = string.IsNullOrWhiteSpace(device.LastKnownIp) ? "地址未知" : device.LastKnownIp;
                    ShowConnectionNotice(
                        "已连接",
                        BrushOf(0x1E, 0x8E, 0x3E),
                        $"手机已上线连接：{name}",
                        $"来源 IP：{ip} · 安全控制通道已建立，可直接双向收发文件。");
                }

                _previousDeviceStates[device.DeviceId] = (name, device.IsOnline);
                continue;
            }

            if (!previous.IsOnline && device.IsOnline)
            {
                var ip = string.IsNullOrWhiteSpace(device.LastKnownIp) ? "地址未知" : device.LastKnownIp;
                ShowConnectionNotice(
                    "已连接",
                    BrushOf(0x1E, 0x8E, 0x3E),
                    $"手机已上线连接：{name}",
                    $"来源 IP：{ip} · 安全控制通道已建立，可直接双向收发文件。");
            }
            else if (previous.IsOnline && !device.IsOnline)
            {
                ShowConnectionNotice(
                    "已断开",
                    BrushOf(0xD9, 0x77, 0x06),
                    $"手机控制连接已断开：{name}",
                    "手机回到前台且处于同一局域网时将按自动连接策略重连。");
            }

            _previousDeviceStates[device.DeviceId] = (name, device.IsOnline);
        }

        var latestIds = _pairedDevices.Select(device => device.DeviceId).ToHashSet(StringComparer.Ordinal);
        var removedIds = _previousDeviceStates.Keys.Where(id => !latestIds.Contains(id)).ToList();
        foreach (var removedId in removedIds)
        {
            var removedName = _previousDeviceStates[removedId].Name;
            ShowConnectionNotice(
                "已撤销",
                BrushOf(0xC0, 0x28, 0x28),
                $"已撤销设备授权：{removedName}",
                "该设备的连接凭证已立即作废。");
            _previousDeviceStates.Remove(removedId);
        }
    }

    private static string ResolveDeviceName(PairedDeviceSnapshot device) =>
        string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName;

    private void ShowConnectionNotice(string badge, SolidColorBrush badgeColor, string title, string detail)
    {
        ConnectionNoticeBadgeText.Text = badge;
        ConnectionNoticeBadgeBorder.Background = badgeColor;
        ConnectionNoticeTitleText.Text = title;
        ConnectionNoticeDetailText.Text = detail;
        ConnectionNoticeBanner.Visibility = Visibility.Visible;

        _connectionNoticeTimer.Stop();
        _connectionNoticeTimer.Start();
    }

    private void OnConnectionNoticeTimerTick(object? sender, object e)
    {
        _connectionNoticeTimer.Stop();
        ConnectionNoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void OnDiscoveryPruneTimerTick(object? sender, object e)
    {
        if (_isClosingCleanedUp || _discoveryBusy || _discoveredDevices.Count == 0)
        {
            return;
        }

        RefreshDiscoveryUi();
    }

    private void OnDismissConnectionNoticeClick(object sender, RoutedEventArgs e)
    {
        _connectionNoticeTimer.Stop();
        ConnectionNoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void RenderPendingPairRequests()
    {
        var pending = _pendingPairRequests.FirstOrDefault();
        if (pending is null)
        {
            PendingPairRequestBanner.Visibility = Visibility.Collapsed;
            PendingRequestCodeText.Text = "------";
            PendingRequestClientText.Text = string.Empty;
            PendingRequestRemoteText.Text = string.Empty;
            return;
        }

        PendingPairRequestBanner.Visibility = Visibility.Visible;
        PendingRequestCodeText.Text = string.IsNullOrWhiteSpace(pending.VerificationCode)
            ? "------"
            : pending.VerificationCode;
        PendingRequestClientText.Text = string.IsNullOrWhiteSpace(pending.ClientName)
            ? "未命名鸿蒙设备"
            : pending.ClientName;
        PendingRequestRemoteText.Text = string.IsNullOrWhiteSpace(pending.RemoteIp)
            ? "来源地址未知"
            : $"来源 IP：{pending.RemoteIp}" + FormatExpirySuffix(pending.ExpiresAtUtc);
        ApprovePairRequestButton.IsEnabled = !_discoveryBusy;
        RejectPairRequestButton.IsEnabled = !_discoveryBusy;
    }

    private static string FormatExpirySuffix(DateTimeOffset expiresAt)
    {
        if (expiresAt == default)
        {
            return string.Empty;
        }

        return $" · 请求将于 {expiresAt.ToLocalTime():HH:mm:ss} 过期";
    }

    private string _lastNearbySignature = "<uninitialized>";

    private void RenderDiscoveredDevices()
    {
        var scanningEnabled = _connectionPreferences.AutoScanEnabled;
        AutoScanBadgeBorder.Background = scanningEnabled ? BrushOf(0x1E, 0x8E, 0x3E) : BrushOf(0x6B, 0x72, 0x80);
        AutoScanBadgeText.Foreground = new SolidColorBrush(Colors.White);
        AutoScanBadgeText.Text = scanningEnabled ? "自动扫描已开启" : "自动扫描已关闭";
        ScanNowButton.IsEnabled = !_discoveryBusy;

        var visible = _discoveredDevices.Where(device => !device.IsAlreadyPaired).ToList();
        NearbyDevicesEmptyText.Text = "暂未发现同一局域网内正在等待连接的鸿蒙设备。请确认手机已打开鸿蒙互联并允许局域网发现，或点击「生成配对二维码」手动扫码连接。";
        NearbyDevicesEmptyText.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var signature = string.Join("\n", visible.Select(d =>
            $"{d.InstanceId}|{d.DeviceName}|{d.Platform}|{d.IpAddress}|{d.HttpsPort}"));
        if (string.Equals(_lastNearbySignature, signature, StringComparison.Ordinal))
        {
            return;
        }

        _lastNearbySignature = signature;
        NearbyDevicesHost.Children.Clear();
        foreach (var device in visible)
        {
            NearbyDevicesHost.Children.Add(CreateDiscoveredDeviceCard(device));
        }
    }

    private Border CreateDiscoveredDeviceCard(DiscoveredDeviceSnapshot device)
    {
        var card = CreateCardBorder();
        card.Padding = new Thickness(14, 12, 14, 12);

        var info = new StackPanel { Spacing = 4 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙设备" : device.DeviceName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        head.Children.Add(CreateBadge(
            string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform,
            BrushOf(0x0A, 0x59, 0xF7),
            new SolidColorBrush(Colors.White)));
        info.Children.Add(head);

        var endpoint = string.IsNullOrWhiteSpace(device.IpAddress)
            ? "地址待确认"
            : device.HttpsPort > 0
                ? $"{device.IpAddress}:{device.HttpsPort}"
                : device.IpAddress;
        info.Children.Add(new TextBlock
        {
            Text = $"局域网地址：{endpoint}",
            FontSize = 12,
            Foreground = SecondaryTextBrush(),
        });

        var hintParts = new List<string>();
        if (device.LastSeenUtc != default)
        {
            hintParts.Add($"最近发现 {device.LastSeenUtc.ToLocalTime():HH:mm:ss}");
        }
        hintParts.Add("在手机端选择本机名称即可发起连接请求");
        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", hintParts),
            FontSize = 11,
            Foreground = SecondaryTextBrush(),
            TextWrapping = TextWrapping.Wrap,
        });

        card.Child = info;
        return card;
    }

    private sealed class PairedDeviceCardRefs
    {
        public Border Card = null!;
        public TextBlock NameText = null!;
        public Border StatusBadge = null!;
        public TextBlock StatusBadgeText = null!;
        public Border DefaultBadge = null!;
        public TextBlock EndpointText = null!;
        public TextBlock TimeText = null!;
        public Button SetDefaultButton = null!;
        public Button ConnectButton = null!;
        public Button DisconnectButton = null!;
        public Button RevokeButton = null!;
        public string CurrentName = string.Empty;
    }

    private readonly Dictionary<string, PairedDeviceCardRefs> _pairedCardCache = new(StringComparer.Ordinal);

    private void RenderPairedDevices()
    {
        PairedDevicesCountText.Text = $"{_pairedDevices.Count} 台";
        PairedDevicesEmptyText.Visibility = _pairedDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var presentIds = new HashSet<string>(_pairedDevices.Select(d => d.DeviceId), StringComparer.Ordinal);
        foreach (var staleId in _pairedCardCache.Keys.Where(id => !presentIds.Contains(id)).ToList())
        {
            PairedDevicesHost.Children.Remove(_pairedCardCache[staleId].Card);
            _pairedCardCache.Remove(staleId);
        }

        for (var i = 0; i < _pairedDevices.Count; i++)
        {
            var device = _pairedDevices[i];
            if (!_pairedCardCache.TryGetValue(device.DeviceId, out var refs))
            {
                refs = CreatePairedDeviceCardRefs(device);
                _pairedCardCache[device.DeviceId] = refs;
            }

            var currentIndex = PairedDevicesHost.Children.IndexOf(refs.Card);
            if (currentIndex < 0)
            {
                PairedDevicesHost.Children.Insert(i, refs.Card);
            }
            else if (currentIndex != i)
            {
                PairedDevicesHost.Children.RemoveAt(currentIndex);
                PairedDevicesHost.Children.Insert(i, refs.Card);
            }

            var displayName = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName;
            refs.CurrentName = displayName;
            if (refs.NameText.Text != displayName)
            {
                refs.NameText.Text = displayName;
            }

            var statusText = device.IsOnline ? "在线" : "离线";
            if (refs.StatusBadgeText.Text != statusText)
            {
                refs.StatusBadgeText.Text = statusText;
                refs.StatusBadge.Background = device.IsOnline
                    ? BrushOf(0x1E, 0x8E, 0x3E)
                    : BrushOf(0x6B, 0x72, 0x80);
            }

            var showDefaultBadge = device.IsDefault;
            var defaultBadgeVisibility = showDefaultBadge ? Visibility.Visible : Visibility.Collapsed;
            if (refs.DefaultBadge.Visibility != defaultBadgeVisibility)
            {
                refs.DefaultBadge.Visibility = defaultBadgeVisibility;
            }

            var platformText = string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform;
            var ipText = string.IsNullOrWhiteSpace(device.LastKnownIp) ? "上次地址未知" : device.LastKnownIp;
            var endpointText = $"{platformText} · 上次连接 IP：{ipText}";
            if (refs.EndpointText.Text != endpointText)
            {
                refs.EndpointText.Text = endpointText;
            }

            var timeParts = new List<string>();
            if (device.LastSeenUtc != default)
            {
                timeParts.Add($"最近连接 {device.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            }
            if (device.PairedAtUtc != default)
            {
                timeParts.Add($"授权于 {device.PairedAtUtc.ToLocalTime():yyyy-MM-dd}");
            }
            var timeText = string.Join(" · ", timeParts);
            if (refs.TimeText.Text != timeText)
            {
                refs.TimeText.Text = timeText;
            }
            var timeVisibility = timeParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (refs.TimeText.Visibility != timeVisibility)
            {
                refs.TimeText.Visibility = timeVisibility;
            }

            var setDefaultVisibility = _pairedDevices.Count > 1 && !device.IsDefault
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (refs.SetDefaultButton.Visibility != setDefaultVisibility)
            {
                refs.SetDefaultButton.Visibility = setDefaultVisibility;
            }

            var isConnectingThis = string.Equals(_connectingDeviceId, device.DeviceId, StringComparison.Ordinal);
            var connectLabel = isConnectingThis ? "连接中…" : "连接";
            if (refs.ConnectButton.Content as string != connectLabel)
            {
                refs.ConnectButton.Content = connectLabel;
            }
            var canConnect = !device.IsOnline && _connectingDeviceId is null && !_discoveryBusy;
            if (refs.ConnectButton.IsEnabled != canConnect)
            {
                refs.ConnectButton.IsEnabled = canConnect;
            }

            var canDisconnect = device.IsOnline && _connectingDeviceId is null && !_discoveryBusy;
            if (refs.DisconnectButton.IsEnabled != canDisconnect)
            {
                refs.DisconnectButton.IsEnabled = canDisconnect;
            }

            var canRevoke = !_discoveryBusy;
            if (refs.RevokeButton.IsEnabled != canRevoke)
            {
                refs.RevokeButton.IsEnabled = canRevoke;
            }
        }
    }

    private PairedDeviceCardRefs CreatePairedDeviceCardRefs(PairedDeviceSnapshot device)
    {
        var refs = new PairedDeviceCardRefs();
        var deviceId = device.DeviceId;
        refs.CurrentName = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName;

        refs.Card = CreateCardBorder();
        refs.Card.Padding = new Thickness(14, 12, 14, 12);
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 4 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        refs.NameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        head.Children.Add(refs.NameText);

        refs.StatusBadgeText = new TextBlock
        {
            Text = device.IsOnline ? "在线" : "离线",
            Foreground = new SolidColorBrush(Colors.White),
        };
        refs.StatusBadge = CreateBadge(
            refs.StatusBadgeText,
            device.IsOnline ? BrushOf(0x1E, 0x8E, 0x3E) : BrushOf(0x6B, 0x72, 0x80));
        head.Children.Add(refs.StatusBadge);

        refs.DefaultBadge = CreateBadge("★ 默认设备", BrushOf(0xF5, 0xA6, 0x23), new SolidColorBrush(Colors.White));
        refs.DefaultBadge.Visibility = device.IsDefault ? Visibility.Visible : Visibility.Collapsed;
        head.Children.Add(refs.DefaultBadge);

        info.Children.Add(head);

        refs.EndpointText = new TextBlock
        {
            Text = $"{(string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform)} · 上次连接 IP：{(string.IsNullOrWhiteSpace(device.LastKnownIp) ? "上次地址未知" : device.LastKnownIp)}",
            FontSize = 12,
            Foreground = SecondaryTextBrush(),
        };
        info.Children.Add(refs.EndpointText);

        refs.TimeText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = SecondaryTextBrush(),
        };
        info.Children.Add(refs.TimeText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        refs.SetDefaultButton = new Button
        {
            Content = "设为默认",
            Visibility = _pairedDevices.Count > 1 && !device.IsDefault ? Visibility.Visible : Visibility.Collapsed,
        };
        refs.SetDefaultButton.Click += async (_, _) => await SetDefaultDeviceAsync(deviceId);
        actions.Children.Add(refs.SetDefaultButton);

        refs.ConnectButton = new Button
        {
            Content = "连接",
            IsEnabled = !device.IsOnline && _connectingDeviceId is null && !_discoveryBusy,
        };
        refs.ConnectButton.Click += async (_, _) => await ConnectPairedDeviceAsync(deviceId, refs.CurrentName);
        actions.Children.Add(refs.ConnectButton);

        refs.DisconnectButton = new Button
        {
            Content = "断开连接",
            IsEnabled = device.IsOnline && _connectingDeviceId is null && !_discoveryBusy,
        };
        refs.DisconnectButton.Click += async (_, _) => await DisconnectPairedDeviceAsync(deviceId, refs.CurrentName);
        actions.Children.Add(refs.DisconnectButton);

        refs.RevokeButton = new Button
        {
            Content = "删除配对并撤销授权",
            IsEnabled = _connectingDeviceId is null && !_discoveryBusy,
            Background = BrushOf(0xC0, 0x28, 0x28),
            Foreground = new SolidColorBrush(Colors.White),
        };
        refs.RevokeButton.Click += async (_, _) => await RevokeDeviceAsync(deviceId);
        actions.Children.Add(refs.RevokeButton);

        grid.Children.Add(info);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        refs.Card.Child = grid;
        return refs;
    }

    private async Task SetDefaultDeviceAsync(string deviceId)
    {
        if (_discoveryBusy || _isClosingCleanedUp || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        _discoveryBusy = true;
        try
        {
            await DiscoveryControlBridge.SetDefaultDeviceAsync(_diagnostics, deviceId);
        }
        finally
        {
            _discoveryBusy = false;
            RefreshDiscoveryUi();
        }
    }

    private async Task RevokeDeviceAsync(string deviceId)
    {
        if (_discoveryBusy || _isClosingCleanedUp || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        _discoveryBusy = true;
        try
        {
            await DiscoveryControlBridge.RevokePairedDeviceAsync(_diagnostics, deviceId);
        }
        finally
        {
            _discoveryBusy = false;
            RefreshDiscoveryUi();
            RefreshReverseShareUi();
        }
    }

    private async Task ConnectPairedDeviceAsync(string deviceId, string deviceName)
    {
        if (_discoveryBusy || _connectingDeviceId is not null || _isClosingCleanedUp || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        if (!_diagnostics.IsRunning)
        {
            await EnsureReceiveHostAsync();
        }

        _connectingDeviceId = deviceId;
        RefreshDiscoveryUi();
        try
        {
            var connected = await DiscoveryControlBridge.ConnectPairedDeviceAsync(_diagnostics, deviceId);
            if (!connected)
            {
                ShowConnectionNotice(
                    "未响应",
                    BrushOf(0xD9, 0x77, 0x06),
                    $"未能连接到：{deviceName}",
                    "请确认手机已打开鸿窗互联并处于同一局域网。");
            }
        }
        finally
        {
            _connectingDeviceId = null;
            RefreshDiscoveryUi();
        }
    }

    private async Task DisconnectPairedDeviceAsync(string deviceId, string deviceName)
    {
        if (_discoveryBusy || _connectingDeviceId is not null || _isClosingCleanedUp || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        _discoveryBusy = true;
        var disconnected = false;
        try
        {
            disconnected = await DiscoveryControlBridge.DisconnectPairedDeviceAsync(_diagnostics, deviceId);
            if (disconnected)
            {
                _previousDeviceStates[deviceId] = (deviceName, false);
                ShowConnectionNotice(
                    "已断开",
                    BrushOf(0x6B, 0x72, 0x80),
                    $"已断开连接：{deviceName}",
                    "手动断开后不会自动重连，点击「连接」可随时恢复。");
            }
        }
        finally
        {
            _discoveryBusy = false;
            RefreshDiscoveryUi();
        }
    }

    private async void OnApprovePairRequestClick(object sender, RoutedEventArgs e)
    {
        var pending = _pendingPairRequests.FirstOrDefault();
        if (pending is null || _discoveryBusy)
        {
            return;
        }

        _discoveryBusy = true;
        ApprovePairRequestButton.IsEnabled = false;
        RejectPairRequestButton.IsEnabled = false;
        try
        {
            await DiscoveryControlBridge.ApprovePairRequestAsync(_diagnostics, pending.RequestId);
        }
        finally
        {
            _discoveryBusy = false;
            RefreshDiscoveryUi();
            RefreshReverseShareUi();
        }
    }

    private async void OnRejectPairRequestClick(object sender, RoutedEventArgs e)
    {
        var pending = _pendingPairRequests.FirstOrDefault();
        if (pending is null || _discoveryBusy)
        {
            return;
        }

        _discoveryBusy = true;
        ApprovePairRequestButton.IsEnabled = false;
        RejectPairRequestButton.IsEnabled = false;
        try
        {
            await DiscoveryControlBridge.RejectPairRequestAsync(_diagnostics, pending.RequestId);
        }
        finally
        {
            _discoveryBusy = false;
            RefreshDiscoveryUi();
        }
    }

    private async void OnScanNowClick(object sender, RoutedEventArgs e)
    {
        if (_discoveryBusy)
        {
            return;
        }

        ScanNowButton.IsEnabled = false;
        try
        {
            if (!_diagnostics.IsRunning)
            {
                await EnsureReceiveHostAsync();
            }

            _discoveryBusy = true;
            try
            {
                await DiscoveryControlBridge.ScanNowAsync(_diagnostics);
            }
            finally
            {
                _discoveryBusy = false;
            }
        }
        finally
        {
            ScanNowButton.IsEnabled = true;
            RefreshDiscoveryUi();
        }
    }

    private void RefreshDiscoverySettingsUi()
    {
        _connectionPreferences = DiscoveryControlBridge.GetPreferences(_diagnostics);

        _suppressDiscoverySettingsEvents = true;
        try
        {
            AutoScanToggleSwitch.IsOn = _connectionPreferences.AutoScanEnabled;
            AutoConnectModeComboBox.SelectedIndex = _connectionPreferences.AutoConnectMode switch
            {
                "never" => 0,
                "allPaired" => 2,
                _ => 1,
            };
        }
        finally
        {
            _suppressDiscoverySettingsEvents = false;
        }

        AutoScanToggleSwitch.IsEnabled = true;
        AutoConnectModeComboBox.IsEnabled = true;
        DiscoverySettingsHintText.Text = "已启用局域网自动发现与自动连接设置，改动会立即保存。";
        DiscoverySettingsHintText.Visibility = Visibility.Visible;
    }

    private async void OnAutoScanToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressDiscoverySettingsEvents)
        {
            return;
        }

        await SaveDiscoveryPreferencesAsync(AutoScanToggleSwitch.IsOn, CurrentAutoConnectMode());
    }

    private async void OnAutoConnectModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDiscoverySettingsEvents || AutoConnectModeComboBox.SelectedIndex < 0)
        {
            return;
        }

        await SaveDiscoveryPreferencesAsync(AutoScanToggleSwitch.IsOn, ModeFromIndex(AutoConnectModeComboBox.SelectedIndex));
    }

    private static string ModeFromIndex(int index) => index switch
    {
        0 => "never",
        2 => "allPaired",
        _ => "defaultOnly",
    };

    private string CurrentAutoConnectMode() => ModeFromIndex(AutoConnectModeComboBox.SelectedIndex);

    private async Task SaveDiscoveryPreferencesAsync(bool autoScanEnabled, string mode)
    {
        if (_discoveryBusy)
        {
            return;
        }

        _discoveryBusy = true;
        try
        {
            await DiscoveryControlBridge.UpdatePreferencesAsync(_diagnostics, autoScanEnabled, mode);
        }
        finally
        {
            _discoveryBusy = false;
        }

        _connectionPreferences = new ConnectionPreferencesSnapshot(
            _connectionPreferences.HasAuthorizedPairedDevice,
            autoScanEnabled,
            mode);
        RefreshDiscoverySettingsUi();
        RefreshDiscoveryUi();
    }

    private void RefreshReverseShareUi()
    {
        var paired = HasAuthorizedPairedDevice();
        var shareStatus = ReverseShareBridge.GetStatus(_diagnostics);

        if (_hadActiveShareLastRefresh && !shareStatus.IsActive && !_shareBusy && string.IsNullOrEmpty(_reverseShareNotice))
        {
            _reverseShareNotice = paired
                ? "当前活动分享已结束或因源文件变化自动失效。"
                : "连接会话已停止，原文件分享已关闭。";
            _reverseShareNoticeIsError = !paired;
        }
        _hadActiveShareLastRefresh = shareStatus.IsActive;

        ReverseShareBusyRing.IsActive = _shareBusy;
        ReverseShareBusyRing.Visibility = _shareBusy ? Visibility.Visible : Visibility.Collapsed;

        PickShareFileButton.IsEnabled = !_shareBusy;
        RefreshShareStatusButton.IsEnabled = !_shareBusy;

        var hasPending = !string.IsNullOrEmpty(_pendingShareFilePath);
        PendingSharePanel.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
        if (hasPending)
        {
            PendingShareTitleText.Text = $"待确认文件：{_pendingShareFileName}";
            PendingShareMetaText.Text = $"文件大小：{FormatFileSize(_pendingShareFileSize)}（{_pendingShareFileSize:N0} 字节）";
            PendingShareReplaceHintText.Visibility = shareStatus.IsActive ? Visibility.Visible : Visibility.Collapsed;
            ConfirmShareButton.IsEnabled = !_shareBusy;
            ClearPendingShareButton.IsEnabled = !_shareBusy;
        }

        ActiveSharePanel.Visibility = shareStatus.IsActive ? Visibility.Visible : Visibility.Collapsed;

        if (shareStatus.IsActive)
        {
            var sizeVal = shareStatus.Size ?? 0L;
            var chunkVal = shareStatus.ChunkSize ?? 0;
            ActiveShareFileNameText.Text = $"正在分享：{shareStatus.FileName}";
            ActiveShareMetaText.Text = $"大小：{FormatFileSize(sizeVal)}（{sizeVal:N0} 字节）  ·  分块大小：{FormatFileSize(chunkVal)}";
            ActiveShareShaText.Text = $"SHA-256：{shareStatus.Sha256}";
            CancelShareButton.IsEnabled = !_shareBusy;
        }

        // Top badge state
        if (_shareBusy)
        {
            SetShareBadge("处理中…", BrushOf(0x0A, 0x59, 0xF7), new SolidColorBrush(Colors.White));
        }
        else if (shareStatus.IsActive)
        {
            SetShareBadge("分享生效中 · 等待手机下载", BrushOf(0x1E, 0x8E, 0x3E), new SolidColorBrush(Colors.White));
        }
        else if (!paired)
        {
            SetShareBadge("未配对", BrushOf(0x6B, 0x72, 0x80), new SolidColorBrush(Colors.White));
        }
        else if (hasPending)
        {
            SetShareBadge("已配对 · 待确认分享", BrushOf(0x0A, 0x59, 0xF7), new SolidColorBrush(Colors.White));
        }
        else
        {
            SetShareBadge("已配对 · 待选文件", BrushOf(0x25, 0x63, 0xEB), new SolidColorBrush(Colors.White));
        }

        // Status message text
        if (!string.IsNullOrEmpty(_reverseShareNotice))
        {
            ReverseShareStatusText.Text = _reverseShareNotice;
            ReverseShareStatusText.Foreground = _reverseShareNoticeIsError
                ? BrushOf(0xFF, 0x6B, 0x6B)
                : SecondaryTextBrush();
        }
        else if (shareStatus.IsActive)
        {
            ReverseShareStatusText.Text = "分享已就绪。请在已配对的鸿蒙手机进入「接收电脑分享」，点击「查找 Windows 分享」查看并下载。";
            ReverseShareStatusText.Foreground = SecondaryTextBrush();
        }
        else if (!paired)
        {
            ReverseShareStatusText.Text = "当前未配对鸿蒙手机。请先点击上方「生成配对二维码」并在手机端扫码确认，然后再确认分享文件。";
            ReverseShareStatusText.Foreground = SecondaryTextBrush();
        }
        else
        {
            ReverseShareStatusText.Text = "已与鸿蒙手机建立当前会话配对。点击「选择文件…」挑选一个要发往手机的文件。";
            ReverseShareStatusText.Foreground = SecondaryTextBrush();
        }
    }

    private void SetShareBadge(string text, SolidColorBrush bg, SolidColorBrush fg)
    {
        ReverseShareBadgeBorder.Background = bg;
        ReverseShareBadgeText.Text = text;
        ReverseShareBadgeText.Foreground = fg;
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }

        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private async void OnPickShareFileClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy || _isClosingCleanedUp)
        {
            return;
        }

        _shareBusy = true;
        RefreshProbeUi();
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var picked = await picker.PickSingleFileAsync();
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path))
            {
                return;
            }

            var info = new FileInfo(picked.Path);
            if (!info.Exists)
            {
                _reverseShareNotice = "所选文件不存在或无法访问，请重新选择。";
                _reverseShareNoticeIsError = true;
                return;
            }

            const long maxBytes = 8L * 1024 * 1024 * 1024;
            if (info.Length > maxBytes)
            {
                _reverseShareNotice = "所选文件超过 8 GiB 协议上限，请选择不超过 8 GiB 的单个文件。";
                _reverseShareNoticeIsError = true;
                return;
            }

            _pendingShareFilePath = info.FullName;
            _pendingShareFileName = info.Name;
            _pendingShareFileSize = info.Length;
            _reverseShareNotice = "已选定文件，请核对文件名和大小后点击「确认分享」。";
            _reverseShareNoticeIsError = false;
        }
        catch (Exception ex)
        {
            _reverseShareNotice = $"打开文件选择器失败：{ex.Message}";
            _reverseShareNoticeIsError = true;
        }
        finally
        {
            _shareBusy = false;
            RefreshProbeUi();
        }
    }

    private async void OnConfirmShareClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy || _isClosingCleanedUp || string.IsNullOrEmpty(_pendingShareFilePath))
        {
            return;
        }

        if (!HasAuthorizedPairedDevice())
        {
            _reverseShareNotice = "当前尚未完成鸿蒙手机配对。请先点击「生成配对二维码」由手机扫码确认配对，或等待手机发出的连接请求并审批，再点击「确认分享」。";
            _reverseShareNoticeIsError = true;
            RefreshReverseShareUi();
            return;
        }

        if (!_diagnostics.IsRunning)
        {
            _reverseShareNotice = "文件接收会话未运行，正在自动开启接收宿主…";
            _reverseShareNoticeIsError = false;
            RefreshReverseShareUi();
            await EnsureReceiveHostAsync();
            if (!_diagnostics.IsRunning)
            {
                _reverseShareNotice = "无法开启文件接收会话，请检查监听网卡与端口后重试。";
                _reverseShareNoticeIsError = true;
                RefreshReverseShareUi();
                return;
            }
        }

        var selectedPath = _pendingShareFilePath;
        _shareBusy = true;
        _reverseShareNotice = "正在读取文件并计算 SHA-256 校验值，请稍候…";
        _reverseShareNoticeIsError = false;
        RefreshProbeUi();
        try
        {
            var status = await ReverseShareBridge.PublishAsync(_diagnostics, selectedPath);
            if (status.IsActive)
            {
                _pendingShareFilePath = null;
                _pendingShareFileName = string.Empty;
                _pendingShareFileSize = 0;
                _reverseShareNotice = $"「{status.FileName}」已发布分享，等待已配对手机查找并下载。";
                _reverseShareNoticeIsError = false;
            }
            else
            {
                _reverseShareNotice = "未能建立活动分享，请检查所选文件后重试。";
                _reverseShareNoticeIsError = true;
            }
        }
        catch (Exception ex)
        {
            _reverseShareNotice = $"无法发布文件分享：{ex.Message}";
            _reverseShareNoticeIsError = true;
        }
        finally
        {
            _shareBusy = false;
            RefreshProbeUi();
        }
    }

    private void OnClearPendingShareClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy)
        {
            return;
        }

        _pendingShareFilePath = null;
        _pendingShareFileName = string.Empty;
        _pendingShareFileSize = 0;
        _reverseShareNotice = "已清除待确认的所选文件。";
        _reverseShareNoticeIsError = false;
        RefreshReverseShareUi();
    }

    private async void OnCancelShareClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy || _isClosingCleanedUp)
        {
            return;
        }

        _shareBusy = true;
        _reverseShareNotice = "正在取消当前分享…";
        _reverseShareNoticeIsError = false;
        RefreshProbeUi();
        try
        {
            await ReverseShareBridge.CancelAsync(_diagnostics);
            _hadActiveShareLastRefresh = false;
            _reverseShareNotice = "已取消当前文件分享，旧分享已失效，手机端无法继续下载。";
            _reverseShareNoticeIsError = false;
        }
        catch (Exception ex)
        {
            _reverseShareNotice = $"取消分享时出现异常：{ex.Message}";
            _reverseShareNoticeIsError = true;
        }
        finally
        {
            _shareBusy = false;
            RefreshProbeUi();
        }
    }

    private void OnRefreshShareStatusClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy)
        {
            return;
        }

        _reverseShareNotice = string.Empty;
        _reverseShareNoticeIsError = false;
        RefreshProbeUi();
    }

    private void OnGoToInboxClick(object sender, RoutedEventArgs e)
    {
        MainNavView.SelectedItem = NavInboxItem;
    }

    private async void OnStartProbeClick(object sender, RoutedEventArgs e)
    {
        SyncDeviceName();
        var ip = NetworkInterfaceComboBox.SelectedItem as string ?? "127.0.0.1";
        if (!int.TryParse(ProbePortTextBox.Text.Trim(), out var port))
        {
            ProbeStatusText.Text = "请输入 1–65535 之间的数字端口。";
            return;
        }

        StartProbeButton.IsEnabled = false;
        await _diagnostics.StartAsync(ip, port);
        RefreshProbeUi();
    }

    private async void OnStopProbeClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy)
        {
            return;
        }

        StopProbeButton.IsEnabled = false;
        StopSessionQuickButton.IsEnabled = false;
        await _diagnostics.StopHostAsync();
        _hadActiveShareLastRefresh = false;
        _reverseShareNotice = "连接会话已停止，配对凭证与当前文件分享已一并关闭。";
        _reverseShareNoticeIsError = false;
        RefreshProbeUi();
    }

    private async void OnCheckProbeHealthClick(object sender, RoutedEventArgs e)
    {
        CheckProbeHealthButton.IsEnabled = false;
        var res = await _diagnostics.VerifyHealthAsync();
        ProbeStatusText.Text = res;
        CheckProbeHealthButton.IsEnabled = _diagnostics.IsRunning;
    }

    private void OnCopyProbeCaClick(object sender, RoutedEventArgs e)
    {
        if (TryCopyTextToClipboard(ProbeCaTextBox.Text, out var err))
        {
            ProbeStatusText.Text = "已复制临时 CA 到剪贴板。";
        }
        else
        {
            ProbeStatusText.Text = $"未能写入剪贴板（{err}），可直接从文本框全选复制。";
        }
    }

    private void OnCopyProbePinClick(object sender, RoutedEventArgs e)
    {
        if (TryCopyTextToClipboard(ProbePinTextBox.Text, out var err))
        {
            ProbeStatusText.Text = "已复制服务器公钥 PIN 到剪贴板。";
        }
        else
        {
            ProbeStatusText.Text = $"未能写入剪贴板（{err}），可直接从文本框全选复制。";
        }
    }

    private async void OnOpenPairQrClick(object sender, RoutedEventArgs e)
    {
        if (RootLayout.XamlRoot is null || _pairDialogOpen || _isClosingCleanedUp)
        {
            return;
        }

        _pairDialogOpen = true;
        MainNavView.SelectedItem = NavDevicesItem;
        try
        {
            SyncDeviceName();

            if (_diagnostics.IsRunning && _diagnostics.Pairing is null)
            {
                ProbeStatusText.Text = "请先停止诊断宿主，再开启文件接收会话。";
                return;
            }

            if (!_diagnostics.IsRunning)
            {
                var ip = NetworkInterfaceComboBox.SelectedItem as string ?? "127.0.0.1";
                if (!int.TryParse(ProbePortTextBox.Text.Trim(), out var port))
                {
                    ProbeStatusText.Text = "请输入 1–65535 之间的数字端口。";
                    return;
                }

                StartProbeButton.IsEnabled = false;
                await _diagnostics.StartAsync(ip, port, _receiveRoot);
                RefreshProbeUi();
            }

            if (_isClosingCleanedUp || _diagnostics.Pairing is not { } pairing)
            {
                return;
            }
            if (pairing.IsPaired && !pairing.AllowsMultipleDevices)
            {
                ProbeStatusText.Text = "当前会话已配对一台手机。要更换设备，请停止接收并重新生成配对码。";
                return;
            }

            var pcName = string.IsNullOrWhiteSpace(PcNameTextBox.Text) ? Environment.MachineName : PcNameTextBox.Text.Trim();
            var dialog = PairingQrDialogBuilder.Create(RootLayout.XamlRoot, pcName, _diagnostics, pairing);
            await dialog.ShowAsync();
            if (pairing.IsPaired && _diagnostics.Pairing == pairing)
            {
                ProbeStatusText.Text = $"手机已配对，正在接收：{_diagnostics.EndpointText}";
                _reverseShareNotice = string.Empty;
                _reverseShareNoticeIsError = false;
            }
            RefreshProbeUi();
        }
        finally
        {
            _pairDialogOpen = false;
        }
    }

    private void OnOpenScreenShareWindowClick(object sender, RoutedEventArgs e)
    {
        if (_screenShareWindow is null)
        {
            var devName = _diagnostics.IsRunning && _diagnostics.Pairing is { IsPaired: true }
                ? "已配对鸿蒙手机"
                : "待连接鸿蒙手机";
            _screenShareWindow = new ScreenShareWindow(devName, reason =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    ScenarioBannerText.Text = $"投屏会话已结束：{reason}（画面已清空）。";
                });
                _screenShareWindow = null;
            });
        }

        _screenShareWindow.Activate();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            SelectNavSection(tag);
        }
    }

    private async void OnOpenSaveFolderClick(object sender, RoutedEventArgs e)
    {
        var dir = SaveFolderTextBox.Text;
        Directory.CreateDirectory(dir);
        await Launcher.LaunchFolderPathAsync(dir);
    }

    private void OnRefreshReceivedFilesClick(object sender, RoutedEventArgs e) => RefreshReceivedFiles();

    private void RefreshReceivedFiles()
    {
        FileInfo[] files;
        try
        {
            var inbox = new DirectoryInfo(Path.Combine(_receiveRoot, "inbox"));
            files = inbox.Exists
                ? inbox.EnumerateFiles().OrderByDescending(file => file.LastWriteTimeUtc).Take(50).ToArray()
                : Array.Empty<FileInfo>();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            files = Array.Empty<FileInfo>();
        }

        var summary = files.Length == 0
            ? "接收目录暂无文件。配对后从鸿蒙手机发送的文件将保存在此处。"
            : $"共展示最近 {files.Length} 个已接收文件";
        ReceivedFilesStatus.Text = summary;
        TransfersInboxSummaryText.Text = summary;

        ReceivedFilesCardsHost.Children.Clear();
        if (files.Length == 0)
        {
            var empty = CreateCardBorder();
            empty.Child = new TextBlock
            {
                Text = summary,
                FontSize = 13,
                Foreground = SecondaryTextBrush(),
                TextWrapping = TextWrapping.Wrap,
            };
            ReceivedFilesCardsHost.Children.Add(empty);
            return;
        }

        foreach (var file in files)
        {
            ReceivedFilesCardsHost.Children.Add(CreateReceivedFileCard(file));
        }
    }

    private Border CreateReceivedFileCard(FileInfo file)
    {
        var card = CreateCardBorder();
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 6 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(CreateBadge("文件", BrushOf(0x0A, 0x59, 0xF7), new SolidColorBrush(Colors.White)));
        var name = new TextBlock
        {
            Text = file.Name,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(name, file.Name);
        head.Children.Add(name);
        info.Children.Add(head);

        info.Children.Add(new TextBlock
        {
            Text = $"{FormatFileSize(file.Length)}（{file.Length:N0} 字节） · {file.LastWriteTime:yyyy-MM-dd HH:mm:ss}",
            FontSize = 12,
            Foreground = SecondaryTextBrush(),
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var openFileButton = new Button { Content = "打开文件" };
        var fullPath = file.FullName;
        openFileButton.Click += (_, _) => OpenReceivedFile(fullPath);
        actions.Children.Add(openFileButton);

        var openFolderButton = new Button { Content = "打开目录" };
        openFolderButton.Click += OnOpenSaveFolderClick;
        actions.Children.Add(openFolderButton);

        grid.Children.Add(info);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private async void OpenReceivedFile(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (await Launcher.LaunchFileAsync(file))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or ArgumentException or COMException)
        {
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
        }
    }

    private void OnNavShortcut1(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { MainNavView.SelectedItem = NavDevicesItem; a.Handled = true; }
    private void OnNavShortcut2(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { MainNavView.SelectedItem = NavTransfersItem; a.Handled = true; }
    private void OnNavShortcut3(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { MainNavView.SelectedItem = NavInboxItem; a.Handled = true; }
    private void OnNavShortcut4(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { MainNavView.SelectedItem = NavSettingsItem; a.Handled = true; }

    private async void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        _isClosingCleanedUp = true;
        _connectionNoticeTimer.Stop();
        _discoveryPruneTimer.Stop();
        args.Handled = true;
        try
        {
            _screenShareWindow?.Close();
            _screenShareWindow = null;
            await _diagnostics.DisposeAsync();
        }
        finally
        {
            Close();
        }
    }

    private static Border CreateCardBorder() => new()
    {
        Background = Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] as Brush,
        CornerRadius = new CornerRadius(10),
        BorderBrush = Application.Current.Resources["CardStrokeColorDefaultBrush"] as Brush,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(16),
    };

    private static Brush SecondaryTextBrush() =>
        Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush
        ?? new SolidColorBrush(Color.FromArgb(255, 150, 160, 175));

    private static Border CreateBadge(string text, SolidColorBrush bg, SolidColorBrush fg) =>
        CreateBadge(new TextBlock { Text = text, FontSize = 11, Foreground = fg }, bg);

    private static Border CreateBadge(UIElement content, SolidColorBrush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 2, 8, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = content,
    };

    private static SolidColorBrush BrushOf(byte r, byte g, byte b) =>
        new(Color.FromArgb(255, r, g, b));
}
