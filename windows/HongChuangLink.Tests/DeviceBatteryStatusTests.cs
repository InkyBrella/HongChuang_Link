using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证控制通道设备内存态电量（batteryPercent / isCharging）的解析、变更节流、异常忽略与断线清理。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class DeviceBatteryStatusTests
{
    [Fact]
    public void TryUpdateBatteryStatus_ValidValuesTriggerStateChangedOnlyWhenModified()
    {
        var hub = new ControlChannelHub();
        using var socket = new FakeWebSocket();
        const string deviceId = "dev-battery-01";
        hub.Register(deviceId, socket, CancellationToken.None);

        var notifications = 0;
        hub.StateChanged += () => notifications++;

        Assert.Null(hub.GetBatteryStatus(deviceId));

        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(85), JsonBool(true)));
        Assert.Equal(new DeviceBatteryStatus(85, true), hub.GetBatteryStatus(deviceId));
        Assert.Equal(1, notifications);

        // 相同电量与充电态不得重复触发 StateChanged。
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(85), JsonBool(true)));
        Assert.Equal(1, notifications);

        // 仅充电状态变化时触发一次通知。
        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(85), JsonBool(false)));
        Assert.Equal(new DeviceBatteryStatus(85, false), hub.GetBatteryStatus(deviceId));
        Assert.Equal(2, notifications);

        // 边界值 0 与 100 均合法。
        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(0), JsonBool(false)));
        Assert.Equal(new DeviceBatteryStatus(0, false), hub.GetBatteryStatus(deviceId));
        Assert.Equal(3, notifications);

        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(100), JsonBool(true)));
        Assert.Equal(new DeviceBatteryStatus(100, true), hub.GetBatteryStatus(deviceId));
        Assert.Equal(4, notifications);
    }

    [Fact]
    public void TryUpdateBatteryStatus_InvalidOutOfRangeAndMissingFieldsAreIgnored()
    {
        var hub = new ControlChannelHub();
        using var socket = new FakeWebSocket();
        const string deviceId = "dev-battery-02";
        hub.Register(deviceId, socket, CancellationToken.None);

        var notifications = 0;
        hub.StateChanged += () => notifications++;

        Assert.False(hub.TryUpdateBatteryStatus(deviceId, null, null));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(-1), JsonBool(false)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(101), JsonBool(true)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, ParseJson("50.5"), JsonBool(true)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, ParseJson("\"50\""), JsonBool(true)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, ParseJson("true"), JsonBool(true)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, ParseJson("null"), JsonBool(true)));
        Assert.Null(hub.GetBatteryStatus(deviceId));
        Assert.Equal(0, notifications);

        // 缺失 isCharging 时默认 false。
        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(60), null));
        Assert.Equal(new DeviceBatteryStatus(60, false), hub.GetBatteryStatus(deviceId));
        Assert.Equal(1, notifications);

        Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(60), JsonBool(true)));
        Assert.Equal(new DeviceBatteryStatus(60, true), hub.GetBatteryStatus(deviceId));
        Assert.Equal(2, notifications);

        // 类型错误的 isCharging 或越界 batteryPercent 不覆盖已有有效状态。
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(60), ParseJson("\"invalid\"")));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(101), JsonBool(false)));
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(-5), JsonBool(false)));
        Assert.Equal(new DeviceBatteryStatus(60, true), hub.GetBatteryStatus(deviceId));
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task BatteryStatusClearedOnUnregisterReplaceDisconnectRevokeAndCloseAll()
    {
        var hub = new ControlChannelHub();
        const string deviceId = "dev-battery-03";

        // 未注册设备拒绝更新并保持 null。
        Assert.False(hub.TryUpdateBatteryStatus(deviceId, JsonInt(50), JsonBool(false)));
        Assert.Null(hub.GetBatteryStatus(deviceId));

        // 断线 Unregister 后清理。
        using (var ws1 = new FakeWebSocket())
        {
            hub.Register(deviceId, ws1, CancellationToken.None);
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(50), JsonBool(false)));
            hub.Unregister(deviceId, ws1);
            Assert.Null(hub.GetBatteryStatus(deviceId));
        }

        // 新会话替换旧会话时清除旧会话残留电量。
        using (var ws2 = new FakeWebSocket())
        using (var ws3 = new FakeWebSocket())
        {
            hub.Register(deviceId, ws2, CancellationToken.None);
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(77), JsonBool(true)));
            hub.Register(deviceId, ws3, CancellationToken.None);
            Assert.Null(hub.GetBatteryStatus(deviceId));
            hub.Unregister(deviceId, ws2); // 旧会话收尾不应影响新会话。
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(66), JsonBool(false)));
            Assert.Equal(new DeviceBatteryStatus(66, false), hub.GetBatteryStatus(deviceId));
            hub.Unregister(deviceId, ws3);
            Assert.Null(hub.GetBatteryStatus(deviceId));
        }

        // 手动断开 DisconnectAsync 立即清理。
        using (var ws4 = new FakeWebSocket())
        {
            hub.Register(deviceId, ws4, CancellationToken.None);
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(42), JsonBool(false)));
            Assert.True(await hub.DisconnectAsync(deviceId));
            Assert.Null(hub.GetBatteryStatus(deviceId));
        }

        // 撤销 RevokeAsync 立即清理。
        using (var ws5 = new FakeWebSocket())
        {
            hub.Register(deviceId, ws5, CancellationToken.None);
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(33), JsonBool(true)));
            await hub.RevokeAsync(deviceId);
            Assert.Null(hub.GetBatteryStatus(deviceId));
        }

        // CloseAll 清理全部。
        using (var ws6 = new FakeWebSocket())
        {
            hub.Register(deviceId, ws6, CancellationToken.None);
            Assert.True(hub.TryUpdateBatteryStatus(deviceId, JsonInt(90), JsonBool(false)));
            hub.CloseAll();
            Assert.Null(hub.GetBatteryStatus(deviceId));
        }
    }

    [Fact]
    public async Task ControlChannelEndToEnd_HelloAndPingUpdateBatteryAndPreserveLegacyCompatibility()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "hcl-battery-e2e-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(tempRoot, "state");
        var storageRoot = Path.Combine(tempRoot, "storage");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(storageRoot);

        try
        {
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
            const string deviceId = "dev-battery-e2e";
            Assert.True(devices.RecordDevice(deviceId, null, "电量测试手机", "harmonyos", "127.0.0.1",
                "inst-battery-e2e", phoneSpki, DeviceStore.KeyTierSoftware));

            var control = new ControlChannelHub();
            var context = new HostContext
            {
                Identity = identity,
                DeviceName = "Battery-PC",
                Devices = devices,
                PairRequests = new PairRequestStore(),
                Control = control,
                Shares = shares,
                StorageRoot = storageRoot,
                Events = new EventLogStore()
            };

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context);
            await app.StartAsync();
            try
            {
                var address = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                var port = new Uri(address).Port;

                using var http = CreatePinnedHttpClient(identity.ServerPublicKeyPin);
                var wsTicket = await AuthenticateAndGetWsTicketAsync(http, port, deviceId, phoneKey,
                    identity.ServerPublicKeyPin);

                using var ws = CreatePinnedWebSocket(identity.ServerPublicKeyPin);
                await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/v1/control?ticket={Uri.EscapeDataString(wsTicket)}"),
                    CancellationToken.None);

                // 读取服务端初始 hello 帧。
                using var serverHello = await ReceiveJsonAsync(ws);
                Assert.Equal("hello", serverHello.RootElement.GetProperty("type").GetString());

                var stateChanges = 0;
                control.StateChanged += () => Interlocked.Increment(ref stateChanges);

                // 旧版手机不带电量字段的 ping：正常回复 pong 且保持 null。
                await SendJsonAsync(ws, "{\"type\":\"ping\",\"ts\":1}");
                using (var pong1 = await ReceiveJsonAsync(ws))
                {
                    Assert.Equal("pong", pong1.RootElement.GetProperty("type").GetString());
                }

                Assert.Null(control.GetBatteryStatus(deviceId));
                Assert.Equal(0, Volatile.Read(ref stateChanges));

                // hello 上报有效电量与充电态，紧随一次无变化 ping 同步确认处理完毕。
                await SendJsonAsync(ws, "{\"type\":\"hello\",\"batteryPercent\":72,\"isCharging\":true}");
                await SendJsonAsync(ws, "{\"type\":\"ping\",\"ts\":2,\"batteryPercent\":72,\"isCharging\":true}");
                using (var pong2 = await ReceiveJsonAsync(ws))
                {
                    Assert.Equal("pong", pong2.RootElement.GetProperty("type").GetString());
                }

                Assert.Equal(new DeviceBatteryStatus(72, true), control.GetBatteryStatus(deviceId));
                Assert.Equal(1, Volatile.Read(ref stateChanges));

                // 类型错误与越界值静默忽略，仍正常回复 pong。
                await SendJsonAsync(ws, "{\"type\":\"ping\",\"ts\":3,\"batteryPercent\":\"bad\",\"isCharging\":\"yes\"}");
                using (var pong3 = await ReceiveJsonAsync(ws))
                {
                    Assert.Equal("pong", pong3.RootElement.GetProperty("type").GetString());
                }

                await SendJsonAsync(ws, "{\"type\":\"ping\",\"ts\":4,\"batteryPercent\":101,\"isCharging\":false}");
                using (var pong4 = await ReceiveJsonAsync(ws))
                {
                    Assert.Equal("pong", pong4.RootElement.GetProperty("type").GetString());
                }

                Assert.Equal(new DeviceBatteryStatus(72, true), control.GetBatteryStatus(deviceId));
                Assert.Equal(1, Volatile.Read(ref stateChanges));

                // 电量与充电态变更通过 ping 更新。
                await SendJsonAsync(ws, "{\"type\":\"ping\",\"ts\":5,\"batteryPercent\":15,\"isCharging\":false}");
                using (var pong5 = await ReceiveJsonAsync(ws))
                {
                    Assert.Equal("pong", pong5.RootElement.GetProperty("type").GetString());
                }

                Assert.Equal(new DeviceBatteryStatus(15, false), control.GetBatteryStatus(deviceId));
                Assert.Equal(2, Volatile.Read(ref stateChanges));

                // 断线后清理内存态电量。
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (control.GetBatteryStatus(deviceId) is not null && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }

                Assert.Null(control.GetBatteryStatus(deviceId));
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static JsonElement JsonInt(int value) => ParseJson(value.ToString());
    private static JsonElement JsonBool(bool value) => ParseJson(value ? "true" : "false");

    private static JsonElement ParseJson(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static async Task<string> AuthenticateAndGetWsTicketAsync(
        HttpClient http, int port, string deviceId, ECDsa phoneKey, string expectedServerPinBase64)
    {
        var clientNonceBytes = RandomNumberGenerator.GetBytes(32);
        using var challengeContent = new StringContent(
            JsonSerializer.Serialize(new { deviceId, clientNonce = Convert.ToHexStringLower(clientNonceBytes) }),
            Encoding.UTF8, "application/json");
        using var challengeResp = await http.PostAsync($"https://127.0.0.1:{port}/v1/auth/challenge",
            challengeContent);
        Assert.Equal(HttpStatusCode.OK, challengeResp.StatusCode);

        using var challengeDoc = JsonDocument.Parse(await challengeResp.Content.ReadAsStringAsync());
        var challengeId = challengeDoc.RootElement.GetProperty("challengeId").GetString()!;
        var serverNonceBytes = Convert.FromHexString(challengeDoc.RootElement.GetProperty("serverNonce").GetString()!);
        var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(
            deviceId, clientNonceBytes, serverNonceBytes, Convert.FromBase64String(expectedServerPinBase64));
        var signature = phoneKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        using var sessionContent = new StringContent(
            JsonSerializer.Serialize(new { challengeId, deviceId, signature = Convert.ToBase64String(signature) }),
            Encoding.UTF8, "application/json");
        using var sessionResp = await http.PostAsync($"https://127.0.0.1:{port}/v1/auth/session",
            sessionContent);
        Assert.Equal(HttpStatusCode.OK, sessionResp.StatusCode);

        using var sessionDoc = JsonDocument.Parse(await sessionResp.Content.ReadAsStringAsync());
        return sessionDoc.RootElement.GetProperty("wsTicket").GetString()!;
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

        var actualPin = Convert.ToBase64String(SHA256.HashData(x509.PublicKey.ExportSubjectPublicKeyInfo()));
        return string.Equals(actualPin, expectedServerPinBase64, StringComparison.Ordinal);
    }

    private static Task SendJsonAsync(ClientWebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket socket)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeoutCts.Token);
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return JsonDocument.Parse(stream.ToArray());
            }
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
