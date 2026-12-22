using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// A single event recorded for a device. <c>V</c> is the envelope version, <c>Seq</c> is the device-local
/// monotonic sequence number, <c>Id</c> identifies the event across devices, <c>Type</c> classifies it,
/// <c>Ts</c> is the Unix timestamp in milliseconds, and <c>Payload</c> carries the event body.
/// </summary>
public sealed record DeviceEventEnvelope(int V, long Seq, string Id, string Type, long Ts, object Payload);

/// <summary>
/// 单台设备基于游标的事件分页查询结果。<c>ServerEpoch</c> 标识当前宿主内存事件流的运行纪元，
/// <c>AfterSeq</c> 回显请求游标，<c>LatestSeq</c> 为该设备当前已分配的最大序号，
/// <c>Truncated</c> 表示请求游标与当前保留窗口之间已有旧事件被淘汰，
/// <c>HasMore</c> 表示受条数上限或 UTF-8 字节预算限制仍有后续事件待继续分页拉取，
/// <c>Events</c> 按序号升序承载本页匹配的事件列表。
/// </summary>
public sealed record EventQueryResult(
    string DeviceId,
    string ServerEpoch,
    long AfterSeq,
    long LatestSeq,
    bool Truncated,
    bool HasMore,
    IReadOnlyList<DeviceEventEnvelope> Events);

/// <summary>
/// A thread-safe, in-memory event log that keeps a bounded, per-device window of events with monotonic
/// sequence numbers. Each device has its own cursor, so events appended to many devices at once share an
/// event identifier while receiving independent sequence numbers. Eviction is recorded so that clients
/// can detect that a gap in their cursor has been dropped.
/// </summary>
public sealed class EventLogStore
{
    /// <summary>
    /// The default maximum number of events retained per device when no explicit capacity is supplied.
    /// </summary>
    public const int DefaultMaxEventsPerDevice = 256;

    /// <summary>
    /// The maximum number of events a single query may return.
    /// </summary>
    public const int MaxQueryLimit = 256;

    /// <summary>
    /// 单次事件分页查询的默认最大累计 UTF-8 载荷字节预算（128 KiB），确保响应体远低于移动端 HTTP 接收缓冲上限。
    /// </summary>
    public const int DefaultMaxQueryPayloadBytes = 128 * 1024;

    private const int MinQueryPayloadBytes = 1024;

    private static readonly JsonSerializerOptions SizingJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly int _maxEventsPerDevice;
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);

    /// <summary>
    /// 获取当前内存事件日志实例的服务端纪元标识。宿主每次进程重启都会生成全新纪元，供客户端检测序号重置。
    /// </summary>
    public string ServerEpoch { get; }

    /// <summary>
    /// 创建每个设备最多保留 <paramref name="maxEventsPerDevice"/> 条事件的日志存储，并绑定服务端纪元标识。
    /// </summary>
    /// <param name="maxEventsPerDevice">单设备事件保留容量上限，至少为 1。</param>
    /// <param name="serverEpoch">可选的服务端纪元标识；为空或空白时自动生成 32 位小写十六进制随机标识。</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// 当 <paramref name="maxEventsPerDevice"/> 小于 1 时抛出。
    /// </exception>
    public EventLogStore(int maxEventsPerDevice = DefaultMaxEventsPerDevice, string? serverEpoch = null)
    {
        if (maxEventsPerDevice < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEventsPerDevice));
        }

        _maxEventsPerDevice = maxEventsPerDevice;
        ServerEpoch = string.IsNullOrWhiteSpace(serverEpoch)
            ? NewEventId()
            : serverEpoch.Trim();
    }

    /// <summary>
    /// Appends an event to a single device's log, assigning the next sequence number for that device and
    /// evicting the oldest event when the per-device capacity is exceeded.
    /// </summary>
    /// <param name="deviceId">The device identifier; must not be empty.</param>
    /// <param name="type">The event type; must not be empty.</param>
    /// <param name="payload">The event body; must not be null.</param>
    /// <param name="eventId">
    /// An optional event identifier. When empty, a new 32-character hexadecimal identifier is generated.
    /// </param>
    /// <param name="tsMs">
    /// An optional Unix timestamp in milliseconds. Defaults to the current UTC time.
    /// </param>
    /// <returns>The recorded envelope.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="deviceId"/> or <paramref name="type"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="payload"/> is null.</exception>
    public DeviceEventEnvelope Append(string deviceId, string type, object payload, string? eventId = null,
        long? tsMs = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("A device identifier is required.", nameof(deviceId));
        }

        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("An event type is required.", nameof(type));
        }

        ArgumentNullException.ThrowIfNull(payload);

        var id = string.IsNullOrWhiteSpace(eventId) ? NewEventId() : eventId;
        var timestamp = tsMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            var state = GetOrCreateLocked(deviceId);
            return AppendLocked(state, id, type, timestamp, payload);
        }
    }

    /// <summary>
    /// Appends the same logical event to multiple devices. Every device shares the supplied event
    /// identifier and timestamp but receives its own sequence number. Duplicate and blank identifiers are
    /// ignored.
    /// </summary>
    /// <param name="deviceIds">The device identifiers to append to; duplicates are ignored.</param>
    /// <param name="type">The event type; must not be empty.</param>
    /// <param name="payload">The event body; must not be null.</param>
    /// <param name="sharedEventId">
    /// An optional event identifier shared by every device. When empty, a new 32-character hexadecimal
    /// identifier is generated.
    /// </param>
    /// <param name="tsMs">
    /// An optional Unix timestamp in milliseconds shared by every device. Defaults to the current UTC time.
    /// </param>
    /// <returns>A case-sensitive map from device identifier to the envelope recorded for that device.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="deviceIds"/> or <paramref name="payload"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="type"/> is empty.</exception>
    public IReadOnlyDictionary<string, DeviceEventEnvelope> AppendToDevices(IEnumerable<string> deviceIds,
        string type, object payload, string? sharedEventId = null, long? tsMs = null)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);

        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("An event type is required.", nameof(type));
        }

        ArgumentNullException.ThrowIfNull(payload);

        var id = string.IsNullOrWhiteSpace(sharedEventId) ? NewEventId() : sharedEventId;
        var timestamp = tsMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var results = new Dictionary<string, DeviceEventEnvelope>(StringComparer.Ordinal);

        lock (_gate)
        {
            foreach (var deviceId in deviceIds)
            {
                if (string.IsNullOrWhiteSpace(deviceId) || results.ContainsKey(deviceId))
                {
                    continue;
                }

                var state = GetOrCreateLocked(deviceId);
                results[deviceId] = AppendLocked(state, id, type, timestamp, payload);
            }
        }

        return results;
    }

    /// <summary>
    /// 按序号升序返回指定设备在 <paramref name="afterSeq"/> 之后的事件分页结果，同时受条数上限
    /// <paramref name="limit"/> 与累计 UTF-8 载荷字节预算 <paramref name="maxPayloadBytes"/> 约束。
    /// 即使首条匹配事件本身超过字节预算，也保底返回 1 条以防客户端游标停滞死循环。
    /// </summary>
    /// <param name="deviceId">目标设备标识。</param>
    /// <param name="afterSeq">排他起始游标，必须大于或等于 0。</param>
    /// <param name="limit">单页最大返回条数，自动夹取至合法区间。</param>
    /// <param name="maxPayloadBytes">单页最大累计 UTF-8 序列化字节预算，自动夹取至至少 1024 字节。</param>
    /// <returns>包含纪元标识、最新序号、截断标记、<c>HasMore</c> 分页标记及当前页事件的查询结果。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="afterSeq"/> 为负数时抛出。</exception>
    public EventQueryResult QueryAfter(string deviceId, long afterSeq, int limit = 100,
        int maxPayloadBytes = DefaultMaxQueryPayloadBytes)
    {
        if (afterSeq < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(afterSeq));
        }

        var effectiveLimit = Math.Clamp(limit, 1, MaxQueryLimit);
        var effectiveMaxBytes = Math.Max(MinQueryPayloadBytes, maxPayloadBytes);

        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var state))
            {
                return new EventQueryResult(deviceId, ServerEpoch, afterSeq, 0, false, false,
                    Array.Empty<DeviceEventEnvelope>());
            }

            var latestSeq = state.NextSeq - 1;
            var truncated = state.TotalEvictedHighestSeq > afterSeq;
            var events = new List<DeviceEventEnvelope>(Math.Min(effectiveLimit, state.Events.Count));
            long accumulatedBytes = 0;
            var hasMore = false;

            foreach (var entry in state.Events)
            {
                if (entry.Envelope.Seq <= afterSeq)
                {
                    continue;
                }

                if (events.Count > 0 &&
                    (events.Count >= effectiveLimit || accumulatedBytes + entry.EstimatedUtf8Bytes > effectiveMaxBytes))
                {
                    hasMore = true;
                    break;
                }

                events.Add(entry.Envelope);
                accumulatedBytes += entry.EstimatedUtf8Bytes;
            }

            return new EventQueryResult(deviceId, ServerEpoch, afterSeq, latestSeq, truncated, hasMore, events);
        }
    }

    /// <summary>
    /// Returns the highest sequence number assigned to a device, or zero when the device is unknown or the
    /// identifier is empty.
    /// </summary>
    /// <param name="deviceId">The device identifier to inspect.</param>
    /// <returns>The device's latest sequence number, or zero when none exists.</returns>
    public long GetLatestSeq(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return 0;
        }

        lock (_gate)
        {
            return _devices.TryGetValue(deviceId, out var state) ? state.NextSeq - 1 : 0;
        }
    }

    /// <summary>
    /// Removes a device's event queue and sequence state. Use this when a device is revoked or replaced.
    /// </summary>
    /// <param name="deviceId">The device identifier to remove; empty identifiers are ignored.</param>
    public void PurgeDevice(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        lock (_gate)
        {
            _devices.Remove(deviceId);
        }
    }

    /// <summary>
    /// Clears every device's event queue and sequence state.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _devices.Clear();
        }
    }

    private DeviceState GetOrCreateLocked(string deviceId)
    {
        if (!_devices.TryGetValue(deviceId, out var state))
        {
            state = new DeviceState();
            _devices[deviceId] = state;
        }

        return state;
    }

    private DeviceEventEnvelope AppendLocked(DeviceState state, string id, string type, long timestamp, object payload)
    {
        var seq = state.NextSeq++;
        var envelope = new DeviceEventEnvelope(1, seq, id, type, timestamp, payload);
        var estimatedBytes = EstimateUtf8Bytes(envelope);
        state.Events.Enqueue(new QueuedEvent(envelope, estimatedBytes));
        while (state.Events.Count > _maxEventsPerDevice)
        {
            var evicted = state.Events.Dequeue();
            if (evicted.Envelope.Seq > state.TotalEvictedHighestSeq)
            {
                state.TotalEvictedHighestSeq = evicted.Envelope.Seq;
            }
        }

        return envelope;
    }

    private static int EstimateUtf8Bytes(DeviceEventEnvelope envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(envelope, SizingJsonOptions).Length;

    private static string NewEventId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private readonly record struct QueuedEvent(DeviceEventEnvelope Envelope, int EstimatedUtf8Bytes);

    private sealed class DeviceState
    {
        public long NextSeq { get; set; } = 1;
        public long TotalEvictedHighestSeq { get; set; }
        public Queue<QueuedEvent> Events { get; } = new();
    }
}
