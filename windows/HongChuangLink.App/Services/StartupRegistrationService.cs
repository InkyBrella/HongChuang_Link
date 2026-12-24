using System.Security;
using Microsoft.Win32;

namespace HongChuangLink.App.Services;

/// <summary>
/// 开机自启注册表更新结果。
/// </summary>
public sealed record StartupRegistrationResult(
    bool Success,
    bool IsEnabled,
    string? ErrorMessage = null);

/// <summary>
/// 通过当前用户注册表（HKCU\...\Run）管理 Windows 开机自动启动，无需管理员权限。
/// </summary>
public static class StartupRegistrationService
{
    public const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "HongChuangLink";
    public const string MinimizedArgument = "--minimized";

    /// <summary>
    /// 判断当前用户 Run 键下是否已启用鸿窗互联开机自启。
    /// </summary>
    public static bool IsEnabled() => !string.IsNullOrWhiteSpace(GetRegisteredCommand());

    /// <summary>
    /// 读取当前注册表中登记的开机自启命令行；未注册或无法读取时返回 null。
    /// </summary>
    public static string? GetRegisteredCommand()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 启用或禁用当前用户的开机自动启动。
    /// 启用时写入带引号的 <c>"&lt;exePath&gt;" --minimized</c>；失败时返回错误详情而不抛出异常。
    /// </summary>
    public static StartupRegistrationResult SetEnabled(bool enabled, string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new StartupRegistrationResult(false, false, "当前系统不支持 Windows 注册表开机自启。");
        }

        try
        {
            if (enabled)
            {
                var commandLine = BuildStartupCommand(executablePath ?? Environment.ProcessPath);
                if (commandLine is null)
                {
                    return new StartupRegistrationResult(false, IsEnabled(), "无法确定有效的应用程序可执行文件路径。");
                }

                using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
                if (key is null)
                {
                    return new StartupRegistrationResult(false, IsEnabled(), "无法打开当前用户的开机自启注册表项。");
                }

                key.SetValue(ValueName, commandLine, RegistryValueKind.String);
                return new StartupRegistrationResult(true, true);
            }

            using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true))
            {
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return new StartupRegistrationResult(true, false);
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException or ArgumentException or NotSupportedException)
        {
            return new StartupRegistrationResult(false, IsEnabled(), $"无法更新开机自启设置：{ex.Message}");
        }
    }

    /// <summary>
    /// 构造带双引号包裹的可执行文件路径与静默启动参数命令行。
    /// </summary>
    public static string? BuildStartupCommand(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        var trimmed = executablePath.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains('"') ||
            trimmed.Contains('\0') ||
            trimmed.Contains('\r') ||
            trimmed.Contains('\n'))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(trimmed);
        return $"\"{fullPath}\" {MinimizedArgument}";
    }

    /// <summary>
    /// 判断启动参数中是否包含静默最小化到托盘标记（--minimized）。
    /// </summary>
    public static bool ShouldStartMinimized(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return false;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg?.Trim(), MinimizedArgument, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
