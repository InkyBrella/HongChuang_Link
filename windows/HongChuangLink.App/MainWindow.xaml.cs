using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using HongChuangLink.App.Dialogs;
using HongChuangLink.App.Services;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Xml.Dom;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Notifications;
using WinRT.Interop;

namespace HongChuangLink.App;

public sealed partial class MainWindow : Window
{
    private readonly DiagnosticsHostService _diagnostics = new();
    private readonly DesktopPreferencesStore _desktopPreferences = new();
    private readonly SystemTrayService _tray = new();
    private ShellSendIpcService? _shellSendIpc;
    private readonly Queue<string> _outgoingFileQueue = new();
    private int _outgoingQueueTotal;
    private int _outgoingQueueSent;
    private string? _activeQueueOfferId;
    private bool _advancingQueue;
    private nint _hwnd;
    private bool _allowRealClose;
    private bool _suppressDesktopPrefEvents;
    private bool _suppressRemoteInputEvents;
    private readonly string _receiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HongChuangLink");
    private ScreenShareWindow? _screenShareWindow;
    private bool _isClosingCleanedUp;
    private bool _pairDialogOpen;
    private bool _confirmDialogOpen;
    private bool _suppressNetworkInterfaceEvents;
    private Action? _connectionNoticeActionCallback;
    private Action? _connectionNoticeSecondaryActionCallback;
    private string _currentNavSection = "devices";
    private UploadProgressNotification? _activeUploadProgress;
    private string? _lastNotifiedIncomingUploadId;
    private bool _uploadProgressUiQueued;
    private bool _reverseShareProgressUiQueued;
    private List<string> _pendingSharePaths = [];
    private string _pendingShareSummaryTitle = string.Empty;
    private string _pendingShareSummaryMeta = string.Empty;
    private bool _pendingShareIsPackage;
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
    private readonly DispatcherTimer _cancelledUploadTimer = new();
    private int _cancelledUploadRemainingSeconds;
    private readonly DispatcherTimer _discoveryPruneTimer = new();
    private readonly DispatcherTimer _sasWindowTimer = new();
    private readonly DispatcherTimer _remoteIdleCountdownTimer = new();
    private bool _sasWindowBusy;
    private bool _messagesRefreshQueued;
    private bool _messagesBusy;
    private bool _suppressOutboundTargetEvents;
    private string? _outboundTargetDeviceId;

    public MainWindow()
    {
        InitializeComponent();
        ApplyBrandIcons();
        ResizeWindowForDpi(1160, 820);

        _connectionNoticeTimer.Interval = TimeSpan.FromSeconds(4);
        _connectionNoticeTimer.Tick += OnConnectionNoticeTimerTick;

        _cancelledUploadTimer.Interval = TimeSpan.FromSeconds(1);
        _cancelledUploadTimer.Tick += OnCancelledUploadTimerTick;

        _discoveryPruneTimer.Interval = TimeSpan.FromSeconds(4);
        _discoveryPruneTimer.Tick += OnDiscoveryPruneTimerTick;
        _discoveryPruneTimer.Start();

        _sasWindowTimer.Interval = TimeSpan.FromSeconds(1);
        _sasWindowTimer.Tick += OnSasWindowTimerTick;

        _remoteIdleCountdownTimer.Interval = TimeSpan.FromSeconds(1);
        _remoteIdleCountdownTimer.Tick += (_, _) => RefreshRemoteControlUi();

        ReloadNetworkInterfaces();

        PcNameTextBox.Text = Environment.MachineName;
        SyncDeviceName();
        SaveFolderTextBox.Text = Path.Combine(_receiveRoot, "inbox");

        AutoConnectModeComboBox.ItemsSource = new[]
        {
            "从不自动连接",
            "仅默认连接设备自动连接（推荐）",
            "所有已配对设备均自动连接",
        };
        AppThemeComboBox.ItemsSource = new[]
        {
            "跟随系统主题（默认）",
            "浅色（白天）",
            "深色（黑夜）",
        };

        RootLayout.Loaded += (_, _) =>
        {
            OnEffectiveThemeChanged();
            UpdateMinWindowSizeForCurrentDpi();
            if (RootLayout.XamlRoot is { } root)
            {
                root.Changed += (_, _) => UpdateMinWindowSizeForCurrentDpi();
            }
        };
        RootLayout.ActualThemeChanged += (_, _) => OnEffectiveThemeChanged();
        _hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnMainWindowClosed;
        InitializeSystemTray();
        _shellSendIpc = new ShellSendIpcService(request =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosingCleanedUp)
                {
                    _ = HandleShellSendRequestAsync(request);
                }
            });
        });
        _shellSendIpc.Start();
        ShellContextMenuService.RefreshIfEnabled();
        _ = Task.Run(() =>
        {
            try
            {
                SharePackageBuilder.CleanupOrphanPackages();
            }
            catch
            {
            }
        });
        MainNavView.SelectedItem = NavDevicesItem;
        RefreshReceivedFiles();
        RefreshMessagesUi();
        RefreshProbeUi();

        _diagnostics.InboundMessageReceived += OnInboundMessageReceived;
        _diagnostics.MessagesStateChanged += OnMessagesStateChanged;
        _diagnostics.FileUploadCompleted += OnFileUploadCompleted;
        _diagnostics.FileUploadProgressChanged += OnFileUploadProgressChanged;
        _diagnostics.FileUploadCancelled += OnFileUploadCancelled;
        _diagnostics.ReverseShareStateChanged += OnReverseShareStateChanged;
        _diagnostics.RemoteInputEnabledChanged += OnRemoteInputEnabledChanged;
        _diagnostics.RemoteControlPresenceChanged += OnRemoteControlPresenceChanged;
        _diagnostics.RemoteControlAutoDisabled += OnRemoteControlAutoDisabled;
        AttachScreenShareHandlers();

        DiscoveryControlBridge.TrySubscribeStateChanged(_diagnostics, OnDevicesStateChanged);
        RefreshDiscoveryUi();
        RefreshDiscoverySettingsUi();
        RefreshDesktopPreferencesUi();
        RefreshRemoteControlUi();
        ApplyRequestedAppTheme(_connectionPreferences.AppThemeMode);
        OnEffectiveThemeChanged();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            var pendingShellSend = ShellSendIpcService.ConsumePendingRequest();
            if (pendingShellSend is not null)
            {
                _ = HandleShellSendRequestAsync(pendingShellSend);
            }
            else if (_connectionPreferences.AutoScanEnabled)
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
            // 本地图标资源不可用或被占用时保持窗口平稳启动。
        }
    }

    public void SelectNavSection(string tag)
    {
        _currentNavSection = tag;
        DevicesSection.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        TransfersSection.Visibility = tag == "transfers" ? Visibility.Visible : Visibility.Collapsed;
        InboxSection.Visibility = tag == "inbox" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSection.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "inbox")
        {
            RefreshReceivedFiles();
            RefreshMessagesUi();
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

        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            var options = new ClipboardContentOptions
            {
                IsRoamable = false,
                IsAllowedInHistory = false
            };
            if (!Clipboard.SetContentWithOptions(pkg, options))
            {
                errorReason = "系统剪贴板拒绝写入";
                return false;
            }

            try
            {
                Clipboard.Flush();
            }
            catch (Exception)
            {
            }

            return true;
        }
        catch (COMException ex)
        {
            errorReason = $"剪贴板正忙 0x{ex.HResult:X8}";
            return false;
        }
        catch (Exception ex)
        {
            errorReason = ex.Message;
            return false;
        }
    }

    private async Task<(bool Copied, string ErrorReason)> TryCopyTextToClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (false, "内容为空");
        }

        var lastError = string.Empty;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (TryCopyTextToClipboard(text, out lastError))
            {
                return (true, string.Empty);
            }

            if (!lastError.StartsWith("剪贴板正忙", StringComparison.Ordinal) || attempt == 2)
            {
                break;
            }

            await Task.Delay(40);
        }

        return (false, lastError);
    }

    private void ReloadNetworkInterfaces(string? preferredIp = null)
    {
        var candidates = DiagnosticsHostService.GetCandidateNetworkInterfaces();
        _suppressNetworkInterfaceEvents = true;
        try
        {
            NetworkInterfaceComboBox.ItemsSource = candidates;
            if (candidates.Count == 0)
            {
                NetworkInterfaceComboBox.SelectedItem = null;
                return;
            }

            NetworkInterfaceCandidate? selected = null;
            if (!string.IsNullOrWhiteSpace(preferredIp))
            {
                selected = candidates.FirstOrDefault(item =>
                    string.Equals(item.IpAddress, preferredIp, StringComparison.Ordinal));
            }

            selected ??= candidates.FirstOrDefault(item => !item.IsVirtualOrTunnel) ?? candidates[0];
            NetworkInterfaceComboBox.SelectedItem = selected;
        }
        finally
        {
            _suppressNetworkInterfaceEvents = false;
        }
    }

    private string GetSelectedBindIpv4() =>
        (NetworkInterfaceComboBox.SelectedItem as NetworkInterfaceCandidate)?.IpAddress is { Length: > 0 } ip
            ? ip
            : "127.0.0.1";

    private int ParseConfiguredPortOrFallback()
    {
        var portText = ProbePortTextBox.Text.Trim();
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            port = 8443;
            ProbePortTextBox.Text = "8443";
        }

        return port;
    }

    private async void OnNetworkInterfaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNetworkInterfaceEvents || _isClosingCleanedUp)
        {
            return;
        }

        if (_diagnostics.IsRunning && _diagnostics.Pairing is not null)
        {
            await RestartReceiveHostForInterfaceChangeAsync();
        }
    }

    private async void OnRefreshNetworkInterfacesClick(object sender, RoutedEventArgs e)
    {
        if (_isClosingCleanedUp || _shareBusy || _discoveryBusy || _connectingDeviceId is not null)
        {
            return;
        }

        var previousIp = GetSelectedBindIpv4();
        ReloadNetworkInterfaces(previousIp != "127.0.0.1" ? previousIp : null);
        var currentIp = GetSelectedBindIpv4();

        if (!string.Equals(previousIp, currentIp, StringComparison.Ordinal) &&
            _diagnostics.IsRunning &&
            _diagnostics.Pairing is not null)
        {
            await RestartReceiveHostForInterfaceChangeAsync();
        }
    }

    private async Task RestartReceiveHostForInterfaceChangeAsync()
    {
        if (_isClosingCleanedUp || _shareBusy || _discoveryBusy || _connectingDeviceId is not null || _pairDialogOpen)
        {
            return;
        }

        if (!_diagnostics.IsRunning || _diagnostics.Pairing is null)
        {
            return;
        }

        SyncDeviceName();
        var ip = GetSelectedBindIpv4();
        var port = ParseConfiguredPortOrFallback();

        _discoveryBusy = true;
        NetworkInterfaceComboBox.IsEnabled = false;
        RefreshNetworkInterfacesButton.IsEnabled = false;
        UpdateSessionSummaryAndTopBanner();
        try
        {
            await _diagnostics.StopHostAsync();
            if (!_isClosingCleanedUp)
            {
                await _diagnostics.StartAsync(ip, port, _receiveRoot);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                NetworkInterfaceComboBox.IsEnabled = true;
                RefreshNetworkInterfacesButton.IsEnabled = true;
                RefreshProbeUi();
            }
        }
    }

    private void RefreshProbeUi()
    {
        ProbeStatusText.Text = _diagnostics.StatusMessage;
        ProbeCaTextBox.Text = _diagnostics.CaDerBase64;
        ProbePinTextBox.Text = _diagnostics.ServerPublicKeyPin;
        StartProbeButton.IsEnabled = !_diagnostics.IsRunning && !_shareBusy && !_discoveryBusy;
        CheckProbeHealthButton.IsEnabled = _diagnostics.IsRunning && !_shareBusy;

        UpdateHostAlertBar();
        UpdateSessionSummaryAndTopBanner();
        RefreshReverseShareUi();
        RefreshDiscoveryUi();
    }

    private void UpdateSessionSummaryAndTopBanner()
    {
        var canStop = _diagnostics.IsRunning && !_shareBusy && !_discoveryBusy && _connectingDeviceId is null;
        StopProbeButton.IsEnabled = canStop;
        StopSessionQuickButton.IsEnabled = canStop;
        ProbeStateBadgeText.Text = _diagnostics.IsRunning
            ? $"运行中 ({_diagnostics.EndpointText}){DescribeServerKeyTier()}"
            : "未运行";

        var pairedDevices = DiscoveryControlBridge.GetPairedDevices(_diagnostics);
        var onlineDevices = pairedDevices.Where(d => d.IsOnline).ToList();
        var qrSessionPaired = _diagnostics.IsRunning && _diagnostics.Pairing is { IsPaired: true };

        if (!_diagnostics.IsRunning)
        {
            PairingSessionSummaryText.Text = "会话未启动 · 点击「生成配对二维码」开始连接";
            ScenarioBannerText.Text = "未启动 · 点击配对";
            ScenarioStatusDot.Fill = BrushOf(0x94, 0xA3, 0xB8);
        }
        else if (_diagnostics.Pairing is null)
        {
            PairingSessionSummaryText.Text = $"仅诊断探针运行中（{_diagnostics.EndpointText}）";
            ScenarioBannerText.Text = $"诊断模式 · {_diagnostics.EndpointText}";
            ScenarioStatusDot.Fill = BrushOf(0x3B, 0x82, 0xF6);
        }
        else if (onlineDevices.Count > 0)
        {
            var primaryName = string.IsNullOrWhiteSpace(onlineDevices[0].DeviceName)
                ? "鸿蒙手机"
                : onlineDevices[0].DeviceName;
            PairingSessionSummaryText.Text =
                $"已互联 · {primaryName}（{_diagnostics.EndpointText}）";
            ScenarioBannerText.Text = $"已互联 · {primaryName}";
            ScenarioStatusDot.Fill = BrushOf(0x16, 0xA3, 0x4A);
            _tray.UpdateTooltip($"鸿窗互联 · 已连接 {primaryName}");
        }
        else if (pairedDevices.Count > 0 || _diagnostics.HasSavedPairedDevice || qrSessionPaired)
        {
            var savedCount = Math.Max(pairedDevices.Count, 1);
            PairingSessionSummaryText.Text =
                $"已保存 {savedCount} 台手机（{_diagnostics.EndpointText}），打开手机应用将自动重连";
            ScenarioBannerText.Text = $"待重连 · {savedCount} 台已授权";
            ScenarioStatusDot.Fill = BrushOf(0xF5, 0x9E, 0x0B);
            _tray.UpdateTooltip($"鸿窗互联 · 待重连（{savedCount} 台已授权）");
        }
        else
        {
            PairingSessionSummaryText.Text = $"正在监听 {_diagnostics.EndpointText}，等待手机扫码配对";
            ScenarioBannerText.Text = $"监听中 · {_diagnostics.EndpointText}";
            ScenarioStatusDot.Fill = BrushOf(0x0A, 0x59, 0xF7);
            _tray.UpdateTooltip("鸿窗互联 · 等待配对");
        }
        ApplyLivePillThemeBrush(onlineDevices.Count > 0);
    }

    private void UpdateHostAlertBar()
    {
        if (!string.IsNullOrEmpty(_diagnostics.LastStartErrorTitle))
        {
            HostAlertInfoBar.Severity = InfoBarSeverity.Error;
            HostAlertInfoBar.Title = _diagnostics.LastStartErrorTitle;
            HostAlertInfoBar.Message = _diagnostics.LastStartErrorDetail;
            HostAlertActionButton.Content = "换用空闲端口重试";
            HostAlertActionButton.IsEnabled = !_shareBusy && !_discoveryBusy && _connectingDeviceId is null;
            HostAlertActionButton.Visibility = Visibility.Visible;
            HostAlertInfoBar.IsOpen = true;
            return;
        }

        if (_diagnostics.IsRunning && _diagnostics.IsPublicNetwork)
        {
            HostAlertInfoBar.Severity = InfoBarSeverity.Warning;
            HostAlertInfoBar.Title = "当前处于公用网络模式";
            HostAlertInfoBar.Message =
                "Windows 将当前网络识别为「公用网络」，已自动抑制周期局域网广播以保护隐私；您仍可正常使用「生成配对二维码」扫码连接，或在系统设置中将当前 Wi-Fi 设为「专用网络」。";
            HostAlertActionButton.Visibility = Visibility.Collapsed;
            HostAlertInfoBar.IsOpen = true;
            return;
        }

        HostAlertActionButton.Visibility = Visibility.Collapsed;
        HostAlertInfoBar.IsOpen = false;
    }

    private async void OnHostAlertActionClick(object sender, RoutedEventArgs e)
    {
        if (_isClosingCleanedUp || _shareBusy || _discoveryBusy || _connectingDeviceId is not null)
        {
            return;
        }

        SyncDeviceName();
        var ip = GetSelectedBindIpv4();
        _ = int.TryParse(ProbePortTextBox.Text.Trim(), out var currentPort);
        var nextPort = FindAvailableTcpPort(ip, currentPort);
        ProbePortTextBox.Text = nextPort.ToString(CultureInfo.InvariantCulture);

        _discoveryBusy = true;
        HostAlertActionButton.IsEnabled = false;
        UpdateSessionSummaryAndTopBanner();
        try
        {
            if (_diagnostics.IsRunning)
            {
                await _diagnostics.StopHostAsync();
            }

            if (!_isClosingCleanedUp)
            {
                await _diagnostics.StartAsync(ip, nextPort, _receiveRoot);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                RefreshProbeUi();
            }
        }
    }

    private static int FindAvailableTcpPort(string bindIp, int avoidPort)
    {
        if (!IPAddress.TryParse(bindIp, out var bindAddress))
        {
            bindAddress = IPAddress.Loopback;
        }

        for (var candidate = 8444; candidate <= 8460; candidate++)
        {
            if (candidate == avoidPort)
            {
                continue;
            }

            if (IsTcpPortAvailable(bindAddress, candidate))
            {
                return candidate;
            }
        }

        try
        {
            using var ephemeral = new TcpListener(bindAddress, 0);
            ephemeral.Start();
            var assigned = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
            ephemeral.Stop();
            return assigned;
        }
        catch (SocketException)
        {
            return 8444;
        }
    }

    private static bool IsTcpPortAvailable(IPAddress address, int port)
    {
        try
        {
            using var listener = new TcpListener(address, port);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private string DescribeServerKeyTier()
    {
        return _diagnostics.ServerKeyTier switch
        {
            ProbeIdentity.TierTpm2 => " · TPM 2.0 信任根",
            ProbeIdentity.TierDpapi => " · DPAPI 信任根",
            _ => string.Empty
        };
    }

    private static string DescribeClientKeyTier(string? keyTier)
    {
        return keyTier switch
        {
            DeviceStore.KeyTierHuksTee => " · 手机上报：HUKS 硬件密钥",
            DeviceStore.KeyTierSymmetric => " · 对称凭据",
            _ => " · 手机上报：软件非对称密钥"
        };
    }

    private string? ResolveClientKeyTier(string deviceId)
    {
        try
        {
            return _diagnostics.GetPairedDevices()
                .FirstOrDefault(item => string.Equals(item.DeviceId, deviceId, StringComparison.Ordinal))
                ?.KeyTier;
        }
        catch (Exception)
        {
            return null;
        }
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
                UpdateSessionSummaryAndTopBanner();
                RefreshSasWindowUi();
                RefreshReverseShareUi();
                RefreshMessagesUi();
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

        var ip = GetSelectedBindIpv4();
        var port = ParseConfiguredPortOrFallback();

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
        UpdateSessionSummaryAndTopBanner();
        RefreshSasWindowUi();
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

    private bool IsEffectiveDarkTheme() =>
        RootLayout.RequestedTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => RootLayout.IsLoaded
                ? RootLayout.ActualTheme == ElementTheme.Dark
                : Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };

    private void ApplyRequestedAppTheme(string? themeMode)
    {
        var targetTheme = DeviceStore.NormalizeThemeMode(themeMode) switch
        {
            DeviceStore.ThemeLight => ElementTheme.Light,
            DeviceStore.ThemeDark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        RootLayout.RequestedTheme = targetTheme;
        OnEffectiveThemeChanged();
    }

    private void OnEffectiveThemeChanged()
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        var isDark = IsEffectiveDarkTheme();
        ApplyHarmonyChromeTheme(isDark);
        ApplyNoticeBannerThemeBrush();
        ApplyCancelledUploadThemeBrush();
        WindowTitleBarThemeHelper.Apply(this, isDark);

        // 清空缓存的动态设备卡片引用并重绘各页代码生成的文本/边框画刷，确保浅色与深色切换即时同步。
        _pairedCardCache.Clear();
        PairedDevicesHost.Children.Clear();
        _lastNearbySignature = "<theme-refresh>";

        UpdateSessionSummaryAndTopBanner();
        RenderDiscoveredDevices();
        RenderPairedDevices();
        RefreshSasWindowUi();
        RefreshRemoteControlUi();
        RefreshReverseShareUi();
        RefreshReceivedFiles();
        RefreshMessagesUi();
    }

    private void ApplyHarmonyChromeTheme(bool isDark)
    {
        // 与应用图标一致的左上深、右下星光青蓝渐变：调整轴线至偏中下，避免蓝光仅挤在右侧角落。
        var bgBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.18, 0),
            EndPoint = new Windows.Foundation.Point(0.76, 1),
        };
        if (isDark)
        {
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x07, 0x0C, 0x16), Offset = 0.0 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x0B, 0x12, 0x20), Offset = 0.30 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x10, 0x2B, 0x54), Offset = 0.66 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x16, 0x52, 0x8E), Offset = 1.0 });

            TopChromeBorder.Background = new SolidColorBrush(Color.FromArgb(0x88, 0x07, 0x0C, 0x16));
            TopChromeBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xEE, 0xF2, 0xF7), Offset = 0.0 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0xDC, 0xE8, 0xF8), Offset = 0.30 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x9F, 0xC5, 0xF5), Offset = 0.66 });
            bgBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x5E, 0xA2, 0xEC), Offset = 1.0 });

            TopChromeBorder.Background = new SolidColorBrush(Color.FromArgb(0x4D, 0xEE, 0xF2, 0xF7));
            TopChromeBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));
        }

        RootLayout.Background = bgBrush;
    }

    private void ApplyLivePillThemeBrush(bool isOnline)
    {
        var isDark = IsEffectiveDarkTheme();
        if (isOnline)
        {
            ScenarioBannerBorder.Background = isDark ? BrushOf(0x13, 0x30, 0x24) : BrushOf(0xE8, 0xF8, 0xEC);
            ScenarioBannerBorder.BorderBrush = isDark ? BrushOf(0x1F, 0x51, 0x37) : BrushOf(0xBB, 0xF7, 0xD0);
            ScenarioBannerText.Foreground = isDark ? BrushOf(0x4A, 0xDE, 0x80) : BrushOf(0x15, 0x80, 0x3D);
        }
        else
        {
            ScenarioBannerBorder.Background = isDark
                ? new SolidColorBrush(Color.FromArgb(0xCC, 0x1E, 0x29, 0x3B))
                : new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF));
            ScenarioBannerBorder.BorderBrush = isDark
                ? new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x18, 0x0F, 0x17, 0x2A));
            ScenarioBannerText.Foreground = PrimaryTextBrush();
        }
    }

    private void ApplyNoticeBannerThemeBrush()
    {
        if (IsEffectiveDarkTheme())
        {
            ConnectionNoticeBanner.Background = BrushOf(0x26, 0x2B, 0x35);
            ConnectionNoticeBanner.BorderBrush = BrushOf(0x47, 0x51, 0x63);
        }
        else
        {
            ConnectionNoticeBanner.Background = BrushOf(0xFF, 0xFF, 0xFF);
            ConnectionNoticeBanner.BorderBrush = BrushOf(0xCB, 0xD5, 0xE1);
        }

        ConnectionNoticeTitleText.Foreground = PrimaryTextBrush();
        ConnectionNoticeDetailText.Foreground = SecondaryTextBrush();
    }

    private void ApplyRemoteControlBannerThemeBrush(bool isDark)
    {
        if (isDark)
        {
            RemoteControlActiveBanner.Background = BrushOf(0x42, 0x99, 0x1B, 0x1B);
            RemoteControlActiveBanner.BorderBrush = BrushOf(0x38, 0xF8, 0x71, 0x71);
            RemoteControlBannerDot.Fill = BrushOf(0xF8, 0x71, 0x71);
            RemoteControlBannerText.Foreground = BrushOf(0xFE, 0xE2, 0xE2);
            BannerEmergencyStopButton.Background = BrushOf(0x33, 0xEF, 0x44, 0x44);
            BannerEmergencyStopButton.BorderBrush = BrushOf(0x66, 0xFC, 0xA5, 0xA5);
            BannerEmergencyStopButton.Foreground = BrushOf(0xFE, 0xE2, 0xE2);
        }
        else
        {
            RemoteControlActiveBanner.Background = BrushOf(0x30, 0xEF, 0x44, 0x44);
            RemoteControlActiveBanner.BorderBrush = BrushOf(0x42, 0xDC, 0x26, 0x26);
            RemoteControlBannerDot.Fill = BrushOf(0xDC, 0x26, 0x26);
            RemoteControlBannerText.Foreground = BrushOf(0x7F, 0x1D, 0x1D);
            BannerEmergencyStopButton.Background = BrushOf(0x28, 0xDC, 0x26, 0x26);
            BannerEmergencyStopButton.BorderBrush = BrushOf(0x55, 0xDC, 0x26, 0x26);
            BannerEmergencyStopButton.Foreground = BrushOf(0x99, 0x1B, 0x1B);
        }
    }

    private void ApplyCancelledUploadThemeBrush()
    {
        // 与鸿蒙端 DownloadPanel 的 status_danger_* 语义色保持完全一致。
        if (IsEffectiveDarkTheme())
        {
            CancelledUploadPanel.Background = BrushOf(0x3A, 0x1B, 0x1B);
            CancelledUploadPanel.BorderBrush = BrushOf(0x5E, 0x28, 0x28);
            CancelledUploadNoticeText.Foreground = BrushOf(0xF8, 0x71, 0x71);
        }
        else
        {
            CancelledUploadPanel.Background = BrushOf(0xFD, 0xE8, 0xE4);
            CancelledUploadPanel.BorderBrush = BrushOf(0xFF, 0xCC, 0xC7);
            CancelledUploadNoticeText.Foreground = BrushOf(0xD9, 0x30, 0x26);
        }
    }

    private void ShowConnectionNotice(
        string badge,
        SolidColorBrush badgeColor,
        string title,
        string detail,
        string? actionLabel = null,
        Action? actionCallback = null,
        string? secondaryActionLabel = null,
        Action? secondaryActionCallback = null)
    {
        ApplyNoticeBannerThemeBrush();
        ConnectionNoticeBadgeText.Text = badge;
        ConnectionNoticeBadgeBorder.Background = badgeColor;
        ConnectionNoticeTitleText.Text = title;
        ConnectionNoticeDetailText.Text = detail;

        if (!string.IsNullOrWhiteSpace(actionLabel) && actionCallback is not null)
        {
            _connectionNoticeActionCallback = actionCallback;
            ConnectionNoticeActionButton.Content = actionLabel;
            ConnectionNoticeActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            _connectionNoticeActionCallback = null;
            ConnectionNoticeActionButton.Content = string.Empty;
            ConnectionNoticeActionButton.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(secondaryActionLabel) && secondaryActionCallback is not null)
        {
            _connectionNoticeSecondaryActionCallback = secondaryActionCallback;
            ConnectionNoticeSecondaryActionButton.Content = secondaryActionLabel;
            ConnectionNoticeSecondaryActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            _connectionNoticeSecondaryActionCallback = null;
            ConnectionNoticeSecondaryActionButton.Content = string.Empty;
            ConnectionNoticeSecondaryActionButton.Visibility = Visibility.Collapsed;
        }

        ConnectionNoticeBanner.Visibility = Visibility.Visible;

        _connectionNoticeTimer.Stop();
        _connectionNoticeTimer.Interval =
            (_connectionNoticeActionCallback is not null || _connectionNoticeSecondaryActionCallback is not null)
                ? TimeSpan.FromSeconds(6)
                : TimeSpan.FromSeconds(4);
        _connectionNoticeTimer.Start();
    }

    private void OnConnectionNoticeActionClick(object sender, RoutedEventArgs e)
    {
        var callback = _connectionNoticeActionCallback;
        _connectionNoticeActionCallback = null;
        _connectionNoticeSecondaryActionCallback = null;
        _connectionNoticeTimer.Stop();
        ConnectionNoticeBanner.Visibility = Visibility.Collapsed;
        callback?.Invoke();
    }

    private void OnConnectionNoticeSecondaryActionClick(object sender, RoutedEventArgs e)
    {
        var callback = _connectionNoticeSecondaryActionCallback;
        _connectionNoticeActionCallback = null;
        _connectionNoticeSecondaryActionCallback = null;
        _connectionNoticeTimer.Stop();
        ConnectionNoticeBanner.Visibility = Visibility.Collapsed;
        callback?.Invoke();
    }

    private void OnConnectionNoticeTimerTick(object? sender, object e)
    {
        _connectionNoticeTimer.Stop();
        _connectionNoticeActionCallback = null;
        _connectionNoticeSecondaryActionCallback = null;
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
        _connectionNoticeActionCallback = null;
        _connectionNoticeSecondaryActionCallback = null;
        ConnectionNoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void OnSasWindowTimerTick(object? sender, object e)
    {
        if (_isClosingCleanedUp)
        {
            _sasWindowTimer.Stop();
            return;
        }

        var status = RefreshSasWindowUi();
        if (!status.IsOpen)
        {
            // 免扫码配对窗口到期或因异常熔断关闭时，停止定时器并同步刷新挂起请求状态
            _sasWindowTimer.Stop();
            _pendingPairRequests = DiscoveryControlBridge.GetPendingPairRequests(_diagnostics);
            RenderPendingPairRequests();
        }
    }

    private PairWindowStatus RefreshSasWindowUi()
    {
        if (_isClosingCleanedUp)
        {
            _sasWindowTimer.Stop();
            return default;
        }

        var status = _diagnostics.GetSasPairingWindowStatus();
        var probeOnlyMode = _diagnostics.IsRunning && _diagnostics.Pairing is null;

        if (status.IsOpen)
        {
            var remaining = Math.Max(0, status.RemainingSeconds);
            ToggleSasWindowButton.Content = $"关闭免扫码配对 (剩余 {remaining}s)";
            if (!_sasWindowTimer.IsEnabled)
            {
                _sasWindowTimer.Start();
            }
        }
        else
        {
            ToggleSasWindowButton.Content = "允许附近手机配对 (2分钟)";
            if (_sasWindowTimer.IsEnabled)
            {
                _sasWindowTimer.Stop();
            }
        }

        ToggleSasWindowButton.IsEnabled = !_shareBusy && !_discoveryBusy && !_sasWindowBusy && !probeOnlyMode;
        SasWindowStateBadgeText.Foreground = new SolidColorBrush(Colors.White);

        if (status.LockedOutByAnomaly)
        {
            SasPairingWindowCard.BorderBrush = BrushOf(0xC0, 0x28, 0x28);
            SasWindowStateBadgeBorder.Background = BrushOf(0xC0, 0x28, 0x28);
            SasWindowStateBadgeText.Text = "已安全锁定";
            SasWindowStatusText.Text =
                "安全提示：检测到连续 3 次未完成或异常的配对尝试，已自动关闭免扫码配对窗口。请确认周围环境安全后再重新开启，或改用扫码配对。";
            SasWindowStatusText.Foreground = BrushOf(0xD9, 0x30, 0x25);
        }
        else if (status.IsOpen && status.NegotiatingCount > 0)
        {
            var clientName = string.IsNullOrWhiteSpace(status.LatestNegotiatingClient)
                ? "附近鸿蒙设备"
                : status.LatestNegotiatingClient;
            SasPairingWindowCard.BorderBrush = BrushOf(0xE8, 0xA3, 0x3D);
            SasWindowStateBadgeBorder.Background = BrushOf(0xD9, 0x77, 0x06);
            SasWindowStateBadgeText.Text = "正在协商";
            SasWindowStatusText.Text =
                $"正在协商配对：{clientName} 正在请求配对（已尝试失败 {status.FailureCount}/3 次）…";
            SasWindowStatusText.Foreground = PrimaryTextBrush();
        }
        else if (status.IsOpen)
        {
            var remaining = Math.Max(0, status.RemainingSeconds);
            SasPairingWindowCard.BorderBrush = BrushOf(0x1E, 0x8E, 0x3E);
            SasWindowStateBadgeBorder.Background = BrushOf(0x1E, 0x8E, 0x3E);
            SasWindowStateBadgeText.Text = "窗口已开启";
            SasWindowStatusText.Text =
                $"免扫码配对窗口已开启（剩余 {remaining} 秒）：现在可在附近手机端点击「请求连接」核对 6 位数字码。";
            SasWindowStatusText.Foreground = PrimaryTextBrush();
        }
        else if (probeOnlyMode)
        {
            SasPairingWindowCard.BorderBrush = CardStrokeBrush();
            SasWindowStateBadgeBorder.Background = BrushOf(0x6B, 0x72, 0x80);
            SasWindowStateBadgeText.Text = "诊断模式";
            SasWindowStatusText.Text =
                "当前仅开发连接诊断探针运行中，如需开启免扫码配对窗口，请先点击上方「停止连接会话」。";
            SasWindowStatusText.Foreground = SecondaryTextBrush();
        }
        else
        {
            SasPairingWindowCard.BorderBrush = CardStrokeBrush();
            SasWindowStateBadgeBorder.Background = BrushOf(0x6B, 0x72, 0x80);
            SasWindowStateBadgeText.Text = "默认已关闭";
            SasWindowStatusText.Text =
                "免扫码配对窗口默认关闭，可防止局域网内未经授权的配对探测。需要免扫码连接时，请点击右侧按钮开启 2 分钟配对窗口。";
            SasWindowStatusText.Foreground = SecondaryTextBrush();
        }

        return status;
    }

    private async void OnToggleSasWindowClick(object sender, RoutedEventArgs e)
    {
        if (_isClosingCleanedUp || _shareBusy || _discoveryBusy || _sasWindowBusy)
        {
            return;
        }

        var current = _diagnostics.GetSasPairingWindowStatus();
        if (current.IsOpen)
        {
            _diagnostics.CloseSasPairingWindow();
            RefreshSasWindowUi();
            return;
        }

        if (_diagnostics.IsRunning && _diagnostics.Pairing is null)
        {
            RefreshSasWindowUi();
            return;
        }

        if (!_diagnostics.IsRunning)
        {
            _sasWindowBusy = true;
            ToggleSasWindowButton.IsEnabled = false;
            try
            {
                await EnsureReceiveHostAsync();
            }
            finally
            {
                _sasWindowBusy = false;
            }

            if (_isClosingCleanedUp)
            {
                return;
            }

            if (!_diagnostics.IsRunning)
            {
                ShowConnectionNotice(
                    "启动失败",
                    BrushOf(0xC0, 0x28, 0x28),
                    "未能启动连接会话以开启免扫码配对窗口",
                    _diagnostics.StatusMessage);
                RefreshSasWindowUi();
                return;
            }
        }

        _diagnostics.OpenSasPairingWindow();
        RefreshSasWindowUi();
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
        PendingRequestTitleText.Text = pending.IsApprovedAwaitingPhone
            ? "已允许连接，正在等待手机端确认核验码"
            : "有一台手机请求连接到这台电脑";
        PendingRequestHintText.Text = pending.IsApprovedAwaitingPhone
            ? "请手机端核对 6 位核验码一致后点击「号码一致，确认连接」完成配对；双端均确认前不会保存该设备。"
            : "请核对手机端显示的 6 位核验码是否一致，一致后再点击「允许连接」。";
        PendingRequestCodeText.Text = string.IsNullOrWhiteSpace(pending.VerificationCode)
            ? "------"
            : pending.VerificationCode;
        PendingRequestClientText.Text = string.IsNullOrWhiteSpace(pending.ClientName)
            ? "未命名鸿蒙设备"
            : pending.ClientName;
        PendingRequestRemoteText.Text = string.IsNullOrWhiteSpace(pending.RemoteIp)
            ? "来源地址未知"
            : $"来源 IP：{pending.RemoteIp}" + FormatExpirySuffix(pending.ExpiresAtUtc);
        ApprovePairRequestButton.Content = pending.IsApprovedAwaitingPhone
            ? "已允许（等待手机确认）"
            : "允许连接";
        ApprovePairRequestButton.IsEnabled = !_discoveryBusy && !pending.IsApprovedAwaitingPhone;
        RejectPairRequestButton.Content = pending.IsApprovedAwaitingPhone ? "取消" : "拒绝";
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
        NearbyDevicesEmptyText.Text = "暂未发现同一局域网内正在等待连接的鸿蒙设备。请确认手机已打开鸿窗互联并允许局域网发现，或点击「生成配对二维码」手动扫码连接。";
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
        var head = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙设备" : device.DeviceName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        var platformBadge = CreateBadge(
            string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform,
            BrushOf(0x0A, 0x59, 0xF7),
            new SolidColorBrush(Colors.White));
        Grid.SetColumn(platformBadge, 1);
        head.Children.Add(platformBadge);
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
        public Border BatteryBadge = null!;
        public TextBlock BatteryBadgeText = null!;
        public string CurrentBatteryStyleKey = string.Empty;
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

            UpdateBatteryBadge(refs, device);

            var showDefaultBadge = device.IsDefault;
            var defaultBadgeVisibility = showDefaultBadge ? Visibility.Visible : Visibility.Collapsed;
            if (refs.DefaultBadge.Visibility != defaultBadgeVisibility)
            {
                refs.DefaultBadge.Visibility = defaultBadgeVisibility;
            }

            var platformText = string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform;
            var ipText = string.IsNullOrWhiteSpace(device.LastKnownIp) ? "上次地址未知" : device.LastKnownIp;
            var endpointText = $"{platformText} · 上次连接 IP：{ipText}{DescribeClientKeyTier(ResolveClientKeyTier(device.DeviceId))}";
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

            var canRevoke = _connectingDeviceId is null && !_discoveryBusy;
            if (refs.RevokeButton.IsEnabled != canRevoke)
            {
                refs.RevokeButton.IsEnabled = canRevoke;
            }
        }
    }

    private void UpdateBatteryBadge(PairedDeviceCardRefs refs, PairedDeviceSnapshot device)
    {
        if (!device.IsOnline || device.BatteryPercent is not int pct)
        {
            if (refs.BatteryBadge.Visibility != Visibility.Collapsed)
            {
                refs.BatteryBadge.Visibility = Visibility.Collapsed;
            }

            refs.CurrentBatteryStyleKey = string.Empty;
            return;
        }

        var isDark = IsEffectiveDarkTheme();
        var text = device.IsCharging ? $"充电中 {pct}%" : $"电量 {pct}%";
        var tone = device.IsCharging ? "charging" : pct < 20 ? "low" : "normal";
        var styleKey = $"{(isDark ? "dark" : "light")}:{tone}";

        if (refs.BatteryBadgeText.Text != text)
        {
            refs.BatteryBadgeText.Text = text;
        }

        if (refs.CurrentBatteryStyleKey != styleKey)
        {
            refs.CurrentBatteryStyleKey = styleKey;
            var (bg, fg) = (isDark, tone) switch
            {
                (true, "charging") => (BrushOf(0x13, 0x30, 0x24), BrushOf(0x4A, 0xDE, 0x80)),
                (false, "charging") => (BrushOf(0xDC, 0xFC, 0xE7), BrushOf(0x15, 0x80, 0x3D)),
                (true, "low") => (BrushOf(0x43, 0x1C, 0x11), BrushOf(0xFB, 0x92, 0x3C)),
                (false, "low") => (BrushOf(0xFF, 0xED, 0xD5), BrushOf(0xC2, 0x41, 0x0C)),
                (true, _) => (BrushOf(0x33, 0x41, 0x55), BrushOf(0xE2, 0xE8, 0xF0)),
                (false, _) => (BrushOf(0xE2, 0xE8, 0xF0), BrushOf(0x33, 0x41, 0x55)),
            };
            refs.BatteryBadge.Background = bg;
            refs.BatteryBadgeText.Foreground = fg;
        }

        if (refs.BatteryBadge.Visibility != Visibility.Visible)
        {
            refs.BatteryBadge.Visibility = Visibility.Visible;
        }
    }

    private PairedDeviceCardRefs CreatePairedDeviceCardRefs(PairedDeviceSnapshot device)
    {
        var refs = new PairedDeviceCardRefs();
        var deviceId = device.DeviceId;
        refs.CurrentName = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName;

        refs.Card = CreateCardBorder();
        refs.Card.Padding = new Thickness(14, 12, 14, 12);
        var layout = new StackPanel { Spacing = 10 };

        var info = new StackPanel { Spacing = 4 };
        var head = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        refs.NameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.DeviceName) ? "鸿蒙手机" : device.DeviceName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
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
        Grid.SetColumn(refs.StatusBadge, 1);
        head.Children.Add(refs.StatusBadge);

        refs.BatteryBadgeText = new TextBlock { FontSize = 11 };
        refs.BatteryBadge = CreateBadge(refs.BatteryBadgeText, BrushOf(0xE2, 0xE8, 0xF0));
        refs.BatteryBadge.Visibility = Visibility.Collapsed;
        Grid.SetColumn(refs.BatteryBadge, 2);
        head.Children.Add(refs.BatteryBadge);

        refs.DefaultBadge = CreateBadge("默认发送设备", BrushOf(0xF5, 0xA6, 0x23), new SolidColorBrush(Colors.White));
        refs.DefaultBadge.Visibility = device.IsDefault ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(refs.DefaultBadge, 3);
        head.Children.Add(refs.DefaultBadge);

        info.Children.Add(head);

        refs.EndpointText = new TextBlock
        {
            Text = $"{(string.IsNullOrWhiteSpace(device.Platform) ? "HarmonyOS" : device.Platform)} · 上次连接 IP：{(string.IsNullOrWhiteSpace(device.LastKnownIp) ? "上次地址未知" : device.LastKnownIp)}{DescribeClientKeyTier(ResolveClientKeyTier(device.DeviceId))}",
            FontSize = 12,
            Foreground = SecondaryTextBrush(),
            TextWrapping = TextWrapping.Wrap,
        };
        info.Children.Add(refs.EndpointText);

        refs.TimeText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = SecondaryTextBrush(),
            TextWrapping = TextWrapping.Wrap,
        };
        info.Children.Add(refs.TimeText);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        refs.SetDefaultButton = new Button
        {
            Content = "设为默认发送设备",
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
        refs.RevokeButton.Click += async (_, _) => await RevokeDeviceAsync(deviceId, refs.CurrentName);
        actions.Children.Add(refs.RevokeButton);

        layout.Children.Add(info);
        layout.Children.Add(actions);
        refs.Card.Child = layout;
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
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ShowConnectionNotice("设置失败", BrushOf(0xD9, 0x30, 0x26), "未能保存默认连接设备", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoveryUi();
            }
        }
    }

    private async Task RevokeDeviceAsync(string deviceId, string? deviceName = null)
    {
        if (_discoveryBusy || _isClosingCleanedUp || _pairDialogOpen || _confirmDialogOpen || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        var matched = _pairedDevices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        var displayName = !string.IsNullOrWhiteSpace(deviceName)
            ? deviceName
            : matched is not null
                ? ResolveDeviceName(matched)
                : "鸿蒙手机";

        if (RootLayout.XamlRoot is { } xamlRoot)
        {
            _confirmDialogOpen = true;
            ContentDialogResult result;
            try
            {
                var confirmDialog = new ContentDialog
                {
                    XamlRoot = xamlRoot,
                    RequestedTheme = RootLayout.RequestedTheme,
                    Title = "删除配对并撤销授权",
                    Content = $"确认撤销「{displayName}」的连接授权？撤销后该手机将立即断开连接，后续需重新扫码或核验配对。",
                    PrimaryButtonText = "确认撤销",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                result = await confirmDialog.ShowAsync();
            }
            finally
            {
                _confirmDialogOpen = false;
            }

            if (result != ContentDialogResult.Primary || _isClosingCleanedUp || _discoveryBusy)
            {
                return;
            }
        }

        _discoveryBusy = true;
        UpdateSessionSummaryAndTopBanner();
        try
        {
            await DiscoveryControlBridge.RevokePairedDeviceAsync(_diagnostics, deviceId);
        }
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ShowConnectionNotice("撤销失败", BrushOf(0xD9, 0x30, 0x26), "未能持久化撤销授权", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoveryUi();
                RefreshReverseShareUi();
            }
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
        if (pending is null || pending.IsApprovedAwaitingPhone || _discoveryBusy)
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
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ShowConnectionNotice("配对保存失败", BrushOf(0xD9, 0x30, 0x26), "未能完成配对批准", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoveryUi();
                RefreshReverseShareUi();
            }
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
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ShowConnectionNotice("操作失败", BrushOf(0xD9, 0x30, 0x26), "未能拒绝配对请求", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoveryUi();
            }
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
            AutoCopyInboundTextToggleSwitch.IsOn = _connectionPreferences.AutoCopyInboundText;
            AutoConnectModeComboBox.SelectedIndex = _connectionPreferences.AutoConnectMode switch
            {
                "never" => 0,
                "allPaired" => 2,
                _ => 1,
            };
            AppThemeComboBox.SelectedIndex = _connectionPreferences.AppThemeMode switch
            {
                DeviceStore.ThemeLight => 1,
                DeviceStore.ThemeDark => 2,
                _ => 0,
            };
        }
        finally
        {
            _suppressDiscoverySettingsEvents = false;
        }

        AutoScanToggleSwitch.IsEnabled = true;
        AutoCopyInboundTextToggleSwitch.IsEnabled = true;
        AutoConnectModeComboBox.IsEnabled = true;
        AppThemeComboBox.IsEnabled = true;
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

    private async void OnAutoCopyInboundTextToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressDiscoverySettingsEvents)
        {
            return;
        }

        if (_discoveryBusy)
        {
            _suppressDiscoverySettingsEvents = true;
            try
            {
                AutoCopyInboundTextToggleSwitch.IsOn = _connectionPreferences.AutoCopyInboundText;
            }
            finally
            {
                _suppressDiscoverySettingsEvents = false;
            }
            return;
        }

        var enabled = AutoCopyInboundTextToggleSwitch.IsOn;
        _discoveryBusy = true;
        var saved = false;
        try
        {
            await DiscoveryControlBridge.UpdateAutoCopyInboundTextAsync(_diagnostics, enabled);
            saved = true;
        }
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                _suppressDiscoverySettingsEvents = true;
                try
                {
                    AutoCopyInboundTextToggleSwitch.IsOn = _connectionPreferences.AutoCopyInboundText;
                }
                finally
                {
                    _suppressDiscoverySettingsEvents = false;
                }
                DiscoverySettingsHintText.Text = $"保存自动复制设置失败：{ex.Message}";
                DiscoverySettingsHintText.Visibility = Visibility.Visible;
                ShowConnectionNotice("保存失败", BrushOf(0xD9, 0x30, 0x26), "未能保存剪贴板自动复制设置", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
        }

        if (!saved || _isClosingCleanedUp)
        {
            return;
        }

        _connectionPreferences = _connectionPreferences with { AutoCopyInboundText = enabled };
        RefreshDiscoverySettingsUi();
        DiscoverySettingsHintText.Text = enabled
            ? "已开启：收到手机发来的文本与链接时将仅写入本机剪贴板（不同步到云端/历史，会覆盖当前剪贴板内容）。"
            : "已关闭：收到手机发来的文本与链接时不自动写入电脑剪贴板。";
        DiscoverySettingsHintText.Visibility = Visibility.Visible;
    }

    private async void OnAutoConnectModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDiscoverySettingsEvents || AutoConnectModeComboBox.SelectedIndex < 0)
        {
            return;
        }

        await SaveDiscoveryPreferencesAsync(AutoScanToggleSwitch.IsOn, ModeFromIndex(AutoConnectModeComboBox.SelectedIndex));
    }

    private async void OnAppThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDiscoverySettingsEvents || AppThemeComboBox.SelectedIndex < 0 || _isClosingCleanedUp)
        {
            return;
        }

        var selectedTheme = AppThemeComboBox.SelectedIndex switch
        {
            1 => DeviceStore.ThemeLight,
            2 => DeviceStore.ThemeDark,
            _ => DeviceStore.ThemeSystem,
        };
        ApplyRequestedAppTheme(selectedTheme);

        if (_discoveryBusy)
        {
            return;
        }

        _discoveryBusy = true;
        try
        {
            await DiscoveryControlBridge.UpdateAppThemeModeAsync(_diagnostics, selectedTheme);
            _connectionPreferences = _connectionPreferences with { AppThemeMode = selectedTheme };
        }
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ApplyRequestedAppTheme(_connectionPreferences.AppThemeMode);
                RefreshDiscoverySettingsUi();
                ShowConnectionNotice("保存失败", BrushOf(0xD9, 0x30, 0x26), "未能保存界面主题设置", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
        }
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
            if (!_isClosingCleanedUp)
            {
                RefreshDiscoverySettingsUi();
            }
            return;
        }

        _discoveryBusy = true;
        var saved = false;
        try
        {
            await DiscoveryControlBridge.UpdatePreferencesAsync(_diagnostics, autoScanEnabled, mode);
            saved = true;
        }
        catch (Exception ex)
        {
            if (!_isClosingCleanedUp)
            {
                ShowConnectionNotice("保存失败", BrushOf(0xD9, 0x30, 0x26), "未能保存发现与自动连接偏好", ex.Message);
            }
        }
        finally
        {
            _discoveryBusy = false;
        }

        if (_isClosingCleanedUp)
        {
            return;
        }

        if (!saved)
        {
            RefreshDiscoverySettingsUi();
            return;
        }

        _connectionPreferences = new ConnectionPreferencesSnapshot(
            _connectionPreferences.HasAuthorizedPairedDevice,
            autoScanEnabled,
            mode,
            _connectionPreferences.AutoCopyInboundText,
            _connectionPreferences.AppThemeMode);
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
        PickShareFolderButton.IsEnabled = !_shareBusy;
        RefreshShareStatusButton.IsEnabled = !_shareBusy;

        var hasPending = _pendingSharePaths.Count > 0;
        PendingSharePanel.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
        if (hasPending)
        {
            PendingShareTitleText.Text = _pendingShareSummaryTitle;
            PendingShareMetaText.Text = _pendingShareSummaryMeta;
            PendingShareReplaceHintText.Visibility = shareStatus.IsActive ? Visibility.Visible : Visibility.Collapsed;
            ConfirmShareButton.IsEnabled = !_shareBusy;
            ClearPendingShareButton.IsEnabled = !_shareBusy;
            if (!_shareBusy)
            {
                PendingShareProgressBar.Visibility = Visibility.Collapsed;
                PendingShareProgressBar.Value = 0;
                PendingShareProgressText.Visibility = Visibility.Collapsed;
                PendingShareProgressText.Text = string.Empty;
            }
        }
        else
        {
            PendingShareProgressBar.Visibility = Visibility.Collapsed;
            PendingShareProgressText.Visibility = Visibility.Collapsed;
        }

        ActiveSharePanel.Visibility = shareStatus.IsActive ? Visibility.Visible : Visibility.Collapsed;

        if (shareStatus.IsActive)
        {
            var sizeVal = shareStatus.Size ?? 0L;
            var chunkVal = shareStatus.ChunkSize ?? 0;
            var transferred = Math.Clamp(shareStatus.TransferredBytes, 0L, Math.Max(0L, sizeVal));
            var percent = sizeVal <= 0
                ? (shareStatus.IsTransferCompleted ? 100.0 : 0.0)
                : Math.Clamp(transferred * 100.0 / sizeVal, 0.0, 100.0);
            ActiveShareFileNameText.Text = _outgoingQueueTotal > 1
                ? $"正在分享（队列 {Math.Max(1, _outgoingQueueSent)} / {_outgoingQueueTotal}）：{shareStatus.FileName}"
                : $"正在分享：{shareStatus.FileName}";
            ActiveShareMetaText.Text = $"大小：{FormatFileSize(sizeVal)}（{sizeVal:N0} 字节）  ·  分块大小：{FormatFileSize(chunkVal)}";
            ActiveShareShaText.Text = $"SHA-256：{shareStatus.Sha256}";
            CancelShareButton.IsEnabled = !_shareBusy;

            if (shareStatus.IsTransferActive || shareStatus.IsTransferCompleted)
            {
                ActiveShareProgressBar.Value = percent;
                ActiveShareProgressBar.Visibility = Visibility.Visible;
                ActiveShareProgressText.Visibility = Visibility.Visible;
                if (shareStatus.IsTransferCompleted)
                {
                    ActiveShareProgressText.Text = $"手机已接收全部文件数据：{FormatFileSize(sizeVal)} / {FormatFileSize(sizeVal)}（100%）";
                    ActiveShareProgressText.Foreground = BrushOf(0x1E, 0x8E, 0x3E);
                }
                else
                {
                    ActiveShareProgressText.Text = $"手机正在接收：{FormatFileSize(transferred)} / {FormatFileSize(sizeVal)}（{percent:F0}%）";
                    ActiveShareProgressText.Foreground = BrushOf(0x0A, 0x59, 0xF7);
                }
            }
            else
            {
                ActiveShareProgressBar.Value = 0;
                ActiveShareProgressBar.Visibility = Visibility.Collapsed;
                ActiveShareProgressText.Text = string.Empty;
                ActiveShareProgressText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            ActiveShareProgressBar.Value = 0;
            ActiveShareProgressBar.Visibility = Visibility.Collapsed;
            ActiveShareProgressText.Text = string.Empty;
            ActiveShareProgressText.Visibility = Visibility.Collapsed;
        }

        // 顶部状态徽章
        if (_shareBusy)
        {
            SetShareBadge("处理中…", BrushOf(0x0A, 0x59, 0xF7), new SolidColorBrush(Colors.White));
        }
        else if (shareStatus.IsActive && shareStatus.IsTransferCompleted)
        {
            SetShareBadge("分享生效中 · 手机已接收完成", BrushOf(0x15, 0x80, 0x3D), new SolidColorBrush(Colors.White));
        }
        else if (shareStatus.IsActive && shareStatus.IsTransferActive)
        {
            var sizeVal = shareStatus.Size ?? 0L;
            var pct = sizeVal > 0 ? Math.Clamp((int)(shareStatus.TransferredBytes * 100L / sizeVal), 0, 99) : 0;
            SetShareBadge($"手机正在接收 ({pct}%)", BrushOf(0x0A, 0x59, 0xF7), new SolidColorBrush(Colors.White));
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

        // 状态提示文本
        if (!string.IsNullOrEmpty(_reverseShareNotice))
        {
            ReverseShareStatusText.Text = _reverseShareNotice;
            ReverseShareStatusText.Foreground = _reverseShareNoticeIsError
                ? (IsEffectiveDarkTheme() ? BrushOf(0xF8, 0x71, 0x71) : BrushOf(0xD9, 0x30, 0x26))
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
            InitializeWithWindow.Initialize(picker, _hwnd);

            var pickedList = await picker.PickMultipleFilesAsync();
            if (pickedList is null || pickedList.Count == 0)
            {
                return;
            }

            const long maxBytes = 8L * 1024 * 1024 * 1024;
            var paths = new List<string>(pickedList.Count);
            long totalBytes = 0;
            FileInfo? firstInfo = null;
            foreach (var item in pickedList)
            {
                if (string.IsNullOrWhiteSpace(item.Path))
                {
                    continue;
                }

                var info = new FileInfo(item.Path);
                if (!info.Exists)
                {
                    _reverseShareNotice = $"所选文件「{item.Name}」不存在或无法访问，请重新选择。";
                    _reverseShareNoticeIsError = true;
                    return;
                }

                totalBytes += info.Length;
                firstInfo ??= info;
                paths.Add(info.FullName);
            }

            if (paths.Count == 0 || firstInfo is null)
            {
                return;
            }

            if (totalBytes > maxBytes)
            {
                _reverseShareNotice = $"所选文件总大小 {FormatFileSize(totalBytes)} 超过 8 GiB 协议上限，请分批发送。";
                _reverseShareNoticeIsError = true;
                return;
            }

            _pendingSharePaths = paths;
            if (paths.Count == 1)
            {
                _pendingShareIsPackage = false;
                _pendingShareSummaryTitle = $"待确认文件：{firstInfo.Name}";
                _pendingShareSummaryMeta = $"文件大小：{FormatFileSize(firstInfo.Length)}（{firstInfo.Length:N0} 字节）";
                _reverseShareNotice = "已选定文件，请核对文件名和大小后点击「确认分享」。";
            }
            else
            {
                _pendingShareIsPackage = true;
                _pendingShareSummaryTitle = $"待确认 {paths.Count} 个文件（{firstInfo.Name} 等）";
                _pendingShareSummaryMeta =
                    $"合计大小：{FormatFileSize(totalBytes)}（确认分享后将自动无压缩打包为 ZIP 发送）";
                _reverseShareNotice = $"已选定 {paths.Count} 个文件，点击「确认分享」后将自动打包为 ZIP。";
            }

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

    private async void OnPickShareFolderClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy || _isClosingCleanedUp)
        {
            return;
        }

        _shareBusy = true;
        RefreshProbeUi();
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || string.IsNullOrWhiteSpace(folder.Path))
            {
                return;
            }

            var dirInfo = new DirectoryInfo(folder.Path);
            if (!dirInfo.Exists)
            {
                _reverseShareNotice = "所选文件夹不存在或无法访问，请重新选择。";
                _reverseShareNoticeIsError = true;
                return;
            }

            _pendingSharePaths = [dirInfo.FullName];
            _pendingShareIsPackage = true;
            _pendingShareSummaryTitle = $"待确认文件夹：{dirInfo.Name}";
            _pendingShareSummaryMeta = "确认分享时将自动流式打包为无压缩 ZIP（跳过符号链接与重解析点，上限 8 GiB）。";
            _reverseShareNotice = $"已选定文件夹「{dirInfo.Name}」，请点击「确认分享」开始打包并发布。";
            _reverseShareNoticeIsError = false;
        }
        catch (Exception ex)
        {
            _reverseShareNotice = $"打开文件夹选择器失败：{ex.Message}";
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
        if (_shareBusy || _isClosingCleanedUp || _pendingSharePaths.Count == 0)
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

        var selectedPaths = _pendingSharePaths.ToArray();
        var isPackage = _pendingShareIsPackage;
        ClearOutgoingQueue();
        _shareBusy = true;
        _reverseShareNotice = isPackage
            ? "正在流式打包无压缩 ZIP 并计算校验值，请稍候…"
            : "正在读取文件并计算 SHA-256 校验值，请稍候…";
        _reverseShareNoticeIsError = false;
        if (isPackage)
        {
            PendingShareProgressBar.Value = 0;
            PendingShareProgressBar.Visibility = Visibility.Visible;
            PendingShareProgressText.Text = "正在扫描待打包文件…";
            PendingShareProgressText.Visibility = Visibility.Visible;
        }

        RefreshProbeUi();
        try
        {
            var lastUiReportTick = 0L;
            var progress = isPackage
                ? new Progress<SharePackageProgress>(p =>
                {
                    var nowTick = Environment.TickCount64;
                    if (p.ProcessedBytes < p.TotalBytes && nowTick - lastUiReportTick < 80)
                    {
                        return;
                    }

                    lastUiReportTick = nowTick;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosingCleanedUp || !_shareBusy)
                        {
                            return;
                        }

                        var pct = p.TotalBytes > 0
                            ? Math.Clamp(p.ProcessedBytes * 100.0 / p.TotalBytes, 0.0, 100.0)
                            : 0.0;
                        PendingShareProgressBar.Value = pct;
                        PendingShareProgressBar.Visibility = Visibility.Visible;
                        PendingShareProgressText.Text =
                            $"正在打包：{FormatFileSize(p.ProcessedBytes)} / {FormatFileSize(p.TotalBytes)}（{pct:F0}%）· {p.CurrentFile}";
                        PendingShareProgressText.Visibility = Visibility.Visible;
                    });
                })
                : null;

            var status = await ReverseShareBridge.PublishPathsAsync(_diagnostics, selectedPaths, progress);
            if (status.IsActive)
            {
                _pendingSharePaths = [];
                _pendingShareSummaryTitle = string.Empty;
                _pendingShareSummaryMeta = string.Empty;
                _pendingShareIsPackage = false;
                _reverseShareNotice = $"「{status.FileName}」已发布分享，等待已配对手机查找并下载。";
                _reverseShareNoticeIsError = false;
            }
            else
            {
                _reverseShareNotice = "未能建立活动分享，请检查所选文件或文件夹后重试。";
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
            PendingShareProgressBar.Visibility = Visibility.Collapsed;
            PendingShareProgressText.Visibility = Visibility.Collapsed;
            RefreshProbeUi();
        }
    }

    private void OnClearPendingShareClick(object sender, RoutedEventArgs e)
    {
        if (_shareBusy)
        {
            return;
        }

        _pendingSharePaths = [];
        _pendingShareSummaryTitle = string.Empty;
        _pendingShareSummaryMeta = string.Empty;
        _pendingShareIsPackage = false;
        _reverseShareNotice = "已清除待确认的所选文件/文件夹。";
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
        ClearOutgoingQueue();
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
        var ip = GetSelectedBindIpv4();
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
        if (_shareBusy || _discoveryBusy || _connectingDeviceId is not null)
        {
            return;
        }

        StopProbeButton.IsEnabled = false;
        StopSessionQuickButton.IsEnabled = false;
        await _diagnostics.StopHostAsync();
        _activeUploadProgress = null;
        _lastNotifiedIncomingUploadId = null;
        HideCancelledUploadNotice();
        RefreshActiveUploadUi();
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
        if (RootLayout.XamlRoot is null || _pairDialogOpen || _confirmDialogOpen || _isClosingCleanedUp)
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
                var ip = GetSelectedBindIpv4();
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

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            SelectNavSection(tag);
        }
    }

    private async void OnOpenSaveFolderClick(object sender, RoutedEventArgs e)
    {
        await LaunchReceiveFolderAsync();
    }

    private void LaunchReceiveFolder()
    {
        _ = LaunchReceiveFolderAsync();
    }

    private async Task LaunchReceiveFolderAsync()
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(SaveFolderTextBox.Text)
                ? Path.Combine(_receiveRoot, "inbox")
                : SaveFolderTextBox.Text;
            Directory.CreateDirectory(dir);
            await Launcher.LaunchFolderPathAsync(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
        }
    }

    private void OnReverseShareStateChanged(ShareStatus _)
    {
        if (_isClosingCleanedUp || _reverseShareProgressUiQueued)
        {
            return;
        }

        _reverseShareProgressUiQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _reverseShareProgressUiQueued = false;
            if (!_isClosingCleanedUp)
            {
                RefreshReverseShareUi();
                MaybeAdvanceOutgoingQueue();
            }
        });
    }

    private void OnFileUploadProgressChanged(UploadProgressNotification notice)
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        var isReceiving = string.Equals(notice.State, "receiving", StringComparison.OrdinalIgnoreCase);
        if (isReceiving)
        {
            _activeUploadProgress = notice;
        }
        else if (_activeUploadProgress is { } current &&
                 string.Equals(current.UploadId, notice.UploadId, StringComparison.Ordinal))
        {
            _activeUploadProgress = null;
        }

        if (_uploadProgressUiQueued)
        {
            return;
        }

        _uploadProgressUiQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _uploadProgressUiQueued = false;
            if (_isClosingCleanedUp)
            {
                return;
            }

            RefreshActiveUploadUi();
            if (_activeUploadProgress is { } active)
            {
                HideCancelledUploadNotice();
            }

            if (_activeUploadProgress is { } activeNotice &&
                activeNotice.TotalBytes > 0 &&
                !string.Equals(_lastNotifiedIncomingUploadId, activeNotice.UploadId, StringComparison.Ordinal))
            {
                _lastNotifiedIncomingUploadId = activeNotice.UploadId;
                if (!string.Equals(_currentNavSection, "transfers", StringComparison.Ordinal))
                {
                    var peerName = ResolvePeerNameById(activeNotice.OwnerDeviceId);
                    ShowConnectionNotice(
                        "接收中",
                        BrushOf(0x0A, 0x59, 0xF7),
                        $"正在接收来自 {peerName} 的文件：{activeNotice.FileName}",
                        $"总大小：{FormatFileSize(activeNotice.TotalBytes)} · 可前往「传输」查看实时接收进度。",
                        actionLabel: "查看进度",
                        actionCallback: () => MainNavView.SelectedItem = NavTransfersItem);
                }
            }
        });
    }

    private string ResolvePeerNameById(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var matched = _pairedDevices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.DeviceName))
            {
                return matched.DeviceName;
            }
        }

        return "鸿蒙手机";
    }

    private void RefreshActiveUploadUi()
    {
        if (_activeUploadProgress is not { } active ||
            !string.Equals(active.State, "receiving", StringComparison.OrdinalIgnoreCase))
        {
            ActiveUploadPanel.Visibility = Visibility.Collapsed;
            InboundUploadBadgeBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var total = Math.Max(0L, active.TotalBytes);
        var committed = Math.Clamp(active.CommittedBytes, 0L, total);
        var percent = total > 0 ? Math.Clamp(committed * 100.0 / total, 0.0, 100.0) : 0.0;
        var peerName = ResolvePeerNameById(active.OwnerDeviceId);

        ActiveUploadTitleText.Text = $"正在接收：{active.FileName}（来自 {peerName}）";
        ActiveUploadProgressBar.Value = percent;
        ActiveUploadMetaText.Text = $"已接收 {FormatFileSize(committed)} / {FormatFileSize(total)}（{percent:F0}%）";
        ActiveUploadPanel.Visibility = Visibility.Visible;

        InboundUploadBadgeText.Text = $"接收中 ({percent:F0}%)";
        InboundUploadBadgeBorder.Background = BrushOf(0x0A, 0x59, 0xF7);
        InboundUploadBadgeBorder.Visibility = Visibility.Visible;
    }

    private void OnFileUploadCompleted(UploadCompletedNotification notice)
    {
        TryShowFileReceivedToastNotification(notice);

        if (_isClosingCleanedUp)
        {
            return;
        }

        if (_activeUploadProgress is { } current &&
            string.Equals(current.UploadId, notice.UploadId, StringComparison.Ordinal))
        {
            _activeUploadProgress = null;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            HideCancelledUploadNotice();
            RefreshActiveUploadUi();
            RefreshReceivedFiles();
            var needNavJump = !string.Equals(_currentNavSection, "transfers", StringComparison.Ordinal) &&
                              !string.Equals(_currentNavSection, "inbox", StringComparison.Ordinal);
            if (needNavJump)
            {
                ShowConnectionNotice(
                    "新文件",
                    BrushOf(0x1E, 0x8E, 0x3E),
                    $"已接收手机文件：{notice.FinalName}",
                    $"文件大小：{FormatFileSize(notice.Size)} · SHA-256 完整性校验通过，已存入收件目录。",
                    actionLabel: "查看文件",
                    actionCallback: () => MainNavView.SelectedItem = NavTransfersItem,
                    secondaryActionLabel: "打开目录",
                    secondaryActionCallback: () => LaunchReceiveFolder());
            }
            else
            {
                ShowConnectionNotice(
                    "新文件",
                    BrushOf(0x1E, 0x8E, 0x3E),
                    $"已接收手机文件：{notice.FinalName}",
                    $"文件大小：{FormatFileSize(notice.Size)} · SHA-256 完整性校验通过，已存入收件目录。",
                    actionLabel: "打开目录",
                    actionCallback: () => LaunchReceiveFolder());
            }
        });
    }

    private void HideCancelledUploadNotice()
    {
        _cancelledUploadTimer.Stop();
        _cancelledUploadRemainingSeconds = 0;
        CancelledUploadPanel.Visibility = Visibility.Collapsed;
        DismissCancelledUploadButton.Content = "关闭(10S)";
    }

    private void OnCancelledUploadTimerTick(object? sender, object e)
    {
        if (_isClosingCleanedUp)
        {
            _cancelledUploadTimer.Stop();
            return;
        }

        _cancelledUploadRemainingSeconds--;
        if (_cancelledUploadRemainingSeconds <= 0)
        {
            HideCancelledUploadNotice();
            return;
        }

        DismissCancelledUploadButton.Content = $"关闭({_cancelledUploadRemainingSeconds}S)";
    }

    private void OnDismissCancelledUploadNoticeClick(object sender, RoutedEventArgs e)
    {
        HideCancelledUploadNotice();
    }

    private void OnFileUploadCancelled(UploadCancelledNotification notice)
    {
        TryShowFileCancelledToastNotification(notice);

        if (_isClosingCleanedUp)
        {
            return;
        }

        if (_activeUploadProgress is { } current &&
            string.Equals(current.UploadId, notice.UploadId, StringComparison.Ordinal))
        {
            _activeUploadProgress = null;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            RefreshActiveUploadUi();
            var peerName = ResolvePeerNameById(notice.OwnerDeviceId);
            var progressHint = notice.CommittedBytes > 0 && notice.TotalBytes > 0
                ? $"传输在 {FormatFileSize(notice.CommittedBytes)} / {FormatFileSize(notice.TotalBytes)} 处取消，未完成的临时分块已清理。"
                : $"总大小：{FormatFileSize(Math.Max(0L, notice.TotalBytes))} · 手机端已取消本次文件发送，临时数据已清理。";

            ApplyCancelledUploadThemeBrush();
            CancelledUploadNoticeText.Text =
                $"发送已取消：「{notice.FileName}」已被 {peerName} 取消发送，未完成的临时分块已自动清理。";
            _cancelledUploadRemainingSeconds = 10;
            DismissCancelledUploadButton.Content = "关闭(10S)";
            CancelledUploadPanel.Visibility = Visibility.Visible;
            _cancelledUploadTimer.Stop();
            _cancelledUploadTimer.Start();

            var showTransferJump = !string.Equals(_currentNavSection, "transfers", StringComparison.Ordinal);
            ShowConnectionNotice(
                "已取消",
                BrushOf(0xD9, 0x30, 0x26),
                $"{peerName} 已取消发送文件：{notice.FileName}",
                progressHint,
                actionLabel: showTransferJump ? "查看传输" : null,
                actionCallback: showTransferJump ? () => MainNavView.SelectedItem = NavTransfersItem : null);
        });
    }

    private static void TryShowFileCancelledToastNotification(UploadCancelledNotification notice)
    {
        try
        {
            var heading = SecurityElement.Escape($"手机已取消发送文件：{notice.FileName}") ?? "手机已取消文件发送";
            var detailText = notice.CommittedBytes > 0 && notice.TotalBytes > 0
                ? $"传输在 {FormatFileSize(notice.CommittedBytes)} / {FormatFileSize(notice.TotalBytes)} 处取消，临时数据已清理。"
                : "手机端已主动取消本次文件发送任务。";
            var detail = SecurityElement.Escape(detailText) ?? string.Empty;
            var toastXml =
                $"<toast><visual><binding template=\"ToastGeneric\"><text>{heading}</text><text>{detail}</text></binding></visual></toast>";
            var xml = new XmlDocument();
            xml.LoadXml(toastXml);
            ToastNotificationManager.CreateToastNotifier("HongChuangLink").Show(new ToastNotification(xml));
        }
        catch (Exception)
        {
            // 未打包桌面会话缺少已注册 AUMID 时静默回退至窗口内通知浮层。
        }
    }

    private static void TryShowFileReceivedToastNotification(UploadCompletedNotification notice)
    {
        try
        {
            var heading = SecurityElement.Escape($"已接收手机文件：{notice.FinalName}") ?? "鸿窗互联收到新文件";
            var detail = SecurityElement.Escape(
                $"大小：{FormatFileSize(notice.Size)} · SHA-256 校验通过，已存入收件目录。") ?? string.Empty;
            var toastXml =
                $"<toast><visual><binding template=\"ToastGeneric\"><text>{heading}</text><text>{detail}</text></binding></visual></toast>";
            var xml = new XmlDocument();
            xml.LoadXml(toastXml);
            ToastNotificationManager.CreateToastNotifier("HongChuangLink").Show(new ToastNotification(xml));
        }
        catch (Exception)
        {
            // 未打包桌面会话缺少已注册 AUMID 时静默回退至窗口内通知浮层。
        }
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
        TransfersRecentFilesHost.Children.Clear();
        if (files.Length == 0)
        {
            TransfersRecentFilesHost.Visibility = Visibility.Collapsed;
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

        TransfersRecentFilesHost.Visibility = Visibility.Visible;
        for (var idx = 0; idx < files.Length; idx++)
        {
            var file = files[idx];
            ReceivedFilesCardsHost.Children.Add(CreateReceivedFileCard(file));
            if (idx < 5)
            {
                TransfersRecentFilesHost.Children.Add(CreateReceivedFileCard(file));
            }
        }
    }

    private Border CreateReceivedFileCard(FileInfo file)
    {
        var card = CreateCardBorder();
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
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
        Grid.SetColumn(name, 1);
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

    public bool CanStartMinimizedToTray => _tray.IsInitialized && _desktopPreferences.MinimizeToTrayEnabled;

    private void InitializeSystemTray()
    {
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
            _tray.ShowMainWindowRequested += () => DispatcherQueue.TryEnqueue(ShowMainWindowFromTray);
            _tray.OpenInboxFolderRequested += () => DispatcherQueue.TryEnqueue(LaunchReceiveFolder);
            _tray.ToggleStartupRequested += enabled => DispatcherQueue.TryEnqueue(() => ApplyStartupSetting(enabled));
            _tray.ExitApplicationRequested += () => DispatcherQueue.TryEnqueue(ExitFromTray);
            _tray.ContextMenuOpening += () => _tray.UpdateStartupChecked(StartupRegistrationService.IsEnabled());
            _tray.Initialize("鸿窗互联", File.Exists(icoPath) ? icoPath : null);
        }
        catch (Exception)
        {
            // 托盘初始化失败时静默降级为普通关闭退出，绝不阻塞启动。
        }
    }

    private void ShowMainWindowFromTray()
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        try
        {
            AppWindow.Show();
            _ = ShowWindowNative(_hwnd, 9);
            _ = SetForegroundWindowNative(_hwnd);
            Activate();
        }
        catch (Exception)
        {
        }
    }

    private void ExitFromTray()
    {
        _allowRealClose = true;
        Close();
    }

    private void OnAppWindowClosing(
        Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_allowRealClose || _isClosingCleanedUp)
        {
            return;
        }

        if (_desktopPreferences.MinimizeToTrayEnabled && _tray.IsInitialized)
        {
            args.Cancel = true;
            sender.Hide();
            if (!_desktopPreferences.CloseHintShown)
            {
                _tray.ShowBalloonTip(
                    "鸿窗互联仍在后台运行",
                    "主窗口已最小化到系统托盘，手机仍可随时连接。右键托盘图标可彻底退出。");
                _desktopPreferences.TryMarkCloseHintShown(out _);
            }
        }
    }

    private void RefreshDesktopPreferencesUi()
    {
        var startupEnabled = StartupRegistrationService.IsEnabled();
        var contextMenuEnabled = ShellContextMenuService.IsEnabled();
        _tray.UpdateStartupChecked(startupEnabled);
        _suppressDesktopPrefEvents = true;
        try
        {
            MinimizeToTrayToggleSwitch.IsOn = _desktopPreferences.MinimizeToTrayEnabled;
            StartupToggleSwitch.IsOn = startupEnabled;
            ShellContextMenuToggleSwitch.IsOn = contextMenuEnabled;
        }
        finally
        {
            _suppressDesktopPrefEvents = false;
        }

        if (!_tray.IsInitialized)
        {
            MinimizeToTrayToggleSwitch.IsEnabled = false;
            DesktopPreferencesHintText.Text = string.IsNullOrWhiteSpace(_tray.LastErrorMessage)
                ? "当前环境系统托盘不可用，关闭窗口将直接退出应用。"
                : $"系统托盘不可用（{_tray.LastErrorMessage}），关闭窗口将直接退出应用。";
            DesktopPreferencesHintText.Visibility = Visibility.Visible;
        }
        else
        {
            MinimizeToTrayToggleSwitch.IsEnabled = true;
        }
    }

    private void OnMinimizeToTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressDesktopPrefEvents)
        {
            return;
        }

        var enabled = MinimizeToTrayToggleSwitch.IsOn;
        if (!_desktopPreferences.TrySave(_desktopPreferences.Current with { MinimizeToTrayEnabled = enabled }, out var error))
        {
            _suppressDesktopPrefEvents = true;
            try
            {
                MinimizeToTrayToggleSwitch.IsOn = _desktopPreferences.MinimizeToTrayEnabled;
            }
            finally
            {
                _suppressDesktopPrefEvents = false;
            }

            DesktopPreferencesHintText.Text = error ?? "保存托盘驻留设置失败。";
            DesktopPreferencesHintText.Visibility = Visibility.Visible;
            return;
        }

        DesktopPreferencesHintText.Text = enabled
            ? "已开启：点击右上角关闭按钮后将最小化至系统托盘保持连接在线。"
            : "已关闭：点击右上角关闭按钮将直接退出鸿窗互联并断开连接。";
        DesktopPreferencesHintText.Visibility = Visibility.Visible;
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressDesktopPrefEvents)
        {
            return;
        }

        ApplyStartupSetting(StartupToggleSwitch.IsOn);
    }

    private void ApplyStartupSetting(bool enabled)
    {
        var result = StartupRegistrationService.SetEnabled(enabled);
        _tray.UpdateStartupChecked(result.IsEnabled);
        _suppressDesktopPrefEvents = true;
        try
        {
            StartupToggleSwitch.IsOn = result.IsEnabled;
        }
        finally
        {
            _suppressDesktopPrefEvents = false;
        }

        if (!result.Success)
        {
            DesktopPreferencesHintText.Text = result.ErrorMessage ?? "更新开机自启设置失败。";
            DesktopPreferencesHintText.Visibility = Visibility.Visible;
            ShowConnectionNotice("设置失败", BrushOf(0xD9, 0x30, 0x26), "未能更新开机自启设置",
                result.ErrorMessage ?? "请检查当前用户权限。");
            return;
        }

        DesktopPreferencesHintText.Text = result.IsEnabled
            ? "已开启：Windows 登录后将在后台静默启动并驻留系统托盘。"
            : "已关闭开机自动启动。";
        DesktopPreferencesHintText.Visibility = Visibility.Visible;
    }

    private void OnShellContextMenuToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressDesktopPrefEvents)
        {
            return;
        }

        ApplyShellContextMenuSetting(ShellContextMenuToggleSwitch.IsOn);
    }

    private void ApplyShellContextMenuSetting(bool enabled)
    {
        var result = ShellContextMenuService.SetEnabled(enabled);
        _suppressDesktopPrefEvents = true;
        try
        {
            ShellContextMenuToggleSwitch.IsOn = result.IsEnabled;
        }
        finally
        {
            _suppressDesktopPrefEvents = false;
        }

        if (!result.Success)
        {
            DesktopPreferencesHintText.Text = result.ErrorMessage ?? "更新右键菜单设置失败。";
            DesktopPreferencesHintText.Visibility = Visibility.Visible;
            ShowConnectionNotice("设置失败", BrushOf(0xD9, 0x30, 0x26), "未能更新右键菜单设置",
                result.ErrorMessage ?? "请确认 ShellExt 扩展文件完整且当前用户权限正常。");
            return;
        }

        DesktopPreferencesHintText.Text = result.IsEnabled
            ? "已启用右键发送：单文件直发，多选文件可选 ZIP 或分别发送，文件夹可直接打包 ZIP（Win11 在「显示更多选项」中）。"
            : "已移除文件资源管理器右键菜单项。";
        DesktopPreferencesHintText.Visibility = Visibility.Visible;
    }

    private void ClearOutgoingQueue()
    {
        _outgoingFileQueue.Clear();
        _outgoingQueueTotal = 0;
        _outgoingQueueSent = 0;
        _activeQueueOfferId = null;
    }

    private void MaybeAdvanceOutgoingQueue()
    {
        if (_isClosingCleanedUp || _shareBusy || _advancingQueue || _outgoingFileQueue.Count == 0)
        {
            return;
        }

        var status = ReverseShareBridge.GetStatus(_diagnostics);
        if (!status.IsActive || !status.IsTransferCompleted)
        {
            return;
        }

        if (_activeQueueOfferId is not null &&
            !string.Equals(status.OfferId, _activeQueueOfferId, StringComparison.Ordinal))
        {
            return;
        }

        _ = AdvanceOutgoingQueueAsync();
    }

    private async Task HandleShellSendRequestAsync(ShellSendRequest request)
    {
        if (_isClosingCleanedUp || request.Paths.Count == 0)
        {
            return;
        }

        ShowMainWindowFromTray();
        MainNavView.SelectedItem = NavTransfersItem;

        if (!HasAuthorizedPairedDevice())
        {
            _reverseShareNotice = "当前尚未配对鸿蒙手机。请先生成配对二维码并完成扫码配对，再使用右键发送到手机。";
            _reverseShareNoticeIsError = true;
            RefreshReverseShareUi();
            ShowConnectionNotice("尚未配对", BrushOf(0xD9, 0x30, 0x26), "无法发送到手机",
                "请先连接并配对一台鸿蒙手机后再通过右键发送文件。");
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

        if (_shareBusy)
        {
            _reverseShareNotice = "当前正在处理其他分享任务，请稍候完成后再试。";
            _reverseShareNoticeIsError = true;
            RefreshReverseShareUi();
            return;
        }

        ClearOutgoingQueue();
        _pendingSharePaths = [];
        _pendingShareSummaryTitle = string.Empty;
        _pendingShareSummaryMeta = string.Empty;
        _pendingShareIsPackage = false;

        if (string.Equals(request.Mode, ShellSendIpcService.ModeSeparate, StringComparison.OrdinalIgnoreCase) &&
            request.Paths.Count > 1)
        {
            foreach (var path in request.Paths)
            {
                _outgoingFileQueue.Enqueue(path);
            }

            _outgoingQueueTotal = _outgoingFileQueue.Count;
            _outgoingQueueSent = 0;
            await AdvanceOutgoingQueueAsync();
            return;
        }

        var isZip = string.Equals(request.Mode, ShellSendIpcService.ModeZip, StringComparison.OrdinalIgnoreCase);
        var singleFolderName = isZip && request.Paths.Count == 1
            ? Path.GetFileName(request.Paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : string.Empty;
        _shareBusy = true;
        _reverseShareNotice = isZip
            ? (request.Paths.Count == 1
                ? $"正在将文件夹「{singleFolderName}」打包为无压缩 ZIP，请稍候…"
                : $"正在将 {request.Paths.Count} 项打包为无压缩 ZIP，请稍候…")
            : "正在读取文件并计算 SHA-256 校验值，请稍候…";
        _reverseShareNoticeIsError = false;
        if (isZip)
        {
            PendingShareProgressBar.Value = 0;
            PendingShareProgressBar.Visibility = Visibility.Visible;
            PendingShareProgressText.Text = "正在扫描待打包文件…";
            PendingShareProgressText.Visibility = Visibility.Visible;
        }

        RefreshProbeUi();
        try
        {
            var lastUiReportTick = 0L;
            var progress = isZip
                ? new Progress<SharePackageProgress>(p =>
                {
                    var nowTick = Environment.TickCount64;
                    if (p.ProcessedBytes < p.TotalBytes && nowTick - lastUiReportTick < 80)
                    {
                        return;
                    }

                    lastUiReportTick = nowTick;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosingCleanedUp || !_shareBusy)
                        {
                            return;
                        }

                        var pct = p.TotalBytes > 0
                            ? Math.Clamp(p.ProcessedBytes * 100.0 / p.TotalBytes, 0.0, 100.0)
                            : 0.0;
                        PendingShareProgressBar.Value = pct;
                        PendingShareProgressBar.Visibility = Visibility.Visible;
                        PendingShareProgressText.Text =
                            $"正在打包：{FormatFileSize(p.ProcessedBytes)} / {FormatFileSize(p.TotalBytes)}（{pct:F0}%）· {p.CurrentFile}";
                        PendingShareProgressText.Visibility = Visibility.Visible;
                    });
                })
                : null;

            var status = await ReverseShareBridge.PublishPathsAsync(_diagnostics, request.Paths, progress);
            if (status.IsActive)
            {
                _reverseShareNotice = isZip
                    ? (request.Paths.Count == 1
                        ? $"已将文件夹「{singleFolderName}」打包为「{status.FileName}」并发布分享，等待手机接收。"
                        : $"已将 {request.Paths.Count} 项打包为「{status.FileName}」并发布分享，等待手机接收。")
                    : $"「{status.FileName}」已发布分享，等待手机接收。";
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
            _reverseShareNotice = $"右键发送失败：{ex.Message}";
            _reverseShareNoticeIsError = true;
        }
        finally
        {
            _shareBusy = false;
            PendingShareProgressBar.Visibility = Visibility.Collapsed;
            PendingShareProgressText.Visibility = Visibility.Collapsed;
            RefreshProbeUi();
        }
    }

    private async Task AdvanceOutgoingQueueAsync()
    {
        if (_advancingQueue || _isClosingCleanedUp)
        {
            return;
        }

        _advancingQueue = true;
        try
        {
            while (_outgoingFileQueue.Count > 0 && !_isClosingCleanedUp)
            {
                var nextPath = _outgoingFileQueue.Dequeue();
                var nextIndex = _outgoingQueueSent + 1;
                _shareBusy = true;
                _reverseShareNotice = $"正在准备分别发送队列第 {nextIndex} / {_outgoingQueueTotal} 个文件…";
                _reverseShareNoticeIsError = false;
                RefreshProbeUi();
                try
                {
                    var status = await ReverseShareBridge.PublishPathsAsync(
                        _diagnostics,
                        new[] { nextPath },
                        queueIndex: nextIndex,
                        queueTotal: _outgoingQueueTotal);
                    if (status.IsActive)
                    {
                        _outgoingQueueSent = nextIndex;
                        _activeQueueOfferId = status.OfferId;
                        _reverseShareNotice = _outgoingFileQueue.Count > 0
                            ? $"「{status.FileName}」已发布（队列 {nextIndex} / {_outgoingQueueTotal}），手机接收完成后将自动发送下一个。"
                            : $"「{status.FileName}」已发布（队列 {nextIndex} / {_outgoingQueueTotal}，最后一个文件）。";
                        _reverseShareNoticeIsError = false;
                        return;
                    }

                    _reverseShareNotice = $"无法发布队列文件「{Path.GetFileName(nextPath)}」，已尝试跳过。";
                    _reverseShareNoticeIsError = true;
                }
                catch (Exception ex)
                {
                    _reverseShareNotice = $"队列文件「{Path.GetFileName(nextPath)}」发送失败：{ex.Message}";
                    _reverseShareNoticeIsError = true;
                }
                finally
                {
                    _shareBusy = false;
                    RefreshProbeUi();
                }
            }

            if (_outgoingFileQueue.Count == 0 && _outgoingQueueTotal > 0 && !_isClosingCleanedUp)
            {
                _activeQueueOfferId = null;
            }
        }
        finally
        {
            _advancingQueue = false;
            _shareBusy = false;
            RefreshProbeUi();
        }
    }

    private void OnRemoteInputEnabledChanged(bool enabled)
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosingCleanedUp)
            {
                RefreshRemoteControlUi();
            }
        });
    }

    private void OnRemoteControlPresenceChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosingCleanedUp)
            {
                RefreshRemoteControlUi();
            }
        });
    }

    private void OnRemoteControlAutoDisabled(string reason)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            RefreshRemoteControlUi();
            ShowConnectionNotice("已自动关闭", BrushOf(0xF5, 0x9E, 0x0B), "已自动关闭无线遥控授权", reason);
        });
    }

    private void RefreshRemoteControlUi()
    {
        var enabled = _diagnostics.IsRemoteInputEnabled;
        _suppressRemoteInputEvents = true;
        try
        {
            RemoteInputToggleSwitch.IsOn = enabled;
            DevicesRemoteInputToggleSwitch.IsOn = enabled;
        }
        finally
        {
            _suppressRemoteInputEvents = false;
        }

        ApplyRemoteControlBannerThemeBrush(IsEffectiveDarkTheme());
        RemoteControlActiveBanner.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SettingsEmergencyStopButton.IsEnabled = enabled;
        DevicesEmergencyStopButton.IsEnabled = enabled;
        DevicesRemoteInputBadgeBorder.Background = enabled
            ? BrushOf(0xDC, 0x26, 0x26)
            : (IsEffectiveDarkTheme() ? BrushOf(0x33, 0x41, 0x55) : BrushOf(0xE2, 0xE8, 0xF0));
        DevicesRemoteInputBadgeText.Text = enabled ? "已允许遥控" : "默认已关闭";
        DevicesRemoteInputBadgeText.Foreground = enabled
            ? new SolidColorBrush(Colors.White)
            : PrimaryTextBrush();

        if (!enabled)
        {
            _remoteIdleCountdownTimer.Stop();
            RemoteControlBannerText.Text =
                "远程控制已开启：已配对手机可控制鼠标光标、PPT 翻页与媒体键（遵循 Windows UIPI 安全边界）";
            DevicesRemoteInputStatusText.Text =
                "默认关闭。无在线手机时自动关闭；开启后离开操控页或退后台 3 分钟自动关闭。";
            return;
        }

        var remaining = _diagnostics.RemoteControlAutoDisableRemaining;
        if (remaining is { } left)
        {
            var totalSeconds = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds));
            var countdown = $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
            RemoteControlBannerText.Text =
                $"远程控制已开启：未检测到手机停留在操控界面，{countdown} 后自动关闭（遵循 Windows UIPI 安全边界）";
            DevicesRemoteInputStatusText.Text =
                $"已授权：当前未检测到手机在前台停留在操控界面，将在 {countdown} 后自动关闭。使用完毕请点击「一键急停」或关闭开关。";
            if (!_remoteIdleCountdownTimer.IsEnabled)
            {
                _remoteIdleCountdownTimer.Start();
            }
        }
        else
        {
            _remoteIdleCountdownTimer.Stop();
            RemoteControlBannerText.Text =
                "远程控制已开启：手机正在操控界面停留，可控制鼠标光标、PPT 翻页与媒体键（遵循 Windows UIPI 安全边界）";
            DevicesRemoteInputStatusText.Text =
                "已授权：检测到手机正在前台操控界面停留（离开操控页或切至后台 3 分钟后自动关闭）。";
        }
    }

    private void OnRemoteInputToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressRemoteInputEvents || _isClosingCleanedUp)
        {
            return;
        }

        var targetEnabled = sender is ToggleSwitch toggle && toggle.IsOn;
        _diagnostics.SetRemoteInputEnabled(targetEnabled);
        RefreshRemoteControlUi();
    }

    private void OnEmergencyStopRemoteInputClick(object sender, RoutedEventArgs e)
    {
        _diagnostics.EmergencyStopRemoteInput();
        RefreshRemoteControlUi();
        ShowConnectionNotice("已急停", BrushOf(0xDC, 0x26, 0x26), "已立即关闭无线遥控授权",
            "已断开输入注入并向在线手机同步停用状态。");
    }

    private async void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        _isClosingCleanedUp = true;
        AppWindow.Closing -= OnAppWindowClosing;
        _connectionNoticeTimer.Stop();
        _cancelledUploadTimer.Stop();
        _discoveryPruneTimer.Stop();
        _sasWindowTimer.Stop();
        _remoteIdleCountdownTimer.Stop();
        _diagnostics.InboundMessageReceived -= OnInboundMessageReceived;
        _diagnostics.MessagesStateChanged -= OnMessagesStateChanged;
        _diagnostics.FileUploadCompleted -= OnFileUploadCompleted;
        _diagnostics.FileUploadProgressChanged -= OnFileUploadProgressChanged;
        _diagnostics.FileUploadCancelled -= OnFileUploadCancelled;
        _diagnostics.ReverseShareStateChanged -= OnReverseShareStateChanged;
        _diagnostics.RemoteInputEnabledChanged -= OnRemoteInputEnabledChanged;
        _diagnostics.RemoteControlPresenceChanged -= OnRemoteControlPresenceChanged;
        _diagnostics.RemoteControlAutoDisabled -= OnRemoteControlAutoDisabled;
        DetachScreenShareHandlers();
        args.Handled = true;
        try
        {
            ClearOutgoingQueue();
            _shellSendIpc?.Dispose();
            _shellSendIpc = null;
            _tray.Dispose();
            _screenShareWindow?.Close();
            _screenShareWindow = null;
            await _diagnostics.DisposeAsync();
        }
        finally
        {
            Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowNative(nint hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetForegroundWindowNative(nint hWnd);

    private double _lastMinSizeDpiScale;

    private void UpdateMinWindowSizeForCurrentDpi()
    {
        if (_isClosingCleanedUp || AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter overlapped)
        {
            return;
        }

        var scale = RootLayout.XamlRoot?.RasterizationScale ?? GetWindowDpiScale(_hwnd);
        if (scale <= 0 || Math.Abs(scale - _lastMinSizeDpiScale) < 0.01)
        {
            return;
        }

        _lastMinSizeDpiScale = scale;
        var minWidth = (int)Math.Round(720 * scale);
        var minHeight = (int)Math.Round(540 * scale);
        try
        {
            var displayArea = Microsoft.UI.Windowing.DisplayArea
                .GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var workArea = displayArea.WorkArea;
                if (workArea.Width > 0 && workArea.Height > 0)
                {
                    minWidth = Math.Min(minWidth, (int)(workArea.Width * 0.94));
                    minHeight = Math.Min(minHeight, (int)(workArea.Height * 0.92));
                }
            }
        }
        catch (Exception)
        {
        }

        overlapped.PreferredMinimumWidth = minWidth;
        overlapped.PreferredMinimumHeight = minHeight;
    }

    private void ResizeWindowForDpi(int logicalWidth, int logicalHeight)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetWindowDpiScale(hwnd);
        var targetWidth = (int)Math.Round(logicalWidth * scale);
        var targetHeight = (int)Math.Round(logicalHeight * scale);
        var minWidth = (int)Math.Round(720 * scale);
        var minHeight = (int)Math.Round(540 * scale);
        try
        {
            var displayArea = Microsoft.UI.Windowing.DisplayArea
                .GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var workArea = displayArea.WorkArea;
                if (workArea.Width > 0 && workArea.Height > 0)
                {
                    targetWidth = Math.Min(targetWidth, (int)(workArea.Width * 0.94));
                    targetHeight = Math.Min(targetHeight, (int)(workArea.Height * 0.92));
                    minWidth = Math.Min(minWidth, (int)(workArea.Width * 0.94));
                    minHeight = Math.Min(minHeight, (int)(workArea.Height * 0.92));
                }
            }
        }
        catch (Exception)
        {
        }

        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter overlapped)
        {
            _lastMinSizeDpiScale = scale;
            overlapped.PreferredMinimumWidth = minWidth;
            overlapped.PreferredMinimumHeight = minHeight;
        }

        AppWindow.Resize(new SizeInt32(Math.Max(minWidth, targetWidth), Math.Max(minHeight, targetHeight)));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static double GetWindowDpiScale(IntPtr hwnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            return dpi >= 96 ? dpi / 96.0 : 1.0;
        }
        catch (Exception)
        {
            return 1.0;
        }
    }

    private Border CreateCardBorder() => new()
    {
        Background = CardBackgroundBrush(),
        CornerRadius = new CornerRadius(18),
        BorderBrush = CardStrokeBrush(),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(18),
    };

    private Brush CardBackgroundBrush() =>
        IsEffectiveDarkTheme()
            ? new SolidColorBrush(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF));

    private Brush SecondaryTextBrush() =>
        IsEffectiveDarkTheme()
            ? BrushOf(0x94, 0xA3, 0xB8)
            : BrushOf(0x5A, 0x66, 0x78);

    private Brush PrimaryTextBrush() =>
        IsEffectiveDarkTheme()
            ? BrushOf(0xF1, 0xF5, 0xF9)
            : BrushOf(0x18, 0x24, 0x31);

    private Brush CardStrokeBrush() =>
        IsEffectiveDarkTheme()
            ? new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x14, 0x0F, 0x17, 0x2A));

    private static Border CreateBadge(string text, SolidColorBrush bg, SolidColorBrush fg) =>
        CreateBadge(new TextBlock { Text = text, FontSize = 11, Foreground = fg }, bg);

    private static Border CreateBadge(UIElement content, SolidColorBrush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(9, 2, 9, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = content,
    };

    private static SolidColorBrush BrushOf(byte r, byte g, byte b) =>
        BrushOf(255, r, g, b);

    private static SolidColorBrush BrushOf(byte a, byte r, byte g, byte b) =>
        new(Color.FromArgb(a, r, g, b));
}
