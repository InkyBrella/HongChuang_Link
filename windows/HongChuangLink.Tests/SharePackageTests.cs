using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using HongChuangLink.Host;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// 验证多文件/文件夹流式 ZIP 打包（SharePackageBuilder）与托管临时包延迟删除生命周期（ShareStore）。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class SharePackageTests
{
    [Fact]
    public async Task MultiFilePackagePreservesContentsAndReportsProgress()
    {
        var tempRoot = CreateTempDir("hcl-pkg-multi-");
        string? zipPath = null;
        try
        {
            var file1 = Path.Combine(tempRoot, "report.bin");
            var file2 = Path.Combine(tempRoot, "notes.txt");
            var payload1 = RandomNumberGenerator.GetBytes(256 * 1024 + 17);
            var payload2 = "你好，鸿窗互联！"u8.ToArray();
            await File.WriteAllBytesAsync(file1, payload1);
            await File.WriteAllBytesAsync(file2, payload2);

            Assert.True(SharePackageBuilder.IsSingleRegularFile([file1], out var singlePath));
            Assert.Equal(Path.GetFullPath(file1), singlePath);
            Assert.False(SharePackageBuilder.IsSingleRegularFile([file1, file2], out _));
            Assert.False(SharePackageBuilder.IsSingleRegularFile([tempRoot], out _));
            Assert.False(SharePackageBuilder.IsSingleRegularFile([], out _));

            var progressEvents = new List<(long ProcessedBytes, long TotalBytes, string CurrentFile)>();
            var progress = new SyncProgress<(long, long, string)>(progressEvents.Add);

            var result = await SharePackageBuilder.BuildZipAsync([file1, file2], progress);
            zipPath = result.ZipFilePath;

            Assert.Equal(2, result.FileCount);
            Assert.Equal(payload1.Length + payload2.Length, result.TotalSourceBytes);
            Assert.True(File.Exists(zipPath));
            Assert.Equal(
                Path.GetFullPath(SharePackageBuilder.OutgoingSharesDirectory),
                Path.GetFullPath(Path.GetDirectoryName(zipPath)!));
            var zipName = Path.GetFileName(zipPath);
            Assert.StartsWith("report.bin等2个文件-", zipName);
            Assert.EndsWith(".zip", zipName);

            Assert.NotEmpty(progressEvents);
            Assert.Equal(result.TotalSourceBytes, progressEvents[^1].ProcessedBytes);
            Assert.Equal(result.TotalSourceBytes, progressEvents[^1].TotalBytes);

            using var archive = ZipFile.OpenRead(zipPath);
            Assert.Equal(2, archive.Entries.Count);
            AssertAllEntriesSafe(archive);
            Assert.Equal(payload1, ReadEntryBytes(archive.GetEntry("report.bin")!));
            Assert.Equal(payload2, ReadEntryBytes(archive.GetEntry("notes.txt")!));
        }
        finally
        {
            DeleteQuietly(zipPath);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task FolderPackagePreservesHierarchyAndUsesFolderFileName()
    {
        var tempRoot = CreateTempDir("hcl-pkg-folder-");
        string? zipPath = null;
        try
        {
            var projectDir = Path.Combine(tempRoot, "Demo Project 项目");
            var subDir = Path.Combine(projectDir, "src", "nested");
            var emptySubDir = Path.Combine(projectDir, "empty-sub");
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(emptySubDir);

            var rootFile = Path.Combine(projectDir, "README.md");
            var nestedFile = Path.Combine(subDir, "app.dat");
            var rootBytes = "# Demo"u8.ToArray();
            var nestedBytes = RandomNumberGenerator.GetBytes(12000);
            await File.WriteAllBytesAsync(rootFile, rootBytes);
            await File.WriteAllBytesAsync(nestedFile, nestedBytes);

            var result = await SharePackageBuilder.BuildZipAsync([projectDir]);
            zipPath = result.ZipFilePath;

            Assert.Equal(2, result.FileCount);
            var zipName = Path.GetFileName(zipPath);
            Assert.StartsWith("Demo Project 项目-", zipName);
            Assert.EndsWith(".zip", zipName);

            using var archive = ZipFile.OpenRead(zipPath);
            AssertAllEntriesSafe(archive);
            Assert.Equal(2, archive.Entries.Count);
            Assert.Equal(rootBytes, ReadEntryBytes(archive.GetEntry("Demo Project 项目/README.md")!));
            Assert.Equal(nestedBytes, ReadEntryBytes(archive.GetEntry("Demo Project 项目/src/nested/app.dat")!));
        }
        finally
        {
            DeleteQuietly(zipPath);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task DuplicateFileAndFolderNamesAreAutomaticallyDeduplicated()
    {
        var tempRoot = CreateTempDir("hcl-pkg-dedup-");
        string? zipPath = null;
        try
        {
            var dir1 = Path.Combine(tempRoot, "d1");
            var dir2 = Path.Combine(tempRoot, "d2");
            var dir3 = Path.Combine(tempRoot, "d3");
            var dupFolder1 = Path.Combine(tempRoot, "a", "assets");
            var dupFolder2 = Path.Combine(tempRoot, "b", "assets");
            Directory.CreateDirectory(dir1);
            Directory.CreateDirectory(dir2);
            Directory.CreateDirectory(dir3);
            Directory.CreateDirectory(dupFolder1);
            Directory.CreateDirectory(dupFolder2);

            var f1 = Path.Combine(dir1, "same.txt");
            var f2 = Path.Combine(dir2, "same.txt");
            var f3 = Path.Combine(dir3, "SAME.TXT");
            var d1 = Path.Combine(dir1, ".gitignore");
            var d2 = Path.Combine(dir2, ".gitignore");
            var a1 = Path.Combine(dupFolder1, "logo.bin");
            var a2 = Path.Combine(dupFolder2, "logo.bin");

            await File.WriteAllBytesAsync(f1, "one"u8.ToArray());
            await File.WriteAllBytesAsync(f2, "two"u8.ToArray());
            await File.WriteAllBytesAsync(f3, "three"u8.ToArray());
            await File.WriteAllBytesAsync(d1, "g1"u8.ToArray());
            await File.WriteAllBytesAsync(d2, "g2"u8.ToArray());
            await File.WriteAllBytesAsync(a1, "img1"u8.ToArray());
            await File.WriteAllBytesAsync(a2, "img2"u8.ToArray());

            var result = await SharePackageBuilder.BuildZipAsync([f1, f2, f3, d1, d2, dupFolder1, dupFolder2]);
            zipPath = result.ZipFilePath;

            Assert.Equal(7, result.FileCount);
            using var archive = ZipFile.OpenRead(zipPath);
            AssertAllEntriesSafe(archive);
            Assert.Equal("one"u8.ToArray(), ReadEntryBytes(archive.GetEntry("same.txt")!));
            Assert.Equal("two"u8.ToArray(), ReadEntryBytes(archive.GetEntry("same (1).txt")!));
            Assert.Equal("three"u8.ToArray(), ReadEntryBytes(archive.GetEntry("SAME (2).TXT")!));
            Assert.Equal("g1"u8.ToArray(), ReadEntryBytes(archive.GetEntry(".gitignore")!));
            Assert.Equal("g2"u8.ToArray(), ReadEntryBytes(archive.GetEntry(".gitignore (1)")!));
            Assert.Equal("img1"u8.ToArray(), ReadEntryBytes(archive.GetEntry("assets/logo.bin")!));
            Assert.Equal("img2"u8.ToArray(), ReadEntryBytes(archive.GetEntry("assets (1)/logo.bin")!));
        }
        finally
        {
            DeleteQuietly(zipPath);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task SymlinksAndJunctionsAreSkippedSafely()
    {
        var tempRoot = CreateTempDir("hcl-pkg-reparse-");
        string? zipPath = null;
        try
        {
            var packDir = Path.Combine(tempRoot, "pack");
            var outsideDir = Path.Combine(tempRoot, "outside");
            Directory.CreateDirectory(packDir);
            Directory.CreateDirectory(outsideDir);

            var validFile = Path.Combine(packDir, "ok.txt");
            var secretFile = Path.Combine(outsideDir, "secret.txt");
            await File.WriteAllBytesAsync(validFile, "safe"u8.ToArray());
            await File.WriteAllBytesAsync(secretFile, "secret"u8.ToArray());

            var createdAnyReparse = false;

            // 尝试创建文件符号链接（非开发者模式 Windows 可能拒绝，优雅降级）。
            var fileLinkPath = Path.Combine(packDir, "link-secret.txt");
            var createdFileSymlink = TryCreateFileSymlink(fileLinkPath, secretFile);
            if (createdFileSymlink)
            {
                createdAnyReparse = true;
                Assert.False(SharePackageBuilder.IsSingleRegularFile([fileLinkPath], out _));
            }

            // 尝试创建目录符号链接或 Windows Junction（防止目录循环逃逸）。
            var dirLinkPath = Path.Combine(packDir, "link-loop");
            if (TryCreateDirectorySymlink(dirLinkPath, packDir) || TryCreateJunction(dirLinkPath, outsideDir))
            {
                createdAnyReparse = true;
            }

            if (!createdAnyReparse)
            {
                // 当前系统不允许创建任何符号链接或目录联接时，至少确保正常文件能被打包。
                var fallback = await SharePackageBuilder.BuildZipAsync([packDir]);
                zipPath = fallback.ZipFilePath;
                Assert.Equal(1, fallback.FileCount);
                return;
            }

            var result = await SharePackageBuilder.BuildZipAsync([packDir]);
            zipPath = result.ZipFilePath;

            Assert.Equal(1, result.FileCount);
            using var archive = ZipFile.OpenRead(zipPath);
            AssertAllEntriesSafe(archive);
            Assert.Single(archive.Entries);
            Assert.Equal("pack/ok.txt", archive.Entries[0].FullName);

            // 若根目录本身仅包含指向文件的符号链接且无普通文件，则必须抛出 empty_package。
            if (createdFileSymlink)
            {
                var error = await Assert.ThrowsAsync<ShareException>(() =>
                    SharePackageBuilder.BuildZipAsync([fileLinkPath]));
                Assert.Equal(400, error.StatusCode);
                Assert.Equal("empty_package", error.Code);
            }
        }
        finally
        {
            DeleteQuietly(zipPath);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task EmptyInputAndEmptyDirectoryThrowEmptyPackage()
    {
        var tempRoot = CreateTempDir("hcl-pkg-empty-");
        try
        {
            var emptyDir = Path.Combine(tempRoot, "empty");
            var nestedEmpty = Path.Combine(emptyDir, "nested");
            Directory.CreateDirectory(nestedEmpty);

            var before = SnapshotOutgoingZips();

            var err1 = await Assert.ThrowsAsync<ShareException>(() => SharePackageBuilder.BuildZipAsync([]));
            Assert.Equal(400, err1.StatusCode);
            Assert.Equal("empty_package", err1.Code);

            var err2 = await Assert.ThrowsAsync<ShareException>(() => SharePackageBuilder.BuildZipAsync([emptyDir]));
            Assert.Equal(400, err2.StatusCode);
            Assert.Equal("empty_package", err2.Code);

            var missingPath = Path.Combine(tempRoot, "does-not-exist.bin");
            var err3 = await Assert.ThrowsAsync<ShareException>(() => SharePackageBuilder.BuildZipAsync([missingPath]));
            Assert.Equal(400, err3.StatusCode);
            Assert.Equal("empty_package", err3.Code);

            Assert.Equal(before, SnapshotOutgoingZips());
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task CancelDuringPackagingDeletesPartialZipFile()
    {
        var tempRoot = CreateTempDir("hcl-pkg-cancel-");
        try
        {
            var file1 = Path.Combine(tempRoot, "big1.bin");
            var file2 = Path.Combine(tempRoot, "big2.bin");
            await File.WriteAllBytesAsync(file1, RandomNumberGenerator.GetBytes(2 * 1024 * 1024));
            await File.WriteAllBytesAsync(file2, RandomNumberGenerator.GetBytes(2 * 1024 * 1024));

            var before = SnapshotOutgoingZips();
            using var cts = new CancellationTokenSource();
            var progress = new SyncProgress<(long ProcessedBytes, long TotalBytes, string CurrentFile)>(p =>
            {
                if (p.ProcessedBytes > 0)
                {
                    cts.Cancel();
                }
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SharePackageBuilder.BuildZipAsync([file1, file2], progress, cts.Token));

            var after = SnapshotOutgoingZips();
            Assert.Equal(before, after);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task OwnedTempFileIsDeletedOnCancelReplaceAndDispose()
    {
        var tempRoot = CreateTempDir("hcl-pkg-owned-");
        string? zipForCancel = null;
        string? zipForReplace = null;
        string? zipForDispose = null;
        try
        {
            var srcA = Path.Combine(tempRoot, "a.bin");
            var srcB = Path.Combine(tempRoot, "b.bin");
            var keepSource = Path.Combine(tempRoot, "keep-user-file.bin");
            var payloadA = RandomNumberGenerator.GetBytes(64 * 1024);
            var payloadB = RandomNumberGenerator.GetBytes(32 * 1024);
            await File.WriteAllBytesAsync(srcA, payloadA);
            await File.WriteAllBytesAsync(srcB, payloadB);
            await File.WriteAllBytesAsync(keepSource, "user file"u8.ToArray());

            // 1. 打包并通过 ShareStore 分块读取完整校验，取消后自动删除临时 zip
            using (var store = new ShareStore())
            {
                var pkg1 = await SharePackageBuilder.BuildZipAsync([srcA, srcB]);
                zipForCancel = pkg1.ZipFilePath;
                var expectedZipBytes = await File.ReadAllBytesAsync(zipForCancel);
                var expectedSha = Convert.ToHexStringLower(SHA256.HashData(expectedZipBytes));

                var status = await store.PublishOwnedTempFileAsync(zipForCancel);
                Assert.Equal("active", status.State);
                Assert.Equal(expectedSha, status.Sha256);

                using var downloaded = new MemoryStream();
                for (long offset = 0; offset < status.Size!.Value; offset += status.ChunkSize!.Value)
                {
                    using var chunk = await store.ReadChunkPooledAsync(status.OfferId, offset.ToString());
                    downloaded.Write(chunk.Memory.Span);
                }

                Assert.Equal(expectedZipBytes, downloaded.ToArray());
                Assert.True(File.Exists(zipForCancel));

                await store.CancelAsync();
                Assert.False(File.Exists(zipForCancel));
                zipForCancel = null;

                // 2. 新分享（普通用户文件）替换托管临时包：临时包被删，普通文件保留
                var pkg2 = await SharePackageBuilder.BuildZipAsync([srcA, srcB]);
                zipForReplace = pkg2.ZipFilePath;
                await store.PublishOwnedTempFileAsync(zipForReplace);
                Assert.True(File.Exists(zipForReplace));

                await store.PublishAsync(keepSource);
                Assert.False(File.Exists(zipForReplace));
                zipForReplace = null;
                Assert.True(File.Exists(keepSource));

                // 3. ShareStore.Dispose() 后托管临时包被删
                var pkg3 = await SharePackageBuilder.BuildZipAsync([srcA, srcB]);
                zipForDispose = pkg3.ZipFilePath;
                await store.PublishOwnedTempFileAsync(zipForDispose);
                Assert.True(File.Exists(zipForDispose));
            }

            Assert.False(File.Exists(zipForDispose));
            zipForDispose = null;

            // 4. 并发多路读取期间执行取消/替换/销毁，不得触发异常句柄释放，且最终所有读者归零后临时 zip 已删除
            for (var round = 0; round < 3; round++)
            {
                using var raceStore = new ShareStore();
                var big1 = Path.Combine(tempRoot, $"race1-{round}.bin");
                var big2 = Path.Combine(tempRoot, $"race2-{round}.bin");
                await File.WriteAllBytesAsync(big1, RandomNumberGenerator.GetBytes(2 * 1024 * 1024));
                await File.WriteAllBytesAsync(big2, RandomNumberGenerator.GetBytes(2 * 1024 * 1024));

                var racePkg = await SharePackageBuilder.BuildZipAsync([big1, big2]);
                var raceZip = racePkg.ZipFilePath;
                var status = await raceStore.PublishOwnedTempFileAsync(raceZip);
                var offerId = status.OfferId!;
                var chunkSize = status.ChunkSize!.Value;
                var chunkCount = (int)((status.Size!.Value + chunkSize - 1) / chunkSize);

                var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var readerTasks = Enumerable.Range(0, 8).Select(idx => Task.Run(async () =>
                {
                    await startGate.Task;
                    for (var i = 0; i < 4; i++)
                    {
                        var offset = ((idx + i) % chunkCount) * chunkSize;
                        try
                        {
                            using var chunk = await raceStore.ReadChunkPooledAsync(offerId, offset.ToString());
                            Assert.True(chunk.Length > 0);
                        }
                        catch (ShareException ex) when (ex.StatusCode == 410 && ex.Code == "offer_gone")
                        {
                            return;
                        }
                    }
                })).ToArray();

                startGate.SetResult();
                await Task.Yield();
                if (round == 0)
                {
                    await raceStore.CancelAsync();
                }
                else if (round == 1)
                {
                    await raceStore.PublishAsync(keepSource);
                }
                else
                {
                    raceStore.Dispose();
                }

                await Task.WhenAll(readerTasks);
                Assert.False(File.Exists(raceZip));
            }
        }
        finally
        {
            DeleteQuietly(zipForCancel);
            DeleteQuietly(zipForReplace);
            DeleteQuietly(zipForDispose);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Fact]
    public async Task OrphanPackagesOlderThan24HoursAreCleanedWithoutDeletingActiveOrRecent()
    {
        Directory.CreateDirectory(SharePackageBuilder.OutgoingSharesDirectory);
        var suffix = Guid.NewGuid().ToString("N");
        var staleOrphan = Path.Combine(SharePackageBuilder.OutgoingSharesDirectory, $"hcl-test-stale-{suffix}.zip");
        var recentOrphan = Path.Combine(SharePackageBuilder.OutgoingSharesDirectory, $"hcl-test-recent-{suffix}.zip");
        var activeStale = Path.Combine(SharePackageBuilder.OutgoingSharesDirectory, $"hcl-test-active-{suffix}.zip");
        try
        {
            await File.WriteAllBytesAsync(staleOrphan, "stale"u8.ToArray());
            await File.WriteAllBytesAsync(recentOrphan, "recent"u8.ToArray());

            File.SetLastWriteTimeUtc(staleOrphan, DateTime.UtcNow.AddHours(-25));
            File.SetLastWriteTimeUtc(recentOrphan, DateTime.UtcNow.AddHours(-2));

            using var activeStore = new ShareStore();
            // staleOrphan 应在首个 ShareStore 构造时被清理。
            Assert.False(File.Exists(staleOrphan));
            Assert.True(File.Exists(recentOrphan));

            // 模拟一个刚发布但文件时间戳已超过 24 小时的活跃托管包，确认新 ShareStore 不会误删活跃包。
            await File.WriteAllBytesAsync(activeStale, "active-stale"u8.ToArray());
            File.SetLastWriteTimeUtc(activeStale, DateTime.UtcNow.AddHours(-26));
            await activeStore.PublishOwnedTempFileAsync(activeStale);
            using var otherStore = new ShareStore();
            Assert.True(File.Exists(activeStale));
            Assert.True(File.Exists(recentOrphan));

            // 主动释放后 activeStale 也被正常删除。
            activeStore.Dispose();
            Assert.False(File.Exists(activeStale));
        }
        finally
        {
            DeleteQuietly(staleOrphan);
            DeleteQuietly(recentOrphan);
            DeleteQuietly(activeStale);
        }
    }

    [Fact]
    public async Task PublishOwnedTempFileCleansUpFileWhenPrepareFailsOrCanceled()
    {
        var tempRoot = CreateTempDir("hcl-pkg-failclean-");
        var ownedTemp = Path.Combine(tempRoot, "temp-canceled.zip");
        try
        {
            await File.WriteAllBytesAsync(ownedTemp, RandomNumberGenerator.GetBytes(8192));
            using var store = new ShareStore();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.PublishOwnedTempFileAsync(ownedTemp, cts.Token));
            Assert.False(File.Exists(ownedTemp));
        }
        finally
        {
            DeleteQuietly(ownedTemp);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    private static void AssertAllEntriesSafe(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.FullName));
            Assert.DoesNotContain('\\', entry.FullName);
            Assert.DoesNotContain(':', entry.FullName);
            Assert.False(entry.FullName.StartsWith('/'));
            foreach (var segment in entry.FullName.Split('/'))
            {
                Assert.NotEqual("..", segment);
                Assert.NotEqual(".", segment);
                Assert.False(string.IsNullOrEmpty(segment));
            }
        }
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static HashSet<string> SnapshotOutgoingZips()
    {
        if (!Directory.Exists(SharePackageBuilder.OutgoingSharesDirectory))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return Directory.GetFiles(SharePackageBuilder.OutgoingSharesDirectory, "*.zip", SearchOption.TopDirectoryOnly)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(5000);
            return process?.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteQuietly(string? path) => SharePackageBuilder.TryDeleteTempFile(path);

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
