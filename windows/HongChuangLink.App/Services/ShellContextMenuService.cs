using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace HongChuangLink.App.Services;

/// <summary>
/// 右键菜单注册表更新结果。
/// </summary>
public sealed record ShellContextMenuResult(
    bool Success,
    bool IsEnabled,
    string? ErrorMessage = null);

/// <summary>
/// 通过当前用户注册表（HKCU\Software\Classes）管理资源管理器右键菜单扩展，无需管理员权限。
/// 注册时将 <c>HongChuangLink.ShellExt.comhost.dll</c> 及配套文件复制到受控版本哈希子目录，
/// 避免 <c>explorer.exe</c> 加载后锁住主程序安装目录或开发构建输出目录。
/// </summary>
public static class ShellContextMenuService
{
    public const string ClsidString = "8B4E3F6D-2C9A-4D7B-9E51-3A6F2B8C1D04";
    public const string ClsidRegistryPath = @"Software\Classes\CLSID\{" + ClsidString + "}";
    public const string InprocServerRegistryPath = ClsidRegistryPath + @"\InprocServer32";
    public const string HandlerRegistryPath = @"Software\Classes\*\shellex\ContextMenuHandlers\HongChuangLink";
    public const string DirectoryHandlerRegistryPath = @"Software\Classes\Directory\shellex\ContextMenuHandlers\HongChuangLink";
    public const string AppRegistryPath = @"Software\HongChuangLink";
    public const string AppPathValueName = "AppPath";
    public const string ComHostFileName = "HongChuangLink.ShellExt.comhost.dll";

    private static readonly string[] ExtensionArtifacts =
    [
        "HongChuangLink.ShellExt.comhost.dll",
        "HongChuangLink.ShellExt.dll",
        "HongChuangLink.ShellExt.deps.json",
        "HongChuangLink.ShellExt.runtimeconfig.json",
        "app_icon.ico"
    ];

    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    /// <summary>
    /// 判断当前用户 HKCU 下是否已启用资源管理器右键菜单扩展。
    /// </summary>
    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var handlerKey = Registry.CurrentUser.OpenSubKey(HandlerRegistryPath, writable: false);
            var clsidValue = handlerKey?.GetValue(null) as string;
            if (!string.Equals(clsidValue, "{" + ClsidString + "}", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            using var inprocKey = Registry.CurrentUser.OpenSubKey(InprocServerRegistryPath, writable: false);
            var dllPath = inprocKey?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 获取随主程序发布的 ShellExt 扩展源目录。
    /// </summary>
    public static string DefaultSourceDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "ShellExt");

    /// <summary>
    /// 获取部署副本的受控根目录（位于当前用户 LocalAppData）。
    /// </summary>
    public static string DefaultInstallRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HongChuangLink",
            "ShellExt");

    /// <summary>
    /// 启用或禁用当前用户的资源管理器右键菜单扩展。
    /// </summary>
    public static ShellContextMenuResult SetEnabled(
        bool enabled,
        string? executablePath = null,
        string? sourceDirectory = null,
        string? installRoot = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ShellContextMenuResult(false, false, "当前系统不支持 Windows 资源管理器右键菜单。");
        }

        try
        {
            if (enabled)
            {
                var appPath = ResolveValidExePath(executablePath ?? Environment.ProcessPath);
                if (appPath is null)
                {
                    return new ShellContextMenuResult(false, IsEnabled(), "无法确定有效的应用程序可执行文件路径。");
                }

                var srcDir = string.IsNullOrWhiteSpace(sourceDirectory) ? DefaultSourceDirectory() : sourceDirectory;
                var deployedComHost = DeployExtensionFiles(srcDir, installRoot ?? DefaultInstallRoot());

                using (var appKey = Registry.CurrentUser.CreateSubKey(AppRegistryPath, writable: true))
                {
                    appKey?.SetValue(AppPathValueName, appPath, RegistryValueKind.String);
                }

                using (var clsidKey = Registry.CurrentUser.CreateSubKey(ClsidRegistryPath, writable: true))
                {
                    clsidKey?.SetValue(null, "鸿窗互联发送到手机", RegistryValueKind.String);
                }

                using (var inprocKey = Registry.CurrentUser.CreateSubKey(InprocServerRegistryPath, writable: true))
                {
                    inprocKey?.SetValue(null, deployedComHost, RegistryValueKind.String);
                    inprocKey?.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
                }

                using (var handlerKey = Registry.CurrentUser.CreateSubKey(HandlerRegistryPath, writable: true))
                {
                    handlerKey?.SetValue(null, "{" + ClsidString + "}", RegistryValueKind.String);
                }

                using (var dirHandlerKey = Registry.CurrentUser.CreateSubKey(DirectoryHandlerRegistryPath, writable: true))
                {
                    dirHandlerKey?.SetValue(null, "{" + ClsidString + "}", RegistryValueKind.String);
                }

                NotifyShellChanged();
                return new ShellContextMenuResult(true, true);
            }

            DeleteSubKeyTreeSafe(HandlerRegistryPath);
            DeleteSubKeyTreeSafe(DirectoryHandlerRegistryPath);
            DeleteSubKeyTreeSafe(ClsidRegistryPath);
            TryCleanupUnusedDeployments(installRoot ?? DefaultInstallRoot(), keepDirectory: null);
            NotifyShellChanged();
            return new ShellContextMenuResult(true, false);
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or SecurityException or IOException or
                ObjectDisposedException or ArgumentException or NotSupportedException)
        {
            return new ShellContextMenuResult(false, IsEnabled(), $"无法更新右键菜单设置：{ex.Message}");
        }
    }

    /// <summary>
    /// 若当前已启用右键菜单，则同步刷新注册的主程序路径与扩展副本（供版本升级后调用）。
    /// </summary>
    public static void RefreshIfEnabled()
    {
        if (IsEnabled())
        {
            _ = SetEnabled(true);
        }
    }

    /// <summary>
    /// 将 ShellExt 所需文件复制到基于内容 SHA-256 前缀的独立目录中，防止覆写被 explorer.exe 锁定的旧文件。
    /// </summary>
    public static string DeployExtensionFiles(string sourceDirectory, string installRoot)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            throw new IOException($"未找到右键菜单扩展目录：{sourceDirectory}");
        }

        foreach (var fileName in ExtensionArtifacts)
        {
            var src = Path.Combine(sourceDirectory, fileName);
            if (!File.Exists(src))
            {
                throw new IOException($"缺少右键菜单扩展组件文件：{fileName}");
            }
        }

        var hashHex = ComputeBundleHash(sourceDirectory);
        var targetDir = Path.Combine(installRoot, hashHex);
        Directory.CreateDirectory(targetDir);

        foreach (var fileName in ExtensionArtifacts)
        {
            var src = Path.Combine(sourceDirectory, fileName);
            var dst = Path.Combine(targetDir, fileName);
            if (!File.Exists(dst))
            {
                File.Copy(src, dst, overwrite: false);
            }
        }

        TryCleanupUnusedDeployments(installRoot, keepDirectory: targetDir);
        return Path.Combine(targetDir, ComHostFileName);
    }

    private static string ComputeBundleHash(string sourceDirectory)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var fileName in ExtensionArtifacts)
        {
            var path = Path.Combine(sourceDirectory, fileName);
            var bytes = File.ReadAllBytes(path);
            sha.AppendData(bytes);
        }

        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    private static string? ResolveValidExePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains('"') ||
            trimmed.Contains('\0') ||
            !Path.IsPathFullyQualified(trimmed))
        {
            return null;
        }

        return Path.GetFullPath(trimmed);
    }

    private static void DeleteSubKeyTreeSafe(string subKeyPath)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        }
        catch (ArgumentException)
        {
        }
    }

    private static void TryCleanupUnusedDeployments(string installRoot, string? keepDirectory)
    {
        if (!Directory.Exists(installRoot))
        {
            return;
        }

        var keepFull = string.IsNullOrWhiteSpace(keepDirectory) ? null : Path.GetFullPath(keepDirectory);
        foreach (var dir in Directory.EnumerateDirectories(installRoot))
        {
            try
            {
                var full = Path.GetFullPath(dir);
                if (keepFull is not null && string.Equals(full, keepFull, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsAnyFileLocked(full))
                {
                    continue;
                }

                Directory.Delete(full, recursive: true);
            }
            catch
            {
                // 旧版 DLL 可能仍被运行中的 explorer.exe 占用，下次切换或重启后自动清理。
            }
        }
    }

    private static bool IsAnyFileLocked(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    private static void NotifyShellChanged()
    {
        try
        {
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
        }
        catch
        {
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, nint dwItem1, nint dwItem2);
}
