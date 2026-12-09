using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.AspNetCore.Builder;

namespace HongChuangLink.App.Services;

public sealed class DiagnosticsHostService : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ProbeIdentity? _identity;
    private WebApplication? _app;
    private ShareStore? _shareStore;
    private DeviceStore? _deviceStore;
    private PairRequestStore? _pairRequests;
    private ControlChannelHub? _control;
    private LanDiscoveryService? _discovery;
    private IPAddress? _boundAddress;
    private int _boundPort;
    private string _deviceName = "Windows 电脑";
    private string _stateDirectory = DefaultStateDirectory();

    public bool IsRunning => _app is not null;
    public string EndpointText { get; private set; } = "未启动";
    public string CaDerBase64 { get; private set; } = string.Empty;
    public string ServerPublicKeyPin { get; private set; } = string.Empty;
    public string StatusMessage { get; private set; } = "M0 诊断宿主未运行。可按需启动以供手机开发诊断页联调。";
    public PairingSession? Pairing { get; private set; }

    public bool IsPublicNetwork { get; private set; }

    public string LastApprovedQrDeviceNotice { get; private set; } = string.Empty;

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

    public bool AutoScanEnabled => ReadDeviceStore(store => store.AutoScanEnabled, true);

    public string AutoConnectMode => ReadDeviceStore(store => store.AutoConnectMode, DeviceStore.ModeDefaultOnly);

    public event Action? DevicesStateChanged;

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

    public static IReadOnlyList<string> GetCandidateIpv4Addresses()
    {
        var list = new List<string> { "127.0.0.1" };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] is 0 or >= 224 || (bytes[0] == 169 && bytes[1] == 254))
                {
                    continue;
                }

                var text = unicast.Address.ToString();
                if (!list.Contains(text, StringComparer.Ordinal))
                {
                    list.Add(text);
                }
            }
        }

        return list;
    }

    public async Task<bool> StartAsync(string ipText, int port, string? receiveRoot = null)
    {
        if (!IPAddress.TryParse(ipText, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or >= 224 ||
            port is < 1 or > 65535)
        {
            StatusMessage = "请选择有效的单播 IPv4 地址和 1–65535 端口。";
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
                    identity = ProbeIdentity.CreateOrLoadPersistent(address, _stateDirectory);
                    deviceStore = new DeviceStore(_stateDirectory);
                    pairRequests = new PairRequestStore();
                    control = new ControlChannelHub();
                    shareStore = new ShareStore();
                    var newApp = ProbeHost.BuildForPersistent(address, port, new HostContext
                    {
                        Identity = identity,
                        DeviceName = _deviceName,
                        Devices = deviceStore,
                        PairRequests = pairRequests,
                        Control = control,
                        Shares = shareStore,
                        StorageRoot = storageRoot,
                        Pairing = pairing
                    });
                    discovery = new LanDiscoveryService(identity.ServerId, _deviceName, port,
                        () => deviceStore?.AutoScanEnabled ?? false,
                        () => deviceStore?.GetDevices().Where(d => !string.IsNullOrEmpty(d.LastKnownIp))
                            .Select(d => d.LastKnownIp!).Distinct().ToArray() ?? [],
                        () => deviceStore?.GetPairedIdentifiers() ?? [],
                        boundAddress: address, allowActiveBroadcast: () => !IsPublicNetwork);
                    control.StateChanged += RaiseDevicesStateChanged;
                    deviceStore.StateChanged += RaiseDevicesStateChanged;
                    discovery.DiscoveredChanged += RaiseDevicesStateChanged;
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
                Pairing = pairing;
                _boundAddress = address;
                _boundPort = port;
                EndpointText = $"https://{address}:{port}";
                CaDerBase64 = identity.CaDerBase64;
                ServerPublicKeyPin = identity.ServerPublicKeyPin;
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
                discovery?.Dispose();
                shareStore?.Dispose();
                deviceStore?.Dispose();
                control?.CloseAll();
                if (app is not null)
                {
                    await app.DisposeAsync();
                }

                identity?.Dispose();
                StatusMessage = $"无法在 {address}:{port} 启动诊断宿主：{ex.Message}";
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
            StatusMessage = "Kestrel 诊断宿主已停止并释放证书身份。";
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ShareStatus> PublishShareAsync(string selectedFilePath,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_app is null || !HasAuthorizedPairedDevice || _shareStore is null)
            {
                throw new InvalidOperationException("已配对的文件接收宿主未运行，无法发布文件分享。");
            }

            return await _shareStore.PublishAsync(selectedFilePath, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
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

    public IReadOnlyList<PendingPairRequestInfo> GetPendingPairRequests() =>
        _pairRequests?.GetPending() ?? [];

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

            var approved = Pairing.ApprovePending(redemptionId);
            if (approved is not { } info)
            {
                return false;
            }

            _deviceStore.RecordDevice(info.DeviceId, info.Credential, info.ClientName, "harmonyos", info.RemoteIp,
                info.ClientInstanceId, info.ClientPublicKey);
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
                    await _control.RevokeAsync(deviceId, cancellationToken);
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
        if (_control is null || string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        var disconnected = await _control.DisconnectAsync(deviceId, cancellationToken);
        if (disconnected)
        {
            RaiseDevicesStateChanged();
        }

        return disconnected;
    }

    public async Task<bool> ConnectPairedDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || _control is null)
        {
            return false;
        }

        if (_control.IsOnline(deviceId))
        {
            return true;
        }

        if (_discovery is null || _identity is null)
        {
            return false;
        }

        var matched = GetPairedDevices().FirstOrDefault(device =>
            string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
        var targetIp = matched?.LastKnownIp;
        var serverId = _identity.ServerId;

        await _discovery.SendConnectWakeAsync(serverId, targetIp, cancellationToken);
        for (var attempt = 0; attempt < 14; attempt++)
        {
            await Task.Delay(250, cancellationToken);
            if (_control.IsOnline(deviceId))
            {
                RaiseDevicesStateChanged();
                return true;
            }

            if (attempt == 4)
            {
                await _discovery.SendConnectWakeAsync(serverId, targetIp, cancellationToken);
            }
        }

        return _control.IsOnline(deviceId);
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

    public async Task ScanNowAsync(CancellationToken cancellationToken = default)
    {
        if (_discovery is not null)
        {
            await _discovery.ScanNowAsync(cancellationToken);
            RaiseDevicesStateChanged();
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
        var control = _control;
        var discovery = _discovery;
        _app = null;
        _shareStore = null;
        _deviceStore = null;
        _pairRequests = null;
        _control = null;
        _discovery = null;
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

        if (control is not null)
        {
            control.StateChanged -= RaiseDevicesStateChanged;
        }

        if (deviceStore is not null)
        {
            deviceStore.StateChanged -= RaiseDevicesStateChanged;
        }

        if (discovery is not null)
        {
            discovery.DiscoveredChanged -= RaiseDevicesStateChanged;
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

        identity?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync();
        _gate.Dispose();
    }
}
