using HongChuangLink.App.Services;
using HongChuangLink.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;

namespace HongChuangLink.App.Dialogs;

/// <summary>
/// 构建电脑端二维码配对邀请弹窗，负责渲染带外邀请码、展示倒计时与防偷拍安全提醒，
/// 并在手机端扫码提交兑换请求后驱动电脑操作员二次确认审批与批准后自动收起流程。
/// </summary>
public static class PairingQrDialogBuilder
{
    /// <summary>
    /// 创建绑定到当前宿主配对会话的二维码邀请与人工二次确认对话框。
    /// </summary>
    public static ContentDialog Create(XamlRoot xamlRoot, string pcDisplayName, DiagnosticsHostService host,
        PairingSession pairing)
    {
        // WinUI 3 ContentDialog already wraps Content inside its own built-in ContentScrollViewer.
        // Size the QR image from available XamlRoot DIP height (leaving headroom for dialog chrome,
        // warning text, endpoint, status, and buttons) so 150%/175% DPI on 1080p fits without clipping
        // AND avoids nested vertical scrollbars.
        var availableHeight = xamlRoot.Size.Height > 0 ? xamlRoot.Size.Height : 760;
        var qrSide = Math.Clamp(Math.Floor((availableHeight - 310) * 0.72), 180, 280);
        var qr = new Image
        {
            Width = qrSide,
            Height = qrSide,
            HorizontalAlignment = HorizontalAlignment.Center,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        var status = new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var refresh = new Button { Content = "刷新二维码", HorizontalAlignment = HorizontalAlignment.Center };
        var securityReminder = new TextBlock
        {
            Text = "⚠ 安全提示：请仅向本人手机展示此二维码，切勿投屏、截屏外发或远距离展示。手机扫码后需在此窗口点击确认才会授予权限。",
            TextWrapping = TextWrapping.Wrap
        };
        var pendingText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var allowButton = new Button { Content = "允许此设备配对" };
        var rejectButton = new Button { Content = "拒绝" };
        var approvalPanel = new StackPanel
        {
            Spacing = 8,
            Visibility = Visibility.Collapsed,
            Children =
            {
                pendingText,
                new StackPanel
                {
                    Spacing = 8,
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children = { allowButton, rejectButton }
                }
            }
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var issuedAt = 0L;
        var closed = false;
        var approving = false;
        var currentPendingId = string.Empty;

        void UpdateStatus()
        {
            var pending = host.GetPendingQrApproval();
            if (pending is not null)
            {
                currentPendingId = pending.RedemptionId;
                pendingText.Text = $"收到扫码配对请求：{pending.ClientName}（来源 IP：{pending.RemoteIp}）";
                allowButton.IsEnabled = !approving;
                rejectButton.IsEnabled = !approving;
                approvalPanel.Visibility = Visibility.Visible;
                qr.Visibility = Visibility.Collapsed;
                refresh.IsEnabled = false;
                status.Text = "请在核对请求设备为本人手机后点击「允许此设备配对」。";
                return;
            }

            approvalPanel.Visibility = Visibility.Collapsed;
            qr.Visibility = Visibility.Visible;

            var remaining = PairingSession.InvitationLifetime - TimeProvider.System.GetElapsedTime(issuedAt);
            var sessionGone = host.Pairing != pairing;
            var singlePaired = pairing.IsPaired && !pairing.AllowsMultipleDevices;
            var notice = host.LastApprovedQrDeviceNotice;
            if (sessionGone || singlePaired || remaining <= TimeSpan.Zero)
            {
                qr.Source = null;
                var expired = sessionGone ? "接收会话已停止" :
                    singlePaired ? "已配对，可在手机上选择文件并发送。" : "二维码已过期";
                status.Text = notice.Length > 0 ? $"{notice}\n{expired}" : expired;
                refresh.IsEnabled = host.Pairing == pairing && !singlePaired;
                return;
            }

            var live = pairing.IsPaired
                ? $"已配对一台手机 · 可继续扫码连接第二台 · 剩余 {Math.Ceiling(remaining.TotalSeconds):0} 秒"
                : $"等待手机确认 · 剩余 {Math.Ceiling(remaining.TotalSeconds):0} 秒";
            status.Text = notice.Length > 0 ? $"{notice}\n{live}" : live;
        }

        async Task IssueAsync()
        {
            refresh.IsEnabled = false;
            qr.Source = null;
            var payload = host.Pairing == pairing
                ? pairing.Issue(host.EndpointText, host.CaDerBase64, host.ServerPublicKeyPin) : null;
            if (payload is null)
            {
                UpdateStatus();
                return;
            }

            issuedAt = TimeProvider.System.GetTimestamp();
            try
            {
                using var generator = new QRCodeGenerator();
                using var code = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
                using var png = new PngByteQRCode(code);
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(png.GetGraphic(8));
                    await writer.StoreAsync();
                }

                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (closed)
                {
                    return;
                }

                qr.Source = bitmap;
                refresh.IsEnabled = true;
                timer.Start();
                UpdateStatus();
            }
            catch (Exception)
            {
                pairing.CloseInvitation();
                timer.Stop();
                status.Text = "无法生成二维码，请重试。";
                refresh.IsEnabled = host.Pairing == pairing && (!pairing.IsPaired || pairing.AllowsMultipleDevices);
            }
        }

        var contentPanel = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                securityReminder,
                new TextBlock { Text = $"{pcDisplayName}\n{host.EndpointText}", TextWrapping = TextWrapping.Wrap },
                qr,
                approvalPanel,
                status,
                refresh
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (xamlRoot.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            Title = "配对二维码",
            CloseButtonText = "关闭",
            Content = contentPanel
        };

        timer.Tick += (_, _) => UpdateStatus();
        refresh.Click += async (_, _) => await IssueAsync();
        allowButton.Click += async (_, _) =>
        {
            if (approving || closed)
            {
                return;
            }

            approving = true;
            allowButton.IsEnabled = false;
            rejectButton.IsEnabled = false;
            var approved = false;
            try
            {
                approved = await host.ApproveQrPairingAsync(currentPendingId);
            }
            catch (Exception)
            {
                approved = false;
            }
            finally
            {
                approving = false;
            }

            if (approved)
            {
                if (!closed)
                {
                    dialog.Hide();
                }

                return;
            }

            allowButton.IsEnabled = true;
            rejectButton.IsEnabled = true;
            if (!closed)
            {
                UpdateStatus();
            }
        };
        rejectButton.Click += async (_, _) =>
        {
            if (approving || closed)
            {
                return;
            }

            host.RejectQrPairing(currentPendingId);
            if (!closed && host.Pairing == pairing)
            {
                await IssueAsync();
            }
            else if (!closed)
            {
                UpdateStatus();
            }
        };

        dialog.Opened += async (_, _) => await IssueAsync();
        dialog.Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            pairing.CloseInvitation();
        };
        return dialog;
    }
}
