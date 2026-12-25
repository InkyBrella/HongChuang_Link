using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HongChuangLink.App.Services;
using Microsoft.UI.Xaml;

namespace HongChuangLink.App;

/// <summary>
/// 桌面端应用程序入口，负责单实例互斥保护与全局未处理异常日志落盘。
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\HongChuangLink.DesktopApp.SingleInstance";
    private const string MainWindowTitle = "鸿窗互联";
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const long MaxCrashLogBytes = 1024 * 1024;

    private static readonly object CrashLogGate = new();
    private static int _processExceptionHandlersRegistered;

    private Mutex? _instanceMutex;
    private Window? _window;

    public App()
    {
        RegisterGlobalExceptionHandlers();
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        var isShellSendLaunch = cmdArgs.Any(a =>
            string.Equals(a, ShellSendIpcService.ShellSendArgument, StringComparison.OrdinalIgnoreCase));

        if (!TryAcquireSingleInstanceMutex())
        {
            if (isShellSendLaunch)
            {
                ForwardPendingShellSendToExistingInstance();
            }

            ActivateExistingMainWindow();
            Environment.Exit(0);
            return;
        }

        _window = new MainWindow();
        var startMinimized = !isShellSendLaunch &&
                             StartupRegistrationService.ShouldStartMinimized(cmdArgs) &&
                             _window is MainWindow mainWindow &&
                             mainWindow.CanStartMinimizedToTray;
        if (!startMinimized)
        {
            _window.Activate();
        }
    }

    private static void ForwardPendingShellSendToExistingInstance()
    {
        try
        {
            var pending = ShellSendIpcService.ConsumePendingRequest();
            if (pending is not null)
            {
                _ = ShellSendIpcService.TrySendAsync(pending, timeoutMs: 800).GetAwaiter().GetResult();
            }
        }
        catch
        {
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        this.UnhandledException += OnXamlUnhandledException;
        if (Interlocked.Exchange(ref _processExceptionHandlersRegistered, 1) == 0)
        {
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }
    }

    private bool TryAcquireSingleInstanceMutex()
    {
        if (_instanceMutex is not null)
        {
            return true;
        }

        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, SingleInstanceMutexName, out _);
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(0, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                // 上一实例异常终止后遗留的互斥体，当前进程已安全接管所有权。
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }

            _instanceMutex = mutex;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            mutex?.Dispose();
            WriteCrashLog("SingleInstanceMutex", ex);
            return false;
        }
    }

    private static void ActivateExistingMainWindow()
    {
        try
        {
            var hwnd = FindWindowW(null, MainWindowTitle);
            if (hwnd != 0)
            {
                _ = ShowWindow(hwnd, SwShow);
                _ = ShowWindow(hwnd, SwRestore);
                _ = SetForegroundWindow(hwnd);
            }
        }
        catch
        {
            // 跨窗口激活失败时静默忽略，随后直接退出重复实例。
        }
    }

    private static void OnXamlUnhandledException(object? sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("WinUI.UnhandledException", e.Exception, e.Message);
    }

    private static void OnDomainUnhandledException(object? sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            WriteCrashLog("AppDomain.UnhandledException", exception);
        }
        else
        {
            WriteCrashLog("AppDomain.UnhandledException", null, e.ExceptionObject?.ToString());
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void WriteCrashLog(string source, Exception? exception, string? extraMessage = null)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return;
            }

            var logDirectory = Path.Combine(localAppData, "HongChuangLink");
            var logPath = Path.Combine(logDirectory, "crash.log");

            var builder = new StringBuilder(512);
            builder.Append('[')
                .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
                .Append("] [")
                .Append(source)
                .AppendLine("]");

            if (exception is not null)
            {
                builder.Append("Type: ").AppendLine(exception.GetType().FullName ?? exception.GetType().Name);
                builder.Append("Message: ").AppendLine(exception.Message);
                if (!string.IsNullOrWhiteSpace(extraMessage) &&
                    !string.Equals(extraMessage, exception.Message, StringComparison.Ordinal))
                {
                    builder.Append("Detail: ").AppendLine(extraMessage);
                }

                builder.AppendLine("StackTrace:");
                builder.AppendLine(exception.ToString());
            }
            else
            {
                builder.Append("Type: ").AppendLine("Unknown");
                builder.Append("Message: ")
                    .AppendLine(string.IsNullOrWhiteSpace(extraMessage) ? "(empty)" : extraMessage);
            }

            builder.AppendLine(new string('-', 72));
            var payload = Encoding.UTF8.GetBytes(builder.ToString());

            lock (CrashLogGate)
            {
                Directory.CreateDirectory(logDirectory);
                var shouldTruncate = false;
                if (File.Exists(logPath))
                {
                    var existingLength = new FileInfo(logPath).Length;
                    if (existingLength > MaxCrashLogBytes || existingLength + payload.Length > MaxCrashLogBytes)
                    {
                        shouldTruncate = true;
                    }
                }

                using var stream = new FileStream(
                    logPath,
                    shouldTruncate ? FileMode.Create : FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read);
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
            }
        }
        catch
        {
            // 日志文件 I/O 异常内部消化，避免在全局异常回调中触发二次未处理异常。
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
}
