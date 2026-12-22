using System.Security.Cryptography;
using System.Text.Json;

namespace HongChuangLink.Host;

/// <summary>
/// 代表性持久化屏障崩溃快照枚举验证结果报告，记录检查的磁盘崩溃快照总数、违反一致性不变式的次数及详细违规诊断条目。
/// </summary>
public sealed record CrashEnumerationReport(int TotalStatesChecked, int ViolationCount, IReadOnlyList<string> Violations);

/// <summary>
/// 在存储文件系统边界注入顺序与原子性故障变异的装饰器，使生产存储实现保持零变异分支。
/// </summary>
public sealed class MutatingStorageFileSystem : IStorageFileSystem
{
    private readonly IStorageFileSystem _inner;
    private readonly UploadStorageMutation _mutation;
    private readonly List<DeferredWrite> _deferredWrites = new();

    public MutatingStorageFileSystem(IStorageFileSystem inner, UploadStorageMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _mutation = mutation;
    }

    public void CreateDirectory(string path) => _inner.CreateDirectory(path);

    public IEnumerable<string> EnumerateDirectories(string path) => _inner.EnumerateDirectories(path);

    public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

    public bool FileExists(string path) => _inner.FileExists(path);

    public long GetFileLength(string path) => _inner.GetFileLength(path);

    public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

    public void DeleteFile(string path) => _inner.DeleteFile(path);

    public void WriteThroughFile(string path, ReadOnlySpan<byte> bytes)
    {
        // 故障变异 3（InPlaceNonAtomicMetaWrite）：拦截针对 .tmp 临时元数据的写透请求，改为直接对正式目标文件原地非原子覆写，触发撕裂写快照。
        if (_mutation == UploadStorageMutation.InPlaceNonAtomicMetaWrite &&
            path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            var finalPath = path[..^4];
            _inner.WriteInPlaceNonAtomic(finalPath, bytes);
            return;
        }

        _inner.WriteThroughFile(path, bytes);
    }

    public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes) =>
        _inner.WriteInPlaceNonAtomic(path, bytes);

    public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite)
    {
        if (_mutation == UploadStorageMutation.InPlaceNonAtomicMetaWrite &&
            sourcePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
            !_inner.FileExists(sourcePath))
        {
            return;
        }

        _inner.MoveFileWriteThrough(sourcePath, destinationPath, overwrite);

        // 故障变异 2（PersistMetaBeforeDataWrite）：在 meta.json 原子替换落盘之后才将此前暂存的分块数据刷入底层流，颠倒数据与元数据的落盘先后顺序。
        if (_mutation == UploadStorageMutation.PersistMetaBeforeDataWrite &&
            _deferredWrites.Count > 0 &&
            string.Equals(Path.GetFileName(destinationPath), "meta.json", StringComparison.OrdinalIgnoreCase))
        {
            FlushDeferredWrites();
        }
    }

    public long GetAvailableFreeSpace(string rootPath) => _inner.GetAvailableFreeSpace(rootPath);

    public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0)
    {
        var innerStream = _inner.OpenOrCreateDataStream(path, preallocationSize);
        // 故障变异 1（OmitDataFlushBeforeMeta）通过 OmitFlushWriteStream 吞掉 FlushToDiskAsync 屏障，使分块数据滞留于未持久化挂起队列。
        return _mutation switch
        {
            UploadStorageMutation.OmitDataFlushBeforeMeta => new OmitFlushWriteStream(innerStream),
            UploadStorageMutation.PersistMetaBeforeDataWrite => new DeferredWriteStream(this, innerStream),
            _ => innerStream
        };
    }

    public Stream OpenReadStream(string path) => _inner.OpenReadStream(path);

    public void TryWriteMarkOfTheWeb(string destinationPath) => _inner.TryWriteMarkOfTheWeb(destinationPath);

    private void FlushDeferredWrites()
    {
        var pending = new List<DeferredWrite>(_deferredWrites);
        _deferredWrites.Clear();

        var touchedStreams = new List<IStorageWriteStream>();
        foreach (var write in pending)
        {
            write.InnerStream.Seek(write.Offset);
            write.InnerStream.WriteAsync(write.Data, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (!touchedStreams.Contains(write.InnerStream))
            {
                touchedStreams.Add(write.InnerStream);
            }
        }

        foreach (var stream in touchedStreams)
        {
            stream.FlushToDiskAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
    }

    private void DropDeferredWrites(IStorageWriteStream innerStream) =>
        _deferredWrites.RemoveAll(item => ReferenceEquals(item.InnerStream, innerStream));

    private sealed record DeferredWrite(IStorageWriteStream InnerStream, long Offset, byte[] Data);

    private sealed class OmitFlushWriteStream : IStorageWriteStream
    {
        private readonly IStorageWriteStream _inner;

        public OmitFlushWriteStream(IStorageWriteStream inner) => _inner = inner;

        public void Seek(long offset) => _inner.Seek(offset);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, cancellationToken);

        public void SetLength(long length) => _inner.SetLength(length);

        public ValueTask FlushToDiskAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public void Dispose() => _inner.Dispose();
    }

    private sealed class DeferredWriteStream : IStorageWriteStream
    {
        private readonly MutatingStorageFileSystem _owner;
        private readonly IStorageWriteStream _inner;
        private long _position;

        public DeferredWriteStream(MutatingStorageFileSystem owner, IStorageWriteStream inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public void Seek(long offset) => _position = offset;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!buffer.IsEmpty)
            {
                _owner._deferredWrites.Add(new DeferredWrite(_inner, _position, buffer.ToArray()));
                _position += buffer.Length;
            }

            return ValueTask.CompletedTask;
        }

        public void SetLength(long length)
        {
            _owner.DropDeferredWrites(_inner);
            _position = Math.Min(_position, length);
            _inner.SetLength(length);
        }

        public ValueTask FlushToDiskAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public void Dispose()
        {
            _owner.DropDeferredWrites(_inner);
            _inner.Dispose();
        }
    }
}

/// <summary>
/// 受操作系统持久化屏障模型（参考 ALICE 文件系统崩溃一致性分析方法）启发的确定性内存崩溃模拟文件系统。
/// 显式分离“已落盘稳定映像（_files）”与“尚在页缓存中未跨越 FlushToDiskAsync 屏障的挂起写入（_pending）”，
/// 在每次写透、原子重命名、原地非原子覆写与流刷盘前后自动克隆分叉出断电中间态快照（含乱序落盘与 4KB 扇区撕裂写）。
/// </summary>
public sealed class SimulatedCrashFileSystem : IStorageFileSystem
{
    private const int CrashHeadBytes = 4096;

    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingWrite> _pending = new();
    private readonly List<SimulatedCrashFileSystem> _snapshots = new();
    private long _nextStreamId;

    public int FlushCount { get; private set; }

    public List<SimulatedCrashFileSystem> DrainSnapshots()
    {
        var snapshots = new List<SimulatedCrashFileSystem>(_snapshots);
        _snapshots.Clear();
        return snapshots;
    }

    public SimulatedCrashFileSystem Clone()
    {
        var clone = new SimulatedCrashFileSystem();
        foreach (var (path, content) in _files)
        {
            clone._files[path] = (byte[])content.Clone();
        }

        foreach (var directory in _directories)
        {
            clone._directories.Add(directory);
        }

        return clone;
    }

    public IEnumerable<byte[]> EnumerateFileContents(string directory)
    {
        var normalized = TrimDirectory(directory);
        return _files
            .Where(entry => string.Equals(Path.GetDirectoryName(entry.Key), normalized, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .ToList();
    }

    public void CreateDirectory(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current) && _directories.Add(current))
        {
            current = Path.GetDirectoryName(current);
        }
    }

    public IEnumerable<string> EnumerateDirectories(string path)
    {
        var normalized = TrimDirectory(path);
        return _directories
            .Where(directory => string.Equals(Path.GetDirectoryName(directory), normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        var normalized = TrimDirectory(path);
        var prefix = normalized + Path.DirectorySeparatorChar;
        _directories.Remove(normalized);
        foreach (var file in _files.Keys
                     .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            _files.Remove(file);
        }

        foreach (var directory in _directories
                     .Where(entry => entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            _directories.Remove(directory);
        }
    }

    public bool FileExists(string path) => _files.ContainsKey(path);

    public long GetFileLength(string path) =>
        _files.TryGetValue(path, out var content) ? content.Length : throw new FileNotFoundException("File not found.", path);

    public byte[] ReadAllBytes(string path) => (byte[])_files[path].Clone();

    public void DeleteFile(string path)
    {
        _files.Remove(path);
        _pending.RemoveAll(pending => string.Equals(pending.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    public void WriteThroughFile(string path, ReadOnlySpan<byte> bytes)
    {
        CaptureSnapshots(landsData: false);
        EnsureParentDirectory(path);
        _files[path] = bytes.ToArray();
        CaptureSnapshots(landsData: true);
    }

    public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        CaptureSnapshots(landsData: false);
        EnsureParentDirectory(path);
        _files[path] = bytes.ToArray();
        CaptureSnapshots(landsData: true);

        if (bytes.Length > 1)
        {
            var torn = Clone();
            torn._files[path] = bytes[..(bytes.Length / 2)].ToArray();
            _snapshots.Add(torn);
        }
    }

    public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite)
    {
        if (!_files.TryGetValue(sourcePath, out var content))
        {
            throw new FileNotFoundException("Source file not found.", sourcePath);
        }

        if (!overwrite && _files.ContainsKey(destinationPath))
        {
            throw new IOException("Destination file already exists.");
        }

        CaptureSnapshots(landsData: false);
        EnsureParentDirectory(destinationPath);
        _files[destinationPath] = content;
        _files.Remove(sourcePath);
        _pending.RemoveAll(pending => string.Equals(pending.Path, sourcePath, StringComparison.OrdinalIgnoreCase));
        CaptureSnapshots(landsData: true);
    }

    public long GetAvailableFreeSpace(string rootPath) => long.MaxValue;

    public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0)
    {
        EnsureParentDirectory(path);
        if (!_files.ContainsKey(path))
        {
            _files[path] = Array.Empty<byte>();
        }

        return new SimulatedWriteStream(this, path, ++_nextStreamId);
    }

    public Stream OpenReadStream(string path) => new MemoryStream(ReadAllBytes(path), writable: false);

    public void TryWriteMarkOfTheWeb(string destinationPath)
    {
    }

    private void CaptureSnapshots(bool landsData)
    {
        _snapshots.Add(Clone());
        if (landsData)
        {
            CapturePendingSnapshots();
        }
    }

    // 对尚未执行 FlushToDiskAsync 的页缓存挂起写入（_pending）构造非确定性断电落盘快照：
    // 覆盖“仅文件首 4KB 块落地”、“多笔挂起写入乱序重排（仅首笔落地或仅末笔落地）”以及“单笔大块写入仅前 4KB 扇区撕裂落地”四类典型内核刷页崩溃现场。
    private void CapturePendingSnapshots()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        var head = Clone();
        foreach (var pending in _pending)
        {
            var available = CrashHeadBytes - pending.Offset;
            if (available <= 0)
            {
                continue;
            }

            var take = (int)Math.Min(pending.Data.Length, available);
            head.ApplyToFiles(pending.Path, pending.Offset, pending.Data.AsSpan(0, take));
        }

        _snapshots.Add(head);

        if (_pending.Count >= 2)
        {
            var firstOnly = Clone();
            var first = _pending[0];
            firstOnly.ApplyToFiles(first.Path, first.Offset, first.Data);
            _snapshots.Add(firstOnly);

            var lastOnly = Clone();
            var last = _pending[^1];
            lastOnly.ApplyToFiles(last.Path, last.Offset, last.Data);
            _snapshots.Add(lastOnly);
        }

        foreach (var pending in _pending)
        {
            if (pending.Data.Length > CrashHeadBytes)
            {
                var tornSector = Clone();
                tornSector.ApplyToFiles(pending.Path, pending.Offset, pending.Data.AsSpan(0, CrashHeadBytes));
                _snapshots.Add(tornSector);
            }
        }
    }

    private void EnsureParentDirectory(string path)
    {
        if (Path.GetDirectoryName(path) is { } parent)
        {
            CreateDirectory(parent);
        }
    }

    private void ApplyToFiles(string path, long offset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        _files.TryGetValue(path, out var existing);
        var content = existing ?? Array.Empty<byte>();
        var end = (int)(offset + data.Length);
        if (end > content.Length)
        {
            Array.Resize(ref content, end);
        }

        data.CopyTo(content.AsSpan((int)offset));
        _files[path] = content;
    }

    private void SetLengthCore(string path, long length)
    {
        _files.TryGetValue(path, out var existing);
        var content = existing ?? Array.Empty<byte>();
        Array.Resize(ref content, (int)length);
        _files[path] = content;
    }

    private void FlushStream(long streamId)
    {
        _snapshots.Add(Clone());
        CapturePendingSnapshots();

        foreach (var pending in _pending)
        {
            if (pending.StreamId == streamId)
            {
                ApplyToFiles(pending.Path, pending.Offset, pending.Data);
            }
        }

        _pending.RemoveAll(pending => pending.StreamId == streamId);
        FlushCount++;
        _snapshots.Add(Clone());
    }

    private void DropPending(long streamId) => _pending.RemoveAll(pending => pending.StreamId == streamId);

    private static string TrimDirectory(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed record PendingWrite(long StreamId, string Path, long Offset, byte[] Data);

    private sealed class SimulatedWriteStream : IStorageWriteStream
    {
        private readonly SimulatedCrashFileSystem _fileSystem;
        private readonly string _path;
        private readonly long _streamId;
        private long _position;

        public SimulatedWriteStream(SimulatedCrashFileSystem fileSystem, string path, long streamId)
        {
            _fileSystem = fileSystem;
            _path = path;
            _streamId = streamId;
        }

        public void Seek(long offset) => _position = offset;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!buffer.IsEmpty)
            {
                _fileSystem._pending.Add(new PendingWrite(_streamId, _path, _position, buffer.ToArray()));
                _position += buffer.Length;
            }

            return ValueTask.CompletedTask;
        }

        public void SetLength(long length)
        {
            _fileSystem.SetLengthCore(_path, length);
            _fileSystem.DropPending(_streamId);
        }

        public ValueTask FlushToDiskAsync(CancellationToken cancellationToken)
        {
            _fileSystem.FlushStream(_streamId);
            return ValueTask.CompletedTask;
        }

        public void Dispose() => _fileSystem.DropPending(_streamId);
    }
}

/// <summary>
/// 上传存储引擎持久化屏障崩溃一致性快照枚举验证器（覆盖 4 类典型重排/撕裂快照模式，非任意扇区级全空间穷举）。
/// 驱动上传工作负载并对底层 SimulatedCrashFileSystem 捕获的每一个持久化屏障边界崩溃快照执行三级验证：
/// 1. 原始磁盘快照不变式检查（meta.json 声明的 committedOffset 不得超前于磁盘真实有效数据）；
/// 2. 挂载新 UploadStore 执行崩溃恢复，验证已获持久化确认的偏移永不回退、已完成文件必存在于收件箱且字节精确匹配、接收中文件必与已提交前缀一致；
/// 3. 对恢复后的磁盘状态再次克隆并执行第二次崩溃恢复，确保恢复流程本身在断电重入下具备严格幂等性。
/// </summary>
public static class CrashStateEnumerator
{
    /// <summary>
    /// 驱动“创建会话 → 逐块上传 → 完成校验并移入收件箱”完整工作负载，枚举并审计指定故障变异与刷盘批处理间隔下的全部崩溃快照。
    /// </summary>
    public static async Task<CrashEnumerationReport> VerifyWorkloadAsync(byte[] payload,
        UploadStorageMutation mutation = UploadStorageMutation.None, int commitIntervalChunks = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var baseRoot = Path.Combine(Path.GetTempPath(), "hc-crashenum-" + Guid.NewGuid().ToString("N"));
        var simRoot = Path.Combine(baseRoot, "store");
        var simInbox = Path.Combine(baseRoot, "inbox");
        var fileSystem = new SimulatedCrashFileSystem();
        IStorageFileSystem storeFileSystem = mutation == UploadStorageMutation.None
            ? fileSystem
            : new MutatingStorageFileSystem(fileSystem, mutation);
        var violations = new List<string>();
        var checkedStates = 0;
        var durableAckedOffset = 0L;
        var uploadId = string.Empty;

        async Task EvaluateAsync(IEnumerable<SimulatedCrashFileSystem> snapshots, long durableAck, bool completedAck)
        {
            foreach (var snapshot in snapshots)
            {
                checkedStates++;
                if (!InspectRawSnapshot(snapshot, simRoot, simInbox, uploadId, payload, checkedStates, violations))
                {
                    continue;
                }

                UploadStatus? status = null;
                try
                {
                    using var recovered = new UploadStore(simRoot, simInbox, commitIntervalChunks, fileSystem: snapshot);
                    status = await recovered.GetAsync(uploadId, cancellationToken);
                }
                catch (UploadException error) when (error.StatusCode == 404)
                {
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    violations.Add($"state {checkedStates}: recovery threw {error.GetType().Name}");
                    continue;
                }

                if (status is null)
                {
                    if (durableAck > 0 || completedAck)
                    {
                        violations.Add($"state {checkedStates}: durably acknowledged upload disappeared after crash");
                    }

                    await VerifySecondRecoveryAsync(snapshot.Clone(), simRoot, simInbox, commitIntervalChunks,
                        uploadId, expectedStatus: null, checkedStates, violations, cancellationToken);
                    continue;
                }

                if (status.State == "completed")
                {
                    var inboxHasPayload = snapshot.EnumerateFileContents(simInbox)
                        .Any(content => content.AsSpan().SequenceEqual(payload));
                    if (!inboxHasPayload)
                    {
                        violations.Add($"state {checkedStates}: completed upload has no matching inbox file");
                    }
                }
                else if (status.State == "receiving")
                {
                    var dataPath = Path.Combine(simRoot, "uploads", uploadId, "data.part");
                    var committed = status.CommittedOffset;
                    var consistent = committed >= 0 && committed <= payload.Length &&
                                     snapshot.FileExists(dataPath) &&
                                     snapshot.GetFileLength(dataPath) == committed &&
                                     snapshot.ReadAllBytes(dataPath).AsSpan(0, (int)committed)
                                         .SequenceEqual(payload.AsSpan(0, (int)committed));
                    if (!consistent)
                    {
                        violations.Add($"state {checkedStates}: receiving upload has inconsistent data.part at {committed}");
                    }
                }

                if (durableAck > 0 || completedAck)
                {
                    if (status.State == "failed")
                    {
                        violations.Add($"state {checkedStates}: durably acknowledged upload was marked failed");
                    }
                    else if (status.State != "completed" && status.CommittedOffset < durableAck)
                    {
                        violations.Add($"state {checkedStates}: committed offset regressed to {status.CommittedOffset} < {durableAck}");
                    }
                }

                await VerifySecondRecoveryAsync(snapshot.Clone(), simRoot, simInbox, commitIntervalChunks,
                    uploadId, status, checkedStates, violations, cancellationToken);
            }
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var store = new UploadStore(simRoot, simInbox, commitIntervalChunks, fileSystem: storeFileSystem);
        var created = await store.CreateAsync(NewRequestId(), "payload.bin", payload.Length, sha256, cancellationToken);
        uploadId = created.Status.UploadId;
        await EvaluateAsync(fileSystem.DrainSnapshots(), 0, completedAck: false);

        for (long offset = 0; offset < payload.Length;)
        {
            var length = (int)Math.Min(created.Status.ChunkSize, payload.Length - offset);
            using var body = new MemoryStream(payload, (int)offset, length, writable: false);
            var flushesBefore = fileSystem.FlushCount;
            var status = await store.PutChunkAsync(uploadId, offset, length, body, cancellationToken);
            await EvaluateAsync(fileSystem.DrainSnapshots(), durableAckedOffset, completedAck: false);
            if (fileSystem.FlushCount > flushesBefore)
            {
                durableAckedOffset = Math.Max(durableAckedOffset, status.CommittedOffset);
            }

            offset += length;
        }

        await store.CompleteAsync(uploadId, cancellationToken);
        await EvaluateAsync(fileSystem.DrainSnapshots(), durableAckedOffset, completedAck: false);
        await EvaluateAsync(new[] { fileSystem.Clone() }, durableAckedOffset, completedAck: true);

        return new CrashEnumerationReport(checkedStates, violations.Count, violations);
    }

    /// <summary>
    /// 枚举并验证“首块刷盘 -> 从崩溃快照恢复并续传第二块 -> 取消上传”路径下的全部崩溃快照一致性。
    /// </summary>
    public static async Task<CrashEnumerationReport> VerifyCancelAndResumeWorkloadAsync(byte[] payload,
        int commitIntervalChunks = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var baseRoot = Path.Combine(Path.GetTempPath(), "hc-crashcancel-" + Guid.NewGuid().ToString("N"));
        var simRoot = Path.Combine(baseRoot, "store");
        var simInbox = Path.Combine(baseRoot, "inbox");
        var fileSystem = new SimulatedCrashFileSystem();
        var violations = new List<string>();
        var checkedStates = 0;
        var durableAckedOffset = 0L;
        var uploadId = string.Empty;

        async Task EvaluatePhaseAsync(IEnumerable<SimulatedCrashFileSystem> snapshots, long durableAck,
            bool cancelPhase, bool cancelCompleted)
        {
            var dataPath = Path.Combine(simRoot, "uploads", uploadId, "data.part");
            foreach (var snapshot in snapshots)
            {
                checkedStates++;
                if (!InspectRawSnapshot(snapshot, simRoot, simInbox, uploadId, payload, checkedStates, violations))
                {
                    continue;
                }

                if (cancelCompleted && snapshot.FileExists(dataPath))
                {
                    violations.Add($"state {checkedStates}: cancelled upload retained data.part after CancelAsync returned");
                }

                if (snapshot.EnumerateFileContents(simInbox).Any())
                {
                    violations.Add($"state {checkedStates}: cancelled workload leaked file into inbox");
                }

                UploadStatus? status = null;
                try
                {
                    using var recovered = new UploadStore(simRoot, simInbox, commitIntervalChunks, fileSystem: snapshot);
                    status = await recovered.GetAsync(uploadId, cancellationToken);
                }
                catch (UploadException error) when (error.StatusCode == 404)
                {
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    violations.Add($"state {checkedStates}: recovery threw {error.GetType().Name}");
                    continue;
                }

                if (status is null)
                {
                    if (durableAck > 0 || cancelCompleted)
                    {
                        violations.Add($"state {checkedStates}: acknowledged upload disappeared after crash");
                    }

                    await VerifySecondRecoveryAsync(snapshot.Clone(), simRoot, simInbox, commitIntervalChunks,
                        uploadId, expectedStatus: null, checkedStates, violations, cancellationToken);
                    continue;
                }

                if (status.State == "completed")
                {
                    violations.Add($"state {checkedStates}: uncompleted/cancelled upload recovered as completed");
                }
                else if (status.State == "failed")
                {
                    violations.Add($"state {checkedStates}: upload unexpectedly recovered as failed");
                }
                else if (status.State == "receiving")
                {
                    if (cancelCompleted)
                    {
                        violations.Add($"state {checkedStates}: upload remained receiving after CancelAsync returned");
                    }

                    var committed = status.CommittedOffset;
                    var consistent = committed >= durableAck && committed <= payload.Length &&
                                     snapshot.FileExists(dataPath) &&
                                     snapshot.GetFileLength(dataPath) == committed &&
                                     snapshot.ReadAllBytes(dataPath).AsSpan(0, (int)committed)
                                         .SequenceEqual(payload.AsSpan(0, (int)committed));
                    if (!consistent)
                    {
                        violations.Add($"state {checkedStates}: receiving upload inconsistent at offset {committed} (durableAck={durableAck})");
                    }
                }
                else if (status.State == "cancelled")
                {
                    if (!cancelPhase)
                    {
                        violations.Add($"state {checkedStates}: upload recovered as cancelled before CancelAsync started");
                    }

                    if (snapshot.FileExists(dataPath))
                    {
                        violations.Add($"state {checkedStates}: recovered cancelled upload still has data.part");
                    }
                }
                else
                {
                    violations.Add($"state {checkedStates}: unexpected upload state '{status.State}'");
                }

                await VerifySecondRecoveryAsync(snapshot.Clone(), simRoot, simInbox, commitIntervalChunks,
                    uploadId, status, checkedStates, violations, cancellationToken);
            }
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        int chunkSize;
        using (var initialStore = new UploadStore(simRoot, simInbox, commitIntervalChunks, fileSystem: fileSystem))
        {
            var created = await initialStore.CreateAsync(NewRequestId(), "cancel-resume.bin", payload.Length, sha256,
                cancellationToken);
            uploadId = created.Status.UploadId;
            chunkSize = created.Status.ChunkSize;
            if (payload.Length <= chunkSize)
            {
                throw new ArgumentOutOfRangeException(nameof(payload),
                    "Payload must span at least two chunks to verify resume and cancel.");
            }

            await EvaluatePhaseAsync(fileSystem.DrainSnapshots(), durableAckedOffset, cancelPhase: false,
                cancelCompleted: false);

            var initialChunksToWrite = payload.Length > (long)chunkSize * commitIntervalChunks
                ? Math.Clamp(commitIntervalChunks, 1, 64)
                : 1;
            var offset = 0L;
            for (var chunkIndex = 0; chunkIndex < initialChunksToWrite; chunkIndex++)
            {
                var length = (int)Math.Min(chunkSize, payload.Length - offset);
                using var body = new MemoryStream(payload, (int)offset, length, writable: false);
                var flushesBefore = fileSystem.FlushCount;
                var chunkStatus = await initialStore.PutChunkAsync(uploadId, offset, length, body, cancellationToken);
                await EvaluatePhaseAsync(fileSystem.DrainSnapshots(), durableAckedOffset, cancelPhase: false,
                    cancelCompleted: false);
                if (fileSystem.FlushCount > flushesBefore)
                {
                    durableAckedOffset = Math.Max(durableAckedOffset, chunkStatus.CommittedOffset);
                }

                offset += length;
            }
        }

        var resumedFileSystem = fileSystem.Clone();
        using var resumedStore = new UploadStore(simRoot, simInbox, commitIntervalChunks, fileSystem: resumedFileSystem);
        await EvaluatePhaseAsync(resumedFileSystem.DrainSnapshots(), durableAckedOffset, cancelPhase: false,
            cancelCompleted: false);

        var resumedStatus = await resumedStore.GetAsync(uploadId, cancellationToken);
        if (resumedStatus.State != "receiving" || resumedStatus.CommittedOffset < durableAckedOffset)
        {
            violations.Add(
                $"resume check: expected receiving at >= {durableAckedOffset}, got ({resumedStatus.State}, {resumedStatus.CommittedOffset})");
        }
        else
        {
            var offset = resumedStatus.CommittedOffset;
            var targetChunks = offset == 0 ? 2 : 1;
            for (var index = 0; index < targetChunks && offset < payload.Length; index++)
            {
                var length = (int)Math.Min(chunkSize, payload.Length - offset);
                using var body = new MemoryStream(payload, (int)offset, length, writable: false);
                var flushesBefore = resumedFileSystem.FlushCount;
                var nextStatus = await resumedStore.PutChunkAsync(uploadId, offset, length, body, cancellationToken);
                await EvaluatePhaseAsync(resumedFileSystem.DrainSnapshots(), durableAckedOffset, cancelPhase: false,
                    cancelCompleted: false);
                if (resumedFileSystem.FlushCount > flushesBefore)
                {
                    durableAckedOffset = Math.Max(durableAckedOffset, nextStatus.CommittedOffset);
                }

                offset += length;
            }

            var cancelled = await resumedStore.CancelAsync(uploadId, cancellationToken);
            if (cancelled.State != "cancelled")
            {
                violations.Add($"cancel result: expected cancelled, got {cancelled.State}");
            }

            await EvaluatePhaseAsync(resumedFileSystem.DrainSnapshots(), durableAckedOffset, cancelPhase: true,
                cancelCompleted: false);
            await EvaluatePhaseAsync(new[] { resumedFileSystem.Clone() }, durableAckedOffset, cancelPhase: true,
                cancelCompleted: true);
        }

        return new CrashEnumerationReport(checkedStates, violations.Count, violations);
    }

    // 二次崩溃恢复幂等性审计：模拟进程在刚执行完一次启动恢复后立即再次断电重启，验证恢复结果不会发生状态退化、偏移回滚或幽灵复活。
    private static async Task VerifySecondRecoveryAsync(SimulatedCrashFileSystem secondSnapshot, string simRoot,
        string simInbox, int commitIntervalChunks, string uploadId, UploadStatus? expectedStatus, int stateIndex,
        List<string> violations, CancellationToken cancellationToken)
    {
        UploadStatus? secondStatus = null;
        try
        {
            using var secondRecovered = new UploadStore(simRoot, simInbox, commitIntervalChunks,
                fileSystem: secondSnapshot);
            secondStatus = await secondRecovered.GetAsync(uploadId, cancellationToken);
        }
        catch (UploadException error) when (error.StatusCode == 404)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            violations.Add($"state {stateIndex}: second recovery threw {error.GetType().Name}");
            return;
        }

        if (expectedStatus is null)
        {
            if (secondStatus is not null)
            {
                violations.Add($"state {stateIndex}: second recovery resurrected missing upload in state {secondStatus.State}");
            }

            return;
        }

        if (secondStatus is null)
        {
            violations.Add($"state {stateIndex}: second recovery lost upload that was in state {expectedStatus.State}");
            return;
        }

        if (secondStatus.State != expectedStatus.State ||
            secondStatus.CommittedOffset < expectedStatus.CommittedOffset ||
            secondStatus.FileName != expectedStatus.FileName)
        {
            violations.Add(
                $"state {stateIndex}: second recovery regressed ({expectedStatus.State}, {expectedStatus.CommittedOffset}) to ({secondStatus.State}, {secondStatus.CommittedOffset})");
        }
    }

    // 原始磁盘快照前置审计（在 UploadStore.Recover 介入修复之前检查）：
    // 若磁盘上可读的 meta.json 声称处于 receiving 且 committedOffset 大于 0，则 data.part（或已移入收件箱的目标文件）必须已经包含匹配的完整前缀字节，
    // 用于直接捕获“未刷数据即写元数据”或“先持久化元数据后落盘数据”的持久化顺序违规。
    private static bool InspectRawSnapshot(SimulatedCrashFileSystem snapshot, string simRoot, string simInbox,
        string uploadId, byte[] payload, int stateIndex, List<string> violations)
    {
        var directory = Path.Combine(simRoot, "uploads", uploadId);
        var metaPath = Path.Combine(directory, "meta.json");
        if (!snapshot.FileExists(metaPath))
        {
            return true;
        }

        long committedOffset;
        string state;
        try
        {
            using var document = JsonDocument.Parse(snapshot.ReadAllBytes(metaPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("state", out var stateElement) ||
                !root.TryGetProperty("committedOffset", out var offsetElement))
            {
                return true;
            }

            state = stateElement.GetString() ?? string.Empty;
            committedOffset = offsetElement.GetInt64();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return true;
        }

        if (state != "receiving" || committedOffset <= 0 || committedOffset > payload.Length)
        {
            return true;
        }

        var dataPath = Path.Combine(directory, "data.part");
        if (snapshot.FileExists(dataPath) &&
            snapshot.GetFileLength(dataPath) >= committedOffset &&
            snapshot.ReadAllBytes(dataPath).AsSpan(0, (int)committedOffset)
                .SequenceEqual(payload.AsSpan(0, (int)committedOffset)))
        {
            return true;
        }

        if (committedOffset == payload.Length)
        {
            var relocated = snapshot.EnumerateFileContents(simInbox)
                .Any(content => content.AsSpan().SequenceEqual(payload));
            if (relocated)
            {
                return true;
            }
        }

        violations.Add($"state {stateIndex}: metadata claims committed offset {committedOffset} before matching data landed");
        return false;
    }

    private static string NewRequestId()
    {
        while (true)
        {
            var candidate = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (candidate[^1] is 'A' or 'Q' or 'g' or 'w')
            {
                return candidate;
            }
        }
    }
}
