using System.Diagnostics;
using System.Security.Cryptography;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证 UploadStore 孤儿任务接管、O(1) 启动恢复、7 天全状态保留清理、锁外流式哈希并发以及增强崩溃状态枚举器的测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P45BStorageTests
{
    /// <summary>
    /// 运行 P4.5-B 活跃上传冲突与超时接管、O(1) 恢复与保留期清理、锁外哈希并发性及增强崩溃枚举全量测试。
    /// </summary>
    [Fact]
    public async Task ActiveUploadTakeoverO1RecoveryLockFreeHashingAndCrashEnumerationAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行全部 P45B 存储与崩溃恢复内部测试流程。
    /// </summary>
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await VerifyActiveUploadIdAndIdleTimeoutTakeoverAsync(cancellationToken);
        await VerifyO1RecoveryAndSevenDayRetentionAsync(cancellationToken);
        await VerifyLockFreeHashConcurrencyInPutChunkAsync(cancellationToken);
        await VerifyLockFreeHashConcurrencyInCompleteAsync(cancellationToken);
        await VerifyEnhancedCrashStateEnumeratorAsync(cancellationToken);

        Console.WriteLine(
            "PASS: P45B storage active-upload takeover, O(1) recovery, 7-day retention, lock-free hashing, and crash enumeration verified.");
    }

    /// <summary>
    /// 验证同设备并发创建上传返回 <c>ActiveUploadId</c> 冲突提示，以及超过空闲阈值后自动取消旧任务并接管分配新任务。
    /// </summary>
    private static async Task VerifyActiveUploadIdAndIdleTimeoutTakeoverAsync(CancellationToken cancellationToken)
    {
        var tempRoot = CreateTempDirectory("takeover");
        try
        {
            var storeRoot = Path.Combine(tempRoot, "store");
            var inboxRoot = Path.Combine(tempRoot, "inbox");
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));
            var payload = CreateDeterministicPayload(8192, seed: 11);
            var sha256 = ComputeSha256Hex(payload);

            using var store = new UploadStore(storeRoot, inboxRoot, clock: clock);

            var first = await store.CreateAsync(NewRequestId(), "first.bin", payload.Length, sha256,
                cancellationToken, ownerDeviceId: "device-a");
            Assert(first.Created, "Expected first upload to be created.");
            var firstId = first.Status.UploadId;
            var firstDataPath = Path.Combine(storeRoot, "uploads", firstId, "data.part");
            Assert(File.Exists(firstDataPath), "Expected first upload data.part to exist after creation.");

            clock.Advance(TimeSpan.FromMinutes(29));

            var conflict = await AssertThrowsUploadExceptionAsync(
                () => store.CreateAsync(NewRequestId(), "second.bin", payload.Length, sha256,
                    cancellationToken, ownerDeviceId: "device-a"),
                expectedStatusCode: 409,
                expectedCode: "upload_in_progress");
            Assert(string.Equals(conflict.ActiveUploadId, firstId, StringComparison.Ordinal),
                $"Expected ActiveUploadId '{firstId}', got '{conflict.ActiveUploadId}'.");

            var otherDevice = await store.CreateAsync(NewRequestId(), "other.bin", payload.Length, sha256,
                cancellationToken, ownerDeviceId: "device-b");
            Assert(otherDevice.Created, "Expected independent device upload to succeed without conflict.");
            await store.CancelAsync(otherDevice.Status.UploadId, cancellationToken, ownerDeviceId: "device-b");

            clock.Advance(TimeSpan.FromMinutes(2));

            var takeover = await store.CreateAsync(NewRequestId(), "takeover.bin", payload.Length, sha256,
                cancellationToken, ownerDeviceId: "device-a");
            Assert(takeover.Created, "Expected stale upload after 31 minutes to be automatically taken over.");
            Assert(!string.Equals(takeover.Status.UploadId, firstId, StringComparison.Ordinal),
                "Expected takeover to allocate a new uploadId.");

            var firstAfterTakeover = await store.GetAsync(firstId, cancellationToken, ownerDeviceId: "device-a");
            Assert(firstAfterTakeover.State == "cancelled",
                $"Expected stale upload state to become 'cancelled', got '{firstAfterTakeover.State}'.");
            Assert(!File.Exists(firstDataPath),
                "Expected stale upload data.part to be deleted upon automatic cancellation.");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 验证宿主重启时对已完成上传零收件箱文件读取的 O(1) 恢复，以及超过 7 天后清理元数据目录而保留收件箱落盘文件。
    /// </summary>
    private static async Task VerifyO1RecoveryAndSevenDayRetentionAsync(CancellationToken cancellationToken)
    {
        var tempRoot = CreateTempDirectory("recovery");
        try
        {
            var storeRoot = Path.Combine(tempRoot, "store");
            var inboxRoot = Path.Combine(tempRoot, "inbox");
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 2, 10, 0, 0, TimeSpan.Zero));
            var countingFs = new CountingReadFileSystem(PhysicalStorageFileSystem.Instance, inboxRoot);
            var payload = CreateDeterministicPayload(64 * 1024, seed: 23);
            var sha256 = ComputeSha256Hex(payload);

            string uploadId;
            string finalName;
            using (var writerStore = new UploadStore(storeRoot, inboxRoot, fileSystem: countingFs, clock: clock))
            {
                var created = await writerStore.CreateAsync(NewRequestId(), "report.pdf", payload.Length, sha256,
                    cancellationToken, ownerDeviceId: "device-a");
                uploadId = created.Status.UploadId;

                using var body = new MemoryStream(payload, writable: false);
                await writerStore.PutChunkAsync(uploadId, 0, payload.Length, body, cancellationToken,
                    ownerDeviceId: "device-a");

                var completed = await writerStore.CompleteAsync(uploadId, cancellationToken, ownerDeviceId: "device-a");
                Assert(completed.State == "completed", "Expected initial upload to complete.");
                Assert(!string.IsNullOrEmpty(completed.FileName), "Expected completed status to carry FinalName.");
                finalName = completed.FileName!;
            }

            var inboxFilePath = Path.Combine(inboxRoot, finalName);
            Assert(File.Exists(inboxFilePath), "Expected delivered file to exist in inbox.");

            countingFs.ResetInboxReadCount();
            clock.Advance(TimeSpan.FromHours(12));

            using (var recoveredStore = new UploadStore(storeRoot, inboxRoot, fileSystem: countingFs, clock: clock))
            {
                Assert(countingFs.InboxReadCount == 0,
                    $"Expected O(1) recovery to perform 0 reads on inbox files, got {countingFs.InboxReadCount}.");

                var status = await recoveredStore.GetAsync(uploadId, cancellationToken, ownerDeviceId: "device-a");
                Assert(status.State == "completed",
                    $"Expected recovered upload state 'completed', got '{status.State}'.");
                Assert(string.Equals(status.FileName, finalName, StringComparison.Ordinal),
                    $"Expected recovered FinalName '{finalName}', got '{status.FileName}'.");
            }

            countingFs.ResetInboxReadCount();
            clock.Advance(TimeSpan.FromDays(8));

            using (var prunedStore = new UploadStore(storeRoot, inboxRoot, fileSystem: countingFs, clock: clock))
            {
                Assert(countingFs.InboxReadCount == 0,
                    $"Expected retention cleanup recovery to perform 0 reads on inbox files, got {countingFs.InboxReadCount}.");

                var uploadMetaDir = Path.Combine(storeRoot, "uploads", uploadId);
                Assert(!Directory.Exists(uploadMetaDir),
                    "Expected completed upload metadata directory older than 7 days to be deleted.");

                await AssertThrowsUploadExceptionAsync(
                    () => prunedStore.GetAsync(uploadId, cancellationToken, ownerDeviceId: "device-a"),
                    expectedStatusCode: 404,
                    expectedCode: "upload_not_found");

                Assert(File.Exists(inboxFilePath),
                    "Expected inbox file to remain intact after 7-day upload metadata cleanup.");
                var retainedBytes = await File.ReadAllBytesAsync(inboxFilePath, cancellationToken);
                Assert(retainedBytes.AsSpan().SequenceEqual(payload),
                    "Expected retained inbox file content to match original payload.");
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 验证 <c>PutChunkAsync</c> 跨重启补算前缀哈希期间在全局锁外执行 I/O，不阻塞其他设备上传且正确维护单任务忙碌互斥与锁外完成回调。
    /// </summary>
    private static async Task VerifyLockFreeHashConcurrencyInPutChunkAsync(CancellationToken cancellationToken)
    {
        var tempRoot = CreateTempDirectory("lockfree-put");
        try
        {
            var storeRoot = Path.Combine(tempRoot, "store");
            var inboxRoot = Path.Combine(tempRoot, "inbox");
            var payloadA = CreateDeterministicPayload(UploadStore.ChunkUnit + 4096, seed: 37);
            var sha256A = ComputeSha256Hex(payloadA);

            string uploadIdA;
            using (var initialStore = new UploadStore(storeRoot, inboxRoot))
            {
                var createdA = await initialStore.CreateAsync(NewRequestId(), "large-a.bin", payloadA.Length, sha256A,
                    cancellationToken, ownerDeviceId: "device-a");
                uploadIdA = createdA.Status.UploadId;

                using var chunk1 = new MemoryStream(payloadA, 0, UploadStore.ChunkUnit, writable: false);
                var afterChunk1 = await initialStore.PutChunkAsync(uploadIdA, 0, UploadStore.ChunkUnit, chunk1,
                    cancellationToken, ownerDeviceId: "device-a");
                Assert(afterChunk1.CommittedOffset == UploadStore.ChunkUnit, "Expected first chunk to commit.");
            }

            var targetDataPath = Path.Combine(storeRoot, "uploads", uploadIdA, "data.part");
            var gatedFs = new GatedDataReadFileSystem(PhysicalStorageFileSystem.Instance, targetDataPath);
            using var store = new UploadStore(storeRoot, inboxRoot, fileSystem: gatedFs);

            var notifications = new List<UploadCompletedNotification>();
            var callbackGateCheckFailed = false;
            store.UploadCompleted += notification =>
            {
                lock (notifications)
                {
                    notifications.Add(notification);
                }

                var reentrantTask = store.GetAsync(notification.UploadId, CancellationToken.None,
                    notification.OwnerDeviceId);
                if (!reentrantTask.Wait(TimeSpan.FromMilliseconds(500)))
                {
                    callbackGateCheckFailed = true;
                }
            };

            var chunk2Length = payloadA.Length - UploadStore.ChunkUnit;
            var resumeTask = Task.Run(async () =>
            {
                using var chunk2 = new MemoryStream(payloadA, UploadStore.ChunkUnit, chunk2Length, writable: false);
                return await store.PutChunkAsync(uploadIdA, UploadStore.ChunkUnit, chunk2Length, chunk2,
                    cancellationToken, ownerDeviceId: "device-a");
            }, cancellationToken);

            await gatedFs.EnteredReadGate.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert(!resumeTask.IsCompleted, "Expected PutChunkAsync to pause at the lock-free hash read gate.");

            var payloadB = CreateDeterministicPayload(4096, seed: 41);
            var sha256B = ComputeSha256Hex(payloadB);
            var stopwatch = Stopwatch.StartNew();
            await CompleteSingleChunkUploadAsync(store, "fast-b.bin", payloadB, sha256B, "device-b", cancellationToken)
                .WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
            stopwatch.Stop();
            Assert(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
                $"Expected deviceB upload to finish within 500ms while deviceA hashes outside lock, took {stopwatch.Elapsed.TotalMilliseconds:F1}ms.");
            Assert(!resumeTask.IsCompleted, "Expected deviceA hash gate to still be held after deviceB finished.");

            using (var duplicateChunk = new MemoryStream(payloadA, UploadStore.ChunkUnit, chunk2Length, writable: false))
            {
                var busyPut = await AssertThrowsUploadExceptionAsync(
                    () => store.PutChunkAsync(uploadIdA, UploadStore.ChunkUnit, chunk2Length, duplicateChunk,
                        cancellationToken, ownerDeviceId: "device-a"),
                    expectedStatusCode: 409,
                    expectedCode: "upload_busy");
                Assert(string.Equals(busyPut.ActiveUploadId, uploadIdA, StringComparison.Ordinal),
                    $"Expected busy PutChunkAsync ActiveUploadId '{uploadIdA}', got '{busyPut.ActiveUploadId}'.");
            }

            var busyCancel = await AssertThrowsUploadExceptionAsync(
                () => store.CancelAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a"),
                expectedStatusCode: 409,
                expectedCode: "upload_busy");
            Assert(string.Equals(busyCancel.ActiveUploadId, uploadIdA, StringComparison.Ordinal),
                $"Expected busy CancelAsync ActiveUploadId '{uploadIdA}', got '{busyCancel.ActiveUploadId}'.");

            var statusWhileBusy = await store.GetAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a");
            Assert(statusWhileBusy.State == "receiving" && statusWhileBusy.CommittedOffset == UploadStore.ChunkUnit,
                "Expected read-only GetAsync to succeed without blocking while upload is busy.");

            gatedFs.ReleaseReadGate.TrySetResult();

            var resumedChunk2 = await resumeTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert(resumedChunk2.CommittedOffset == payloadA.Length,
                "Expected resumed second chunk to commit full payload length after gate release.");

            var completedA = await store.CompleteAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a");
            Assert(completedA.State == "completed", "Expected deviceA upload to complete after gate release.");

            var idempotentCompleteA = await store.CompleteAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a");
            Assert(idempotentCompleteA.State == "completed", "Expected idempotent CompleteAsync to return completed.");
            Assert(!callbackGateCheckFailed,
                "Expected UploadCompleted event to fire outside _gate lock without reentrant deadlock.");

            List<UploadCompletedNotification> deviceANotifications;
            lock (notifications)
            {
                deviceANotifications = notifications
                    .Where(item => string.Equals(item.UploadId, uploadIdA, StringComparison.Ordinal))
                    .ToList();
            }

            Assert(deviceANotifications.Count == 1,
                $"Expected UploadCompleted to fire exactly once for uploadA, got {deviceANotifications.Count}.");
            var note = deviceANotifications[0];
            Assert(note.FileName == "large-a.bin" &&
                   note.FinalName == completedA.FileName &&
                   note.Size == payloadA.Length &&
                   note.Sha256 == sha256A &&
                   note.OwnerDeviceId == "device-a",
                "Expected UploadCompletedNotification fields to match completed upload metadata.");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 验证 <c>CompleteAsync</c> 整文件 SHA-256 校验在全局锁外流式执行，不阻塞其他设备并发上传并拒绝同任务重入完成或取消。
    /// </summary>
    private static async Task VerifyLockFreeHashConcurrencyInCompleteAsync(CancellationToken cancellationToken)
    {
        var tempRoot = CreateTempDirectory("lockfree-complete");
        try
        {
            var storeRoot = Path.Combine(tempRoot, "store");
            var inboxRoot = Path.Combine(tempRoot, "inbox");
            var payloadA = CreateDeterministicPayload(32 * 1024, seed: 53);
            var sha256A = ComputeSha256Hex(payloadA);

            string uploadIdA;
            using (var initialStore = new UploadStore(storeRoot, inboxRoot))
            {
                var createdA = await initialStore.CreateAsync(NewRequestId(), "complete-restart.bin", payloadA.Length,
                    sha256A, cancellationToken, ownerDeviceId: "device-a");
                uploadIdA = createdA.Status.UploadId;

                using var bodyA = new MemoryStream(payloadA, writable: false);
                await initialStore.PutChunkAsync(uploadIdA, 0, payloadA.Length, bodyA, cancellationToken,
                    ownerDeviceId: "device-a");
            }

            var targetDataPath = Path.Combine(storeRoot, "uploads", uploadIdA, "data.part");
            var gatedFs = new GatedDataReadFileSystem(PhysicalStorageFileSystem.Instance, targetDataPath);
            using var store = new UploadStore(storeRoot, inboxRoot, fileSystem: gatedFs);

            var deviceACompletedNotifications = 0;
            store.UploadCompleted += notification =>
            {
                if (string.Equals(notification.UploadId, uploadIdA, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref deviceACompletedNotifications);
                }
            };

            var completeTask = Task.Run(
                () => store.CompleteAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a"),
                cancellationToken);

            await gatedFs.EnteredReadGate.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert(!completeTask.IsCompleted, "Expected CompleteAsync to pause at the lock-free SHA-256 read gate.");

            var payloadB = CreateDeterministicPayload(2048, seed: 59);
            var sha256B = ComputeSha256Hex(payloadB);
            var stopwatch = Stopwatch.StartNew();
            await CompleteSingleChunkUploadAsync(store, "peer-b.bin", payloadB, sha256B, "device-b", cancellationToken)
                .WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
            stopwatch.Stop();
            Assert(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
                $"Expected deviceB upload to complete within 500ms while CompleteAsync hashes outside lock, took {stopwatch.Elapsed.TotalMilliseconds:F1}ms.");

            var busyComplete = await AssertThrowsUploadExceptionAsync(
                () => store.CompleteAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a"),
                expectedStatusCode: 409,
                expectedCode: "upload_busy");
            Assert(string.Equals(busyComplete.ActiveUploadId, uploadIdA, StringComparison.Ordinal),
                "Expected concurrent CompleteAsync to report ActiveUploadId.");

            var busyCancel = await AssertThrowsUploadExceptionAsync(
                () => store.CancelAsync(uploadIdA, cancellationToken, ownerDeviceId: "device-a"),
                expectedStatusCode: 409,
                expectedCode: "upload_busy");
            Assert(string.Equals(busyCancel.ActiveUploadId, uploadIdA, StringComparison.Ordinal),
                "Expected concurrent CancelAsync during CompleteAsync hashing to report ActiveUploadId.");

            gatedFs.ReleaseReadGate.TrySetResult();

            var finalStatusA = await completeTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert(finalStatusA.State == "completed", "Expected CompleteAsync to finish after gate release.");
            Assert(Volatile.Read(ref deviceACompletedNotifications) == 1,
                $"Expected UploadCompleted to fire once for CompleteAsync recovery path, got {deviceACompletedNotifications}.");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// 验证包含取消与断点续传工作负载的增强型崩溃状态枚举器零违规通过，并能捕获全部三种非原子/乱序写故障变异。
    /// </summary>
    private static async Task VerifyEnhancedCrashStateEnumeratorAsync(CancellationToken cancellationToken)
    {
        var multiChunkPayload = CreateDeterministicPayload(2 * UploadStore.ChunkUnit + 12 * 1024, seed: 71);

        var cancelReport1 = await CrashStateEnumerator.VerifyCancelAndResumeWorkloadAsync(
            multiChunkPayload, commitIntervalChunks: 1, cancellationToken);
        Assert(cancelReport1.ViolationCount == 0,
            $"Expected 0 violations in VerifyCancelAndResumeWorkloadAsync (interval=1), got {cancelReport1.ViolationCount}: {string.Join("; ", cancelReport1.Violations)}");
        Assert(cancelReport1.TotalStatesChecked >= 20,
            $"Expected ample crash states checked (>= 20), got {cancelReport1.TotalStatesChecked}.");

        var cancelReport2 = await CrashStateEnumerator.VerifyCancelAndResumeWorkloadAsync(
            multiChunkPayload, commitIntervalChunks: 2, cancellationToken);
        Assert(cancelReport2.ViolationCount == 0,
            $"Expected 0 violations in VerifyCancelAndResumeWorkloadAsync (interval=2), got {cancelReport2.ViolationCount}: {string.Join("; ", cancelReport2.Violations)}");
        Assert(cancelReport2.TotalStatesChecked >= 20,
            $"Expected ample crash states checked for interval=2 (>= 20), got {cancelReport2.TotalStatesChecked}.");

        var normalReport1 = await CrashStateEnumerator.VerifyWorkloadAsync(
            multiChunkPayload, UploadStorageMutation.None, commitIntervalChunks: 1, cancellationToken);
        Assert(normalReport1.ViolationCount == 0,
            $"Expected 0 violations for UploadStorageMutation.None (interval=1), got {normalReport1.ViolationCount}: {string.Join("; ", normalReport1.Violations)}");

        var normalReport2 = await CrashStateEnumerator.VerifyWorkloadAsync(
            multiChunkPayload, UploadStorageMutation.None, commitIntervalChunks: 2, cancellationToken);
        Assert(normalReport2.ViolationCount == 0,
            $"Expected 0 violations for UploadStorageMutation.None (interval=2), got {normalReport2.ViolationCount}: {string.Join("; ", normalReport2.Violations)}");

        foreach (var mutation in new[]
                 {
                     UploadStorageMutation.OmitDataFlushBeforeMeta,
                     UploadStorageMutation.PersistMetaBeforeDataWrite,
                     UploadStorageMutation.InPlaceNonAtomicMetaWrite
                 })
        {
            var mutatedReport = await CrashStateEnumerator.VerifyWorkloadAsync(
                multiChunkPayload, mutation, commitIntervalChunks: 1, cancellationToken);
            Assert(mutatedReport.ViolationCount > 0,
                $"Expected MutatingStorageFileSystem with {mutation} to produce violations, got 0.");
        }
    }

    private static async Task CompleteSingleChunkUploadAsync(UploadStore store, string fileName, byte[] payload,
        string sha256, string ownerDeviceId, CancellationToken cancellationToken)
    {
        var created = await store.CreateAsync(NewRequestId(), fileName, payload.Length, sha256,
            cancellationToken, ownerDeviceId: ownerDeviceId);
        using var body = new MemoryStream(payload, writable: false);
        await store.PutChunkAsync(created.Status.UploadId, 0, payload.Length, body,
            cancellationToken, ownerDeviceId: ownerDeviceId);
        var completed = await store.CompleteAsync(created.Status.UploadId, cancellationToken,
            ownerDeviceId: ownerDeviceId);
        Assert(completed.State == "completed", $"Expected peer upload '{fileName}' to complete concurrently.");
    }

    private static async Task<UploadException> AssertThrowsUploadExceptionAsync(Func<Task> action,
        int expectedStatusCode, string expectedCode)
    {
        try
        {
            await action();
        }
        catch (UploadException error)
        {
            Assert(error.StatusCode == expectedStatusCode &&
                   string.Equals(error.Code, expectedCode, StringComparison.Ordinal),
                $"Expected UploadException({expectedStatusCode}, '{expectedCode}'), got UploadException({error.StatusCode}, '{error.Code}').");
            return error;
        }

        throw new InvalidOperationException(
            $"Expected UploadException({expectedStatusCode}, '{expectedCode}'), but call succeeded.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> payload) =>
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

    private static string NewRequestId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string CreateTempDirectory(string scenario)
    {
        var path = Path.Combine(Path.GetTempPath(), $"hc-p45b-{scenario}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _utcTicks;

        public FakeTimeProvider(DateTimeOffset initialUtc) => _utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private sealed class CountingReadFileSystem : IStorageFileSystem
    {
        private readonly IStorageFileSystem _inner;
        private readonly string _inboxPrefix;
        private int _inboxReadCount;

        public CountingReadFileSystem(IStorageFileSystem inner, string inboxRoot)
        {
            _inner = inner;
            var fullInbox = Path.GetFullPath(inboxRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _inboxPrefix = fullInbox + Path.DirectorySeparatorChar;
        }

        public int InboxReadCount => Volatile.Read(ref _inboxReadCount);

        public void ResetInboxReadCount() => Interlocked.Exchange(ref _inboxReadCount, 0);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public IEnumerable<string> EnumerateDirectories(string path) => _inner.EnumerateDirectories(path);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public bool FileExists(string path) => _inner.FileExists(path);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public byte[] ReadAllBytes(string path)
        {
            TrackIfInboxPath(path);
            return _inner.ReadAllBytes(path);
        }

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void WriteThroughFile(string path, ReadOnlySpan<byte> bytes) => _inner.WriteThroughFile(path, bytes);

        public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes) =>
            _inner.WriteInPlaceNonAtomic(path, bytes);

        public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite) =>
            _inner.MoveFileWriteThrough(sourcePath, destinationPath, overwrite);

        public long GetAvailableFreeSpace(string rootPath) => _inner.GetAvailableFreeSpace(rootPath);

        public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0) =>
            _inner.OpenOrCreateDataStream(path, preallocationSize);

        public Stream OpenReadStream(string path)
        {
            TrackIfInboxPath(path);
            return _inner.OpenReadStream(path);
        }

        public void TryWriteMarkOfTheWeb(string destinationPath) => _inner.TryWriteMarkOfTheWeb(destinationPath);

        private void TrackIfInboxPath(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(_inboxPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _inboxReadCount);
            }
        }
    }

    private sealed class GatedDataReadFileSystem : IStorageFileSystem
    {
        private readonly IStorageFileSystem _inner;
        private readonly string _gatedFilePath;
        private int _gateUsed;

        public GatedDataReadFileSystem(IStorageFileSystem inner, string gatedFilePath)
        {
            _inner = inner;
            _gatedFilePath = Path.GetFullPath(gatedFilePath);
        }

        public TaskCompletionSource EnteredReadGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseReadGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public IEnumerable<string> EnumerateDirectories(string path) => _inner.EnumerateDirectories(path);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public bool FileExists(string path) => _inner.FileExists(path);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public void DeleteFile(string path) => _inner.DeleteFile(path);

        public void WriteThroughFile(string path, ReadOnlySpan<byte> bytes) => _inner.WriteThroughFile(path, bytes);

        public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes) =>
            _inner.WriteInPlaceNonAtomic(path, bytes);

        public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite) =>
            _inner.MoveFileWriteThrough(sourcePath, destinationPath, overwrite);

        public long GetAvailableFreeSpace(string rootPath) => _inner.GetAvailableFreeSpace(rootPath);

        public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0) =>
            _inner.OpenOrCreateDataStream(path, preallocationSize);

        public Stream OpenReadStream(string path)
        {
            var innerStream = _inner.OpenReadStream(path);
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, _gatedFilePath, StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _gateUsed, 1) == 0)
            {
                return new GatedReadStream(innerStream, EnteredReadGate, ReleaseReadGate);
            }

            return innerStream;
        }

        public void TryWriteMarkOfTheWeb(string destinationPath) => _inner.TryWriteMarkOfTheWeb(destinationPath);

        private sealed class GatedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly TaskCompletionSource _enteredGate;
            private readonly TaskCompletionSource _releaseGate;
            private int _pausedOnce;

            public GatedReadStream(Stream inner, TaskCompletionSource enteredGate, TaskCompletionSource releaseGate)
            {
                _inner = inner;
                _enteredGate = enteredGate;
                _releaseGate = releaseGate;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public override void Flush() => _inner.Flush();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Interlocked.Exchange(ref _pausedOnce, 1) == 0)
                {
                    _enteredGate.TrySetResult();
                    _releaseGate.Task.GetAwaiter().GetResult();
                }

                return _inner.Read(buffer, offset, count);
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken) =>
                await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _pausedOnce, 1) == 0)
                {
                    _enteredGate.TrySetResult();
                    await _releaseGate.Task.WaitAsync(cancellationToken);
                }

                return await _inner.ReadAsync(buffer, cancellationToken);
            }

            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                await _inner.DisposeAsync();
                await base.DisposeAsync();
            }
        }
    }
}
