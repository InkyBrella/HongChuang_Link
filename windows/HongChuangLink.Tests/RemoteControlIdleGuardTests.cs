using System.Net.WebSockets;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

public sealed class RemoteControlIdleGuardTests
{
    [Fact]
    public void IdleGuard_AutoDisablesWhenEnabledWithoutActivePresence()
    {
        var fired = new ManualResetEventSlim(false);
        using var guard = new RemoteControlIdleGuard(TimeSpan.FromMilliseconds(120));
        guard.AutoDisableRequested += fired.Set;

        guard.Update(remoteEnabled: true, hasActivePresence: false);

        Assert.NotNull(guard.DeadlineUtc);
        Assert.True(fired.Wait(TimeSpan.FromSeconds(2)));
        Assert.Null(guard.DeadlineUtc);
    }

    [Fact]
    public void IdleGuard_StaysActiveWhilePhoneRemainsOnRemotePage()
    {
        var fired = new ManualResetEventSlim(false);
        using var guard = new RemoteControlIdleGuard(TimeSpan.FromMilliseconds(120));
        guard.AutoDisableRequested += fired.Set;

        guard.Update(remoteEnabled: true, hasActivePresence: true);

        Assert.Null(guard.DeadlineUtc);
        Assert.False(fired.Wait(TimeSpan.FromMilliseconds(220)));
    }

    [Fact]
    public void IdleGuard_CancelsAndRestartsCountdownOnPresenceTransitions()
    {
        var fired = new ManualResetEventSlim(false);
        using var guard = new RemoteControlIdleGuard(TimeSpan.FromMilliseconds(250));
        guard.AutoDisableRequested += fired.Set;

        guard.Update(remoteEnabled: true, hasActivePresence: false);
        var firstDeadline = guard.DeadlineUtc;
        Assert.NotNull(firstDeadline);

        Thread.Sleep(100);
        guard.Update(remoteEnabled: true, hasActivePresence: true);
        Assert.Null(guard.DeadlineUtc);
        Assert.False(fired.Wait(TimeSpan.FromMilliseconds(220)));

        guard.Update(remoteEnabled: true, hasActivePresence: false);
        var secondDeadline = guard.DeadlineUtc;
        Assert.NotNull(secondDeadline);
        Assert.True(secondDeadline > firstDeadline);
        Assert.True(fired.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void IdleGuard_ManualDisableCancelsCountdown()
    {
        var fired = new ManualResetEventSlim(false);
        using var guard = new RemoteControlIdleGuard(TimeSpan.FromMilliseconds(120));
        guard.AutoDisableRequested += fired.Set;

        guard.Update(remoteEnabled: true, hasActivePresence: false);
        guard.Update(remoteEnabled: false, hasActivePresence: false);

        Assert.Null(guard.DeadlineUtc);
        Assert.False(fired.Wait(TimeSpan.FromMilliseconds(220)));
    }

    [Fact]
    public void ControlChannelHub_TracksAndClearsRemotePresenceAcrossSessionLifecycle()
    {
        var hub = new ControlChannelHub();
        var notifications = 0;
        hub.RemotePresenceChanged += () => Interlocked.Increment(ref notifications);

        Assert.False(hub.SetRemoteControlPresence("dev-1", true));
        Assert.False(hub.HasActiveRemoteControlPresence);

        using var socket1 = new StubWebSocket();
        using var socket2 = new StubWebSocket();

        hub.Register("dev-1", socket1, CancellationToken.None);
        Assert.True(hub.SetRemoteControlPresence("dev-1", true));
        Assert.True(hub.HasActiveRemoteControlPresence);
        Assert.False(hub.SetRemoteControlPresence("dev-1", true));
        Assert.Equal(1, notifications);

        // 替换会话应立即清空旧会话的操控停留状态
        hub.Register("dev-1", socket2, CancellationToken.None);
        Assert.False(hub.HasActiveRemoteControlPresence);
        Assert.Equal(2, notifications);

        // 重新上报后断开会话应清空状态
        Assert.True(hub.SetRemoteControlPresence("dev-1", true));
        Assert.True(hub.HasActiveRemoteControlPresence);
        hub.Unregister("dev-1", socket1); // 旧 socket 注销不得影响当前会话
        Assert.True(hub.HasActiveRemoteControlPresence);
        hub.Unregister("dev-1", socket2);
        Assert.False(hub.HasActiveRemoteControlPresence);
        Assert.Equal(0, hub.Count);
        Assert.Equal(4, notifications);
    }

    private sealed class StubWebSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
