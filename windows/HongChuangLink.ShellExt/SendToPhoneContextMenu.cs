using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace HongChuangLink.ShellExt;

[ComImport]
[Guid("000214e8-0000-0000-c000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellExtInit
{
    [PreserveSig]
    int Initialize(nint pidlFolder, nint pdtobj, nint hkeyProgID);
}

[ComImport]
[Guid("000214e4-0000-0000-c000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IContextMenu
{
    [PreserveSig]
    int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

    [PreserveSig]
    int InvokeCommand(nint pici);

    [PreserveSig]
    int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
}

[StructLayout(LayoutKind.Sequential)]
internal struct FORMATETC
{
    public ushort cfFormat;
    public nint ptd;
    public uint dwAspect;
    public int lindex;
    public uint tymed;
}

[StructLayout(LayoutKind.Sequential)]
internal struct STGMEDIUM
{
    public uint tymed;
    public nint hGlobal;
    public nint pUnkForRelease;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct MENUITEMINFOW
{
    public uint cbSize;
    public uint fMask;
    public uint fType;
    public uint fState;
    public uint wID;
    public nint hSubMenu;
    public nint hbmpChecked;
    public nint hbmpUnchecked;
    public nuint dwItemData;
    public nint dwTypeData;
    public uint cch;
    public nint hbmpItem;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CMINVOKECOMMANDINFO
{
    public uint cbSize;
    public uint fMask;
    public nint hwnd;
    public nint lpVerb;
    public nint lpParameters;
    public nint lpDirectory;
    public int nShow;
    public uint dwHotKey;
    public nint hIcon;
}

/// <summary>
/// 鸿窗互联 Windows 资源管理器右键菜单 COM 扩展：
/// - 选中 1 个常规文件：直接显示「发送到手机（鸿窗互联）」；
/// - 选中多个常规文件：展开子菜单「打包为 ZIP 发送到手机」与「分别发送到手机」；
/// - 点击后不阻塞 explorer.exe，后台通过仅限当前用户的命名管道 IPC 或冷启动唤醒主程序处理。
/// </summary>
[ComVisible(true)]
[Guid(ClsidString)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class SendToPhoneContextMenu : IShellExtInit, IContextMenu
{
    public const string ClsidString = "8B4E3F6D-2C9A-4D7B-9E51-3A6F2B8C1D04";
    public const string AppRegistryPath = @"Software\HongChuangLink";
    public const string AppPathValueName = "AppPath";
    public const string ShellSendArg = "--shell-send";

    private const int SOk = 0;
    private const int EFail = unchecked((int)0x80004005);
    private const int EInvalidArg = unchecked((int)0x80070057);
    private const int ENotImpl = unchecked((int)0x80004001);

    private const ushort CfHdrop = 15;
    private const uint DvAspectContent = 1;
    private const uint TymedHGlobal = 1;
    private const uint CmfDefaultOnly = 0x00000001;

    private const uint MiimId = 0x00000002;
    private const uint MiimString = 0x00000040;
    private const uint MiimBitmap = 0x00000080;
    private const uint MiimFType = 0x00000100;
    private const uint MftString = 0x00000000;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint DiNormal = 0x0003;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;
    private const string MenuIconFileName = "app_icon.ico";

    private static readonly object MenuIconGate = new();
    private static string _cachedIconKey = string.Empty;
    private static nint _cachedMenuBitmap;

    private const uint GcsHelpTextW = 0x00000005;
    private const uint GcsVerbW = 0x00000004;

    private const int CmdSingleOffset = 0;
    private const int CmdZipOffset = 0;
    private const int CmdSeparateOffset = 1;
    private const int MaxSelectedFiles = 500;
    private const int PipeConnectTimeoutMs = 450;

    private static readonly Guid IidDataObject = new("0000010e-0000-0000-c000-000000000046");

    private List<string> _selectedFiles = [];
    private int _menuMode; // 0 = 无, 1 = 单文件, 2 = 多文件, 3 = 含文件夹（直接打包 ZIP）

    public unsafe int Initialize(nint pidlFolder, nint pdtobj, nint hkeyProgID)
    {
        _selectedFiles = [];
        _menuMode = 0;
        if (pdtobj == 0)
        {
            return EInvalidArg;
        }

        nint dataObjPtr = 0;
        try
        {
            var iid = IidDataObject;
            if (Marshal.QueryInterface(pdtobj, in iid, out dataObjPtr) < 0 || dataObjPtr == 0)
            {
                return EFail;
            }

            var format = new FORMATETC
            {
                cfFormat = CfHdrop,
                ptd = 0,
                dwAspect = DvAspectContent,
                lindex = -1,
                tymed = TymedHGlobal
            };

            // 直接通过 COM IDataObject vtable[3] 调用 GetData，避免托管接口跨程序集/ALC 转换失败。
            var vtable = *(nint**)dataObjPtr;
            var getData = (delegate* unmanaged[Stdcall]<nint, FORMATETC*, STGMEDIUM*, int>)vtable[3];
            STGMEDIUM medium = default;
            var hr = getData(dataObjPtr, &format, &medium);
            if (hr < 0 || medium.hGlobal == 0)
            {
                return EFail;
            }

            try
            {
                var hDrop = GlobalLock(medium.hGlobal);
                if (hDrop == 0)
                {
                    return EFail;
                }

                try
                {
                    var count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
                    if (count == 0)
                    {
                        return EFail;
                    }

                    var limit = Math.Min(count, MaxSelectedFiles);
                    var files = new List<string>((int)limit);
                    var hasDirectory = false;
                    for (uint i = 0; i < limit; i++)
                    {
                        var charLen = DragQueryFileW(hDrop, i, null, 0);
                        if (charLen == 0)
                        {
                            continue;
                        }

                        var buffer = new StringBuilder((int)charLen + 1);
                        var copied = DragQueryFileW(hDrop, i, buffer, (uint)buffer.Capacity);
                        if (copied == 0)
                        {
                            continue;
                        }

                        var path = buffer.ToString();
                        if (TryClassifyRegularPath(path, out var isDirectory))
                        {
                            files.Add(Path.GetFullPath(path));
                            if (isDirectory)
                            {
                                hasDirectory = true;
                            }
                        }
                    }

                    if (files.Count == 0)
                    {
                        return EFail;
                    }

                    _selectedFiles = files;
                    _menuMode = hasDirectory ? 3 : (files.Count == 1 ? 1 : 2);
                    return SOk;
                }
                finally
                {
                    GlobalUnlock(medium.hGlobal);
                }
            }
            finally
            {
                ReleaseStgMedium(ref medium);
            }
        }
        catch
        {
            _selectedFiles = [];
            _menuMode = 0;
            return EFail;
        }
        finally
        {
            if (dataObjPtr != 0)
            {
                Marshal.Release(dataObjPtr);
            }
        }
    }

    public int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags)
    {
        if ((uFlags & CmfDefaultOnly) != 0 || _menuMode == 0 || _selectedFiles.Count == 0)
        {
            return 0;
        }

        var menuBitmap = GetMenuIconBitmap();

        if (_menuMode == 1 || _menuMode == 3)
        {
            if (idCmdFirst > idCmdLast)
            {
                return 0;
            }

            var title = _menuMode == 1
                ? "使用鸿窗互联发送到手机"
                : (_selectedFiles.Count == 1
                    ? "使用鸿窗互联打包为 ZIP 发送到手机"
                    : $"使用鸿窗互联打包为 ZIP 发送到手机（{_selectedFiles.Count} 项）");
            return InsertStringItem(hmenu, indexMenu, idCmdFirst + CmdSingleOffset, title, menuBitmap)
                ? 1
                : 0;
        }

        // 多文件场景：顶层直接并列插入「打包为 ZIP 发送到手机」与「分别发送到手机」两项（均带图标）。
        if (idCmdLast - idCmdFirst < 1)
        {
            return 0;
        }

        var zipOk = InsertStringItem(hmenu, indexMenu, idCmdFirst + CmdZipOffset, "使用鸿窗互联打包为 ZIP 发送到手机", menuBitmap);
        if (!zipOk)
        {
            return 0;
        }

        var sepOk = InsertStringItem(hmenu, indexMenu + 1, idCmdFirst + CmdSeparateOffset, "使用鸿窗互联分别发送到手机", menuBitmap);
        return sepOk ? 2 : 1;
    }

    public int InvokeCommand(nint pici)
    {
        if (pici == 0 || _selectedFiles.Count == 0)
        {
            return EInvalidArg;
        }

        try
        {
            var info = Marshal.PtrToStructure<CMINVOKECOMMANDINFO>(pici);
            // 高位非零表示字符串 verb 调用，本扩展仅支持菜单 ID 偏移触发。
            if (((nuint)info.lpVerb >> 16) != 0)
            {
                return EFail;
            }

            var offset = (int)((nuint)info.lpVerb & 0xFFFFu);
            string? mode = offset switch
            {
                CmdSingleOffset when _menuMode == 1 => "single",
                CmdSingleOffset when _menuMode == 3 => "zip",
                CmdZipOffset when _menuMode == 2 => "zip",
                CmdSeparateOffset when _menuMode == 2 => "separate",
                _ => null
            };

            if (mode is null)
            {
                return EFail;
            }

            var snapshotPaths = _selectedFiles.ToArray();
            _ = Task.Run(() => DispatchToApp(mode, snapshotPaths));
            return SOk;
        }
        catch
        {
            return EFail;
        }
    }

    public int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax)
    {
        if (pszName == 0 || cchMax == 0)
        {
            return EInvalidArg;
        }

        string? text = uType switch
        {
            GcsHelpTextW => idCmd switch
            {
                CmdZipOffset when _menuMode == 2 => "将所选多个文件打包为无压缩 ZIP 发送到手机",
                CmdSeparateOffset when _menuMode == 2 => "按队列逐个将所选文件分别发送到手机",
                CmdSingleOffset when _menuMode == 3 => "将所选文件夹或混合内容打包为无压缩 ZIP 发送到手机",
                CmdSingleOffset => "通过鸿窗互联将所选文件发送到手机",
                _ => null
            },
            GcsVerbW => idCmd switch
            {
                CmdZipOffset when _menuMode == 2 => "hcl_send_zip",
                CmdSeparateOffset when _menuMode == 2 => "hcl_send_separate",
                CmdSingleOffset when _menuMode == 3 => "hcl_send_zip",
                CmdSingleOffset => "hcl_send_single",
                _ => null
            },
            _ => null
        };

        if (text is null)
        {
            return ENotImpl;
        }

        var maxChars = (int)cchMax - 1;
        if (maxChars <= 0)
        {
            return EInvalidArg;
        }

        var trimmed = text.Length > maxChars ? text[..maxChars] : text;
        var bytes = Encoding.Unicode.GetBytes(trimmed + "\0");
        Marshal.Copy(bytes, 0, pszName, bytes.Length);
        return SOk;
    }

    internal static string BuildPipeName()
    {
        string rawId;
        try
        {
            rawId = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        }
        catch
        {
            rawId = Environment.UserName;
        }

        var sb = new StringBuilder(rawId.Length);
        foreach (var ch in rawId)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return $"HongChuangLink.ShellSend.{sb}";
    }

    private static void DispatchToApp(string mode, string[] paths)
    {
        var payloadJson = JsonSerializer.Serialize(new { mode, paths });
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

        if (TrySendOverPipe(payloadBytes))
        {
            return;
        }

        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var dir = Path.Combine(localAppData, "HongChuangLink");
                Directory.CreateDirectory(dir);
                var pendingPath = Path.Combine(dir, "pending-shell-send.json");
                var tempPath = pendingPath + $".{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tempPath, payloadBytes);
                File.Move(tempPath, pendingPath, overwrite: true);
            }

            var appPath = ReadRegisteredAppPath();
            if (appPath is not null && File.Exists(appPath))
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = appPath,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(appPath) ?? string.Empty
                };
                startInfo.ArgumentList.Add(ShellSendArg);
                System.Diagnostics.Process.Start(startInfo);
            }
        }
        catch
        {
            // 外壳扩展后台派发异常严禁影响 explorer.exe 稳定性。
        }
    }

    private static bool TrySendOverPipe(byte[] payloadBytes)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                BuildPipeName(),
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            pipe.Connect(PipeConnectTimeoutMs);
            Span<byte> header = stackalloc byte[4];
            BitConverter.TryWriteBytes(header, payloadBytes.Length);
            pipe.Write(header);
            pipe.Write(payloadBytes);
            pipe.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadRegisteredAppPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppRegistryPath, writable: false);
            var raw = key?.GetValue(AppPathValueName) as string;
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
            {
                return null;
            }

            return Path.GetFullPath(raw);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryClassifyRegularPath(string path, out bool isDirectory)
    {
        isDirectory = false;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            isDirectory = (attrs & FileAttributes.Directory) != 0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool InsertStringItem(nint hmenu, uint position, uint id, string text, nint hBitmap)
    {
        var textPtr = Marshal.StringToHGlobalUni(text);
        try
        {
            var info = new MENUITEMINFOW
            {
                cbSize = (uint)Marshal.SizeOf<MENUITEMINFOW>(),
                fMask = MiimId | MiimString | MiimFType | (hBitmap != 0 ? MiimBitmap : 0u),
                fType = MftString,
                wID = id,
                hbmpItem = hBitmap,
                dwTypeData = textPtr,
                cch = (uint)text.Length
            };
            return InsertMenuItemW(hmenu, position, fByPosition: true, ref info);
        }
        finally
        {
            Marshal.FreeHGlobal(textPtr);
        }
    }

    /// <summary>
    /// 从同目录的 app_icon.ico 生成 32 位预乘 Alpha（PARGB32）菜单位图并缓存复用，
    /// 避免 Windows 浅/深色右键菜单出现黑底并防止每次右键重复读盘或泄漏 GDI 句柄。
    /// </summary>
    private static unsafe nint GetMenuIconBitmap()
    {
        try
        {
            var baseDir = Path.GetDirectoryName(typeof(SendToPhoneContextMenu).Assembly.Location);
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                return 0;
            }

            var icoPath = Path.Combine(baseDir, MenuIconFileName);
            if (!File.Exists(icoPath))
            {
                return 0;
            }

            var width = Math.Clamp(GetSystemMetrics(SmCxSmIcon), 16, 64);
            var height = Math.Clamp(GetSystemMetrics(SmCySmIcon), 16, 64);
            var cacheKey = $"{icoPath}|{width}x{height}";

            lock (MenuIconGate)
            {
                if (_cachedMenuBitmap != 0 && string.Equals(_cachedIconKey, cacheKey, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedMenuBitmap;
                }

                var hBitmap = CreatePargb32BitmapFromIcon(icoPath, width, height);
                if (hBitmap == 0)
                {
                    return 0;
                }

                if (_cachedMenuBitmap != 0)
                {
                    DeleteObject(_cachedMenuBitmap);
                }

                _cachedIconKey = cacheKey;
                _cachedMenuBitmap = hBitmap;
                return hBitmap;
            }
        }
        catch
        {
            return 0;
        }
    }

    private static unsafe nint CreatePargb32BitmapFromIcon(string icoPath, int width, int height)
    {
        var hIcon = LoadImageW(0, icoPath, ImageIcon, width, height, LrLoadFromFile);
        if (hIcon == 0)
        {
            return 0;
        }

        nint memDc = 0;
        nint hBitmap = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(0);
            if (memDc == 0)
            {
                return 0;
            }

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb
            };

            hBitmap = CreateDIBSection(memDc, ref bmi, DibRgbColors, out var bits, 0, 0);
            if (hBitmap == 0 || bits == 0)
            {
                if (hBitmap != 0)
                {
                    DeleteObject(hBitmap);
                    hBitmap = 0;
                }
                return 0;
            }

            // 预清零确保透明背景像素 Alpha = 0。
            var byteCount = width * height * 4;
            new Span<byte>((void*)bits, byteCount).Clear();

            oldObj = SelectObject(memDc, hBitmap);
            var drawn = DrawIconEx(memDc, 0, 0, hIcon, width, height, 0, 0, DiNormal);
            SelectObject(memDc, oldObj);
            oldObj = 0;

            if (!drawn || !HasVisibleAlphaPixel((byte*)bits, byteCount))
            {
                DeleteObject(hBitmap);
                hBitmap = 0;
                return 0;
            }

            var result = hBitmap;
            hBitmap = 0;
            return result;
        }
        finally
        {
            if (oldObj != 0 && memDc != 0)
            {
                SelectObject(memDc, oldObj);
            }
            if (hBitmap != 0)
            {
                DeleteObject(hBitmap);
            }
            if (memDc != 0)
            {
                DeleteDC(memDc);
            }
            DestroyIcon(hIcon);
        }
    }

    private static unsafe bool HasVisibleAlphaPixel(byte* pixels, int byteCount)
    {
        for (var i = 3; i < byteCount; i += 4)
        {
            if (pixels[i] != 0)
            {
                return true;
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InsertMenuItemW(nint hmenu, uint item,
        [MarshalAs(UnmanagedType.Bool)] bool fByPosition, ref MENUITEMINFOW lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth,
        uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER pbmi, uint usage, out nint ppvBits,
        nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);
}
