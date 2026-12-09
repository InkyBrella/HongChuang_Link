using System.Runtime.CompilerServices;
using HongChuangLink.Host;

namespace HongChuangLink.App.Services;

public sealed record DiscoveredDeviceSnapshot(
    string InstanceId,
    string DeviceName,
    string Platform,
    string IpAddress,
    int HttpsPort,
    DateTimeOffset LastSeenUtc,
    bool IsAlreadyPaired);

public sealed record PairedDeviceSnapshot(
    string DeviceId,
    string DeviceName,
    string Platform,
    string LastKnownIp,
    bool IsDefault,
    bool IsOnline,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc);

public sealed record PendingPairRequestSnapshot(
    string RequestId,
    string ClientName,
    string Platform,
    string RemoteIp,
    string VerificationCode,
    DateTimeOffset ExpiresAtUtc);

public sealed record ConnectionPreferencesSnapshot(
    bool HasAuthorizedPairedDevice,
    bool AutoScanEnabled,
    string AutoConnectMode);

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
            host.HasAuthorizedPairedDevice,
            host.AutoScanEnabled,
            mode);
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
            .Select(item => new PairedDeviceSnapshot(
                item.DeviceId,
                item.DeviceName,
                item.Platform,
                item.LastKnownIp,
                item.IsDefault,
                item.IsOnline,
                item.PairedAtUtc,
                item.LastSeenUtc))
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
                item.ExpiresAtUtc))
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
