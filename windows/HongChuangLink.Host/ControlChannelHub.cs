using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HongChuangLink.Host;

/// <summary>
/// 设备通过控制通道上报的内存态电量快照（不落盘，断线或撤销即清除）。
/// </summary>
public readonly record struct DeviceBatteryStatus(int Percent, bool IsCharging);

/// <summary>
/// Tracks active /v1/control WebSocket sessions keyed by device id and fans out JSON messages to them.
/// All sends on a given socket are serialized so hello, pong, revoke, and offer_changed frames cannot collide.
/// </summary>
public sealed class ControlChannelHub
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions RemoteStateJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DeviceBatteryStatus> _batteryStatuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _remotePresence = new(StringComparer.Ordinal);
    private readonly RemoteInputRateLimiter _remoteInputLimiter = new();
    private IRemoteInputHandler? _remoteInputHandler;

    // Serializes "which session is current" with the callbacks that record presence elsewhere, so a reconnect
    // that overlaps the end of the previous connection cannot leave a connected device marked offline.
    private readonly object _presenceGate = new();

    public event Action? StateChanged;
    public event Action? RemotePresenceChanged;

    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public int Count => _sessions.Count;

    /// <summary>
    /// 当前是否至少有一台在线手机上报正处于前台操控界面。
    /// </summary>
    public bool HasActiveRemoteControlPresence => !_remotePresence.IsEmpty;

    /// <summary>
    /// 当前注入的远端输入执行器；默认 null 表示未启用且禁止任何远端输入注入。
    /// </summary>
    public IRemoteInputHandler? RemoteInputHandler => Volatile.Read(ref _remoteInputHandler);

    /// <summary>
    /// 当前是否已注入且启用远端输入控制。
    /// </summary>
    public bool IsRemoteInputEnabled => Volatile.Read(ref _remoteInputHandler)?.IsEnabled == true;

    public bool IsOnline(string? deviceId) =>
        deviceId is not null && _sessions.ContainsKey(deviceId);

    /// <summary>
    /// 注入或替换远端输入处理器（传入 null 即卸载并禁用远控）。
    /// </summary>
    public void SetRemoteInputHandler(IRemoteInputHandler? handler) =>
        Volatile.Write(ref _remoteInputHandler, handler);

    /// <summary>
    /// 按设备与指令类别校验远端输入速率限制。
    /// </summary>
    public bool TryConsumeRemoteInput(string deviceId, RemoteInputKind kind) =>
        _remoteInputLimiter.TryConsume(deviceId, kind);

    /// <summary>
    /// 清理指定设备的远端输入限速状态。
    /// </summary>
    public void ClearRemoteInputDevice(string deviceId) =>
        _remoteInputLimiter.RemoveDevice(deviceId);

    /// <summary>
    /// 更新在线手机是否处于前台操控界面停留的状态；设备离线时忽略 active=true。
    /// </summary>
    public bool SetRemoteControlPresence(string? deviceId, bool active)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        var changed = false;
        lock (_presenceGate)
        {
            if (active)
            {
                if (!_sessions.ContainsKey(deviceId))
                {
                    return false;
                }

                changed = _remotePresence.TryAdd(deviceId, true);
            }
            else
            {
                changed = _remotePresence.TryRemove(deviceId, out _);
            }
        }

        if (changed)
        {
            NotifyRemotePresenceChanged();
        }

        return changed;
    }

    private void NotifyRemotePresenceChanged()
    {
        try
        {
            RemotePresenceChanged?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// 获取设备当前会话上报的内存态电量；离线或未上报时返回 null。
    /// </summary>
    public DeviceBatteryStatus? GetBatteryStatus(string? deviceId) =>
        deviceId is not null && _batteryStatuses.TryGetValue(deviceId, out var status)
            ? status
            : null;

    /// <summary>
    /// 解析控制帧中可选的 batteryPercent（0..100 整数）与 isCharging（布尔）并更新在线设备内存态电量。
    /// 字段缺失、类型不匹配、越界或与当前状态一致时静默忽略且不触发 StateChanged。
    /// </summary>
    public bool TryUpdateBatteryStatus(string? deviceId, JsonElement? batteryPercent, JsonElement? isCharging)
    {
        if (string.IsNullOrEmpty(deviceId) ||
            batteryPercent is not { ValueKind: JsonValueKind.Number } pctElement ||
            !pctElement.TryGetInt32(out var percent) ||
            percent is < 0 or > 100)
        {
            return false;
        }

        bool? parsedCharging = isCharging switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => null
        };

        var changed = false;
        lock (_presenceGate)
        {
            if (!_sessions.ContainsKey(deviceId))
            {
                return false;
            }

            var hasCurrent = _batteryStatuses.TryGetValue(deviceId, out var current);
            var next = new DeviceBatteryStatus(
                percent,
                parsedCharging ?? (hasCurrent && current.IsCharging));
            if (!hasCurrent || current != next)
            {
                _batteryStatuses[deviceId] = next;
                changed = true;
            }
        }

        if (changed)
        {
            NotifyStateChanged();
        }

        return changed;
    }

    /// <summary>
    /// Makes <paramref name="socket"/> the device's current session and ends any earlier one.
    /// <paramref name="markOnline"/> runs while the registry is locked.
    /// </summary>
    public CancellationToken Register(string deviceId, WebSocket socket, CancellationToken cancellationToken,
        Action? markOnline = null)
    {
        var session = new Session(socket, cancellationToken);
        Session? replaced;
        var presenceCleared = false;
        lock (_presenceGate)
        {
            _sessions.TryRemove(deviceId, out replaced);
            _batteryStatuses.TryRemove(deviceId, out _);
            presenceCleared = _remotePresence.TryRemove(deviceId, out _);
            _sessions[deviceId] = session;
            markOnline?.Invoke();
        }

        if (replaced is not null)
        {
            // Stop the superseded connection's receive loop now instead of waiting for its transport to fail.
            Volatile.Read(ref _remoteInputHandler)?.ReleaseHeldInputs();
            replaced.SignalClose();
            replaced.Dispose();
        }

        if (presenceCleared)
        {
            NotifyRemotePresenceChanged();
        }

        NotifyStateChanged();
        return session.CloseToken;
    }

    /// <summary>
    /// Removes <paramref name="socket"/> if it is still the device's current session.
    /// <paramref name="markOffline"/> runs, while the registry is locked, only when the device is left with
    /// no session: a connection that was superseded must not mark its successor's device offline.
    /// </summary>
    public void Unregister(string deviceId, WebSocket socket, Action? markOffline = null)
    {
        Session? removed = null;
        var shouldReleaseHeldInputs = false;
        var presenceCleared = false;
        lock (_presenceGate)
        {
            if (_sessions.TryGetValue(deviceId, out var session) && ReferenceEquals(session.Socket, socket) &&
                _sessions.TryRemove(deviceId, out _))
            {
                removed = session;
            }

            if (!_sessions.ContainsKey(deviceId))
            {
                _remoteInputLimiter.RemoveDevice(deviceId);
                _batteryStatuses.TryRemove(deviceId, out _);
                presenceCleared = _remotePresence.TryRemove(deviceId, out _);
                shouldReleaseHeldInputs = _sessions.IsEmpty;
                markOffline?.Invoke();
            }
        }

        if (shouldReleaseHeldInputs)
        {
            Volatile.Read(ref _remoteInputHandler)?.ReleaseHeldInputs();
        }

        if (presenceCleared)
        {
            NotifyRemotePresenceChanged();
        }

        if (removed is not null)
        {
            removed.Dispose();
            NotifyStateChanged();
        }
    }

    public async Task BroadcastAsync(object payload, CancellationToken cancellationToken = default)
    {
        var snapshot = _sessions.Values.ToArray();
        if (snapshot.Length == 0)
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await Task.WhenAll(snapshot.Select(session => SendBytesAsync(session, bytes, cancellationToken)));
    }

    public async Task<bool> SendToAsync(string deviceId, object payload, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(deviceId, out var session))
        {
            return false;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return await SendBytesAsync(session, bytes, cancellationToken);
    }

    /// <summary>
    /// Sends a frame on a specific registered session socket, serialized against broadcasts and revocations.
    /// </summary>
    public async Task<bool> SendOnAsync(string deviceId, WebSocket socket, object payload,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(deviceId, out var session) || !ReferenceEquals(session.Socket, socket))
        {
            return false;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return await SendBytesAsync(session, bytes, cancellationToken);
    }

    /// <summary>
    /// 向所有当前在线的已配对设备广播 remote_control_state 授权状态帧。
    /// </summary>
    public async Task BroadcastRemoteControlStateAsync(bool enabled, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = _sessions.Values.ToArray();
        if (snapshot.Length == 0)
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            RemoteControlStateFrame.Create(enabled, reason), RemoteStateJsonOptions);
        await Task.WhenAll(snapshot.Select(session => SendBytesAsync(session, bytes, cancellationToken)));
    }

    /// <summary>
    /// 向指定设备推送 remote_control_state 授权状态帧。
    /// </summary>
    public async Task<bool> SendRemoteControlStateAsync(string deviceId, bool enabled, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(deviceId, out var session))
        {
            return false;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            RemoteControlStateFrame.Create(enabled, reason), RemoteStateJsonOptions);
        return await SendBytesAsync(session, bytes, cancellationToken);
    }

    /// <summary>
    /// 向指定的已注册会话 socket 推送 remote_control_state 授权状态帧。
    /// </summary>
    public async Task<bool> SendRemoteControlStateOnAsync(string deviceId, WebSocket socket, bool enabled,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(deviceId, out var session) || !ReferenceEquals(session.Socket, socket))
        {
            return false;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            RemoteControlStateFrame.Create(enabled, reason), RemoteStateJsonOptions);
        return await SendBytesAsync(session, bytes, cancellationToken);
    }

    /// <summary>
    /// Pushes a revoked frame to the device's live socket and then emits a close frame without awaiting the peer
    /// reply. The device's receive loop finishes when it observes the client close or connection teardown.
    /// </summary>
    public async Task RevokeAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        _remoteInputLimiter.RemoveDevice(deviceId);
        _batteryStatuses.TryRemove(deviceId, out _);
        if (_remotePresence.TryRemove(deviceId, out _))
        {
            NotifyRemotePresenceChanged();
        }
        if (!_sessions.TryGetValue(deviceId, out var session))
        {
            return;
        }

        // 仅在已注入远控处理器时于撤销帧前同步推送禁用态，避免破坏未启用远控的既有帧序契约。
        if (RemoteInputHandler is not null)
        {
            var stateBytes = JsonSerializer.SerializeToUtf8Bytes(
                RemoteControlStateFrame.Create(false, RemoteInputProtocol.ReasonRevoked), RemoteStateJsonOptions);
            await SendBytesAsync(session, stateBytes, CancellationToken.None);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "revoked", deviceId }, JsonOptions);
        if (await SendBytesAsync(session, bytes, CancellationToken.None))
        {
            var lockTaken = false;
            try
            {
                await session.SendLock.WaitAsync(CancellationToken.None);
                lockTaken = true;
                if (session.Socket.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await session.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "revoked",
                        closeCts.Token);
                }
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or
                ObjectDisposedException or InvalidOperationException)
            {
            }
            finally
            {
                if (lockTaken)
                {
                    session.SendLock.Release();
                }
            }
        }

        // Server-initiated close frames are flushed above. The device's own receive loop ends when the client
        // acknowledges the close or the connection tears down. Bound the teardown so an uncooperative peer
        // cannot hold the connection open forever.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
            session.SignalClose();
            session.Dispose();
        });
        if (_sessions.IsEmpty)
        {
            Volatile.Read(ref _remoteInputHandler)?.ReleaseHeldInputs();
        }
        NotifyStateChanged();
    }

    /// <summary>
    /// Sends a manual-disconnect frame and closes the device's live socket without revoking its stored credentials.
    /// </summary>
    public async Task<bool> DisconnectAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        _remoteInputLimiter.RemoveDevice(deviceId);
        _batteryStatuses.TryRemove(deviceId, out _);
        if (_remotePresence.TryRemove(deviceId, out _))
        {
            NotifyRemotePresenceChanged();
        }
        if (!_sessions.TryRemove(deviceId, out var session))
        {
            return false;
        }

        // 断开连接前立即释放可能按住的按键，避免手机拖拽中途断连导致本机左键卡死。
        if (_sessions.IsEmpty)
        {
            Volatile.Read(ref _remoteInputHandler)?.ReleaseHeldInputs();
        }

        // 仅在已注入远控处理器时于断开帧前同步推送禁用态，避免破坏未启用远控的既有帧序契约。
        if (RemoteInputHandler is not null)
        {
            var stateBytes = JsonSerializer.SerializeToUtf8Bytes(
                RemoteControlStateFrame.Create(false, RemoteInputProtocol.ReasonDisconnected), RemoteStateJsonOptions);
            await SendBytesAsync(session, stateBytes, CancellationToken.None);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "disconnect", deviceId }, JsonOptions);
        await SendBytesAsync(session, bytes, CancellationToken.None);

        var lockTaken = false;
        try
        {
            await session.SendLock.WaitAsync(CancellationToken.None);
            lockTaken = true;
            if (session.Socket.State == WebSocketState.Open)
            {
                await session.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "manual disconnect",
                    CancellationToken.None);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or
            ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            if (lockTaken)
            {
                session.SendLock.Release();
            }
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
            session.SignalClose();
            session.Dispose();
        });
        NotifyStateChanged();
        return true;
    }

    public void CloseAll()
    {
        foreach (var pair in _sessions)
        {
            pair.Value.SignalClose();
            pair.Value.Dispose();
        }

        _sessions.Clear();
        _remoteInputLimiter.Clear();
        _batteryStatuses.Clear();
        Volatile.Read(ref _remoteInputHandler)?.ReleaseHeldInputs();
    }

    /// <summary>
    /// Raises the state-changed callback for non-connection device changes (pairing, rename, revoke, prefs).
    /// </summary>
    public void NotifyDevicesChanged() => NotifyStateChanged();

    private async Task<bool> SendBytesAsync(Session session, byte[] payload, CancellationToken cancellationToken)
    {
        var lockTaken = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(SendTimeout);
        try
        {
            await session.SendLock.WaitAsync(timeoutCts.Token);
            lockTaken = true;
            if (session.Socket.State != WebSocketState.Open)
            {
                return false;
            }

            await session.Socket.SendAsync(payload, WebSocketMessageType.Text, true, timeoutCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The 3-second send timeout tripped on a stalled client; close it so the receive loop ends.
            session.SignalClose();
            return false;
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or
            ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (lockTaken)
            {
                session.SendLock.Release();
            }
        }
    }

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception)
        {
            // Observers must not break control-channel bookkeeping.
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly CancellationTokenSource _close = new();
        private int _disposed;

        public Session(WebSocket socket, CancellationToken cancellationToken)
        {
            Socket = socket;
            CancellationToken = cancellationToken;
        }

        public WebSocket Socket { get; }
        public CancellationToken CancellationToken { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public CancellationToken CloseToken => _close.Token;

        public void SignalClose()
        {
            try
            {
                _close.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                Socket.Dispose();
            }
            catch (Exception error) when (error is WebSocketException or ObjectDisposedException)
            {
            }

            _close.Dispose();
        }
    }
}
