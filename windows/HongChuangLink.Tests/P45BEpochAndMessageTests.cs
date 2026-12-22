using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证 P4.5-B 服务端事件纪元（<c>serverEpoch</c>）、宿主重启未送达电脑外发消息自动重挂、
/// 中文消息原生 UTF-8 序列化不膨胀以及 <c>/v1/events</c> 累计 UTF-8 字节预算分页机制。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P45BEpochAndMessageTests
{
    /// <summary>
    /// 运行 P4.5-B 服务端事件纪元轮换、未送达消息重启重挂与 UTF-8 字节预算分页全量测试。
    /// </summary>
    [Fact]
    public async Task ServerEpochRotationUndeliveredMessageRehydrationAndUtf8ByteBudgetPagingAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行 P4.5-B 事件纪元、未送达消息重挂与字节预算分页内部测试流程。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        TestByteBudgetPagingAndUtf8Sizing();
        await TestEpochRotationAndUndeliveredRehydrationEndToEndAsync(cancellationToken);
        Console.WriteLine(
            "PASS: P4.5-B serverEpoch rotation, undelivered message rehydration, and UTF-8 byte-budget paging verified.");
    }

    private static void TestByteBudgetPagingAndUtf8Sizing()
    {
        var store = new EventLogStore();
        var anotherStore = new EventLogStore();
        Assert(store.ServerEpoch.Length == 32 && store.ServerEpoch.All(char.IsAsciiHexDigitLower),
            "默认 ServerEpoch 应为 32 位小写十六进制字符串。");
        Assert(!string.Equals(store.ServerEpoch, anotherStore.ServerEpoch, StringComparison.Ordinal),
            "不同 EventLogStore 实例生成的随机 ServerEpoch 不应相同。");

        var customEpochStore = new EventLogStore(serverEpoch: "  epoch-fixed-01  ");
        Assert(string.Equals(customEpochStore.ServerEpoch, "epoch-fixed-01", StringComparison.Ordinal),
            "显式传入的 ServerEpoch 应去除首尾空白后原样保留。");

        var emptyQuery = store.QueryAfter("unknown-device", 0);
        Assert(string.Equals(emptyQuery.ServerEpoch, store.ServerEpoch, StringComparison.Ordinal),
            "未知设备查询结果也必须携带当前 ServerEpoch。");
        Assert(!emptyQuery.HasMore && !emptyQuery.Truncated && emptyQuery.LatestSeq == 0 && emptyQuery.Events.Count == 0,
            "未知设备查询应返回空页且 HasMore 为 false。");

        const string deviceId = "dev-p45b-paging";
        char[] markers = ['壹', '贰', '叁', '肆', '伍', '陆'];
        var expectedContents = new string[markers.Length];

        // 每个汉字在 UTF-8 下占 3 字节：1 + 15359 = 15360 个汉字 = 精确 46080 UTF-8 字节（45 KiB）。
        // 6 条累计 ~270 KiB > 128 KiB 默认预算；原生 UTF-8 下每页可容纳 2 条（~90 KiB），若误用 \uXXXX 膨胀则只能容纳 1 条。
        for (var i = 0; i < markers.Length; i++)
        {
            var body = markers[i] + new string('鸿', 15359);
            Assert(Encoding.UTF8.GetByteCount(body) == 45 * 1024, "单条压测中文消息应精确为 45 KiB UTF-8 字节。");
            expectedContents[i] = body;
            store.Append(deviceId, "message.new", new
            {
                messageId = $"msg-45k-{i + 1}",
                kind = MessageStore.KindText,
                title = $"中文大消息-{i + 1}",
                content = body
            });
        }

        var firstPage = store.QueryAfter(deviceId, 0);
        Assert(string.Equals(firstPage.ServerEpoch, store.ServerEpoch, StringComparison.Ordinal),
            "分页查询结果 ServerEpoch 应与存储实例一致。");
        Assert(firstPage.Events.Count == 2,
            $"128 KiB 字节预算且中文不膨胀时首页应返回 2 条 45 KiB 事件，实际返回 {firstPage.Events.Count} 条。");
        Assert(firstPage.HasMore, "首页尚未取完 6 条事件，HasMore 必须为 true。");
        Assert(!firstPage.Truncated && firstPage.LatestSeq == 6, "未发生容量淘汰时 Truncated 应为 false 且 LatestSeq 为 6。");

        var collected = new List<DeviceEventEnvelope>();
        collected.AddRange(firstPage.Events);

        var cursor = firstPage.Events[^1].Seq;
        var pageCount = 1;
        while (true)
        {
            var nextPage = store.QueryAfter(deviceId, cursor);
            pageCount++;
            Assert(pageCount <= 10, "分页循环次数超出预期上限。");
            Assert(nextPage.Events.Count > 0, "当上一页 HasMore 为 true 时，下一页不应为空。");

            collected.AddRange(nextPage.Events);
            cursor = nextPage.Events[^1].Seq;
            if (!nextPage.HasMore)
            {
                break;
            }
        }

        Assert(pageCount == 3, $"6 条 45 KiB 事件在 128 KiB 预算下应分 3 页取完，实际 {pageCount} 页。");
        Assert(collected.Count == 6, $"分页汇总应完整取回 6 条事件，实际 {collected.Count} 条。");
        for (var i = 0; i < collected.Count; i++)
        {
            Assert(collected[i].Seq == i + 1, $"事件序号应严格按 1..6 递增，位置 {i} 实际为 {collected[i].Seq}。");
            using var payloadDoc = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(collected[i].Payload));
            var actualContent = payloadDoc.RootElement.GetProperty("content").GetString();
            Assert(string.Equals(actualContent, expectedContents[i], StringComparison.Ordinal),
                $"第 {i + 1} 条事件载荷内容与写入值不一致。");
        }

        // 单条 64 KiB（65536 UTF-8 字节 = 21845 个汉字 * 3 + 1 个 ASCII 字节）极限消息在 maxPayloadBytes = 4096 下保底返回测试。
        var max64KiBText = new string('测', 21845) + "!";
        Assert(Encoding.UTF8.GetByteCount(max64KiBText) == MessageStore.MaxMessageUtf8Bytes,
            "极限测试文本应精确为 64 KiB（65536 UTF-8 字节）。");

        var oversizeEnvelope = store.Append(deviceId, "message.new", new
        {
            messageId = "msg-64k-limit",
            kind = MessageStore.KindText,
            title = "64KiB 极限消息",
            content = max64KiBText
        });
        var tailEnvelope = store.Append(deviceId, "message.new", new
        {
            messageId = "msg-tail-small",
            kind = MessageStore.KindText,
            title = "尾部短消息",
            content = "收尾确认"
        });

        var oversizePage = store.QueryAfter(deviceId, 6, limit: 100, maxPayloadBytes: 4096);
        Assert(oversizePage.Events.Count == 1 && oversizePage.Events[0].Seq == oversizeEnvelope.Seq,
            "单条超过 maxPayloadBytes 的 64 KiB 大事件必须保底返回 1 条以防客户端死循环。");
        Assert(oversizePage.HasMore, "保底返回超预算首条事件后仍有尾部事件，HasMore 必须为 true。");

        var tailPage = store.QueryAfter(deviceId, oversizeEnvelope.Seq, limit: 100, maxPayloadBytes: 4096);
        Assert(tailPage.Events.Count == 1 && tailPage.Events[0].Seq == tailEnvelope.Seq && !tailPage.HasMore,
            "继续拉取尾部短消息后应返回最后 1 条且 HasMore 为 false。");
    }

    private static async Task TestEpochRotationAndUndeliveredRehydrationEndToEndAsync(
        CancellationToken cancellationToken)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "hcl-p45b-epoch-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(tempRoot, "state");
        var storageRoot = Path.Combine(tempRoot, "storage");
        var messagesDir = Path.Combine(storageRoot, "messages");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(storageRoot);

        try
        {
            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpkiBase64 = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());

            string deviceId;
            string epoch1;
            string deliveredMessageId;
            string undeliveredMessageId;
            const string deliveredText = "第一条中文通知：会议已确认收到";
            const string undeliveredText = "第二条离线中文急件：宿主重启后仍须送达！";
            const string undeliveredTitle = "离线急件";

            // 1. 启动第一个持久化宿主 host1（配对手机处于离线状态）。
            using (var identity1 = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir))
            using (var devices1 = new DeviceStore(stateDir))
            using (var shares1 = new ShareStore())
            {
                var paired = devices1.AddDevice(
                                 "P45B 鸿蒙测试机",
                                 "harmonyos",
                                 "127.0.0.1",
                                 "p45b-phone-instance-01",
                                 phoneSpkiBase64,
                                 DeviceStore.KeyTierHuksTee)
                             ?? throw new InvalidOperationException("注册测试配对手机失败。");
                deviceId = paired.DeviceId;

                var messages1 = new MessageStore(messagesDir);
                var events1 = new EventLogStore();
                epoch1 = events1.ServerEpoch;

                var context1 = new HostContext
                {
                    Identity = identity1,
                    DeviceName = "P45B-Windows-PC",
                    Devices = devices1,
                    PairRequests = new PairRequestStore(),
                    Control = new ControlChannelHub(),
                    Shares = shares1,
                    StorageRoot = storageRoot,
                    Events = events1,
                    Messages = messages1
                };

                await using var app1 = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context1);
                await app1.StartAsync(cancellationToken);
                try
                {
                    var (msg1, env1, sent1) = await ProbeHost.SendMessageToDeviceAsync(
                        context1, messages1, deviceId, deliveredText, "日程提醒", cancellationToken);
                    Assert(!sent1 && env1.Seq == 1, "手机离线时第 1 条消息实时推送应返回 false 且序号为 1。");
                    deliveredMessageId = msg1.MessageId;
                    Assert(messages1.MarkDelivered(deviceId, deliveredMessageId), "标记第 1 条消息已送达应成功。");

                    var (msg2, env2, sent2) = await ProbeHost.SendMessageToDeviceAsync(
                        context1, messages1, deviceId, undeliveredText, undeliveredTitle, cancellationToken);
                    Assert(!sent2 && env2.Seq == 2, "手机离线时第 2 条消息实时推送应返回 false 且序号为 2。");
                    undeliveredMessageId = msg2.MessageId;

                    // 追加 3 条其他事件，使旧宿主事件游标推进到 seq = 5。
                    for (var i = 0; i < 3; i++)
                    {
                        events1.Append(deviceId, "offer_changed", new { active = false, index = i });
                    }

                    Assert(events1.GetLatestSeq(deviceId) == 5, "host1 停止前事件最新序号应推进至 5。");
                    var pendingInHost1 = messages1.ListUndeliveredOutbound();
                    Assert(pendingInHost1.Count == 1 &&
                           string.Equals(pendingInHost1[0].MessageId, undeliveredMessageId, StringComparison.Ordinal),
                        "ListUndeliveredOutbound 应仅返回未确认送达的第 2 条消息。");
                }
                finally
                {
                    await app1.StopAsync(cancellationToken);
                }
            }

            // 验证磁盘 messages.json 中中文内容直接以原生 UTF-8 落盘，未转义为 \uXXXX。
            var messagesFilePath = Path.Combine(messagesDir, "messages.json");
            Assert(File.Exists(messagesFilePath), "持久化消息文件 messages.json 应已生成。");
            var rawMessagesJson = await File.ReadAllTextAsync(messagesFilePath, Encoding.UTF8, cancellationToken);
            Assert(rawMessagesJson.Contains(undeliveredText, StringComparison.Ordinal),
                "messages.json 应包含原生 UTF-8 中文消息正文。");
            Assert(!rawMessagesJson.Contains("\\u", StringComparison.OrdinalIgnoreCase),
                "messages.json 不应将中文转义为 \\uXXXX。");

            // 2. 复用同一磁盘目录（DeviceStore + MessageStore）与全新 EventLogStore 启动 host2，模拟宿主重启。
            using (var identity2 = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir))
            using (var devices2 = new DeviceStore(stateDir))
            using (var shares2 = new ShareStore())
            {
                var messages2 = new MessageStore(messagesDir);
                var events2 = new EventLogStore();
                var epoch2 = events2.ServerEpoch;
                Assert(!string.Equals(epoch1, epoch2, StringComparison.Ordinal),
                    "宿主重启后新 EventLogStore 的 ServerEpoch 必须轮换。");

                var context2 = new HostContext
                {
                    Identity = identity2,
                    DeviceName = "P45B-Windows-PC",
                    Devices = devices2,
                    PairRequests = new PairRequestStore(),
                    Control = new ControlChannelHub(),
                    Shares = shares2,
                    StorageRoot = storageRoot,
                    Events = events2,
                    Messages = messages2
                };

                await using var app2 = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context2);
                await app2.StartAsync(cancellationToken);
                try
                {
                    Assert(events2.GetLatestSeq(deviceId) == 1,
                        "host2 启动后应仅自动重挂 1 条未送达消息，使内存事件流最新序号归 1。");

                    var boundUri = new Uri(app2.Urls.First());
                    var port2 = boundUri.Port;
                    using var http = CreatePinnedHttpClient(identity2.ServerPublicKeyPin);

                    var (sessionToken, wsTicket) = await AuthenticatePhoneAsync(
                        http, port2, deviceId, phoneKey, identity2.ServerPublicKeyPin, cancellationToken);

                    // 3. 连接 /v1/control 验证 hello 帧携带新 serverEpoch。
                    using var ws = CreatePinnedWebSocket(identity2.ServerPublicKeyPin);
                    var wsUri = new Uri(
                        $"wss://127.0.0.1:{port2}/v1/control?ticket={Uri.EscapeDataString(wsTicket)}");
                    await ws.ConnectAsync(wsUri, cancellationToken);

                    using (var helloDoc = await ReceiveJsonFrameAsync(ws, cancellationToken))
                    {
                        var root = helloDoc.RootElement;
                        Assert(string.Equals(root.GetProperty("type").GetString(), "hello", StringComparison.Ordinal),
                            "/v1/control 首帧应为 hello。");
                        var helloEpoch = root.GetProperty("serverEpoch").GetString();
                        Assert(string.Equals(helloEpoch, epoch2, StringComparison.Ordinal) &&
                               !string.Equals(helloEpoch, epoch1, StringComparison.Ordinal),
                            "hello 帧必须携带轮换后的新 serverEpoch。");
                        Assert(root.GetProperty("latestSeq").GetInt64() == 1,
                            "hello 帧的 latestSeq 应反映重挂未送达消息后的新纪元序号 1。");
                    }

                    // 4. 客户端检测到纪元变更后重置游标从 after=0 拉取 /v1/events，验证立即收到未送达的第 2 条消息。
                    using var eventsRequest = new HttpRequestMessage(
                        HttpMethod.Get, $"https://127.0.0.1:{port2}/v1/events?after=0");
                    eventsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
                    using var eventsResponse = await http.SendAsync(eventsRequest, cancellationToken);
                    Assert(eventsResponse.StatusCode == HttpStatusCode.OK,
                        $"/v1/events 应返回 200 OK，实际为 {eventsResponse.StatusCode}。");

                    var rawEventsJson = await eventsResponse.Content.ReadAsStringAsync(cancellationToken);
                    Assert(rawEventsJson.Contains(undeliveredText, StringComparison.Ordinal),
                        "/v1/events 响应 JSON 应直接输出原生 UTF-8 中文而不发生 \\uXXXX 膨胀。");

                    using (var eventsDoc = JsonDocument.Parse(rawEventsJson))
                    {
                        var root = eventsDoc.RootElement;
                        Assert(string.Equals(root.GetProperty("serverEpoch").GetString(), epoch2,
                                StringComparison.Ordinal),
                            "/v1/events 响应必须携带当前 serverEpoch。");
                        Assert(root.GetProperty("afterSeq").GetInt64() == 0, "afterSeq 应为 0。");
                        Assert(root.GetProperty("latestSeq").GetInt64() == 1, "latestSeq 应为 1。");
                        Assert(!root.GetProperty("truncated").GetBoolean(), "truncated 应为 false。");
                        Assert(!root.GetProperty("hasMore").GetBoolean(), "单条重挂消息下 hasMore 应为 false。");

                        var eventsArray = root.GetProperty("events");
                        Assert(eventsArray.GetArrayLength() == 1,
                            $"重启后拉取 /v1/events?after=0 应仅收到 1 条未送达消息事件，实际 {eventsArray.GetArrayLength()} 条。");

                        var evt = eventsArray[0];
                        Assert(evt.GetProperty("seq").GetInt64() == 1, "重挂事件序号应为 1。");
                        Assert(string.Equals(evt.GetProperty("type").GetString(), "message.new",
                                StringComparison.Ordinal),
                            "重挂事件类型应为 message.new。");

                        var payload = evt.GetProperty("payload");
                        var receivedMsgId = payload.GetProperty("messageId").GetString();
                        Assert(string.Equals(receivedMsgId, undeliveredMessageId, StringComparison.Ordinal) &&
                               !string.Equals(receivedMsgId, deliveredMessageId, StringComparison.Ordinal),
                            "重挂事件必须是未送达的第 2 条消息，绝不能重复投递已送达的第 1 条消息。");
                        Assert(string.Equals(payload.GetProperty("content").GetString(), undeliveredText,
                                StringComparison.Ordinal),
                            "重挂事件正文与原始未送达消息不一致。");
                        Assert(string.Equals(payload.GetProperty("title").GetString(), undeliveredTitle,
                                StringComparison.Ordinal),
                            "重挂事件标题与原始未送达消息不一致。");
                    }

                    // 校验非法 maxBytes 参数返回 400 invalid_max_bytes。
                    using var badMaxBytesReq = new HttpRequestMessage(
                        HttpMethod.Get, $"https://127.0.0.1:{port2}/v1/events?after=0&maxBytes=512");
                    badMaxBytesReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
                    using var badMaxBytesResp = await http.SendAsync(badMaxBytesReq, cancellationToken);
                    Assert(badMaxBytesResp.StatusCode == HttpStatusCode.BadRequest,
                        "小于 1024 的 maxBytes 应返回 400 BadRequest。");

                    // 5. 通过控制通道回传 message.ack，确认未送达队列随即清空。
                    var ackBytes = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        type = "message.ack",
                        ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        messageId = undeliveredMessageId
                    });
                    await ws.SendAsync(ackBytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

                    var ackObserved = false;
                    for (var attempt = 0; attempt < 40; attempt++)
                    {
                        if (messages2.ListUndeliveredOutbound().Count == 0)
                        {
                            ackObserved = true;
                            break;
                        }

                        await Task.Delay(50, cancellationToken);
                    }

                    Assert(ackObserved, "收到客户端 message.ack 后，未送达消息列表应清空。");

                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cancellationToken);
                }
                finally
                {
                    await app2.StopAsync(cancellationToken);
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static async Task<(string SessionToken, string WsTicket)> AuthenticatePhoneAsync(
        HttpClient http,
        int port,
        string deviceId,
        ECDsa phoneKey,
        string expectedServerPinBase64,
        CancellationToken cancellationToken)
    {
        var clientNonceBytes = RandomNumberGenerator.GetBytes(32);
        var clientNonceHex = Convert.ToHexStringLower(clientNonceBytes);

        using var challengeContent = new StringContent(
            JsonSerializer.Serialize(new { deviceId, clientNonce = clientNonceHex }),
            Encoding.UTF8,
            "application/json");
        using var challengeResp = await http.PostAsync(
            $"https://127.0.0.1:{port}/v1/auth/challenge", challengeContent, cancellationToken);
        Assert(challengeResp.StatusCode == HttpStatusCode.OK,
            $"/v1/auth/challenge 应返回 200 OK，实际为 {challengeResp.StatusCode}。");

        using var challengeDoc = JsonDocument.Parse(
            await challengeResp.Content.ReadAsStringAsync(cancellationToken));
        var challengeId = challengeDoc.RootElement.GetProperty("challengeId").GetString()
                          ?? throw new InvalidOperationException("缺少 challengeId。");
        var serverNonceHex = challengeDoc.RootElement.GetProperty("serverNonce").GetString()
                             ?? throw new InvalidOperationException("缺少 serverNonce。");

        var serverNonceBytes = Convert.FromHexString(serverNonceHex);
        var serverPinBytes = Convert.FromBase64String(expectedServerPinBase64);
        var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(
            deviceId, clientNonceBytes, serverNonceBytes, serverPinBytes);
        var signatureBytes = phoneKey.SignData(
            transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        using var sessionContent = new StringContent(
            JsonSerializer.Serialize(new
            {
                challengeId,
                deviceId,
                signature = Convert.ToBase64String(signatureBytes)
            }),
            Encoding.UTF8,
            "application/json");
        using var sessionResp = await http.PostAsync(
            $"https://127.0.0.1:{port}/v1/auth/session", sessionContent, cancellationToken);
        Assert(sessionResp.StatusCode == HttpStatusCode.OK,
            $"/v1/auth/session 应返回 200 OK，实际为 {sessionResp.StatusCode}。");

        using var sessionDoc = JsonDocument.Parse(
            await sessionResp.Content.ReadAsStringAsync(cancellationToken));
        var sessionToken = sessionDoc.RootElement.GetProperty("sessionToken").GetString()
                           ?? throw new InvalidOperationException("缺少 sessionToken。");
        var wsTicket = sessionDoc.RootElement.GetProperty("wsTicket").GetString()
                       ?? throw new InvalidOperationException("缺少 wsTicket。");
        return (sessionToken, wsTicket);
    }

    private static HttpClient CreatePinnedHttpClient(string expectedServerPinBase64)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    MatchesServerPin(certificate, expectedServerPinBase64)
            }
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private static ClientWebSocket CreatePinnedWebSocket(string expectedServerPinBase64)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            MatchesServerPin(certificate, expectedServerPinBase64);
        return ws;
    }

    private static bool MatchesServerPin(X509Certificate? certificate, string expectedServerPinBase64)
    {
        if (certificate is not X509Certificate2 x509)
        {
            return false;
        }

        var actualPin = Convert.ToBase64String(
            SHA256.HashData(x509.PublicKey.ExportSubjectPublicKeyInfo()));
        return string.Equals(actualPin, expectedServerPinBase64, StringComparison.Ordinal);
    }

    private static async Task<JsonDocument> ReceiveJsonFrameAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeoutCts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("WebSocket 在收到预期 JSON 帧前已关闭。");
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return JsonDocument.Parse(stream.ToArray());
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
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
            throw new InvalidOperationException("P45BEpochAndMessageTests 断言失败: " + message);
        }
    }
}
