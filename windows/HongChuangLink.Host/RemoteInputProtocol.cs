using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HongChuangLink.Host;

/// <summary>
/// 远端输入指令类别（纯跨平台协议枚举，不包含任何平台特定键码或文本注入）。
/// </summary>
public enum RemoteInputKind
{
    Move,
    Scroll,
    Click,
    Key
}

/// <summary>
/// 允许的鼠标点击按钮白名单。
/// </summary>
public enum RemoteMouseButton
{
    Left,
    Right,
    DoubleLeft,
    LeftDown,
    LeftUp
}

/// <summary>
/// 允许的远端按键动作白名单（严格限定 11 个安全动作，禁止任意键码与宏执行）。
/// </summary>
public enum RemoteKeyAction
{
    PptPrev,
    PptNext,
    PptStart,
    PptExit,
    PptBlack,
    MediaPlayPause,
    MediaPrev,
    MediaNext,
    VolUp,
    VolDown,
    VolMute
}

/// <summary>
/// 经协议层校验后的不可变远端输入指令。
/// </summary>
public sealed record RemoteInputCommand(
    RemoteInputKind Kind,
    int Dx = 0,
    int Dy = 0,
    RemoteMouseButton? Button = null,
    RemoteKeyAction? Action = null);

/// <summary>
/// 电脑端推送给手机端的远控授权状态帧。
/// </summary>
public sealed record RemoteControlStateFrame(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Reason = null)
{
    public static RemoteControlStateFrame Create(bool enabled, string? reason = null) =>
        new(RemoteInputProtocol.MessageTypeRemoteControlState, enabled, reason);
}

/// <summary>
/// 远端输入执行器抽象（由 Windows 桌面端注入器或测试替身实现，默认必须关闭）。
/// </summary>
public interface IRemoteInputHandler
{
    bool IsEnabled { get; }

    bool TryExecute(string deviceId, RemoteInputCommand command, out string? errorReason);

    void ReleaseHeldInputs();

    void EmergencyStop();
}

/// <summary>
/// WSS /v1/control 远端输入协议解析、严格白名单校验与常量定义。
/// 保持纯跨平台、零 Windows 依赖。
/// </summary>
public static class RemoteInputProtocol
{
    public const string MessageTypeRemoteInput = "remote_input";
    public const string MessageTypeRemoteControlState = "remote_control_state";
    public const string MessageTypeRemoteControlPresence = "remote_control_presence";

    public static readonly TimeSpan DefaultRemoteControlIdleTimeout = TimeSpan.FromMinutes(3);

    public const string ReasonEnabled = "enabled";
    public const string ReasonDisabled = "disabled";
    public const string ReasonUipiBlocked = "uipi_blocked";
    public const string ReasonDisconnected = "disconnected";
    public const string ReasonRevoked = "revoked";

    public const int MaxMoveDelta = 320;
    public const int MaxScrollDelta = 600;

    public const int MaxMovePerSecond = 120;
    public const int MaxScrollPerSecond = 60;
    public const int MaxClickOrKeyPerSecond = 20;

    private const string KindMove = "move";
    private const string KindScroll = "scroll";
    private const string KindClick = "click";
    private const string KindKey = "key";

    private const string ButtonLeft = "left";
    private const string ButtonRight = "right";
    private const string ButtonDoubleLeft = "double_left";
    private const string ButtonLeftDown = "left_down";
    private const string ButtonLeftUp = "left_up";

    public static bool TryParseKind(string? raw, out RemoteInputKind kind)
    {
        switch (raw)
        {
            case KindMove:
                kind = RemoteInputKind.Move;
                return true;
            case KindScroll:
                kind = RemoteInputKind.Scroll;
                return true;
            case KindClick:
                kind = RemoteInputKind.Click;
                return true;
            case KindKey:
                kind = RemoteInputKind.Key;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static bool TryParseMouseButton(string? raw, out RemoteMouseButton button)
    {
        switch (raw)
        {
            case ButtonLeft:
                button = RemoteMouseButton.Left;
                return true;
            case ButtonRight:
                button = RemoteMouseButton.Right;
                return true;
            case ButtonDoubleLeft:
                button = RemoteMouseButton.DoubleLeft;
                return true;
            case ButtonLeftDown:
                button = RemoteMouseButton.LeftDown;
                return true;
            case ButtonLeftUp:
                button = RemoteMouseButton.LeftUp;
                return true;
            default:
                button = default;
                return false;
        }
    }

    public static string ToWireName(RemoteMouseButton button) => button switch
    {
        RemoteMouseButton.Left => ButtonLeft,
        RemoteMouseButton.Right => ButtonRight,
        RemoteMouseButton.DoubleLeft => ButtonDoubleLeft,
        RemoteMouseButton.LeftDown => ButtonLeftDown,
        RemoteMouseButton.LeftUp => ButtonLeftUp,
        _ => throw new ArgumentOutOfRangeException(nameof(button), button, "不支持的鼠标按钮枚举值。")
    };

    public static bool TryParseKeyAction(string? raw, out RemoteKeyAction action)
    {
        switch (raw)
        {
            case "ppt_prev":
                action = RemoteKeyAction.PptPrev;
                return true;
            case "ppt_next":
                action = RemoteKeyAction.PptNext;
                return true;
            case "ppt_start":
                action = RemoteKeyAction.PptStart;
                return true;
            case "ppt_exit":
                action = RemoteKeyAction.PptExit;
                return true;
            case "ppt_black":
                action = RemoteKeyAction.PptBlack;
                return true;
            case "media_play_pause":
                action = RemoteKeyAction.MediaPlayPause;
                return true;
            case "media_prev":
                action = RemoteKeyAction.MediaPrev;
                return true;
            case "media_next":
                action = RemoteKeyAction.MediaNext;
                return true;
            case "vol_up":
                action = RemoteKeyAction.VolUp;
                return true;
            case "vol_down":
                action = RemoteKeyAction.VolDown;
                return true;
            case "vol_mute":
                action = RemoteKeyAction.VolMute;
                return true;
            default:
                action = default;
                return false;
        }
    }

    public static string ToWireName(RemoteKeyAction action) => action switch
    {
        RemoteKeyAction.PptPrev => "ppt_prev",
        RemoteKeyAction.PptNext => "ppt_next",
        RemoteKeyAction.PptStart => "ppt_start",
        RemoteKeyAction.PptExit => "ppt_exit",
        RemoteKeyAction.PptBlack => "ppt_black",
        RemoteKeyAction.MediaPlayPause => "media_play_pause",
        RemoteKeyAction.MediaPrev => "media_prev",
        RemoteKeyAction.MediaNext => "media_next",
        RemoteKeyAction.VolUp => "vol_up",
        RemoteKeyAction.VolDown => "vol_down",
        RemoteKeyAction.VolMute => "vol_mute",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "不支持的远端按键动作枚举值。")
    };

    /// <summary>
    /// 解析并严格校验 UTF-8 JSON 格式的 remote_input 帧。
    /// 拒绝任何未知字段、重复字段、非有限数值、越界偏移及非白名单按钮/动作。
    /// 全 0 移动或 0 滚轮返回 true 且 <paramref name="ignored"/> = true。
    /// </summary>
    public static bool ParseAndValidate(ReadOnlySpan<byte> utf8Json, out RemoteInputCommand? command,
        out bool ignored, out string? errorReason)
    {
        command = null;
        ignored = false;
        errorReason = null;

        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4
            });
            if (!reader.Read())
            {
                errorReason = "invalid_json";
                return false;
            }

            using var document = JsonDocument.ParseValue(ref reader);
            if (reader.Read())
            {
                errorReason = "invalid_json";
                return false;
            }

            return ParseAndValidate(document.RootElement, out command, out ignored, out errorReason);
        }
        catch (JsonException)
        {
            errorReason = "invalid_json";
            return false;
        }
    }

    /// <summary>
    /// 严格校验已解析的 JSON 根对象是否为合法的 remote_input 帧。
    /// </summary>
    public static bool ParseAndValidate(JsonElement root, out RemoteInputCommand? command,
        out bool ignored, out string? errorReason)
    {
        command = null;
        ignored = false;
        errorReason = null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            errorReason = "invalid_frame";
            return false;
        }

        string? type = null;
        string? kindRaw = null;
        JsonElement? dxElement = null;
        JsonElement? dyElement = null;
        string? buttonRaw = null;
        string? actionRaw = null;

        var seenMask = 0;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "type":
                    if ((seenMask & 1) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 1;
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        errorReason = "invalid_type";
                        return false;
                    }

                    type = property.Value.GetString();
                    break;
                case "kind":
                    if ((seenMask & 2) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 2;
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        errorReason = "invalid_kind";
                        return false;
                    }

                    kindRaw = property.Value.GetString();
                    break;
                case "dx":
                    if ((seenMask & 4) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 4;
                    dxElement = property.Value;
                    break;
                case "dy":
                    if ((seenMask & 8) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 8;
                    dyElement = property.Value;
                    break;
                case "button":
                    if ((seenMask & 16) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 16;
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        errorReason = "invalid_button";
                        return false;
                    }

                    buttonRaw = property.Value.GetString();
                    break;
                case "action":
                    if ((seenMask & 32) != 0)
                    {
                        errorReason = "duplicate_field";
                        return false;
                    }

                    seenMask |= 32;
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        errorReason = "invalid_action";
                        return false;
                    }

                    actionRaw = property.Value.GetString();
                    break;
                default:
                    // 拒绝任何未在契约内声明的字段（如 vkCode / scanCode / text / cmd / macro）。
                    errorReason = "unexpected_field";
                    return false;
            }
        }

        if (!string.Equals(type, MessageTypeRemoteInput, StringComparison.Ordinal))
        {
            errorReason = "invalid_type";
            return false;
        }

        if (!TryParseKind(kindRaw, out var kind))
        {
            errorReason = "invalid_kind";
            return false;
        }

        switch (kind)
        {
            case RemoteInputKind.Move:
                if (buttonRaw is not null || actionRaw is not null || (seenMask & (16 | 32)) != 0)
                {
                    errorReason = "unexpected_field";
                    return false;
                }

                if (dxElement is not { } dxNode || dyElement is not { } dyNode)
                {
                    errorReason = "missing_field";
                    return false;
                }

                if (!TryReadBoundedDelta(dxNode, MaxMoveDelta, out var dx, out errorReason) ||
                    !TryReadBoundedDelta(dyNode, MaxMoveDelta, out var dy, out errorReason))
                {
                    return false;
                }

                if (dx == 0 && dy == 0)
                {
                    ignored = true;
                    return true;
                }

                command = new RemoteInputCommand(RemoteInputKind.Move, Dx: dx, Dy: dy);
                return true;

            case RemoteInputKind.Scroll:
                if (dxElement is not null || buttonRaw is not null || actionRaw is not null ||
                    (seenMask & (4 | 16 | 32)) != 0)
                {
                    errorReason = "unexpected_field";
                    return false;
                }

                if (dyElement is not { } scrollDyNode)
                {
                    errorReason = "missing_field";
                    return false;
                }

                if (!TryReadBoundedDelta(scrollDyNode, MaxScrollDelta, out var scrollDy, out errorReason))
                {
                    return false;
                }

                if (scrollDy == 0)
                {
                    ignored = true;
                    return true;
                }

                command = new RemoteInputCommand(RemoteInputKind.Scroll, Dy: scrollDy);
                return true;

            case RemoteInputKind.Click:
                if (dxElement is not null || dyElement is not null || actionRaw is not null ||
                    (seenMask & (4 | 8 | 32)) != 0)
                {
                    errorReason = "unexpected_field";
                    return false;
                }

                if (buttonRaw is null)
                {
                    errorReason = "missing_field";
                    return false;
                }

                if (!TryParseMouseButton(buttonRaw, out var button))
                {
                    errorReason = "invalid_button";
                    return false;
                }

                command = new RemoteInputCommand(RemoteInputKind.Click, Button: button);
                return true;

            case RemoteInputKind.Key:
                if (dxElement is not null || dyElement is not null || buttonRaw is not null ||
                    (seenMask & (4 | 8 | 16)) != 0)
                {
                    errorReason = "unexpected_field";
                    return false;
                }

                if (actionRaw is null)
                {
                    errorReason = "missing_field";
                    return false;
                }

                if (!TryParseKeyAction(actionRaw, out var action))
                {
                    errorReason = "invalid_action";
                    return false;
                }

                command = new RemoteInputCommand(RemoteInputKind.Key, Action: action);
                return true;

            default:
                errorReason = "invalid_kind";
                return false;
        }
    }

    private static bool TryReadBoundedDelta(JsonElement element, int maxAbs, out int value, out string? errorReason)
    {
        value = 0;
        errorReason = null;

        if (element.ValueKind != JsonValueKind.Number)
        {
            errorReason = "invalid_number";
            return false;
        }

        if (!element.TryGetDouble(out var raw) || !double.IsFinite(raw))
        {
            errorReason = "invalid_number";
            return false;
        }

        if (raw < -maxAbs || raw > maxAbs)
        {
            errorReason = "out_of_range";
            return false;
        }

        var rounded = (int)Math.Round(raw, MidpointRounding.AwayFromZero);
        if (rounded < -maxAbs || rounded > maxAbs)
        {
            errorReason = "out_of_range";
            return false;
        }

        value = rounded;
        return true;
    }
}

/// <summary>
/// 按设备与指令类别实现的轻量级 1 秒滑动窗口速率限制器，防止控制通道洪泛 DoS。
/// 使用单调时钟源（Stopwatch 或可注入的时钟委托），免疫系统时钟回拨。
/// </summary>
public sealed class RemoteInputRateLimiter
{
    private const long WindowMs = 1000;

    private readonly ConcurrentDictionary<string, DeviceBuckets> _devices = new(StringComparer.Ordinal);
    private readonly Func<long> _monotonicMs;
    private readonly int _maxMovePerSecond;
    private readonly int _maxScrollPerSecond;
    private readonly int _maxClickOrKeyPerSecond;

    public RemoteInputRateLimiter(
        int maxMovePerSecond = RemoteInputProtocol.MaxMovePerSecond,
        int maxScrollPerSecond = RemoteInputProtocol.MaxScrollPerSecond,
        int maxClickOrKeyPerSecond = RemoteInputProtocol.MaxClickOrKeyPerSecond,
        Func<long>? monotonicMsProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMovePerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScrollPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxClickOrKeyPerSecond);

        _maxMovePerSecond = maxMovePerSecond;
        _maxScrollPerSecond = maxScrollPerSecond;
        _maxClickOrKeyPerSecond = maxClickOrKeyPerSecond;
        _monotonicMs = monotonicMsProvider ?? DefaultMonotonicMs;
    }

    public bool TryConsume(string deviceId, RemoteInputKind kind)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        var nowMs = _monotonicMs();
        var buckets = _devices.GetOrAdd(deviceId, static _ => new DeviceBuckets());
        return kind switch
        {
            RemoteInputKind.Move => buckets.TryConsumeMove(nowMs, _maxMovePerSecond),
            RemoteInputKind.Scroll => buckets.TryConsumeScroll(nowMs, _maxScrollPerSecond),
            RemoteInputKind.Click or RemoteInputKind.Key => buckets.TryConsumeClickOrKey(nowMs, _maxClickOrKeyPerSecond),
            _ => false
        };
    }

    public void RemoveDevice(string deviceId)
    {
        if (!string.IsNullOrEmpty(deviceId))
        {
            _devices.TryRemove(deviceId, out _);
        }
    }

    public void Clear() => _devices.Clear();

    private static long DefaultMonotonicMs() =>
        (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    private sealed class DeviceBuckets
    {
        private readonly object _gate = new();
        private readonly Queue<long> _move = new();
        private readonly Queue<long> _scroll = new();
        private readonly Queue<long> _clickOrKey = new();

        public bool TryConsumeMove(long nowMs, int limit) => TryConsume(_move, nowMs, limit);
        public bool TryConsumeScroll(long nowMs, int limit) => TryConsume(_scroll, nowMs, limit);
        public bool TryConsumeClickOrKey(long nowMs, int limit) => TryConsume(_clickOrKey, nowMs, limit);

        private bool TryConsume(Queue<long> queue, long nowMs, int limit)
        {
            var cutoff = nowMs - WindowMs;
            lock (_gate)
            {
                while (queue.Count > 0 && queue.Peek() <= cutoff)
                {
                    queue.Dequeue();
                }

                if (queue.Count >= limit)
                {
                    return false;
                }

                queue.Enqueue(nowMs);
                return true;
            }
        }
    }
}

/// <summary>
/// 无线遥控无人操控自动关闭守卫（纯跨平台）：
/// 当遥控已授权且没有任何在线手机在前台停留在操控界面时，倒计时到期后触发自动关闭。
/// </summary>
public sealed class RemoteControlIdleGuard : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeSpan _idleTimeout;
    private readonly Func<DateTimeOffset> _utcNow;
    private Timer? _timer;
    private DateTimeOffset? _deadlineUtc;
    private bool _remoteEnabled;
    private bool _hasActivePresence;
    private bool _disposed;

    public RemoteControlIdleGuard(TimeSpan idleTimeout, Func<DateTimeOffset>? utcNow = null)
    {
        _idleTimeout = idleTimeout > TimeSpan.Zero
            ? idleTimeout
            : RemoteInputProtocol.DefaultRemoteControlIdleTimeout;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public event Action? AutoDisableRequested;
    public event Action? StateChanged;

    public DateTimeOffset? DeadlineUtc
    {
        get
        {
            lock (_gate)
            {
                return _deadlineUtc;
            }
        }
    }

    public TimeSpan? GetRemaining()
    {
        lock (_gate)
        {
            if (_deadlineUtc is not { } deadline)
            {
                return null;
            }

            var remaining = deadline - _utcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void Update(bool remoteEnabled, bool hasActivePresence)
    {
        var changed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _remoteEnabled = remoteEnabled;
            _hasActivePresence = hasActivePresence;

            if (!remoteEnabled || hasActivePresence)
            {
                if (_deadlineUtc is not null || _timer is not null)
                {
                    _deadlineUtc = null;
                    _timer?.Dispose();
                    _timer = null;
                    changed = true;
                }
            }
            else if (_deadlineUtc is null)
            {
                _deadlineUtc = _utcNow() + _idleTimeout;
                _timer?.Dispose();
                _timer = new Timer(OnTimerElapsed, null, _idleTimeout, Timeout.InfiniteTimeSpan);
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private void OnTimerElapsed(object? _)
    {
        var shouldDisable = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            if (_remoteEnabled && !_hasActivePresence && _deadlineUtc is not null)
            {
                var remaining = _deadlineUtc.Value - _utcNow();
                if (remaining > TimeSpan.FromMilliseconds(20))
                {
                    _timer = new Timer(OnTimerElapsed, null, remaining, Timeout.InfiniteTimeSpan);
                    return;
                }

                _deadlineUtc = null;
                _remoteEnabled = false;
                shouldDisable = true;
            }
            else
            {
                _deadlineUtc = null;
            }
        }

        if (shouldDisable)
        {
            StateChanged?.Invoke();
            AutoDisableRequested?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _deadlineUtc = null;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
