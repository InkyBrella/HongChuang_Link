using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using HongChuangLink.Media;
using HongChuangLink.Probe;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// P4 32 字节大端媒体帧头编解码、流式 Media Foundation H.264 解码与 SIMD NV12 转 BGRA 转换、
/// 跨平面传输令牌桶限流器以及虚拟手机客户端全链路传输与滑动确认窗口集成测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P4MediaAndVirtualPhoneTests
{
    /// <summary>
    /// 运行 P4 媒体帧头、流式解码色彩转换、传输限流及虚拟手机端到端投屏与文件传输测试。
    /// </summary>
    [Fact]
    public async Task MediaHeaderStreamingDecoderTrafficLimiterAndVirtualPhoneEndToEndAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行 P4 媒体管线与虚拟手机集成内部测试流程。
    /// </summary>
    internal static async Task RunAsync(CancellationToken token = default)
    {
        VerifyMediaFrameHeader();
        if (OperatingSystem.IsWindows())
        {
            VerifyStreamingDecoder();
        }

        await VerifyTransferTrafficLimiterAsync(token);
        await RunVirtualPhoneEndToEndAsync(token);

        var mfNote = OperatingSystem.IsWindows()
            ? "streaming MF H.264 + SIMD NV12->BGRA"
            : "Windows-only MF H.264 skipped on non-Windows";
        Console.WriteLine($"PASS: P4 32-byte media header, {mfNote}, cross-plane token bucket, virtual-phone G7 client, and ACK window.");
    }

    /// <summary>
    /// 验证 32 字节大端 <see cref="MediaFrameHeader"/> 的序列化布局、完整往返解析以及非法魔数/版本号/短包拒绝逻辑。
    /// </summary>
    private static void VerifyMediaFrameHeader()
    {
        var header = new MediaFrameHeader
        {
            Version = 1, Flags = MediaFrameFlags.KeyFrame | MediaFrameFlags.CodecConfig, Seq = 0x12345678u,
            CaptureTsUs = 1000001L, EncodeDoneTsUs = 1002500L, Width = 720, Height = 1280, Rotation = 90,
            TemporalLayer = 0, DegradationLevel = 2
        };
        var packet = header.ToPacket([0, 0, 1, 0x65]);
        Assert(packet.Length == 36, "The packet must be the 32-byte header followed by the 4-byte payload.");
        Assert(packet[0] == (byte)'H' && packet[1] == (byte)'L', "The packet must start with the big-endian magic bytes 'HL'.");
        Assert(BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4, 4)) == 0x12345678u, "The sequence number must round-trip big-endian at offset 4.");
        Assert(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(24, 2)) == 720, "The width must round-trip big-endian at offset 24.");
        Assert(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(26, 2)) == 1280, "The height must round-trip big-endian at offset 26.");
        Assert(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(28, 2)) == 90, "The rotation must round-trip big-endian at offset 28.");
        Assert(packet[31] == 2, "The degradation level must land in the final header byte at offset 31.");
        Assert(MediaFrameHeader.TryParse(packet, out var parsed, out var payload) && parsed == header, "TryParse must rebuild a header equal to the original.");
        Assert(payload.Length == 4 && payload[0] == 0 && payload[1] == 0 && payload[2] == 1 && payload[3] == 0x65, "TryParse must expose exactly the payload bytes that follow the header.");

        var badMagic = (byte[])packet.Clone();
        badMagic[0] = (byte)'X';
        Assert(!MediaFrameHeader.TryParse(badMagic, out _, out _), "A packet with a wrong magic prefix must be rejected.");
        var badVersion = (byte[])packet.Clone();
        badVersion[2] = 2;
        Assert(!MediaFrameHeader.TryParse(badVersion, out _, out _), "A packet with an unknown header version must be rejected.");
        Assert(!MediaFrameHeader.TryParse(packet.AsSpan(0, 31), out _, out _), "A 31-byte buffer is shorter than the header and must be rejected.");
    }

    /// <summary>
    /// 验证 Windows 平台流式 H.264 解码器连续访问单元解码、NV12 转不透明 BGRA 像素转换及 <c>Reset</c> 重置恢复。
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void VerifyStreamingDecoder()
    {
        using var decoder = new StreamingH264Decoder();
        byte[]? nv12 = null;
        Assert(decoder.TryDecode(H264DecoderTests.RedAccessUnit(), 0, ref nv12, out var red, out _), "The first access unit must decode into an NV12 frame.");
        Assert(red.Width == 64 && red.Height == 64, "The red frame must decode to 64x64.");
        Assert(decoder.TryDecode(H264DecoderTests.BlueAccessUnit(), 33333, ref nv12, out var blue, out _), "The second access unit must decode into an NV12 frame.");
        Assert(blue.Width == 64 && blue.Height == 64, "The blue frame must decode to 64x64.");

        var bgra = new byte[blue.Width * blue.Height * 4];
        Nv12ToBgraConverter.Convert(blue.Buffer.AsSpan(0, blue.ByteLength), blue.Width, blue.Height, bgra, out _);
        var opaque = true;
        var colored = false;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            opaque &= bgra[i + 3] == 255;
            colored |= bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0;
        }
        Assert(opaque, "Every converted pixel must carry an opaque alpha channel of 255.");
        Assert(colored, "The converted BGRA frame must contain non-black pixels.");

        decoder.Reset();
        Assert(decoder.TryDecode(H264DecoderTests.RedAccessUnit(), 66666, ref nv12, out var replay, out _), "Decoding must keep working after Reset.");
        Assert(replay.Width == 64 && replay.Height == 64, "The post-reset frame must still decode to 64x64.");
    }

    /// <summary>
    /// 验证跨平面传输令牌桶限流器在无投屏会话时零延迟放行、投屏活跃时按设定速率节流及会话结束后自动解除节流。
    /// </summary>
    private static async Task VerifyTransferTrafficLimiterAsync(CancellationToken token)
    {
        var limiter = new TransferTrafficLimiter();
        var unthrottled = Stopwatch.StartNew();
        await limiter.ConsumeAsync(1024 * 1024, token);
        unthrottled.Stop();
        Assert(unthrottled.ElapsedMilliseconds < 500, "Consuming without an active screen session must complete immediately.");

        limiter.Configure(true, 512 * 1024);
        limiter.BeginScreenSession();
        var throttled = Stopwatch.StartNew();
        await limiter.ConsumeAsync(256 * 1024, token);
        await limiter.ConsumeAsync(256 * 1024, token);
        await limiter.ConsumeAsync(256 * 1024, token);
        throttled.Stop();
        Assert(throttled.ElapsedMilliseconds >= 100, $"Three 256 KiB blocks at 512 KiB/s must take at least 100 ms but took {throttled.ElapsedMilliseconds} ms.");

        limiter.EndScreenSession();
        Assert(!limiter.IsThrottlingActive, "Ending the last screen session must clear IsThrottlingActive.");
    }

    /// <summary>
    /// 启动持久化宿主并驱动 <see cref="VirtualPhoneClient"/> 完成扫码配对、非对称会话鉴权、幂等消息、上下行文件传输、诊断端点及带确认窗口的 H.264 投屏流验证。
    /// </summary>
    private static async Task RunVirtualPhoneEndToEndAsync(CancellationToken token)
    {
        var root = CreateTempDir();
        try
        {
            var stateDir = Path.Combine(root, "state");
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, preferHardwareRoot: false);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            var pairing = new PairingSession { RequireOperatorApproval = false };
            var context = new HostContext
            {
                Identity = identity, DeviceName = "P4 集成测试电脑", Devices = devices,
                PairRequests = new PairRequestStore(), Control = new ControlChannelHub(),
                Shares = shares, StorageRoot = root, Messages = new MessageStore(Path.Combine(root, "messages")),
                Pairing = pairing
            };

            var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context);
            try
            {
                await app.StartAsync(token);
                var origin = new Uri(app.Urls.Single());
                using var vphone = VirtualPhoneClient.CreateNew("127.0.0.1", origin.Port, identity.CaDerBase64, identity.ServerPublicKeyPin);

                var invitation = pairing.Issue(origin.ToString(), identity.CaDerBase64, identity.ServerPublicKeyPin)
                    ?? throw new InvalidOperationException("Issuing the QR invitation failed.");
                string qrToken;
                using (var document = JsonDocument.Parse(invitation))
                {
                    qrToken = document.RootElement.GetProperty("token").GetString()
                        ?? throw new InvalidOperationException("The QR invitation carries no token.");
                }

                await vphone.PairWithQrTokenAsync(qrToken, ct: token);
                await vphone.AuthenticateSessionAsync(token);

                var (status, _, duplicate) = await vphone.SendMessageAsync("Hello from G7 VirtualPhone, P4", requestId: "req_p4_001", ct: token);
                Assert(status == 201 && !duplicate, "A fresh message must be accepted with status 201.");
                var (repeatStatus, _, repeatDuplicate) = await vphone.SendMessageAsync("Hello from G7 VirtualPhone, P4", requestId: "req_p4_001", ct: token);
                Assert(repeatStatus == 200 && repeatDuplicate, "Replaying the same request id must return 200 with duplicate == true.");

                var uploadPayload = RandomNumberGenerator.GetBytes(200 * 1024);
                var uploadPath = Path.Combine(root, "p4-upload.bin");
                await File.WriteAllBytesAsync(uploadPath, uploadPayload, token);
                await vphone.UploadFileAsync(uploadPath, token);
                var inboxPath = Path.Combine(root, "inbox", "p4-upload.bin");
                Assert(File.Exists(inboxPath) && (await File.ReadAllBytesAsync(inboxPath, token)).SequenceEqual(uploadPayload), "The uploaded file must land in {storageRoot}/inbox byte-identical to the source.");

                var offerPayload = RandomNumberGenerator.GetBytes(150 * 1024);
                var offerPath = Path.Combine(root, "p4-offer.bin");
                await File.WriteAllBytesAsync(offerPath, offerPayload, token);
                await shares.PublishAsync(offerPath, token);
                var downloadedPath = Path.Combine(root, "p4-offer-downloaded.bin");
                await vphone.DownloadActiveOfferAsync(downloadedPath, token);
                Assert((await File.ReadAllBytesAsync(downloadedPath, token)).SequenceEqual(offerPayload), "The downloaded offer must be byte-identical to the published file.");

                await VerifyDiagnosticsEndpointsAsync(origin, identity, vphone, token);

                using var annexB = new MemoryStream();
                for (var i = 0; i < 12; i++)
                {
                    annexB.Write(i % 2 == 0 ? H264DecoderTests.RedAccessUnit() : H264DecoderTests.BlueAccessUnit());
                }
                var report = await vphone.StreamH264Async(annexB.ToArray(), fps: 60, bandwidthLimitKbps: 0, ackWindowEnabled: true, maxFrames: 12, ct: token);
                Assert(report.SentFrames > 0, "The screen stream must send at least one frame.");
                Assert(report.AckedFrames == report.SentFrames, $"The ack window must confirm every sent frame (sent {report.SentFrames}, acked {report.AckedFrames}).");

                var settle = Stopwatch.StartNew();
                while (context.TrafficLimiter.ActiveScreenSessions != 0 && settle.ElapsedMilliseconds < 5000)
                {
                    await Task.Delay(20, token);
                }
                Assert(context.TrafficLimiter.ActiveScreenSessions == 0, "The screen session must be unregistered from the traffic limiter once the stream ends.");
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    /// 验证媒体节流与吞吐诊断端点对未授权请求的 401 拦截及对有效会话令牌的正常响应。
    /// </summary>
    private static async Task VerifyDiagnosticsEndpointsAsync(Uri origin, ProbeIdentity identity, VirtualPhoneClient vphone, CancellationToken token)
    {
        using var client = new HttpClient(CreateHandler(identity.Authority));
        var mediaThrottle = new Uri(origin, "/v1/diagnostics/media-throttle");
        var throughputSink = new Uri(origin, "/v1/diagnostics/throughput-sink");
        var throughputSource = new Uri(origin, "/v1/diagnostics/throughput-source?bytes=65536");

        Assert((await client.PostAsync(mediaThrottle, new StringContent("{}", Encoding.UTF8, "application/json"), token)).StatusCode == HttpStatusCode.Unauthorized, "media-throttle without a token must return 401.");
        Assert((await client.PostAsync(throughputSink, new ByteArrayContent(new byte[64 * 1024]), token)).StatusCode == HttpStatusCode.Unauthorized, "throughput-sink without a token must return 401.");
        Assert((await client.GetAsync(throughputSource, token)).StatusCode == HttpStatusCode.Unauthorized, "throughput-source without a token must return 401.");

        var sessionToken = vphone.SessionToken ?? throw new InvalidOperationException("The virtual phone has no session token.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
        // BuildForPersistent disables remote mutation of the global cross-plane traffic limiter (returns 403).
        Assert((await client.PostAsync(mediaThrottle, new StringContent("{}", Encoding.UTF8, "application/json"), token)).StatusCode == HttpStatusCode.Forbidden, "media-throttle must reject remote paired phones with 403 in persistent host.");
        Assert((await client.PostAsync(throughputSink, new ByteArrayContent(new byte[64 * 1024]), token)).StatusCode == HttpStatusCode.OK, "throughput-sink with a session token must return 200.");
        using var sourced = await client.GetAsync(throughputSource, token);
        Assert(sourced.StatusCode == HttpStatusCode.OK && (await sourced.Content.ReadAsByteArrayAsync(token)).Length == 65536, "throughput-source with a session token must return 200 with the requested 64 KiB.");
    }

    /// <summary>
    /// 验证媒体帧标志分类严格遵循 H.264 nal_ref_idc 语义（绝不按奇偶帧序盲丢参考 P 帧），
    /// 并通过独立回环 TCP 瓶颈代理进行三组消融因果回归：验证仅本地队列丢帧无法阻止下游缓冲膨胀，
    /// 而开启接收端 ACK 窗口时峰值在途帧被钳位在 4 帧以内且 P95 延迟大幅下降，帧序号从 1 起。
    /// </summary>
    [Fact]
    public async Task DecoupledBottleneckAckWindowCausalityAndFrameClassificationAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = cts.Token;

        // 1. 验证 ClassifyFrameFlags 严格按 nal_ref_idc 分类，不盲目把参考 P 帧判为 Droppable。
        var idrFlags = VirtualPhoneClient.ClassifyFrameFlags(H264DecoderTests.RedAccessUnit());
        Assert(idrFlags.HasFlag(MediaFrameFlags.KeyFrame) && !idrFlags.HasFlag(MediaFrameFlags.Droppable),
            "IDR access unit must be classified as KeyFrame and never Droppable.");

        var refNonIdr = Convert.FromHexString("000000010910000001419A0218F1C00040F63800087949C9C9D75D75E0");
        var refFlags = VirtualPhoneClient.ClassifyFrameFlags(refNonIdr);
        Assert(!refFlags.HasFlag(MediaFrameFlags.KeyFrame) && !refFlags.HasFlag(MediaFrameFlags.Droppable),
            "Reference non-IDR slice (nal_ref_idc=2) must NOT be marked Droppable.");

        var nonRefNonIdr = Convert.FromHexString("000000010910000001019A0218F1C00040F63800087949C9C9D75D75E0");
        var nonRefFlags = VirtualPhoneClient.ClassifyFrameFlags(nonRefNonIdr);
        Assert(!nonRefFlags.HasFlag(MediaFrameFlags.KeyFrame) && nonRefFlags.HasFlag(MediaFrameFlags.Droppable),
            "Non-reference non-IDR slice (nal_ref_idc=0) must be marked Droppable.");

        // 2. 启动宿主，通过独立 TCP 2 Mbps 瓶颈代理做三组消融回归（45 帧高码率流，快速且确定性）。
        var root = CreateTempDir();
        try
        {
            var stateDir = Path.Combine(root, "state");
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, preferHardwareRoot: false);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            var pairing = new PairingSession { RequireOperatorApproval = false };
            var context = new HostContext
            {
                Identity = identity, DeviceName = "E8 因果回归宿主", Devices = devices,
                PairRequests = new PairRequestStore(), Control = new ControlChannelHub(),
                Shares = shares, StorageRoot = root, Messages = new MessageStore(Path.Combine(root, "messages")),
                Pairing = pairing
            };

            uint firstObservedSeq = 0;
            context.ScreenMedia.BinaryFrameReceived += packet =>
            {
                try
                {
                    if (packet.Length >= 8)
                    {
                        var seq = BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(4, 4));
                        if (firstObservedSeq == 0)
                        {
                            firstObservedSeq = seq;
                        }

                        _ = packet.SendAckAsync(seq, packet.RecvUnixUs, 0, 0, false);
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(packet.Buffer);
                }
            };

            var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context);
            try
            {
                await app.StartAsync(token);
                var origin = new Uri(app.Urls.Single());
                using var vphone = VirtualPhoneClient.CreateNew("127.0.0.1", origin.Port, identity.CaDerBase64, identity.ServerPublicKeyPin);

                var invitation = pairing.Issue(origin.ToString(), identity.CaDerBase64, identity.ServerPublicKeyPin)!;
                string qrToken;
                using (var doc = JsonDocument.Parse(invitation))
                {
                    qrToken = doc.RootElement.GetProperty("token").GetString()!;
                }

                await vphone.PairWithQrTokenAsync(qrToken, ct: token);
                await vphone.AuthenticateSessionAsync(token);

                using var ms = new MemoryStream();
                var filler = new byte[14500];
                Array.Fill(filler, (byte)0xFF);
                filler[0] = 0; filler[1] = 0; filler[2] = 0; filler[3] = 1; filler[4] = 0x0C; filler[^1] = 0x80;
                var aud = Convert.FromHexString("000000010910");
                var idrHeader = Convert.FromHexString("000000010910000000016742C00ADC426C0440000003004000000F03C489E00000000168CE0FC8");
                var idrSlice = Convert.FromHexString("0000016588843A118A000218F1C00040F63800087949C9C9D75D75D75D75D75D75E0");
                var refSlice = Convert.FromHexString("000001419A0218F1C00040F63800087949C9C9D75D75E0");
                var nonRefSlice = Convert.FromHexString("000001019A0218F1C00040F63800087949C9C9D75D75E0");
                for (var i = 0; i < 45; i++)
                {
                    if (i % 30 == 0)
                    {
                        ms.Write(idrHeader);
                        ms.Write(filler);
                        ms.Write(idrSlice);
                    }
                    else
                    {
                        ms.Write(aud);
                        ms.Write(filler);
                        ms.Write(i % 2 == 0 ? refSlice : nonRefSlice);
                    }
                }

                var stream = ms.ToArray();
                var queueDropOnly = await vphone.StreamH264Async(
                    stream, fps: 30, bandwidthLimitKbps: 2000, ackWindowEnabled: false, maxFrames: 45, ct: token,
                    queueDropEnabled: true, maxInFlight: 4, oneWayPropagationMs: 15);
                var settle1 = Stopwatch.StartNew();
                while (context.TrafficLimiter.ActiveScreenSessions != 0 && settle1.ElapsedMilliseconds < 3000)
                    await Task.Delay(15, token);

                var withAck = await vphone.StreamH264Async(
                    stream, fps: 30, bandwidthLimitKbps: 2000, ackWindowEnabled: true, maxFrames: 45, ct: token,
                    queueDropEnabled: true, maxInFlight: 4, oneWayPropagationMs: 15);
                var settle2 = Stopwatch.StartNew();
                while (context.TrafficLimiter.ActiveScreenSessions != 0 && settle2.ElapsedMilliseconds < 3000)
                    await Task.Delay(15, token);

                Assert(firstObservedSeq == 1, $"Media frame sequence must start from 1 per protocol/media.md, got {firstObservedSeq}.");
                Assert(queueDropOnly.MaxInFlightObserved > 4,
                    $"queueDropOnly without ACK window must build downstream backlog (>4 in-flight), got {queueDropOnly.MaxInFlightObserved}.");
                Assert(withAck.MaxInFlightObserved is >= 3 and <= 4,
                    $"withAckWindow must actively engage and bound in-flight frames to [3,4], got {withAck.MaxInFlightObserved}.");
                Assert(withAck.LatencyMsP95 < queueDropOnly.LatencyMsP95 * 0.65,
                    $"withAckWindow P95 ({withAck.LatencyMsP95:F1} ms) must be substantially lower than queueDropOnly P95 ({queueDropOnly.LatencyMsP95:F1} ms).");
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static SocketsHttpHandler CreateHandler(X509Certificate2 authority)
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(authority);
        return new SocketsHttpHandler { UseProxy = false, SslOptions = { CertificateChainPolicy = policy } };
    }

    private static string CreateTempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hc-p4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
