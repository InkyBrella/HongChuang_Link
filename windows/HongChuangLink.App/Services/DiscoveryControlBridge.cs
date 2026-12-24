using System.Runtime.CompilerServices;
using HongChuangLink.Host;

namespace HongChuangLink.App.Services;

/// <summary>
/// 局域网 UDP 发现到的候选手机快照模型。
/// </summary>
public sealed record DiscoveredDeviceSnapshot(
    string InstanceId,
    string DeviceName,
    string Platform,
    string IpAddress,
    int HttpsPort,
    DateTimeOffset LastSeenUtc,
    bool IsAlreadyPaired);

/// <summary>
/// 已授权配对手机的桌面端展示快照（含在线状态、默认目标标记与最近活跃时间）。
/// </summary>
public sealed record PairedDeviceSnapshot(
    string DeviceId,
    string DeviceName,
    string Platform,
    string LastKnownIp,
    bool IsDefault,
    bool IsOnline,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc,
    int? BatteryPercent = null,
    bool IsCharging = false);

/// <summary>
/// 待电脑操作员核对 6 位 SAS 验证码并审批的免扫码配对请求快照。
/// </summary>
public sealed record PendingPairRequestSnapshot(
    string RequestId,
    string ClientName,
    string Platform,
    string RemoteIp,
    string VerificationCode,
    DateTimeOffset ExpiresAtUtc,
    bool IsApprovedAwaitingPhone = false);

/// <summary>
/// 设备发现与自动重连偏好快照。
/// </summary>
public sealed record ConnectionPreferencesSnapshot(
    bool HasAuthorizedPairedDevice,
    bool AutoScanEnabled,
    string AutoConnectMode,
    bool AutoCopyInboundText = false,
    string AppThemeMode = DeviceStore.ThemeSystem);

/// <summary>
/// 桥接宿主服务（<see cref="DiagnosticsHostService"/>）与 WinUI 3 设备管理界面的轻量无状态门面，
/// 使用弱引用表维护状态变更事件订阅，避免窗口重建造成事件处理器泄漏。
/// </summary>
public static class DiscoveryControlBridge
{
    private const string DefaultAutoConnectMode = "defaultOnly";

    private static readonly ConditionalWeakTable<DiagnosticsHostService, Subscription> Subscriptions = new();

    public static ConnectionPreferencesSnapshot GetPreferences(DiagnosticsHostService host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var mode = host.AutoConnectMode;
        if (mode is not ("never" or "defaultOnly" or "allPaired"))
        {
            mode = DefaultAutoConnectMode;
        }

        return new ConnectionPreferencesSnapshot(
            host.HasSavedPairedDevice,
            host.AutoScanEnabled,
            mode,
            host.AutoCopyInboundText,
            DeviceStore.NormalizeThemeMode(host.AppThemeMode));
    }

    public static bool TrySubscribeStateChanged(DiagnosticsHostService host, Action callback)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(callback);

        var subscription = Subscriptions.GetOrCreateValue(host);
        subscription.Attach(host, callback);
        return true;
    }

    public static IReadOnlyList<DiscoveredDeviceSnapshot> GetDiscoveredDevices(DiagnosticsHostService host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.GetDiscoveredDevices()
            .Select(item => new DiscoveredDeviceSnapshot(
                item.InstanceId,
                item.DeviceName,
                item.Platform,
                item.IpAddress,
                item.HttpsPort,
                item.LastSeenUtc,
                item.IsAlreadyPaired))
            .ToList();
    }

    public static IReadOnlyList<PairedDeviceSnapshot> GetPairedDevices(DiagnosticsHostService host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.GetPairedDevices()
            .Select(item =>
            {
                var battery = item.IsOnline ? host.GetDeviceBatteryStatus(item.DeviceId) : null;
                return new PairedDeviceSnapshot(
                    item.DeviceId,
                    item.DeviceName,
                    item.Platform,
                    item.LastKnownIp,
                    item.IsDefault,
                    item.IsOnline,
                    item.PairedAtUtc,
                    item.LastSeenUtc,
                    battery?.Percent,
                    battery?.IsCharging ?? false);
            })
            .ToList();
    }

    public static IReadOnlyList<PendingPairRequestSnapshot> GetPendingPairRequests(DiagnosticsHostService host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.GetPendingPairRequests()
            .Select(item => new PendingPairRequestSnapshot(
                item.RequestId,
                item.ClientName,
                item.Platform,
                item.RemoteIp,
                item.VerificationCode,
                item.ExpiresAtUtc,
                item.IsApprovedAwaitingPhone))
            .ToList();
    }

    public static Task<bool> ApprovePairRequestAsync(
        DiagnosticsHostService host,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.ApprovePairRequestAsync(requestId, cancellationToken);
    }

    public static Task<bool> RejectPairRequestAsync(
        DiagnosticsHostService host,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.RejectPairRequestAsync(requestId, cancellationToken);
    }

    public static Task<bool> ConnectPairedDeviceAsync(
        DiagnosticsHostService host,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return host.ConnectPairedDeviceAsync(deviceId, cancellationToken);
    }

    public static Task<bool> DisconnectPairedDeviceAsync(
        DiagnosticsHostService host,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return host.DisconnectPairedDeviceAsync(deviceId, cancellationToken);
    }

    public static Task<bool> SetDefaultDeviceAsync(
        DiagnosticsHostService host,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.SetDefaultDeviceAsync(deviceId, cancellationToken);
    }

    public static Task<bool> RevokePairedDeviceAsync(
        DiagnosticsHostService host,
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.RevokePairedDeviceAsync(deviceId, cancellationToken);
    }

    public static async Task<bool> UpdatePreferencesAsync(
        DiagnosticsHostService host,
        bool autoScanEnabled,
        string autoConnectMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        await host.UpdateConnectionPreferencesAsync(autoScanEnabled, autoConnectMode, cancellationToken);
        return true;
    }

    public static async Task<bool> UpdateAutoCopyInboundTextAsync(
        DiagnosticsHostService host,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        await host.UpdateAutoCopyInboundTextAsync(enabled, cancellationToken);
        return true;
    }

    public static async Task<bool> UpdateAppThemeModeAsync(
        DiagnosticsHostService host,
        string themeMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        await host.UpdateAppThemeModeAsync(themeMode, cancellationToken);
        return true;
    }

    public static async Task<bool> ScanNowAsync(
        DiagnosticsHostService host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        await host.ScanNowAsync(cancellationToken);
        return true;
    }

    private sealed class Subscription
    {
        private DiagnosticsHostService? _host;
        private Action? _callback;

        public void Attach(DiagnosticsHostService host, Action callback)
        {
            Detach();
            _host = host;
            _callback = callback;
            host.DevicesStateChanged += OnChanged;
        }

        private void OnChanged() => _callback?.Invoke();

        private void Detach()
        {
            if (_host is not null)
            {
                _host.DevicesStateChanged -= OnChanged;
            }

            _host = null;
            _callback = null;
        }
    }
}
