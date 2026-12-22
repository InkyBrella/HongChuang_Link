using System.Security.Cryptography;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// P2 存储文件系统抽象、ALICE 崩溃状态枚举器、单遍分块 <c>X-Chunk-Sha256</c> 完整性校验、
/// 按设备目录隔离清理以及反向分享自适应分块大小测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P2StorageAndCrashTests
{
    /// <summary>
    /// 运行 P2 存储崩溃恢复枚举、故障变异检测、分块校验与设备级隔离全量断言。
    /// </summary>
    [Fact]
    public async Task StorageCrashEnumeratorChunkIntegrityAndDeviceIsolationAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行 P2 存储与崩溃状态枚举内部测试流程。
    /// </summary>
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var payload = new byte[2 * UploadStore.ChunkUnit + 12345];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31 + 17) | 1);
        }

        var intervalOne = await CrashStateEnumerator.VerifyWorkloadAsync(payload, UploadStorageMutation.None, 1, cancellationToken);
        var intervalTwo = await CrashStateEnumerator.VerifyWorkloadAsync(payload, UploadStorageMutation.None, 2, cancellationToken);

        Assert(intervalOne.TotalStatesChecked >= 10, $"None/1 checked only {intervalOne.TotalStatesChecked} states.");
        Assert(intervalOne.ViolationCount == 0, $"None/1 reported {intervalOne.ViolationCount} violations.");
        Assert(intervalTwo.TotalStatesChecked >= 10, $"None/2 checked only {intervalTwo.TotalStatesChecked} states.");
        Assert(intervalTwo.ViolationCount == 0, $"None/2 reported {intervalTwo.ViolationCount} violations.");

        await AssertMutationCaughtAsync(payload, UploadStorageMutation.OmitDataFlushBeforeMeta, cancellationToken);
        await AssertMutationCaughtAsync(payload, UploadStorageMutation.PersistMetaBeforeDataWrite, cancellationToken);
        await AssertMutationCaughtAsync(payload, UploadStorageMutation.InPlaceNonAtomicMetaWrite, cancellationToken);

        await VerifyChunkIntegrityAsync(cancellationToken);
        await VerifyPerDeviceIsolationAsync(cancellationToken);
        VerifyAdaptiveChunkSize();

        Console.WriteLine("PASS: Storage filesystem abstraction, ALICE crash-state enumerator (0 violations + 3 mutations caught), single-pass X-Chunk-Sha256, per-device isolation, and adaptive share chunks.");
    }

    /// <summary>
    /// 断言指定的故意存储顺序违规变异能够被崩溃状态枚举器确定性捕获。
    /// </summary>
    private static async Task AssertMutationCaughtAsync(byte[] payload, UploadStorageMutation mutation, CancellationToken cancellationToken)
    {
        var report = await CrashStateEnumerator.VerifyWorkloadAsync(payload, mutation, 1, cancellationToken);
        Assert(report.ViolationCount > 0, $"Mutation {mutation} produced no violations.");
    }

    /// <summary>
    /// 验证单块上传时的 <c>X-Chunk-Sha256</c> 格式与摘要一致性校验，确保失败时不推进已提交偏移量。
    /// </summary>
    private static async Task VerifyChunkIntegrityAsync(CancellationToken cancellationToken)
    {
        var tempDir = CreateTempDir();
        try
        {
            var store = new UploadStore(tempDir);
            var owner = NewIdentifier();
            var fileBytes = new byte[4096];
            for (var i = 0; i < fileBytes.Length; i++)
            {
                fileBytes[i] = (byte)((i * 7 + 3) | 1);
            }

            var uploadId = (await store.CreateAsync(NewIdentifier(), "file.bin", fileBytes.Length, Sha256Hex(fileBytes), cancellationToken, owner)).Status.UploadId;

            await ExpectUploadExceptionAsync(
                () => store.PutChunkAsync(uploadId, 0, fileBytes.Length, new MemoryStream(fileBytes), cancellationToken, "not-a-valid-sha256", owner),
                400,
                "invalid_chunk_sha256");

            await ExpectUploadExceptionAsync(
                () => store.PutChunkAsync(uploadId, 0, fileBytes.Length, new MemoryStream(fileBytes), cancellationToken, new string('a', 64), owner),
                422,
                "chunk_integrity_check_failed");

            var afterFailure = await store.GetAsync(uploadId, cancellationToken, owner);
            Assert(afterFailure!.CommittedOffset == 0, $"CommittedOffset advanced to {afterFailure.CommittedOffset} after a failed integrity check.");

            await store.PutChunkAsync(uploadId, 0, fileBytes.Length, new MemoryStream(fileBytes), cancellationToken, Sha256Hex(fileBytes), owner);
            await store.CompleteAsync(uploadId, cancellationToken, owner);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    /// <summary>
    /// 验证不同设备间的上传会话隔离、设备撤销时的上传清理以及 7 天过期回收机制。
    /// </summary>
    private static async Task VerifyPerDeviceIsolationAsync(CancellationToken cancellationToken)
    {
        var tempDir = CreateTempDir();
        try
        {
            var clock = new AdvanceableClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var ownerA = NewIdentifier();
            var ownerB = NewIdentifier();
            var fileBytes = new byte[1024];
            for (var i = 0; i < fileBytes.Length; i++)
            {
                fileBytes[i] = (byte)((i * 13 + 5) | 1);
            }

            var digest = Sha256Hex(fileBytes);
            var store = new UploadStore(tempDir, clock: clock);

            var createA = store.CreateAsync(NewIdentifier(), "a.bin", fileBytes.Length, digest, cancellationToken, ownerA);
            var createB = store.CreateAsync(NewIdentifier(), "b.bin", fileBytes.Length, digest, cancellationToken, ownerB);
            var uploadIds = await Task.WhenAll(createA, createB);
            var uploadA = uploadIds[0].Status.UploadId;
            var uploadB = uploadIds[1].Status.UploadId;

            var receivingA = await store.GetAsync(uploadA, cancellationToken, ownerA);
            var receivingB = await store.GetAsync(uploadB, cancellationToken, ownerB);
            Assert(receivingA!.CommittedOffset == 0, "Owner A upload should be Receiving at offset 0.");
            Assert(receivingB!.CommittedOffset == 0, "Owner B upload should be Receiving at offset 0.");

            var restarted = new UploadStore(tempDir, clock: clock);
            await restarted.GetAsync(uploadA, cancellationToken, ownerA);
            await restarted.GetAsync(uploadB, cancellationToken, ownerB);

            await ExpectUploadExceptionAsync(
                () => restarted.GetAsync(uploadA, cancellationToken, ownerB),
                404,
                "upload_not_found");

            restarted.PurgeDeviceUploads(ownerA);

            await ExpectUploadExceptionAsync(
                () => restarted.GetAsync(uploadA, cancellationToken, ownerA),
                404,
                "upload_not_found");

            await restarted.GetAsync(uploadB, cancellationToken, ownerB);

            clock.Advance(TimeSpan.FromDays(8));
            var afterExpiry = new UploadStore(tempDir, clock: clock);
            await ExpectUploadExceptionAsync(
                () => afterExpiry.GetAsync(uploadB, cancellationToken, ownerB),
                404,
                "upload_not_found");
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    /// <summary>
    /// 验证反向文件分享按文件体积自动选择 1 MiB / 2 MiB / 4 MiB 分块大小的阈值策略。
    /// </summary>
    private static void VerifyAdaptiveChunkSize()
    {
        Assert(ShareStore.ChooseChunkSize(10L * 1024 * 1024) == 1048576, "10 MiB should choose 1 MiB chunks.");
        Assert(ShareStore.ChooseChunkSize(512L * 1024 * 1024) == 2097152, "512 MiB should choose 2 MiB chunks.");
        Assert(ShareStore.ChooseChunkSize(3L * 1024 * 1024 * 1024) == 4194304, "3 GiB should choose 4 MiB chunks.");
    }

    private static async Task ExpectUploadExceptionAsync(Func<Task> action, int statusCode, string code)
    {
        try
        {
            await action();
        }
        catch (UploadException ex)
        {
            Assert(ex.StatusCode == statusCode, $"Expected status {statusCode} but got {ex.StatusCode}.");
            Assert(ex.Code == code, $"Expected code '{code}' but got '{ex.Code}'.");
            return;
        }

        throw new InvalidOperationException($"Expected UploadException {statusCode}/{code} but none was thrown.");
    }

    private static string NewIdentifier()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string Sha256Hex(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hc-p2-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// 用于测试过期回收策略的可推进虚拟时钟。
    /// </summary>
    private sealed class AdvanceableClock : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public AdvanceableClock(DateTimeOffset start)
        {
            _utcNow = start;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }
    }
}
