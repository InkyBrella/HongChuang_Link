using System.Security.Cryptography;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证双端文件传输实时进度事件（UploadStore 分块接收进度与 ShareStore 分块发送幂等进度）及桌面端主题偏好持久化。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class TransferProgressAndThemeTests
{
    [Fact]
    public async Task UploadStoreEmitsProgressNotificationsOnCreateChunkCompleteAndCancel()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "hcl-upload-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var events = new List<UploadProgressNotification>();
            var cancelledEvents = new List<UploadCancelledNotification>();
            using var store = new UploadStore(tempRoot);
            store.UploadProgressChanged += notice => events.Add(notice);
            store.UploadCancelled += notice => cancelledEvents.Add(notice);

            var payload = new byte[UploadStore.ChunkUnit + 4096];
            RandomNumberGenerator.Fill(payload);
            var wholeSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            var reqId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var (created, isNew) = await store.CreateAsync(reqId, "progress-demo.bin", payload.Length, wholeSha,
                CancellationToken.None, "dev-phone-1");
            Assert.True(isNew);
            Assert.Single(events);
            Assert.Equal("receiving", events[0].State);
            Assert.Equal(0, events[0].CommittedBytes);
            Assert.Equal(payload.Length, events[0].TotalBytes);

            var chunk1 = payload.AsMemory(0, UploadStore.ChunkUnit);
            var chunk2 = payload.AsMemory(UploadStore.ChunkUnit);
            await using (var s1 = new MemoryStream(chunk1.ToArray()))
            {
                await store.PutChunkAsync(created.UploadId, 0, chunk1.Length, s1, CancellationToken.None,
                    Convert.ToHexStringLower(SHA256.HashData(chunk1.Span)), "dev-phone-1");
            }

            Assert.Equal(2, events.Count);
            Assert.Equal(UploadStore.ChunkUnit, events[1].CommittedBytes);
            Assert.Equal("receiving", events[1].State);

            await using (var s2 = new MemoryStream(chunk2.ToArray()))
            {
                await store.PutChunkAsync(created.UploadId, UploadStore.ChunkUnit, chunk2.Length, s2,
                    CancellationToken.None, Convert.ToHexStringLower(SHA256.HashData(chunk2.Span)), "dev-phone-1");
            }

            await store.CompleteAsync(created.UploadId, CancellationToken.None, "dev-phone-1");
            Assert.Equal(4, events.Count);
            Assert.Equal("completed", events[3].State);
            Assert.Equal(payload.Length, events[3].CommittedBytes);

            // 验证取消路径触发 cancelled 终态通知与单次 UploadCancelled 通知（幂等重入不重复弹窗，设备级清理不误报手机取消）。
            var reqId2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var (created2, _) = await store.CreateAsync(reqId2, "cancel-demo.bin", payload.Length, wholeSha,
                CancellationToken.None, "dev-phone-1");
            await using (var sCancelChunk = new MemoryStream(chunk1.ToArray()))
            {
                await store.PutChunkAsync(created2.UploadId, 0, chunk1.Length, sCancelChunk, CancellationToken.None,
                    Convert.ToHexStringLower(SHA256.HashData(chunk1.Span)), "dev-phone-1");
            }

            await store.CancelAsync(created2.UploadId, CancellationToken.None, "dev-phone-1");
            await store.CancelAsync(created2.UploadId, CancellationToken.None, "dev-phone-1");
            Assert.Equal("cancelled", events[^1].State);
            Assert.Equal(created2.UploadId, events[^1].UploadId);
            Assert.Single(cancelledEvents);
            Assert.Equal(created2.UploadId, cancelledEvents[0].UploadId);
            Assert.Equal("cancel-demo.bin", cancelledEvents[0].FileName);
            Assert.Equal(UploadStore.ChunkUnit, cancelledEvents[0].CommittedBytes);
            Assert.Equal(payload.Length, cancelledEvents[0].TotalBytes);
            Assert.Equal("dev-phone-1", cancelledEvents[0].OwnerDeviceId);

            var reqId3 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            _ = await store.CreateAsync(reqId3, "purge-demo.bin", payload.Length, wholeSha,
                CancellationToken.None, "dev-phone-1");
            store.PurgeDeviceUploads("dev-phone-1");
            Assert.Single(cancelledEvents);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ShareStoreTracksIdempotentChunkProgressAndResetsOnReplayFromStart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "hcl-share-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var filePath = Path.Combine(tempRoot, "shared-video.bin");
            var payload = new byte[ShareStore.ChunkSize + 8192];
            RandomNumberGenerator.Fill(payload);
            await File.WriteAllBytesAsync(filePath, payload);

            var progressSnapshots = new List<ShareStatus>();
            using var store = new ShareStore();
            store.TransferProgressChanged += snap => progressSnapshots.Add(snap);

            var initial = await store.PublishAsync(filePath);
            Assert.Equal("active", initial.State);
            Assert.Equal(0, initial.TransferredBytes);
            Assert.False(initial.IsTransferActive);
            Assert.False(initial.IsTransferCompleted);

            // 第一块送达（重试重复送达同一块不应重复累加字节数）
            store.RecordChunkDelivered(initial.OfferId, 0, ShareStore.ChunkSize);
            store.RecordChunkDelivered(initial.OfferId, 0, ShareStore.ChunkSize);
            var mid = store.GetStatus();
            Assert.Equal(ShareStore.ChunkSize, mid.TransferredBytes);
            Assert.True(mid.IsTransferActive);
            Assert.False(mid.IsTransferCompleted);

            // 最后一块送达 -> 标记完成
            store.RecordChunkDelivered(initial.OfferId, ShareStore.ChunkSize, 8192);
            var done = store.GetStatus();
            Assert.Equal(payload.Length, done.TransferredBytes);
            Assert.False(done.IsTransferActive);
            Assert.True(done.IsTransferCompleted);

            // 手机重新从第 0 块发起第二轮完整下载时，进度自动从头开始计算
            store.RecordChunkDelivered(initial.OfferId, 0, ShareStore.ChunkSize);
            var replay = store.GetStatus();
            Assert.Equal(ShareStore.ChunkSize, replay.TransferredBytes);
            Assert.True(replay.IsTransferActive);
            Assert.False(replay.IsTransferCompleted);
            Assert.NotEmpty(progressSnapshots);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DeviceStorePersistsAndNormalizesAppThemeMode()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hcl-theme-pref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using (var store = new DeviceStore(tempDir))
            {
                Assert.Equal(DeviceStore.ThemeSystem, store.AppThemeMode);
                Assert.True(store.UpdateAppThemeMode("DARK"));
                Assert.Equal(DeviceStore.ThemeDark, store.AppThemeMode);
                Assert.False(store.UpdateAppThemeMode("dark"));
            }

            using (var reloaded = new DeviceStore(tempDir))
            {
                Assert.Equal(DeviceStore.ThemeDark, reloaded.AppThemeMode);
                Assert.True(reloaded.UpdateAppThemeMode("invalid-mode"));
                Assert.Equal(DeviceStore.ThemeSystem, reloaded.AppThemeMode);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
