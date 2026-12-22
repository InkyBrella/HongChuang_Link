using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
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
/// P3 按设备有界事件日志队列、<c>afterSeq</c> 离线事件追赶、微秒级时钟同步（<c>clock.sync</c>）、
/// 外发消息送达回执（<c>message.ack</c>）以及 64 KiB 幂等持久化消息接口集成测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P3LifecycleAndMessageTests
{
    /// <summary>
    /// 运行 P3 有界事件队列、持久化消息存储与宿主双向消息生命周期全量集成测试。
    /// </summary>
    [Fact]
    public async Task BoundedEventQueueOfflineCatchUpClockSyncAndIdempotentMessagesAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行 P3 生命周期与消息收发内部测试流程。
    /// </summary>
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        VerifyBoundedEventLog();
        VerifyMessageStorePersistence();
        await RunHostIntegrationAsync(cancellationToken);

        Console.WriteLine("PASS: P3 bounded per-device event queue, afterSeq offline catch-up, microsecond clock.sync, message.ack, and 64 KiB idempotent M2 messages.");
    }

    /// <summary>
    /// 验证按设备有界事件日志的容量淘汰、<c>Truncated</c> 标记、分页窗口与设备级清空语义。
    /// </summary>
    private static void VerifyBoundedEventLog()
    {
        const string device = "bounded-device";
        var store = new EventLogStore(maxEventsPerDevice: 4);
        for (var i = 1; i <= 6; i++)
        {
            store.Append(device, "probe", new { index = i }, eventId: $"evt-{i}", tsMs: i);
        }

        Assert(store.GetLatestSeq(device) == 6, "GetLatestSeq should report 6 after six appends.");

        var fromZero = store.QueryAfter(device, 0);
        Assert(fromZero.Truncated, "QueryAfter(0) should report truncation after eviction.");
        Assert(fromZero.Events.Count == 4, $"QueryAfter(0) returned {fromZero.Events.Count} events.");
        Assert(fromZero.Events[0].Seq == 3 && fromZero.Events[^1].Seq == 6,
            "QueryAfter(0) should return the retained window 3..6.");

        var fromTwo = store.QueryAfter(device, 2);
        Assert(!fromTwo.Truncated, "QueryAfter(2) should not report truncation.");
        Assert(fromTwo.Events.Count == 4 && fromTwo.Events[0].Seq == 3,
            "QueryAfter(2) should return 3..6 without truncation.");

        var limited = store.QueryAfter(device, 4, limit: 1);
        Assert(limited.Events.Count == 1 && limited.Events[0].Seq == 5,
            "QueryAfter(4, limit: 1) should return only seq 5.");

        store.PurgeDevice(device);
        Assert(store.GetLatestSeq(device) == 0, "PurgeDevice should reset the latest sequence to zero.");
    }

    /// <summary>
    /// 验证持久化消息存储的文本/链接分类、幂等重放去重、请求冲突拒绝、64 KiB 边界限制与重启重载一致性。
    /// </summary>
    private static void VerifyMessageStorePersistence()
    {
        var directory = CreateTempDir();
        try
        {
            const string deviceId = "message-unit-device";
            var textRequestId = NewIdentifier();
            var linkRequestId = NewIdentifier();
            var received = 0;

            var store = new MessageStore(directory);
            store.MessageReceived += _ => Interlocked.Increment(ref received);

            var (textRecord, textDuplicate) = store.ReceiveFromDevice(deviceId, "手机", textRequestId, null, null,
                "离线文本消息");
            Assert(!textDuplicate && textRecord.Kind == MessageStore.KindText,
                "A plain-text message should classify as text and not be a duplicate.");
            Assert(Volatile.Read(ref received) == 1, "The first accepted message should raise MessageReceived once.");

            var (repeatRecord, isDuplicate) = store.ReceiveFromDevice(deviceId, "手机", textRequestId, null, null,
                "离线文本消息");
            Assert(isDuplicate && repeatRecord.MessageId == textRecord.MessageId,
                "Replaying the same request id and content should return the original record as a duplicate.");
            Assert(Volatile.Read(ref received) == 1, "A duplicate should not raise MessageReceived again.");

            var (linkRecord, linkDuplicate) = store.ReceiveFromDevice(deviceId, "手机", linkRequestId, null, null,
                "https://example.com/doc");
            Assert(!linkDuplicate && linkRecord.Kind == MessageStore.KindLink,
                "A bare HTTPS URI should classify as a link.");
            Assert(Volatile.Read(ref received) == 2, "A second distinct message should raise MessageReceived once.");

            ExpectMessageStoreException(
                () =>
                {
                    _ = store.ReceiveFromDevice(deviceId, "手机", textRequestId, null, null, "不同的内容");
                }, 409, "request_id_conflict");

            var oversize = new string('中', 21845) + "ab";
            Assert(Encoding.UTF8.GetByteCount(oversize) == 65537, "The oversize fixture must be 65537 UTF-8 bytes.");
            ExpectMessageStoreException(
                () =>
                {
                    _ = store.ReceiveFromDevice(deviceId, "手机", NewIdentifier(), null, null, oversize);
                }, 413, "message_too_large");

            var exact = new string('中', 21845) + "a";
            Assert(Encoding.UTF8.GetByteCount(exact) == 65536, "The exact fixture must be 65536 UTF-8 bytes.");
            var (exactRecord, exactDuplicate) = store.ReceiveFromDevice(deviceId, "手机", NewIdentifier(), null, null,
                exact);
            Assert(!exactDuplicate && exactRecord.ByteLength == 65536,
                "A message of exactly 65536 UTF-8 bytes should be accepted.");

            var reloaded = new MessageStore(directory);
            var records = reloaded.GetMessages(null, 200);
            Assert(records.Count == 3, $"Reloaded store should hold 3 messages but held {records.Count}.");
            Assert(records.Any(record => record.MessageId == textRecord.MessageId &&
                record.Kind == MessageStore.KindText && record.Content == "离线文本消息"),
                "The text message should survive a reload intact.");
            Assert(records.Any(record => record.MessageId == linkRecord.MessageId &&
                record.Kind == MessageStore.KindLink && record.Content == "https://example.com/doc"),
                "The link message should survive a reload intact.");
            Assert(records.Any(record => record.MessageId == exactRecord.MessageId && record.ByteLength == 65536),
                "The boundary-size message should survive a reload intact.");
        }
        finally
        {
            TryDelete(directory);
        }
    }

    /// <summary>
    /// 验证持久化宿主端到端消息接口隔离、离线积压追赶、微秒级时钟同步、送达确认及撤销后立即失效行为。
    /// </summary>
    private static async Task RunHostIntegrationAsync(CancellationToken cancellationToken)
    {
        var root = CreateTempDir();
        var stateDir = Path.Combine(root, "state");
        ProbeIdentity? identityToDispose = null;
        DeviceStore? devicesToDispose = null;
        ShareStore? sharesToDispose = null;
        WebApplication? hostApp = null;
        try
        {
            var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir,
                preferHardwareRoot: false);
            identityToDispose = identity;

            var devices = new DeviceStore(stateDir);
            devicesToDispose = devices;
            var shares = new ShareStore();
            sharesToDispose = shares;
            var pairRequests = new PairRequestStore();
            var control = new ControlChannelHub();
            var messages = new MessageStore(Path.Combine(root, "messages"));

            using var keyA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var keyB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spkiA = Convert.ToBase64String(keyA.ExportSubjectPublicKeyInfo());
            var spkiB = Convert.ToBase64String(keyB.ExportSubjectPublicKeyInfo());
            var pairedA = devices.AddDevice("设备A", "harmonyos", null, "p3-device-a", spkiA)
                ?? throw new InvalidOperationException("Failed to pair device A.");
            var pairedB = devices.AddDevice("设备B", "harmonyos", null, "p3-device-b", spkiB)
                ?? throw new InvalidOperationException("Failed to pair device B.");
            var deviceAId = pairedA.DeviceId;

            var context = new HostContext
            {
                Identity = identity,
                DeviceName = "P3 集成测试电脑",
                Devices = devices,
                PairRequests = pairRequests,
                Control = control,
                Shares = shares,
                StorageRoot = root,
                Messages = messages
            };

            string IssueLocalSession(string devId, ECDsa key)
            {
                var clientNonce = RandomNumberGenerator.GetBytes(32);
                var clientNonceHex = Convert.ToHexString(clientNonce).ToLowerInvariant();
                var chal = context.Sessions.IssueChallenge(devId, clientNonceHex, "127.0.0.1", identity)
                    ?? throw new InvalidOperationException("Failed to issue challenge.");
                var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(devId, clientNonce,
                    Convert.FromHexString(chal.ServerNonceHex),
                    Convert.FromBase64String(identity.ServerPublicKeyPin));
                var sig = Convert.ToBase64String(key.SignData(transcript, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence));
                var exchanged = context.Sessions.ExchangeSessionDetailed(chal.ChallengeId, devId, sig, identity,
                    devices.VerifyDeviceSignature);
                return exchanged.Session?.SessionToken
                    ?? throw new InvalidOperationException("Failed to exchange session.");
            }

            var deviceACredential = IssueLocalSession(deviceAId, keyA);
            var deviceBCredential = IssueLocalSession(pairedB.DeviceId, keyB);

            var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context);
            hostApp = app;
            await app.StartAsync(cancellationToken);
            var origin = new Uri(app.Urls.Single());
            using var client = new HttpClient(CreateHandler(identity.Authority));

            var anonymousMessages = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/v1/messages")), cancellationToken);
            Assert(anonymousMessages.Status == HttpStatusCode.Unauthorized,
                "/v1/messages without a bearer token should be unauthorized.");
            var anonymousEvents = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/v1/events")), cancellationToken);
            Assert(anonymousEvents.Status == HttpStatusCode.Unauthorized,
                "/v1/events without a bearer token should be unauthorized.");

            var textRequestId = NewIdentifier();
            var textContent = "离线期间发送的第一条文本消息";
            var first = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = textRequestId, content = textContent }, cancellationToken);
            Assert(first.Status == HttpStatusCode.Created, $"A fresh text message should return 201 (got {first.Status}).");
            using (var document = JsonDocument.Parse(first.Body))
            {
                Assert(document.RootElement.GetProperty("duplicate").GetBoolean() == false &&
                    document.RootElement.GetProperty("kind").GetString() == "text",
                    "The first message should be a fresh text message.");
            }

            var link = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = NewIdentifier(), content = "https://developer.huawei.com/" }, cancellationToken);
            Assert(link.Status == HttpStatusCode.Created, $"A fresh link message should return 201 (got {link.Status}).");
            using (var document = JsonDocument.Parse(link.Body))
            {
                Assert(document.RootElement.GetProperty("kind").GetString() == "link",
                    "A bare Huawei URI should classify as a link.");
            }

            var repeat = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = textRequestId, content = textContent }, cancellationToken);
            Assert(repeat.Status == HttpStatusCode.OK,
                $"Replaying the same request id should return 200 (got {repeat.Status}).");
            using (var document = JsonDocument.Parse(repeat.Body))
            {
                Assert(document.RootElement.GetProperty("duplicate").GetBoolean(),
                    "Replaying the same request id should report duplicate == true.");
            }

            Assert(messages.GetMessages().Count == 2,
                $"Only 2 distinct messages should be stored, but {messages.GetMessages().Count} were.");
            var reloadedMessages = new MessageStore(Path.Combine(root, "messages"));
            Assert(reloadedMessages.GetMessages().Count == 2,
                "Reloading from disk should keep exactly 2 distinct messages.");

            var oversizeContent = new string('中', 21845) + "ab";
            var oversize = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = NewIdentifier(), content = oversizeContent }, cancellationToken);
            Assert(oversize.Status == HttpStatusCode.RequestEntityTooLarge,
                $"A body over 64 KiB should return 413 (got {oversize.Status}).");
            Assert(Prop(oversize.Body, "code") == "message_too_large",
                "An oversize message should carry code message_too_large.");

            var empty = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = NewIdentifier(), content = "" }, cancellationToken);
            Assert(empty.Status == HttpStatusCode.BadRequest, $"Empty content should return 400 (got {empty.Status}).");
            Assert(Prop(empty.Body, "code") == "empty_content", "Empty content should carry code empty_content.");

            var badRequestId = await PostMessageAsync(client, origin, deviceACredential,
                new { requestId = "invalid request id!", content = "x" }, cancellationToken);
            Assert(badRequestId.Status == HttpStatusCode.BadRequest,
                $"An invalid request id should return 400 (got {badRequestId.Status}).");
            Assert(Prop(badRequestId.Body, "code") == "invalid_request_id",
                "An invalid request id should carry code invalid_request_id.");

            var listB = await GetMessagesAsync(client, origin, deviceBCredential, cancellationToken);
            using (var document = JsonDocument.Parse(listB.Body))
            {
                Assert(listB.Status == HttpStatusCode.OK &&
                    document.RootElement.GetProperty("messages").GetArrayLength() == 0,
                    "Device B must not observe device A messages.");
            }

            var listA = await GetMessagesAsync(client, origin, deviceACredential, cancellationToken);
            using (var document = JsonDocument.Parse(listA.Body))
            {
                Assert(listA.Status == HttpStatusCode.OK &&
                    document.RootElement.GetProperty("messages").GetArrayLength() == 2,
                    "Device A should observe exactly its two stored messages.");
            }

            var sharePath = Path.Combine(root, "p3-share.txt");
            await File.WriteAllBytesAsync(sharePath, "p3 share payload"u8.ToArray(), cancellationToken);
            await shares.PublishAsync(sharePath, cancellationToken);

            var outbound = await ProbeHost.SendMessageToDeviceAsync(context, messages, deviceAId,
                "后台期间发来的消息", "桌面提醒", cancellationToken);
            Assert(!outbound.SentRealtime,
                "Sending to a suspended device A should report that no realtime push occurred.");
            Assert(outbound.Event.Seq == 2 && outbound.Event.Type == "message.new",
                $"The offline message should append seq 2 message.new (got {outbound.Event.Seq} {outbound.Event.Type}).");
            Assert(!outbound.Record.DeliveredToPeer, "An offline outbound message should start undelivered.");

            await shares.CancelAsync(cancellationToken);

            using var controlInvoker = new HttpMessageInvoker(CreateHandler(identity.Authority));
            using var controlSocket = new ClientWebSocket();
            controlSocket.Options.SetRequestHeader("Authorization", $"Bearer {deviceACredential}");
            await controlSocket.ConnectAsync(new UriBuilder(origin) { Scheme = "wss", Path = "/v1/control" }.Uri,
                controlInvoker, cancellationToken);

            using (var hello = await ReceiveJsonAsync(controlSocket, cancellationToken))
            {
                Assert(hello.RootElement.GetProperty("type").GetString() == "hello",
                    "The control channel should greet with a hello frame.");
                Assert(hello.RootElement.GetProperty("latestSeq").GetInt64() == 3,
                    "The hello frame should report latestSeq 3 after the offline backlog.");
            }

            var eventsA = await GetEventsAsync(client, origin, deviceACredential, cancellationToken);
            using (var document = JsonDocument.Parse(eventsA.Body))
            {
                var body = document.RootElement;
                Assert(body.GetProperty("truncated").GetBoolean() == false,
                    "Device A's catch-up should not be truncated.");
                var events = body.GetProperty("events").EnumerateArray().ToArray();
                Assert(events.Length == 3,
                    $"Device A should catch up 3 events but got {events.Length}.");
                var expectedSeqs = new long[] { 1, 2, 3 };
                var expectedTypes = new[] { "offer_changed", "message.new", "offer_changed" };
                for (var i = 0; i < expectedSeqs.Length; i++)
                {
                    Assert(events[i].GetProperty("seq").GetInt64() == expectedSeqs[i],
                        $"Device A event {i} should have seq {expectedSeqs[i]}.");
                    Assert(events[i].GetProperty("type").GetString() == expectedTypes[i],
                        $"Device A event {i} should have type {expectedTypes[i]}.");
                }
            }

            var eventsB = await GetEventsAsync(client, origin, deviceBCredential, cancellationToken);
            using (var document = JsonDocument.Parse(eventsB.Body))
            {
                var events = document.RootElement.GetProperty("events").EnumerateArray().ToArray();
                Assert(events.Length == 2,
                    $"Device B should only see the two offer_changed events but got {events.Length}.");
                foreach (var envelope in events)
                {
                    Assert(envelope.GetProperty("type").GetString() == "offer_changed",
                        "Device B must never observe device A's private message.new event.");
                }

                Assert(events[0].GetProperty("seq").GetInt64() == 1 && events[1].GetProperty("seq").GetInt64() == 2,
                    "Device B should see offer_changed at seq 1 and 2.");
            }

            await SendJsonAsync(controlSocket,
                new { type = "clock.sync", t1 = 1796960000123456L }, cancellationToken);
            using (var ack = await ReceiveJsonAsync(controlSocket, cancellationToken))
            {
                var body = ack.RootElement;
                Assert(body.GetProperty("type").GetString() == "clock.sync.ack",
                    "The clock.sync request should be answered with clock.sync.ack.");
                Assert(body.GetProperty("t1").GetInt64() == 1796960000123456L,
                    "clock.sync.ack should echo the client t1 unchanged.");
                var t2 = body.GetProperty("t2").GetInt64();
                var t3 = body.GetProperty("t3").GetInt64();
                Assert(t2 > 0 && t3 >= t2,
                    $"clock.sync.ack should carry microsecond timestamps (t2 {t2}, t3 {t3}).");
            }

            await SendJsonAsync(controlSocket,
                new { type = "message.ack", messageId = outbound.Record.MessageId, seq = 2L }, cancellationToken);
            await WaitUntilAsync(
                () => messages.GetMessages(MessageStore.DirectionPcToPhone, 200)
                    .Any(record => record.MessageId == outbound.Record.MessageId && record.DeliveredToPeer),
                TimeSpan.FromSeconds(5), cancellationToken);
            Assert(messages.GetMessages(MessageStore.DirectionPcToPhone, 200)
                .Single(record => record.MessageId == outbound.Record.MessageId).DeliveredToPeer,
                "message.ack should mark the outbound message delivered.");

            await controlSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);

            Assert(devices.Revoke(deviceAId), "Revoking device A should succeed.");
            Assert(context.Events.GetLatestSeq(deviceAId) == 0,
                "Revoking a device should purge its event log immediately.");

            var eventsAfterRevoke = await SendAsync(client,
                Authorized(HttpMethod.Get, new Uri(origin, "/v1/events"), deviceACredential), cancellationToken);
            Assert(eventsAfterRevoke.Status == HttpStatusCode.Unauthorized,
                "A revoked credential should be rejected by /v1/events.");
            var messagesAfterRevoke = await SendAsync(client,
                Authorized(HttpMethod.Get, new Uri(origin, "/v1/messages"), deviceACredential), cancellationToken);
            Assert(messagesAfterRevoke.Status == HttpStatusCode.Unauthorized,
                "A revoked credential should be rejected by /v1/messages.");
        }
        finally
        {
            if (hostApp is not null)
            {
                try
                {
                    await hostApp.StopAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // Teardown is best effort; the host is disposed below regardless.
                }

                await hostApp.DisposeAsync();
            }

            identityToDispose?.Dispose();
            sharesToDispose?.Dispose();
            devicesToDispose?.Dispose();
            ProbeIdentity.TryDeletePersistentHardwareKey(stateDir);
            TryDelete(root);
        }
    }

    private static void ExpectMessageStoreException(Action action, int statusCode, string code)
    {
        try
        {
            action();
        }
        catch (MessageStoreException error)
        {
            Assert(error.StatusCode == statusCode && error.Code == code,
                $"Expected {statusCode}/{code} but got {error.StatusCode}/{error.Code}.");
            return;
        }

        throw new InvalidOperationException($"Expected MessageStoreException {statusCode}/{code} but none was thrown.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50, cancellationToken);
        }

        Assert(condition(), "The awaited condition did not become true before the timeout.");
    }

    private static SocketsHttpHandler CreateHandler(X509Certificate2 authority)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(authority);
        return new SocketsHttpHandler { UseProxy = false, SslOptions = { CertificateChainPolicy = policy } };
    }

    private static Task<(HttpStatusCode Status, string Body)> PostMessageAsync(HttpClient client, Uri origin,
        string bearer, object payload, CancellationToken cancellationToken) =>
        SendAsync(client, Authorized(HttpMethod.Post, new Uri(origin, "/v1/messages"), bearer, JsonBody(payload)),
            cancellationToken);

    private static Task<(HttpStatusCode Status, string Body)> GetMessagesAsync(HttpClient client, Uri origin,
        string bearer, CancellationToken cancellationToken) =>
        SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/messages"), bearer), cancellationToken);

    private static Task<(HttpStatusCode Status, string Body)> GetEventsAsync(HttpClient client, Uri origin,
        string bearer, CancellationToken cancellationToken) =>
        SendAsync(client, Authorized(HttpMethod.Get, new Uri(origin, "/v1/events?after=0"), bearer),
            cancellationToken);

    private static HttpRequestMessage Authorized(HttpMethod method, Uri uri, string bearer, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    private static StringContent JsonBody(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await client.SendAsync(request, cancellationToken))
        {
            return (response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }

    private static Task SendJsonAsync(ClientWebSocket socket, object payload, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)), WebSocketMessageType.Text, true,
            cancellationToken);

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("The control channel closed before the expected frame arrived.");
            }

            stream.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        return JsonDocument.Parse(stream.ToArray());
    }

    private static string? Prop(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetString()
        };
    }

    private static string NewIdentifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string CreateTempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hc-p3-" + Guid.NewGuid().ToString("N"));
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
