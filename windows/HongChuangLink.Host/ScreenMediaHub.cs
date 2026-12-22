using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// Describes an active server-side /v1/media/screen mirroring session. Instances are immutable snapshots;
/// <see cref="ScreenMediaHub"/> replaces the snapshot whenever the phone renegotiates stream parameters.
/// </summary>
/// <param name="DeviceId">Stable identifier of the streaming device.</param>
/// <param name="DeviceName">Human-readable display name reported for the device.</param>
/// <param name="Width">Requested video width in pixels.</param>
/// <param name="Height">Requested video height in pixels.</param>
/// <param name="Fps">Requested frame rate in frames per second.</param>
/// <param name="Bitrate">Requested encoder bitrate in bits per second.</param>
/// <param name="Tsvc">Indicates whether temporal scalable video coding was enabled for the stream.</param>
/// <param name="StartedAtUtc">UTC timestamp captured when this session description was created.</param>
/// <param name="DisplayWidth">Optional physical display width in pixels reported by the phone; 0 when absent.</param>
/// <param name="DisplayHeight">Optional physical display height in pixels reported by the phone; 0 when absent.</param>
public sealed record ScreenSessionMetadata(string DeviceId, string DeviceName, int Width, int Height, int Fps,
    int Bitrate, bool Tsvc, DateTimeOffset StartedAtUtc, int DisplayWidth = 0, int DisplayHeight = 0);

/// <summary>
/// A single reassembled binary media frame received from the phone, handed to <see cref="ScreenMediaHub.BinaryFrameReceived"/>
/// subscribers for rendering or recording.
/// </summary>
/// <param name="DeviceId">Stable identifier of the device that produced the frame.</param>
/// <param name="Buffer">
/// Payload buffer rented from <c>ArrayPool&lt;byte&gt;.Shared.Rent(Length)</c>. The consumer owns the buffer and must
/// return it to the shared pool after finishing; the payload occupies the first <paramref name="Length"/> bytes.
/// </param>
/// <param name="Length">Number of valid payload bytes at the start of <paramref name="Buffer"/>.</param>
/// <param name="RecvUnixUs">Host receive time in microseconds since the Unix epoch.</param>
/// <param name="SendAckAsync">
/// Callback that sends a <c>screen.ack</c> text frame back to the phone. Arguments are the frame sequence number,
/// the receive timestamp (microseconds), decode duration (microseconds), conversion duration (microseconds), and a
/// dropped-render flag. The send is serialized on the connection's send mutex with a two-second timeout; network
/// failures are silently ignored.
/// </param>
public sealed record ScreenInboundPacket(string DeviceId, byte[] Buffer, int Length, long RecvUnixUs,
    Func<uint, long, long, long, bool, Task> SendAckAsync);

/// <summary>
/// Server-side session hub for the <c>/v1/media/screen</c> WebSocket media plane. A single active mirroring
/// session is hosted at a time; a newly connected phone replaces any prior session after notifying it. The hub
/// parses the phone's JSON control frames, reassembles binary frame packets (optionally synthesized from the
/// stream header when no <c>screen.start</c> arrived first), dispatches them to subscribers, and closes the
/// ACK feedback loop itself when no subscriber is attached so headless integration tests and load runs exercise
/// the full round trip without a UI.
/// </summary>
public sealed class ScreenMediaHub
{
    private const int MaxTextMessageBytes = 16 * 1024;
    private const int DefaultWidth = 720;
    private const int DefaultHeight = 1280;
    private const int DefaultFps = 30;
    private const int DefaultBitrate = 4000000;
    private const int MinBinaryHeaderBytes = 32;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    // Strict one-way lock hierarchy: _eventOrderGate -> _gate (never _gate -> _eventOrderGate).
    // Serializes SessionStarted / SessionStopped callbacks so a replaced session can never emit
    // SessionStopped after the replacement session's SessionStarted, nor emit an orphaned Start after Stop.
    private readonly object _eventOrderGate = new();
    private ActiveConnection? _active;

    /// <summary>Raised when a mirroring session starts, either via a <c>screen.start</c> text frame or via the first binary header frame.</summary>
    public event Action<ScreenSessionMetadata>? SessionStarted;

    /// <summary>
    /// Raised for every reassembled binary media frame. The subscriber takes ownership of the pooled packet buffer,
    /// returns it to <c>ArrayPool&lt;byte&gt;.Shared</c> when done, and invokes <see cref="ScreenInboundPacket.SendAckAsync"/>
    /// to acknowledge the frame. When no subscriber is attached, the hub returns the buffer itself and sends the ACK.
    /// </summary>
    public event Action<ScreenInboundPacket>? BinaryFrameReceived;

    /// <summary>Raised when the phone toggles the privacy mask. Parameters are the device id and the new masked state.</summary>
    public event Action<string, bool>? PrivacyMaskChanged;

    /// <summary>Raised exactly once when a session ends. Parameters are the device id and the stop reason.</summary>
    public event Action<string, string>? SessionStopped;

    /// <summary>Upper bound for a reassembled binary media frame: 4 MiB. Larger frames close the socket with <see cref="WebSocketCloseStatus.MessageTooBig"/>.</summary>
    public const int MaxMediaFrameBytes = 4 * 1024 * 1024;

    /// <summary>Gets the metadata snapshot of the currently active session, or <see langword="null"/> when no phone is streaming.</summary>
    public ScreenSessionMetadata? ActiveSession
    {
        get
        {
            lock (_gate)
            {
                return _active?.Metadata;
            }
        }
    }

    /// <summary>
    /// Hosts one phone's mirroring session on the supplied WebSocket. Any previously active session is first notified
    /// with <c>screen.stop</c> (reason <c>replaced_by_new_session</c>) and closed. The method registers a screen session
    /// on <paramref name="limiter"/> for the whole connection lifetime, then processes text control frames
    /// (<c>screen.start</c>, <c>screen.privacy</c>, <c>screen.stop</c>) and binary media frames until the peer stops,
    /// the receive loop times out (default 30 seconds of silence yields reason <c>network_timeout</c>), or the host shuts
    /// down. In the enclosing <c>finally</c> the screen session is unregistered exactly once and <see cref="SessionStopped"/>
    /// is raised with the terminal reason.
    /// </summary>
    /// <param name="socket">Accepted WebSocket for the /v1/media/screen endpoint.</param>
    /// <param name="deviceId">Stable identifier of the connecting device.</param>
    /// <param name="deviceName">Human-readable display name reported for the device.</param>
    /// <param name="limiter">Transfer limiter that tracks active screen sessions.</param>
    /// <param name="idleTimeout">Maximum silence tolerated between received messages before the session is closed with reason <c>network_timeout</c>.</param>
    /// <param name="hostStoppingToken">Token that is cancelled when the host shuts down.</param>
    /// <returns>A <see cref="Task"/> that completes when the session has fully ended.</returns>
    public async Task HandleWebSocketAsync(WebSocket socket, string deviceId, string deviceName,
        TransferTrafficLimiter limiter, TimeSpan idleTimeout, CancellationToken hostStoppingToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(deviceName);
        if (idleTimeout <= TimeSpan.Zero)
        {
            idleTimeout = TimeSpan.FromSeconds(30);
        }

        var connection = new ActiveConnection(deviceId, deviceName, socket);
        ActiveConnection? replaced;
        lock (_eventOrderGate)
        {
            var shouldEmitReplacedStop = false;
            lock (_gate)
            {
                replaced = _active;
                _active = connection;
                if (replaced is not null)
                {
                    replaced.StopReason = "replaced_by_new_session";
                    if (!replaced.StoppedRaised)
                    {
                        replaced.StoppedRaised = true;
                        shouldEmitReplacedStop = replaced.StartedRaised;
                    }
                }
            }

            // Emit SessionStopped atomically inside _eventOrderGate right after swapping _active
            // so no concurrent third connection can emit START before this STOP.
            if (replaced is not null && shouldEmitReplacedStop)
            {
                RaiseSessionStopped(replaced.DeviceId, "replaced_by_new_session");
            }
        }

        if (replaced is not null)
        {
            // Deliver screen.stop text frame and close the replaced socket asynchronously without blocking
            // the new session (CancelReceive runs inside ReplaceSessionSocketCleanupAsync after SendJsonAsync).
            _ = ReplaceSessionSocketCleanupAsync(replaced);
        }

        var stopReason = "peer_closed";
        var closeStatus = WebSocketCloseStatus.NormalClosure;
        var limiterEntered = false;
        try
        {
            limiter.BeginScreenSession();
            limiterEntered = true;
            var receiveBuffer = new byte[64 * 1024];
            while (true)
            {
                var chunk = await ReceiveChunkAsync(connection, receiveBuffer, idleTimeout, hostStoppingToken);
                if (chunk.Stopped)
                {
                    stopReason = connection.StopReason ?? "host_stopping";
                    break;
                }

                if (chunk.TimedOut)
                {
                    stopReason = "network_timeout";
                    break;
                }

                if (chunk.TransportFailed || chunk.Result is null)
                {
                    stopReason = connection.StopReason ?? "network_error";
                    break;
                }

                var result = chunk.Result;
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    stopReason = connection.StopReason ?? "peer_closed";
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var textAssembly = await AssembleMessageAsync(connection, receiveBuffer, result,
                        MaxTextMessageBytes, idleTimeout, hostStoppingToken);
                    if (textAssembly.Status != AssemblyStatus.Completed || textAssembly.Buffer is null)
                    {
                        DescribeAssemblyFailure(textAssembly, connection, out stopReason, out closeStatus);
                        break;
                    }

                    var payload = textAssembly.Buffer;
                    try
                    {
                        DispatchTextMessage(connection, payload, textAssembly.Length);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(payload);
                    }

                    if (connection.StopReason is not null)
                    {
                        stopReason = connection.StopReason;
                        break;
                    }

                    continue;
                }

                var frameAssembly = await AssembleMessageAsync(connection, receiveBuffer, result,
                    MaxMediaFrameBytes, idleTimeout, hostStoppingToken);
                if (frameAssembly.Status != AssemblyStatus.Completed || frameAssembly.Buffer is null)
                {
                    DescribeAssemblyFailure(frameAssembly, connection, out stopReason, out closeStatus);
                    break;
                }

                await ProcessBinaryFrameAsync(connection, frameAssembly.Buffer, frameAssembly.Length);
                if (connection.StopReason is not null)
                {
                    stopReason = connection.StopReason;
                    break;
                }
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or
            ObjectDisposedException or InvalidOperationException)
        {
            stopReason = connection.StopReason ?? "network_error";
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, connection))
                {
                    _active = null;
                }
            }

            connection.CancelReceive();
            try
            {
                await connection.TryCloseOutputOnceAsync(closeStatus, stopReason, TimeSpan.FromSeconds(2));
            }
            finally
            {
                if (limiterEntered)
                {
                    limiter.EndScreenSession();
                }

                connection.Dispose();
            }

            EmitStoppedOnceIfStarted(connection, stopReason);
        }
    }

    /// <summary>
    /// Stops the currently active session, if any. When <paramref name="onlyIfDeviceId"/> is supplied, the stop is
    /// applied only when it matches the active session's device id. The method sends <c>{type:screen.stop,reason:...}</c>
    /// with a one-second timeout, cancels the session's receive loop, and closes the socket with
    /// <see cref="WebSocketCloseStatus.NormalClosure"/>.
    /// </summary>
    /// <param name="reason">Stop reason delivered to the phone and reported through <see cref="SessionStopped"/>.</param>
    /// <param name="onlyIfDeviceId">Optional device id that must match the active session; <see langword="null"/> stops unconditionally.</param>
    /// <returns>A <see cref="Task"/> that completes when the stop sequence has been attempted.</returns>
    public async Task StopActiveSessionAsync(string reason, string? onlyIfDeviceId = null)
    {
        ArgumentNullException.ThrowIfNull(reason);

        ActiveConnection? connection;
        lock (_gate)
        {
            connection = _active;
        }

        if (connection is null)
        {
            return;
        }

        if (onlyIfDeviceId is not null && !string.Equals(connection.DeviceId, onlyIfDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        connection.StopReason = reason;
        await SendJsonAsync(connection, new { type = "screen.stop", reason }, TimeSpan.FromSeconds(1));
        await connection.TryCloseOutputOnceAsync(WebSocketCloseStatus.NormalClosure, reason, TimeSpan.FromSeconds(1));
        connection.CancelReceive();
        // Deliver SessionStopped deterministically before returning so callers (such as host shutdown)
        // never unsubscribe before the window receives the stop notification and clears the last frame.
        EmitStoppedOnceIfStarted(connection, reason);
    }

    private static void DescribeAssemblyFailure(AssemblyResult assembly, ActiveConnection connection,
        out string stopReason, out WebSocketCloseStatus closeStatus)
    {
        switch (assembly.Status)
        {
            case AssemblyStatus.TooBig:
                stopReason = "message_too_big";
                closeStatus = WebSocketCloseStatus.MessageTooBig;
                return;
            case AssemblyStatus.PeerClosed:
                stopReason = connection.StopReason ?? "peer_closed";
                break;
            case AssemblyStatus.IdleTimeout:
                stopReason = "network_timeout";
                break;
            case AssemblyStatus.Stopped:
                stopReason = connection.StopReason ?? "host_stopping";
                break;
            default:
                stopReason = connection.StopReason ?? "network_error";
                break;
        }

        closeStatus = WebSocketCloseStatus.NormalClosure;
    }

    private async Task ProcessBinaryFrameAsync(ActiveConnection connection, byte[] frameBuffer, int frameLength)
    {
        if (!IsActiveConnection(connection))
        {
            ArrayPool<byte>.Shared.Return(frameBuffer);
            return;
        }

        // A phone that never sent a screen.start text frame can still be detected from its first binary frame:
        // a media header of at least 32 bytes starting with the ASCII magic 'H','L', with big-endian width at
        // offsets [24..25] and height at [26..27]. Synthesize a default session description and announce it once.
        if (connection.Metadata is null && frameLength >= MinBinaryHeaderBytes &&
            frameBuffer[0] == (byte)'H' && frameBuffer[1] == (byte)'L')
        {
            var synthesized = new ScreenSessionMetadata(connection.DeviceId, connection.DeviceName,
                BinaryPrimitives.ReadUInt16BigEndian(frameBuffer.AsSpan(24, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(frameBuffer.AsSpan(26, 2)),
                DefaultFps, DefaultBitrate, false, DateTimeOffset.UtcNow);
            EmitStartedIfActive(connection, synthesized);
        }

        if (!IsActiveConnection(connection))
        {
            ArrayPool<byte>.Shared.Return(frameBuffer);
            return;
        }

        long recvUnixUs = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / 10;
        var handler = BinaryFrameReceived;
        if (handler is not null)
        {
            var packet = new ScreenInboundPacket(connection.DeviceId, frameBuffer, frameLength, recvUnixUs,
                (seq, recvTsUs, decodeUs, convertUs, droppedRender) =>
                    SendAckAsync(connection, seq, recvTsUs, decodeUs, convertUs, droppedRender));
            try
            {
                handler(packet);
            }
            catch (Exception)
            {
                // Observers must not leak the pooled buffer when they fail to take ownership of it.
                ArrayPool<byte>.Shared.Return(frameBuffer);
            }

            return;
        }

        // Headless mode (no UI attached): the hub itself closes the feedback loop so integration tests and
        // load runs complete the ACK round trip without a rendering surface.
        if (frameLength >= 8)
        {
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(frameBuffer.AsSpan(4, 4));
            ArrayPool<byte>.Shared.Return(frameBuffer);
            await SendAckAsync(connection, seq, recvUnixUs, 0, 0, false);
            return;
        }

        ArrayPool<byte>.Shared.Return(frameBuffer);
    }

    private void DispatchTextMessage(ActiveConnection connection, byte[] payload, int length)
    {
        try
        {
            using var document = JsonDocument.Parse(payload.AsMemory(0, length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (typeElement.GetString())
            {
                case "screen.start":
                    var metadata = new ScreenSessionMetadata(connection.DeviceId, connection.DeviceName,
                        ReadInt32(root, "width", DefaultWidth),
                        ReadInt32(root, "height", DefaultHeight),
                        ReadInt32(root, "fps", DefaultFps),
                        ReadInt32(root, "bitrate", DefaultBitrate),
                        ReadBoolean(root, "tsvc", false),
                        DateTimeOffset.UtcNow,
                        ReadInt32(root, "displayWidth", 0),
                        ReadInt32(root, "displayHeight", 0));
                    EmitStartedIfActive(connection, metadata);
                    break;
                case "screen.privacy":
                    if (IsActiveConnection(connection) && TryReadBoolean(root, "masked", out var masked))
                    {
                        RaisePrivacyMaskChanged(connection.DeviceId, masked);
                    }

                    break;
                case "screen.stop":
                    connection.StopReason = ReadString(root, "reason", "peer_stopped");
                    break;
                default:
                    break;
            }
        }
        catch (JsonException)
        {
            // Malformed control frames are ignored; the media session itself stays alive.
        }
    }

    private static async Task ReplaceSessionSocketCleanupAsync(ActiveConnection replaced)
    {
        try
        {
            await SendJsonAsync(replaced, new { type = "screen.stop", reason = "replaced_by_new_session" },
                TimeSpan.FromSeconds(2));
            await replaced.TryCloseOutputOnceAsync(WebSocketCloseStatus.NormalClosure, "replaced_by_new_session",
                TimeSpan.FromSeconds(2));
            replaced.CancelReceive();
        }
        catch (Exception)
        {
        }
    }

    private bool IsActiveConnection(ActiveConnection connection)
    {
        lock (_gate)
        {
            return ReferenceEquals(_active, connection) && !connection.StoppedRaised;
        }
    }

    private void EmitStartedIfActive(ActiveConnection connection, ScreenSessionMetadata metadata)
    {
        lock (_eventOrderGate)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_active, connection) || connection.StoppedRaised)
                {
                    return;
                }

                connection.Metadata = metadata;
                connection.StartedRaised = true;
            }

            RaiseSessionStarted(metadata);
        }
    }

    private void EmitStoppedOnceIfStarted(ActiveConnection connection, string reason)
    {
        lock (_eventOrderGate)
        {
            bool shouldEmit;
            lock (_gate)
            {
                if (connection.StoppedRaised)
                {
                    return;
                }

                connection.StoppedRaised = true;
                shouldEmit = connection.StartedRaised;
            }

            if (shouldEmit)
            {
                RaiseSessionStopped(connection.DeviceId, reason);
            }
        }
    }

    private Task<bool> SendAckAsync(ActiveConnection connection, uint seq, long recvTsUs, long decodeUs,
        long convertUs, bool droppedRender) =>
        SendJsonAsync(connection,
            new { type = "screen.ack", seq, recvTsUs, decodeUs, convertUs, droppedRender },
            TimeSpan.FromSeconds(2));

    private static async Task<bool> SendJsonAsync(ActiveConnection connection, object payload, TimeSpan timeout)
    {
        var lockTaken = false;
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            await connection.SendLock.WaitAsync(timeoutCts.Token);
            lockTaken = true;
            if (connection.Socket.State != WebSocketState.Open)
            {
                return false;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            await connection.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeoutCts.Token);
            return true;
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
                try
                {
                    connection.SendLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task<ReceiveChunk> ReceiveChunkAsync(ActiveConnection connection, byte[] buffer,
        TimeSpan idleTimeout, CancellationToken hostStoppingToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(connection.ReceiveCts.Token,
            hostStoppingToken);
        idleCts.CancelAfter(idleTimeout);
        try
        {
            var result = await connection.Socket.ReceiveAsync(buffer, idleCts.Token);
            return new ReceiveChunk(result, TimedOut: false, Stopped: false, TransportFailed: false);
        }
        catch (OperationCanceledException) when (connection.ReceiveCts.IsCancellationRequested ||
            hostStoppingToken.IsCancellationRequested)
        {
            return new ReceiveChunk(null, TimedOut: false, Stopped: true, TransportFailed: false);
        }
        catch (OperationCanceledException)
        {
            return new ReceiveChunk(null, TimedOut: true, Stopped: false, TransportFailed: false);
        }
        catch (Exception error) when (error is WebSocketException or ObjectDisposedException or
            InvalidOperationException)
        {
            return new ReceiveChunk(null, TimedOut: false, Stopped: false, TransportFailed: true);
        }
    }

    private async Task<AssemblyResult> AssembleMessageAsync(ActiveConnection connection, byte[] scratch,
        WebSocketReceiveResult first, int maxBytes, TimeSpan idleTimeout, CancellationToken hostStoppingToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        int length = 0;
        var status = AssemblyStatus.Completed;

        if (!TryAppendChunk(ref buffer, ref length, scratch, first.Count, maxBytes))
        {
            status = AssemblyStatus.TooBig;
        }

        var current = first;
        while (status == AssemblyStatus.Completed && !current.EndOfMessage)
        {
            var chunk = await ReceiveChunkAsync(connection, scratch, idleTimeout, hostStoppingToken);
            if (chunk.Stopped)
            {
                status = AssemblyStatus.Stopped;
                break;
            }

            if (chunk.TimedOut)
            {
                status = AssemblyStatus.IdleTimeout;
                break;
            }

            if (chunk.TransportFailed || chunk.Result is null)
            {
                status = AssemblyStatus.TransportError;
                break;
            }

            current = chunk.Result;
            if (current.MessageType == WebSocketMessageType.Close)
            {
                status = AssemblyStatus.PeerClosed;
                break;
            }

            if (!TryAppendChunk(ref buffer, ref length, scratch, current.Count, maxBytes))
            {
                status = AssemblyStatus.TooBig;
                break;
            }
        }

        if (status == AssemblyStatus.Completed)
        {
            return new AssemblyResult(AssemblyStatus.Completed, buffer, length);
        }

        ArrayPool<byte>.Shared.Return(buffer);
        return new AssemblyResult(status, null, 0);
    }

    private static bool TryAppendChunk(ref byte[] buffer, ref int length, byte[] scratch, int count, int maxBytes)
    {
        int required = length + count;
        if (required > maxBytes)
        {
            return false;
        }

        if (required > buffer.Length)
        {
            var bigger = ArrayPool<byte>.Shared.Rent(required);
            Buffer.BlockCopy(buffer, 0, bigger, 0, length);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = bigger;
        }

        Buffer.BlockCopy(scratch, 0, buffer, length, count);
        length = required;
        return true;
    }

    private static int ReadInt32(JsonElement root, string name, int fallback)
    {
        if (root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out var value))
        {
            return value;
        }

        return fallback;
    }

    private static bool ReadBoolean(JsonElement root, string name, bool fallback)
    {
        if (root.TryGetProperty(name, out var element))
        {
            if (element.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (element.ValueKind == JsonValueKind.False)
            {
                return false;
            }
        }

        return fallback;
    }

    private static bool TryReadBoolean(JsonElement root, string name, out bool value)
    {
        if (root.TryGetProperty(name, out var element))
        {
            if (element.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }

            if (element.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }
        }

        value = false;
        return false;
    }

    private static string ReadString(JsonElement root, string name, string fallback)
    {
        if (root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return fallback;
    }

    private void RaiseSessionStarted(ScreenSessionMetadata metadata)
    {
        try
        {
            SessionStarted?.Invoke(metadata);
        }
        catch (Exception)
        {
            // Observers must not break media-plane bookkeeping.
        }
    }

    private void RaisePrivacyMaskChanged(string deviceId, bool masked)
    {
        try
        {
            PrivacyMaskChanged?.Invoke(deviceId, masked);
        }
        catch (Exception)
        {
            // Observers must not break media-plane bookkeeping.
        }
    }

    private void RaiseSessionStopped(string deviceId, string reason)
    {
        try
        {
            SessionStopped?.Invoke(deviceId, reason);
        }
        catch (Exception)
        {
            // Observers must not break media-plane bookkeeping.
        }
    }

    private enum AssemblyStatus
    {
        Completed,
        PeerClosed,
        IdleTimeout,
        Stopped,
        TransportError,
        TooBig
    }

    private sealed record ReceiveChunk(WebSocketReceiveResult? Result, bool TimedOut, bool Stopped,
        bool TransportFailed);

    private sealed record AssemblyResult(AssemblyStatus Status, byte[]? Buffer, int Length);

    private sealed class ActiveConnection : IDisposable
    {
        private readonly object _closeGate = new();
        private volatile string? _stopReason;
        private Task? _closeTask;
        private int _disposed;

        public ActiveConnection(string deviceId, string deviceName, WebSocket socket)
        {
            DeviceId = deviceId;
            DeviceName = deviceName;
            Socket = socket;
        }

        public string DeviceId { get; }

        public string DeviceName { get; }

        public WebSocket Socket { get; }

        public bool StartedRaised { get; set; }

        public bool StoppedRaised { get; set; }

        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public CancellationTokenSource ReceiveCts { get; } = new();

        public ScreenSessionMetadata? Metadata { get; set; }

        public string? StopReason
        {
            get => _stopReason;
            set => _stopReason = value;
        }

        public void CancelReceive()
        {
            try
            {
                ReceiveCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public Task TryCloseOutputOnceAsync(WebSocketCloseStatus status, string description, TimeSpan timeout)
        {
            TaskCompletionSource? owner = null;
            Task closeTask;
            lock (_closeGate)
            {
                if (_closeTask is not null)
                {
                    return _closeTask;
                }

                owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closeTask = owner.Task;
                _closeTask = closeTask;
            }

            return ExecuteCloseOutputAsync(owner, status, description, timeout);
        }

        private async Task ExecuteCloseOutputAsync(TaskCompletionSource owner, WebSocketCloseStatus status,
            string description, TimeSpan timeout)
        {
            var lockTaken = false;
            try
            {
                using var timeoutCts = new CancellationTokenSource(timeout);
                await SendLock.WaitAsync(timeoutCts.Token);
                lockTaken = true;
                if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await Socket.CloseOutputAsync(status, SanitizeCloseDescription(description), timeoutCts.Token);
                }
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or
                ObjectDisposedException or InvalidOperationException or ArgumentException)
            {
            }
            finally
            {
                if (lockTaken)
                {
                    try
                    {
                        SendLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                owner.TrySetResult();
            }
        }

        private static string SanitizeCloseDescription(string? description)
        {
            if (string.IsNullOrEmpty(description))
            {
                return string.Empty;
            }

            // RFC 6455 limits WebSocket close reason payload to 123 UTF-8 bytes (125 total minus 2-byte status code).
            const int maxUtf8Bytes = 120;
            if (System.Text.Encoding.UTF8.GetByteCount(description) <= maxUtf8Bytes)
            {
                return description;
            }

            var sb = new System.Text.StringBuilder(description.Length);
            var byteCount = 0;
            foreach (var rune in description.EnumerateRunes())
            {
                var runeBytes = rune.Utf8SequenceLength;
                if (byteCount + runeBytes > maxUtf8Bytes)
                {
                    break;
                }

                sb.Append(rune.ToString());
                byteCount += runeBytes;
            }

            return sb.ToString();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancelReceive();
            Socket.Dispose();
            ReceiveCts.Dispose();
            SendLock.Dispose();
        }
    }
}
