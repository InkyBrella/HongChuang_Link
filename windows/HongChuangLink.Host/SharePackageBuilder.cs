using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security;

namespace HongChuangLink.Host;

/// <summary>
/// 多文件与文件夹打包进度快照。
/// </summary>
public sealed record SharePackageProgress(long ProcessedBytes, long TotalBytes, string CurrentFile);

/// <summary>
/// 流式打包完成后的受控临时 ZIP 包元数据。
/// </summary>
public sealed record SharePackageResult(string ZipFilePath, int FileCount, long TotalSourceBytes);

/// <summary>
/// 将多文件、文件夹或混合选择流式打包为无压缩 ZIP 临时文件（输出至受控私有临时目录），
/// 以复用现有 Windows → HarmonyOS 单文件分块反向分享协议。
/// 安全边界：跳过符号链接与重解析点；所有 ZIP 条目严格采用正斜杠相对路径并拒绝 ".."、盘符或绝对路径；
/// 同级重名条目自动追加 (1)/(2) 去重；总大小上限为 <see cref="ShareStore.MaxFileSize"/>；取消或异常时删除半成品。
/// </summary>
public static class SharePackageBuilder
{
    private const int CopyBufferSize = 1024 * 1024;
    private const int MaxFileNamePrefixLength = 64;
    private const int DiskFullWin32HResult = unchecked((int)0x80070070);
    private const int DiskFullAlternateHResult = unchecked((int)0x80070027);

    private static readonly TimeSpan DefaultOrphanMaxAge = TimeSpan.FromHours(24);
    private static readonly ConcurrentDictionary<string, int> ActivePackageRefCounts =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// 临时外发 ZIP 包的受控私有输出目录。
    /// </summary>
    public static string OutgoingSharesDirectory { get; } =
        Path.Combine(Path.GetTempPath(), "HongChuangLink", "OutgoingShares");

    /// <summary>
    /// 判断输入路径列表是否仅包含一个存在的普通文件（非目录、非符号链接/重解析点），
    /// 供调用方直接走单文件零拷贝发布路径。
    /// </summary>
    public static bool IsSingleRegularFile(IReadOnlyList<string> sourcePaths, out string filePath)
    {
        filePath = string.Empty;
        if (sourcePaths is null || sourcePaths.Count != 1)
        {
            return false;
        }

        var rawPath = sourcePaths[0];
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(rawPath);
            info.Refresh();
            if (!info.Exists ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                info.LinkTarget is not null)
            {
                return false;
            }

            filePath = info.FullName;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 流式将多文件、文件夹或二者混合打包为无压缩 ZIP 临时文件。
    /// </summary>
    public static async Task<SharePackageResult> BuildZipAsync(
        IReadOnlyList<string> sourcePaths,
        IProgress<(long ProcessedBytes, long TotalBytes, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count == 0)
        {
            throw EmptyPackage("未选择任何文件或文件夹。");
        }

        var plan = CollectPackageEntries(sourcePaths, cancellationToken);
        if (plan.Entries.Count == 0)
        {
            throw EmptyPackage("所选路径中没有可分享的有效文件（空文件夹或符号链接已跳过）。");
        }

        if (plan.TotalSourceBytes > ShareStore.MaxFileSize)
        {
            throw FileTooLarge();
        }

        Directory.CreateDirectory(OutgoingSharesDirectory);
        var zipBaseName = BuildOutputFileName(plan);
        var (zipPath, outputStream) = CreateUniqueOutputStream(OutgoingSharesDirectory, zipBaseName);
        var completed = false;
        try
        {
            var processedBytes = 0L;
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                progress?.Report((0, plan.TotalSourceBytes, plan.Entries[0].EntryPath));

                using (var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (var entry in plan.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var zipEntry = archive.CreateEntry(entry.EntryPath, CompressionLevel.NoCompression);
                        ValidateZipEntryName(zipEntry.FullName);

                        using var entryStream = zipEntry.Open();
                        await using var sourceStream = OpenSafeReadStream(entry.FullPath);

                        if (sourceStream.Length == 0)
                        {
                            progress?.Report((processedBytes, plan.TotalSourceBytes, entry.EntryPath));
                            continue;
                        }

                        var entryBytesWritten = 0L;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length),
                                cancellationToken);
                            if (read == 0)
                            {
                                break;
                            }

                            entryBytesWritten = checked(entryBytesWritten + read);
                            processedBytes = checked(processedBytes + read);
                            if (processedBytes > ShareStore.MaxFileSize)
                            {
                                throw FileTooLarge();
                            }

                            await entryStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            progress?.Report((processedBytes, plan.TotalSourceBytes, entry.EntryPath));
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            // 校验最终 ZIP 容器尺寸未超出反向分享协议上限（含 ZIP 头与中央目录开销）。
            var zipInfo = new FileInfo(zipPath);
            zipInfo.Refresh();
            if (!zipInfo.Exists)
            {
                throw new ShareException(500, "package_failed", "临时打包文件未能成功落盘。");
            }

            if (zipInfo.Length > ShareStore.MaxFileSize)
            {
                throw FileTooLarge();
            }

            completed = true;
            return new SharePackageResult(zipPath, plan.Entries.Count, plan.TotalSourceBytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ShareException)
        {
            throw;
        }
        catch (IOException error) when (error.HResult == DiskFullWin32HResult ||
                                        error.HResult == DiskFullAlternateHResult)
        {
            throw new ShareException(507, "insufficient_storage", "临时目录磁盘空间不足，无法完成打包。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException or OverflowException)
        {
            throw new ShareException(400, "package_failed", $"打包所选文件失败：{error.Message}");
        }
        finally
        {
            outputStream.Dispose();
            if (!completed)
            {
                TryDeleteTempFile(zipPath);
            }
        }
    }

    /// <summary>
    /// 尽力清理受控 OutgoingShares 目录下超过指定时长（默认 24 小时）且非活动状态的残留孤儿 .zip 文件。
    /// </summary>
    public static void CleanupOrphanPackages(string? activeFilePath = null, TimeSpan? maxAge = null)
    {
        try
        {
            var directory = new DirectoryInfo(OutgoingSharesDirectory);
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            var threshold = maxAge ?? DefaultOrphanMaxAge;
            if (threshold < TimeSpan.Zero)
            {
                threshold = TimeSpan.Zero;
            }

            string? normalizedActive = null;
            if (!string.IsNullOrWhiteSpace(activeFilePath))
            {
                try
                {
                    normalizedActive = Path.GetFullPath(activeFilePath);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or
                    PathTooLongException or SecurityException)
                {
                    normalizedActive = null;
                }
            }

            var cutoffUtc = DateTime.UtcNow - threshold;
            foreach (var file in directory.EnumerateFiles("*.zip", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                        file.LinkTarget is not null)
                    {
                        continue;
                    }

                    var fullPath = file.FullName;
                    if (normalizedActive is not null &&
                        string.Equals(fullPath, normalizedActive, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ActivePackageRefCounts.ContainsKey(fullPath))
                    {
                        continue;
                    }

                    if (file.LastWriteTimeUtc <= cutoffUtc)
                    {
                        file.Delete();
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    ArgumentException or NotSupportedException or SecurityException)
                {
                    // 清理为尽力操作；文件被占用或无权限时静默跳过。
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
        }
    }

    /// <summary>
    /// 安全删除临时普通文件（拒绝目录与符号链接，吞掉所有 I/O 与权限异常）。
    /// </summary>
    public static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                info.LinkTarget is not null)
            {
                return;
            }

            info.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
        }
    }

    internal static void RegisterActivePackage(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var normalized = Path.GetFullPath(fullPath);
        ActivePackageRefCounts.AddOrUpdate(normalized, 1, static (_, count) => count + 1);
    }

    internal static void UnregisterActivePackage(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var normalized = Path.GetFullPath(fullPath);
        while (ActivePackageRefCounts.TryGetValue(normalized, out var current))
        {
            if (current <= 1)
            {
                if (ActivePackageRefCounts.TryRemove(new KeyValuePair<string, int>(normalized, current)))
                {
                    return;
                }
            }
            else if (ActivePackageRefCounts.TryUpdate(normalized, current - 1, current))
            {
                return;
            }
        }
    }

    private static PackagePlan CollectPackageEntries(IReadOnlyList<string> sourcePaths,
        CancellationToken cancellationToken)
    {
        var entries = new List<PackageEntry>();
        var usedFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedRootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalSourceBytes = 0L;
        var rootDirectoryCount = 0;
        var rootFileCount = 0;
        string? firstRootName = null;

        foreach (var rawPath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            FileAttributes attrs;
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
                attrs = File.GetAttributes(fullPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or SecurityException)
            {
                continue;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                var dirInfo = new DirectoryInfo(fullPath);
                if (!dirInfo.Exists || dirInfo.LinkTarget is not null)
                {
                    continue;
                }

                var rawRootName = string.IsNullOrWhiteSpace(dirInfo.Name) ? "folder" : dirInfo.Name;
                if (string.Equals(dirInfo.FullName, dirInfo.Root.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    rawRootName = rawRootName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':');
                    if (string.IsNullOrWhiteSpace(rawRootName))
                    {
                        rawRootName = "drive";
                    }
                }

                ValidatePathSegment(rawRootName);
                var rootEntryName = AllocateUniqueName(rawRootName, usedRootNames, isDirectory: true);
                usedFilePaths.Add(rootEntryName);
                rootDirectoryCount++;
                firstRootName ??= rawRootName;

                CollectDirectoryEntries(dirInfo, rootEntryName, entries, usedFilePaths, ref totalSourceBytes,
                    cancellationToken);
            }
            else
            {
                var fileInfo = new FileInfo(fullPath);
                if (!fileInfo.Exists || fileInfo.LinkTarget is not null)
                {
                    continue;
                }

                ValidatePathSegment(fileInfo.Name);
                var entryPath = AllocateUniqueFilePath(string.Empty, fileInfo.Name, usedFilePaths);
                usedRootNames.Add(entryPath);
                rootFileCount++;
                firstRootName ??= fileInfo.Name;

                totalSourceBytes = checked(totalSourceBytes + fileInfo.Length);
                if (totalSourceBytes > ShareStore.MaxFileSize)
                {
                    throw FileTooLarge();
                }

                entries.Add(new PackageEntry(fileInfo.FullName, entryPath, fileInfo.Length));
            }
        }

        return new PackagePlan(entries, totalSourceBytes, rootDirectoryCount, rootFileCount,
            firstRootName ?? (entries.Count > 0 ? Path.GetFileName(entries[0].EntryPath) : "share"));
    }

    private static void CollectDirectoryEntries(
        DirectoryInfo rootDir,
        string rootPrefix,
        List<PackageEntry> entries,
        HashSet<string> usedFilePaths,
        ref long totalSourceBytes,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((rootDir, rootPrefix));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentDir, prefix) = pending.Pop();

            IEnumerable<FileSystemInfo> children;
            try
            {
                children = currentDir.EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    IgnoreInaccessible = false,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new ShareException(400, "package_failed", $"无法读取目录：{error.Message}");
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 严禁跟随符号链接或目录联接（Junction / ReparsePoint），防止循环递归与目录越界逃逸。
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0 || child.LinkTarget is not null)
                {
                    continue;
                }

                ValidatePathSegment(child.Name);

                if (child is DirectoryInfo subDir)
                {
                    var subPrefix = $"{prefix}/{subDir.Name}";
                    ValidateZipEntryName(subPrefix);
                    pending.Push((subDir, subPrefix));
                }
                else if (child is FileInfo file)
                {
                    var entryPath = AllocateUniqueFilePath(prefix, file.Name, usedFilePaths);
                    totalSourceBytes = checked(totalSourceBytes + file.Length);
                    if (totalSourceBytes > ShareStore.MaxFileSize)
                    {
                        throw FileTooLarge();
                    }

                    entries.Add(new PackageEntry(file.FullName, entryPath, file.Length));
                }
            }
        }
    }

    private static FileStream OpenSafeReadStream(string fullPath)
    {
        var info = new FileInfo(fullPath);
        info.Refresh();
        if (!info.Exists ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            info.LinkTarget is not null)
        {
            throw new ShareException(400, "invalid_file", "打包期间源文件已移除或变为符号链接。");
        }

        return new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static (string ZipPath, FileStream Stream) CreateUniqueOutputStream(string directory, string baseFileName)
    {
        var stem = Path.GetFileNameWithoutExtension(baseFileName);
        var ext = Path.GetExtension(baseFileName);

        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var candidateName = attempt == 0 ? baseFileName : $"{stem}-{attempt + 1}{ext}";
            var candidatePath = Path.Combine(directory, candidateName);
            try
            {
                var stream = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 65536, FileOptions.Asynchronous);
                return (candidatePath, stream);
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // 同秒内并发打包产生同名冲突时自动追加序号重试，绝不覆盖既有临时包。
            }
        }

        var fallbackPath = Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
        var fallbackStream = new FileStream(fallbackPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.Asynchronous);
        return (fallbackPath, fallbackStream);
    }

    private static string BuildOutputFileName(PackagePlan plan)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        if (plan.RootDirectoryCount == 1 && plan.RootFileCount == 0)
        {
            var folderPrefix = SanitizeFileNameSegment(plan.FirstRootName);
            return $"{folderPrefix}-{timestamp}.zip";
        }

        var firstPrefix = SanitizeFileNameSegment(plan.FirstRootName);
        return $"{firstPrefix}等{plan.Entries.Count}个文件-{timestamp}.zip";
    }

    private static string SanitizeFileNameSegment(string name)
    {
        var chars = new char[name.Length];
        var length = 0;
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or ':' || Array.IndexOf(InvalidFileNameChars, ch) >= 0)
            {
                chars[length++] = '_';
            }
            else
            {
                chars[length++] = ch;
            }
        }

        var sanitized = new string(chars, 0, length).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
        {
            return "share";
        }

        if (sanitized.Length > MaxFileNamePrefixLength)
        {
            sanitized = sanitized[..MaxFileNamePrefixLength].TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return "share";
            }
        }

        var baseCheck = Path.GetFileNameWithoutExtension(sanitized);
        if (WindowsReservedNames.Contains(sanitized) || WindowsReservedNames.Contains(baseCheck))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    private static string AllocateUniqueFilePath(string dirPrefix, string fileName, HashSet<string> usedPaths)
    {
        var candidate = string.IsNullOrEmpty(dirPrefix) ? fileName : $"{dirPrefix}/{fileName}";
        ValidateZipEntryName(candidate);
        if (usedPaths.Add(candidate))
        {
            return candidate;
        }

        var (stem, extension) = SplitFileName(fileName);
        for (var index = 1; ; index++)
        {
            var dedupName = $"{stem} ({index}){extension}";
            var dedupPath = string.IsNullOrEmpty(dirPrefix) ? dedupName : $"{dirPrefix}/{dedupName}";
            ValidateZipEntryName(dedupPath);
            if (usedPaths.Add(dedupPath))
            {
                return dedupPath;
            }
        }
    }

    private static string AllocateUniqueName(string name, HashSet<string> usedNames, bool isDirectory)
    {
        if (usedNames.Add(name))
        {
            return name;
        }

        var (stem, extension) = isDirectory ? (name, string.Empty) : SplitFileName(name);
        for (var index = 1; ; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static (string Stem, string Extension) SplitFileName(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        // 类似 ".gitignore" 的点开头文件名视为无扩展名整体主干，避免生成 " (1).gitignore"。
        if (string.IsNullOrEmpty(stem))
        {
            return (fileName, string.Empty);
        }

        return (stem, extension);
    }

    private static void ValidatePathSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
            segment.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch)))
        {
            throw new ShareException(400, "invalid_file", "所选文件或目录包含非法路径段。");
        }
    }

    private static void ValidateZipEntryName(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath) ||
            entryPath.StartsWith('/') ||
            entryPath.Contains('\\') ||
            entryPath.Contains(':') ||
            entryPath.Any(char.IsControl))
        {
            throw new ShareException(400, "invalid_file", "生成的 ZIP 条目路径不符合安全规范。");
        }

        var segments = entryPath.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or "..")
            {
                throw new ShareException(400, "invalid_file", "生成的 ZIP 条目路径包含越界或空段。");
            }
        }
    }

    private static ShareException EmptyPackage(string message) => new(400, "empty_package", message);

    private static ShareException FileTooLarge() =>
        new(413, "file_too_large", "The selected files exceed 8 GiB.");

    private sealed record PackageEntry(string FullPath, string EntryPath, long Length);

    private sealed record PackagePlan(
        List<PackageEntry> Entries,
        long TotalSourceBytes,
        int RootDirectoryCount,
        int RootFileCount,
        string FirstRootName);
}
