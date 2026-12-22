using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace HongChuangLink.Host;

/// <summary>
/// UDP beacon/probe service on port 45876. Sends periodic broadcasts and unicast probes to known devices,
/// collects remote beacons seen within the last 30 seconds, and never transmits credentials.
/// Failures are non-fatal so they cannot block host startup.
/// </summary>
public sealed class LanDiscoveryService : IDisposable
{
    public const int DiscoveryPort = 45876;
    public const int MaxDiscoveredEntries = 32;
    public const int MaxEntriesPerSourceIp = 4;
    public static TimeSpan DiscoveredWindow { get; } = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BroadcastInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeReplyInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NotifyInterval = TimeSpan.FromMilliseconds(500);
    private const int MaxProbeReplySources = 64;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Func<bool> _autoScanEnabled;
    private readonly Func<IReadOnlyList<string>> _knownIpAddresses;
    private readonly Func<IReadOnlyList<string>> _pairedDeviceIds;
    private readonly Func<string, string, string, string, bool>? _isPairedDevice;
    private readonly IPAddress? _boundAddress;
    private readonly Func<bool>? _allowActiveBroadcast;
    private readonly string _instanceId;
    private readonly string _deviceName;
    private readonly int _httpsPort;
    private readonly ConcurrentDictionary<string, BeaconEntry> _received = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<IPAddress, DateTimeOffset> _lastProbeReplyUtc = new();
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private UdpClient? _listener;
    private UdpClient? _broadcaster;
    private int _notifyScheduled;
    private long _lastNotifyTicks;

    public event Action? DiscoveredChanged;

    public LanDiscoveryService(string instanceId, string deviceName, int httpsPort, Func<bool> autoScanEnabled,
        Func<IReadOnlyList<string>> knownIpAddresses, Func<IReadOnlyList<string>> pairedDeviceIds,
        TimeProvider? clock = null, ILogger? logger = null, IPAddress? boundAddress = null,
        Func<bool>? allowActiveBroadcast = null,
        Func<string, string, string, string, bool>? isPairedDevice = null)
    {
        _instanceId = instanceId;
        _deviceName = deviceName;
        _httpsPort = httpsPort;
        _autoScanEnabled = autoScanEnabled;
        _knownIpAddresses = knownIpAddresses;
        _pairedDeviceIds = pairedDeviceIds;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _boundAddress = boundAddress;
        _allowActiveBroadcast = allowActiveBroadcast;
        _isPairedDevice = isPairedDevice;
    }

    private bool HasBoundAddress =>
        _boundAddress is not null && !IPAddress.Any.Equals(_boundAddress) && !IPAddress.IsLoopback(_boundAddress);

    public bool IsRunning => _listener is not null;

    public void Start()
    {
        lock (_gate)
        {
            if (_loopCts is not null)
            {
                return;
            }

            try
            {
                var listener = new UdpClient(AddressFamily.InterNetwork);
                listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                listener.EnableBroadcast = true;
                _listener = listener;

                var broadcaster = new UdpClient(AddressFamily.InterNetwork);
                broadcaster.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                broadcaster.EnableBroadcast = true;
                if (HasBoundAddress)
                {
                    broadcaster.Client.Bind(new IPEndPoint(_boundAddress!, 0));
                }

                _broadcaster = broadcaster;
            }
            catch (Exception error) when (error is SocketException or IOException)
            {
                _logger.LogWarning(error, "LAN discovery could not bind UDP {Port}; continuing without it.", DiscoveryPort);
                StopLocked();
                return;
            }

            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => LoopAsync(_loopCts.Token));
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        var cts = _loopCts;
        _loopCts = null;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _listener?.Dispose();
        _listener = null;
        _broadcaster?.Dispose();
        _broadcaster = null;
        cts?.Dispose();
        _received.Clear();
        _lastProbeReplyUtc.Clear();
        Interlocked.Exchange(ref _notifyScheduled, 0);
        Interlocked.Exchange(ref _lastNotifyTicks, 0);
    }

    public IReadOnlyList<DiscoveredLanDevice> GetDiscoveredDevices()
    {
        var now = _clock.GetUtcNow();
        var paired = new HashSet<string>(_pairedDeviceIds(), StringComparer.Ordinal);
        var results = new List<DiscoveredLanDevice>();
        foreach (var pair in _received)
        {
            var entry = pair.Value;
            if (now - entry.LastSeenUtc > DiscoveredWindow)
            {
                _received.TryRemove(pair.Key, out _);
                continue;
            }

            var isPaired = paired.Contains(entry.InstanceId) ||
                           (_isPairedDevice?.Invoke(entry.InstanceId, entry.IpAddress, entry.DeviceName, entry.Platform) ?? false);
            results.Add(new DiscoveredLanDevice(entry.InstanceId, entry.DeviceName, entry.Platform, entry.IpAddress,
                entry.HttpsPort, entry.LastSeenUtc, isPaired));
        }

        return results.OrderByDescending(device => device.LastSeenUtc).ToArray();
    }

    /// <summary>
    /// Immediately broadcasts a beacon and sends unicast probes to known device addresses.
    /// </summary>
    public Task ScanNowAsync(CancellationToken cancellationToken = default) =>
        BroadcastAsync(cancellationToken, manualScan: true);

    /// <summary>
    /// Sends connect-wake frames (unicast to the target and broadcast to the LAN) to prompt the device to open
    /// its control channel. Two pulses are sent 120 ms apart to ride out packet loss.
    /// </summary>
    public async Task SendConnectWakeAsync(string serverId, string? targetIp,
        CancellationToken cancellationToken = default)
    {
        var broadcaster = _broadcaster;
        if (broadcaster is null)
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "hcl_connect",
            version = 1,
            instanceId = _instanceId,
            serverId,
            deviceName = _deviceName,
            platform = "windows",
            httpsPort = _httpsPort
        }, JsonOptions);

        IPEndPoint? unicast = null;
        if (!string.IsNullOrWhiteSpace(targetIp) && IPAddress.TryParse(targetIp, out var ip))
        {
            unicast = new IPEndPoint(ip, DiscoveryPort);
        }

        for (var pulse = 0; pulse < 2; pulse++)
        {
            if (pulse > 0)
            {
                await Task.Delay(120, cancellationToken);
            }

            if (unicast is not null)
            {
                try
                {
                    await broadcaster.SendAsync(bytes, unicast, cancellationToken);
                }
                catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
                {
                }
            }

            foreach (var endpoint in GetBroadcastEndpoints())
            {
                try
                {
                    await broadcaster.SendAsync(bytes, endpoint, cancellationToken);
                }
                catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_autoScanEnabled())
                {
                    await BroadcastAsync(cancellationToken, manualScan: false);
                }

                await ReceiveLoopAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                _logger.LogDebug(error, "LAN discovery loop iteration failed; retrying.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task BroadcastAsync(CancellationToken cancellationToken, bool manualScan = false)
    {
        var broadcaster = _broadcaster;
        if (broadcaster is null)
        {
            return;
        }

        var allowBroadcast = manualScan || _allowActiveBroadcast is null || _allowActiveBroadcast();
        if (allowBroadcast)
        {
            var beacon = BuildBeaconBytes();
            foreach (var endpoint in GetBroadcastEndpoints())
            {
                try
                {
                    await broadcaster.SendAsync(beacon, endpoint, cancellationToken);
                }
                catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
                {
                }
            }
        }

        var probe = BuildProbeBytes();
        foreach (var ip in _knownIpAddresses())
        {
            if (!IPAddress.TryParse(ip, out var address))
            {
                continue;
            }

            try
            {
                await broadcaster.SendAsync(probe, new IPEndPoint(address, DiscoveryPort), cancellationToken);
            }
            catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(BroadcastInterval);
        while (!window.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await listener.ReceiveAsync(window.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                return;
            }

            HandleDatagram(result, cancellationToken);
        }
    }

    private void HandleDatagram(UdpReceiveResult result, CancellationToken cancellationToken)
    {
        if (result.Buffer.Length is 0 or > 1024)
        {
            return;
        }

        DiscoveryFrame? frame;
        try
        {
            frame = JsonSerializer.Deserialize<DiscoveryFrame>(result.Buffer, JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (frame is null || frame.Version != 1 || string.IsNullOrWhiteSpace(frame.InstanceId))
        {
            return;
        }

        if (string.Equals(frame.InstanceId, _instanceId, StringComparison.Ordinal))
        {
            return;
        }

        if (HasBoundAddress && !IsSameSubnetOrKnown(result.RemoteEndPoint.Address))
        {
            return;
        }

        if (string.Equals(frame.Type, "hcl_bye", StringComparison.Ordinal))
        {
            // A bye from an unauthenticated peer must not hide real devices; entries expire on their own.
            return;
        }

        if (string.Equals(frame.Type, "hcl_probe", StringComparison.Ordinal))
        {
            ReplyBeaconIfDue(result.RemoteEndPoint, cancellationToken);

            // A probe that also carries the sender's identity describes a HarmonyOS phone client with no
            // HTTPS server of its own, so record it for the UI without requiring a reachable port.
            if (!string.IsNullOrWhiteSpace(frame.DeviceName))
            {
                RecordBeacon(new BeaconEntry
                {
                    InstanceId = frame.InstanceId!,
                    DeviceName = CleanName(frame.DeviceName),
                    Platform = string.Equals(frame.Platform, "windows", StringComparison.OrdinalIgnoreCase)
                        ? "windows"
                        : "harmonyos",
                    IpAddress = result.RemoteEndPoint.Address.ToString(),
                    HttpsPort = frame.HttpsPort is >= 1 and <= 65535 ? frame.HttpsPort : 0,
                    LastSeenUtc = _clock.GetUtcNow()
                });
            }

            return;
        }

        if (!string.Equals(frame.Type, "hcl_beacon", StringComparison.Ordinal))
        {
            return;
        }

        var isWindows = string.Equals(frame.Platform, "windows", StringComparison.OrdinalIgnoreCase);
        if (isWindows ? frame.HttpsPort is < 1 or > 65535 : frame.HttpsPort is < 0 or > 65535)
        {
            return;
        }

        RecordBeacon(new BeaconEntry
        {
            InstanceId = frame.InstanceId!,
            DeviceName = CleanName(frame.DeviceName),
            Platform = isWindows ? "windows" : "harmonyos",
            IpAddress = result.RemoteEndPoint.Address.ToString(),
            HttpsPort = frame.HttpsPort,
            LastSeenUtc = _clock.GetUtcNow()
        });
    }

    private void RecordBeacon(BeaconEntry entry)
    {
        var now = entry.LastSeenUtc;

        if (!_received.ContainsKey(entry.InstanceId))
        {
            var fromSameIp = _received.Values.Count(existing => existing.IpAddress == entry.IpAddress);
            if (fromSameIp >= MaxEntriesPerSourceIp)
            {
                var oldestFromIp = _received.Values
                    .Where(existing => existing.IpAddress == entry.IpAddress)
                    .OrderBy(existing => existing.LastSeenUtc)
                    .FirstOrDefault();
                if (oldestFromIp is not null)
                {
                    _received.TryRemove(oldestFromIp.InstanceId, out _);
                }
            }

            if (_received.Count >= MaxDiscoveredEntries)
            {
                foreach (var stale in _received.Values.Where(existing => now - existing.LastSeenUtc > DiscoveredWindow))
                {
                    _received.TryRemove(stale.InstanceId, out _);
                }

                while (_received.Count >= MaxDiscoveredEntries)
                {
                    var oldest = _received.Values.OrderBy(existing => existing.LastSeenUtc).FirstOrDefault();
                    if (oldest is null || !_received.TryRemove(oldest.InstanceId, out _))
                    {
                        break;
                    }
                }
            }
        }

        _received[entry.InstanceId] = entry;
        NotifyDiscoveredChanged();
    }

    private void ReplyBeaconIfDue(IPEndPoint remote, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var address = remote.Address;

        if (_lastProbeReplyUtc.TryGetValue(address, out var last) && now - last < ProbeReplyInterval)
        {
            return;
        }

        _lastProbeReplyUtc[address] = now;

        if (_lastProbeReplyUtc.Count > MaxProbeReplySources)
        {
            foreach (var pair in _lastProbeReplyUtc)
            {
                if (now - pair.Value >= ProbeReplyInterval)
                {
                    _lastProbeReplyUtc.TryRemove(pair.Key, out _);
                }
            }

            while (_lastProbeReplyUtc.Count > MaxProbeReplySources)
            {
                var oldest = _lastProbeReplyUtc.OrderBy(pair => pair.Value).Select(pair => pair.Key).FirstOrDefault();
                if (oldest is null || !_lastProbeReplyUtc.TryRemove(oldest, out _))
                {
                    break;
                }
            }
        }

        _ = ReplyBeaconAsync(remote, cancellationToken);
    }

    private bool IsSameSubnetOrKnown(IPAddress remote)
    {
        if (_knownIpAddresses().Any(ip => IPAddress.TryParse(ip, out var known) && known.Equals(remote)))
        {
            return true;
        }

        if (_boundAddress is null)
        {
            return false;
        }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            var properties = nic.GetIPProperties();
            var ownsBound = properties.UnicastAddresses.Any(unicast => unicast.Address.Equals(_boundAddress));
            if (!ownsBound)
            {
                continue;
            }

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    unicast.PrefixLength is < 0 or > 32)
                {
                    continue;
                }

                if (InSameSubnet(unicast.Address, remote, unicast.PrefixLength))
                {
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    private static bool InSameSubnet(IPAddress local, IPAddress remote, int prefixLength)
    {
        if (local.AddressFamily != AddressFamily.InterNetwork ||
            remote.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var mask = PrefixToMask(prefixLength);
        if (mask is null)
        {
            return false;
        }

        var localBytes = local.GetAddressBytes();
        var remoteBytes = remote.GetAddressBytes();
        for (var i = 0; i < 4; i++)
        {
            if ((localBytes[i] & mask[i]) != (remoteBytes[i] & mask[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void NotifyDiscoveredChanged()
    {
        var now = _clock.GetUtcNow();
        var nowTicks = now.UtcDateTime.Ticks;
        var lastTicks = Interlocked.Read(ref _lastNotifyTicks);
        var elapsed = nowTicks - lastTicks;
        if (lastTicks == 0 || elapsed >= NotifyInterval.Ticks)
        {
            Interlocked.Exchange(ref _lastNotifyTicks, nowTicks);
            Interlocked.Exchange(ref _notifyScheduled, 0);
            RaiseDiscoveredChanged();
            return;
        }

        if (Interlocked.CompareExchange(ref _notifyScheduled, 1, 0) == 0)
        {
            _ = NotifyTrailingAsync(SafeNotifyToken());
        }
    }

    private CancellationToken SafeNotifyToken()
    {
        try
        {
            return _loopCts?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            return CancellationToken.None;
        }
    }

    private async Task NotifyTrailingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(NotifyInterval, cancellationToken);
        }
        catch (Exception)
        {
            return;
        }

        if (Interlocked.Exchange(ref _notifyScheduled, 0) == 0)
        {
            return;
        }

        if (_loopCts is null)
        {
            return;
        }

        Interlocked.Exchange(ref _lastNotifyTicks, _clock.GetUtcNow().UtcDateTime.Ticks);
        RaiseDiscoveredChanged();
    }

    private void RaiseDiscoveredChanged()
    {
        try
        {
            DiscoveredChanged?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    private async Task ReplyBeaconAsync(IPEndPoint remote, CancellationToken cancellationToken)
    {
        var broadcaster = _broadcaster;
        if (broadcaster is null)
        {
            return;
        }

        try
        {
            await broadcaster.SendAsync(BuildBeaconBytes(), remote, cancellationToken);
        }
        catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
        {
        }
    }

    private byte[] BuildBeaconBytes() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "hcl_beacon",
        version = 1,
        instanceId = _instanceId,
        deviceName = _deviceName,
        platform = "windows",
        httpsPort = _httpsPort
    }, JsonOptions);

    private byte[] BuildProbeBytes() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "hcl_probe",
        version = 1,
        instanceId = _instanceId,
        deviceName = _deviceName,
        platform = "windows",
        httpsPort = _httpsPort
    }, JsonOptions);

    private IEnumerable<IPEndPoint> GetBroadcastEndpoints()
    {
        if (HasBoundAddress)
        {
            var bound = _boundAddress!;
            var matched = false;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                if (!properties.UnicastAddresses.Any(unicast => unicast.Address.Equals(bound)))
                {
                    continue;
                }

                matched = true;
                var emitted = false;
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        unicast.PrefixLength is < 0 or > 32)
                    {
                        continue;
                    }

                    var mask = PrefixToMask(unicast.PrefixLength);
                    if (mask is null)
                    {
                        continue;
                    }

                    var ipBytes = unicast.Address.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(ipBytes[i] | ~mask[i]);
                    }

                    if (broadcast[0] == 255 && broadcast[1] == 255 && broadcast[2] == 255 && broadcast[3] == 255)
                    {
                        continue;
                    }

                    emitted = true;
                    yield return new IPEndPoint(new IPAddress(broadcast), DiscoveryPort);
                }

                if (!emitted)
                {
                    yield return new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
                }
            }

            if (!matched)
            {
                yield return new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
            }

            yield break;
        }

        yield return new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.PrefixLength is < 0 or > 32)
                {
                    continue;
                }

                var mask = PrefixToMask(unicast.PrefixLength);
                if (mask is null)
                {
                    continue;
                }

                var ipBytes = unicast.Address.GetAddressBytes();
                var broadcast = new byte[4];
                for (var i = 0; i < 4; i++)
                {
                    broadcast[i] = (byte)(ipBytes[i] | ~mask[i]);
                }

                if (broadcast[0] == 255 && broadcast[1] == 255 && broadcast[2] == 255 && broadcast[3] == 255)
                {
                    continue;
                }

                yield return new IPEndPoint(new IPAddress(broadcast), DiscoveryPort);
            }
        }
    }

    private static byte[]? PrefixToMask(int prefixLength)
    {
        if (prefixLength is < 0 or > 32)
        {
            return null;
        }

        var mask = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var bits = Math.Clamp(prefixLength - i * 8, 0, 8);
            mask[i] = (byte)(0xFF << (8 - bits));
        }

        return mask;
    }

    private static string CleanName(string? name)
    {
        var trimmed = name?.Trim();
        return !string.IsNullOrEmpty(trimmed) && trimmed.Length <= 80 ? trimmed : "HarmonyOS 手机";
    }

    public void Dispose()
    {
        Stop();
    }

    private sealed class BeaconEntry
    {
        public string InstanceId { get; init; } = string.Empty;
        public string DeviceName { get; init; } = string.Empty;
        public string Platform { get; init; } = "harmonyos";
        public string IpAddress { get; init; } = string.Empty;
        public int HttpsPort { get; init; }
        public DateTimeOffset LastSeenUtc { get; set; }
    }

    private sealed record DiscoveryFrame(string? Type, int Version, string? InstanceId, string? DeviceName,
        string? Platform, int HttpsPort);
}
