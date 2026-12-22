using System.Runtime.Versioning;
using HongChuangLink.Media;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// Windows Media Foundation H.264 解码器单元测试套件，验证 Annex B IDR 访问单元解码、
/// NV12 亮度/色度平面采样精度、解码排空以及异常残缺码流触发失败后的解码器恢复能力。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class H264DecoderTests
{
    // 由 64x64 纯色测试图生成的 H.264 Annex B 样本，每个访问单元均自带 AUD、SPS、PPS 与 IDR 关键帧。
    private const string Header =
        "000000010910000000016742C00ADC426C0440000003004000000F03C489E00000000168CE0FC8";

    private static readonly byte[] Red = Convert.FromHexString(Header +
        "0000016588843A118A000218F1C00040F63800087949C9C9D75D75D75D75D75D75E0");
    private static readonly byte[] Blue = Convert.FromHexString(Header +
        "0000016588843A118A00023171C00043CA38000805C9C9C9D75D75D75D75D75D75E0");

    /// <summary>
    /// 返回红蓝两帧拼接而成的连续 Annex B 码流样本。
    /// </summary>
    internal static byte[] CombinedAnnexB() => [.. Red, .. Blue];

    /// <summary>
    /// 返回单帧纯红色 64x64 H.264 IDR 访问单元副本。
    /// </summary>
    internal static byte[] RedAccessUnit() => (byte[])Red.Clone();

    /// <summary>
    /// 返回单帧纯蓝色 64x64 H.264 IDR 访问单元副本。
    /// </summary>
    internal static byte[] BlueAccessUnit() => (byte[])Blue.Clone();

    /// <summary>
    /// 仅在 Windows 环境执行的 xUnit 特性：在非 Windows 平台上如实标记为 Skipped 而非虚假 Passed。
    /// </summary>
    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Media Foundation H.264 decode requires Windows.";
            }
        }
    }

    /// <summary>
    /// 在 Windows 环境中执行 Media Foundation H.264 解码、NV12 像素校验与异常恢复断言；非 Windows 平台标记为 Skipped。
    /// </summary>
    [WindowsOnlyFact]
    public void MediaFoundationH264DecodeAndRecoveryOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Run();
    }

    /// <summary>
    /// 执行 Windows Media Foundation H.264 解码与异常恢复内部校验。
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void Run()
    {
        var frames = MediaFoundationH264.Decode([Red, Blue]);
        if (frames.Count != 2)
        {
            throw new InvalidOperationException($"Expected two decoded frames, got {frames.Count}.");
        }

        RequireFrame(frames[0], luma: 81, u: 90, v: 240);
        RequireFrame(frames[1], luma: 41, u: 240, v: 110);

        try
        {
            // 仅含访问单元分隔符（AUD）而无序列参数集的残缺码流无法解出有效图像帧。
            MediaFoundationH264.Decode([Convert.FromHexString("000000010910")]);
            throw new InvalidOperationException("Expected incomplete H.264 data to fail.");
        }
        catch (InvalidDataException)
        {
            var recovered = MediaFoundationH264.Decode([Blue]);
            RequireFrame(recovered.Single(), luma: 41, u: 240, v: 110);
        }

        Console.WriteLine("PASS: Media Foundation H.264 decode, NV12 pixels, drain, and decoder restart after invalid input.");
    }

    /// <summary>
    /// 校验解码输出帧的 64x64 尺寸以及 NV12 亮度（Y）与交错色度（UV）平面的首尾采样值。
    /// </summary>
    private static void RequireFrame(Nv12Frame frame, byte luma, byte u, byte v)
    {
        const int side = 64;
        const int lumaLength = side * side;
        var data = frame.Pixels.Span;
        if (frame.Width != side || frame.Height != side || data.Length != lumaLength * 3 / 2 ||
            data[0] != luma || data[lumaLength - 1] != luma || data[lumaLength] != u ||
            data[lumaLength + 1] != v || data[^2] != u || data[^1] != v)
        {
            throw new InvalidOperationException("Unexpected NV12 dimensions or pixel values.");
        }
    }
}
