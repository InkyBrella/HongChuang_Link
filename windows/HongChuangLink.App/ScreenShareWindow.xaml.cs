using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using HongChuangLink.Host;
using HongChuangLink.Media;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;

namespace HongChuangLink.App;

/// <summary>
/// 独立投屏窗口：在专用解码线程上消费宿主转发的媒体帧，解码不可跳、呈现可跳，
/// 并通过单槽原子交换把最新 BGRA 帧交给 UI 线程写入 WriteableBitmap 呈现。
/// </summary>
public sealed partial class ScreenShareWindow : Window
{
    private readonly object _pipelineGate = new();

    private readonly Action<string>? _onStopCommand;
    private readonly DispatcherTimer _hudTimer = new();

    private Channel<ScreenInboundPacket>? _packetChannel;
    private CancellationTokenSource? _decodeCts;
    private Thread? _decodeThread;
    private long _sessionGeneration;
    private volatile bool _pipelineStopped;
    private bool _stopInvoked;
    private bool _isPrivacyMasked;
    private bool _hudVisible;

    // 解码线程与 UI 线程之间交换的单槽最新 BGRA 帧。
    private PendingBgraFrame? _latestBgraFrame;

    // 仅由 UI 线程访问的呈现资源。
    private WriteableBitmap? _writeableBitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;

    // 手机物理屏长边/短边比（仅 UI 线程访问），0 表示未知并按帧宽高比回退。
    private double _peerDisplayAspect;

    // 当前实际呈现视口尺寸（像素），用于 HUD 对比原始编码尺寸。
    private long _lastViewportWidth;
    private long _lastViewportHeight;

    // 实时指标统计：跨线程访问的字段一律使用 Interlocked。
    private long _rxFrameCount;
    private long _rxByteCount;
    private long _renderFrameCount;
    private long _skippedRenderCount;
    private long _skippedDecodeCount;
    private long _lastWidth;
    private long _lastHeight;
    private long _lastRotation;
    private long _lastDegradation;
    private long _lastCapToEncUs;
    private long _lastDecodeUs;
    private long _lastConvertUs;
    private long _lastPresentUs;
    private long _lastUiDispatchUs;

    // HUD 刷新窗口内的基线值，仅由 UI 线程访问。
    private long _hudLastTimestamp;
    private long _hudLastRxFrames;
    private long _hudLastRxBytes;
    private long _hudLastRenderFrames;

    public string CurrentState { get; private set; } = "connecting";

    public ScreenShareWindow(string deviceName = "待连接鸿蒙手机", Action<string>? onStopCommand = null)
    {
        InitializeComponent();
        ApplyBrandIcons();
        WindowTitleBarThemeHelper.Apply(this, isDark: true, Windows.UI.Color.FromArgb(0xFF, 0x14, 0x1A, 0x24));
        _onStopCommand = onStopCommand;
        DeviceTitleText.Text = deviceName;
        ResizeWindowForDpi(860, 680);
        Closed += OnWindowClosed;
        _hudTimer.Interval = TimeSpan.FromMilliseconds(250);
        _hudTimer.Tick += OnHudTimerTick;
        _hudTimer.Start();
        ApplyState("connecting", null);
    }

    private void ApplyBrandIcons()
    {
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }

            var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.png");
            if (File.Exists(pngPath))
            {
                BrandLogoImage.Source = new BitmapImage(new Uri(pngPath));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            // Keep screen-share window startup resilient if local icon assets are unavailable or locked.
        }
    }

    /// <summary>
    /// 手机侧发起新的共享会话：先彻底清停旧解码管线与位图残留，再更新设备名并回到等待首帧状态。
    /// 可在 UI 线程或线程池线程上调用。
    /// </summary>
    public void BeginSession(string deviceName, int displayWidth = 0, int displayHeight = 0)
    {
        void ApplyOnUi()
        {
            // Always tear down any prior decode thread / bounded channel / cached BGRA frame before
            // starting a fresh session so generation IDs stay in sync and a dirty H.264 decoder is never reused.
            ClearAndStop("connecting", "手机已同意投屏，首帧到达后自动按原始比例显示。");
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                DeviceTitleText.Text = deviceName.Trim();
            }

            if (displayWidth > 0 && displayHeight > 0)
            {
                double ratio = Math.Max(displayWidth, displayHeight) / (double)Math.Min(displayWidth, displayHeight);
                _peerDisplayAspect = ratio >= 1.2 && ratio <= 3.2 ? ratio : 0;
            }
            else
            {
                _peerDisplayAspect = 0;
            }

            _stopInvoked = false;
            _isPrivacyMasked = false;
            lock (_pipelineGate)
            {
                Interlocked.Increment(ref _sessionGeneration);
                _pipelineStopped = false;
            }

            ApplyState("connecting", null);
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            ApplyOnUi();
        }
        else
        {
            DispatcherQueue.TryEnqueue(ApplyOnUi);
        }
    }

    /// <summary>
    /// 将宿主转发的一个媒体帧交给专用解码线程处理。可在线程池线程上调用；
    /// 本方法始终接管缓冲所有权，调用方无需归还。
    /// </summary>
    public void EnqueueMediaPacket(ScreenInboundPacket packet)
    {
        lock (_pipelineGate)
        {
            if (_pipelineStopped)
            {
                ReturnDroppedPacket(packet);
                return;
            }

            var channel = EnsureDecodeLoopStarted();
            if (!channel.Writer.TryWrite(packet))
            {
                // 有界通道已满：丢弃本帧并回发 dropped ACK，避免解码线程继续积压。
                ReturnDroppedPacket(packet);
            }
        }
    }

    /// <summary>
    /// 手机侧切换隐私遮罩。可在 UI 线程或线程池线程上调用。
    /// </summary>
    public void SetPrivacyMasked(bool masked)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            SetPrivacyMaskedOnUi(masked);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => SetPrivacyMaskedOnUi(masked));
        }
    }

    /// <summary>
    /// 远端会话结束（手机停止、断网超时、设备撤销等）：立即清屏并回到已结束状态。
    /// 可在 UI 线程或线程池线程上调用（已在 UI 线程时同步执行，严禁二次入队导致旧 STOP 越过新 START）。
    /// </summary>
    public void HandleRemoteStopped(string reason)
    {
        void ApplyOnUi()
        {
            if (_pipelineStopped && CurrentState == "stopped")
            {
                return;
            }

            ClearAndStop("stopped", $"投屏已结束：{DescribeStopReason(reason)}，历史画面已立即清除。");
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            ApplyOnUi();
        }
        else
        {
            DispatcherQueue.TryEnqueue(ApplyOnUi);
        }
    }

    public void ApplyState(string state, string? customReason)
    {
        CurrentState = state;
        if (state == "streaming")
        {
            VideoStageViewbox.Visibility = Visibility.Visible;
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            WaitingRing.IsActive = false;
            StateBadgeText.Text = "共享中";
            StopShareButton.IsEnabled = true;
            PrivacyOverlayBorder.Visibility = _isPrivacyMasked ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        // 非 streaming 状态一律清空/隐藏画面容器，不留历史帧
        VideoStageViewbox.Visibility = Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Visible;

        if (state == "connecting")
        {
            WaitingRing.IsActive = true;
            WaitingRing.Visibility = Visibility.Visible;
            StateBadgeText.Text = "等待首帧";
            PlaceholderTitleText.Text = "正在等待手机首帧画面…";
            PlaceholderHintText.Text = customReason ?? "手机已同意投屏，首帧到达后自动按原始比例显示。";
            StopShareButton.IsEnabled = true;
        }
        else if (state == "failed")
        {
            WaitingRing.IsActive = false;
            WaitingRing.Visibility = Visibility.Collapsed;
            StateBadgeText.Text = "连接中断";
            PlaceholderTitleText.Text = "投屏已中断，画面已清空";
            PlaceholderHintText.Text = customReason ?? "H.264 解码异常或局域网媒体连接断开，请在手机端重新发起共享。";
            StopShareButton.IsEnabled = false;
        }
        else
        {
            WaitingRing.IsActive = false;
            WaitingRing.Visibility = Visibility.Collapsed;
            StateBadgeText.Text = "已结束";
            PlaceholderTitleText.Text = "屏幕共享已结束，历史画面已清除";
            PlaceholderHintText.Text = customReason ?? "本次单向无声投屏会话已关闭，再次投屏需在手机端重新确认授权。";
            StopShareButton.IsEnabled = false;
        }
    }

    public void SetFullScreen(bool enable)
    {
        if (enable)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            FullScreenButton.Content = "退出全屏 (Esc)";
        }
        else
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            FullScreenButton.Content = "全屏 (Esc 退出)";
        }
    }

    /// <summary>
    /// 六种停止来源共用的立即清屏逻辑：取消解码线程、释放解码器（由解码线程在退出时完成）、
    /// 排空并归还通道缓冲、清空 NV12 缓冲、抹掉位图引用并隐藏画面容器，绝不保留最后一帧。
    /// 必须在 UI 线程调用。
    /// </summary>
    private void ClearAndStop(string state, string reason)
    {
        CancellationTokenSource? cts;
        Channel<ScreenInboundPacket>? channel;
        lock (_pipelineGate)
        {
            Interlocked.Increment(ref _sessionGeneration);
            _pipelineStopped = true;
            cts = _decodeCts;
            _decodeCts = null;
            channel = _packetChannel;
            _packetChannel = null;
            _decodeThread = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        channel?.Writer.TryComplete();

        // 排空并归还通道内所有租用缓冲，绝不泄漏。
        if (channel is not null)
        {
            DrainChannelBuffers(channel);
        }

        // 取回并归还未被 UI 呈现的 BGRA 缓冲。
        var pending = Interlocked.Exchange(ref _latestBgraFrame, null);
        if (pending is not null)
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }

        _isPrivacyMasked = false;
        VideoImage.Source = null;
        _writeableBitmap = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        Interlocked.Exchange(ref _lastViewportWidth, 0);
        Interlocked.Exchange(ref _lastViewportHeight, 0);
        PrivacyOverlayBorder.Visibility = Visibility.Collapsed;
        ApplyState(state, reason);
    }

    private Channel<ScreenInboundPacket> EnsureDecodeLoopStarted()
    {
        if (_packetChannel is not null && _decodeThread is { IsAlive: true })
        {
            return _packetChannel;
        }

        ResetRuntimeStats();
        var channel = Channel.CreateBounded<ScreenInboundPacket>(
            new BoundedChannelOptions(32)
            {
                SingleReader = false,
                SingleWriter = false,
            });
        var cts = new CancellationTokenSource();
        long generation = Interlocked.Read(ref _sessionGeneration);
        var thread = new Thread(() => RunDecodeLoop(channel, cts, generation))
        {
            IsBackground = true,
            Name = "HclScreenDecode",
        };
        _packetChannel = channel;
        _decodeCts = cts;
        _decodeThread = thread;
        thread.Start();
        return channel;
    }

    private void ResetRuntimeStats()
    {
        Interlocked.Exchange(ref _rxFrameCount, 0);
        Interlocked.Exchange(ref _rxByteCount, 0);
        Interlocked.Exchange(ref _renderFrameCount, 0);
        Interlocked.Exchange(ref _skippedRenderCount, 0);
        Interlocked.Exchange(ref _skippedDecodeCount, 0);
        Interlocked.Exchange(ref _lastWidth, 0);
        Interlocked.Exchange(ref _lastHeight, 0);
        Interlocked.Exchange(ref _lastRotation, 0);
        Interlocked.Exchange(ref _lastDegradation, 0);
        Interlocked.Exchange(ref _lastCapToEncUs, 0);
        Interlocked.Exchange(ref _lastDecodeUs, 0);
        Interlocked.Exchange(ref _lastConvertUs, 0);
        Interlocked.Exchange(ref _lastPresentUs, 0);
    }

    /// <summary>
    /// 专用后台 OS 解码线程主体：全程绑定同一 OS 线程以保证 Media Foundation / COM 套间
    /// 初始化与释放严格成对，并按会话隔离独立通道与 NV12 缓冲，消除启停竞态。
    /// </summary>
    private void RunDecodeLoop(Channel<ScreenInboundPacket> channel, CancellationTokenSource cts, long generation)
    {
        var ct = cts.Token;
        StreamingH264Decoder? decoder = null;
        byte[]? nv12Buffer = null;
        try
        {
            decoder = new StreamingH264Decoder();
            while (channel.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
            {
                while (channel.Reader.TryRead(out var packet))
                {
                    if (ct.IsCancellationRequested)
                    {
                        ArrayPool<byte>.Shared.Return(packet.Buffer);
                        continue;
                    }

                    ProcessPacket(decoder, channel, ref nv12Buffer, packet, generation, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止：由下方 finally 完成清理。
        }
        catch (Exception)
        {
            // 仅当本会话仍为当前活动代际时触发失败清屏，避免旧会话异常误杀重启后的新会话。
            if (!ct.IsCancellationRequested && Interlocked.Read(ref _sessionGeneration) == generation)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (Interlocked.Read(ref _sessionGeneration) == generation)
                    {
                        ClearAndStop("failed", "H.264 解码异常或媒体连接中断，画面已清空，请在手机端重新发起共享。");
                    }
                });
            }
        }
        finally
        {
            decoder?.Dispose();
            if (nv12Buffer is not null)
            {
                Array.Clear(nv12Buffer);
            }

            DrainChannelBuffers(channel);
            lock (_pipelineGate)
            {
                if (ReferenceEquals(_decodeCts, cts))
                {
                    _decodeCts = null;
                }

                if (ReferenceEquals(_packetChannel, channel))
                {
                    _packetChannel = null;
                }

                if (ReferenceEquals(_decodeThread, Thread.CurrentThread))
                {
                    _decodeThread = null;
                }
            }

            cts.Dispose();
        }
    }

    private void ProcessPacket(StreamingH264Decoder decoder, Channel<ScreenInboundPacket> channel,
        ref byte[]? nv12Buffer, ScreenInboundPacket packet, long generation, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || Interlocked.Read(ref _sessionGeneration) != generation)
            {
                return;
            }

            if (!MediaFrameHeader.TryParse(packet.Buffer.AsSpan(0, packet.Length), out var header, out var annexB))
            {
                // 无法识别的帧头：按丢弃回 ACK，缓冲在 finally 中归还。
                SendDroppedAck(packet);
                return;
            }

            Interlocked.Increment(ref _rxFrameCount);
            Interlocked.Add(ref _rxByteCount, packet.Length);
            Interlocked.Exchange(ref _lastWidth, header.Width);
            Interlocked.Exchange(ref _lastHeight, header.Height);
            Interlocked.Exchange(ref _lastRotation, header.Rotation);
            Interlocked.Exchange(ref _lastDegradation, header.DegradationLevel);

            if (header.IsPrivacyMask && annexB.Length == 0)
            {
                // 空载荷隐私帧：仅当当前代际仍活跃时显示遮罩并确认，避免停播后残留回调将窗口拉回共享中。
                if (!ct.IsCancellationRequested && Interlocked.Read(ref _sessionGeneration) == generation)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (Interlocked.Read(ref _sessionGeneration) == generation)
                        {
                            SetPrivacyMaskedOnUi(true);
                        }
                    });
                }
                FireAndForgetAck(packet.SendAckAsync(header.Seq, packet.RecvUnixUs, 0, 0, false));
                return;
            }

            // 解码不可跳、呈现可跳：容忍局域网微突发排队，仅在通道排队达到 5 帧真实积压时
            // 才连解码一起跳过标了 Droppable 的非参考增强层帧，避免零容忍误杀造成帧率腰斩。
            bool hasNewerQueued = channel.Reader.Count >= 5;
            if (hasNewerQueued && header.IsDroppable)
            {
                Interlocked.Increment(ref _skippedDecodeCount);
                FireAndForgetAck(packet.SendAckAsync(header.Seq, packet.RecvUnixUs, 0, 0, true));
                return;
            }

            // 其余帧必须解码，保持参考帧链完整。
            bool decoded = decoder.TryDecode(annexB, header.CaptureTsUs, ref nv12Buffer, out var nv12,
                out var decodeUs);

            // 解码完成后通道里已有 4 帧及以上更新的帧排队时才跳过本帧的转换与呈现，只回 ACK；
            // 避免若干帧在同一毫秒背靠背到达时误跳过导致帧率骤降。
            if (channel.Reader.Count >= 4)
            {
                Interlocked.Increment(ref _skippedRenderCount);
                FireAndForgetAck(packet.SendAckAsync(header.Seq, packet.RecvUnixUs, decodeUs, 0, true));
                return;
            }

            if (!decoded || nv12.Width <= 0 || nv12.Height <= 0)
            {
                FireAndForgetAck(packet.SendAckAsync(header.Seq, packet.RecvUnixUs, decodeUs, 0, true));
                return;
            }

            // 仅对最新一帧做 NV12→BGRA 转换，BGRA 缓冲从共享池租用。
            int bgraLength = checked(nv12.Width * nv12.Height * 4);
            byte[] bgraBuffer = ArrayPool<byte>.Shared.Rent(bgraLength);
            long convertUs;
            try
            {
                Nv12ToBgraConverter.Convert(nv12.Buffer.AsSpan(0, nv12.ByteLength), nv12.Width, nv12.Height,
                    bgraBuffer.AsSpan(0, bgraLength), out convertUs);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(bgraBuffer);
                throw;
            }

            FireAndForgetAck(packet.SendAckAsync(header.Seq, packet.RecvUnixUs, decodeUs, convertUs, false));

            // 记录本帧就绪时刻，供 UI 线程统计“就绪→上屏”的派发耗时。
            long readyUnixUs = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

            // 解码/转换耗时期间若会话已停止或被新会话替换，直接归还租用缓冲并放弃上屏，防止旧帧污染新会话。
            if (ct.IsCancellationRequested || Interlocked.Read(ref _sessionGeneration) != generation)
            {
                ArrayPool<byte>.Shared.Return(bgraBuffer);
                return;
            }

            // 单槽原子交换：UI 线程取走并拷入 WriteableBitmap 后归还 BGRA 缓冲。
            var frame = new PendingBgraFrame(bgraBuffer, bgraLength, nv12.Width, nv12.Height, header.Rotation,
                header.DegradationLevel, header.CaptureTsUs, header.EncodeDoneTsUs, packet.RecvUnixUs, decodeUs,
                convertUs, readyUnixUs, generation);
            var stale = Interlocked.Exchange(ref _latestBgraFrame, frame);
            if (stale is not null)
            {
                ArrayPool<byte>.Shared.Return(stale.Buffer);
            }

            if (Interlocked.Read(ref _sessionGeneration) != generation || !DispatcherQueue.TryEnqueue(PresentLatestFrame))
            {
                var orphan = Interlocked.Exchange(ref _latestBgraFrame, null);
                if (orphan is not null)
                {
                    ArrayPool<byte>.Shared.Return(orphan.Buffer);
                }
            }
        }
        finally
        {
            // 绝不泄漏租用缓冲：无论走哪条分支都归还载荷缓冲。
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        }
    }

    /// <summary>
    /// UI 线程呈现入口：取走单槽中的最新 BGRA 帧，必要时剥离横竖屏切换产生的
    /// 纯黑 letterbox/pillarbox 填充带，写入（必要时重建）WriteableBitmap 后归还缓冲。
    /// </summary>
    private void PresentLatestFrame()
    {
        var frame = Interlocked.Exchange(ref _latestBgraFrame, null);
        if (frame is null)
        {
            return;
        }

        try
        {
            if (_pipelineStopped || frame.Generation != Interlocked.Read(ref _sessionGeneration))
            {
                return;
            }

            // 有效显示比例：优先手机物理屏长宽比，否则按帧宽高比回退（极端异常时按 16:9）。
            double aspect = _peerDisplayAspect >= 1.2
                ? _peerDisplayAspect
                : (Math.Min(frame.Width, frame.Height) > 0
                    ? Math.Max(frame.Width, frame.Height) / (double)Math.Min(frame.Width, frame.Height)
                    : 1.7778);

            int viewportWidth = frame.Width;
            int viewportHeight = frame.Height;
            bool stripped = false;

            if (frame.Height > frame.Width && (frame.Rotation == 90 || frame.Rotation == 270))
            {
                // 竖屏编码画布 + 横屏旋转：剥离上下纯黑 letterbox，保留几何内接的正立横屏区域。
                int activeH = Math.Clamp(((int)Math.Round(frame.Width / aspect) + 1) & ~1,
                    Math.Max(2, frame.Width / 4), frame.Height);
                int topMargin = (frame.Height - activeH) / 2;
                if (topMargin >= 16 && IsBlackHorizontalLetterbox(frame.Buffer, frame.Width, frame.Height, topMargin))
                {
                    EnsureWriteableBitmap(frame.Width, activeH);
                    var target = _writeableBitmap;
                    if (target is not null)
                    {
                        using (var pixelStream = target.PixelBuffer.AsStream())
                        {
                            pixelStream.Write(frame.Buffer, topMargin * frame.Width * 4, activeH * frame.Width * 4);
                        }

                        target.Invalidate();
                    }

                    viewportWidth = frame.Width;
                    viewportHeight = activeH;
                    stripped = true;
                }
            }
            else if (frame.Width > frame.Height && (frame.Rotation == 0 || frame.Rotation == 180))
            {
                // 横屏编码画布 + 竖屏旋转：剥离左右纯黑 pillarbox，保留几何内接的正立竖屏区域。
                int activeW = Math.Clamp(((int)Math.Round(frame.Height / aspect) + 1) & ~1,
                    Math.Max(2, frame.Height / 4), frame.Width);
                int leftMargin = (frame.Width - activeW) / 2;
                if (leftMargin >= 16 && IsBlackVerticalPillarbox(frame.Buffer, frame.Width, frame.Height, leftMargin))
                {
                    EnsureWriteableBitmap(activeW, frame.Height);
                    var target = _writeableBitmap;
                    if (target is not null)
                    {
                        using (var pixelStream = target.PixelBuffer.AsStream())
                        {
                            for (int row = 0; row < frame.Height; row++)
                            {
                                pixelStream.Write(frame.Buffer, (row * frame.Width + leftMargin) * 4, activeW * 4);
                            }
                        }

                        target.Invalidate();
                    }

                    viewportWidth = activeW;
                    viewportHeight = frame.Height;
                    stripped = true;
                }
            }

            if (!stripped)
            {
                EnsureWriteableBitmap(frame.Width, frame.Height);
                var target = _writeableBitmap;
                if (target is not null)
                {
                    using (var pixelStream = target.PixelBuffer.AsStream())
                    {
                        pixelStream.Write(frame.Buffer, 0, frame.Length);
                    }

                    target.Invalidate();
                }
            }

            Interlocked.Exchange(ref _lastViewportWidth, viewportWidth);
            Interlocked.Exchange(ref _lastViewportHeight, viewportHeight);

            long nowUs = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
            Interlocked.Exchange(ref _lastCapToEncUs, Math.Max(0, frame.EncodeDoneTsUs - frame.CaptureTsUs));
            Interlocked.Exchange(ref _lastDecodeUs, frame.DecodeUs);
            Interlocked.Exchange(ref _lastConvertUs, frame.ConvertUs);
            Interlocked.Exchange(ref _lastUiDispatchUs, Math.Max(0, nowUs - frame.ReadyForUiUnixUs));
            Interlocked.Exchange(ref _lastPresentUs, Math.Max(0, nowUs - frame.RecvUnixUs));
            Interlocked.Increment(ref _renderFrameCount);

            if (CurrentState != "streaming")
            {
                ApplyState("streaming", null);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame.Buffer);
        }
    }

    private void EnsureWriteableBitmap(int width, int height)
    {
        if (_writeableBitmap is not null && _bitmapWidth == width && _bitmapHeight == height)
        {
            return;
        }

        // 视口宽度或高度变化（含 letterbox 剥离后的新尺寸）或位图为空时重建，避免残留旧画面。
        _writeableBitmap = new WriteableBitmap(width, height);
        _bitmapWidth = width;
        _bitmapHeight = height;
        VideoImage.Source = _writeableBitmap;
    }

    /// <summary>
    /// 校验上下 letterbox 填充带是否纯黑：取顶部（第 topMargin/2 行）与底部（第 height-1-topMargin/2 行）
    /// 在 1/4、1/2、3/4 宽度处共 6 个 BGRA 像素，B/G/R 分量均需不超过 24。
    /// </summary>
    private static bool IsBlackHorizontalLetterbox(byte[] buffer, int width, int height, int topMargin)
    {
        int topRow = topMargin / 2;
        int bottomRow = height - 1 - topMargin / 2;
        for (int i = 1; i <= 3; i++)
        {
            int x = width * i / 4;
            if (!IsNearBlackPixel(buffer, (topRow * width + x) * 4) ||
                !IsNearBlackPixel(buffer, (bottomRow * width + x) * 4))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 校验左右 pillarbox 填充带是否纯黑：取左侧（第 leftMargin/2 列）与右侧（第 width-1-leftMargin/2 列）
    /// 在 1/4、1/2、3/4 高度处共 6 个 BGRA 像素，B/G/R 分量均需不超过 24。
    /// </summary>
    private static bool IsBlackVerticalPillarbox(byte[] buffer, int width, int height, int leftMargin)
    {
        int leftColumn = leftMargin / 2;
        int rightColumn = width - 1 - leftMargin / 2;
        for (int i = 1; i <= 3; i++)
        {
            int y = height * i / 4;
            if (!IsNearBlackPixel(buffer, (y * width + leftColumn) * 4) ||
                !IsNearBlackPixel(buffer, (y * width + rightColumn) * 4))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNearBlackPixel(byte[] buffer, int offset)
    {
        return buffer[offset] <= 24 && buffer[offset + 1] <= 24 && buffer[offset + 2] <= 24;
    }

    private void SetPrivacyMaskedOnUi(bool masked)
    {
        if (_pipelineStopped || CurrentState is "stopped" or "failed")
        {
            return;
        }

        _isPrivacyMasked = masked;
        if (masked && CurrentState != "streaming")
        {
            ApplyState("streaming", null);
            return;
        }

        PrivacyOverlayBorder.Visibility = masked ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void DrainChannelBuffers(Channel<ScreenInboundPacket> channel)
    {
        while (channel.Reader.TryRead(out var packet))
        {
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        }
    }

    private static void ReturnDroppedPacket(ScreenInboundPacket packet)
    {
        uint seq = packet.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(4, 4)) : 0;
        ArrayPool<byte>.Shared.Return(packet.Buffer);
        FireAndForgetAck(packet.SendAckAsync(seq, packet.RecvUnixUs, 0, 0, true));
    }

    private static void SendDroppedAck(ScreenInboundPacket packet)
    {
        uint seq = packet.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(4, 4)) : 0;
        FireAndForgetAck(packet.SendAckAsync(seq, packet.RecvUnixUs, 0, 0, true));
    }

    private static void FireAndForgetAck(Task ackTask)
    {
        if (ackTask.IsFaulted)
        {
            _ = ackTask.Exception;
            return;
        }

        if (!ackTask.IsCompleted)
        {
            _ = ackTask.ContinueWith(static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    internal static string DescribeStopReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "会话已关闭";
        }

        var trimmed = reason.Trim();
        if (trimmed.StartsWith("encoder_error_", StringComparison.OrdinalIgnoreCase))
        {
            return "手机硬件编码器异常";
        }

        if (trimmed.StartsWith("capture_error_", StringComparison.OrdinalIgnoreCase))
        {
            return "手机屏幕采集异常";
        }

        return trimmed.ToLowerInvariant() switch
        {
            "peer_closed" or "peer_stopped" => "手机端已停止共享",
            "phone_user_stop" => "手机端已手动结束共享",
            "canceled" or "cancelled" => "手机端取消了录屏授权",
            "stopped_by_user" => "手机端通过系统控制栏停止了共享",
            "stopped_by_call" => "手机来电中断了屏幕共享",
            "stopped_by_user_switch" => "手机切换用户导致共享结束",
            "interrupted_by_other" => "其他应用占用录屏导致共享中断",
            "system_stop" => "手机系统终止了屏幕共享",
            "stream_completed" => "媒体流回放已完成",
            "network_timeout" => "网络超时断开",
            "network_error" => "网络连接异常",
            "device_revoked" or "revoked" => "设备授权已被撤销",
            "replaced_by_new_session" => "本会话已被新的投屏请求替换",
            "host_stopped" or "host_stopping" => "电脑端接收服务已停止",
            "pc_operator_stop" or "pc_stop" => "电脑端已结束共享",
            "window_closed" => "投屏窗口已关闭",
            "message_too_big" => "媒体帧超出大小限制",
            _ => $"会话已结束（{reason}）",
        };
    }

    private void ResizeWindowForDpi(int logicalWidth, int logicalHeight)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        double scale = 1.0;
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi >= 96)
            {
                scale = dpi / 96.0;
            }
        }
        catch (Exception)
        {
        }

        var targetWidth = (int)Math.Round(logicalWidth * scale);
        var targetHeight = (int)Math.Round(logicalHeight * scale);
        try
        {
            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var workArea = displayArea.WorkArea;
                if (workArea.Width > 0 && workArea.Height > 0)
                {
                    targetWidth = Math.Min(targetWidth, (int)(workArea.Width * 0.90));
                    targetHeight = Math.Min(targetHeight, (int)(workArea.Height * 0.88));
                }
            }
        }
        catch (Exception)
        {
        }

        AppWindow.Resize(new SizeInt32(Math.Max(640, targetWidth), Math.Max(480, targetHeight)));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void OnToggleFullScreenClick(object sender, RoutedEventArgs e)
    {
        var isFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        SetFullScreen(!isFull);
    }

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            SetFullScreen(false);
            args.Handled = true;
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            SetFullScreen(false);
            e.Handled = true;
        }
    }

    private void OnToggleHudClick(object sender, RoutedEventArgs e) => ToggleHud();

    private void OnToggleHudInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleHud();
        args.Handled = true;
    }

    private void ToggleHud()
    {
        _hudVisible = !_hudVisible;
        HudPanel.Visibility = _hudVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 每 250ms 刷新一次 HUD 文本，避免每帧刷新 TextBlock。
    /// </summary>
    private void OnHudTimerTick(object? sender, object e)
    {
        if (!_hudVisible || HudPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double elapsedSeconds = _hudLastTimestamp == 0
            ? 0.25
            : Math.Max(0.05, (now - _hudLastTimestamp) / (double)Stopwatch.Frequency);
        _hudLastTimestamp = now;

        long rxFrames = Interlocked.Read(ref _rxFrameCount);
        long rxBytes = Interlocked.Read(ref _rxByteCount);
        long rendered = Interlocked.Read(ref _renderFrameCount);
        long skippedRender = Interlocked.Read(ref _skippedRenderCount);
        long skippedDecode = Interlocked.Read(ref _skippedDecodeCount);
        long width = Interlocked.Read(ref _lastWidth);
        long height = Interlocked.Read(ref _lastHeight);
        long rotation = Interlocked.Read(ref _lastRotation);
        long viewWidth = Interlocked.Read(ref _lastViewportWidth);
        long viewHeight = Interlocked.Read(ref _lastViewportHeight);
        long degradation = Interlocked.Read(ref _lastDegradation);
        long capToEncUs = Interlocked.Read(ref _lastCapToEncUs);
        long decodeUs = Interlocked.Read(ref _lastDecodeUs);
        long convertUs = Interlocked.Read(ref _lastConvertUs);
        long uiDispatchUs = Interlocked.Read(ref _lastUiDispatchUs);
        long presentUs = Interlocked.Read(ref _lastPresentUs);

        double rxFps = Math.Max(0, (rxFrames - _hudLastRxFrames) / elapsedSeconds);
        double renderFps = Math.Max(0, (rendered - _hudLastRenderFrames) / elapsedSeconds);
        double mbps = Math.Max(0, (rxBytes - _hudLastRxBytes) * 8.0 / elapsedSeconds / 1_000_000.0);
        _hudLastRxFrames = rxFrames;
        _hudLastRxBytes = rxBytes;
        _hudLastRenderFrames = rendered;

        HudResolutionText.Text = viewWidth > 0 && viewHeight > 0 && (viewWidth != width || viewHeight != height)
            ? $"{width} × {height}（视口 {viewWidth} × {viewHeight}） · 旋转 {rotation}°"
            : $"{width} × {height} · 旋转 {rotation}°";
        HudRateText.Text = $"接收 {rxFps:F1} fps · 呈现 {renderFps:F1} fps · 码率 {mbps:F2} Mbps";
        HudCongestionText.Text = $"手机降级 L{degradation} · 跳过呈现 {skippedRender} · 丢弃增强层 {skippedDecode}";
        HudLatencyText.Text =
            $"采集→编码 {capToEncUs / 1000.0:F2} ms · 解码 {decodeUs / 1000.0:F2} ms · NV12→BGRA {convertUs / 1000.0:F2} ms · 上屏 {uiDispatchUs / 1000.0:F2} ms（本地总计 {presentUs / 1000.0:F2} ms）";
    }

    private void OnStopShareClick(object sender, RoutedEventArgs e)
    {
        ClearAndStop("stopped", "你已在 Windows 端停止屏幕共享，画面已立即清空。");
        InvokeStopOnce("pc_operator_stop");
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        ClearAndStop("stopped", "投屏窗口已关闭，画面已立即清除。");
        InvokeStopOnce("window_closed");
        _hudTimer.Stop();
        _hudTimer.Tick -= OnHudTimerTick;
        Closed -= OnWindowClosed;
    }

    private void InvokeStopOnce(string reason)
    {
        if (_stopInvoked)
        {
            return;
        }

        _stopInvoked = true;
        _onStopCommand?.Invoke(reason);
    }

    /// <summary>
    /// 待呈现的 BGRA 帧：由解码线程放入单槽、UI 线程取走拷贝后归还到共享池。
    /// </summary>
    private sealed record PendingBgraFrame(byte[] Buffer, int Length, int Width, int Height, int Rotation,
        int DegradationLevel, long CaptureTsUs, long EncodeDoneTsUs, long RecvUnixUs, long DecodeUs, long ConvertUs,
        long ReadyForUiUnixUs, long Generation);
}
