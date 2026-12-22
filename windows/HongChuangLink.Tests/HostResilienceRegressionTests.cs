using System.Net;
using System.Security.Cryptography;
using System.Text;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 宿主存储与一致性高危缺陷回归测试套件：覆盖 H6（断电重启续传前缀哈希脱离单块超时）、
/// H7（MessageStore 持久化失败零内存/去重污染）、H8（Recover 逐目录异常隔离与锁定 meta 不误删）、
/// CompleteAsync 落盘失败回滚、DeviceStore 撤销回滚、按设备过滤消息以及生产宿主关闭未认证 /m0/control-probe。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class HostResilienceRegressionTests
{
    [Fact]
    public async Task HostStorageConsistencyAndResilienceRegressionsAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await VerifyH6DetachedPrefixHashPrimingSurvivesRequestTimeoutAsync(cts.Token);
        VerifyH7MessageStoreAtomicPersistCorruptSetAsideAndDeviceFilter();
        await VerifyH8RecoverIsolatesLockedStagingEntriesWithoutDeletionAsync(cts.Token);
        await VerifyCompleteAsyncRollsBackOnPersistFailureAndEmitsNotificationOnRetryAsync(cts.Token);
        VerifyDeviceStoreRevokeRollsBackOnPersistFailure();
        await VerifyUploadStoreDisposeReleasesDetachedPrimingHandleAsync(cts.Token);
        await VerifySasAckReturns503AndQrApprovalStaysPendingOnPersistFailureAsync(cts.Token);
        await VerifyPersistentHostDoesNotExposeControlProbeAsync(cts.Token);

        Console.WriteLine("PASS: Host resilience regressions (H6 detached priming & dispose wait, H7 MessageStore atomic persist/filter/SetAside, H8 Recover isolation, CompleteAsync/Revoke/SAS-503/QR rollback, /m0/control-probe disabled).");
    }

    private static async Task VerifyH6DetachedPrefixHashPrimingSurvivesRequestTimeoutAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-h6-");
        try
        {
            var totalBytes = 2 * UploadStore.ChunkUnit;
            var payload = new byte[totalBytes];
            RandomNumberGenerator.Fill(payload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string uploadId;

            using (var beforeRestart = new UploadStore(root, commitIntervalChunks: 1))
            {
                var (created, _) = await beforeRestart.CreateAsync(NewRequestId(), "slow-disk.bin",
                    totalBytes, expectedSha, ct, "dev-h6");
                uploadId = created.UploadId;
                using var chunk0 = new MemoryStream(payload, 0, UploadStore.ChunkUnit, writable: false);
                await beforeRestart.PutChunkAsync(uploadId, 0, UploadStore.ChunkUnit, chunk0, ct, ownerDeviceId: "dev-h6");
            }

            // Slow file system that pauses during OpenReadStream reads so Request 1 times out mid-priming.
            var slowFs = new SlowReadStorageFileSystem(PhysicalStorageFileSystem.Instance, delayPerReadMs: 30);
            using var afterRestart = new UploadStore(root, commitIntervalChunks: 1, fileSystem: slowFs);

            // Request 1 cancels after 80ms (simulating 15s phone chunk timeout on a slow disk).
            using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            var timedOut = false;
            try
            {
                using var chunk1Attempt1 = new MemoryStream(payload, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false);
                await afterRestart.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit, chunk1Attempt1,
                    shortTimeout.Token, ownerDeviceId: "dev-h6");
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
            }

            Assert.True(timedOut, "First resumed chunk attempt should time out while slow prefix hash is still running.");
            var openReadCountBeforeRetry = slowFs.OpenReadCount;
            Assert.True(openReadCountBeforeRetry == 1, $"Expected exactly 1 OpenReadStream during priming, got {openReadCountBeforeRetry}.");

            // Request 2 retries immediately and MUST reuse the in-flight PrimingHashTask instead of restarting from byte 0.
            using var chunk1Attempt2 = new MemoryStream(payload, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false);
            var statusAfterRetry = await afterRestart.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                chunk1Attempt2, ct, ownerDeviceId: "dev-h6");
            Assert.Equal(totalBytes, statusAfterRetry.CommittedOffset);
            Assert.Equal(1, slowFs.OpenReadCount);

            var completed = await afterRestart.CompleteAsync(uploadId, ct, "dev-h6");
            Assert.Equal("completed", completed.State);
            var inboxBytes = await File.ReadAllBytesAsync(Path.Combine(root, "inbox", completed.FileName!), ct);
            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(inboxBytes)).ToLowerInvariant());
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static void VerifyH7MessageStoreAtomicPersistCorruptSetAsideAndDeviceFilter()
    {
        var root = CreateTempDir("hcl-h7-");
        try
        {
            var store = new MessageStore(root);
            var msgPath = Path.Combine(root, "messages.json");
            // Seed a valid file, then hold an exclusive lock on messages.json so File.Move fails on Windows.
            var seed = store.ReceiveFromDevice("dev-a", "手机A", "req-seed-0001", "text", "t", "seed");
            Assert.False(seed.Duplicate);

            WithWriteBlockedFile(msgPath, () =>
            {
                Assert.ThrowsAny<Exception>(() =>
                    store.ReceiveFromDevice("dev-a", "手机A", "req-fail-0001", "text", "t", "must not phantom dedupe"));
            });

            // Retry after lock release: MUST NOT return phantom Duplicate==true and MUST persist cleanly.
            var retried = store.ReceiveFromDevice("dev-a", "手机A", "req-fail-0001", "text", "t", "must not phantom dedupe");
            Assert.False(retried.Duplicate);

            // Reload from disk to prove message survived.
            var reloaded = new MessageStore(root);
            Assert.Contains(reloaded.GetMessages(deviceId: "dev-a"), m => m.RequestId == "req-fail-0001");

            // Device isolation & undelivered-outbound protection test using DEFAULT retention cap (200 per device):
            // dev-b floods 210 messages; dev-a's earlier message AND undelivered PC->phone messages on BOTH devices must survive!
            var filterDir = CreateTempDir("hcl-h7-filter-");
            try
            {
                var filterStore = new MessageStore(filterDir);
                filterStore.ReceiveFromDevice("dev-a", "手机A", "req-a-0001", "text", "a", "hello from A");
                var undeliveredA = filterStore.CreateOutboundToDevice("dev-a", "手机A", "pending for A", deliveredImmediately: false);
                var undeliveredB = filterStore.CreateOutboundToDevice("dev-b", "手机B", "pending for B", deliveredImmediately: false);
                for (var i = 0; i < 210; i++)
                {
                    filterStore.ReceiveFromDevice("dev-b", "手机B", $"req-b-{i:D4}", "text", "b", $"flood {i}");
                }

                var devAMessages = filterStore.GetMessages(direction: null, limit: 50, deviceId: "dev-a");
                Assert.Equal(2, devAMessages.Count);
                Assert.Contains(devAMessages, m => m.Content == "hello from A");
                Assert.Contains(devAMessages, m => m.MessageId == undeliveredA.MessageId && !m.DeliveredToPeer);

                var devBMessages = filterStore.GetMessages(direction: null, limit: 250, deviceId: "dev-b");
                Assert.Equal(201, devBMessages.Count); // 200 delivered/inbound cap + 1 exempted undelivered outbound
                Assert.Contains(devBMessages, m => m.MessageId == undeliveredB.MessageId && !m.DeliveredToPeer);
                var undeliveredAll = filterStore.ListUndeliveredOutbound();
                Assert.Contains(undeliveredAll, m => m.MessageId == undeliveredA.MessageId);
                Assert.Contains(undeliveredAll, m => m.MessageId == undeliveredB.MessageId);
            }
            finally
            {
                TryDeleteDir(filterDir);
            }

            // Corrupted messages.json preservation test.
            var corruptDir = CreateTempDir("hcl-h7-corrupt-");
            try
            {
                var corruptPath = Path.Combine(corruptDir, "messages.json");
                File.WriteAllText(corruptPath, "{not valid json", Encoding.UTF8);
                var recovered = new MessageStore(corruptDir);
                Assert.Empty(recovered.GetMessages());
                var preserved = Directory.GetFiles(corruptDir, "messages.json.unreadable-*");
                Assert.Single(preserved);
            }
            finally
            {
                TryDeleteDir(corruptDir);
            }
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyH8RecoverIsolatesLockedStagingEntriesWithoutDeletionAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-h8-");
        try
        {
            var payload = new byte[UploadStore.ChunkUnit];
            RandomNumberGenerator.Fill(payload);
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string healthyId;
            string lockedDataId;
            string lockedMetaId;

            using (var store = new UploadStore(root, commitIntervalChunks: 1))
            {
                var (h, _) = await store.CreateAsync(NewRequestId(), "healthy.bin", payload.Length, sha, ct, "dev-1");
                healthyId = h.UploadId;
                var (ld, _) = await store.CreateAsync(NewRequestId(), "locked-data.bin", payload.Length, sha, ct, "dev-2");
                lockedDataId = ld.UploadId;
                var (lm, _) = await store.CreateAsync(NewRequestId(), "locked-meta.bin", payload.Length, sha, ct, "dev-3");
                lockedMetaId = lm.UploadId;
            }

            // Make lockedDataId's data.part longer than CommittedOffset (0) so Recover attempts to open & truncate it,
            // while holding an exclusive lock on BOTH lockedDataId/data.part and lockedMetaId/meta.json.
            var lockedDataPath = Path.Combine(root, "uploads", lockedDataId, "data.part");
            File.WriteAllBytes(lockedDataPath, [1, 2, 3, 4]);
            var lockedMetaDir = Path.Combine(root, "uploads", lockedMetaId);
            var lockedMetaPath = Path.Combine(lockedMetaDir, "meta.json");

            using (var lockData = new FileStream(lockedDataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var lockMeta = new FileStream(lockedMetaPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Constructor MUST succeed and recover healthyId despite the two locked directories.
                using var recovered = new UploadStore(root, commitIntervalChunks: 1);
                var healthyStatus = await recovered.GetAsync(healthyId, ct, "dev-1");
                Assert.Equal("receiving", healthyStatus.State);
            }

            // Locked meta.json directory MUST NOT have been recursively deleted on transient IOException.
            Assert.True(Directory.Exists(lockedMetaDir) && File.Exists(lockedMetaPath),
                "Recover() must NOT delete a staging directory when meta.json hits a transient IOException lock.");
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyCompleteAsyncRollsBackOnPersistFailureAndEmitsNotificationOnRetryAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-complete-rb-");
        try
        {
            var payload = "complete rollback check"u8.ToArray();
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var faultFs = new FailNextMetaMoveFileSystem(PhysicalStorageFileSystem.Instance);
            var notifications = 0;

            using var store = new UploadStore(root, commitIntervalChunks: 1,
                faultHook: phase =>
                {
                    if (phase == "after_inbox_move_before_complete_persist")
                    {
                        faultFs.ArmFailNextMetaMove();
                    }
                },
                fileSystem: faultFs);
            store.UploadCompleted += _ => Interlocked.Increment(ref notifications);

            var (created, _) = await store.CreateAsync(NewRequestId(), "rb.txt", payload.Length, sha, ct, "dev-rb");
            using var body = new MemoryStream(payload, writable: false);
            await store.PutChunkAsync(created.UploadId, 0, payload.Length, body, ct, ownerDeviceId: "dev-rb");

            // First CompleteAsync moves file to inbox then fails Persist(Completed): must throw and roll back memory state.
            await Assert.ThrowsAsync<UploadException>(() => store.CompleteAsync(created.UploadId, ct, "dev-rb"));
            Assert.Equal(0, Volatile.Read(ref notifications));
            var midStatus = await store.GetAsync(created.UploadId, ct, "dev-rb");
            Assert.Equal("receiving", midStatus.State);

            // Second CompleteAsync retries: verifies inbox destination, persists Completed, AND fires UploadCompleted once.
            var retried = await store.CompleteAsync(created.UploadId, ct, "dev-rb");
            Assert.Equal("completed", retried.State);
            Assert.Equal(1, Volatile.Read(ref notifications));
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static void VerifyDeviceStoreRevokeRollsBackOnPersistFailure()
    {
        var root = CreateTempDir("hcl-dev-rb-");
        try
        {
            using var store = new DeviceStore(root);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            Assert.True(store.RecordDevice("dev-rb-1", null, "手机1", "harmonyos", "127.0.0.1", "inst-1", spki, "huks_tee"));
            var devicesPath = Path.Combine(root, "devices.json");

            WithWriteBlockedFile(devicesPath, () =>
            {
                Assert.ThrowsAny<Exception>(() => store.Revoke("dev-rb-1"));
            });

            var surviving = store.GetDevice("dev-rb-1");
            Assert.NotNull(surviving);
            Assert.True(surviving!.IsDefault);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyPersistentHostDoesNotExposeControlProbeAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-no-m0-");
        var stateDir = Path.Combine(root, "state");
        try
        {
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "无M0探针宿主",
                Devices = devices,
                PairRequests = new PairRequestStore(),
                Control = new ControlChannelHub(),
                Shares = shares,
                StorageRoot = root
            });
            await app.StartAsync(ct);
            var origin = new Uri(app.Urls.Single());
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var client = new HttpClient(handler);
            var resp = await client.GetAsync(new Uri(origin, "/m0/control-probe"), ct);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            await app.StopAsync(ct);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static string NewRequestId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task VerifyUploadStoreDisposeReleasesDetachedPrimingHandleAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-dispose-prime-");
        try
        {
            var totalBytes = 2 * UploadStore.ChunkUnit;
            var payload = new byte[totalBytes];
            RandomNumberGenerator.Fill(payload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string uploadId;

            using (var beforeRestart = new UploadStore(root, commitIntervalChunks: 1))
            {
                var (created, _) = await beforeRestart.CreateAsync(NewRequestId(), "dispose-prime.bin",
                    totalBytes, expectedSha, ct, "dev-dp");
                uploadId = created.UploadId;
                using var chunk0 = new MemoryStream(payload, 0, UploadStore.ChunkUnit, writable: false);
                await beforeRestart.PutChunkAsync(uploadId, 0, UploadStore.ChunkUnit, chunk0, ct, ownerDeviceId: "dev-dp");
            }

            var slowFs = new SlowReadStorageFileSystem(PhysicalStorageFileSystem.Instance, delayPerReadMs: 300);
            var restarted = new UploadStore(root, commitIntervalChunks: 1, fileSystem: slowFs);
            using (var quickCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(40)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using var chunk1Attempt = new MemoryStream(payload, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false);
                    await restarted.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                        chunk1Attempt, quickCancel.Token, ownerDeviceId: "dev-dp");
                });
            }

            // Dispose must cancel and wait for the detached priming reader to close data.part before returning.
            restarted.Dispose();

            // Immediate reopen and resume MUST succeed without any Windows FileShare.None sharing violation.
            using var reopened = new UploadStore(root, commitIntervalChunks: 1);
            using var chunk1Final = new MemoryStream(payload, UploadStore.ChunkUnit, UploadStore.ChunkUnit, writable: false);
            await reopened.PutChunkAsync(uploadId, UploadStore.ChunkUnit, UploadStore.ChunkUnit,
                chunk1Final, ct, ownerDeviceId: "dev-dp");
            var completed = await reopened.CompleteAsync(uploadId, ct, "dev-dp");
            Assert.Equal("completed", completed.State);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static async Task VerifySasAckReturns503AndQrApprovalStaysPendingOnPersistFailureAsync(CancellationToken ct)
    {
        var root = CreateTempDir("hcl-pair-503-");
        var stateDir = Path.Combine(root, "state");
        try
        {
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir);
            using var devices = new DeviceStore(stateDir);
            using var shares = new ShareStore();
            using var seedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var seedSpki = Convert.ToBase64String(seedKey.ExportSubjectPublicKeyInfo());
            Assert.True(devices.RecordDevice("seed-dev", null, "种子手机", "harmonyos", "127.0.0.1", "seed-inst", seedSpki, "huks_tee"));

            var pairs = new PairRequestStore();
            var pairing = new PairingSession { RequireOperatorApproval = true };
            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "配对503回滚宿主",
                Devices = devices,
                Pairing = pairing,
                PairRequests = pairs,
                Control = new ControlChannelHub(),
                Shares = shares,
                StorageRoot = root
            });
            await app.StartAsync(ct);
            var origin = new Uri(app.Urls.Single());
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var http = new HttpClient(handler);

            // 1) SAS /ack when devices.json write is blocked MUST return 503 device_store_unavailable (not 500).
            pairs.OpenPairingWindow();
            using var cliKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var cliSpki = Convert.ToBase64String(cliKey.ExportSubjectPublicKeyInfo());
            var np = RandomNumberGenerator.GetBytes(32);
            var commitHex = Convert.ToHexString(SHA256.HashData(np)).ToLowerInvariant();
            var npHex = Convert.ToHexString(np).ToLowerInvariant();

            var createResp = await http.PostAsync(new Uri(origin, "/v1/pair/requests"),
                new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                {
                    clientName = "测试手机",
                    platform = "harmonyos",
                    clientInstanceId = "sas-503-inst",
                    commit = commitHex,
                    clientPublicKey = cliSpki,
                    clientKeyTier = "huks_tee"
                }), Encoding.UTF8, "application/json"), ct);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            using var createDoc = System.Text.Json.JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(ct));
            var requestId = createDoc.RootElement.GetProperty("requestId").GetString()!;
            var pollToken = createDoc.RootElement.GetProperty("pollToken").GetString()!;

            using var revealReq = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{requestId}/reveal"));
            revealReq.Headers.Add("X-Pair-Token", pollToken);
            revealReq.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { np = npHex }),
                Encoding.UTF8, "application/json");
            var revealResp = await http.SendAsync(revealReq, ct);
            Assert.Equal(HttpStatusCode.OK, revealResp.StatusCode);
            Assert.True(pairs.Approve(requestId));

            var devicesPath = Path.Combine(stateDir, "devices.json");
            WithWriteBlockedFile(devicesPath, () =>
            {
                using var ackReq = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{requestId}/ack"));
                ackReq.Headers.Add("X-Pair-Token", pollToken);
                var ackResp = http.SendAsync(ackReq, ct).GetAwaiter().GetResult();
                Assert.Equal(HttpStatusCode.ServiceUnavailable, ackResp.StatusCode);
                var body = ackResp.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult();
                Assert.Contains("device_store_unavailable", body, StringComparison.Ordinal);
            });

            // 2) PairingSession two-phase approval rollback keeps redemption in "pending" (no phantom "approved").
            var qrJson = pairing.Issue(origin.ToString().TrimEnd('/'), identity.CaDerBase64, identity.ServerPublicKeyPin);
            Assert.NotNull(qrJson);
            using var qrDoc = System.Text.Json.JsonDocument.Parse(qrJson!);
            var inviteToken = qrDoc.RootElement.GetProperty("token").GetString()!;
            var qrRedeem = pairing.BeginRedeem(inviteToken, "扫码手机", "qr-rb-inst", cliSpki, "127.0.0.1", "huks_tee");
            Assert.NotNull(qrRedeem);
            Assert.True(qrRedeem!.IsPendingApproval);
            var begun = pairing.BeginApprovePending(qrRedeem.RedemptionId);
            Assert.NotNull(begun);
            WithWriteBlockedFile(devicesPath, () =>
            {
                Assert.ThrowsAny<Exception>(() => devices.RecordDevice(begun!.Value.DeviceId, begun.Value.Credential,
                    begun.Value.ClientName, "harmonyos", begun.Value.RemoteIp, begun.Value.ClientInstanceId,
                    begun.Value.ClientPublicKey, "huks_tee"));
            });
            pairing.CancelApprovePending(qrRedeem.RedemptionId);
            var polled = pairing.PollRedemption(qrRedeem.RedemptionId, qrRedeem.PollToken);
            Assert.Equal(200, polled.HttpStatus);
            Assert.Equal("pending", polled.Status);
            Assert.Null(devices.GetDevice(begun!.Value.DeviceId));
            await app.StopAsync(ct);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    private static void WithWriteBlockedFile(string filePath, Action action)
    {
        if (OperatingSystem.IsWindows())
        {
            using var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            action();
            return;
        }

        // On Linux/POSIX, FileShare.None advisory flock does not block rename(2). Replacing the target
        // path with a directory causes File.Move(tmp, filePath, overwrite: true) to fail deterministically
        // with EISDIR even when running as root inside CI containers.
        var backupPath = filePath + ".bak-" + Guid.NewGuid().ToString("N");
        File.Move(filePath, backupPath, overwrite: true);
        Directory.CreateDirectory(filePath);
        try
        {
            action();
        }
        finally
        {
            if (Directory.Exists(filePath))
            {
                Directory.Delete(filePath, recursive: true);
            }

            File.Move(backupPath, filePath, overwrite: true);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class SlowReadStorageFileSystem(IStorageFileSystem inner, int delayPerReadMs) : IStorageFileSystem
    {
        private int _openReadCount;
        public int OpenReadCount => Volatile.Read(ref _openReadCount);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public IEnumerable<string> EnumerateDirectories(string path) => inner.EnumerateDirectories(path);
        public bool FileExists(string path) => inner.FileExists(path);
        public long GetFileLength(string path) => inner.GetFileLength(path);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public Stream OpenReadStream(string path)
        {
            Interlocked.Increment(ref _openReadCount);
            return new DelayedReadStream(inner.OpenReadStream(path), delayPerReadMs);
        }

        public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0) =>
            inner.OpenOrCreateDataStream(path, preallocationSize);
        public void WriteThroughFile(string path, ReadOnlySpan<byte> data) =>
            inner.WriteThroughFile(path, data);
        public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> data) =>
            inner.WriteInPlaceNonAtomic(path, data);
        public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite) =>
            inner.MoveFileWriteThrough(sourcePath, destinationPath, overwrite);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);
        public long GetAvailableFreeSpace(string path) => inner.GetAvailableFreeSpace(path);
        public void TryWriteMarkOfTheWeb(string path) => inner.TryWriteMarkOfTheWeb(path);
    }

    private sealed class DelayedReadStream(Stream inner, int delayMs) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayMs, cancellationToken);
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FailNextMetaMoveFileSystem(IStorageFileSystem inner) : IStorageFileSystem
    {
        private int _failNextMetaMove;
        public void ArmFailNextMetaMove() => Interlocked.Exchange(ref _failNextMetaMove, 1);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public IEnumerable<string> EnumerateDirectories(string path) => inner.EnumerateDirectories(path);
        public bool FileExists(string path) => inner.FileExists(path);
        public long GetFileLength(string path) => inner.GetFileLength(path);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public Stream OpenReadStream(string path) => inner.OpenReadStream(path);
        public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0) =>
            inner.OpenOrCreateDataStream(path, preallocationSize);
        public void WriteThroughFile(string path, ReadOnlySpan<byte> data) =>
            inner.WriteThroughFile(path, data);
        public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> data) =>
            inner.WriteInPlaceNonAtomic(path, data);
        public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite)
        {
            if (destinationPath.EndsWith("meta.json", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _failNextMetaMove, 0) == 1)
            {
                throw new IOException("Simulated meta persist failure after inbox move.");
            }

            inner.MoveFileWriteThrough(sourcePath, destinationPath, overwrite);
        }

        public void DeleteFile(string path) => inner.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);
        public long GetAvailableFreeSpace(string path) => inner.GetAvailableFreeSpace(path);
        public void TryWriteMarkOfTheWeb(string path) => inner.TryWriteMarkOfTheWeb(path);
    }
}
