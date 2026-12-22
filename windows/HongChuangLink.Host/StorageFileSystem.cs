using System.Runtime.InteropServices;

namespace HongChuangLink.Host;

/// <summary>
/// 上传存储持久化故障变异模式，供外部故障注入装饰器模拟三类典型的文件系统持久化反模式，
/// 用于验证崩溃状态枚举器对顺序违规与非原子写入缺陷的检出能力。
/// </summary>
public enum UploadStorageMutation
{
    /// <summary>
    /// 标准生产持久化协议：数据流显式刷盘后再写透临时元数据并执行同卷写透原子替换。
    /// </summary>
    None = 0,

    /// <summary>
    /// 省略数据流刷盘屏障：模拟页缓存脏页尚未落盘即更新 committedOffset 元数据的持久化顺序缺陷。
    /// </summary>
    OmitDataFlushBeforeMeta = 1,

    /// <summary>
    /// 先落盘元数据后写入数据：模拟元数据提交偏移超前于实际文件数据写入的顺序反转缺陷。
    /// </summary>
    PersistMetaBeforeDataWrite = 2,

    /// <summary>
    /// 元数据原地非原子覆写：绕过写透临时文件加原子重命名流程，模拟断电时的元数据半截撕裂写。
    /// </summary>
    InPlaceNonAtomicMetaWrite = 3
}

/// <summary>
/// 可随机定位的分块文件写入流抽象，显式区分进入操作系统页缓存（Page Cache）的常规缓冲写入
/// 与跨越存储持久化屏障（Persistence Barrier）的物理介质刷盘操作。
/// </summary>
public interface IStorageWriteStream : IDisposable
{
    void Seek(long offset);

    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);

    void SetLength(long length);

    /// <summary>
    /// 执行显式持久化屏障，将用户态流缓冲区与内核页缓存脏页强制刷入底层非易失存储介质。
    /// </summary>
    ValueTask FlushToDiskAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 上传存储引擎的底层文件系统与持久化原语抽象层。
/// 将目录管理、写透落盘、同卷原子替换、预分配异步数据流与外部网络来源安全标记解耦，
/// 使生产环境的 Windows NTFS 物理卷实现与确定性内存崩溃模拟文件系统共享同一套上层状态机代码。
/// </summary>
public interface IStorageFileSystem
{
    void CreateDirectory(string path);

    IEnumerable<string> EnumerateDirectories(string path);

    void DeleteDirectory(string path, bool recursive);

    bool FileExists(string path);

    long GetFileLength(string path);

    byte[] ReadAllBytes(string path);

    void DeleteFile(string path);

    /// <summary>
    /// 以写透（Write-Through）并强制刷盘模式创建或覆盖文件，确保返回时完整内容已持久化至存储介质。
    /// </summary>
    void WriteThroughFile(string path, ReadOnlySpan<byte> bytes);

    /// <summary>
    /// 经由常规页缓存原地截断并非原子覆写文件，仅供故障变异对照实验模拟撕裂写场景。
    /// </summary>
    void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes);

    /// <summary>
    /// 执行带写透语义的同卷原子移动或替换，确保目录项重命名事务在返回前落盘。
    /// </summary>
    void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite);

    long GetAvailableFreeSpace(string rootPath);

    /// <summary>
    /// 打开或创建独占读写的异步数据流；首次创建大文件时可按声明长度预分配物理簇以减少磁盘碎片。
    /// </summary>
    IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0);

    Stream OpenReadStream(string path);

    /// <summary>
    /// 尽力为落盘至收件箱的外部传入文件写入网络来源安全标记（Mark of the Web）。
    /// </summary>
    void TryWriteMarkOfTheWeb(string destinationPath);
}

/// <summary>
/// 面向真实操作系统文件卷的生产级存储实现，封装 Windows 写透句柄、MoveFileExW 同卷写透原子替换
/// 与 NTFS Zone.Identifier 备用数据流写入原语。
/// </summary>
public sealed class PhysicalStorageFileSystem : IStorageFileSystem
{
    public static PhysicalStorageFileSystem Instance { get; } = new();

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public IEnumerable<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(path);

    public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);

    public bool FileExists(string path) => File.Exists(path);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);

    public void DeleteFile(string path) => File.Delete(path);

    public void WriteThroughFile(string path, ReadOnlySpan<byte> bytes)
    {
        // 同时启用 FileOptions.WriteThrough（Win32 FILE_FLAG_WRITE_THROUGH）与 Flush(true)（FlushFileBuffers），
        // 确保临时元数据绕过内核延迟写缓存并穿透磁盘控制器易失缓存直达稳定介质。
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
            FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(true);
    }

    public void WriteInPlaceNonAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }

    public void MoveFileWriteThrough(string sourcePath, string destinationPath, bool overwrite)
    {
        if (OperatingSystem.IsWindows())
        {
            // Win32 MoveFileExW 标志组合：0x1u = MOVEFILE_REPLACE_EXISTING，0x8u = MOVEFILE_WRITE_THROUGH。
            // 在同卷 NTFS 上以单一文件系统元数据事务原子替换目标文件，并阻塞至重命名日志落盘后才返回。
            var flags = (overwrite ? 0x1u : 0u) | 0x8u;
            if (!MoveFileExW(sourcePath, destinationPath, flags))
            {
                var error = Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()) as IOException
                    ?? new IOException("Failed to move the file.");
                throw error;
            }

            return;
        }

        File.Move(sourcePath, destinationPath, overwrite);
    }

    public long GetAvailableFreeSpace(string rootPath)
    {
        var drive = new DriveInfo(Path.GetPathRoot(rootPath) ?? rootPath);
        return drive.IsReady ? drive.AvailableFreeSpace : long.MaxValue;
    }

    public IStorageWriteStream OpenOrCreateDataStream(string path, long preallocationSize = 0)
    {
        // 数据流有意采用页缓存异步写入而非逐块 WriteThrough，由上层按批处理间隔调用 FlushToDiskAsync 集中刷盘以兼顾吞吐与崩溃一致性。
        // 1) 新建文件：使用 FileMode.CreateNew + PreallocationSize 原子创建（绝不截断已有数据）；
        // 2) 已存在的 0 字节占位文件：先以独占 FileShare.None 打开确认长度确实为 0，再通过 Windows SetFileInformationByHandle(FileAllocationInfo) 预分配，零 TOCTOU 截断风险。
        if (preallocationSize > 0)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    BufferSize = 65536,
                    Options = FileOptions.Asynchronous,
                    PreallocationSize = preallocationSize
                };
                return new StorageWriteStream(new FileStream(path, options));
            }
            catch (IOException)
            {
                // 文件已存在或其他 I/O 竞争：继续走独占 OpenOrCreate 分支，绝不使用 FileMode.Create 覆写。
            }
            catch (Exception error) when (error is ArgumentOutOfRangeException or NotSupportedException
                                           or UnauthorizedAccessException or ArgumentException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"Upload data stream preallocation failed for '{path}' ({preallocationSize} bytes): {error.Message}");
            }
        }

        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.Asynchronous);
        if (preallocationSize > 0 && OperatingSystem.IsWindows() && stream.Length == 0)
        {
            TryPreallocateWindowsAllocation(stream.SafeFileHandle, preallocationSize, path);
        }

        return new StorageWriteStream(stream);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileAllocationInfo
    {
        public long AllocationSize;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        int fileInformationClass,
        ref FileAllocationInfo fileInformation,
        uint dwBufferSize);

    private static void TryPreallocateWindowsAllocation(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, long preallocationSize, string path)
    {
        try
        {
            // FileAllocationInfo == 5：仅扩展 NTFS 物理分配簇，不改变逻辑 EOF。
            var info = new FileAllocationInfo { AllocationSize = preallocationSize };
            if (!SetFileInformationByHandle(handle, 5, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<FileAllocationInfo>()))
            {
                var win32Error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                System.Diagnostics.Trace.TraceWarning(
                    $"Windows allocation hint failed for '{path}' ({preallocationSize} bytes), Win32 error {win32Error}.");
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"Windows allocation hint threw for '{path}' ({preallocationSize} bytes): {error.Message}");
        }
    }

    public Stream OpenReadStream(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void TryWriteMarkOfTheWeb(string destinationPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            // 向 NTFS 备用数据流（ADS）:Zone.Identifier 写入 ZoneId=3（Internet 外部来源区域），
            // 使 Windows 资源管理器、SmartScreen 与沙箱应用对跨设备接收的文件启用外部不可信来源安全防护；非 NTFS 卷静默忽略。
            var content = "[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray();
            File.WriteAllBytes(destinationPath + ":Zone.Identifier", content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
        }
    }

#pragma warning disable SYSLIB1054
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);
#pragma warning restore SYSLIB1054

    private sealed class StorageWriteStream : IStorageWriteStream
    {
        private readonly FileStream _stream;

        public StorageWriteStream(FileStream stream) => _stream = stream;

        public void Seek(long offset) => _stream.Seek(offset, SeekOrigin.Begin);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            _stream.WriteAsync(buffer, cancellationToken);

        public void SetLength(long length) => _stream.SetLength(length);

        public async ValueTask FlushToDiskAsync(CancellationToken cancellationToken)
        {
            // 先排空托管 FileStream 用户态缓冲区，再触发 Flush(true) 调用操作系统 FlushFileBuffers 执行物理介质落盘。
            await _stream.FlushAsync(cancellationToken);
            _stream.Flush(true);
        }

        public void Dispose() => _stream.Dispose();
    }
}
