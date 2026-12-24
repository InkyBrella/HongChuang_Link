using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HongChuangLink.App.Services;

/// <summary>
/// 纯 Win32 实现的系统托盘常驻服务（零 WinForms / 第三方依赖）。
/// 在当前 UI 线程创建隐藏顶级消息窗口以接收鼠标交互与 TaskbarCreated 广播消息。
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    public const uint BalloonInfoNone = 0x00000000;
    public const uint BalloonInfo = 0x00000001;
    public const uint BalloonWarning = 0x00000002;
    public const uint BalloonError = 0x00000003;

    private const uint TrayIconId = 1;
    private const uint WmNull = 0x0000;
    private const uint WmContextMenu = 0x007B;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint TrayCallbackMessage = 0x8000 + 0x0100; // WM_APP + 256

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const int IdiApplication = 32512;

    private const uint MfString = 0x0000;
    private const uint MfUnchecked = 0x0000;
    private const uint MfChecked = 0x0008;
    private const uint MfSeparator = 0x0800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private const uint MenuIdShowMainWindow = 1001;
    private const uint MenuIdOpenInboxFolder = 1002;
    private const uint MenuIdToggleStartup = 1003;
    private const uint MenuIdExitApp = 1004;

    private const int MaxTooltipChars = 127;
    private const int MaxBalloonTitleChars = 63;
    private const int MaxBalloonMessageChars = 255;

    private static readonly object WindowMapGate = new();
    private static readonly Dictionary<nint, SystemTrayService> WindowMap = new();
    private static readonly WndProcDelegate SharedWndProc = WindowProcedure;
    private static readonly nint SharedWndProcPtr = Marshal.GetFunctionPointerForDelegate(SharedWndProc);
    private static int _nextClassSequence;

    private readonly string _windowClassName;
    private readonly uint _taskbarCreatedMessage;
    private nint _hInstance;
    private ushort _classAtom;
    private nint _hwnd;
    private nint _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _startupEnabled;
    private bool _disposed;
    private string _tooltipText = "鸿窗互联";

    public SystemTrayService()
    {
        var sequence = Interlocked.Increment(ref _nextClassSequence);
        _windowClassName = $"HongChuangLink.SystemTrayWindow.{sequence}";
        _taskbarCreatedMessage = OperatingSystem.IsWindows() ? RegisterWindowMessageW("TaskbarCreated") : 0;
        _startupEnabled = StartupRegistrationService.IsEnabled();
    }

    ~SystemTrayService()
    {
        Dispose(disposing: false);
    }

    /// <summary>用户左键单击/双击托盘图标或选择「显示主窗口」时触发。</summary>
    public event Action? ShowMainWindowRequested;

    /// <summary>用户选择「打开收件箱文件夹」时触发。</summary>
    public event Action? OpenInboxFolderRequested;

    /// <summary>用户点击「开机自动启动」菜单项时触发，参数为期望的目标开关状态。</summary>
    public event Action<bool>? ToggleStartupRequested;

    /// <summary>用户选择「退出鸿窗互联」时触发。</summary>
    public event Action? ExitApplicationRequested;

    /// <summary>右键菜单即将弹出前触发，宿主可在此按需同步最新勾选状态。</summary>
    public event Action? ContextMenuOpening;

    public bool IsInitialized => !_disposed && _hwnd != 0 && _iconAdded;

    public string? LastErrorMessage { get; private set; }

    /// <summary>
    /// 在当前 UI 线程创建隐藏消息窗口并向系统托盘注册图标。
    /// 必须由 UI 线程调用，重复调用保持幂等。
    /// </summary>
    public bool Initialize(string? tooltip = null, string? iconPath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!OperatingSystem.IsWindows())
        {
            LastErrorMessage = "当前系统不支持 Windows 系统托盘。";
            return false;
        }

        if (_hwnd != 0 && _iconAdded)
        {
            return true;
        }

        if (tooltip is not null)
        {
            _tooltipText = TruncateForBuffer(tooltip, MaxTooltipChars);
        }

        LastErrorMessage = null;
        _hInstance = GetModuleHandleW(null);

        if (_classAtom == 0 && !RegisterHiddenWindowClass())
        {
            return false;
        }

        if (_hwnd == 0 && !CreateHiddenMessageWindow())
        {
            DisposeResourcesOnUiThread();
            return false;
        }

        if (_hIcon == 0)
        {
            LoadTrayIcon(iconPath);
        }

        if (!TryAddTrayIcon())
        {
            LastErrorMessage = "无法向系统托盘注册图标（Shell_NotifyIconW 返回失败）。";
            DisposeResourcesOnUiThread();
            return false;
        }

        return true;
    }

    /// <summary>
    /// 更新托盘图标悬停提示文本（安全截断至 127 个 UTF-16 字符以内）。
    /// </summary>
    public bool UpdateTooltip(string text)
    {
        if (_disposed || !_iconAdded || _hwnd == 0)
        {
            return false;
        }

        _tooltipText = TruncateForBuffer(text, MaxTooltipChars);
        var data = CreateBaseNotifyIconData();
        data.uFlags = NifTip;
        data.szTip = _tooltipText;
        return Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>
    /// 显示托盘气泡通知（如首次关闭主窗口最小化至托盘提示）。
    /// </summary>
    public bool ShowBalloonTip(string title, string message, uint infoFlags = BalloonInfo)
    {
        if (_disposed || !_iconAdded || _hwnd == 0)
        {
            return false;
        }

        var data = CreateBaseNotifyIconData();
        data.uFlags = NifInfo;
        data.szInfoTitle = TruncateForBuffer(title, MaxBalloonTitleChars);
        data.szInfo = TruncateForBuffer(message, MaxBalloonMessageChars);
        data.dwInfoFlags = infoFlags;
        data.uTimeoutOrVersion = 0;
        return Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>
    /// 更新右键菜单中「开机自动启动」项的勾选状态。
    /// </summary>
    public void UpdateStartupChecked(bool enabled)
    {
        _startupEnabled = enabled;
    }

    /// <summary>
    /// 卸载托盘图标并销毁隐藏窗口、窗口类及私有图标句柄。必须在创建它的 UI 线程调用。
    /// </summary>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            DisposeResourcesOnUiThread();
            return;
        }

        // DestroyWindow / UnregisterClassW 必须运行在创建窗口的线程，终结器仅回收可跨线程释放的私有图标。
        if (_ownsIcon && _hIcon != 0)
        {
            _ = DestroyIcon(_hIcon);
            _hIcon = 0;
            _ownsIcon = false;
        }
    }

    private void DisposeResourcesOnUiThread()
    {
        var hwnd = _hwnd;
        _hwnd = 0;

        if (hwnd != 0)
        {
            lock (WindowMapGate)
            {
                WindowMap.Remove(hwnd);
            }

            if (_iconAdded)
            {
                var data = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = hwnd,
                    uID = TrayIconId,
                };
                _ = Shell_NotifyIconW(NimDelete, ref data);
                _iconAdded = false;
            }

            _ = DestroyWindow(hwnd);
        }

        if (_classAtom != 0)
        {
            _ = UnregisterClassW(_windowClassName, _hInstance);
            _classAtom = 0;
        }

        if (_ownsIcon && _hIcon != 0)
        {
            _ = DestroyIcon(_hIcon);
        }

        _hIcon = 0;
        _ownsIcon = false;
    }

    private bool RegisterHiddenWindowClass()
    {
        var classNamePtr = Marshal.StringToHGlobalUni(_windowClassName);
        try
        {
            var windowClass = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = SharedWndProcPtr,
                hInstance = _hInstance,
                lpszClassName = classNamePtr,
            };

            _classAtom = RegisterClassExW(ref windowClass);
            if (_classAtom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                LastErrorMessage = $"注册托盘隐藏窗口类失败：{new Win32Exception(error).Message} (0x{error:X8})";
                return false;
            }

            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(classNamePtr);
        }
    }

    private bool CreateHiddenMessageWindow()
    {
        // 必须使用普通隐藏顶级窗口（parent = 0）而非 HWND_MESSAGE，
        // 否则无法收到 explorer.exe 重启后发送的 TaskbarCreated 广播消息。
        var hwnd = CreateWindowExW(
            dwExStyle: 0,
            lpClassName: _windowClassName,
            lpWindowName: "HongChuangLinkTrayHost",
            dwStyle: 0,
            x: 0,
            y: 0,
            nWidth: 0,
            nHeight: 0,
            hWndParent: 0,
            hMenu: 0,
            hInstance: _hInstance,
            lpParam: 0);

        if (hwnd == 0)
        {
            var error = Marshal.GetLastWin32Error();
            LastErrorMessage = $"创建托盘隐藏消息窗口失败：{new Win32Exception(error).Message} (0x{error:X8})";
            return false;
        }

        _hwnd = hwnd;
        lock (WindowMapGate)
        {
            WindowMap[hwnd] = this;
        }

        return true;
    }

    private void LoadTrayIcon(string? customIconPath)
    {
        var resolvedPath = string.IsNullOrWhiteSpace(customIconPath)
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico")
            : customIconPath;

        if (File.Exists(resolvedPath))
        {
            var width = GetSystemMetrics(SmCxSmIcon);
            var height = GetSystemMetrics(SmCySmIcon);
            if (width <= 0)
            {
                width = 16;
            }

            if (height <= 0)
            {
                height = 16;
            }

            var loaded = LoadImageW(0, resolvedPath, ImageIcon, width, height, LrLoadFromFile);
            if (loaded != 0)
            {
                _hIcon = loaded;
                _ownsIcon = true;
                return;
            }
        }

        // 图标资源缺失或损坏时回退至系统共享图标，且不标记 _ownsIcon 避免误销毁。
        _hIcon = LoadIconW(0, IdiApplication);
        _ownsIcon = false;
    }

    private bool TryAddTrayIcon()
    {
        if (_hwnd == 0)
        {
            return false;
        }

        var data = CreateBaseNotifyIconData();
        data.uFlags = NifMessage | NifIcon | NifTip;
        data.uCallbackMessage = TrayCallbackMessage;
        data.hIcon = _hIcon;
        data.szTip = _tooltipText;

        var added = Shell_NotifyIconW(NimAdd, ref data);
        _iconAdded = added;
        return added;
    }

    private NOTIFYICONDATAW CreateBaseNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayIconId,
    };

    private static nint WindowProcedure(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        SystemTrayService? service;
        lock (WindowMapGate)
        {
            WindowMap.TryGetValue(hWnd, out service);
        }

        if (service is not null && !service._disposed)
        {
            if (msg == TrayCallbackMessage)
            {
                var mouseEvent = unchecked((uint)(lParam.ToInt64() & 0xFFFF));
                switch (mouseEvent)
                {
                    case WmLButtonUp:
                    case WmLButtonDblClk:
                        InvokeSafe(service.ShowMainWindowRequested);
                        return 0;
                    case WmRButtonUp:
                    case WmContextMenu:
                        service.ShowContextMenu();
                        return 0;
                }
            }
            else if (service._taskbarCreatedMessage != 0 && msg == service._taskbarCreatedMessage)
            {
                _ = service.TryAddTrayIcon();
                return 0;
            }
            else if (msg == WmNcDestroy)
            {
                lock (WindowMapGate)
                {
                    WindowMap.Remove(hWnd);
                }
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        InvokeSafe(ContextMenuOpening);

        if (!GetCursorPos(out var cursorPoint))
        {
            return;
        }

        var hMenu = CreatePopupMenu();
        if (hMenu == 0)
        {
            return;
        }

        uint selectedCommand;
        try
        {
            _ = AppendMenuW(hMenu, MfString, MenuIdShowMainWindow, "显示主窗口");
            _ = SetMenuDefaultItem(hMenu, MenuIdShowMainWindow, 0);
            _ = AppendMenuW(hMenu, MfString, MenuIdOpenInboxFolder, "打开收件箱文件夹");
            _ = AppendMenuW(hMenu, MfSeparator, 0, null);
            var startupFlags = MfString | (_startupEnabled ? MfChecked : MfUnchecked);
            _ = AppendMenuW(hMenu, startupFlags, MenuIdToggleStartup, "开机自动启动");
            _ = AppendMenuW(hMenu, MfSeparator, 0, null);
            _ = AppendMenuW(hMenu, MfString, MenuIdExitApp, "退出鸿窗互联");

            // 按 MSDN 要求先激活隐藏窗口再弹出菜单，并在返回后投递 WM_NULL 避免失焦菜单残留。
            _ = SetForegroundWindow(_hwnd);
            selectedCommand = unchecked((uint)TrackPopupMenuEx(
                hMenu,
                TpmRightButton | TpmBottomAlign | TpmNoNotify | TpmReturnCmd,
                cursorPoint.X,
                cursorPoint.Y,
                _hwnd,
                0));
            _ = PostMessageW(_hwnd, WmNull, 0, 0);
        }
        finally
        {
            _ = DestroyMenu(hMenu);
        }

        if (_disposed || selectedCommand == 0)
        {
            return;
        }

        switch (selectedCommand)
        {
            case MenuIdShowMainWindow:
                InvokeSafe(ShowMainWindowRequested);
                break;
            case MenuIdOpenInboxFolder:
                InvokeSafe(OpenInboxFolderRequested);
                break;
            case MenuIdToggleStartup:
                InvokeSafe(ToggleStartupRequested, !_startupEnabled);
                break;
            case MenuIdExitApp:
                InvokeSafe(ExitApplicationRequested);
                break;
        }
    }

    private static string TruncateForBuffer(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        var cutLength = maxChars;
        if (cutLength > 0 && char.IsHighSurrogate(text[cutLength - 1]))
        {
            cutLength--;
        }

        return text[..cutLength];
    }

    private static void InvokeSafe(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex)
        {
            // 禁止托管异常跨越 Win32 窗口过程边界，避免引发 fail-fast 进程崩溃。
            Debug.WriteLine($"[SystemTrayService] 回调执行异常: {ex}");
        }
    }

    private static void InvokeSafe<T>(Action<T>? handler, T argument)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(argument);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemTrayService] 回调执行异常: {ex}");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    // 64 位 Windows 布局为 80 字节，与 winuser.h tagWNDCLASSEXW 一致。
    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    // 64 位 Windows 布局为 976 字节（含 szTip[128]/szInfo[256]/szInfoTitle[64]/guidItem/hBalloonIcon）。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int TrackPopupMenuEx(
        nint hMenu,
        uint uFlags,
        int x,
        int y,
        nint hwnd,
        nint lptpm);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
}
