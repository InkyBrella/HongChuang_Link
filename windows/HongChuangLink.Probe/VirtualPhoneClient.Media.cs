using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Media;

namespace HongChuangLink.Probe;

/// <summary>
/// H.264 投屏码流回放与流控实验统计报告，汇总输入访问单元总数、实际发出帧数、接收端累计确认帧数、
/// 发送端拥塞主动丢弃帧数（含 TSVC 非参考层卸载与队列积压卸载）、观测到的峰值在途未确认帧数，
/// 以及从帧封装到收到 screen.ack 的端到端延迟分位数（毫秒）。
/// </summary>
public sealed record StreamReplayReport(int TotalInputFrames, int SentFrames, int AckedFrames, int DroppedFrames,
    double LatencyMsP50, double LatencyMsP95, double LatencyMsP99, double MaxLatencyMs, IReadOnlyList<double> PerFrameLatencyMs,
    int MaxInFlightObserved = 0, int QueueDroppedFrames = 0, int TsvcDroppedFrames = 0);

public sealed partial class VirtualPhoneClient {
    /// <summary>
    /// 回放 Annex B H.264 裸流以复刻鸿蒙手机端实时屏幕镜像链路：
    /// 1. 申请单次即焚 wsTicket 升级至 WSS 媒体通道并发送 screen.start 控制信令；
    /// 2. 将切分后的 H.264 访问单元封装为 32 字节大端二进制媒体帧头（MediaFrameHeader + Annex B 负载，帧序号从 1 起）；
    /// 3. 当指定 bandwidthLimitKbps &gt; 0 时，启动独立于发送协程的本地回环 TCP 带宽瓶颈代理（虚拟线路序列化时钟 + 双向传播延迟），
    /// 真实复现下游 Wi-Fi/TCP 缓冲膨胀（Bufferbloat），并通过 ackWindowEnabled、queueDropEnabled 与 tsvcDropEnabled 独立控制
    /// 接收端 screen.ack 在途帧上限（默认 4 帧）、本地队列非关键帧主动卸载与 TSVC 非参考层丢弃，实现四组对照因果验证。
    /// </summary>
    public async Task<StreamReplayReport> StreamH264Async(ReadOnlyMemory<byte> annexBData, int fps = 30, int bandwidthLimitKbps = 0,
        bool ackWindowEnabled = true, int maxFrames = 180, ushort width = 720, ushort height = 1280, CancellationToken ct = default,
        bool? queueDropEnabled = null, int maxInFlight = 4, int oneWayPropagationMs = 15, bool? tsvcDropEnabled = null) {
        var units = MediaFoundationH264.SplitAccessUnits(annexBData.Span);
        if (units.Count == 0) throw new ArgumentException("No H.264 access units found in annexBData.", nameof(annexBData));
        int frameCount = Math.Min(maxFrames, units.Count);
        bool effectiveQueueDrop = queueDropEnabled ?? ackWindowEnabled;
        bool effectiveTsvcDrop = tsvcDropEnabled ?? ackWindowEnabled;
        int effectiveMaxInFlight = Math.Max(1, maxInFlight);

        var ticket = await IssueWsTicketAsync(ct);

        await using var bottleneckProxy = bandwidthLimitKbps > 0
            ? LoopbackBottleneckProxy.Start(_host, _port, bandwidthLimitKbps, oneWayPropagationMs)
            : null;
        string wsHost = bottleneckProxy is not null ? "127.0.0.1" : _host;
        int wsPort = bottleneckProxy?.Port ?? _port;

        using var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, cert, chain, _) => {
            if (cert is X509Certificate2 cert2) return ValidateServerCertificate(cert2, chain);
            if (cert is null) return false;
            using var wrapped = new X509Certificate2(cert);
            return ValidateServerCertificate(wrapped, chain);
        };
        await ws.ConnectAsync(new Uri($"wss://{wsHost}:{wsPort}/v1/media/screen?ticket={Uri.EscapeDataString(ticket)}"), ct);

        string startJson = JsonSerializer.Serialize(
            new { type = "screen.start", width = (int)width, height = (int)height, fps, bitrate = 4000000, tsvc = true });
        await ws.SendAsync(Encoding.UTF8.GetBytes(startJson), WebSocketMessageType.Text, true, ct);

        // 锁序与并发约定：inFlight 采用无锁并发字典记录在途帧生成时刻；queueLock 保护待发双端队列 queue、producerDone 与出队入在途原子切换；
        // latencyLock 独立保护延迟样本列表 latenciesMs；wakeLock 仅保护 wakeSender 单次释放，不与上述锁嵌套。
        var inFlight = new ConcurrentDictionary<uint, long>();
        object latencyLock = new(); List<double> latenciesMs = new();
        uint lastAckSeq = 0; bool anyAck = false;
        var queue = new LinkedList<(uint Seq, MediaFrameFlags Flags, byte[] Packet, long GenTick)>();
        object queueLock = new(); bool producerDone = false;
        int dropped = 0, queueDropped = 0, tsvcDropped = 0, sentFrames = 0, maxInFlightObserved = 0;
        using var wakeSender = new SemaphoreSlim(0, 1);
        object wakeLock = new();
        bool wakeDisposed = false;
        void SignalWake() {
            lock (wakeLock) {
                if (!wakeDisposed && wakeSender.CurrentCount == 0) {
                    try { wakeSender.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        // 独立接收协程：持续消费桌面端解码渲染后回传的 screen.ack 累计确认帧序号，回收在途窗口配额并记录端到端确认延迟。
        async Task ReceiveAcksAsync(CancellationToken token) {
            var buffer = new byte[8192];
            while (ws.State == WebSocketState.Open) {
                int total = 0; WebSocketReceiveResult result;
                try {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    total = result.Count;
                    while (!result.EndOfMessage) {
                        int remaining = buffer.Length - total;
                        if (remaining <= 0) {
                            var drain = new byte[4096];
                            result = await ws.ReceiveAsync(new ArraySegment<byte>(drain), token);
                            continue;
                        }
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, total, remaining), token);
                        total += result.Count;
                    }
                } catch (OperationCanceledException) { break; } catch (WebSocketException) { break; } catch (ObjectDisposedException) { break; }
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) continue;
                uint ackSeq;
                try {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, total));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("type", out var typeEl) && typeEl.GetString() == "screen.ack" &&
                        root.TryGetProperty("seq", out var seqEl)) ackSeq = seqEl.GetUInt32();
                    else continue;
                } catch (JsonException) { continue; }
                if (anyAck && ackSeq <= lastAckSeq) continue;
                anyAck = true; lastAckSeq = ackSeq;
                long nowTick = Stopwatch.GetTimestamp();
                bool freedAny = false;
                foreach (uint key in inFlight.Keys) {
                    if (key <= ackSeq && inFlight.TryRemove(key, out long genTick)) {
                        freedAny = true;
                        lock (latencyLock) latenciesMs.Add((nowTick - genTick) * 1000.0 / Stopwatch.Frequency);
                    }
                }
                if (freedAny) SignalWake();
            }
            SignalWake();
        }

        using var receiverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var senderCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ackTask = Task.Run(() => ReceiveAcksAsync(receiverCts.Token), CancellationToken.None);

        // 发送协程：不再在发送循环内睡眠模拟带宽（带宽瓶颈由独立的 LoopbackBottleneckProxy 施加于底层 TCP 字节流）。
        // 启用 ackWindowEnabled 时将在途未确认帧严格约束在 effectiveMaxInFlight（默认 4 帧）以内，
        // 从而把下游链路拥塞背压真实反传至本地队列与采集层；未启用时则直接排空本地队列写入底层套接字。
        var senderTask = Task.Run(async () => {
            var sendToken = senderCts.Token;
            long stallStart = 0;
            while (true) {
                (uint Seq, MediaFrameFlags Flags, byte[] Packet, long GenTick) item = (0u, MediaFrameFlags.None, Array.Empty<byte>(), 0L); bool have = false;
                lock (queueLock) {
                    if (queue.Count > 0 && (!ackWindowEnabled || inFlight.Count < effectiveMaxInFlight)) {
                        item = queue.First!.Value;
                        queue.RemoveFirst();
                        inFlight[item.Seq] = item.GenTick;
                        RecordMaxInFlight(inFlight.Count, ref maxInFlightObserved);
                        have = true;
                    }
                }
                if (!have) {
                    lock (queueLock) { if (producerDone && queue.Count == 0) break; }
                    long now = Stopwatch.GetTimestamp();
                    if (stallStart == 0) stallStart = now;
                    else if ((now - stallStart) * 1000.0 / Stopwatch.Frequency > 5000) break;
                    await wakeSender.WaitAsync(50, sendToken);
                    continue;
                }
                stallStart = 0;
                try {
                    await ws.SendAsync(new ArraySegment<byte>(item.Packet), WebSocketMessageType.Binary, true, sendToken);
                    sentFrames++;
                } catch (Exception) {
                    inFlight.TryRemove(item.Seq, out _);
                    throw;
                }
            }
        }, CancellationToken.None);

        try {
            // 采集编码节拍模拟：按设定 fps 恒定间隔产出 32 字节大端头封装数据包（帧序号从 1 起始，符合 protocol/media.md）。
            // (1) 开启 ACK 窗口时：在途帧达到 effectiveMaxInFlight - 1（默认 3 帧）时主动卸载 H.264 非参考增强层帧（nal_ref_idc == 0）；
            // (2) 开启本地队列卸载时：待发队列超过 2 帧或（在 ACK 窗口开启下）最早在途帧超时 300ms 时，剔除队列内非关键帧，保全 IDR 关键帧。
            long intervalTicks = (long)(Stopwatch.Frequency / Math.Max(1.0, fps));
            long producerStart = Stopwatch.GetTimestamp();
            int tsvcDropThreshold = Math.Max(1, effectiveMaxInFlight - 1);
            for (int i = 0; i < frameCount; i++) {
                long target = producerStart + i * intervalTicks;
                long nowTs = Stopwatch.GetTimestamp();
                if (nowTs < target) await Task.Delay(TimeSpan.FromMilliseconds((target - nowTs) * 1000.0 / Stopwatch.Frequency), ct);
                byte[] au = units[i];
                MediaFrameFlags flags = ClassifyFrameFlags(au);
                bool droppable = flags.HasFlag(MediaFrameFlags.Droppable);
                uint seq = (uint)(i + 1);
                long genTick = Stopwatch.GetTimestamp();
                long captureUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
                byte[] packet = new MediaFrameHeader {
                    Version = MediaFrameHeader.CurrentVersion, Flags = flags, Seq = seq,
                    CaptureTsUs = captureUs, EncodeDoneTsUs = captureUs + 2000,
                    Width = width, Height = height, Rotation = 0,
                    TemporalLayer = droppable ? (byte)1 : (byte)0, DegradationLevel = 0
                }.ToPacket(au);
                if (!ackWindowEnabled && !effectiveQueueDrop && !effectiveTsvcDrop) {
                    lock (queueLock) queue.AddLast((seq, flags, packet, genTick));
                    SignalWake();
                    continue;
                }
                lock (queueLock) {
                    if (effectiveTsvcDrop && inFlight.Count >= tsvcDropThreshold && droppable) {
                        dropped++;
                        tsvcDropped++;
                        continue;
                    }
                    if (effectiveQueueDrop) {
                        bool agedOut = false;
                        if (ackWindowEnabled && inFlight.Count > 0) {
                            long oldestGen = long.MaxValue;
                            foreach (long v in inFlight.Values) if (v < oldestGen) oldestGen = v;
                            agedOut = (Stopwatch.GetTimestamp() - oldestGen) * 1000.0 / Stopwatch.Frequency > 300;
                        }
                        if (queue.Count > 2 || agedOut) {
                            for (var node = queue.First; node != null; ) {
                                var next = node.Next;
                                if (!node.Value.Flags.HasFlag(MediaFrameFlags.KeyFrame)) {
                                    queue.Remove(node);
                                    dropped++;
                                    queueDropped++;
                                }
                                node = next;
                            }
                        }
                    }
                    queue.AddLast((seq, flags, packet, genTick));
                }
                SignalWake();
            }
            lock (queueLock) producerDone = true;
            SignalWake();

            await senderTask;
            lock (queueLock) { dropped += queue.Count; queueDropped += queue.Count; queue.Clear(); }

            var ackDeadline = Stopwatch.StartNew();
            while (!inFlight.IsEmpty && ackDeadline.ElapsedMilliseconds < 12000) await Task.Delay(20, ct);

            string stopJson = JsonSerializer.Serialize(new { type = "screen.stop", reason = "stream_completed" });
            try {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(Encoding.UTF8.GetBytes(stopJson), WebSocketMessageType.Text, true, CancellationToken.None);
            } catch (WebSocketException) { }
            receiverCts.Cancel();
            await ackTask;
            try {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "stream_completed", CancellationToken.None);
            } catch (WebSocketException) { }
        } finally {
            lock (queueLock) producerDone = true;
            senderCts.Cancel();
            receiverCts.Cancel();
            SignalWake();
            try { await senderTask; } catch (Exception) { }
            try { await ackTask; } catch (Exception) { }
            lock (wakeLock) wakeDisposed = true;
        }

        double[] ordered;
        lock (latencyLock) { ordered = new double[latenciesMs.Count]; latenciesMs.CopyTo(ordered); }
        Array.Sort(ordered);
        return new StreamReplayReport(frameCount, sentFrames, ordered.Length, dropped,
            Percentile(ordered, 50), Percentile(ordered, 95), Percentile(ordered, 99),
            ordered.Length > 0 ? ordered[^1] : 0, latenciesMs,
            Volatile.Read(ref maxInFlightObserved), queueDropped, tsvcDropped);
    }

    private static void RecordMaxInFlight(int current, ref int maxObserved) {
        while (true) {
            int prev = Volatile.Read(ref maxObserved);
            if (current <= prev) return;
            if (Interlocked.CompareExchange(ref maxObserved, current, prev) == prev) return;
        }
    }

    private static double Percentile(double[] sorted, double percentile) {
        if (sorted.Length == 0) return 0;
        double rank = Math.Clamp(percentile / 100.0, 0.0, 1.0) * (sorted.Length - 1);
        int low = (int)Math.Floor(rank);
        int high = (int)Math.Ceiling(rank);
        return low == high ? sorted[low] : sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
    }

    // 检查单字节 H.264 NALU 头部：低 5 位为 nal_unit_type（1..5 为 VCL 切片，5=IDR 关键帧，7=SPS，8=PPS），
    // 第 5..6 位为 nal_ref_idc（0 表示非参考帧，可安全丢弃而不破坏后续参考链）。
    private static void InspectNalu(byte b, ref bool hasKey, ref bool hasConfig, ref bool hasVcl, ref bool allVclNonReference) {
        int type = b & 0x1F;
        if (type == 5) hasKey = true;
        if (type == 7 || type == 8) hasConfig = true;
        if (type >= 1 && type <= 5) {
            hasVcl = true;
            if ((b & 0x60) != 0) allVclNonReference = false;
        }
    }

    // 严格依据 H.264 码流 NALU 语义提取帧级标志：仅当访问单元包含 VCL 切片、非 IDR 关键帧且全部 VCL 均满足 nal_ref_idc == 0 时
    // 标记为可丢弃（Droppable），绝不按帧序奇偶盲目破坏有参考关系的基准层 P 帧。
    public static MediaFrameFlags ClassifyFrameFlags(ReadOnlySpan<byte> au) {
        bool hasKey = false, hasConfig = false, hasVcl = false, allVclNonReference = true;
        int i = 0;
        while (i + 3 < au.Length) {
            if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1) { InspectNalu(au[i + 3], ref hasKey, ref hasConfig, ref hasVcl, ref allVclNonReference); i += 4; }
            else if (i + 4 < au.Length && au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 0 && au[i + 3] == 1) { InspectNalu(au[i + 4], ref hasKey, ref hasConfig, ref hasVcl, ref allVclNonReference); i += 5; }
            else i++;
        }
        MediaFrameFlags flags = 0;
        if (hasKey) flags |= MediaFrameFlags.KeyFrame;
        if (hasConfig) flags |= MediaFrameFlags.CodecConfig;
        if (!hasKey && !hasConfig && hasVcl && allVclNonReference) flags |= MediaFrameFlags.Droppable;
        return flags;
    }
}
