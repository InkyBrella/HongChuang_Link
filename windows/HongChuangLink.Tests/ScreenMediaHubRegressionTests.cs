using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 投屏媒体平面高危/中危缺陷回归测试套件：覆盖重连替换事件严格因果有序（0 乱序）、
/// 超 123 字节停止原因不触发 CloseOutputAsync 未捕获异常且不泄漏令牌桶会话计数、
/// 以及 StopActiveSessionAsync("host_stopped") 确定性单次送达 SessionStopped（H9 根因验证）。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class ScreenMediaHubRegressionTests
{
    [Fact]
    public async Task ScreenMediaHubOrderingLongCloseReasonAndDeterministicHostStopAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
        Console.WriteLine("PASS: ScreenMediaHub strict replace ordering (0 out-of-order), >123B close reason safety, and deterministic host_stopped delivery.");
    }

    private static async Task RunAsync(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "hcl-media-reg-" + Guid.NewGuid().ToString("N")[..8]);
        var stateDir = Path.Combine(root, "state");
        Directory.CreateDirectory(stateDir);
        try
        {
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            var mediaHub = new ScreenMediaHub();
            var limiter = new TransferTrafficLimiter();

            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
            Assert.True(devices.RecordDevice("media-reg-dev-1", null, "测试手机", "harmonyos", "127.0.0.1",
                "inst-media-reg", phoneSpki, "huks_tee"));

            var hostCtx = new HostContext
            {
                Identity = identity,
                DeviceName = "媒体回归电脑",
                Devices = devices,
                PairRequests = new PairRequestStore(),
                Control = new ControlChannelHub(),
                Shares = shares,
                ScreenMedia = mediaHub,
                TrafficLimiter = limiter,
                StorageRoot = root
            };

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, hostCtx);
            await app.StartAsync(ct);
            var origin = new Uri(app.Urls.Single());
            using var httpHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null
            };
            using var http = new HttpClient(httpHandler);
            using var wsInvoker = new HttpMessageInvoker(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null
            });

            async Task<string> MintSessionTokenAsync()
            {
                var clientNonce = RandomNumberGenerator.GetBytes(32);
                var chResp = await http.PostAsync(new Uri(origin, "/v1/auth/challenge"),
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        deviceId = "media-reg-dev-1",
                        clientNonce = Convert.ToHexStringLower(clientNonce)
                    }), Encoding.UTF8, "application/json"), ct);
                chResp.EnsureSuccessStatusCode();
                using var chDoc = JsonDocument.Parse(await chResp.Content.ReadAsStringAsync(ct));
                var challengeId = chDoc.RootElement.GetProperty("challengeId").GetString()!;
                var serverNonce = Convert.FromHexString(chDoc.RootElement.GetProperty("serverNonce").GetString()!);
                var transcript = DeviceSessionAuth.BuildClientChallengeTranscript("media-reg-dev-1", clientNonce, serverNonce,
                    Convert.FromBase64String(identity.ServerPublicKeyPin));
                var sig = phoneKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                var sessResp = await http.PostAsync(new Uri(origin, "/v1/auth/session"),
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        challengeId,
                        deviceId = "media-reg-dev-1",
                        signature = Convert.ToBase64String(sig)
                    }), Encoding.UTF8, "application/json"), ct);
                sessResp.EnsureSuccessStatusCode();
                using var sessDoc = JsonDocument.Parse(await sessResp.Content.ReadAsStringAsync(ct));
                return sessDoc.RootElement.GetProperty("sessionToken").GetString()!;
            }

            async Task<ClientWebSocket> ConnectMediaAsync(string sessionToken)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/ws-ticket"))
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", sessionToken);
                var tickResp = await http.SendAsync(req, ct);
                tickResp.EnsureSuccessStatusCode();
                using var tickDoc = JsonDocument.Parse(await tickResp.Content.ReadAsStringAsync(ct));
                var ticket = tickDoc.RootElement.GetProperty("wsTicket").GetString()!;
                var wsUri = new UriBuilder(origin) { Scheme = "wss", Path = "/v1/media/screen", Query = $"ticket={Uri.EscapeDataString(ticket)}" }.Uri;
                var ws = new ClientWebSocket();
                await ws.ConnectAsync(wsUri, wsInvoker, ct);
                return ws;
            }

            var sessionToken = await MintSessionTokenAsync();

            // 1) >123 UTF-8 byte stop reason must NOT throw unhandled ArgumentException or leak limiter session count.
            var longReason = new string('中', 80) + "_long_stop_reason_exceeding_rfc6455_123_bytes";
            var longStopObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLongStop(string devId, string reason) => longStopObserved.TrySetResult(reason);
            mediaHub.SessionStopped += OnLongStop;
            try
            {
                using var wsLong = await ConnectMediaAsync(sessionToken);
                var startBytes = Encoding.UTF8.GetBytes("""{"type":"screen.start","width":720,"height":1280,"fps":30,"bitrate":2000000,"tsvc":true}""");
                await wsLong.SendAsync(startBytes, WebSocketMessageType.Text, true, ct);
                var stopBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "screen.stop", reason = longReason }));
                await wsLong.SendAsync(stopBytes, WebSocketMessageType.Text, true, ct);
                var observedReason = await longStopObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(longReason, observedReason);
                // Wait briefly for server finally block to release limiter.
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                while (limiter.IsThrottlingActive && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(20, ct);
                }

                Assert.False(limiter.IsThrottlingActive);
            }
            finally
            {
                mediaHub.SessionStopped -= OnLongStop;
            }

            // 2) Rapid sequential replacement (30 reconnects): every replaced SessionStopped must fire strictly
            //    BEFORE the replacement SessionStarted (0 out-of-order events).
            var eventLog = new List<string>();
            var logLock = new object();
            void OnStartedOrder(ScreenSessionMetadata m) { lock (logLock) eventLog.Add($"START:{m.Width}"); }
            void OnStoppedOrder(string d, string r) { lock (logLock) eventLog.Add($"STOP:{r}"); }
            mediaHub.SessionStarted += OnStartedOrder;
            mediaHub.SessionStopped += OnStoppedOrder;
            var openSockets = new List<ClientWebSocket>();
            try
            {
                for (var i = 1; i <= 30; i++)
                {
                    if (i % 10 == 0)
                    {
                        // Also exercise a socket that connects and is replaced BEFORE sending screen.start:
                        // it must NOT emit an unmatched SessionStopped event.
                        var silentWs = await ConnectMediaAsync(sessionToken);
                        openSockets.Add(silentWs);
                        await Task.Delay(5, ct);
                    }

                    var ws = await ConnectMediaAsync(sessionToken);
                    openSockets.Add(ws);
                    var startPayload = Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(new { type = "screen.start", width = 700 + i, height = 1280, fps = 30, bitrate = 2000000, tsvc = true }));
                    await ws.SendAsync(startPayload, WebSocketMessageType.Text, true, ct);
                    // Wait until this session is registered before immediately replacing it.
                    var waitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                    while (mediaHub.ActiveSession?.Width != 700 + i && DateTimeOffset.UtcNow < waitDeadline)
                    {
                        await Task.Delay(5, ct);
                    }
                }

                // 3) Deterministic host_stopped delivery (H9): StopActiveSessionAsync must emit SessionStopped
                //    BEFORE returning and never double-fire when HandleWebSocketAsync finishes.
                var hostStopCount = 0;
                void CountHostStop(string d, string r)
                {
                    if (r == "host_stopped")
                    {
                        Interlocked.Increment(ref hostStopCount);
                    }
                }

                mediaHub.SessionStopped += CountHostStop;
                try
                {
                    await mediaHub.StopActiveSessionAsync("host_stopped");
                    // Immediately after StopActiveSessionAsync returns (before unsubscribing!), count MUST already be 1!
                    Assert.Equal(1, Volatile.Read(ref hostStopCount));
                    await Task.Delay(150, ct);
                    Assert.Equal(1, Volatile.Read(ref hostStopCount));
                }
                finally
                {
                    mediaHub.SessionStopped -= CountHostStop;
                }
            }
            finally
            {
                mediaHub.SessionStarted -= OnStartedOrder;
                mediaHub.SessionStopped -= OnStoppedOrder;
                foreach (var ws in openSockets)
                {
                    ws.Dispose();
                }
            }

            // Validate strict alternating causal order: every START must be followed by STOP before the next START.
            lock (logLock)
            {
                Assert.True(eventLog.Count >= 60, $"Expected 30 START + 30 STOP events, got {eventLog.Count}.");
                var activeOpen = false;
                foreach (var evt in eventLog)
                {
                    if (evt.StartsWith("START:", StringComparison.Ordinal))
                    {
                        Assert.False(activeOpen, $"Out-of-order START while previous session had not emitted STOP! Log: {string.Join(", ", eventLog)}");
                        activeOpen = true;
                    }
                    else if (evt.StartsWith("STOP:", StringComparison.Ordinal))
                    {
                        Assert.True(activeOpen, $"Out-of-order STOP arrived after next session already started or without active session! Log: {string.Join(", ", eventLog)}");
                        activeOpen = false;
                    }
                }
            }

            var drainDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
            while (limiter.IsThrottlingActive && DateTimeOffset.UtcNow < drainDeadline)
            {
                await Task.Delay(20, ct);
            }

            Assert.False(limiter.IsThrottlingActive);
            await app.StopAsync(ct);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
