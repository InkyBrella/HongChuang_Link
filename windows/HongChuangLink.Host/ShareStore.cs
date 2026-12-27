using System.Buffers;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace HongChuangLink.Host;

/// <summary>
/// 桌面端反向文件分享条目元数据；列表摘要视图省略 ChunkSha256 以控制报文体积，单条详情视图附带完整逐块 SHA-256 清单。
/// </summary>
public sealed record ShareOffer(string OfferId, string FileName, long Size, string Sha256, int ChunkSize,
    IReadOnlyList<string>? ChunkSha256 = null, int? QueueIndex = null, int? QueueTotal = null);

/// <summary>
/// 桌面端当前反向分享槽位的公开状态快照（none 或 active，附带手机端实时拉取进度统计）。
/// </summary>
public sealed record ShareStatus(string State, string? OfferId = null, string? FileName = null,
    long? Size = null, string? Sha256 = null, int? ChunkSize = null,
    long TransferredBytes = 0, bool IsTransferActive = false, bool IsTransferCompleted = false,
    int? QueueIndex = null, int? QueueTotal = null)
{
    public static ShareStatus None { get; } = new("none");

    public static ShareStatus Active(ShareOffer offer, long transferredBytes = 0, bool isTransferActive = false,
        bool isTransferCompleted = false) =>
        new("active", offer.OfferId, offer.FileName, offer.Size, offer.Sha256, offer.ChunkSize,
            transferredBytes, isTransferActive, isTransferCompleted, offer.QueueIndex, offer.QueueTotal);
}

/// <summary>
/// 反向文件分享生命周期与分块读取过程中的协议异常（携带对应 HTTP 状态码与机器可读错误码）。
/// </summary>
public sealed class ShareException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

/// <summary>
/// 绑定共享数组池 ArrayPool 租借缓冲区的只读分块切片；释放时自动将底层数组归还内存池，
/// 使 HTTP 传输层能够零额外拷贝地流式发送高并发大文件分块并降低大对象堆（LOH）GC 压力。
/// </summary>
public readonly struct PooledChunk : IDisposable
{
    public PooledChunk(byte[] buffer, int length)
    {
        Buffer = buffer;
        Length = length;
    }

    public byte[] Buffer { get; }
    public int Length { get; }

    public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

    /// <summary>
    /// 归还租借自 ArrayPool 共享内存池的底层分块缓冲区。
    /// </summary>
    public void Dispose()
    {
        if (Buffer is { Length: > 0 })
        {
            ArrayPool<byte>.Shared.Return(Buffer);
        }
    }
}

/// <summary>
/// 桌面端向手机端反向文件分享（Offer）存储与无锁并发分块读取引擎。
/// 核心并发锁序与安全边界：
/// 1. 锁分层（_operations 优先于 _stateGate）：异步信号量 _operations 串行化发布、取消与销毁操作；轻量锁 _stateGate 仅保护活动指针 _active 原子切换；
/// 2. 引用计数文件句柄租约：每个并发读取请求在 _stateGate 内通过 TryAcquireReader 递增 ShareEntry 引用计数，随后完全在锁外调用 RandomAccess.ReadAsync
///    按偏移无锁并发读取同一 SafeFileHandle；即便分享在中途被取消或新分享顶替，底层句柄也会延迟至最后一个在途读者退出 ReleaseReader 时才真正释放；
/// 3. 运行时防篡改自退役（TOCTOU 防护）：每次分块读取前后均核验源文件长度、最后修改时间戳及预计算的单块 SHA-256 摘要，
///    一旦外部进程改写或截断了正在分享的源文件，立即退役该 Offer 并返回 HTTP 410 offer_gone，绝不向客户端拼装不一致的混合字节流。
/// </summary>
public sealed class ShareStore : IDisposable
{
    public const int ChunkSize = 1024 * 1024;
    public const long MaxFileSize = 8L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _stateGate = new();
    private readonly HashSet<string> _retiredOfferIds = new(StringComparer.Ordinal);
    private ShareEntry? _active;
    private bool _disposed;
    private int _disposeStarted;

    public ShareStore()
    {
        // 启动时尽力清理超过 24 小时的残留孤儿临时打包文件，防止异常退出造成磁盘堆积。
        SharePackageBuilder.CleanupOrphanPackages();
    }

    /// <summary>
    /// 在分享成功发布或被取消后于锁外触发，向桌面 UI 与 WebSocket 通知桥广播最新公开状态。
    /// </summary>
    public event Action<ShareStatus>? Changed;

    /// <summary>
    /// 在手机端拉取分享分块进度推进时于锁外触发，仅用于刷新桌面 UI 实时传输进度条（不重复发送控制面信令）。
    /// </summary>
    public event Action<ShareStatus>? TransferProgressChanged;

    /// <summary>
    /// 查询当前反向分享状态；若底层源文件已被外部删除或修改则自动触发即时退役并返回 None。
    /// </summary>
    public ShareStatus GetStatus()
    {
        lock (_stateGate)
        {
            if (_active is null)
            {
                return ShareStatus.None;
            }

            if (!SourceMatches(_active))
            {
                RetireLocked(_active);
                return ShareStatus.None;
            }

            return _active.ToStatusSnapshot();
        }
    }

    /// <summary>
    /// 获取当前所有可拉取的分享摘要列表（不包含逐块哈希数组，以保持列表轮询轻量）。
    /// </summary>
    public IReadOnlyList<ShareOffer> GetOffers()
    {
        lock (_stateGate)
        {
            if (_active is null)
            {
                return [];
            }

            if (!SourceMatches(_active))
            {
                RetireLocked(_active);
                return [];
            }

            // 列表摘要保持紧凑，完整的逐块 SHA-256 清单仅在按 offerId 查询单条详情时返回。
            return [_active.Offer];
        }
    }

    /// <summary>
    /// 获取指定 offerId 的完整分享详情（包含逐块 SHA-256 校验清单）；已退役的旧 ID 返回 410，未知 ID 返回 404。
    /// </summary>
    public ShareOffer GetOffer(string? offerId)
    {
        lock (_stateGate)
        {
            var active = GetActiveLocked(offerId);
            return active.DetailedOffer;
        }
    }

    /// <summary>
    /// 预扫描目标本地文件（锁外流式计算整文件与逐块 SHA-256 并绑定随机访问句柄），随后原子切换为当前唯一活动分享并退役旧分享。
    /// </summary>
    public Task<ShareStatus> PublishAsync(string selectedFilePath,
        CancellationToken cancellationToken = default,
        int? queueIndex = null, int? queueTotal = null) =>
        PublishInternalAsync(selectedFilePath, deleteSourceOnRetire: false, queueIndex, queueTotal, cancellationToken);

    /// <summary>
    /// 发布由 <see cref="SharePackageBuilder"/> 生成的受控临时文件，并将该文件所有权移交给当前存储；
    /// 当分享被取消、替换或存储销毁且最后一个在途读取租约释放后，自动安全删除该临时文件（准备失败时也会尽力清理）。
    /// </summary>
    public Task<ShareStatus> PublishOwnedTempFileAsync(string ownedTempFilePath,
        CancellationToken cancellationToken = default) =>
        PublishInternalAsync(ownedTempFilePath, deleteSourceOnRetire: true, null, null, cancellationToken);

    private async Task<ShareStatus> PublishInternalAsync(string selectedFilePath, bool deleteSourceOnRetire,
        int? queueIndex, int? queueTotal, CancellationToken cancellationToken)
    {
        ShareEntry staged;
        try
        {
            staged = await PrepareAsync(selectedFilePath, deleteSourceOnRetire, queueIndex, queueTotal, cancellationToken);
        }
        catch
        {
            if (deleteSourceOnRetire)
            {
                TryDeleteOwnedIfNotActive(selectedFilePath);
            }

            throw;
        }

        var published = false;
        try
        {
            try
            {
                await _operations.WaitAsync(cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                throw OfferGone();
            }

            ShareStatus result;
            string? activePath;
            try
            {
                lock (_stateGate)
                {
                    ThrowIfDisposed();
                    if (_active is { } previous)
                    {
                        RetireLocked(previous);
                    }

                    _active = staged;
                    published = true;
                    activePath = staged.SourcePath;
                    result = ShareStatus.Active(staged.Offer);
                }
            }
            finally
            {
                ReleaseOperationsQuietly();
            }

            SharePackageBuilder.CleanupOrphanPackages(activePath);
            NotifyChanged(result);
            return result;
        }
        finally
        {
            if (!published)
            {
                staged.Dispose();
            }
        }
    }

    /// <summary>
    /// 取消当前活动的反向文件分享并标记其句柄进入退役倒计时（待在途读取完成后自动关闭）。
    /// </summary>
    public async Task<ShareStatus> CancelAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _operations.WaitAsync(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return ShareStatus.None;
        }

        ShareStatus result;
        var shouldNotify = false;
        try
        {
            lock (_stateGate)
            {
                if (_disposed)
                {
                    return ShareStatus.None;
                }

                if (_active is { } active)
                {
                    RetireLocked(active);
                }

                result = ShareStatus.None;
                shouldNotify = true;
            }
        }
        finally
        {
            ReleaseOperationsQuietly();
        }

        if (shouldNotify)
        {
            NotifyChanged(result);
        }

        return result;
    }

    private void NotifyChanged(ShareStatus status)
    {
        try
        {
            Changed?.Invoke(status);
        }
        catch (Exception)
        {
            // 外部事件观察者的异常不得中断分享核心状态机账本。
        }
    }

    /// <summary>
    /// 记录指定活动分享分块已成功写入网络响应流，并在锁外向桌面观察者广播最新拉取进度。
    /// </summary>
    public void RecordChunkDelivered(string? offerId, long offset, int length)
    {
        if (string.IsNullOrEmpty(offerId) || offset < 0 || length < 0)
        {
            return;
        }

        ShareEntry? entry;
        lock (_stateGate)
        {
            entry = _active;
            if (entry is null || !string.Equals(entry.Offer.OfferId, offerId, StringComparison.Ordinal))
            {
                return;
            }
        }

        var status = entry.RecordChunkDelivered(offset, length);
        if (status is not null)
        {
            NotifyTransferProgress(status);
        }
    }

    /// <summary>
    /// 对 0 字节空文件分享在客户端拉取详情后标记传输完成。
    /// </summary>
    public void RecordZeroByteOfferDelivered(string? offerId)
    {
        if (string.IsNullOrEmpty(offerId))
        {
            return;
        }

        ShareEntry? entry;
        lock (_stateGate)
        {
            entry = _active;
            if (entry is null || !string.Equals(entry.Offer.OfferId, offerId, StringComparison.Ordinal) ||
                entry.Offer.Size != 0)
            {
                return;
            }
        }

        var status = entry.MarkZeroByteCompleted();
        if (status is not null)
        {
            NotifyTransferProgress(status);
        }
    }

    private void NotifyTransferProgress(ShareStatus status)
    {
        try
        {
            TransferProgressChanged?.Invoke(status);
        }
        catch (Exception)
        {
            // UI 进度观察者异常不得中断数据面传输。
        }
    }

    /// <summary>
    /// 读取指定分享在目标字节偏移处的分块并复制为独立字节数组。
    /// </summary>
    public async Task<byte[]> ReadChunkAsync(string? offerId, string offsetText,
        CancellationToken cancellationToken = default)
    {
        using var pooled = await ReadChunkPooledAsync(offerId, offsetText, cancellationToken);
        return pooled.Memory.ToArray();
    }

    /// <summary>
    /// 基于引用计数租约与 RandomAccess.ReadAsync 无锁并发读取指定偏移分块，返回池化缓冲区切片并恒定时间校验分块 SHA-256。
    /// </summary>
    public async Task<PooledChunk> ReadChunkPooledAsync(string? offerId, string offsetText,
        CancellationToken cancellationToken = default)
    {
        // 分块读取全程在锁外执行：仅在入口处短暂加锁递增读者租约计数，确保即使分享在读取中途退役，共享句柄也维持有效直至所有在途读者收尾。
        ShareEntry entry;
        lock (_stateGate)
        {
            entry = GetActiveLocked(offerId);
            if (!entry.TryAcquireReader())
            {
                throw OfferGone();
            }
        }

        byte[]? rented = null;
        var handedOff = false;
        try
        {
            if (!long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            {
                throw new ShareException(400, "invalid_offset", "The chunk offset is invalid.");
            }

            if (offset < 0 || offset >= entry.Offer.Size || offset % entry.Offer.ChunkSize != 0)
            {
                throw new ShareException(416, "invalid_offset", "The chunk offset is outside the file.");
            }

            if (!SourceMatches(entry))
            {
                Retire(entry);
                throw OfferGone();
            }

            var length = checked((int)Math.Min(entry.Offer.ChunkSize, entry.Offer.Size - offset));
            if (length == 0)
            {
                handedOff = true;
                return new PooledChunk(Array.Empty<byte>(), 0);
            }

            var buffer = ArrayPool<byte>.Shared.Rent(length);
            rented = buffer;

            var totalRead = 0;
            var handle = entry.Handle;
            while (totalRead < length)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(totalRead, length - totalRead),
                    offset + totalRead, cancellationToken);
                if (read == 0)
                {
                    Retire(entry);
                    throw OfferGone();
                }

                totalRead += read;
            }

            var digestIndex = checked((int)(offset / entry.Offer.ChunkSize));
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.AsSpan(0, length)),
                    entry.ChunkDigests[digestIndex]) ||
                !SourceMatches(entry) || !IsActive(entry))
            {
                Retire(entry);
                throw OfferGone();
            }

            handedOff = true;
            return new PooledChunk(buffer, length);
        }
        catch (ShareException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            Retire(entry);
            throw OfferGone();
        }
        finally
        {
            if (!handedOff && rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            entry.ReleaseReader();
        }
    }

    /// <summary>
    /// 标记分享存储已销毁、退役当前活动分享句柄并释放内部信号量（幂等）。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _operations.Wait();
        try
        {
            lock (_stateGate)
            {
                _disposed = true;
                if (_active is { } active)
                {
                    RetireLocked(active);
                }
            }
        }
        finally
        {
            _operations.Release();
            _operations.Dispose();
        }
    }

    // 锁外文件预备阶段：以允许外部读写删除的共享模式顺序扫描全文，一次遍历同时生成整文件 SHA-256 与各分块 SHA-256 清单；
    // 扫描完成后二次核验文件长度与 LastWriteTimeUtc 未在扫描期间发生漂移，最后打开支持并发定位读取的 RandomAccess 文件句柄。
    private async Task<ShareEntry> PrepareAsync(string selectedFilePath, bool deleteSourceOnRetire,
        int? queueIndex, int? queueTotal, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selectedFilePath))
        {
            throw InvalidFile();
        }

        try
        {
            var info = new FileInfo(selectedFilePath);
            info.Refresh();
            if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
            {
                throw InvalidFile();
            }

            var fileName = info.Name;
            if (!IsValidFileName(fileName))
            {
                throw InvalidFile();
            }

            var size = info.Length;
            if (size < 0)
            {
                throw InvalidFile();
            }

            if (size > MaxFileSize)
            {
                throw new ShareException(413, "file_too_large", "The selected file exceeds 8 GiB.");
            }

            var chunkSize = ChooseChunkSize(size);
            var lastWriteTimeUtc = info.LastWriteTimeUtc;
            await using var stream = new FileStream(selectedFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, chunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != size)
            {
                throw InvalidFile();
            }

            using var wholeFileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var digests = new List<byte[]>();
            var digestHex = new List<string>();
            var buffer = new byte[chunkSize];
            long offset = 0;
            while (offset < size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = checked((int)Math.Min(chunkSize, size - offset));
                var block = buffer.AsMemory(0, length);
                await stream.ReadExactlyAsync(block, cancellationToken);
                wholeFileHash.AppendData(buffer, 0, length);
                var digest = SHA256.HashData(block.Span);
                digests.Add(digest);
                digestHex.Add(Convert.ToHexStringLower(digest));
                offset += length;
            }

            if (stream.Length != size || stream.ReadByte() != -1)
            {
                throw InvalidFile();
            }

            info.Refresh();
            if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != lastWriteTimeUtc)
            {
                throw InvalidFile();
            }

            var hasValidQueue = queueIndex is int qIdx && queueTotal is int qTot && qTot > 1 && qIdx >= 1 && qIdx <= qTot;
            var offer = new ShareOffer(NewOfferId(), fileName, size,
                Convert.ToHexStringLower(wholeFileHash.GetHashAndReset()), chunkSize,
                QueueIndex: hasValidQueue ? queueIndex : null,
                QueueTotal: hasValidQueue ? queueTotal : null);
            var detailed = offer with { ChunkSha256 = digestHex.ToArray() };
            var fullPath = Path.GetFullPath(selectedFilePath);
            var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                return new ShareEntry(offer, detailed, fullPath, lastWriteTimeUtc, digests.ToArray(),
                    digestHex.ToArray(), handle, deleteSourceOnRetire);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (ShareException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            throw InvalidFile();
        }
    }

    private ShareEntry GetActiveLocked(string? offerId)
    {
        if (_active is { } active && active.Offer.OfferId == offerId)
        {
            if (SourceMatches(active))
            {
                return active;
            }

            RetireLocked(active);
            throw OfferGone();
        }

        if (offerId is not null && _retiredOfferIds.Contains(offerId))
        {
            throw OfferGone();
        }

        throw new ShareException(404, "offer_not_found", "The offer was not found.");
    }

    private static bool SourceMatches(ShareEntry entry)
    {
        try
        {
            var info = new FileInfo(entry.SourcePath);
            info.Refresh();
            return info.Exists && (info.Attributes & FileAttributes.Directory) == 0 &&
                info.Length == entry.Offer.Size && info.LastWriteTimeUtc == entry.LastWriteTimeUtc;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            return false;
        }
    }

    private bool IsActive(ShareEntry entry)
    {
        lock (_stateGate)
        {
            return ReferenceEquals(_active, entry) && !_disposed;
        }
    }

    private void Retire(ShareEntry entry)
    {
        lock (_stateGate)
        {
            RetireLocked(entry);
        }
    }

    private void RetireLocked(ShareEntry entry)
    {
        _retiredOfferIds.Add(entry.Offer.OfferId);
        if (ReferenceEquals(_active, entry))
        {
            _active = null;
        }

        // 底层文件句柄仅在条目已退役且在途读者租约计数归零时才真正关闭。
        entry.RetireHandle();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ShareException(410, "offer_gone", "The share session has ended.");
        }
    }

    private void TryDeleteOwnedIfNotActive(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or
            PathTooLongException or SecurityException)
        {
            return;
        }

        lock (_stateGate)
        {
            if (_active is not null &&
                string.Equals(_active.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        SharePackageBuilder.TryDeleteTempFile(fullPath);
    }

    private void ReleaseOperationsQuietly()
    {
        try
        {
            _operations.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool IsValidFileName(string fileName) => fileName.Length is > 0 and <= 1020 &&
        fileName is not "." and not ".." && !fileName.Any(character => character is '/' or '\\' || char.IsControl(character));

    /// <summary>
    /// 按文件总大小自适应选择分块粒度（256 MiB 以内 1 MiB、2 GiB 以内 2 MiB、更大文件 4 MiB），平衡请求往返次数与单块内存占用。
    /// </summary>
    public static int ChooseChunkSize(long size) =>
        size <= 256L * ChunkSize ? ChunkSize : size <= 2048L * ChunkSize ? 2 * ChunkSize : 4 * ChunkSize;

    private static string NewOfferId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ShareException InvalidFile() =>
        new(400, "invalid_file", "The selected file is missing, unreadable, or changed.");

    private static ShareException OfferGone() =>
        new(410, "offer_gone", "The offer is no longer available.");

    private sealed class ShareEntry : IDisposable
    {
        private readonly object _handleGate = new();
        private readonly object _progressGate = new();
        private readonly bool[] _deliveredChunks;
        private readonly bool _deleteSourceOnRetire;
        private SafeFileHandle? _handle;
        private int _readers;
        private bool _retired;
        private bool _deleteAttempted;
        private long _transferredBytes;
        private int _deliveredCount;
        private bool _transferStarted;
        private bool _transferCompleted;

        public ShareEntry(ShareOffer offer, ShareOffer detailedOffer, string sourcePath,
            DateTime lastWriteTimeUtc, byte[][] chunkDigests, string[] chunkDigestHex, SafeFileHandle handle,
            bool deleteSourceOnRetire = false)
        {
            Offer = offer;
            DetailedOffer = detailedOffer;
            SourcePath = sourcePath;
            LastWriteTimeUtc = lastWriteTimeUtc;
            ChunkDigests = chunkDigests;
            ChunkDigestHex = chunkDigestHex;
            _deliveredChunks = chunkDigests.Length > 0 ? new bool[chunkDigests.Length] : [];
            _handle = handle;
            _deleteSourceOnRetire = deleteSourceOnRetire;
            if (_deleteSourceOnRetire)
            {
                SharePackageBuilder.RegisterActivePackage(sourcePath);
            }
        }

        public ShareStatus ToStatusSnapshot()
        {
            lock (_progressGate)
            {
                return ShareStatus.Active(
                    Offer,
                    _transferredBytes,
                    _transferStarted && !_transferCompleted,
                    _transferCompleted);
            }
        }

        public ShareStatus? RecordChunkDelivered(long offset, int length)
        {
            if (Offer.ChunkSize <= 0 || _deliveredChunks.Length == 0)
            {
                return null;
            }

            var indexLong = offset / Offer.ChunkSize;
            if (indexLong < 0 || indexLong >= _deliveredChunks.Length)
            {
                return null;
            }

            var index = (int)indexLong;
            lock (_progressGate)
            {
                if (_retired)
                {
                    return null;
                }

                // 若上一轮已全部下载完成且手机重新从第 0 块发起新一轮下载，则自动重置计数以显示新一轮进度。
                if (_transferCompleted && index == 0)
                {
                    Array.Clear(_deliveredChunks);
                    _transferredBytes = 0;
                    _deliveredCount = 0;
                    _transferCompleted = false;
                }

                _transferStarted = true;
                if (!_deliveredChunks[index])
                {
                    _deliveredChunks[index] = true;
                    _transferredBytes = Math.Min(Offer.Size, _transferredBytes + length);
                    _deliveredCount++;
                    if (_deliveredCount >= _deliveredChunks.Length)
                    {
                        _transferredBytes = Offer.Size;
                        _transferCompleted = true;
                    }
                }

                return ShareStatus.Active(
                    Offer,
                    _transferredBytes,
                    _transferStarted && !_transferCompleted,
                    _transferCompleted);
            }
        }

        public ShareStatus? MarkZeroByteCompleted()
        {
            lock (_progressGate)
            {
                if (_retired || Offer.Size != 0)
                {
                    return null;
                }

                _transferStarted = true;
                _transferCompleted = true;
                _transferredBytes = 0;
                return ShareStatus.Active(Offer, 0, false, true);
            }
        }

        public ShareOffer Offer { get; }
        public ShareOffer DetailedOffer { get; }
        public string SourcePath { get; }
        public DateTime LastWriteTimeUtc { get; }
        public byte[][] ChunkDigests { get; }
        public string[] ChunkDigestHex { get; }

        public SafeFileHandle Handle
        {
            get
            {
                lock (_handleGate)
                {
                    return _handle ?? throw OfferGone();
                }
            }
        }

        public bool TryAcquireReader()
        {
            lock (_handleGate)
            {
                if (_retired)
                {
                    return false;
                }

                _readers++;
                return true;
            }
        }

        public void ReleaseReader()
        {
            SafeFileHandle? dispose = null;
            string? deletePath = null;
            lock (_handleGate)
            {
                _readers--;
                if (_retired && _readers == 0)
                {
                    dispose = _handle;
                    _handle = null;
                    if (_deleteSourceOnRetire && !_deleteAttempted)
                    {
                        _deleteAttempted = true;
                        deletePath = SourcePath;
                    }
                }
            }

            dispose?.Dispose();
            CleanupOwnedSource(deletePath);
        }

        public void RetireHandle()
        {
            SafeFileHandle? dispose = null;
            string? deletePath = null;
            lock (_handleGate)
            {
                if (_retired)
                {
                    return;
                }

                _retired = true;
                if (_readers == 0)
                {
                    dispose = _handle;
                    _handle = null;
                    if (_deleteSourceOnRetire && !_deleteAttempted)
                    {
                        _deleteAttempted = true;
                        deletePath = SourcePath;
                    }
                }
            }

            dispose?.Dispose();
            CleanupOwnedSource(deletePath);
        }

        private static void CleanupOwnedSource(string? deletePath)
        {
            if (deletePath is null)
            {
                return;
            }

            SharePackageBuilder.UnregisterActivePackage(deletePath);
            SharePackageBuilder.TryDeleteTempFile(deletePath);
        }

        /// <summary>
        /// 标记当前分享条目退役；待在途读者计数归零后关闭底层文件句柄。
        /// </summary>
        public void Dispose() => RetireHandle();
    }
}
