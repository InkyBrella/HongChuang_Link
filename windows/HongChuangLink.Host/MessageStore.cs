using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// Raised when a message operation is rejected. Carries the HTTP-style status code and a stable error code.
/// </summary>
public sealed class MessageStoreException(int statusCode, string code) : Exception(code)
{
    /// <summary>
    /// Gets the HTTP-style status code that describes the failure.
    /// </summary>
    public int StatusCode { get; } = statusCode;

    /// <summary>
    /// Gets the stable machine-readable error code.
    /// </summary>
    public string Code { get; } = code;
}

/// <summary>
/// A single message retained by the host, in either direction, with its delivery state at creation time.
/// </summary>
public sealed record StoredMessageRecord(
    string MessageId,
    string RequestId,
    string DeviceId,
    string DeviceName,
    string Direction,
    string Kind,
    string Title,
    string Content,
    int ByteLength,
    DateTimeOffset CreatedAtUtc,
    bool DeliveredToPeer);

/// <summary>
/// Thread-safe, file-backed message store. Inbound messages are deduplicated by device and request id, and
/// every mutation is persisted atomically so a restart never observes a partially written file.
/// </summary>
public sealed class MessageStore
{
    /// <summary>
    /// Maximum accepted size, in UTF-8 bytes, of a single message body (64 KiB).
    /// </summary>
    public const int MaxMessageUtf8Bytes = 65536;

    /// <summary>
    /// Number of messages retained by default before the oldest entries are discarded.
    /// </summary>
    public const int DefaultMaxRetainedMessages = 200;

    /// <summary>
    /// Maximum stored length of a message title, in characters.
    /// </summary>
    public const int MaxTitleLength = 120;

    /// <summary>
    /// Direction value for messages sent from a phone to the PC.
    /// </summary>
    public const string DirectionPhoneToPc = "phone_to_pc";

    /// <summary>
    /// Direction value for messages sent from the PC to a phone.
    /// </summary>
    public const string DirectionPcToPhone = "pc_to_phone";

    /// <summary>
    /// Kind value for plain text content.
    /// </summary>
    public const string KindText = "text";

    /// <summary>
    /// Kind value for link content.
    /// </summary>
    public const string KindLink = "link";

    private const int MaxRecentIdempotencyEntries = 1024;
    private const string FileName = "messages.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _filePath;
    private readonly int _maxRetainedMessages;
    private readonly List<StoredMessageRecord> _messages = new();
    private readonly Dictionary<(string DeviceId, string RequestId), StoredMessageRecord> _dedupe = new();
    private readonly LinkedList<(string DeviceId, string RequestId)> _dedupeOrder = new();
    private bool _deferredUnreadableOnLoad;

    /// <summary>
    /// Raised after a fresh, non-duplicate inbound message is accepted. Invoked outside the store lock.
    /// </summary>
    public event Action<StoredMessageRecord>? MessageReceived;

    /// <summary>
    /// Raised after a message is added, confirmed as delivered, removed, or cleared. Invoked outside the lock.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Creates a store rooted at <paramref name="storageDirectory"/> and loads any previously persisted messages.
    /// Unreadable or corrupt state is ignored and the store starts empty instead of failing.
    /// </summary>
    /// <param name="storageDirectory">Directory that holds the backing state file.</param>
    /// <param name="maxRetainedMessages">Number of messages to retain before discarding the oldest entries.</param>
    public MessageStore(string storageDirectory, int maxRetainedMessages = DefaultMaxRetainedMessages)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            throw new ArgumentException("A storage directory is required.", nameof(storageDirectory));
        }

        _directory = Path.GetFullPath(storageDirectory);
        Directory.CreateDirectory(_directory);
        _filePath = Path.Combine(_directory, FileName);
        _maxRetainedMessages = Math.Max(1, maxRetainedMessages);
        Load();
    }

    /// <summary>
    /// Returns true when the value is a non-empty identifier of at most 64 ASCII letters, digits, underscores,
    /// or hyphens.
    /// </summary>
    /// <param name="value">The candidate request identifier.</param>
    /// <returns><see langword="true"/> when the identifier is valid; otherwise <see langword="false"/>.</returns>
    public static bool IsValidRequestId(string? value)
    {
        if (value is null || value.Length is < 1 or > 64)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves the message kind. When no kind is supplied, a single absolute HTTP or HTTPS URI without
    /// whitespace is treated as a link and everything else as text.
    /// </summary>
    /// <param name="requestedKind">The caller-supplied kind, or null to infer it.</param>
    /// <param name="content">The message body used when inferring the kind.</param>
    /// <returns>One of <see cref="KindText"/> or <see cref="KindLink"/>.</returns>
    /// <exception cref="MessageStoreException">Thrown when an explicit kind is not recognized.</exception>
    public static string ClassifyKind(string? requestedKind, string content)
    {
        if (string.IsNullOrWhiteSpace(requestedKind))
        {
            var trimmed = content.Trim();
            if (!trimmed.Any(char.IsWhiteSpace) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return KindLink;
            }

            return KindText;
        }

        var normalized = requestedKind.Trim().ToLowerInvariant();
        return normalized switch
        {
            KindText => KindText,
            KindLink => KindLink,
            _ => throw new MessageStoreException(400, "invalid_kind")
        };
    }

    /// <summary>
    /// Accepts a message sent by a paired phone. Replaying the same request id with identical content returns
    /// the original record without storing or announcing it again.
    /// </summary>
    /// <param name="deviceId">Identifier of the sending device.</param>
    /// <param name="deviceName">Optional display name of the sending device.</param>
    /// <param name="requestId">Idempotency key for the request.</param>
    /// <param name="kind">Optional message kind; inferred when omitted.</param>
    /// <param name="title">Optional title; a default is chosen when omitted.</param>
    /// <param name="content">The message body.</param>
    /// <returns>The stored record and whether it was a duplicate of an earlier request.</returns>
    /// <exception cref="MessageStoreException">Thrown when validation fails or a request id is reused with
    /// different content.</exception>
    public (StoredMessageRecord Record, bool Duplicate) ReceiveFromDevice(string deviceId, string? deviceName,
        string? requestId, string? kind, string? title, string? content)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new MessageStoreException(401, "unauthorized");
        }

        if (!IsValidRequestId(requestId))
        {
            throw new MessageStoreException(400, "invalid_request_id");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new MessageStoreException(400, "empty_content");
        }

        var byteLength = Encoding.UTF8.GetByteCount(content);
        if (byteLength > MaxMessageUtf8Bytes)
        {
            throw new MessageStoreException(413, "message_too_large");
        }

        var resolvedKind = ClassifyKind(kind, content);
        var resolvedTitle = NormalizeTitle(title, resolvedKind);
        var resolvedDeviceName = string.IsNullOrWhiteSpace(deviceName) ? "鸿蒙手机" : deviceName.Trim();
        var key = (deviceId, requestId!);

        StoredMessageRecord record;
        lock (_gate)
        {
            if (_dedupe.TryGetValue(key, out var existing))
            {
                if (string.Equals(existing.Content, content, StringComparison.Ordinal))
                {
                    return (existing, true);
                }

                throw new MessageStoreException(409, "request_id_conflict");
            }

            record = new StoredMessageRecord(
                Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                requestId!,
                deviceId,
                resolvedDeviceName,
                DirectionPhoneToPc,
                resolvedKind,
                resolvedTitle,
                content,
                byteLength,
                DateTimeOffset.UtcNow,
                true);
            // Persist candidate snapshot BEFORE mutating _messages/_dedupe so a disk failure never leaves
            // phantom dedupe hits that would cause client retries to drop an unpersisted message.
            var candidate = new List<StoredMessageRecord>(_messages.Count + 1);
            candidate.AddRange(_messages);
            candidate.Add(record);
            candidate = TrimCandidatePerDevice(candidate, _maxRetainedMessages);

            PersistCandidateLocked(candidate);
            _messages.Clear();
            _messages.AddRange(candidate);
            AddDedupeLocked(key, record);
        }

        RaiseMessageReceived(record);
        RaiseChanged();
        return (record, false);
    }

    /// <summary>Upper bound for per-device undelivered outbound messages exempted from normal FIFO trimming.</summary>
    public const int MaxUndeliveredOutboundPerDevice = 200;

    private static List<StoredMessageRecord> TrimCandidatePerDevice(List<StoredMessageRecord> source, int maxPerDevice)
    {
        var countsByDevice = new Dictionary<string, int>(StringComparer.Ordinal);
        var undeliveredByDevice = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<StoredMessageRecord>(source.Count);

        // 从最新消息向最旧倒序扫描：按设备独立计算留存配额，且尚未送达手机的 pc_to_phone 消息不参与常规 FIFO 淘汰
        // （另设独立上限防止无限增长），避免单设备刷屏冲掉其他设备历史或永久丢失离线外发消息。
        for (var i = source.Count - 1; i >= 0; i--)
        {
            var item = source[i];
            var isUndeliveredOutbound = item.Direction == DirectionPcToPhone && !item.DeliveredToPeer;
            if (isUndeliveredOutbound)
            {
                undeliveredByDevice.TryGetValue(item.DeviceId, out var undeliveredCount);
                if (undeliveredCount < MaxUndeliveredOutboundPerDevice)
                {
                    undeliveredByDevice[item.DeviceId] = undeliveredCount + 1;
                    kept.Add(item);
                }

                // 严格硬上限 MaxUndeliveredOutboundPerDevice，超出部分直接丢弃，绝不落入常规配额挤占已送达历史。
                continue;
            }

            countsByDevice.TryGetValue(item.DeviceId, out var deviceCount);
            if (deviceCount < maxPerDevice)
            {
                countsByDevice[item.DeviceId] = deviceCount + 1;
                kept.Add(item);
            }
        }

        kept.Reverse();
        return kept;
    }

    /// <summary>
    /// Creates and stores a message that the PC sends to a paired phone.
    /// </summary>
    /// <param name="deviceId">Identifier of the destination device.</param>
    /// <param name="deviceName">Optional display name of the destination device.</param>
    /// <param name="content">The message body.</param>
    /// <param name="title">Optional title; a default is chosen when omitted.</param>
    /// <param name="deliveredImmediately">Whether the message is considered delivered as soon as it is stored.</param>
    /// <returns>The stored outbound record.</returns>
    /// <exception cref="MessageStoreException">Thrown when validation fails.</exception>
    public StoredMessageRecord CreateOutboundToDevice(string deviceId, string? deviceName, string? content,
        string? title = null, bool deliveredImmediately = false)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new MessageStoreException(400, "invalid_device_id");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new MessageStoreException(400, "empty_content");
        }

        var byteLength = Encoding.UTF8.GetByteCount(content);
        if (byteLength > MaxMessageUtf8Bytes)
        {
            throw new MessageStoreException(413, "message_too_large");
        }

        var resolvedKind = ClassifyKind(null, content);
        var resolvedTitle = NormalizeTitle(title, resolvedKind);
        var resolvedDeviceName = string.IsNullOrWhiteSpace(deviceName) ? "鸿蒙手机" : deviceName.Trim();
        var record = new StoredMessageRecord(
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            deviceId,
            resolvedDeviceName,
            DirectionPcToPhone,
            resolvedKind,
            resolvedTitle,
            content,
            byteLength,
            DateTimeOffset.UtcNow,
            deliveredImmediately);

        lock (_gate)
        {
            var candidate = new List<StoredMessageRecord>(_messages.Count + 1);
            candidate.AddRange(_messages);
            candidate.Add(record);
            candidate = TrimCandidatePerDevice(candidate, _maxRetainedMessages);

            PersistCandidateLocked(candidate);
            _messages.Clear();
            _messages.AddRange(candidate);
        }

        RaiseChanged();
        return record;
    }

    /// <summary>
    /// Marks an outbound message as delivered to its phone. Returns true when the message is already delivered
    /// or was just updated, and false when no matching outbound message exists.
    /// </summary>
    /// <param name="deviceId">Identifier of the destination device.</param>
    /// <param name="messageId">Identifier of the message to update.</param>
    /// <returns><see langword="true"/> when a delivered record exists; otherwise <see langword="false"/>.</returns>
    public bool MarkDelivered(string deviceId, string? messageId)
    {
        lock (_gate)
        {
            var index = _messages.FindIndex(record =>
                string.Equals(record.DeviceId, deviceId, StringComparison.Ordinal) &&
                string.Equals(record.MessageId, messageId, StringComparison.Ordinal) &&
                record.Direction == DirectionPcToPhone);
            if (index < 0)
            {
                return false;
            }

            if (_messages[index].DeliveredToPeer)
            {
                return true;
            }

            var candidate = new List<StoredMessageRecord>(_messages);
            candidate[index] = candidate[index] with { DeliveredToPeer = true };
            PersistCandidateLocked(candidate);
            _messages[index] = candidate[index];
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Returns retained messages ordered newest first, optionally filtered by direction and/or device.
    /// </summary>
    /// <param name="direction">Optional direction filter.</param>
    /// <param name="limit">Maximum number of records to return; clamped to a sensible range.</param>
    /// <param name="deviceId">Optional device identifier filter applied before applying <paramref name="limit"/>.</param>
    /// <returns>A snapshot of the matching messages.</returns>
    public IReadOnlyList<StoredMessageRecord> GetMessages(string? direction = null, int limit = 100,
        string? deviceId = null)
    {
        var effectiveLimit = Math.Clamp(limit, 1, Math.Max(DefaultMaxRetainedMessages, _maxRetainedMessages) + MaxUndeliveredOutboundPerDevice);
        lock (_gate)
        {
            IEnumerable<StoredMessageRecord> query = _messages;
            if (!string.IsNullOrWhiteSpace(direction))
            {
                query = query.Where(record => string.Equals(record.Direction, direction, StringComparison.Ordinal));
            }

            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                query = query.Where(record => string.Equals(record.DeviceId, deviceId, StringComparison.Ordinal));
            }

            return query
                .OrderByDescending(record => record.CreatedAtUtc)
                .Take(effectiveLimit)
                .ToArray();
        }
    }

    /// <summary>
    /// 按创建时间升序返回所有尚未确认送达对端手机的电脑外发消息快照，供宿主重启后重新挂载至事件流。
    /// </summary>
    /// <returns>未送达的 <c>pc_to_phone</c> 消息只读列表。</returns>
    public IReadOnlyList<StoredMessageRecord> ListUndeliveredOutbound()
    {
        lock (_gate)
        {
            return _messages
                .Where(record => record.Direction == DirectionPcToPhone && !record.DeliveredToPeer)
                .OrderBy(record => record.CreatedAtUtc)
                .ToArray();
        }
    }

    /// <summary>
    /// Removes a single message by identifier.
    /// </summary>
    /// <param name="messageId">Identifier of the message to remove.</param>
    /// <returns><see langword="true"/> when a message was removed; otherwise <see langword="false"/>.</returns>
    public bool RemoveMessage(string? messageId)
    {
        if (messageId is null)
        {
            return false;
        }

        lock (_gate)
        {
            var index = _messages.FindIndex(record =>
                string.Equals(record.MessageId, messageId, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            var removed = _messages[index];
            var candidate = new List<StoredMessageRecord>(_messages);
            candidate.RemoveAt(index);
            PersistCandidateLocked(candidate);
            _messages.RemoveAt(index);
            RemoveDedupeForKeyLocked((removed.DeviceId, removed.RequestId));
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Removes all messages, or only those in the given direction, and drops their deduplication entries.
    /// </summary>
    /// <param name="direction">Optional direction filter; all messages are cleared when omitted.</param>
    public void ClearMessages(string? direction = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(direction))
            {
                PersistCandidateLocked([]);
                _messages.Clear();
                _dedupe.Clear();
                _dedupeOrder.Clear();
            }
            else
            {
                var removed = _messages
                    .Where(record => string.Equals(record.Direction, direction, StringComparison.Ordinal))
                    .ToArray();
                var candidate = _messages
                    .Where(record => !string.Equals(record.Direction, direction, StringComparison.Ordinal))
                    .ToList();
                PersistCandidateLocked(candidate);
                _messages.Clear();
                _messages.AddRange(candidate);
                foreach (var record in removed)
                {
                    if (record.Direction == DirectionPhoneToPc)
                    {
                        RemoveDedupeForKeyLocked((record.DeviceId, record.RequestId));
                    }
                }
            }
        }

        RaiseChanged();
    }

    /// <summary>
    /// Drops every cached deduplication entry for a device, for example after it is revoked or replaced.
    /// </summary>
    /// <param name="deviceId">Identifier of the device to purge; ignored when empty.</param>
    public void PurgeDeviceIdempotency(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        lock (_gate)
        {
            var keys = _dedupe.Keys
                .Where(key => string.Equals(key.DeviceId, deviceId, StringComparison.Ordinal))
                .ToArray();
            foreach (var key in keys)
            {
                RemoveDedupeForKeyLocked(key);
            }
        }
    }

    private static string NormalizeTitle(string? title, string kind)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return kind == KindLink ? "链接分享" : "文本消息";
        }

        var trimmed = title.Trim();
        return trimmed.Length > MaxTitleLength ? trimmed[..MaxTitleLength] : trimmed;
    }

    private void Load()
    {
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(_filePath);
            var loaded = JsonSerializer.Deserialize<List<StoredMessageRecord>>(bytes, JsonOptions);
            if (loaded is null)
            {
                return;
            }

            foreach (var record in loaded)
            {
                if (record is null)
                {
                    continue;
                }

                _messages.Add(record);
            }

            var trimmed = TrimCandidatePerDevice(_messages, _maxRetainedMessages);
            _messages.Clear();
            _messages.AddRange(trimmed);

            foreach (var record in _messages)
            {
                if (record.Direction == DirectionPhoneToPc)
                {
                    AddDedupeLocked((record.DeviceId, record.RequestId), record);
                }
            }
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            // Preserve corrupted history file as .unreadable-* instead of silently wiping it on next write.
            _messages.Clear();
            _dedupe.Clear();
            _dedupeOrder.Clear();
            HongChuangLink.Core.StateFile.SetAside(_filePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Transient lock/permission error during startup: do NOT rename a healthy file away yet,
            // and mark _deferredUnreadableOnLoad so the first subsequent write reloads or preserves it
            // rather than silently overwriting intact history with an empty list.
            _messages.Clear();
            _dedupe.Clear();
            _dedupeOrder.Clear();
            _deferredUnreadableOnLoad = true;
        }
    }

    private void AddDedupeLocked((string DeviceId, string RequestId) key, StoredMessageRecord record)
    {
        if (_dedupe.ContainsKey(key))
        {
            _dedupe[key] = record;
            return;
        }

        _dedupe[key] = record;
        _dedupeOrder.AddLast(key);
        TrimDedupeLocked();
    }

    private void RemoveDedupeForKeyLocked((string DeviceId, string RequestId) key)
    {
        if (_dedupe.Remove(key))
        {
            _dedupeOrder.Remove(key);
        }
    }

    private void TrimDedupeLocked()
    {
        if (_dedupe.Count == 0)
        {
            return;
        }

        var retained = new HashSet<(string DeviceId, string RequestId)>();
        foreach (var record in _messages)
        {
            if (record.Direction == DirectionPhoneToPc)
            {
                retained.Add((record.DeviceId, record.RequestId));
            }
        }

        var transient = _dedupe.Count - _dedupe.Keys.Count(key => retained.Contains(key));
        var node = _dedupeOrder.First;
        while (transient > MaxRecentIdempotencyEntries && node is not null)
        {
            var next = node.Next;
            if (!retained.Contains(node.Value))
            {
                _dedupe.Remove(node.Value);
                _dedupeOrder.Remove(node);
                transient--;
            }

            node = next;
        }
    }

    private void PersistCandidateLocked(IReadOnlyList<StoredMessageRecord> snapshot)
    {
        if (_deferredUnreadableOnLoad && File.Exists(_filePath))
        {
            // Previous startup could not read messages.json due to a transient lock; preserve the prior
            // file before overwriting it so existing history is never silently destroyed.
            var moved = HongChuangLink.Core.StateFile.SetAside(_filePath);
            if (moved is null && File.Exists(_filePath))
            {
                throw new IOException("Cannot preserve previously locked messages.json before overwriting.");
            }

            _deferredUnreadableOnLoad = false;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        var temporary = Path.Combine(_directory, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _filePath, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void RaiseMessageReceived(StoredMessageRecord record)
    {
        try
        {
            MessageReceived?.Invoke(record);
        }
        catch (Exception)
        {
            // Observers must not interfere with message acceptance.
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // Observers must not interfere with message bookkeeping.
        }
    }
}
