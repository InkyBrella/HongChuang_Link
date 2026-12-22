using System.Buffers;
using System.Buffers.Binary;
using HongChuangLink.Host;
using Microsoft.UI.Xaml;

namespace HongChuangLink.App;

/// <summary>
/// 投屏联动的分部实现：把诊断宿主的四个投屏事件与独立投屏窗口自动接通。
/// </summary>
public sealed partial class MainWindow
{
    private void AttachScreenShareHandlers()
    {
        _diagnostics.ScreenSessionStarted += OnScreenSessionStarted;
        _diagnostics.ScreenFrameReceived += OnScreenFrameReceived;
        _diagnostics.ScreenPrivacyChanged += OnScreenPrivacyChanged;
        _diagnostics.ScreenSessionStopped += OnScreenSessionStopped;
    }

    private void DetachScreenShareHandlers()
    {
        _diagnostics.ScreenSessionStarted -= OnScreenSessionStarted;
        _diagnostics.ScreenFrameReceived -= OnScreenFrameReceived;
        _diagnostics.ScreenPrivacyChanged -= OnScreenPrivacyChanged;
        _diagnostics.ScreenSessionStopped -= OnScreenSessionStopped;
    }

    private void OnOpenScreenShareWindowClick(object sender, RoutedEventArgs e)
    {
        var devName = _diagnostics.IsRunning && _diagnostics.Pairing is { IsPaired: true }
            ? "已配对鸿蒙手机"
            : "待连接鸿蒙手机";
        EnsureScreenShareWindow(devName)?.Activate();
    }

    private ScreenShareWindow EnsureScreenShareWindow(string deviceName)
    {
        if (_screenShareWindow is null)
        {
            var window = new ScreenShareWindow(deviceName, OnScreenShareStopCommanded);
            window.Closed += OnScreenShareWindowClosed;
            _screenShareWindow = window;
        }

        return _screenShareWindow;
    }

    private void OnScreenShareWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is ScreenShareWindow window)
        {
            window.Closed -= OnScreenShareWindowClosed;
        }

        if (ReferenceEquals(_screenShareWindow, sender))
        {
            _screenShareWindow = null;
        }
    }

    /// <summary>
    /// 投屏窗口内部触发停止（点击「结束共享」或关闭窗口）时的回调：异步停止宿主会话。
    /// 仅在窗口实际触发 Closed 事件时释放 _screenShareWindow 引用，避免点「结束共享」后二次投屏多开重复窗口或残窗阻塞退出。
    /// </summary>
    private void OnScreenShareStopCommanded(string reason)
    {
        if (_isClosingCleanedUp)
        {
            return;
        }

        _ = _diagnostics.StopScreenShareAsync(reason);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            ScenarioBannerText.Text = $"投屏会话已结束：{ScreenShareWindow.DescribeStopReason(reason)}（画面已清空）。";
        });
    }

    private void OnScreenSessionStarted(ScreenSessionMetadata metadata)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            var deviceName = string.IsNullOrWhiteSpace(metadata.DeviceName)
                ? "已配对鸿蒙手机"
                : metadata.DeviceName;
            var window = EnsureScreenShareWindow(deviceName);
            window.BeginSession(deviceName, metadata.DisplayWidth, metadata.DisplayHeight);
            window.Activate();
            ScenarioBannerText.Text = $"正在接收来自 {deviceName} 的单向无声投屏…";
        });
    }

    private void OnScreenFrameReceived(ScreenInboundPacket packet)
    {
        var window = _screenShareWindow;
        if (window is not null)
        {
            // 窗口接管缓冲所有权；未命中时本方法负责归还并回空 ACK。
            window.EnqueueMediaPacket(packet);
            return;
        }

        // 投屏窗口不存在：归还租用缓冲并回发 dropped ACK，保持手机侧反馈闭环。
        uint seq = packet.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(4, 4)) : 0;
        ArrayPool<byte>.Shared.Return(packet.Buffer);
        _ = packet.SendAckAsync(seq, packet.RecvUnixUs, 0, 0, true);
    }

    private void OnScreenPrivacyChanged(string deviceId, bool masked)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            _screenShareWindow?.SetPrivacyMasked(masked);
        });
    }

    private void OnScreenSessionStopped(string deviceId, string reason)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            _screenShareWindow?.HandleRemoteStopped(reason);
            ScenarioBannerText.Text = $"投屏会话已结束：{ScreenShareWindow.DescribeStopReason(reason)}（画面已清空）。";
        });
    }
}
