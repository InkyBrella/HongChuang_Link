using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.AspNetCore.Builder;

namespace HongChuangLink.App.Services;

/// <summary>
/// 可供桌面端宿主监听绑定的本机 IPv4 网卡候选项。
/// </summary>
public sealed record NetworkInterfaceCandidate(
    string IpAddress,
    string DisplayLabel,
    bool IsVirtualOrTunnel,
    int SortPriority)
{
    public override string ToString() => DisplayLabel;
}

public sealed class DiagnosticsHostService : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Win32RemoteInputInjector _remoteInput = new();
    private readonly RemoteControlIdleGuard _remoteIdleGuard =
        new(RemoteInputProtocol.DefaultRemoteControlIdleTimeout);
    private ProbeIdentity? _identity;
    private WebApplication? _app;
    private ShareStore? _shareStore;
    private DeviceStore? _deviceStore;
    private PairRequestStore? _pairRequests;
    private ControlChannelHub? _control;
    private LanDiscoveryService? _discovery;
    private EventLogStore? _eventStore;
    private MessageStore? _messageStore;
    private HostContext? _hostContext;
    private IPAddress? _boundAddress;
    private int _boundPort;
    private string _deviceName = "Windows 电脑";
    private string _stateDirectory = DefaultStateDirectory();

    public bool IsRunning => _app is not null;
    public bool IsRemoteInputEnabled => _remoteInput.IsEnabled;
    public bool HasActiveRemoteControlPresence => _control?.HasActiveRemoteControlPresence == true;
    public TimeSpan? RemoteControlAutoDisableRemaining => _remoteIdleGuard.GetRemaining();
    public event Action<bool>? RemoteInputEnabledChanged;
    public event Action? RemoteControlPresenceChanged;
    public event Action<string>? RemoteControlAutoDisabled;

    public DiagnosticsHostService()
    {
        _remoteInput.EnabledChanged += OnRemoteInputEnabledChanged;
        _remoteIdleGuard.StateChanged += RaiseRemoteControlPresenceChanged;
        _remoteIdleGuard.AutoDisableRequested += OnRemoteControlIdleTimeout;
    }

    public void SetRemoteInputEnabled(bool enabled) => _remoteInput.SetEnabled(enabled);

    public void EmergencyStopRemoteInput() => _remoteInput.EmergencyStop();

    public string EndpointText { get; private set; } = "未启动";
    public string CaDerBase64 { get; private set; } = string.Empty;
    public string ServerPublicKeyPin { get; private set; } = string.Empty;
    public string ServerKeyTier { get; private set; } = string.Empty;
    public string StatusMessage { get; private set; } = "M0 诊断宿主未运行。可按需启动以供手机开发诊断页联调。";
    public PairingSession? Pairing { get; private set; }

    public bool IsPublicNetwork { get; private set; }

    public string LastApprovedQrDeviceNotice { get; private set; } = string.Empty;

    /// <summary>
    /// Raised when a paired phone starts a /v1/media/screen mirroring session on the hosted media plane.
    /// </summary>
    public event Action<ScreenSessionMetadata>? ScreenSessionStarted;

    /// <summary>
    /// Raised for every reassembled inbound media frame. The subscriber takes ownership of the pooled
    /// buffer, returns it to <c>ArrayPool&lt;byte&gt;.Shared</c>, and closes the ACK feedback loop.
    /// </summary>
    public event Action<ScreenInboundPacket>? ScreenFrameReceived;

    /// <summary>
    /// Raised when the phone toggles the privacy mask. Parameters are the device id and the new masked state.
    /// </summary>
    public event Action<string, bool>? ScreenPrivacyChanged;

    /// <summary>
    /// Raised exactly once when a mirroring session ends. Parameters are the device id and the stop reason.
    /// </summary>
    public event Action<string, string>? ScreenSessionStopped;

    /// <summary>
    /// Not empty when the last start found an identity file or the paired-device table unreadable. Existing
    /// pairings are lost in that case, so the text tells the user to pair again. It is also appended to
    /// <see cref="StatusMessage"/>.
    /// </summary>
    public string StateWarning { get; private set; } = string.Empty;

    /// <summary>
    /// True when the persistent pairing host is running and at least one authorized device (durable or this
    /// session) can act on shared offers and control connections.
    /// </summary>
    public bool HasAuthorizedPairedDevice =>
        _app is not null && (_deviceStore is { HasAnyDevice: true } || Pairing is { IsPaired: true });

    /// <summary>
    /// 无论宿主当前是否运行，只要持久化存储中存在已配对设备记录或当前会话已完成配对即返回 <see langword="true"/>。
    /// </summary>
    public bool HasSavedPairedDevice => ReadDeviceStore(store => store.HasAnyDevice, false) ||
        (_app is not null && Pairing is { IsPaired: true });

    /// <summary>
    /// 最近一次连接服务启动失败的中文分类标题；未发生错误或已停止时为空字符串。
    /// </summary>
    public string LastStartErrorTitle { get; private set; } = string.Empty;

    /// <summary>
    /// 最近一次连接服务启动失败的中文原因与解决指引；未发生错误或已停止时为空字符串。
    /// </summary>
    public string LastStartErrorDetail { get; private set; } = string.Empty;

    /// <summary>
    /// 手机端文件上传完成校验并交付至本地收件箱时触发。
    /// </summary>
    public event Action<UploadCompletedNotification>? FileUploadCompleted;

    /// <summary>
    /// 手机端文件上传分块进度推进、完成或取消时触发。
    /// </summary>
    public event Action<UploadProgressNotification>? FileUploadProgressChanged;

    /// <summary>
    /// 手机端主动取消未完成的文件上传任务时触发。
    /// </summary>
    public event Action<UploadCancelledNotification>? FileUploadCancelled;

    /// <summary>
    /// 反向文件分享状态或手机端下载拉取进度变化时触发。
    /// </summary>
    public event Action<ShareStatus>? ReverseShareStateChanged;

    public bool AutoScanEnabled => ReadDeviceStore(store => store.AutoScanEnabled, true);

    public string AutoConnectMode => ReadDeviceStore(store => store.AutoConnectMode, DeviceStore.ModeDefaultOnly);

    public bool AutoCopyInboundText => ReadDeviceStore(store => store.AutoCopyInboundText, false);

    public string AppThemeMode => ReadDeviceStore(store => store.AppThemeMode, DeviceStore.ThemeSystem);

    public event Action? DevicesStateChanged;

    /// <summary>
    /// Raised when a paired phone sends a text or link message that the host accepted and stored.
    /// </summary>
    public event Action<StoredMessageRecord>? InboundMessageReceived;

    /// <summary>
    /// Raised when the retained message list changes: a new message, a delivery confirmation, a removal,
    /// or a clear.
    /// </summary>
    public event Action? MessagesStateChanged;

    /// <summary>
    /// Overrides the durable state directory (used by tests). Must be set before <see cref="StartAsync"/>.
    /// </summary>
    public string StateDirectory
    {
        get => _stateDirectory;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _stateDirectory = value;
            }
        }
    }

    public string DeviceName
    {
        get => _deviceName;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _deviceName = value.Trim();
            }
        }
    }

    public static string DefaultStateDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HongChuangLink");

    /// <summary>
    /// 枚举本机活动单播 IPv4 网卡候选项，自动对虚拟/代理网卡降权并在末尾附带本机回环项。
    /// </summary>
    public static IReadOnlyList<NetworkInterfaceCandidate> GetCandidateNetworkInterfaces() =>
        NetworkInterfaceClassifier.GetSystemCandidateInterfaces()
            .Select(item => new NetworkInterfaceCandidate(
                item.IpAddress,
                item.DisplayLabel,
                item.IsVirtualOrTunnel,
                item.SortPriority))
            .ToList();

    /// <summary>
    /// 对单个网卡及其单播 IPv4 地址计算物理/虚拟分类、排序优先级与友好显示标签。
    /// </summary>
    public static NetworkInterfaceCandidate ClassifyNetworkAddress(string adapterName, string adapterDescription,
        NetworkInterfaceType interfaceType, IPAddress address, bool hasIpv4Gateway)
    {
        var classified = NetworkInterfaceClassifier.ClassifyAddress(
            adapterName, adapterDescription, interfaceType, address, hasIpv4Gateway);
        return new NetworkInterfaceCandidate(
            classified.IpAddress,
            classified.DisplayLabel,
            classified.IsVirtualOrTunnel,
            classified.SortPriority);
    }

    public static IReadOnlyList<string> GetCandidateIpv4Addresses() =>
        GetCandidateNetworkInterfaces().Select(c => c.IpAddress).ToList();

    public async Task<bool> StartAsync(string ipText, int port, string? receiveRoot = null)
    {
        LastStartErrorTitle = string.Empty;
        LastStartErrorDetail = string.Empty;

        if (!IPAddress.TryParse(ipText, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or >= 224 ||
            port is < 1 or > 65535)
        {
            StatusMessage = "请选择有效的单播 IPv4 地址和 1–65535 端口。";
            LastStartErrorTitle = "连接服务启动失败";
            LastStartErrorDetail = StatusMessage;
            return false;
        }

        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();

            ProbeIdentity? identity = null;
            WebApplication? app = null;
            ShareStore? shareStore = null;
            DeviceStore? deviceStore = null;
            PairRequestStore? pairRequests = null;
            ControlChannelHub? control = null;
            LanDiscoveryService? discovery = null;
            EventLogStore? eventStore = null;
            MessageStore? messageStore = null;
            HostContext? hostContext = null;
            try
            {
                var pairing = receiveRoot is null ? null : new PairingSession();
                if (pairing is null)
                {
                    identity = ProbeIdentity.Create(address);
                    app = ProbeHost.Build(address, port, identity.ServerCertificate);
                }
                else
                {
                    var storageRoot = Path.GetFullPath(receiveRoot!);
                    Directory.CreateDirectory(storageRoot);
                    pairing.RequireOperatorApproval = true;
                    var isPublic = NetworkCategoryDetector.IsBoundInterfacePublic(address);
                    IsPublicNetwork = isPublic;
                    identity = ProbeIdentity.CreateOrLoadPersistent(address, _stateDirectory,
                        preferHardwareRoot: true);
                    deviceStore = new DeviceStore(_stateDirectory);
                    pairRequests = new PairRequestStore();
                    control = new ControlChannelHub();
                    control.SetRemoteInputHandler(_remoteInput);
                    control.RemotePresenceChanged += OnRemoteControlPresenceChanged;
                    shareStore = new ShareStore();
                    eventStore = new EventLogStore();
                    // Keep messages beside the durable device table so the inbox survives restarts and can be
                    // read even while the host is stopped.
                    messageStore = new MessageStore(MessageStoreDirectory);
                    hostContext = new HostContext
                    {
                        Identity = identity,
                        DeviceName = _deviceName,
                        Devices = deviceStore,
                        PairRequests = pairRequests,
                        Control = control,
                        Shares = shareStore,
                        Events = eventStore,
                        Messages = messageStore,
                        StorageRoot = storageRoot,
                        Pairing = pairing,
                        OnUploadCompleted = OnFileUploadCompleted,
                        OnUploadProgressChanged = OnFileUploadProgressChanged,
                        OnUploadCancelled = OnFileUploadCancelled
                    };
                    var newApp = ProbeHost.BuildForPersistent(address, port, hostContext);
                    discovery = new LanDiscoveryService(identity.ServerId, _deviceName, port,
                        () => deviceStore?.AutoScanEnabled ?? false,
                        () => deviceStore?.GetDevices().Where(d => !d.IsOnline && !string.IsNullOrEmpty(d.LastKnownIp))
                            .Select(d => d.LastKnownIp!).Distinct().ToArray() ?? [],
                        () => deviceStore?.GetPairedIdentifiers() ?? [],
                        boundAddress: address, allowActiveBroadcast: () => !IsPublicNetwork,
                        isPairedDevice: (instId, ip, name, platform) =>
                            deviceStore?.MatchesDiscoveredDevice(instId, ip, name, platform) ?? false);
                    control.StateChanged += OnControlStateChanged;
                    deviceStore.StateChanged += RaiseDevicesStateChanged;
                    discovery.DiscoveredChanged += RaiseDevicesStateChanged;
                    pairRequests.WindowStateChanged += RaiseDevicesStateChanged;
                    shareStore.Changed += OnReverseShareChanged;
                    shareStore.TransferProgressChanged += OnReverseShareChanged;
                    messageStore.MessageReceived += OnInboundMessageReceived;
                    messageStore.Changed += RaiseMessagesStateChanged;
                    SubscribeScreenMedia(hostContext.ScreenMedia);
                    discovery.Start();
                    app = newApp;
                }

                await app.StartAsync();
                _identity = identity;
                _app = app;
                _shareStore = shareStore;
                _deviceStore = deviceStore;
                _pairRequests = pairRequests;
                _control = control;
                _discovery = discovery;
                _eventStore = eventStore;
                _messageStore = messageStore;
                _hostContext = hostContext;
                Pairing = pairing;
                _boundAddress = address;
                _boundPort = port;
                EndpointText = $"https://{address}:{port}";
                CaDerBase64 = identity.CaDerBase64;
                ServerPublicKeyPin = identity.ServerPublicKeyPin;
                ServerKeyTier = identity.KeyStorageTier;
                StatusMessage = pairing is null ? $"Kestrel 诊断宿主监听中：{EndpointText}" :
                    HasAuthorizedPairedDevice
                        ? $"文件接收会话：{EndpointText}（已恢复已配对设备）"
                        : $"文件接收会话：{EndpointText}（等待配对）";
                StateWarning = DescribeStateWarning(identity, deviceStore, IsPublicNetwork);
                if (StateWarning.Length > 0)
                {
                    StatusMessage = $"{StatusMessage} {StateWarning}";
                }

                RaiseDevicesStateChanged();
                return true;
            }
            catch (Exception ex)
            {
                if (pairRequests is not null)
                {
                    pairRequests.WindowStateChanged -= RaiseDevicesStateChanged;
                }

                if (shareStore is not null)
                {
                    shareStore.Changed -= OnReverseShareChanged;
                    shareStore.TransferProgressChanged -= OnReverseShareChanged;
                }

                if (messageStore is not null)
                {
                    messageStore.MessageReceived -= OnInboundMessageReceived;
                    messageStore.Changed -= RaiseMessagesStateChanged;
                }

                if (hostContext is not null)
                {
                    UnsubscribeScreenMedia(hostContext.ScreenMedia);
                }

                discovery?.Dispose();
                shareStore?.Dispose();
                deviceStore?.Dispose();
                control?.CloseAll();
                if (app is not null)
                {
                    await app.DisposeAsync();
                }

                identity?.Dispose();
                ClassifyStartFailure(address, port, ex);
                StatusMessage = $"{LastStartErrorTitle}：{LastStartErrorDetail}";
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopHostAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            LastStartErrorTitle = string.Empty;
            LastStartErrorDetail = string.Empty;
            StatusMessage = "Kestrel 诊断宿主已停止并释放证书身份。";
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the currently active phone mirroring session, if any, and notifies the phone with the
    /// supplied terminal reason.
    /// </summary>
    /// <param name="reason">Stop reason delivered to the phone and surfaced through <see cref="ScreenSessionStopped"/>.</param>
    public async Task StopScreenShareAsync(string reason)
    {
        HostContext? context;
        await _gate.WaitAsync();
        try
        {
            context = _hostContext;
        }
        finally
        {
            _gate.Release();
        }

        if (context is not null)
        {
            await context.ScreenMedia.StopActiveSessionAsync(reason);
        }
    }

    public async Task<ShareStatus> PublishShareAsync(string selectedFilePath,
        CancellationToken cancellationToken = default,
        int? queueIndex = null, int? queueTotal = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_app is null || !HasAuthorizedPairedDevice || _shareStore is null)
            {
                throw new InvalidOperationException("已配对的文件接收宿主未运行，无法发布文件分享。");
            }

            return await _shareStore.PublishAsync(selectedFilePath, cancellationToken, queueIndex, queueTotal);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 发布一个或多个文件/文件夹：仅包含单一普通文件时直通原 <see cref="PublishShareAsync"/>（零额外拷贝），
    /// 多文件或文件夹则自动流式打包为无压缩 ZIP 临时文件后再交由 <see cref="ShareStore"/> 托管发布。
    /// </summary>
    public async Task<ShareStatus> PublishPathsAsync(
        IReadOnlyList<string> paths,
        IProgress<SharePackageProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int? queueIndex = null, int? queueTotal = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            throw new ShareException(400, "empty_package", "未选择任何文件或文件夹。");
        }

        // 若仅为单个普通文件，直接走零拷贝单文件分享路径。
        if (SharePackageBuilder.IsSingleRegularFile(paths, out var singleFilePath))
        {
            return await PublishShareAsync(singleFilePath, cancellationToken, queueIndex, queueTotal);
        }

        ShareStore expectedStore;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_app is null || !HasAuthorizedPairedDevice || _shareStore is null)
            {
                throw new InvalidOperationException("已配对的文件接收宿主未运行，无法发布文件分享。");
            }

            expectedStore = _shareStore;
        }
        finally
        {
            _gate.Release();
        }

        // 打包耗时操作在宿主生命周期锁 _gate 之外执行，避免阻塞宿主停止与取消。
        var progressAdapter = progress is null ? null : new ForwardingSharePackageProgress(progress);
        var package = await SharePackageBuilder.BuildZipAsync(paths, progressAdapter, cancellationToken);
        var handedOffToStore = false;
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_app is null || !HasAuthorizedPairedDevice || _shareStore is null ||
                    !ReferenceEquals(_shareStore, expectedStore))
                {
                    throw new InvalidOperationException("宿主会话已变更或停止，无法发布打包后的文件分享。");
                }

                handedOffToStore = true;
                return await _shareStore.PublishOwnedTempFileAsync(package.ZipFilePath, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            if (!handedOffToStore)
            {
                SharePackageBuilder.TryDeleteTempFile(package.ZipFilePath);
            }
        }
    }

    private sealed class ForwardingSharePackageProgress(IProgress<SharePackageProgress> inner)
        : IProgress<(long ProcessedBytes, long TotalBytes, string CurrentFile)>
    {
        public void Report((long ProcessedBytes, long TotalBytes, string CurrentFile) value) =>
            inner.Report(new SharePackageProgress(value.ProcessedBytes, value.TotalBytes, value.CurrentFile));
    }

    public async Task<ShareStatus> CancelShareAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _shareStore is null
                ? ShareStatus.None
                : await _shareStore.CancelAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ShareStatus GetShareStatus() => _shareStore?.GetStatus() ?? ShareStatus.None;

    public IReadOnlyList<DiscoveredLanDevice> GetDiscoveredDevices() =>
        _discovery?.GetDiscoveredDevices() ?? [];

    public IReadOnlyList<PairedDeviceInfo> GetPairedDevices() =>
        ReadDeviceStore<IReadOnlyList<PairedDeviceInfo>>(store => store.GetDevices(), []);

    public DeviceBatteryStatus? GetDeviceBatteryStatus(string deviceId) =>
        _control?.GetBatteryStatus(deviceId);

    public IReadOnlyList<PendingPairRequestInfo> GetPendingPairRequests() =>
        _pairRequests?.GetPending() ?? [];

    /// <summary>
    /// 开启免扫码配对安全时间窗；若宿主未运行或配对请求存储尚未初始化则返回 <see langword="false"/>。
    /// </summary>
    public bool OpenSasPairingWindow()
    {
        var pairRequests = _pairRequests;
        if (pairRequests is null || !IsRunning)
        {
            return false;
        }

        pairRequests.OpenPairingWindow();
        RaiseDevicesStateChanged();
        return true;
    }

    /// <summary>
    /// 立即关闭免扫码配对安全时间窗并通知界面刷新。
    /// </summary>
    public void CloseSasPairingWindow()
    {
        _pairRequests?.ClosePairingWindow();
        RaiseDevicesStateChanged();
    }

    /// <summary>
    /// 获取当前免扫码配对安全时间窗的状态快照。
    /// </summary>
    public PairWindowStatus GetSasPairingWindowStatus() =>
        _pairRequests?.GetWindowStatus() ?? default;

    private const string MessagesDirectoryName = "messages";

    private string MessageStoreDirectory => Path.Combine(_stateDirectory, MessagesDirectoryName);

    /// <summary>
    /// Returns retained text/link messages newest first, expanding the message store beside the durable state
    /// directory on demand when the persistent host is not running.
    /// </summary>
    /// <param name="direction">Optional direction filter (<see cref="MessageStore.DirectionPhoneToPc"/> or
    /// <see cref="MessageStore.DirectionPcToPhone"/>).</param>
    /// <param name="limit">Maximum number of records to return.</param>
    /// <returns>A snapshot of the matching messages, or an empty list when state cannot be read.</returns>
    public IReadOnlyList<StoredMessageRecord> GetStoredMessages(string? direction = null, int limit = 100)
    {
        if (_messageStore is not null)
        {
            return _messageStore.GetMessages(direction, limit);
        }

        try
        {
            var store = new MessageStore(MessageStoreDirectory);
            return store.GetMessages(direction, limit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Removes a single retained message by identifier, whether or not the host is running.
    /// </summary>
    /// <param name="messageId">Identifier of the message to remove.</param>
    /// <returns><see langword="true"/> when a message was removed; otherwise <see langword="false"/>.</returns>
    public bool RemoveStoredMessage(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return false;
        }

        if (_messageStore is not null)
        {
            return _messageStore.RemoveMessage(messageId);
        }

        try
        {
            var store = new MessageStore(MessageStoreDirectory);
            return store.RemoveMessage(messageId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes every retained message, or only those in the given direction.
    /// </summary>
    /// <param name="direction">Optional direction filter; all messages are cleared when omitted.</param>
    public void ClearStoredMessages(string? direction = null)
    {
        if (_messageStore is not null)
        {
            _messageStore.ClearMessages(direction);
            return;
        }

        try
        {
            var store = new MessageStore(MessageStoreDirectory);
            store.ClearMessages(direction);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    /// <summary>
    /// Sends a text or link message from this PC to a paired phone. The message is always recorded; when the
    /// phone holds a live control channel it is also delivered immediately.
    /// </summary>
    /// <param name="targetDeviceId">Destination device; when empty the best online/default device is chosen.</param>
    /// <param name="content">The message body.</param>
    /// <param name="title">An optional title; a default is chosen when omitted.</param>
    /// <param name="cancellationToken">Cancels the realtime push.</param>
    /// <returns>The stored record and whether the realtime push succeeded.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the host is not running or no device is paired.</exception>
    public async Task<(StoredMessageRecord Record, bool SentRealtime)> SendTextToPairedDeviceAsync(
        string? targetDeviceId, string content, string? title = null, CancellationToken cancellationToken = default)
    {
        HostContext? context;
        MessageStore? store;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            context = _hostContext;
            store = _messageStore;
        }
        finally
        {
            _gate.Release();
        }

        if (context is null || store is null || !HasAuthorizedPairedDevice)
        {
            throw new InvalidOperationException("请先启动连接会话并完成至少一台鸿蒙手机配对。");
        }

        var deviceId = ResolveTargetDeviceId(targetDeviceId, context);
        if (deviceId is null)
        {
            throw new InvalidOperationException("请先启动连接会话并完成至少一台鸿蒙手机配对。");
        }

        var result = await ProbeHost.SendMessageToDeviceAsync(context, store, deviceId, content, title,
            cancellationToken);
        return (result.Record, result.SentRealtime);
    }

    private string? ResolveTargetDeviceId(string? requestedDeviceId, HostContext context)
    {
        var devices = context.Devices.GetDevices();
        if (devices.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(requestedDeviceId))
        {
            return devices.Any(device => string.Equals(device.DeviceId, requestedDeviceId, StringComparison.Ordinal))
                ? requestedDeviceId
                : null;
        }

        var onlineDefault = devices.FirstOrDefault(device => device.IsOnline && device.IsDefault);
        if (onlineDefault is not null)
        {
            return onlineDefault.DeviceId;
        }

        var onlineAny = devices.FirstOrDefault(device => device.IsOnline);
        if (onlineAny is not null)
        {
            return onlineAny.DeviceId;
        }

        var defaultDevice = devices.FirstOrDefault(device => device.IsDefault);
        return defaultDevice?.DeviceId ?? devices[0].DeviceId;
    }

    private void OnInboundMessageReceived(StoredMessageRecord record)
    {
        try
        {
            InboundMessageReceived?.Invoke(record);
        }
        catch (Exception)
        {
            // UI observers must not break message acceptance.
        }
    }

    private void OnFileUploadCompleted(UploadCompletedNotification notice)
    {
        try
        {
            FileUploadCompleted?.Invoke(notice);
        }
        catch (Exception)
        {
            // UI 观察者异常不得影响文件上传完成回调。
        }
    }

    private void OnFileUploadProgressChanged(UploadProgressNotification notice)
    {
        try
        {
            FileUploadProgressChanged?.Invoke(notice);
        }
        catch (Exception)
        {
            // UI 观察者异常不得影响分块上传吞吐。
        }
    }

    private void OnFileUploadCancelled(UploadCancelledNotification notice)
    {
        try
        {
            FileUploadCancelled?.Invoke(notice);
        }
        catch (Exception)
        {
            // UI 观察者异常不得影响上传取消回调。
        }
    }

    private void OnReverseShareChanged(ShareStatus status)
    {
        try
        {
            ReverseShareStateChanged?.Invoke(status);
        }
        catch (Exception)
        {
            // UI 观察者异常不得影响反向分享传输。
        }
    }

    private void ClassifyStartFailure(IPAddress address, int port, Exception ex)
    {
        var (title, detail) = NetworkInterfaceClassifier.ClassifyHostStartFailure(address, port, ex);
        LastStartErrorTitle = title;
        LastStartErrorDetail = detail;
    }

    private void SubscribeScreenMedia(ScreenMediaHub hub)
    {
        hub.SessionStarted += OnScreenSessionStarted;
        hub.BinaryFrameReceived += OnScreenFrameReceived;
        hub.PrivacyMaskChanged += OnScreenPrivacyChanged;
        hub.SessionStopped += OnScreenSessionStopped;
    }

    private void UnsubscribeScreenMedia(ScreenMediaHub hub)
    {
        hub.SessionStarted -= OnScreenSessionStarted;
        hub.BinaryFrameReceived -= OnScreenFrameReceived;
        hub.PrivacyMaskChanged -= OnScreenPrivacyChanged;
        hub.SessionStopped -= OnScreenSessionStopped;
    }

    private void OnScreenSessionStarted(ScreenSessionMetadata metadata)
    {
        try
        {
            ScreenSessionStarted?.Invoke(metadata);
        }
        catch (Exception)
        {
            // UI observers must not break media-plane bookkeeping.
        }
    }

    private void OnScreenFrameReceived(ScreenInboundPacket packet)
    {
        if (ScreenFrameReceived is { } handler)
        {
            handler(packet);
            return;
        }

        // No rendering surface attached: give the pooled buffer straight back and close the ACK loop
        // so the phone keeps receiving feedback even while the window is closed.
        uint seq = packet.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(4, 4)) : 0;
        ArrayPool<byte>.Shared.Return(packet.Buffer);
        _ = packet.SendAckAsync(seq, packet.RecvUnixUs, 0, 0, true);
    }

    private void OnScreenPrivacyChanged(string deviceId, bool masked)
    {
        try
        {
            ScreenPrivacyChanged?.Invoke(deviceId, masked);
        }
        catch (Exception)
        {
            // UI observers must not break media-plane bookkeeping.
        }
    }

    private void OnScreenSessionStopped(string deviceId, string reason)
    {
        try
        {
            ScreenSessionStopped?.Invoke(deviceId, reason);
        }
        catch (Exception)
        {
            // UI observers must not break media-plane bookkeeping.
        }
    }

    private void RaiseMessagesStateChanged()
    {
        try
        {
            MessagesStateChanged?.Invoke();
        }
        catch (Exception)
        {
            // UI observers must not break message bookkeeping.
        }
    }

    public PairingSession.PendingQrApprovalInfo? GetPendingQrApproval() => Pairing?.GetPendingApproval();

    public async Task<bool> ApproveQrPairingAsync(string redemptionId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Pairing is null || _deviceStore is null)
            {
                return false;
            }

            var pending = Pairing.BeginApprovePending(redemptionId);
            if (pending is not { } info)
            {
                return false;
            }

            var committed = false;
            try
            {
                var recorded = false;
                try
                {
                    recorded = _deviceStore.RecordDevice(info.DeviceId, info.Credential, info.ClientName, "harmonyos",
                        info.RemoteIp, info.ClientInstanceId, info.ClientPublicKey, Pairing.GetRedemptionKeyTier(redemptionId));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    StatusMessage = $"保存设备信任记录失败（{ex.Message}），请检查磁盘空间或文件占用后重试。";
                    RaiseDevicesStateChanged();
                    return false;
                }

                if (!recorded || !Pairing.CompleteApprovePending(redemptionId))
                {
                    return false;
                }

                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    Pairing.CancelApprovePending(redemptionId);
                }
            }

            Pairing.ResetPairedForMultiDevice();
            LastApprovedQrDeviceNotice = $"已确认新增扫码设备：{info.ClientName}（{info.RemoteIp}）";
            StatusMessage = $"文件接收会话：{EndpointText}（{LastApprovedQrDeviceNotice}）";
            _control?.NotifyDevicesChanged();
            RaiseDevicesStateChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool RejectQrPairing(string redemptionId)
    {
        if (Pairing?.RejectPending(redemptionId) == true)
        {
            RaiseDevicesStateChanged();
            return true;
        }

        return false;
    }

    public async Task<bool> ApprovePairRequestAsync(string requestId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_pairRequests is null || !_pairRequests.Approve(requestId))
            {
                return false;
            }

            RaiseDevicesStateChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RejectPairRequestAsync(string requestId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_pairRequests is null || !_pairRequests.Reject(requestId))
            {
                return false;
            }

            RaiseDevicesStateChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> SetDefaultDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_deviceStore is not null)
            {
                if (!_deviceStore.SetDefault(deviceId))
                {
                    return false;
                }
            }
            else
            {
                using var store = new DeviceStore(_stateDirectory);
                if (!store.SetDefault(deviceId))
                {
                    return false;
                }
            }

            RaiseDevicesStateChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RevokePairedDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_deviceStore is not null)
            {
                if (!_deviceStore.Revoke(deviceId))
                {
                    return false;
                }

                if (_control is not null)
                {
                    _remoteInput.EmergencyStop();
                    await _control.RevokeAsync(deviceId, cancellationToken);
                }

                // Revoking a device also tears down its live mirroring session so no frame keeps flowing.
                if (_hostContext is not null)
                {
                    await _hostContext.ScreenMedia.StopActiveSessionAsync("revoked", deviceId);
                }
            }
            else
            {
                using var store = new DeviceStore(_stateDirectory);
                if (!store.Revoke(deviceId))
                {
                    return false;
                }
            }

            RaiseDevicesStateChanged();
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DisconnectPairedDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var control = _control;
        if (control is null || string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        _remoteInput.EmergencyStop();
        var disconnected = await control.DisconnectAsync(deviceId, cancellationToken);
        if (disconnected)
        {
            RaiseDevicesStateChanged();
        }

        return disconnected;
    }

    public async Task<bool> ConnectPairedDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var app = _app;
        var control = _control;
        var discovery = _discovery;
        var identity = _identity;
        if (string.IsNullOrWhiteSpace(deviceId) || app is null || control is null || discovery is null ||
            identity is null)
        {
            return false;
        }

        if (control.IsOnline(deviceId))
        {
            return true;
        }

        var matched = GetPairedDevices().FirstOrDefault(device =>
            string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
        var targetIp = matched?.LastKnownIp;
        var serverId = identity.ServerId;

        await discovery.SendConnectWakeAsync(serverId, targetIp, cancellationToken);
        for (var attempt = 0; attempt < 14; attempt++)
        {
            await Task.Delay(250, cancellationToken);
            if (_app is null || !ReferenceEquals(_app, app) || !ReferenceEquals(_control, control))
            {
                return false;
            }

            if (control.IsOnline(deviceId))
            {
                RaiseDevicesStateChanged();
                return true;
            }

            if (attempt == 4)
            {
                await discovery.SendConnectWakeAsync(serverId, targetIp, cancellationToken);
            }
        }

        if (_app is null || !ReferenceEquals(_app, app) || !ReferenceEquals(_control, control))
        {
            return false;
        }

        return control.IsOnline(deviceId);
    }

    public async Task UpdateConnectionPreferencesAsync(bool autoScanEnabled, string autoConnectMode,
        CancellationToken cancellationToken = default)
    {
        ControlChannelHub? controlToNotify = null;
        var normalizedMode = DeviceStore.NormalizeMode(autoConnectMode);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_deviceStore is not null)
            {
                _deviceStore.UpdatePreferences(autoScanEnabled, autoConnectMode);
                controlToNotify = _control;
            }
            else
            {
                using var store = new DeviceStore(_stateDirectory);
                store.UpdatePreferences(autoScanEnabled, autoConnectMode);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (controlToNotify is not null)
        {
            await controlToNotify.BroadcastAsync(new
            {
                type = "preferences",
                autoScanEnabled,
                autoConnectMode = normalizedMode
            }, cancellationToken);
        }

        RaiseDevicesStateChanged();
    }

    public async Task UpdateAutoCopyInboundTextAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_deviceStore is not null)
            {
                _deviceStore.UpdateAutoCopyInboundText(enabled);
            }
            else
            {
                using var store = new DeviceStore(_stateDirectory);
                store.UpdateAutoCopyInboundText(enabled);
            }
        }
        finally
        {
            _gate.Release();
        }

        RaiseDevicesStateChanged();
    }

    public async Task UpdateAppThemeModeAsync(string themeMode, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_deviceStore is not null)
            {
                _deviceStore.UpdateAppThemeMode(themeMode);
            }
            else
            {
                using var store = new DeviceStore(_stateDirectory);
                store.UpdateAppThemeMode(themeMode);
            }
        }
        finally
        {
            _gate.Release();
        }

        RaiseDevicesStateChanged();
    }

    public async Task ScanNowAsync(CancellationToken cancellationToken = default)
    {
        var discovery = _discovery;
        if (discovery is not null)
        {
            await discovery.ScanNowAsync(cancellationToken);
            if (ReferenceEquals(_discovery, discovery))
            {
                RaiseDevicesStateChanged();
            }
        }
    }

    public async Task<string> VerifyHealthAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is null || _identity is null || _boundAddress is null)
            {
                return "诊断宿主未启动。";
            }

            var authorityCert = _identity.Authority;
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    {
                        if (cert is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                        {
                            return false;
                        }

                        using var peer = new X509Certificate2(cert);
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(authorityCert);
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        return chain.Build(peer);
                    }
                }
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            var body = await client.GetStringAsync($"https://{_boundAddress}:{_boundPort}/v1/health");
            return $"自检通过 HTTP 200：{body}";
        }
        catch (Exception ex)
        {
            return $"自检失败：{ex.Message}";
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string DescribeStateWarning(ProbeIdentity identity, DeviceStore? deviceStore, bool isPublicNetwork)
    {
        var parts = new List<string>();
        if (identity.ReplacedIdentityFiles.Count > 0)
        {
            parts.Add("电脑身份文件无法读取，已重新生成，原文件已另存保留");
        }

        if (deviceStore is { StateWasUnreadable: true })
        {
            parts.Add("已配对设备表无法读取，已从空表开始，原文件会另存保留");
        }

        if (isPublicNetwork)
        {
            parts.Add("当前网络在\"Windows\"中被识别为「公用网络」：已自动抑制周期局域网广播，建议仅在受信任的「专用网络」中开放防火墙与配对");
        }

        return parts.Count == 0
            ? string.Empty
            : $"注意：{string.Join("；", parts)}。之前配对的手机需要重新配对。";
    }

    private void OnRemoteInputEnabledChanged(bool enabled)
    {
        if (enabled && DisableRemoteInputIfNoOnlinePhone())
        {
            return;
        }

        UpdateRemoteIdleGuard();
        var control = _control;
        if (control is not null)
        {
            _ = BroadcastRemoteControlStateSafeAsync(control, enabled);
        }

        try
        {
            RemoteInputEnabledChanged?.Invoke(enabled);
        }
        catch (Exception)
        {
            // UI 观察者异常不得影响远控授权开关状态同步。
        }
    }

    private void OnControlStateChanged()
    {
        DisableRemoteInputIfNoOnlinePhone();
        RaiseDevicesStateChanged();
    }

    private bool DisableRemoteInputIfNoOnlinePhone()
    {
        if (!_remoteInput.IsEnabled || (_control?.Count ?? 0) > 0)
        {
            return false;
        }

        _remoteInput.SetEnabled(false);
        try
        {
            RemoteControlAutoDisabled?.Invoke("当前没有任何在线手机，已自动关闭无线遥控授权。");
        }
        catch (Exception)
        {
        }

        return true;
    }

    private void OnRemoteControlPresenceChanged()
    {
        UpdateRemoteIdleGuard();
        RaiseRemoteControlPresenceChanged();
    }

    private void UpdateRemoteIdleGuard()
    {
        _remoteIdleGuard.Update(_remoteInput.IsEnabled, _control?.HasActiveRemoteControlPresence == true);
    }

    private void RaiseRemoteControlPresenceChanged()
    {
        try
        {
            RemoteControlPresenceChanged?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    private void OnRemoteControlIdleTimeout()
    {
        if (!_remoteInput.IsEnabled || _control?.HasActiveRemoteControlPresence == true)
        {
            UpdateRemoteIdleGuard();
            return;
        }

        _remoteInput.SetEnabled(false);
        try
        {
            RemoteControlAutoDisabled?.Invoke("超过 3 分钟未检测到手机前台停留在操控界面。");
        }
        catch (Exception)
        {
        }
    }

    private static async Task BroadcastRemoteControlStateSafeAsync(ControlChannelHub control, bool enabled)
    {
        try
        {
            await control.BroadcastRemoteControlStateAsync(
                enabled,
                enabled ? null : RemoteInputProtocol.ReasonDisabled).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 广播失败（如对端恰好断开）不抛出未观察异常。
        }
    }

    private void RaiseDevicesStateChanged()
    {
        try
        {
            DevicesStateChanged?.Invoke();
        }
        catch (Exception)
        {
            // UI observers must not break host bookkeeping.
        }
    }

    private T ReadDeviceStore<T>(Func<DeviceStore, T> read, T fallback)
    {
        if (_deviceStore is not null)
        {
            return read(_deviceStore);
        }

        try
        {
            using var store = new DeviceStore(_stateDirectory);
            return read(store);
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private async Task StopCoreAsync()
    {
        var app = _app;
        var identity = _identity;
        var shareStore = _shareStore;
        var deviceStore = _deviceStore;
        var pairRequests = _pairRequests;
        var control = _control;
        var discovery = _discovery;
        var messageStore = _messageStore;
        var hostContext = _hostContext;
        _app = null;
        _shareStore = null;
        _deviceStore = null;
        _pairRequests = null;
        _control = null;
        _discovery = null;
        _eventStore = null;
        _messageStore = null;
        _hostContext = null;
        Pairing?.CloseInvitation();
        Pairing = null;
        _identity = null;
        _boundAddress = null;
        _boundPort = 0;
        EndpointText = "未启动";
        StateWarning = string.Empty;
        IsPublicNetwork = false;
        LastApprovedQrDeviceNotice = string.Empty;
        CaDerBase64 = string.Empty;
        ServerPublicKeyPin = string.Empty;
        ServerKeyTier = string.Empty;

        if (control is not null)
        {
            control.RemotePresenceChanged -= OnRemoteControlPresenceChanged;
            control.SetRemoteInputHandler(null);
            control.StateChanged -= OnControlStateChanged;
        }

        _remoteInput.EmergencyStop();
        UpdateRemoteIdleGuard();

        if (deviceStore is not null)
        {
            deviceStore.StateChanged -= RaiseDevicesStateChanged;
        }

        if (pairRequests is not null)
        {
            pairRequests.WindowStateChanged -= RaiseDevicesStateChanged;
        }

        if (discovery is not null)
        {
            discovery.DiscoveredChanged -= RaiseDevicesStateChanged;
        }

        if (shareStore is not null)
        {
            shareStore.Changed -= OnReverseShareChanged;
            shareStore.TransferProgressChanged -= OnReverseShareChanged;
        }

        if (messageStore is not null)
        {
            messageStore.MessageReceived -= OnInboundMessageReceived;
            messageStore.Changed -= RaiseMessagesStateChanged;
        }

        if (hostContext is not null)
        {
            // Stop any active mirroring session BEFORE stopping Kestrel and BEFORE unsubscribing,
            // so ScreenSessionStopped("host_stopped") is guaranteed to clear the last rendered frame.
            await hostContext.ScreenMedia.StopActiveSessionAsync("host_stopped");
        }

        discovery?.Dispose();
        shareStore?.Dispose();
        deviceStore?.Dispose();
        control?.CloseAll();

        if (app is not null)
        {
            try
            {
                await app.StopAsync();
            }
            finally
            {
                await app.DisposeAsync();
            }
        }

        if (hostContext is not null)
        {
            // Unsubscribe only after Kestrel has fully stopped so no mid-shutdown reconnect can slip through.
            UnsubscribeScreenMedia(hostContext.ScreenMedia);
        }

        identity?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _remoteInput.EnabledChanged -= OnRemoteInputEnabledChanged;
        _remoteIdleGuard.StateChanged -= RaiseRemoteControlPresenceChanged;
        _remoteIdleGuard.AutoDisableRequested -= OnRemoteControlIdleTimeout;
        _remoteIdleGuard.Dispose();
        _remoteInput.EmergencyStop();
        await StopHostAsync();
        _gate.Dispose();
    }
}
