using HongChuangLink.App.Services;
using HongChuangLink.Host;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;

namespace HongChuangLink.App.Dialogs;

public static class PairingQrDialogBuilder
{
    public static ContentDialog Create(XamlRoot xamlRoot, string pcDisplayName, DiagnosticsHostService host,
        PairingSession pairing)
    {
        var qr = new Image { Width = 340, Height = 340 };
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
        var currentPendingId = string.Empty;

        void UpdateStatus()
        {
            var pending = host.GetPendingQrApproval();
            if (pending is not null)
            {
                currentPendingId = pending.RedemptionId;
                pendingText.Text = $"收到扫码配对请求：{pending.ClientName}（来源 IP：{pending.RemoteIp}）";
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

        timer.Tick += (_, _) => UpdateStatus();
        refresh.Click += async (_, _) => await IssueAsync();
        allowButton.Click += async (_, _) =>
        {
            await host.ApproveQrPairingAsync(currentPendingId);
            UpdateStatus();
        };
        rejectButton.Click += (_, _) =>
        {
            host.RejectQrPairing(currentPendingId);
            UpdateStatus();
        };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "配对二维码",
            CloseButtonText = "关闭",
            Content = new StackPanel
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
