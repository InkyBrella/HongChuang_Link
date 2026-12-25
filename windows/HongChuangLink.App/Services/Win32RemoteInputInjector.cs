using System.Runtime.InteropServices;
using HongChuangLink.Host;

namespace HongChuangLink.App.Services;

/// <summary>
/// 基于 User32 SendInput 的远端输入注入器（严格默认关闭，遵循 Windows UIPI，禁止提权与任意键码注入）。
/// </summary>
public sealed class Win32RemoteInputInjector : IRemoteInputHandler
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventWheel = 0x0800;

    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;

    private const int Win32ErrorAccessDenied = 5;

    // 精确 x64 结构体尺寸校验：
    //   MOUSEINPUT    = 4+4+4+4+4+(4 pad)+8 = 32 bytes
    //   KEYBDINPUT    = 2+2+4+4+(4 pad)+8   = 24 bytes
    //   HARDWAREINPUT = 4+2+2               =  8 bytes
    //   InputUnion    = max(32, 24, 8)      = 32 bytes (8-byte aligned)
    //   INPUT         = 4+(4 pad)+32        = 40 bytes (x64)
    private static readonly int NativeInputSize = Marshal.SizeOf<INPUT>();

    private readonly object _stateLock = new();
    private readonly object _injectLock = new();
    private volatile bool _enabled;
    private bool _leftButtonHeld;

    public Win32RemoteInputInjector()
    {
        if (IntPtr.Size == 8 && NativeInputSize != 40)
        {
            throw new InvalidOperationException(
                $"Win32 INPUT 结构体 x64 尺寸异常：期望 40 字节，实际 {NativeInputSize} 字节。");
        }
    }

    /// <summary>
    /// 当前是否允许远端输入注入（严格默认 false）。
    /// </summary>
    public bool IsEnabled => _enabled;

    /// <summary>
    /// 远控授权开关变化时触发，供 UI 常驻状态条同步刷新。事件在状态锁外触发。
    /// </summary>
    public event Action<bool>? EnabledChanged;

    /// <summary>
    /// 切换电脑端远控授权开关。
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _enabled != enabled;
            _enabled = enabled;
        }

        if (!enabled)
        {
            ReleaseHeldInputs();
        }

        if (changed)
        {
            EnabledChanged?.Invoke(enabled);
        }
    }

    /// <summary>
    /// 执行经协议层校验的白名单远端输入指令。
    /// 遵循 Windows UIPI：若 SendInput 返回 0（或权限拒绝），返回 false 与 "uipi_blocked"，绝不尝试提权。
    /// </summary>
    public bool TryExecute(string deviceId, RemoteInputCommand command, out string? errorReason)
    {
        errorReason = null;
        if (!_enabled)
        {
            errorReason = RemoteInputProtocol.ReasonDisabled;
            return false;
        }

        lock (_injectLock)
        {
            if (!_enabled)
            {
                errorReason = RemoteInputProtocol.ReasonDisabled;
                return false;
            }

            switch (command.Kind)
            {
                case RemoteInputKind.Move:
                    var dx = Math.Clamp(command.Dx, -RemoteInputProtocol.MaxMoveDelta, RemoteInputProtocol.MaxMoveDelta);
                    var dy = Math.Clamp(command.Dy, -RemoteInputProtocol.MaxMoveDelta, RemoteInputProtocol.MaxMoveDelta);
                    if (dx == 0 && dy == 0)
                    {
                        return true;
                    }

                    return DispatchInputs([CreateMouseInput(dx, dy, 0, MouseEventMove)], out errorReason);

                case RemoteInputKind.Scroll:
                    var scrollDy = Math.Clamp(command.Dy, -RemoteInputProtocol.MaxScrollDelta,
                        RemoteInputProtocol.MaxScrollDelta);
                    if (scrollDy == 0)
                    {
                        return true;
                    }

                    return DispatchInputs([CreateMouseInput(0, 0, unchecked((uint)scrollDy), MouseEventWheel)],
                        out errorReason);

                case RemoteInputKind.Click:
                    if (command.Button is not { } button)
                    {
                        errorReason = "invalid_button";
                        return false;
                    }

                    return DispatchClick(button, out errorReason);

                case RemoteInputKind.Key:
                    if (command.Action is not { } action || !TryMapWhitelistKey(action, out var vk, out var extended))
                    {
                        errorReason = "invalid_action";
                        return false;
                    }

                    var keyFlags = extended ? KeyEventExtendedKey : 0u;
                    return DispatchInputs(
                        [
                            CreateKeyboardInput(vk, keyFlags),
                            CreateKeyboardInput(vk, keyFlags | KeyEventKeyUp)
                        ],
                        out errorReason);

                default:
                    errorReason = "invalid_kind";
                    return false;
            }
        }
    }

    /// <summary>
    /// 仅释放当前仍处于按住状态的鼠标按键（如连接意外断开或开关关闭时防拖曳卡键）。
    /// </summary>
    public void ReleaseHeldInputs()
    {
        lock (_injectLock)
        {
            if (!_leftButtonHeld)
            {
                return;
            }

            _leftButtonHeld = false;
            try
            {
                var release = new[] { CreateMouseInput(0, 0, 0, MouseEventLeftUp) };
                _ = SendInput((uint)release.Length, release, NativeInputSize);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }
    }

    /// <summary>
    /// 急停：立即将开关置为 false，并发送一次 MOUSEEVENTF_LEFTUP 保险释放以防卡键。
    /// </summary>
    public void EmergencyStop()
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _enabled;
            _enabled = false;
        }

        lock (_injectLock)
        {
            _leftButtonHeld = false;
            try
            {
                var release = new[] { CreateMouseInput(0, 0, 0, MouseEventLeftUp) };
                _ = SendInput((uint)release.Length, release, NativeInputSize);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        if (changed)
        {
            EnabledChanged?.Invoke(false);
        }
    }

    private bool DispatchClick(RemoteMouseButton button, out string? errorReason)
    {
        switch (button)
        {
            case RemoteMouseButton.Left:
                _leftButtonHeld = false;
                return DispatchInputs(
                    [
                        CreateMouseInput(0, 0, 0, MouseEventLeftDown),
                        CreateMouseInput(0, 0, 0, MouseEventLeftUp)
                    ],
                    out errorReason);
            case RemoteMouseButton.Right:
                return DispatchInputs(
                    [
                        CreateMouseInput(0, 0, 0, MouseEventRightDown),
                        CreateMouseInput(0, 0, 0, MouseEventRightUp)
                    ],
                    out errorReason);
            case RemoteMouseButton.DoubleLeft:
                _leftButtonHeld = false;
                return DispatchInputs(
                    [
                        CreateMouseInput(0, 0, 0, MouseEventLeftDown),
                        CreateMouseInput(0, 0, 0, MouseEventLeftUp),
                        CreateMouseInput(0, 0, 0, MouseEventLeftDown),
                        CreateMouseInput(0, 0, 0, MouseEventLeftUp)
                    ],
                    out errorReason);
            case RemoteMouseButton.LeftDown:
            {
                var ok = DispatchInputs([CreateMouseInput(0, 0, 0, MouseEventLeftDown)], out errorReason);
                if (ok)
                {
                    _leftButtonHeld = true;
                }
                return ok;
            }
            case RemoteMouseButton.LeftUp:
                _leftButtonHeld = false;
                return DispatchInputs([CreateMouseInput(0, 0, 0, MouseEventLeftUp)], out errorReason);
            default:
                return FailInvalidButton(out errorReason);
        }
    }

    private static bool FailInvalidButton(out string? errorReason)
    {
        errorReason = "invalid_button";
        return false;
    }

    private static bool DispatchInputs(INPUT[] inputs, out string? errorReason)
    {
        errorReason = null;
        var sent = SendInput((uint)inputs.Length, inputs, NativeInputSize);
        if (sent == inputs.Length)
        {
            return true;
        }

        var win32Error = Marshal.GetLastWin32Error();
        // SendInput 在被 Windows UIPI 拦截时返回 0（或少于期望数量），通常伴随 ERROR_ACCESS_DENIED (5) 或 0。
        if (sent == 0 && (win32Error == Win32ErrorAccessDenied || win32Error == 0) ||
            sent < inputs.Length)
        {
            errorReason = RemoteInputProtocol.ReasonUipiBlocked;
            return false;
        }

        errorReason = "send_input_failed";
        return false;
    }

    /// <summary>
    /// 严格映射 11 个白名单动作至固定虚拟键码。
    /// </summary>
    private static bool TryMapWhitelistKey(RemoteKeyAction action, out ushort vk, out bool extended)
    {
        switch (action)
        {
            case RemoteKeyAction.PptPrev:
                vk = 0x25; // VK_LEFT
                extended = true;
                return true;
            case RemoteKeyAction.PptNext:
                vk = 0x27; // VK_RIGHT
                extended = true;
                return true;
            case RemoteKeyAction.PptStart:
                vk = 0x74; // VK_F5
                extended = false;
                return true;
            case RemoteKeyAction.PptExit:
                vk = 0x1B; // VK_ESCAPE
                extended = false;
                return true;
            case RemoteKeyAction.PptBlack:
                vk = 0x42; // 'B'
                extended = false;
                return true;
            case RemoteKeyAction.MediaPlayPause:
                vk = 0xB3; // VK_MEDIA_PLAY_PAUSE
                extended = true;
                return true;
            case RemoteKeyAction.MediaPrev:
                vk = 0xB1; // VK_MEDIA_PREV_TRACK
                extended = true;
                return true;
            case RemoteKeyAction.MediaNext:
                vk = 0xB0; // VK_MEDIA_NEXT_TRACK
                extended = true;
                return true;
            case RemoteKeyAction.VolUp:
                vk = 0xAF; // VK_VOLUME_UP
                extended = true;
                return true;
            case RemoteKeyAction.VolDown:
                vk = 0xAE; // VK_VOLUME_DOWN
                extended = true;
                return true;
            case RemoteKeyAction.VolMute:
                vk = 0xAD; // VK_VOLUME_MUTE
                extended = true;
                return true;
            default:
                vk = 0;
                extended = false;
                return false;
        }
    }

    private static INPUT CreateMouseInput(int dx, int dy, uint mouseData, uint dwFlags) => new()
    {
        type = InputMouse,
        u = new InputUnion
        {
            mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = dwFlags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    private static INPUT CreateKeyboardInput(ushort vk, uint dwFlags) => new()
    {
        type = InputKeyboard,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = dwFlags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    // x64 精确布局：sizeof(INPUT) == 40 字节（4 字节 type + 4 字节对齐填充 + 32 字节 union）。
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;

        [FieldOffset(0)]
        public KEYBDINPUT ki;

        [FieldOffset(0)]
        public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
