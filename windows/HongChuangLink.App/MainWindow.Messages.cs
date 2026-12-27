using System.Security;
using System.Text;
using HongChuangLink.App.Services;
using HongChuangLink.Host;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Xml.Dom;
using Windows.System;
using Windows.UI.Notifications;

namespace HongChuangLink.App;

// 主窗口双向文本与链接消息分部：负责收发消息卡片渲染、离线待发队列操作、剪贴板复制、超链接安全打开及清空历史二次确认。
public sealed partial class MainWindow
{
    /// <summary>
    /// 出站消息目标设备下拉选项。
    /// </summary>
    private sealed record OutboundTargetOption(string DeviceId, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// 刷新文本与链接消息列表、目标设备选择器及空状态提示。
    /// </summary>
    private void RefreshMessagesUi()
    {
        RefreshOutboundTargetOptions();

        var messages = _diagnostics.GetStoredMessages(null, 100);
        var summary = messages.Count == 0
            ? "暂无收发文本消息。手机通过剪贴板或系统分享发送的文本与链接将显示在此处。"
            : $"共展示最近 {messages.Count} 条收发文本与链接消息";
        ReceivedMessagesStatus.Text = summary;

        ReceivedMessagesCardsHost.Children.Clear();
        if (messages.Count == 0)
        {
            var empty = CreateCardBorder();
            empty.Child = new TextBlock
            {
                Text = summary,
                FontSize = 13,
                Foreground = SecondaryTextBrush(),
                TextWrapping = TextWrapping.Wrap,
            };
            ReceivedMessagesCardsHost.Children.Add(empty);
            return;
        }

        foreach (var record in messages)
        {
            ReceivedMessagesCardsHost.Children.Add(CreateStoredMessageCard(record));
        }
    }

    private void RefreshOutboundTargetOptions()
    {
        var paired = DiscoveryControlBridge.GetPairedDevices(_diagnostics);
        _suppressOutboundTargetEvents = true;
        try
        {
            if (paired.Count == 0)
            {
                OutboundMessageTargetComboBox.ItemsSource = Array.Empty<OutboundTargetOption>();
                OutboundMessageTargetComboBox.SelectedItem = null;
                OutboundMessageTargetComboBox.IsEnabled = false;
                _outboundTargetDeviceId = null;
                return;
            }

            var options = paired
                .Select(device =>
                {
                    var name = ResolveDeviceName(device);
                    var onlineText = device.IsOnline ? " · 在线" : " · 离线";
                    var defaultMark = device.IsDefault ? " · 默认发送设备" : string.Empty;
                    return new OutboundTargetOption(device.DeviceId, $"{name}{onlineText}{defaultMark}");
                })
                .ToArray();

            OutboundMessageTargetComboBox.ItemsSource = options;
            OutboundMessageTargetComboBox.IsEnabled = !_messagesBusy;

            OutboundTargetOption? selected = null;
            if (!string.IsNullOrWhiteSpace(_outboundTargetDeviceId))
            {
                selected = options.FirstOrDefault(item =>
                    string.Equals(item.DeviceId, _outboundTargetDeviceId, StringComparison.Ordinal));
            }

            if (selected is null)
            {
                var preferredDevice =
                    paired.FirstOrDefault(item => item.IsOnline && item.IsDefault) ??
                    paired.FirstOrDefault(item => item.IsOnline) ??
                    paired.FirstOrDefault(item => item.IsDefault) ??
                    paired[0];
                selected = options.First(item =>
                    string.Equals(item.DeviceId, preferredDevice.DeviceId, StringComparison.Ordinal));
            }

            OutboundMessageTargetComboBox.SelectedItem = selected;
            _outboundTargetDeviceId = selected.DeviceId;
        }
        finally
        {
            _suppressOutboundTargetEvents = false;
        }
    }

    private Border CreateStoredMessageCard(StoredMessageRecord record)
    {
        var card = CreateCardBorder();
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var isInbound = string.Equals(record.Direction, MessageStore.DirectionPhoneToPc, StringComparison.Ordinal);
        var isLink = string.Equals(record.Kind, MessageStore.KindLink, StringComparison.Ordinal);
        string badgeText;
        SolidColorBrush badgeColor;
        if (isInbound)
        {
            badgeText = isLink ? "手机发来 · 链接" : "手机发来 · 文本";
            badgeColor = isLink ? BrushOf(0x0A, 0x59, 0xF7) : BrushOf(0x1E, 0x8E, 0x3E);
        }
        else
        {
            badgeText = record.DeliveredToPeer ? "发往手机 · 已送达" : "发往手机 · 待补拉";
            badgeColor = record.DeliveredToPeer ? BrushOf(0x15, 0x80, 0x3D) : BrushOf(0xD9, 0x77, 0x06);
        }

        head.Children.Add(CreateBadge(badgeText, badgeColor, new SolidColorBrush(Colors.White)));
        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(record.Title) ? (isLink ? "链接分享" : "文本消息") : record.Title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 1);
        head.Children.Add(titleText);
        info.Children.Add(head);

        var peerPrefix = isInbound ? "来源设备" : "目标设备";
        var deviceName = string.IsNullOrWhiteSpace(record.DeviceName) ? "鸿蒙手机" : record.DeviceName;
        var localTime = record.CreatedAtUtc.ToLocalTime();
        info.Children.Add(new TextBlock
        {
            Text = $"{peerPrefix}：{deviceName} · {localTime:yyyy-MM-dd HH:mm:ss} · {record.ByteLength:N0} 字节",
            FontSize = 12,
            Foreground = SecondaryTextBrush(),
            TextWrapping = TextWrapping.Wrap,
        });

        info.Children.Add(new TextBlock
        {
            Text = record.Content,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 6,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var copyButton = new Button { Content = "复制" };
        var contentToCopy = record.Content;
        copyButton.Click += (_, _) =>
        {
            if (TryCopyTextToClipboard(contentToCopy, out var err))
            {
                OutboundMessageStatusText.Text = "已复制消息内容到电脑剪贴板。";
            }
            else
            {
                OutboundMessageStatusText.Text = $"未能写入剪贴板（{err}），可直接选中文本复制。";
            }
        };
        actions.Children.Add(copyButton);

        if (isLink &&
            Uri.TryCreate(record.Content.Trim(), UriKind.Absolute, out var linkUri) &&
            (linkUri.Scheme == Uri.UriSchemeHttp || linkUri.Scheme == Uri.UriSchemeHttps))
        {
            var openLinkButton = new Button { Content = "打开链接" };
            var targetUri = linkUri;
            openLinkButton.Click += async (_, _) =>
            {
                try
                {
                    await Launcher.LaunchUriAsync(targetUri);
                }
                catch (Exception ex)
                {
                    OutboundMessageStatusText.Text = $"无法打开链接：{ex.Message}";
                }
            };
            actions.Children.Add(openLinkButton);
        }

        var removeButton = new Button { Content = "清除" };
        var messageId = record.MessageId;
        removeButton.Click += (_, _) =>
        {
            if (_diagnostics.RemoveStoredMessage(messageId))
            {
                RefreshMessagesUi();
            }
        };
        actions.Children.Add(removeButton);

        grid.Children.Add(info);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private void OnOutboundMessageTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOutboundTargetEvents)
        {
            return;
        }

        _outboundTargetDeviceId = (OutboundMessageTargetComboBox.SelectedItem as OutboundTargetOption)?.DeviceId;
    }

    private async void OnPasteClipboardClick(object sender, RoutedEventArgs e)
    {
        if (_messagesBusy || _isClosingCleanedUp)
        {
            return;
        }

        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text))
            {
                OutboundMessageStatusText.Text = "电脑剪贴板当前没有可粘贴的文本。";
                return;
            }

            var text = await view.GetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                OutboundMessageStatusText.Text = "电脑剪贴板中的文本为空。";
                return;
            }

            OutboundMessageTextBox.Text = text;
            OutboundMessageStatusText.Text =
                $"已粘贴剪贴板文本（{Encoding.UTF8.GetByteCount(text):N0} 字节），请确认目标手机后点击「发送到手机」。";
        }
        catch (Exception ex)
        {
            OutboundMessageStatusText.Text = $"读取剪贴板失败：{ex.Message}";
        }
    }

    private async void OnSendOutboundMessageClick(object sender, RoutedEventArgs e)
    {
        if (_messagesBusy || _isClosingCleanedUp)
        {
            return;
        }

        var text = OutboundMessageTextBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            OutboundMessageStatusText.Text = "请输入或粘贴要发送给手机的文本或链接内容。";
            return;
        }

        var byteLength = Encoding.UTF8.GetByteCount(text);
        if (byteLength > MessageStore.MaxMessageUtf8Bytes)
        {
            OutboundMessageStatusText.Text =
                $"内容超过 64 KiB 协议上限（当前 {byteLength:N0} 字节），请改用文件分享。";
            return;
        }

        if (!HasAuthorizedPairedDevice())
        {
            OutboundMessageStatusText.Text = "当前尚未配对任何鸿蒙手机，请先完成扫码或连接请求审批。";
            return;
        }

        _messagesBusy = true;
        SendOutboundMessageButton.IsEnabled = false;
        PasteClipboardButton.IsEnabled = false;
        OutboundMessageTargetComboBox.IsEnabled = false;
        try
        {
            if (!_diagnostics.IsRunning)
            {
                OutboundMessageStatusText.Text = "连接会话未启动，正在自动开启宿主服务…";
                await EnsureReceiveHostAsync();
            }

            var (record, sentRealtime) = await _diagnostics.SendTextToPairedDeviceAsync(
                _outboundTargetDeviceId, text);
            OutboundMessageTextBox.Text = string.Empty;
            OutboundMessageStatusText.Text = sentRealtime
                ? $"已实时推送至 {record.DeviceName}。"
                : $"手机当前在后台或离线，已存入离线事件队列，{record.DeviceName} 回到前台后将自动补拉送达。";
            RefreshMessagesUi();
        }
        catch (MessageStoreException ex)
        {
            OutboundMessageStatusText.Text = $"发送被拒绝（{ex.Code}）。";
        }
        catch (Exception ex)
        {
            OutboundMessageStatusText.Text = $"发送失败：{ex.Message}";
        }
        finally
        {
            _messagesBusy = false;
            SendOutboundMessageButton.IsEnabled = true;
            PasteClipboardButton.IsEnabled = true;
            RefreshMessagesUi();
        }
    }

    private void OnRefreshMessagesClick(object sender, RoutedEventArgs e) => RefreshMessagesUi();

    private async void OnClearMessagesClick(object sender, RoutedEventArgs e)
    {
        if (_messagesBusy || _isClosingCleanedUp || _pairDialogOpen || _confirmDialogOpen)
        {
            return;
        }

        var hasMessages = _diagnostics.GetStoredMessages(null, 1).Count > 0;
        if (!hasMessages)
        {
            OutboundMessageStatusText.Text = "当前没有可清空的文本与链接消息记录。";
            return;
        }

        if (RootLayout.XamlRoot is { } xamlRoot)
        {
            _confirmDialogOpen = true;
            ContentDialogResult result;
            try
            {
                var confirmDialog = new ContentDialog
                {
                    XamlRoot = xamlRoot,
                    RequestedTheme = RootLayout.RequestedTheme,
                    Title = "清空消息记录",
                    Content = "确认清空全部收发文本与链接消息记录？此操作不可撤销。",
                    PrimaryButtonText = "确认清空",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                result = await confirmDialog.ShowAsync();
            }
            finally
            {
                _confirmDialogOpen = false;
            }

            if (result != ContentDialogResult.Primary || _isClosingCleanedUp || _messagesBusy)
            {
                return;
            }
        }

        try
        {
            _diagnostics.ClearStoredMessages();
            OutboundMessageStatusText.Text = "已清空全部文本与链接消息记录。";
        }
        catch (Exception ex)
        {
            OutboundMessageStatusText.Text = $"清空消息失败：{ex.Message}";
            ShowConnectionNotice("操作失败", BrushOf(0xD9, 0x30, 0x26), "未能清空消息记录", ex.Message);
        }
        RefreshMessagesUi();
    }

    private void OnMessagesStateChanged()
    {
        if (_isClosingCleanedUp || _messagesRefreshQueued)
        {
            return;
        }

        _messagesRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _messagesRefreshQueued = false;
            if (!_isClosingCleanedUp)
            {
                RefreshMessagesUi();
            }
        });
    }

    private void OnInboundMessageReceived(StoredMessageRecord record)
    {
        TryShowWindowsToastNotification(record);

        if (_isClosingCleanedUp)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosingCleanedUp)
            {
                return;
            }

            try
            {
                RefreshMessagesUi();
                var isLink = string.Equals(record.Kind, MessageStore.KindLink, StringComparison.Ordinal);
                var kindText = isLink ? "链接" : "文本";
                var copied = false;
                var copyError = string.Empty;
                if (_diagnostics.AutoCopyInboundText && !string.IsNullOrEmpty(record.Content))
                {
                    (copied, copyError) = await TryCopyTextToClipboardAsync(record.Content);
                }

                if (_isClosingCleanedUp)
                {
                    return;
                }

                if (copied)
                {
                    OutboundMessageStatusText.Text = $"已自动复制来自 {record.DeviceName} 的{kindText}到本机剪贴板。";
                }
                else if (!string.IsNullOrEmpty(copyError))
                {
                    OutboundMessageStatusText.Text = $"收到来自 {record.DeviceName} 的{kindText}，但自动复制失败：{copyError}";
                }

                var preview = CompactMessagePreview(record.Content, 72);
                var showInboxJump = !string.Equals(_currentNavSection, "inbox", StringComparison.Ordinal);
                ShowConnectionNotice(
                    isLink ? "新链接" : "新文本",
                    BrushOf(0x0A, 0x59, 0xF7),
                    copied
                        ? $"收到来自 {record.DeviceName} 的{kindText}（已复制到本机剪贴板）"
                        : !string.IsNullOrEmpty(copyError)
                            ? $"收到来自 {record.DeviceName} 的{kindText}（自动复制失败：{copyError}）"
                            : $"收到来自 {record.DeviceName} 的{kindText}",
                    preview,
                    actionLabel: showInboxJump ? "查看收件箱" : null,
                    actionCallback: showInboxJump ? () => MainNavView.SelectedItem = NavInboxItem : null);
            }
            catch (Exception)
            {
            }
        });
    }

    private static string CompactMessagePreview(string content, int maxLength)
    {
        var singleLine = string.Join(' ',
            content.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= maxLength ? singleLine : $"{singleLine[..maxLength]}…";
    }

    private static void TryShowWindowsToastNotification(StoredMessageRecord record)
    {
        try
        {
            var isLink = string.Equals(record.Kind, MessageStore.KindLink, StringComparison.Ordinal);
            var heading = SecurityElement.Escape(
                $"来自 {record.DeviceName} 的{(isLink ? "链接分享" : "文本消息")}") ?? "鸿窗互联新消息";
            var preview = SecurityElement.Escape(CompactMessagePreview(record.Content, 120)) ?? string.Empty;
            var toastXml =
                $"<toast><visual><binding template=\"ToastGeneric\"><text>{heading}</text><text>{preview}</text></binding></visual></toast>";
            var xml = new XmlDocument();
            xml.LoadXml(toastXml);
            ToastNotificationManager.CreateToastNotifier("HongChuangLink").Show(new ToastNotification(xml));
        }
        catch (Exception)
        {
            // 未打包桌面会话缺少已注册 AUMID 时静默回退至窗口内通知浮层。
        }
    }
}
