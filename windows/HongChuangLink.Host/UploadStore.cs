using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// 上传会话对外返回的一致性状态视图；仅当状态收敛为 completed 时暴露收件箱最终文件名 FileName。
/// </summary>
public sealed record UploadStatus(string UploadId, string State, long CommittedOffset, int ChunkSize, string? FileName);

/// <summary>
/// 文件上传完成并移入收件箱后的通知载荷。
/// </summary>
public sealed record UploadCompletedNotification(
    string UploadId,
    string FileName,
    string FinalName,
    long Size,
    string Sha256,
    string? OwnerDeviceId);

/// <summary>
/// 文件分块上传过程中的实时进度通知载荷（始终在存储锁外分发）。
/// </summary>
public sealed record UploadProgressNotification(
    string UploadId,
    string FileName,
    long CommittedBytes,
    long TotalBytes,
    string State,
    string? OwnerDeviceId);

/// <summary>
/// 手机端主动取消未完成上传会话后的通知载荷（始终在存储锁外单次分发）。
/// </summary>
public sealed record UploadCancelledNotification(
    string UploadId,
    string FileName,
    long CommittedBytes,
    long TotalBytes,
    string? OwnerDeviceId);

/// <summary>
/// 上传生命周期中的协议与存储异常。
/// </summary>
public sealed class UploadException : Exception
{
    public UploadException(int statusCode, string code, string? message = null, string? activeUploadId = null)
        : base(message ?? code)
    {
        StatusCode = statusCode;
        Code = code;
        ActiveUploadId = activeUploadId;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? ActiveUploadId { get; }
}

/// <summary>
/// 支持幂等创建、断点续传、周期刷盘批处理与断电崩溃恢复的分块文件上传存储引擎。
/// 核心持久化与并发不变式：
/// 1. 顺序持久化屏障：meta.json 中持久化的 CommittedOffset 绝不超过 data.part 已通过 FlushToDiskAsync 刷入稳定介质的有效前缀；
/// 2. 原子状态跃迁：meta.json 始终通过写透同目录 .tmp 文件再经 MoveFileWriteThrough 同卷原子替换更新，杜绝断电半截元数据；
/// 3. 锁外重 I/O 与 IsBusy 互斥：全局异步锁 _gate 仅在内存状态校验与快速提交时短暂持有；网络流读取、续传前缀哈希重建与全量文件校验
/// 均在锁外执行，并通过单记录 IsBusy 标志阻止针对同一会话的并发修改，防止慢速连接或大文件哈希阻塞全局其他设备。
/// </summary>
public sealed class UploadStore : IDisposable
{
    public const int ChunkUnit = 1024 * 1024;
    public const long MaximumSize = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// 同设备活动上传任务的最大空闲静默时长，超时后允许新上传自动接管。
    /// </summary>
    public static readonly TimeSpan ActiveIdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 上传记录元数据的最大保留周期。
    /// </summary>
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(7);

    private const string Receiving = "receiving";
    private const string Completed = "completed";
    private const string Cancelled = "cancelled";
    private const string Failed = "failed";
    private const string MetaFile = "meta.json";
    private const string DataFile = "data.part";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly string _root;
    private readonly string _uploads;
    private readonly string _inbox;
    private readonly int _commitIntervalChunks;
    private readonly Action<string>? _faultHook;
    private readonly Func<long, IOException?>? _writeFaultInjector;
    private readonly IStorageFileSystem _fileSystem;
    private readonly TimeProvider _clock;
    // _gate 保护 _byId、_byRequestId 字典以及各 UploadRecord 的状态字段与 ActiveStream 生命周期；
    // 任何需要在锁外对某条 UploadRecord 执行耗时磁盘读取的操作，必须在释放 _gate 前将其 IsBusy 置为 true，并在重新获取 _gate 后复位。
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, UploadRecord> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byRequestId = new(StringComparer.Ordinal);
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <summary>
    /// 当上传首次完成完整性校验并移入收件箱后，在释放内部锁之后触发。
    /// </summary>
    public event Action<UploadCompletedNotification>? UploadCompleted;

    /// <summary>
    /// 当上传任务创建、分块偏移推进、完成、失败或取消时，在释放内部锁之后触发。
    /// </summary>
    public event Action<UploadProgressNotification>? UploadProgressChanged;

    /// <summary>
    /// 当客户端显式取消未完成的上传任务并完成元数据与临时文件清理后，在释放内部锁之后触发一次。
    /// </summary>
    public event Action<UploadCancelledNotification>? UploadCancelled;

    /// <summary>
    /// 初始化上传存储目录并立即扫描磁盘现有元数据执行崩溃一致性自检与状态恢复。
    /// </summary>
    public UploadStore(string root, string? inbox = null, int commitIntervalChunks = 1,
        Action<string>? faultHook = null, Func<long, IOException?>? writeFaultInjector = null,
        IStorageFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("A storage root is required.", nameof(root));
        }

        _root = Path.GetFullPath(root);
        _uploads = Path.Combine(_root, "uploads");
        _inbox = inbox is null ? Path.Combine(_root, "inbox") : Path.GetFullPath(inbox);
        _commitIntervalChunks = Math.Clamp(commitIntervalChunks, 1, 64);
        _faultHook = faultHook;
        _writeFaultInjector = writeFaultInjector;
        _fileSystem = fileSystem ?? PhysicalStorageFileSystem.Instance;
        _clock = clock ?? TimeProvider.System;
        _fileSystem.CreateDirectory(_uploads);
        _fileSystem.CreateDirectory(_inbox);
        Recover();
    }

    /// <summary>
    /// 幂等创建或复用上传会话：校验请求标识符、文件名白名单（拦截路径穿越与 Windows DOS 保留设备名）及卷剩余空间；
    /// 实施单设备单活动会话约束（静默超时且非 IsBusy 的陈旧会话将被自动取消回收），预创建空 data.part 刷盘后再原子持久化初始 meta.json。
    /// </summary>
    public async Task<(UploadStatus Status, bool Created)> CreateAsync(string? requestId, string? fileName,
        long? size, string? sha256, CancellationToken cancellationToken, string? ownerDeviceId = null)
    {
        if (!IsIdentifier(requestId))
        {
            throw new UploadException(400, "invalid_request_id");
        }

        if (!IsSafeFileName(fileName))
        {
            throw new UploadException(400, "invalid_filename");
        }

        if (size is null || size < 0 || size > MaximumSize)
        {
            throw new UploadException(400, "invalid_size");
        }

        if (!IsSha256(sha256))
        {
            throw new UploadException(400, "invalid_sha256");
        }

        var owner = NormalizeOwner(ownerDeviceId);
        List<UploadProgressNotification>? progressNotices = null;
        (UploadStatus Status, bool Created) createResult;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_byRequestId.TryGetValue(requestId!, out var existingId) &&
                _byId.TryGetValue(existingId, out var existing))
            {
                if (existing.FileName != fileName || existing.Size != size.Value || existing.Sha256 != sha256 ||
                    (NormalizeOwner(existing.OwnerDeviceId) is { } existingOwner &&
                     owner is not null && !string.Equals(existingOwner, owner, StringComparison.Ordinal)))
                {
                    throw new UploadException(409, "upload_request_conflict");
                }

                return (ToStatus(existing), false);
            }

            var activeRecords = _byId.Values
                .Where(record => record.State == Receiving &&
                                 (owner is null || string.IsNullOrEmpty(record.OwnerDeviceId) ||
                                  string.Equals(record.OwnerDeviceId, owner, StringComparison.Ordinal)))
                .ToList();
            if (activeRecords.Count > 0)
            {
                var now = _clock.GetUtcNow();
                var blocking = activeRecords.FirstOrDefault(active =>
                    active.IsBusy || active.PrimingHashTask is { IsCompleted: false } ||
                    active.UpdatedAtUtc == default || now - active.UpdatedAtUtc <= ActiveIdleTimeout);
                if (blocking is not null)
                {
                    throw new UploadException(409, "upload_in_progress", activeUploadId: blocking.UploadId);
                }

                foreach (var stale in activeRecords)
                {
                    var previousUpdatedAt = stale.UpdatedAtUtc;
                    stale.State = Cancelled;
                    stale.UpdatedAtUtc = now;
                    try
                    {
                        Persist(stale);
                    }
                    catch
                    {
                        stale.State = Receiving;
                        stale.UpdatedAtUtc = previousUpdatedAt;
                        throw;
                    }

                    CloseRuntimeResources(stale);
                    TryDelete(Path.Combine(UploadDirectory(stale.UploadId), DataFile));
                    if (ToProgressNotification(stale) is { } staleNotice)
                    {
                        (progressNotices ??= []).Add(staleNotice);
                    }
                }
            }

            EnsureStorage(size.Value);
            var uploadId = NewIdentifier();
            var record = new UploadRecord
            {
                UploadId = uploadId,
                RequestId = requestId!,
                FileName = fileName!,
                Size = size.Value,
                Sha256 = sha256!,
                ChunkSize = ChooseChunkSize(size.Value),
                State = Receiving,
                CommittedOffset = 0,
                OwnerDeviceId = owner,
                UpdatedAtUtc = _clock.GetUtcNow()
            };
            var directory = UploadDirectory(uploadId);
            _fileSystem.CreateDirectory(directory);
            // 创建空 data.part 占位并立即刷盘；真实 PreallocationSize 推迟至 PutChunkAsync 保持句柄长开时施加，避免 0 字节关句柄导致 NTFS 立即回收预分配簇。
            using (var data = _fileSystem.OpenOrCreateDataStream(Path.Combine(directory, DataFile), 0))
            {
                await data.FlushToDiskAsync(cancellationToken);
            }

            record.RunningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Persist(record);
            _byId[uploadId] = record;
            _byRequestId[record.RequestId] = uploadId;
            if (ToProgressNotification(record) is { } createdNotice)
            {
                (progressNotices ??= []).Add(createdNotice);
            }

            createResult = (ToStatus(record), true);
        }
        finally
        {
            ReleaseGateQuietly();
        }

        NotifyUploadProgressBatch(progressNotices);
        return createResult;
    }

    /// <summary>
    /// 查询上传会话最新状态与已提交偏移量，供客户端在网络闪断或服务端重启后定位续传起点；
    /// 若会话归属于其他已配对设备，统一返回 404 以防止跨设备枚举探测。
    /// </summary>
    public async Task<UploadStatus> GetAsync(string? uploadId, CancellationToken cancellationToken,
        string? ownerDeviceId = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ToStatus(Find(uploadId, ownerDeviceId));
        }
        finally
        {
            ReleaseGateQuietly();
        }
    }

    /// <summary>
    /// 顺序写入指定偏移量的文件分块：
    /// 先在锁内完成偏移与状态预检，随后释放全局锁读取网络请求体并校验可选的 X-Chunk-Sha256 单块摘要；
    /// 重获锁后按需在锁外（受 IsBusy 保护）重建断点续传增量哈希上下文，最后写入数据流并按 _commitIntervalChunks 批处理间隔执行“先刷数据、后原子替换元数据”的持久化屏障。
    /// </summary>
    public async Task<UploadStatus> PutChunkAsync(string? uploadId, long offset, long? contentLength,
        Stream body, CancellationToken cancellationToken, string? expectedChunkSha256 = null,
        string? ownerDeviceId = null)
    {
        long expected;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var record = Find(uploadId, ownerDeviceId);
            if (record.IsBusy)
            {
                throw new UploadException(409, "upload_busy", activeUploadId: record.UploadId);
            }

            if (record.State != Receiving)
            {
                throw new UploadException(409, "upload_state_conflict");
            }

            expected = Math.Min((long)record.ChunkSize, record.Size - record.CommittedOffset);
            if (offset < 0 || offset > record.Size || offset != record.CommittedOffset)
            {
                throw new UploadException(409, "offset_conflict");
            }

            if (contentLength != expected)
            {
                throw new UploadException(409, "offset_conflict");
            }

            if (expected > int.MaxValue)
            {
                throw new UploadException(409, "offset_conflict");
            }
        }
        finally
        {
            ReleaseGateQuietly();
        }

        // 锁外接收网络分块负载并校验单块 SHA-256：多试读 1 字节以拦截实际字节流长于声明长度的越界负载，避免慢速网络长时间占用全局锁 _gate。
        var expectedLen = (int)expected;
        var rented = ArrayPool<byte>.Shared.Rent(expectedLen);
        try
        {
            var total = 0;
            while (total < expectedLen)
            {
                var read = await body.ReadAsync(rented.AsMemory(total, expectedLen - total), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            var extraRead = 1;
            if (total == expectedLen)
            {
                var extra = new byte[1];
                extraRead = await body.ReadAsync(extra.AsMemory(0, 1), cancellationToken);
            }

            if (total != expectedLen || extraRead != 0)
            {
                throw new UploadException(409, "offset_conflict");
            }

            if (!string.IsNullOrEmpty(expectedChunkSha256))
            {
                var declared = expectedChunkSha256.Trim().ToLowerInvariant();
                if (!IsSha256(declared))
                {
                    throw new UploadException(400, "invalid_chunk_sha256");
                }

                var actual = Convert.ToHexString(SHA256.HashData(rented.AsSpan(0, expectedLen)))
                    .ToLowerInvariant();
                if (!string.Equals(actual, declared, StringComparison.Ordinal))
                {
                    throw new UploadException(422, "chunk_integrity_check_failed");
                }
            }

            var gateHeld = false;
            await _gate.WaitAsync(cancellationToken);
            gateHeld = true;
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var record = Find(uploadId, ownerDeviceId);
                if (record.IsBusy)
                {
                    throw new UploadException(409, "upload_busy", activeUploadId: record.UploadId);
                }

                if (record.State != Receiving)
                {
                    throw new UploadException(409, "upload_state_conflict");
                }

                if (record.CommittedOffset != offset)
                {
                    throw new UploadException(409, "offset_conflict");
                }

                var dataPath = Path.Combine(UploadDirectory(record.UploadId), DataFile);
                if (record.RunningHash is null)
                {
                    if (offset == 0)
                    {
                        record.RunningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    }
                    else
                    {
                        // 服务端重启恢复后的首次续传：内存中尚无 RunningHash，需在锁外流式读取已落盘的 [0, offset) 前缀预热增量哈希。
                        // 预热任务与单次 HTTP 请求取消令牌解耦并挂载在 record.PrimingHashTask 上：
                        // 1) 当前调用方等待期间置 IsBusy = true，确保同一上传绝不并发重入（并发第二路立返 409 upload_busy）；
                        // 2) 若慢盘读大文件超过客户端单块 15 秒超时，本调用方退出前复位 IsBusy = false 但保留后台 PrimingHashTask，
                        //    后续客户端重试即可直接接续已完成或进行中的同一后台预热任务，不再从 0 字节死循环。
                        Task<IncrementalHash> sharedPrimingTask;
                        if (record.PrimingHashTask is { IsFaulted: false, IsCanceled: false } existingPriming &&
                            record.PrimingHashOffset == offset)
                        {
                            sharedPrimingTask = existingPriming;
                        }
                        else
                        {
                            CancelAndDetachPriming(record);
                            DisposeActiveStreamQuietly(record);
                            var primingCts = new CancellationTokenSource();
                            sharedPrimingTask = ComputeIncrementalHashAsync(dataPath, offset, primingCts.Token);
                            record.PrimingCts = primingCts;
                            record.PrimingHashTask = sharedPrimingTask;
                            record.PrimingHashOffset = offset;
                        }

                        record.IsBusy = true;
                        ReleaseGateQuietly();
                        gateHeld = false;

                        try
                        {
                            _ = await sharedPrimingTask.WaitAsync(cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            // Single HTTP request timed out or disconnected: release IsBusy so retry can attach,
                            // while keeping sharedPrimingTask running in background.
                            await ResetBusyAfterFailureAsync(record);
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            // PrimingCts was cancelled externally (CancelAsync / CompleteAsync / Purge / Dispose).
                            await ResetBusyAfterFailureAsync(record);
                            if (_disposed)
                            {
                                throw new ObjectDisposedException(nameof(UploadStore));
                            }

                            throw new UploadException(409, "upload_state_conflict");
                        }
                        catch (Exception error)
                        {
                            await ResetBusyAfterFailureAsync(record);
                            if (error is IOException ioError)
                            {
                                throw MapIoException(ioError);
                            }

                            if (error is UnauthorizedAccessException)
                            {
                                throw new UploadException(500, "storage_write_failed");
                            }

                            throw;
                        }

                        try
                        {
                            await _gate.WaitAsync(cancellationToken);
                            gateHeld = true;
                        }
                        catch
                        {
                            await ResetBusyAfterFailureAsync(record);
                            throw;
                        }

                        record.IsBusy = false;
                        if (_disposed)
                        {
                            throw new ObjectDisposedException(nameof(UploadStore));
                        }

                        if (!_byId.TryGetValue(record.UploadId, out var current) ||
                            !ReferenceEquals(current, record) ||
                            record.State != Receiving ||
                            record.CommittedOffset != offset)
                        {
                            throw new UploadException(409, "upload_state_conflict");
                        }

                        if (record.RunningHash is null)
                        {
                            if (!ReferenceEquals(record.PrimingHashTask, sharedPrimingTask) ||
                                !sharedPrimingTask.IsCompletedSuccessfully)
                            {
                                throw new UploadException(409, "upload_state_conflict");
                            }

                            record.RunningHash = sharedPrimingTask.Result;
                            record.PrimingHashTask = null;
                            record.PrimingHashOffset = 0;
                            record.PrimingCts?.Dispose();
                            record.PrimingCts = null;
                        }
                    }
                }

                var nextOffset = offset + expectedLen;
                var previousUnflushed = record.UnflushedChunks;
                try
                {
                    record.ActiveStream ??= _fileSystem.OpenOrCreateDataStream(dataPath, record.Size);

                    if (_writeFaultInjector?.Invoke(offset) is { } injectedIo)
                    {
                        throw injectedIo;
                    }

                    record.ActiveStream.Seek(offset);
                    await record.ActiveStream.WriteAsync(rented.AsMemory(0, expectedLen), cancellationToken);
                }
                catch (Exception persistError)
                {
                    record.CommittedOffset = offset;
                    record.UnflushedChunks = previousUnflushed;
                    CloseRuntimeResources(record);
                    if (persistError is IOException ioError)
                    {
                        throw MapIoException(ioError);
                    }

                    if (persistError is UnauthorizedAccessException)
                    {
                        throw new UploadException(500, "storage_write_failed");
                    }

                    throw;
                }

                record.RunningHash!.AppendData(rented, 0, expectedLen);
                record.CommittedOffset = nextOffset;
                record.UnflushedChunks = previousUnflushed + 1;
                record.UpdatedAtUtc = _clock.GetUtcNow();

                // 持久化顺序不变式核心屏障：仅当到达文件末尾或攒满 _commitIntervalChunks 个分块时触发磁盘刷盘；
                // 必须严格先调用 ActiveStream.FlushToDiskAsync 确保数据落盘，再调用 Persist 原子推进 meta.json 中的 CommittedOffset。
                var shouldFlush = nextOffset == record.Size || record.UnflushedChunks >= _commitIntervalChunks;
                if (shouldFlush)
                {
                    try
                    {
                        await record.ActiveStream.FlushToDiskAsync(cancellationToken);
                        _faultHook?.Invoke("after_data_flush_before_meta");
                        Persist(record);
                        record.DurableOffset = nextOffset;
                        record.UnflushedChunks = 0;
                    }
                    catch (Exception persistError)
                    {
                        record.CommittedOffset = offset;
                        record.UnflushedChunks = previousUnflushed;
                        CloseRuntimeResources(record);
                        if (persistError is IOException ioError)
                        {
                            throw MapIoException(ioError);
                        }

                        if (persistError is UnauthorizedAccessException)
                        {
                            throw new UploadException(500, "storage_write_failed");
                        }

                        throw;
                    }
                }

                var chunkProgressNotice = ToProgressNotification(record);
                var chunkResult = ToStatus(record);
                gateHeld = false;
                ReleaseGateQuietly();
                NotifyUploadProgress(chunkProgressNotice);
                return chunkResult;
            }
            finally
            {
                if (gateHeld)
                {
                    ReleaseGateQuietly();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 完成分块上传并将文件交付至收件箱：
    /// 1. 刷盘所有残余未持久化分块并验证整文件 SHA-256（若无内存增量哈希则在 IsBusy 保护下锁外流式重算）；
    /// 2. 先将消解重名后的目标文件名 FinalName 持久化至 meta.json，再通过 MoveFileWriteThrough 同卷写透移入收件箱并附加 NTFS Zone.Identifier 标记；
    /// 3. 若上次执行在文件移入收件箱后、completed 状态落盘前发生崩溃，重入时通过锁外核对收件箱目标文件哈希实现无损前滚幂等恢复。
    /// </summary>
    public async Task<UploadStatus> CompleteAsync(string? uploadId, CancellationToken cancellationToken,
        string? ownerDeviceId = null)
    {
        UploadCompletedNotification? completedNotification = null;
        UploadProgressNotification? progressNotification = null;
        UploadStatus resultStatus;
        var gateHeld = false;

        await _gate.WaitAsync(cancellationToken);
        gateHeld = true;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var record = Find(uploadId, ownerDeviceId);
            if (record.IsBusy)
            {
                throw new UploadException(409, "upload_busy", activeUploadId: record.UploadId);
            }

            if (record.State == Completed)
            {
                return ToStatus(record);
            }

            if (record.State == Cancelled)
            {
                throw new UploadException(409, "upload_state_conflict");
            }

            if (record.State == Failed)
            {
                return ToStatus(record);
            }

            if (record.CommittedOffset != record.Size)
            {
                throw new UploadException(409, "upload_incomplete");
            }

            if (record.ActiveStream is not null && record.UnflushedChunks > 0)
            {
                try
                {
                    await record.ActiveStream.FlushToDiskAsync(cancellationToken);
                    Persist(record);
                    record.DurableOffset = record.CommittedOffset;
                    record.UnflushedChunks = 0;
                }
                catch (Exception persistError)
                {
                    CloseRuntimeResources(record);
                    if (persistError is IOException ioError)
                    {
                        throw MapIoException(ioError);
                    }

                    if (persistError is UnauthorizedAccessException)
                    {
                        throw new UploadException(500, "storage_write_failed");
                    }

                    throw;
                }
            }

            if (record.PrimingHashTask is not null)
            {
                var (primingTask, primingCts) = DetachPrimingForAwaitLocked(record);
                record.IsBusy = true;
                ReleaseGateQuietly();
                gateHeld = false;

                await AwaitDetachedPrimingQuietlyAsync(primingTask, primingCts);

                try
                {
                    await _gate.WaitAsync(cancellationToken);
                    gateHeld = true;
                }
                catch
                {
                    await ResetBusyAfterFailureAsync(record);
                    throw;
                }

                record.IsBusy = false;
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_byId.TryGetValue(record.UploadId, out var currentAfterPriming) ||
                    !ReferenceEquals(currentAfterPriming, record) ||
                    record.State != Receiving)
                {
                    if (record.State == Completed)
                    {
                        return ToStatus(record);
                    }

                    throw new UploadException(409, "upload_state_conflict");
                }
            }

            DisposeActiveStreamQuietly(record);

            var dataPath = Path.Combine(UploadDirectory(record.UploadId), DataFile);
            if (!_fileSystem.FileExists(dataPath))
            {
                if (record.FinalName is null || !IsSafeFileName(record.FinalName))
                {
                    record.State = Failed;
                    record.UpdatedAtUtc = _clock.GetUtcNow();
                    Persist(record);
                    CloseRuntimeResources(record);
                    progressNotification = ToProgressNotification(record);
                    throw new UploadException(422, "integrity_check_failed");
                }

                var finalNameToVerify = record.FinalName;
                var expectedSize = record.Size;
                var expectedSha256 = record.Sha256;

                record.IsBusy = true;
                ReleaseGateQuietly();
                gateHeld = false;

                bool destinationMatched;
                try
                {
                    destinationMatched = await DestinationMatchesHashAsync(
                        finalNameToVerify, expectedSize, expectedSha256, cancellationToken);
                }
                catch
                {
                    await ResetBusyAfterFailureAsync(record);
                    throw;
                }

                try
                {
                    await _gate.WaitAsync(cancellationToken);
                    gateHeld = true;
                }
                catch
                {
                    await ResetBusyAfterFailureAsync(record);
                    throw;
                }

                record.IsBusy = false;
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_byId.TryGetValue(record.UploadId, out var currentAfterInboxCheck) ||
                    !ReferenceEquals(currentAfterInboxCheck, record) ||
                    record.State != Receiving)
                {
                    if (record.State == Completed)
                    {
                        return ToStatus(record);
                    }

                    throw new UploadException(409, "upload_state_conflict");
                }

                if (destinationMatched)
                {
                    var prevState = record.State;
                    var prevUpdated = record.UpdatedAtUtc;
                    record.State = Completed;
                    record.UpdatedAtUtc = _clock.GetUtcNow();
                    try
                    {
                        Persist(record);
                    }
                    catch (Exception persistError)
                    {
                        record.State = prevState;
                        record.UpdatedAtUtc = prevUpdated;
                        if (persistError is IOException ioError)
                        {
                            throw MapIoException(ioError);
                        }

                        if (persistError is UnauthorizedAccessException)
                        {
                            throw new UploadException(500, "storage_write_failed");
                        }

                        throw;
                    }

                    CloseRuntimeResources(record);
                    progressNotification = ToProgressNotification(record);
                    completedNotification = new UploadCompletedNotification(
                        record.UploadId,
                        record.FileName,
                        record.FinalName!,
                        record.Size,
                        record.Sha256,
                        record.OwnerDeviceId);
                    resultStatus = ToStatus(record);
                }
                else
                {
                    record.State = Failed;
                    record.UpdatedAtUtc = _clock.GetUtcNow();
                    Persist(record);
                    CloseRuntimeResources(record);
                    progressNotification = ToProgressNotification(record);
                    throw new UploadException(422, "integrity_check_failed");
                }
            }
            else
            {
                string actual;
                if (record.RunningHash is not null)
                {
                    actual = Convert.ToHexString(record.RunningHash.GetHashAndReset()).ToLowerInvariant();
                    record.RunningHash.Dispose();
                    record.RunningHash = null;
                }
                else
                {
                    record.IsBusy = true;
                    ReleaseGateQuietly();
                    gateHeld = false;

                    try
                    {
                        await using var stream = _fileSystem.OpenReadStream(dataPath);
                        actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken))
                            .ToLowerInvariant();
                    }
                    catch (Exception error)
                    {
                        await ResetBusyAfterFailureAsync(record);
                        if (error is IOException ioError)
                        {
                            throw MapIoException(ioError);
                        }

                        if (error is UnauthorizedAccessException)
                        {
                            throw new UploadException(500, "storage_write_failed");
                        }

                        throw;
                    }

                    try
                    {
                        await _gate.WaitAsync(cancellationToken);
                        gateHeld = true;
                    }
                    catch
                    {
                        await ResetBusyAfterFailureAsync(record);
                        throw;
                    }

                    record.IsBusy = false;
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!_byId.TryGetValue(record.UploadId, out var currentAfterHash) ||
                        !ReferenceEquals(currentAfterHash, record) ||
                        record.State != Receiving ||
                        record.CommittedOffset != record.Size)
                    {
                        if (record.State == Completed)
                        {
                            return ToStatus(record);
                        }

                        throw new UploadException(409, "upload_state_conflict");
                    }
                }

                if (!string.Equals(actual, record.Sha256, StringComparison.Ordinal))
                {
                    TryDelete(dataPath);
                    record.State = Failed;
                    record.UpdatedAtUtc = _clock.GetUtcNow();
                    Persist(record);
                    CloseRuntimeResources(record);
                    progressNotification = ToProgressNotification(record);
                    throw new UploadException(422, "integrity_check_failed");
                }

                var moved = false;
                for (var attempt = 0; attempt < 8 && !moved; attempt++)
                {
                    record.FinalName ??= UniqueName(record.FileName);
                    Persist(record);
                    _faultHook?.Invoke("after_final_name_persist_before_move");
                    var destination = Path.Combine(_inbox, record.FinalName);
                    if (_fileSystem.FileExists(destination))
                    {
                        record.FinalName = null;
                        continue;
                    }

                    try
                    {
                        _fileSystem.MoveFileWriteThrough(dataPath, destination, false);
                        moved = true;
                        _fileSystem.TryWriteMarkOfTheWeb(destination);
                        _faultHook?.Invoke("after_inbox_move_before_complete_persist");
                    }
                    catch (IOException) when (_fileSystem.FileExists(destination))
                    {
                        record.FinalName = null;
                    }
                }

                if (!moved)
                {
                    throw new UploadException(500, "storage_write_failed");
                }

                var prevState = record.State;
                var prevUpdated = record.UpdatedAtUtc;
                record.State = Completed;
                record.UpdatedAtUtc = _clock.GetUtcNow();
                try
                {
                    Persist(record);
                }
                catch (Exception persistError)
                {
                    // Roll back in-memory state if persisting completed metadata fails so a client retry
                    // re-verifies the inbox destination, persists completed, and still emits UploadCompleted.
                    record.State = prevState;
                    record.UpdatedAtUtc = prevUpdated;
                    if (persistError is IOException ioError)
                    {
                        throw MapIoException(ioError);
                    }

                    if (persistError is UnauthorizedAccessException)
                    {
                        throw new UploadException(500, "storage_write_failed");
                    }

                    throw;
                }

                CloseRuntimeResources(record);
                progressNotification = ToProgressNotification(record);
                completedNotification = new UploadCompletedNotification(
                    record.UploadId,
                    record.FileName,
                    record.FinalName!,
                    record.Size,
                    record.Sha256,
                    record.OwnerDeviceId);
                resultStatus = ToStatus(record);
            }
        }
        finally
        {
            if (gateHeld)
            {
                ReleaseGateQuietly();
            }

            NotifyUploadProgress(progressNotification);
        }

        if (completedNotification is not null)
        {
            NotifyUploadCompleted(completedNotification);
        }

        return resultStatus;
    }

    /// <summary>
    /// 取消进行中的上传会话：先将 cancelled 状态持久化至 meta.json（若刷盘失败则回滚内存状态），随后释放流句柄并删除临时 data.part。
    /// </summary>
    public async Task<UploadStatus> CancelAsync(string? uploadId, CancellationToken cancellationToken,
        string? ownerDeviceId = null)
    {
        var gateHeld = false;
        await _gate.WaitAsync(cancellationToken);
        gateHeld = true;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var record = Find(uploadId, ownerDeviceId);
            if (record.IsBusy)
            {
                throw new UploadException(409, "upload_busy", activeUploadId: record.UploadId);
            }

            if (record.State == Completed)
            {
                throw new UploadException(409, "upload_completed");
            }

            if (record.State == Cancelled)
            {
                return ToStatus(record);
            }

            if (record.PrimingHashTask is not null)
            {
                var (primingTask, primingCts) = DetachPrimingForAwaitLocked(record);
                record.IsBusy = true;
                ReleaseGateQuietly();
                gateHeld = false;

                await AwaitDetachedPrimingQuietlyAsync(primingTask, primingCts);

                try
                {
                    await _gate.WaitAsync(cancellationToken);
                    gateHeld = true;
                }
                catch
                {
                    await ResetBusyAfterFailureAsync(record);
                    throw;
                }

                record.IsBusy = false;
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_byId.TryGetValue(record.UploadId, out var current) || !ReferenceEquals(current, record))
                {
                    throw new UploadException(404, "upload_not_found");
                }

                if (record.State == Completed)
                {
                    throw new UploadException(409, "upload_completed");
                }

                if (record.State == Cancelled)
                {
                    return ToStatus(record);
                }
            }

            var previousState = record.State;
            var previousUpdatedAt = record.UpdatedAtUtc;
            record.State = Cancelled;
            record.UpdatedAtUtc = _clock.GetUtcNow();
            try
            {
                Persist(record);
            }
            catch
            {
                record.State = previousState;
                record.UpdatedAtUtc = previousUpdatedAt;
                throw;
            }

            CloseRuntimeResources(record);
            TryDelete(Path.Combine(UploadDirectory(record.UploadId), DataFile));
            var cancelledProgress = ToProgressNotification(record);
            var cancelledNotice = UploadCancelled is null
                ? null
                : new UploadCancelledNotification(
                    record.UploadId,
                    record.FileName,
                    record.CommittedOffset,
                    record.Size,
                    record.OwnerDeviceId);
            var cancelledResult = ToStatus(record);
            gateHeld = false;
            ReleaseGateQuietly();
            NotifyUploadProgress(cancelledProgress);
            NotifyUploadCancelled(cancelledNotice);
            return cancelledResult;
        }
        finally
        {
            if (gateHeld)
            {
                ReleaseGateQuietly();
            }
        }
    }

    /// <summary>
    /// 清除指定设备名下所有未完成的上传记录与磁盘临时目录（用于设备解绑吊销时的级联清理，不影响已交付至收件箱的已完成文件）。
    /// </summary>
    public int PurgeDeviceUploads(string? ownerDeviceId)
    {
        if (_disposed)
        {
            return 0;
        }

        var owner = NormalizeOwner(ownerDeviceId);
        try
        {
            _gate.Wait();
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }

        var gateHeld = true;
        try
        {
            if (_disposed)
            {
                return 0;
            }

            var purged = 0;
            var dirsToDelete = new List<string>();
            List<UploadProgressNotification>? purgedProgress = null;
            var detachedPriming = new List<(Task<IncrementalHash>? Task, CancellationTokenSource? Cts)>();
            var targets = _byId.Values
                .Where(record => record.State != Completed &&
                                 string.Equals(NormalizeOwner(record.OwnerDeviceId), owner, StringComparison.Ordinal))
                .ToList();
            foreach (var record in targets)
            {
                if (record.PrimingHashTask is not null)
                {
                    detachedPriming.Add(DetachPrimingForAwaitLocked(record));
                }

                record.State = Cancelled;
                if (ToProgressNotification(record) is { } purgedNotice)
                {
                    (purgedProgress ??= []).Add(purgedNotice);
                }

                CloseRuntimeResources(record);
                _byId.Remove(record.UploadId);
                if (_byRequestId.TryGetValue(record.RequestId, out var mappedId) &&
                    string.Equals(mappedId, record.UploadId, StringComparison.Ordinal))
                {
                    _byRequestId.Remove(record.RequestId);
                }

                dirsToDelete.Add(UploadDirectory(record.UploadId));
                purged++;
            }

            // Release _gate before waiting for cancelled priming readers to close their FileStreams so
            // Windows directory deletion succeeds cleanly without sharing violations.
            gateHeld = false;
            ReleaseGateQuietly();
            NotifyUploadProgressBatch(purgedProgress);
            try
            {
                foreach (var (primingTask, primingCts) in detachedPriming)
                {
                    try
                    {
                        primingTask?.Wait(TimeSpan.FromSeconds(2));
                        if (primingTask is { IsCompletedSuccessfully: true })
                        {
                            primingTask.Result.Dispose();
                        }
                    }
                    catch (Exception)
                    {
                    }
                    finally
                    {
                        primingCts?.Dispose();
                    }
                }

                foreach (var dir in dirsToDelete)
                {
                    TryDeleteDirectory(dir);
                }
            }
            catch (Exception)
            {
            }

            return purged;
        }
        finally
        {
            if (gateHeld)
            {
                ReleaseGateQuietly();
            }
        }
    }

    /// <summary>
    /// 释放存储引擎持有的全部活动写入流、增量哈希实例与异步互斥锁（线程安全且幂等）。
    /// 对已脱附的前缀哈希后台读取任务先发取消信号并在锁外有限等待其释放 data.part 只读句柄，
    /// 避免重启或切换网卡立即重建 UploadStore 时触发 Windows 文件共享冲突。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var detachedPriming = new List<(Task<IncrementalHash>? Task, CancellationTokenSource? Cts)>();
        _gate.Wait();
        try
        {
            _disposed = true;
            foreach (var record in _byId.Values)
            {
                if (record.PrimingHashTask is not null)
                {
                    detachedPriming.Add(DetachPrimingForAwaitLocked(record));
                }

                CloseRuntimeResources(record);
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }

        foreach (var (primingTask, primingCts) in detachedPriming)
        {
            var finished = false;
            try
            {
                if (primingTask is not null)
                {
                    finished = primingTask.Wait(TimeSpan.FromSeconds(2));
                    if (finished && primingTask.IsCompletedSuccessfully)
                    {
                        primingTask.Result.Dispose();
                    }
                    else if (!finished)
                    {
                        var danglingCts = primingCts;
                        _ = primingTask.ContinueWith(completed =>
                        {
                            if (completed.IsCompletedSuccessfully)
                            {
                                completed.Result.Dispose();
                            }
                            else
                            {
                                _ = completed.Exception;
                            }

                            try
                            {
                                danglingCts?.Dispose();
                            }
                            catch (ObjectDisposedException)
                            {
                            }
                        }, TaskScheduler.Default);
                    }
                }
            }
            catch (Exception)
            {
                finished = true;
            }
            finally
            {
                if (finished || primingTask is null)
                {
                    try
                    {
                        primingCts?.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
    }

    // 启动崩溃自愈流程：
    // 1. 清理残留的 meta.json.tmp 临时文件、格式损坏目录以及超过 RetentionPeriod 的过期记录；
    // 2. 对 receiving 状态执行数据与元数据对齐修复：若 data.part 因未提交写入而长于 CommittedOffset，则精确截断并刷盘回退至 CommittedOffset；
    //    若 data.part 已迁走但收件箱对应 FinalName 文件大小与 SHA-256 完全匹配，则前滚收敛为 completed；否则降级为 failed；
    // 3. 强制修复单设备至多存在一个 receiving 活动会话的不变式。
    private void Recover()
    {
        foreach (var directory in _fileSystem.EnumerateDirectories(_uploads))
        {
            try
            {
                RecoverSingleDirectory(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UploadException)
            {
                // Isolate per-directory recovery failures (e.g., locked data.part or disk full) so a single
                // bad staging entry can never prevent the entire host from starting.
            }
        }

        var extraActive = _byId.Values
            .Where(record => record.State == Receiving)
            .GroupBy(record => NormalizeOwner(record.OwnerDeviceId) ?? string.Empty, StringComparer.Ordinal)
            .SelectMany(group => group.Skip(1))
            .ToList();
        foreach (var record in extraActive)
        {
            try
            {
                record.State = Failed;
                record.CommittedOffset = 0;
                Persist(record);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or UploadException)
            {
                record.State = Failed;
                record.CommittedOffset = 0;
            }
        }
    }

    private void RecoverSingleDirectory(string directory)
    {
        var id = Path.GetFileName(directory);
        TryDelete(Path.Combine(directory, MetaFile + ".tmp"));
        if (!IsIdentifier(id))
        {
            TryDeleteDirectory(directory);
            return;
        }

        var metaPath = Path.Combine(directory, MetaFile);
        if (!_fileSystem.FileExists(metaPath))
        {
            TryDeleteDirectory(directory);
            return;
        }

        UploadRecord? record;
        byte[] metaBytes;
        try
        {
            metaBytes = _fileSystem.ReadAllBytes(metaPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Transient file lock or access hiccup: skip this directory WITHOUT deleting user staging data.
            return;
        }

        try
        {
            record = JsonSerializer.Deserialize<UploadRecord>(metaBytes, JsonOptions);
        }
        catch (JsonException)
        {
            TryDeleteDirectory(directory);
            return;
        }

        if (record is null || record.UploadId != id || !IsIdentifier(record.UploadId) ||
            !IsIdentifier(record.RequestId) || !IsSafeFileName(record.FileName) ||
            (record.FinalName is not null && !IsSafeFileName(record.FinalName)) ||
            !IsSha256(record.Sha256) || record.Size < 0 || record.Size > MaximumSize ||
            record.ChunkSize is not (ChunkUnit or 2 * ChunkUnit or 4 * ChunkUnit) ||
            record.State is not (Receiving or Completed or Cancelled or Failed))
        {
            TryDeleteDirectory(directory);
            return;
        }

        if (record.UpdatedAtUtc != default &&
            _clock.GetUtcNow() - record.UpdatedAtUtc > RetentionPeriod)
        {
            TryDeleteDirectory(directory);
            return;
        }

        var dataPath = Path.Combine(directory, DataFile);
        if (record.CommittedOffset < 0 || record.CommittedOffset > record.Size ||
            (record.CommittedOffset != record.Size && record.CommittedOffset % record.ChunkSize != 0))
        {
            record.State = Failed;
            record.CommittedOffset = 0;
            Persist(record);
        }
        else if (record.State == Receiving)
        {
            if (!_fileSystem.FileExists(dataPath))
            {
                if (record.CommittedOffset == record.Size && record.FinalName is not null &&
                    DestinationMatchesHash(record))
                {
                    record.State = Completed;
                }
                else
                {
                    record.State = Failed;
                    record.CommittedOffset = 0;
                }

                Persist(record);
            }
            else
            {
                var length = _fileSystem.GetFileLength(dataPath);
                if (record.CommittedOffset < 0 || record.CommittedOffset > record.Size || length < record.CommittedOffset)
                {
                    record.State = Failed;
                    record.CommittedOffset = 0;
                    Persist(record);
                }
                else if (length > record.CommittedOffset)
                {
                    using var stream = _fileSystem.OpenOrCreateDataStream(dataPath);
                    stream.SetLength(record.CommittedOffset);
                    stream.FlushToDiskAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
            }
        }
        else
        {
            TryDelete(dataPath);
            if (record.State == Completed && string.IsNullOrEmpty(record.FinalName))
            {
                record.State = Failed;
                Persist(record);
            }
        }

        record.DurableOffset = record.CommittedOffset;
        record.UnflushedChunks = 0;
        _byId[record.UploadId] = record;
        _byRequestId[record.RequestId] = record.UploadId;
    }

    private UploadRecord Find(string? uploadId, string? ownerDeviceId = null)
    {
        if (!IsIdentifier(uploadId) || !_byId.TryGetValue(uploadId!, out var record))
        {
            throw new UploadException(404, "upload_not_found");
        }

        if (NormalizeOwner(record.OwnerDeviceId) is { } recordOwner &&
            NormalizeOwner(ownerDeviceId) is { } requestOwner &&
            !string.Equals(recordOwner, requestOwner, StringComparison.Ordinal))
        {
            throw new UploadException(404, "upload_not_found");
        }

        return record;
    }

    private static string? NormalizeOwner(string? ownerDeviceId) =>
        string.IsNullOrEmpty(ownerDeviceId) ? null : ownerDeviceId;

    private UploadStatus ToStatus(UploadRecord record) =>
        new(record.UploadId, record.State, record.CommittedOffset, record.ChunkSize,
            record.State == Completed ? record.FinalName : null);

    private string UploadDirectory(string uploadId) => Path.Combine(_uploads, uploadId);

    private bool DestinationMatchesHash(UploadRecord record)
    {
        if (record.FinalName is null || !IsSafeFileName(record.FinalName))
        {
            return false;
        }

        var path = Path.Combine(_inbox, record.FinalName);
        try
        {
            if (!_fileSystem.FileExists(path) || _fileSystem.GetFileLength(path) != record.Size)
            {
                return false;
            }

            using var stream = _fileSystem.OpenReadStream(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return string.Equals(actual, record.Sha256, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> DestinationMatchesHashAsync(string finalName, long expectedSize, string expectedSha256,
        CancellationToken cancellationToken)
    {
        if (!IsSafeFileName(finalName))
        {
            return false;
        }

        var path = Path.Combine(_inbox, finalName);
        try
        {
            if (!_fileSystem.FileExists(path) || _fileSystem.GetFileLength(path) != expectedSize)
            {
                return false;
            }

            await using var stream = _fileSystem.OpenReadStream(path);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
            return string.Equals(actual, expectedSha256, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DisposeActiveStreamQuietly(UploadRecord record)
    {
        try
        {
            record.ActiveStream?.Dispose();
        }
        catch (IOException)
        {
        }

        record.ActiveStream = null;
    }

    private static (Task<IncrementalHash>? Task, CancellationTokenSource? Cts) DetachPrimingForAwaitLocked(
        UploadRecord record)
    {
        var task = record.PrimingHashTask;
        var cts = record.PrimingCts;
        record.PrimingHashTask = null;
        record.PrimingCts = null;
        record.PrimingHashOffset = 0;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return (task, cts);
    }

    private static async Task AwaitDetachedPrimingQuietlyAsync(Task<IncrementalHash>? primingTask,
        CancellationTokenSource? primingCts)
    {
        try
        {
            if (primingTask is not null)
            {
                var hash = await primingTask.ConfigureAwait(false);
                hash.Dispose();
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            primingCts?.Dispose();
        }
    }

    private static void CancelAndDetachPriming(UploadRecord record)
    {
        var (task, cts) = DetachPrimingForAwaitLocked(record);
        if (task is not null)
        {
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    completed.Result.Dispose();
                }
                else
                {
                    _ = completed.Exception;
                }

                cts?.Dispose();
            }, TaskScheduler.Default);
        }
        else
        {
            cts?.Dispose();
        }
    }

    private static void CloseRuntimeResources(UploadRecord record)
    {
        CancelAndDetachPriming(record);
        DisposeActiveStreamQuietly(record);
        record.RunningHash?.Dispose();
        record.RunningHash = null;
    }

    private async Task<IncrementalHash> ComputeIncrementalHashAsync(string dataPath, long offset,
        CancellationToken cancellationToken)
    {
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            if (offset > 0)
            {
                await using var stream = _fileSystem.OpenReadStream(dataPath);
                var remaining = offset;
                while (remaining > 0)
                {
                    var read = await stream.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                        cancellationToken);
                    if (read == 0)
                    {
                        throw new IOException(
                            $"The upload staging file ended prematurely before reaching offset {offset}.");
                    }

                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
            }

            return hash;
        }
        catch
        {
            hash.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task ResetBusyAfterFailureAsync(UploadRecord record)
    {
        if (_disposed)
        {
            record.IsBusy = false;
            return;
        }

        try
        {
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                record.IsBusy = false;
            }
            finally
            {
                ReleaseGateQuietly();
            }
        }
        catch (ObjectDisposedException)
        {
            record.IsBusy = false;
        }
    }

    private void ReleaseGateQuietly()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void NotifyUploadCompleted(UploadCompletedNotification notification)
    {
        var handlers = UploadCompleted;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<UploadCompletedNotification>)handler)(notification);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 将底层 I/O 异常转换为协议层 UploadException：识别 POSIX ENOSPC（28）及 Win32 磁盘满错误码（0x70 / 0x27）并映射为 HTTP 507。
    /// </summary>
    public static UploadException MapIoException(IOException error)
    {
        var diskFull = error.HResult == 28 || (error.HResult & 0xFFFF) is 0x70 or 0x27;
        return diskFull
            ? new UploadException(507, "insufficient_storage")
            : new UploadException(500, "storage_write_failed");
    }

    private string UniqueName(string fileName)
    {
        var candidate = fileName;
        for (var index = 1; index < 10000; index++)
        {
            if (!_fileSystem.FileExists(Path.Combine(_inbox, candidate)))
            {
                return candidate;
            }

            var suffix = $" ({index})";
            var extension = Path.GetExtension(fileName);
            if (extension.Length + suffix.Length >= 255)
            {
                extension = string.Empty;
            }

            var stem = Path.GetFileNameWithoutExtension(fileName);
            var maximumStemLength = 255 - suffix.Length - extension.Length;
            candidate = $"{stem[..Math.Min(stem.Length, maximumStemLength)]}{suffix}{extension}";
        }

        return $"upload-{Guid.NewGuid():N}.bin";
    }

    // 两阶段原子持久化 meta.json：先以 WriteThroughFile 写透并刷盘同目录临时文件 meta.json.tmp，
    // 再调用 MoveFileWriteThrough 在同卷上写透原子替换正式 meta.json，确保任意时刻断电均不会产生半截 JSON。
    private void Persist(UploadRecord record)
    {
        var directory = UploadDirectory(record.UploadId);
        _fileSystem.CreateDirectory(directory);
        var final = Path.Combine(directory, MetaFile);
        var json = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        var temporary = Path.Combine(directory, MetaFile + ".tmp");
        _fileSystem.WriteThroughFile(temporary, json);
        _faultHook?.Invoke("after_meta_tmp_before_move");
        _fileSystem.MoveFileWriteThrough(temporary, final, true);
    }

    private void EnsureStorage(long size)
    {
        try
        {
            var available = _fileSystem.GetAvailableFreeSpace(_root);
            if (available != long.MaxValue && available < size)
            {
                throw new UploadException(507, "insufficient_storage");
            }
        }
        catch (UploadException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            _fileSystem.DeleteFile(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            _fileSystem.DeleteDirectory(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int ChooseChunkSize(long size) =>
        size <= 256L * ChunkUnit ? ChunkUnit : size <= 2048L * ChunkUnit ? 2 * ChunkUnit : 4 * ChunkUnit;

    private static string NewIdentifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool IsIdentifier(string? value)
    {
        if (value is null || value.Length != 22 || value[^1] is not ('A' or 'Q' or 'g' or 'w'))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_')
            {
                return false;
            }
        }

        try
        {
            return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "==").Length == 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    // 严格校验单段安全文件名：拒绝路径分隔符、控制字符、冒号（阻断注入 NTFS 备用数据流）、尾随空格或句点以及 CON/NUL/COM1 等 Windows 保留设备名。
    private static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length > 255 || fileName is "." or "..")
        {
            return false;
        }

        foreach (var character in fileName)
        {
            if (character < 0x20 || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        if (fileName[^1] is ' ' or '.')
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName).TrimEnd(' ', '.');
        return !ReservedNames.Contains(stem);
    }

    private UploadProgressNotification? ToProgressNotification(UploadRecord record) =>
        UploadProgressChanged is null
            ? null
            : new UploadProgressNotification(
                record.UploadId,
                record.FileName,
                record.CommittedOffset,
                record.Size,
                record.State,
                record.OwnerDeviceId);

    private void NotifyUploadProgress(UploadProgressNotification? notification)
    {
        if (notification is null)
        {
            return;
        }

        try
        {
            UploadProgressChanged?.Invoke(notification);
        }
        catch (Exception)
        {
            // UI 或外部观察者异常不得中断上传存储状态机。
        }
    }

    private void NotifyUploadProgressBatch(List<UploadProgressNotification>? notifications)
    {
        if (notifications is null)
        {
            return;
        }

        foreach (var item in notifications)
        {
            NotifyUploadProgress(item);
        }
    }

    private void NotifyUploadCancelled(UploadCancelledNotification? notification)
    {
        if (notification is null)
        {
            return;
        }

        try
        {
            UploadCancelled?.Invoke(notification);
        }
        catch (Exception)
        {
            // UI 或外部观察者异常不得中断取消流程。
        }
    }

    private sealed class UploadRecord
    {
        public string UploadId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string? FinalName { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public int ChunkSize { get; set; }
        public string State { get; set; } = string.Empty;
        public long CommittedOffset { get; set; }
        public string? OwnerDeviceId { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public IStorageWriteStream? ActiveStream { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public IncrementalHash? RunningHash { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public long DurableOffset { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public int UnflushedChunks { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsBusy { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public Task<IncrementalHash>? PrimingHashTask { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public CancellationTokenSource? PrimingCts { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public long PrimingHashOffset { get; set; }
    }
}
