using System.Collections.Concurrent;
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
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 远端输入协议（无线触控板 + PPT 演示翻页器 + 媒体键遥控）白名单校验、限速保护与 WSS /v1/control 端到端测试。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class RemoteInputProtocolTests
{
    public static TheoryData<string, RemoteKeyAction> WhitelistActions => new()
    {
        { "ppt_prev", RemoteKeyAction.PptPrev },
        { "ppt_next", RemoteKeyAction.PptNext },
        { "ppt_start", RemoteKeyAction.PptStart },
        { "ppt_exit", RemoteKeyAction.PptExit },
        { "ppt_black", RemoteKeyAction.PptBlack },
        { "media_play_pause", RemoteKeyAction.MediaPlayPause },
        { "media_prev", RemoteKeyAction.MediaPrev },
        { "media_next", RemoteKeyAction.MediaNext },
        { "vol_up", RemoteKeyAction.VolUp },
        { "vol_down", RemoteKeyAction.VolDown },
        { "vol_mute", RemoteKeyAction.VolMute }
    };

    [Theory]
    [MemberData(nameof(WhitelistActions))]
    public void ParseAndValidateAcceptsAllElevenWhitelistedKeyActions(string wireAction, RemoteKeyAction expected)
    {
        var json = Encoding.UTF8.GetBytes($$"""{"type":"remote_input","kind":"key","action":"{{wireAction}}"}""");

        var ok = RemoteInputProtocol.ParseAndValidate(json, out var command, out var ignored, out var error);

        Assert.True(ok, error);
        Assert.False(ignored);
        Assert.NotNull(command);
        Assert.Equal(RemoteInputKind.Key, command.Kind);
        Assert.Equal(expected, command.Action);
        Assert.Equal(wireAction, RemoteInputProtocol.ToWireName(expected));
    }

    [Theory]
    [InlineData("""{"type":"remote_input","kind":"key","action":"PPT_NEXT"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":" ppt_next"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next "}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ctrl+alt+del"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"win+r"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"powershell"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"a"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"enter"}""")]
    [InlineData("""{"type":"remote_input","kind":"key"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","vkCode":65}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","scanCode":30}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","text":"hello"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","macro":"ctrl+c"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","action":"cmd"}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":"ppt_next","dx":1}""")]
    [InlineData("""{"type":"remote_input","kind":"key","action":123}""")]
    [InlineData("""{"type":"remote_input","kind":"exec","cmd":"calc.exe"}""")]
    public void ParseAndValidateRejectsArbitraryKeysMacrosCaseVariantsAndExtraFields(string rawJson)
    {
        var ok = RemoteInputProtocol.ParseAndValidate(Encoding.UTF8.GetBytes(rawJson),
            out var command, out var ignored, out var error);

        Assert.False(ok);
        Assert.Null(command);
        Assert.False(ignored);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("left", RemoteMouseButton.Left)]
    [InlineData("right", RemoteMouseButton.Right)]
    [InlineData("double_left", RemoteMouseButton.DoubleLeft)]
    [InlineData("left_down", RemoteMouseButton.LeftDown)]
    [InlineData("left_up", RemoteMouseButton.LeftUp)]
    public void ParseAndValidateAcceptsWhitelistedClickButtons(string wireButton, RemoteMouseButton expected)
    {
        var json = Encoding.UTF8.GetBytes($$"""{"type":"remote_input","kind":"click","button":"{{wireButton}}"}""");

        var ok = RemoteInputProtocol.ParseAndValidate(json, out var command, out var ignored, out var error);

        Assert.True(ok, error);
        Assert.False(ignored);
        Assert.NotNull(command);
        Assert.Equal(RemoteInputKind.Click, command.Kind);
        Assert.Equal(expected, command.Button);
        Assert.Equal(wireButton, RemoteInputProtocol.ToWireName(expected));
    }

    [Theory]
    [InlineData("""{"type":"remote_input","kind":"click","button":"middle"}""")]
    [InlineData("""{"type":"remote_input","kind":"click","button":"LEFT"}""")]
    [InlineData("""{"type":"remote_input","kind":"click"}""")]
    [InlineData("""{"type":"remote_input","kind":"click","button":"left","dx":1}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":321,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":-321,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":0,"dy":321}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":0,"dy":-321}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":12}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dy":-4}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":NaN,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":"NaN","dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":1e309,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":null,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":true,"dy":0}""")]
    [InlineData("""{"type":"remote_input","kind":"move","dx":1,"dy":2,"button":"left"}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll","dy":601}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll","dy":-601}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll"}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll","dy":NaN}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll","dy":"Infinity"}""")]
    [InlineData("""{"type":"remote_input","kind":"scroll","dy":120,"dx":1}""")]
    public void ParseAndValidateRejectsOutOfRangeNaNAndMissingFields(string rawJson)
    {
        var ok = RemoteInputProtocol.ParseAndValidate(Encoding.UTF8.GetBytes(rawJson),
            out var command, out var ignored, out var error);

        Assert.False(ok);
        Assert.Null(command);
        Assert.False(ignored);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ParseAndValidateHandlesBoundariesRoundingAndZeroIgnore()
    {
        Assert.True(RemoteInputProtocol.ParseAndValidate(
            """{"type":"remote_input","kind":"move","dx":0,"dy":0}"""u8,
            out var zeroMove, out var zeroMoveIgnored, out var err1), err1);
        Assert.Null(zeroMove);
        Assert.True(zeroMoveIgnored);

        Assert.True(RemoteInputProtocol.ParseAndValidate(
            """{"type":"remote_input","kind":"scroll","dy":0}"""u8,
            out var zeroScroll, out var zeroScrollIgnored, out var err2), err2);
        Assert.Null(zeroScroll);
        Assert.True(zeroScrollIgnored);

        Assert.True(RemoteInputProtocol.ParseAndValidate(
            """{"type":"remote_input","kind":"move","dx":320,"dy":-320}"""u8,
            out var maxMove, out var maxMoveIgnored, out var err3), err3);
        Assert.False(maxMoveIgnored);
        Assert.Equal(320, maxMove!.Dx);
        Assert.Equal(-320, maxMove.Dy);

        Assert.True(RemoteInputProtocol.ParseAndValidate(
            """{"type":"remote_input","kind":"move","dx":12.4,"dy":-4.6}"""u8,
            out var roundedMove, out _, out var err4), err4);
        Assert.Equal(12, roundedMove!.Dx);
        Assert.Equal(-5, roundedMove.Dy);

        Assert.True(RemoteInputProtocol.ParseAndValidate(
            """{"type":"remote_input","kind":"scroll","dy":-600}"""u8,
            out var maxScroll, out _, out var err5), err5);
        Assert.Equal(-600, maxScroll!.Dy);
    }

    [Fact]
    public void RateLimiterEnforcesPerDeviceAndPerKindWindows()
    {
        long nowMs = 1_000;
        var limiter = new RemoteInputRateLimiter(monotonicMsProvider: () => nowMs);

        // move <= 120/s
        for (var i = 0; i < 120; i++)
        {
            Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Move));
        }
        Assert.False(limiter.TryConsume("dev-a", RemoteInputKind.Move));
        // 另一设备不受影响
        Assert.True(limiter.TryConsume("dev-b", RemoteInputKind.Move));

        // scroll <= 60/s
        for (var i = 0; i < 60; i++)
        {
            Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Scroll));
        }
        Assert.False(limiter.TryConsume("dev-a", RemoteInputKind.Scroll));

        // click 与 key 共享 <= 20/s 配额
        for (var i = 0; i < 10; i++)
        {
            Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Click));
            Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Key));
        }
        Assert.False(limiter.TryConsume("dev-a", RemoteInputKind.Key));
        Assert.False(limiter.TryConsume("dev-a", RemoteInputKind.Click));

        // 推进 1000ms 后滑动窗口释放
        nowMs += 1_000;
        Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Move));
        Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Scroll));
        Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Key));

        // RemoveDevice 清理后配额重置
        for (var i = 0; i < 19; i++)
        {
            Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Key));
        }
        Assert.False(limiter.TryConsume("dev-a", RemoteInputKind.Key));
        limiter.RemoveDevice("dev-a");
        Assert.True(limiter.TryConsume("dev-a", RemoteInputKind.Key));
    }

    [Fact]
    public async Task ControlChannelRejectsRemoteInputWhenNoHandlerAndPreservesLegacyPingPongOrder()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WithPersistentHostAsync(handler: null, async (app, context, deviceId, phoneKey) =>
        {
            var port = new Uri(app.Urls.First()).Port;
            using var http = CreatePinnedHttpClient(context.Identity.ServerPublicKeyPin);
            var (_, wsTicket) = await AuthenticatePhoneAsync(http, port, deviceId, phoneKey,
                context.Identity.ServerPublicKeyPin, cts.Token);

            using var ws = CreatePinnedWebSocket(context.Identity.ServerPublicKeyPin);
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/v1/control?ticket={Uri.EscapeDataString(wsTicket)}"),
                cts.Token);

            // 未注入 handler 时保持 hello -> ping -> pong 原有帧序。
            using (var hello = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("hello", hello.RootElement.GetProperty("type").GetString());
            }

            await SendJsonAsync(ws, """{"type":"ping","ts":7}""", cts.Token);
            using (var pong = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
                Assert.Equal(7, pong.RootElement.GetProperty("ts").GetInt64());
            }

            // 未授权/未注入处理器时收到 remote_input 必须回发 disabled。
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"ppt_next"}""", cts.Token);
            using (var state = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", state.RootElement.GetProperty("type").GetString());
                Assert.False(state.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("disabled", state.RootElement.GetProperty("reason").GetString());
            }
        }, cts.Token);
    }

    [Fact]
    public async Task ControlChannelEnforcesToggleWhitelistRateLimitUipiEmergencyStopAndDisconnectRevoke()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fakeHandler = new FakeRemoteInputHandler();
        await WithPersistentHostAsync(fakeHandler, async (app, context, deviceId, phoneKey) =>
        {
            var port = new Uri(app.Urls.First()).Port;
            using var http = CreatePinnedHttpClient(context.Identity.ServerPublicKeyPin);
            var (_, wsTicket) = await AuthenticatePhoneAsync(http, port, deviceId, phoneKey,
                context.Identity.ServerPublicKeyPin, cts.Token);

            using var ws = CreatePinnedWebSocket(context.Identity.ServerPublicKeyPin);
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/v1/control?ticket={Uri.EscapeDataString(wsTicket)}"),
                cts.Token);

            // 1. hello 后立即推送默认禁用状态 remote_control_state(false, "disabled")。
            using (var hello = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("hello", hello.RootElement.GetProperty("type").GetString());
            }
            using (var initialState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", initialState.RootElement.GetProperty("type").GetString());
                Assert.False(initialState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("disabled", initialState.RootElement.GetProperty("reason").GetString());
            }

            // 2. 默认关闭时发送合法指令绝不执行并回发 disabled。
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"click","button":"left"}""", cts.Token);
            using (var deniedState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", deniedState.RootElement.GetProperty("type").GetString());
                Assert.False(deniedState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("disabled", deniedState.RootElement.GetProperty("reason").GetString());
            }
            Assert.Empty(fakeHandler.Executed);

            // 3. 启用开关并广播状态变更。
            fakeHandler.SetEnabled(true);
            await context.Control.BroadcastRemoteControlStateAsync(true, RemoteInputProtocol.ReasonEnabled, cts.Token);
            using (var enabledState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", enabledState.RootElement.GetProperty("type").GetString());
                Assert.True(enabledState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("enabled", enabledState.RootElement.GetProperty("reason").GetString());
            }

            // 4. 非法帧、越界偏移、全 0 移动、额外字段均不执行；合法帧按顺序执行。
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"rm -rf /"}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"ppt_next","vkCode":13}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"move","dx":999,"dy":0}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"move","dx":0,"dy":0}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"move","dx":12,"dy":-4}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"scroll","dy":-120}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"click","button":"double_left"}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"ppt_next"}""", cts.Token);

            // 用 ping/pong 作为屏障等待前面控制帧全部处理完毕。
            await SendJsonAsync(ws, """{"type":"ping","ts":101}""", cts.Token);
            using (var pong = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
            }

            var executed = fakeHandler.Executed.ToArray();
            Assert.Equal(4, executed.Length);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Move, Dx: 12, Dy: -4), executed[0]);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Scroll, Dy: -120), executed[1]);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Click, Button: RemoteMouseButton.DoubleLeft), executed[2]);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Key, Action: RemoteKeyAction.PptNext), executed[3]);

            // 5. 模拟 UIPI 拦截时绝不伪造成功并回发 reason="uipi_blocked"。
            fakeHandler.NextErrorReason = RemoteInputProtocol.ReasonUipiBlocked;
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"ppt_start"}""", cts.Token);
            using (var uipiState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", uipiState.RootElement.GetProperty("type").GetString());
                Assert.True(uipiState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("uipi_blocked", uipiState.RootElement.GetProperty("reason").GetString());
            }

            // 6. 限速保护：click/key 1 秒窗口上限 20 次（前面已消费 2 次，剩余最多 18 次）。
            fakeHandler.NextErrorReason = null;
            fakeHandler.Clear();
            context.Control.ClearRemoteInputDevice(deviceId);
            for (var i = 0; i < 25; i++)
            {
                await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"vol_up"}""", cts.Token);
            }
            await SendJsonAsync(ws, """{"type":"ping","ts":102}""", cts.Token);
            using (var pong = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
            }
            Assert.Equal(RemoteInputProtocol.MaxClickOrKeyPerSecond, fakeHandler.Executed.Count);

            // 7. 急停立即禁用且后续 remote_input 被拒并回发 disabled。
            fakeHandler.Clear();
            fakeHandler.EmergencyStop();
            Assert.False(fakeHandler.IsEnabled);
            Assert.Equal(1, fakeHandler.EmergencyStopCount);

            await SendJsonAsync(ws, """{"type":"remote_input","kind":"key","action":"ppt_exit"}""", cts.Token);
            using (var stoppedState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", stoppedState.RootElement.GetProperty("type").GetString());
                Assert.False(stoppedState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("disabled", stoppedState.RootElement.GetProperty("reason").GetString());
            }
            Assert.Empty(fakeHandler.Executed);

            // 8. 手动断开连接同步推送 remote_control_state(false, "disconnected") 与 disconnect 帧，并触发 held-input 安全释放。
            var heldBeforeDisconnect = fakeHandler.ReleaseHeldCount;
            Assert.True(await context.Control.DisconnectAsync(deviceId, cts.Token));
            Assert.True(fakeHandler.ReleaseHeldCount > heldBeforeDisconnect);
            using (var discState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", discState.RootElement.GetProperty("type").GetString());
                Assert.False(discState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("disconnected", discState.RootElement.GetProperty("reason").GetString());
            }
            using (var discFrame = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("disconnect", discFrame.RootElement.GetProperty("type").GetString());
            }

            // 9. 重新连接后撤销授权同步推送 remote_control_state(false, "revoked") 与 revoked 帧。
            var (_, wsTicket2) = await AuthenticatePhoneAsync(http, port, deviceId, phoneKey,
                context.Identity.ServerPublicKeyPin, cts.Token);
            using var ws2 = CreatePinnedWebSocket(context.Identity.ServerPublicKeyPin);
            await ws2.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/v1/control?ticket={Uri.EscapeDataString(wsTicket2)}"),
                cts.Token);
            using (var hello2 = await ReceiveJsonFrameAsync(ws2, cts.Token))
            {
                Assert.Equal("hello", hello2.RootElement.GetProperty("type").GetString());
            }
            using (var state2 = await ReceiveJsonFrameAsync(ws2, cts.Token))
            {
                Assert.Equal("remote_control_state", state2.RootElement.GetProperty("type").GetString());
                Assert.False(state2.RootElement.GetProperty("enabled").GetBoolean());
            }

            await context.Control.RevokeAsync(deviceId, cts.Token);
            using (var revState = await ReceiveJsonFrameAsync(ws2, cts.Token))
            {
                Assert.Equal("remote_control_state", revState.RootElement.GetProperty("type").GetString());
                Assert.False(revState.RootElement.GetProperty("enabled").GetBoolean());
                Assert.Equal("revoked", revState.RootElement.GetProperty("reason").GetString());
            }
            using (var revFrame = await ReceiveJsonFrameAsync(ws2, cts.Token))
            {
                Assert.Equal("revoked", revFrame.RootElement.GetProperty("type").GetString());
            }
        }, cts.Token);
    }

    [Fact]
    public async Task ControlChannelExecutesLeftDownDragAndReleasesHeldInputsOnDisconnect()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fakeHandler = new FakeRemoteInputHandler();
        await WithPersistentHostAsync(fakeHandler, async (app, context, deviceId, phoneKey) =>
        {
            var httpPort = new Uri(app.Urls.First()).Port;
            using var http = CreatePinnedHttpClient(context.Identity.ServerPublicKeyPin);
            var (_, ticket) = await AuthenticatePhoneAsync(http, httpPort, deviceId, phoneKey,
                context.Identity.ServerPublicKeyPin, cts.Token);

            using var ws = CreatePinnedWebSocket(context.Identity.ServerPublicKeyPin);
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{httpPort}/v1/control?ticket={Uri.EscapeDataString(ticket)}"),
                cts.Token);
            using (var hello = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("hello", hello.RootElement.GetProperty("type").GetString());
            }
            using (var initState = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("remote_control_state", initState.RootElement.GetProperty("type").GetString());
            }

            fakeHandler.SetEnabled(true);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"click","button":"left_down"}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"move","dx":24,"dy":10}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"click","button":"left_up"}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"ping","ts":103}""", cts.Token);
            using (var pong = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("pong", pong.RootElement.GetProperty("type").GetString());
            }

            var executed = fakeHandler.Executed.ToArray();
            Assert.Equal(3, executed.Length);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Click, Button: RemoteMouseButton.LeftDown), executed[0]);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Move, Dx: 24, Dy: 10), executed[1]);
            Assert.Equal(new RemoteInputCommand(RemoteInputKind.Click, Button: RemoteMouseButton.LeftUp), executed[2]);

            // 模拟按住左键拖拽过程中断连，必须触发 ReleaseHeldInputs 防止左键卡死。
            var heldBeforeDisconnect = fakeHandler.ReleaseHeldCount;
            await SendJsonAsync(ws, """{"type":"remote_input","kind":"click","button":"left_down"}""", cts.Token);
            await SendJsonAsync(ws, """{"type":"ping","ts":104}""", cts.Token);
            using (var heldPong = await ReceiveJsonFrameAsync(ws, cts.Token))
            {
                Assert.Equal("pong", heldPong.RootElement.GetProperty("type").GetString());
            }
            Assert.True(await context.Control.DisconnectAsync(deviceId, cts.Token));
            Assert.True(fakeHandler.ReleaseHeldCount > heldBeforeDisconnect);
        }, cts.Token);
    }

    private static async Task WithPersistentHostAsync(
        IRemoteInputHandler? handler,
        Func<WebApplication, HostContext, string, ECDsa, Task> body,
        CancellationToken cancellationToken)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "hcl-remote-input-" + Guid.NewGuid().ToString("N"));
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
            const string deviceId = "dev-remote-input-01";
            Assert.True(devices.RecordDevice(deviceId, null, "测试手机", "harmonyos", "127.0.0.1",
                "inst-remote-01", phoneSpki, DeviceStore.KeyTierSoftware));

            var context = new HostContext
            {
                Identity = identity,
                DeviceName = "RemoteInput-PC",
                Devices = devices,
                PairRequests = new PairRequestStore(),
                Control = new ControlChannelHub(),
                Shares = shares,
                StorageRoot = storageRoot,
                Events = new EventLogStore(),
                RemoteInputHandler = handler
            };

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, context);
            await app.StartAsync(cancellationToken);
            try
            {
                await body(app, context, deviceId, phoneKey);
            }
            finally
            {
                await app.StopAsync(CancellationToken.None);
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

    private static async Task<(string SessionToken, string WsTicket)> AuthenticatePhoneAsync(
        HttpClient http, int port, string deviceId, ECDsa phoneKey, string expectedServerPinBase64,
        CancellationToken cancellationToken)
    {
        var clientNonceBytes = RandomNumberGenerator.GetBytes(32);
        using var challengeContent = new StringContent(
            JsonSerializer.Serialize(new { deviceId, clientNonce = Convert.ToHexStringLower(clientNonceBytes) }),
            Encoding.UTF8, "application/json");
        using var challengeResp = await http.PostAsync($"https://127.0.0.1:{port}/v1/auth/challenge",
            challengeContent, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, challengeResp.StatusCode);

        using var challengeDoc = JsonDocument.Parse(await challengeResp.Content.ReadAsStringAsync(cancellationToken));
        var challengeId = challengeDoc.RootElement.GetProperty("challengeId").GetString()!;
        var serverNonceBytes = Convert.FromHexString(challengeDoc.RootElement.GetProperty("serverNonce").GetString()!);
        var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(
            deviceId, clientNonceBytes, serverNonceBytes, Convert.FromBase64String(expectedServerPinBase64));
        var signature = phoneKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        using var sessionContent = new StringContent(
            JsonSerializer.Serialize(new { challengeId, deviceId, signature = Convert.ToBase64String(signature) }),
            Encoding.UTF8, "application/json");
        using var sessionResp = await http.PostAsync($"https://127.0.0.1:{port}/v1/auth/session",
            sessionContent, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, sessionResp.StatusCode);

        using var sessionDoc = JsonDocument.Parse(await sessionResp.Content.ReadAsStringAsync(cancellationToken));
        return (sessionDoc.RootElement.GetProperty("sessionToken").GetString()!,
            sessionDoc.RootElement.GetProperty("wsTicket").GetString()!);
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

    private static Task SendJsonAsync(ClientWebSocket socket, string json, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellationToken);

    private static async Task<JsonDocument> ReceiveJsonFrameAsync(
        ClientWebSocket socket, CancellationToken cancellationToken)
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

    private sealed class FakeRemoteInputHandler : IRemoteInputHandler
    {
        private volatile bool _enabled;
        private int _emergencyStopCount;
        private int _releaseHeldCount;

        public ConcurrentQueue<RemoteInputCommand> Executed { get; } = new();
        public string? NextErrorReason { get; set; }
        public bool IsEnabled => _enabled;
        public int EmergencyStopCount => Volatile.Read(ref _emergencyStopCount);
        public int ReleaseHeldCount => Volatile.Read(ref _releaseHeldCount);

        public void SetEnabled(bool enabled) => _enabled = enabled;

        public bool TryExecute(string deviceId, RemoteInputCommand command, out string? errorReason)
        {
            if (!_enabled)
            {
                errorReason = RemoteInputProtocol.ReasonDisabled;
                return false;
            }

            if (NextErrorReason is { } forcedError)
            {
                errorReason = forcedError;
                return false;
            }

            Executed.Enqueue(command);
            errorReason = null;
            return true;
        }

        public void ReleaseHeldInputs() => Interlocked.Increment(ref _releaseHeldCount);

        public void EmergencyStop()
        {
            _enabled = false;
            Interlocked.Increment(ref _emergencyStopCount);
        }

        public void Clear() => Executed.Clear();
    }
}
