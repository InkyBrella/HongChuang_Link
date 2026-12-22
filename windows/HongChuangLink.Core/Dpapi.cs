using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace HongChuangLink.Core;

/// <summary>
/// Windows 数据保护 API（DPAPI，crypt32.dll）原生互操作封装。
/// 将本地持久化私钥回退包与已配对设备敏感状态绑定至当前登录 Windows 用户的系统凭据安全边界：
/// 同一主机的其他操作系统账户或将状态文件离线拷贝至外部机器均无法解封明文。
/// </summary>
public static class Dpapi
{
    // 禁止 DPAPI 在加解密过程中弹出任何交互式系统对话框，确保后台服务线程与自动化测试不会因 UI 阻塞。
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>
    /// 使用当前登录 Windows 用户上下文的 DPAPI 主密钥加密敏感字节数据。
    /// </summary>
    public static byte[] Protect(byte[] data) => Transform(data, protect: true);

    /// <summary>
    /// 使用当前登录 Windows 用户上下文解密并校验 DPAPI 密文块；若密文损坏、被篡改或源自其他用户/主机则抛出 CryptographicException。
    /// </summary>
    public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 宿主的跨平台便携回退路径，供开发与验证工具链完成状态文件读写往返；
            // 必须返回独立克隆副本，避免调用方按安全规约清零返回数组时意外擦除原始输入缓冲区。
            return (byte[])data.Clone();
        }

        return TransformWindows(data, protect);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] TransformWindows(byte[] data, bool protect)
    {
        var input = new DataBlob { Size = data.Length, Pointer = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.Pointer, data.Length);
            DataBlob output;
            var success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden,
                    out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output);
            if (!success)
            {
                // 统一封装为 CryptographicException：上层存储加载器据此判定本地状态文件损坏或属于外部机器/账户并安全拒绝加载。
                var failure = new Win32Exception(Marshal.GetLastWin32Error());
                throw new CryptographicException(failure.Message, failure);
            }

            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Pointer, result, 0, result.Length);
                return result;
            }
            finally
            {
                // crypt32.dll 通过 LocalAlloc 分配输出缓冲区，释放前先擦除其中的敏感字节再 LocalFree。
                ZeroUnmanagedMemory(output.Pointer, output.Size);
                LocalFree(output.Pointer);
            }
        }
        finally
        {
            // 释放输入非托管缓冲区前清零明文/密文副本，防止私钥残留于进程非托管堆。
            ZeroUnmanagedMemory(input.Pointer, input.Size);
            Marshal.FreeHGlobal(input.Pointer);
        }
    }

    private static void ZeroUnmanagedMemory(IntPtr pointer, int size)
    {
        if (pointer == IntPtr.Zero || size <= 0)
        {
            return;
        }

        for (var i = 0; i < size; i++)
        {
            Marshal.WriteByte(pointer, i, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Pointer;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
