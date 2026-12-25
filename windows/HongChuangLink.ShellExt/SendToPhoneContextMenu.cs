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
    private const uint MiimSubMenu = 0x00000004;
    private const uint MiimString = 0x00000040;
    private const uint MiimFType = 0x00000100;
    private const uint MftString = 0x00000000;

    private const uint GcsHelpTextW = 0x00000005;
    private const uint GcsVerbW = 0x00000004;

    private const int CmdSingleOffset = 0;
    private const int CmdZipOffset = 1;
    private const int CmdSeparateOffset = 2;
    private const int MaxSelectedFiles = 500;
    private const int PipeConnectTimeoutMs = 450;

    private static readonly Guid IidDataObject = new("0000010e-0000-0000-c000-000000000046");

    private List<string> _selectedFiles = [];
    private int _menuMode; // 0 = 无, 1 = 单文件, 2 = 多文件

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
                        if (IsRegularExistingFile(path))
                        {
                            files.Add(Path.GetFullPath(path));
                        }
                    }

                    if (files.Count == 0)
                    {
                        return EFail;
                    }

                    _selectedFiles = files;
                    _menuMode = files.Count == 1 ? 1 : 2;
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

        if (_menuMode == 1)
        {
            if (idCmdFirst > idCmdLast)
            {
                return 0;
            }

            return InsertStringItem(hmenu, indexMenu, idCmdFirst + CmdSingleOffset, "发送到手机（鸿窗互联）", 0)
                ? 1
                : 0;
        }

        // 多文件场景：需要 3 个命令槽位（父项占位 + ZIP 子项 + 分别发送子项）
        if (idCmdLast - idCmdFirst < 2)
        {
            return 0;
        }

        var subMenu = CreatePopupMenu();
        if (subMenu == 0)
        {
            return 0;
        }

        var attached = false;
        try
        {
            var zipOk = InsertStringItem(subMenu, 0, idCmdFirst + CmdZipOffset, "打包为 ZIP 发送到手机", 0);
            var sepOk = InsertStringItem(subMenu, 1, idCmdFirst + CmdSeparateOffset, "分别发送到手机", 0);
            if (!zipOk || !sepOk)
            {
                return 0;
            }

            var parentTitle = $"发送到手机（鸿窗互联 · {_selectedFiles.Count} 个文件）";
            if (!InsertStringItem(hmenu, indexMenu, idCmdFirst, parentTitle, subMenu))
            {
                return 0;
            }

            attached = true;
            return 3;
        }
        finally
        {
            if (!attached)
            {
                DestroyMenu(subMenu);
            }
        }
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
                CmdSingleOffset => "通过鸿窗互联将所选文件发送到手机",
                CmdZipOffset => "将所选多个文件打包为无压缩 ZIP 发送到手机",
                CmdSeparateOffset => "按队列逐个将所选文件分别发送到手机",
                _ => null
            },
            GcsVerbW => idCmd switch
            {
                CmdSingleOffset => "hcl_send_single",
                CmdZipOffset => "hcl_send_zip",
                CmdSeparateOffset => "hcl_send_separate",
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

    private static bool IsRegularExistingFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool InsertStringItem(nint hmenu, uint position, uint id, string text, nint subMenu)
    {
        var textPtr = Marshal.StringToHGlobalUni(text);
        try
        {
            var info = new MENUITEMINFOW
            {
                cbSize = (uint)Marshal.SizeOf<MENUITEMINFOW>(),
                fMask = MiimId | MiimString | MiimFType | (subMenu != 0 ? MiimSubMenu : 0u),
                fType = MftString,
                wID = id,
                hSubMenu = subMenu,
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

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InsertMenuItemW(nint hmenu, uint item,
        [MarshalAs(UnmanagedType.Bool)] bool fByPosition, ref MENUITEMINFOW lpmi);
}
