using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace HongChuangLink.Media;

/// <summary>
/// 解码器输出的紧凑 NV12 视频帧（YUV 4:2:0 半平面布局：前 Width * Height 字节为亮度 Y 平面，后接宽高减半的交错 UV 色度平面）。
/// </summary>
public sealed record Nv12Frame(int Width, int Height, ReadOnlyMemory<byte> Pixels);

/// <summary>
/// Annex B H.264 裸流离线语法剖析与抽样解码检验报告，记录字节长度、各类关键 NALU（SPS/PPS/IDR/非 IDR VCL）计数、
/// 访问单元（AU）总数、Media Foundation 实际解码输出帧数、画面分辨率以及亮度平面非全零校验结果。
/// </summary>
public sealed record H264StreamInspection(int TotalBytes, int NaluCount, int SpsCount, int PpsCount, int IdrCount,
    int NonIdrVclCount, int AccessUnitCount, int DecodedFrameCount, int Width, int Height, bool HasNonZeroLuma);

/// <summary>
/// 基于 Windows Media Foundation 系统内置 H.264 MFT 解码器（CLSID_CMSH264DecoderMFT）的离线码流检查器与 Annex B 语法切分器。
/// 负责在不依赖第三方编解码库的前提下完成原始起始码扫描、访问单元（Access Unit）边界重组、有限帧离线解码验证及首帧位图导出。
/// </summary>
public static class MediaFoundationH264
{
    private static readonly Guid DecoderClass = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private const int InProcessServer = 1;
    private const int ApartmentAlreadyInitialized = unchecked((int)0x80010106);
    private const long FrameDuration = TimeSpan.TicksPerSecond / 30;

    private readonly record struct NaluRange(int Start, int HeaderOffset, int End);

    /// <summary>
    /// 使用进程内 Windows Media Foundation H.264 MFT 同步解码一组已切分的 Annex B 访问单元序列（默认按 30 fps 合成采样时间戳）。
    /// 自动管理当前线程 COM 套间与 MF 运行时生命周期（兼容调用线程已处于不同 COM 套间模式的 RPC_E_CHANGED_MODE 场景）。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<Nv12Frame> Decode(IReadOnlyList<byte[]> accessUnits)
    {
        ArgumentNullException.ThrowIfNull(accessUnits);
        if (accessUnits.Count == 0)
        {
            throw new ArgumentException("Provide at least one H.264 access unit.", nameof(accessUnits));
        }

        int apartment = CoInitializeEx(0, 0);
        if (apartment < 0 && apartment != ApartmentAlreadyInitialized)
        {
            Marshal.ThrowExceptionForHR(apartment);
        }

        try
        {
            MediaFactory.MFStartup(false).CheckError();
            try
            {
                return DecodeStream(accessUnits);
            }
            finally
            {
                MediaFactory.MFShutdown().CheckError();
            }
        }
        finally
        {
            if (apartment >= 0)
            {
                CoUninitialize();
            }
        }
    }

    /// <summary>
    /// 扫描 3 字节（00 00 01）或 4 字节（00 00 00 01）起始码，将连续 Annex B H.264 裸字节流切分为自包含的访问单元（Access Unit）：
    /// AUD（Type 9）、SEI、SPS（Type 7）、PPS（Type 8）等前缀非 VCL 单元保持附着在其后紧邻的图像帧上；
    /// 当遇到新的 AUD、在已有 VCL 后出现非 VCL 单元、或下一个 VCL 切片头中的首宏块地址（first_mb_in_slice）为 0 时触发切分，
    /// 并原样保留起始码以便逐帧独立送入 MFT 解码器。
    /// </summary>
    public static IReadOnlyList<byte[]> SplitAccessUnits(ReadOnlySpan<byte> annexB)
    {
        var nalus = ParseNalus(annexB);
        var units = new List<byte[]>();
        var current = new List<NaluRange>();
        var hasVcl = false;

        foreach (var range in nalus)
        {
            if (range.End <= range.HeaderOffset)
            {
                continue;
            }

            var type = annexB[range.HeaderOffset] & 0x1F;
            var isVcl = type is 1 or 2 or 3 or 4 or 5;
            var flush = type == 9 && current.Count > 0 ||
                (isVcl && hasVcl && StartsNewPicture(annexB, range)) ||
                (!isVcl && hasVcl);
            if (flush)
            {
                AppendUnit(units, annexB, current, hasVcl);
                current.Clear();
                hasVcl = false;
            }

            current.Add(range);
            if (isVcl)
            {
                hasVcl = true;
            }
        }

        AppendUnit(units, annexB, current, hasVcl);
        return units;
    }

    private static void AppendUnit(List<byte[]> units, ReadOnlySpan<byte> annexB, List<NaluRange> current,
        bool hasVcl)
    {
        if (!hasVcl || current.Count == 0)
        {
            return;
        }

        var total = 0;
        foreach (var range in current)
        {
            total += range.End - range.Start;
        }

        var unit = new byte[total];
        var offset = 0;
        foreach (var range in current)
        {
            var length = range.End - range.Start;
            annexB[range.Start..range.End].CopyTo(unit.AsSpan(offset));
            offset += length;
        }

        units.Add(unit);
    }

    /// <summary>
    /// 对 Annex B H.264 字节流执行离线结构剖析与抽样解码检验：
    /// 统计 SPS/PPS/IDR/非 IDR 切片分布，自动对齐至首个包含 SPS 或 IDR 的解码同步点截取最多 maxFramesToDecode 个访问单元进行 MFT 解码，
    /// 校验输出帧亮度平面是否包含有效非零像素，并可选将首帧转换为标准 24 位顶向下 BMP 文件落盘核验。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static H264StreamInspection InspectAnnexBStream(ReadOnlySpan<byte> annexB, int maxFramesToDecode = 60,
        string? firstFrameBmpPath = null)
    {
        var nalus = ParseNalus(annexB);
        var spsCount = 0;
        var ppsCount = 0;
        var idrCount = 0;
        var nonIdrVclCount = 0;
        foreach (var range in nalus)
        {
            if (range.End <= range.HeaderOffset)
            {
                continue;
            }

            switch (annexB[range.HeaderOffset] & 0x1F)
            {
                case 7:
                    spsCount++;
                    break;
                case 8:
                    ppsCount++;
                    break;
                case 5:
                    idrCount++;
                    break;
                case 1:
                    nonIdrVclCount++;
                    break;
            }
        }

        var accessUnits = SplitAccessUnits(annexB);
        var startIndex = 0;
        for (var index = 0; index < accessUnits.Count; index++)
        {
            if (AccessUnitContainsNaluType(accessUnits[index], 7) || AccessUnitContainsNaluType(accessUnits[index], 5))
            {
                startIndex = index;
                break;
            }
        }

        var limit = Math.Max(1, maxFramesToDecode);
        var selected = new List<byte[]>();
        for (var index = startIndex; index < accessUnits.Count && selected.Count < limit; index++)
        {
            selected.Add(accessUnits[index]);
        }

        IReadOnlyList<Nv12Frame> frames = selected.Count == 0 ? Array.Empty<Nv12Frame>() : Decode(selected);
        var hasNonZeroLuma = false;
        foreach (var frame in frames)
        {
            if (ContainsNonZeroLuma(frame))
            {
                hasNonZeroLuma = true;
                break;
            }
        }

        if (!string.IsNullOrEmpty(firstFrameBmpPath) && frames.Count > 0)
        {
            WriteBmp(firstFrameBmpPath, frames[0]);
        }

        return new H264StreamInspection(
            annexB.Length,
            nalus.Count,
            spsCount,
            ppsCount,
            idrCount,
            nonIdrVclCount,
            accessUnits.Count,
            frames.Count,
            frames.Count > 0 ? frames[0].Width : 0,
            frames.Count > 0 ? frames[0].Height : 0,
            hasNonZeroLuma);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<Nv12Frame> DecodeStream(IReadOnlyList<byte[]> accessUnits)
    {
        var interfaceId = typeof(IMFTransform).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(DecoderClass, 0, InProcessServer, interfaceId, out nint pointer));
        using var decoder = new IMFTransform(pointer);
        using var inputType = MediaFactory.MFCreateMediaType();
        inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        inputType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264).CheckError();
        decoder.SetInputType(0, inputType, 0);
        var dimensions = SelectNv12(decoder);
        var frames = new List<Nv12Frame>();

        decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        try
        {
            for (int index = 0; index < accessUnits.Count; index++)
            {
                byte[] accessUnit = accessUnits[index];
                if (accessUnit is null || accessUnit.Length == 0)
                {
                    throw new ArgumentException("H.264 access units must contain data.", nameof(accessUnits));
                }

                using var buffer = MediaFactory.MFCreateMemoryBuffer(accessUnit.Length);
                buffer.Lock(out nint bytes, out _, out _);
                try
                {
                    Marshal.Copy(accessUnit, 0, bytes, accessUnit.Length);
                }
                finally
                {
                    buffer.Unlock();
                }
                buffer.CurrentLength = accessUnit.Length;
                using var sample = MediaFactory.MFCreateSample();
                sample.AddBuffer(buffer);
                sample.SampleTime = index * FrameDuration;
                sample.SampleDuration = FrameDuration;

                decoder.ProcessInput(0, sample, 0);
                ReadAvailableFrames(decoder, frames, ref dimensions);
            }

            // 流末尾发送 EndOfStream 与 Drain 命令，强制 MFT 排空内部重排队列中缓存的延迟输出帧。
            decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
            decoder.ProcessMessage(TMessageType.MessageCommandDrain, 0);
            ReadAvailableFrames(decoder, frames, ref dimensions);
        }
        finally
        {
            decoder.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
        }

        return frames.Count > 0 ? frames : throw new InvalidDataException("The H.264 input produced no frames.");
    }

    [SupportedOSPlatform("windows")]
    private static (int Width, int Height) SelectNv12(IMFTransform decoder)
    {
        for (int index = 0; ; index++)
        {
            using var type = decoder.GetOutputAvailableType(0, index);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12)
            {
                continue;
            }

            decoder.SetOutputType(0, type, 0);
            ulong size = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            return (checked((int)(size >> 32)), checked((int)(size & uint.MaxValue)));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReadAvailableFrames(IMFTransform decoder, List<Nv12Frame> frames,
        ref (int Width, int Height) dimensions)
    {
        while (true)
        {
            var info = decoder.GetOutputStreamInfo(0);
            var flags = (OutputStreamInfoFlags)info.Flags;
            using var supplied = flags.HasFlag(OutputStreamInfoFlags.OutputStreamProvidesSamples) ||
                flags.HasFlag(OutputStreamInfoFlags.OutputStreamCanProvideSamples)
                ? null
                : MediaFactory.MFCreateSample();
            if (supplied is not null)
            {
                using var buffer = info.Alignment == 0
                    ? MediaFactory.MFCreateMemoryBuffer(info.Size)
                    : MediaFactory.MFCreateAlignedMemoryBuffer(info.Size, info.Alignment - 1);
                supplied.AddBuffer(buffer);
            }

            var output = new OutputDataBuffer { StreamID = 0, Sample = supplied };
            var result = decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            using var events = output.Events;
            using var returned = supplied is null ? output.Sample : null;
            if (result == ResultCode.TransformNeedMoreInput)
            {
                return;
            }
            // 当 SPS 参数集触发解码器输出分辨率或表面格式动态变更时，重新枚举并绑定 NV12 输出媒体类型。
            if (result == ResultCode.TransformStreamChange)
            {
                dimensions = SelectNv12(decoder);
                continue;
            }

            result.CheckError();
            frames.Add(CopyFrame(output.Sample, dimensions.Width, dimensions.Height));
        }
    }

    [SupportedOSPlatform("windows")]
    private static Nv12Frame CopyFrame(IMFSample sample, int width, int height)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        using var image = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        byte[] pixels = new byte[checked(width * height * 3 / 2)];
        if (image is not null)
        {
            if (image.ContiguousLength == pixels.Length)
            {
                image.ContiguousCopyTo(pixels, pixels.Length);
            }
            else
            {
                CopyFrame2D(image, pixels, width, height);
            }
        }
        else
        {
            buffer.Lock(out nint bytes, out _, out int length);
            try
            {
                if (length < pixels.Length)
                {
                    throw new InvalidDataException("The decoder returned an NV12 buffer smaller than the frame.");
                }

                Marshal.Copy(bytes, pixels, 0, pixels.Length);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        return new Nv12Frame(width, height, pixels);
    }

    [SupportedOSPlatform("windows")]
    private static void CopyFrame2D(IMF2DBuffer image, byte[] pixels, int width, int height)
    {
        image.Lock2D(out nint scanline0, out int pitch);
        try
        {
            if (pitch == 0)
            {
                throw new InvalidDataException("The decoder returned an NV12 surface without a stride.");
            }

            // Y 亮度平面与交错 UV 色度平面共享同一行步幅（pitch），逐行按实际画面宽度拷贝以剥离硬件解码表面的内存对齐填充字节；负步幅表示自底向上布局。
            CopyPlane(scanline0, pitch, 0, height, width, pixels, 0);
            CopyPlane(scanline0, pitch, height, height / 2, width, pixels, width * height);
        }
        finally
        {
            image.Unlock2D();
        }
    }

    private static void CopyPlane(nint scanline0, int pitch, int firstRow, int rows, int width, byte[] pixels,
        int destination)
    {
        for (var row = 0; row < rows; row++)
        {
            var source = IntPtr.Add(scanline0, (firstRow + row) * pitch);
            Marshal.Copy(source, pixels, destination + row * width, width);
        }
    }

    private static bool ContainsNonZeroLuma(Nv12Frame frame)
    {
        var span = frame.Pixels.Span;
        var limit = Math.Min(frame.Width * frame.Height, span.Length);
        for (var index = 0; index < limit; index++)
        {
            if (span[index] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteBmp(string path, Nv12Frame frame)
    {
        var width = frame.Width;
        var height = frame.Height;
        var stride = (width * 3 + 3) & ~3;
        var imageSize = checked(stride * height);
        var fileSize = checked(54 + imageSize);
        var bytes = new byte[fileSize];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), -height);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), imageSize);

        var pixels = frame.Pixels.Span;
        var lumaLength = width * height;
        for (var y = 0; y < height; y++)
        {
            var rowStart = 54 + y * stride;
            var uvRow = lumaLength + (y / 2) * width;
            for (var x = 0; x < width; x++)
            {
                var luma = pixels[y * width + x];
                var uvIndex = uvRow + (x & ~1);
                byte u = 128;
                byte v = 128;
                if (uvIndex + 1 < pixels.Length)
                {
                    u = pixels[uvIndex];
                    v = pixels[uvIndex + 1];
                }

                YuvToBgr(luma, u, v, out var r, out var g, out var b);
                var target = rowStart + x * 3;
                bytes[target] = b;
                bytes[target + 1] = g;
                bytes[target + 2] = r;
            }
        }

        File.WriteAllBytes(path, bytes);
    }

    private static void YuvToBgr(byte luma, byte u, byte v, out byte r, out byte g, out byte b)
    {
        var c = luma - 16;
        var d = u - 128;
        var e = v - 128;
        r = ClampToByte((298 * c + 409 * e + 128) >> 8);
        g = ClampToByte((298 * c - 100 * d - 208 * e + 128) >> 8);
        b = ClampToByte((298 * c + 516 * d + 128) >> 8);
    }

    private static byte ClampToByte(int value) => (byte)Math.Clamp(value, 0, 255);

    private static bool AccessUnitContainsNaluType(byte[] accessUnit, int naluType)
    {
        foreach (var range in ParseNalus(accessUnit))
        {
            if (range.End > range.HeaderOffset && (accessUnit[range.HeaderOffset] & 0x1F) == naluType)
            {
                return true;
            }
        }

        return false;
    }

    // 扫描字节流中的 00 00 01 起始码前缀（若前一字节为 00 则合并为 4 字节 00 00 00 01 起始码），定位全部 NALU 起止区间。
    private static List<NaluRange> ParseNalus(ReadOnlySpan<byte> data)
    {
        var result = new List<NaluRange>();
        var pendingStart = -1;
        var pendingHeader = 0;
        var position = 0;
        while (position + 3 <= data.Length)
        {
            if (data[position] == 0 && data[position + 1] == 0 && data[position + 2] == 1)
            {
                var start = position > 0 && data[position - 1] == 0 ? position - 1 : position;
                if (pendingStart >= 0)
                {
                    AddNalu(result, data, pendingStart, pendingHeader, start);
                }

                pendingStart = start;
                pendingHeader = position + 3;
                position += 3;
            }
            else
            {
                position++;
            }
        }

        if (pendingStart >= 0)
        {
            AddNalu(result, data, pendingStart, pendingHeader, data.Length);
        }

        return result;
    }

    private static void AddNalu(List<NaluRange> result, ReadOnlySpan<byte> data, int start, int header, int end)
    {
        while (end > header && data[end - 1] == 0)
        {
            end--;
        }

        if (end > header)
        {
            result.Add(new NaluRange(start, header, end));
        }
    }

    // 解析 VCL 切片头首字段 first_mb_in_slice（无符号指数哥伦布编码 ue(v)）：值为 0 代表新帧首个宏块切片，大于 0 代表同一帧的分片续接。
    private static bool StartsNewPicture(ReadOnlySpan<byte> data, NaluRange range)
    {
        var firstMb = ReadUnsignedExpGolomb(data, range.HeaderOffset + 1, range.End);
        return firstMb <= 0;
    }

    // 按 H.264 规范 9.1 节读取单个无符号零阶指数哥伦布码元 ue(v)：统计前导零比特数 M 后再读取 M 位尾数，编码值为 (2^M - 1) + 尾数。
    private static int ReadUnsignedExpGolomb(ReadOnlySpan<byte> data, int start, int end)
    {
        var bitPosition = 0;
        var zeros = 0;
        while (true)
        {
            var byteIndex = start + (bitPosition >> 3);
            if (byteIndex >= end || zeros > 31)
            {
                return -1;
            }

            var bit = (data[byteIndex] >> (7 - (bitPosition & 7))) & 1;
            bitPosition++;
            if (bit == 0)
            {
                zeros++;
                continue;
            }

            break;
        }

        long remainder = 0;
        for (var index = 0; index < zeros; index++)
        {
            var byteIndex = start + (bitPosition >> 3);
            if (byteIndex >= end)
            {
                return -1;
            }

            var bit = (data[byteIndex] >> (7 - (bitPosition & 7))) & 1;
            bitPosition++;
            remainder = (remainder << 1) | (uint)bit;
        }

        var value = ((1L << zeros) - 1) + remainder;
        return value > int.MaxValue ? -1 : (int)value;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, int flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid classId, nint outer, int context, in Guid interfaceId,
        out nint instance);
}
