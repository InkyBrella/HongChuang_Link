using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace HongChuangLink.Media;

/// <summary>
/// A single decoded NV12 video frame exposed over a caller-provided, reusable backing buffer.
/// </summary>
/// <param name="Width">The visible frame width in pixels.</param>
/// <param name="Height">The visible frame height in pixels.</param>
/// <param name="Buffer">
/// The backing array holding the tightly packed NV12 data (Y plane followed by the interleaved UV plane).
/// The array may be larger than <paramref name="ByteLength"/> because it is reused across frames.
/// </param>
/// <param name="ByteLength">The number of valid bytes in <paramref name="Buffer"/>: width * height * 3 / 2.</param>
public readonly record struct DecodedNv12View(int Width, int Height, byte[] Buffer, int ByteLength);

/// <summary>
/// A long-lived streaming H.264 software decoder that keeps a Media Foundation transform open across
/// frames. Feed it one Annex B access unit at a time through <see cref="TryDecode"/> and receive the
/// most recent NV12 frame in a caller-owned reusable buffer.
/// </summary>
/// <remarks>
/// <para>
/// The decoder wraps the software H.264 decoder MFT (CLSID_CMSH264DecoderMFT) and configures an NV12
/// output type. The visible display dimensions are recovered from the media type's aperture attribute
/// when present, so 16-pixel aligned decoder surfaces do not leak green alignment edges into the output.
/// </para>
/// <para>
/// Low-latency mode (CODECAPI_AVLowLatencyMode) is requested on a best-effort basis; when the installed
/// decoder rejects the attribute, decoding continues without it.
/// </para>
/// <para>
/// Instances are not thread-safe: callers must serialize access to <see cref="TryDecode"/>,
/// <see cref="Reset"/>, and <see cref="Dispose"/>.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class StreamingH264Decoder : IDisposable
{
    private static readonly Guid DecoderClass = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid LowLatencyModeKey = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private const int InProcessServer = 1;
    private const int ApartmentAlreadyInitialized = unchecked((int)0x80010106);
    private const long FrameDuration = TimeSpan.TicksPerSecond / 30;

    private readonly bool ownsComApartment;
    private readonly bool mediaFoundationStarted;

    private IMFTransform decoder;
    private int alignedWidth;
    private int alignedHeight;
    private int displayWidth;
    private int displayHeight;
    private bool disposed;

    /// <summary>
    /// Initializes COM and Media Foundation, creates the streaming H.264 decoder transform,
    /// negotiates the NV12 output type, and starts streaming.
    /// </summary>
    /// <exception cref="SharpGenException">Thrown when the decoder transform cannot be created or configured.</exception>
    public StreamingH264Decoder()
    {
        int apartment = CoInitializeEx(0, 0);
        if (apartment < 0 && apartment != ApartmentAlreadyInitialized)
        {
            Marshal.ThrowExceptionForHR(apartment);
        }

        ownsComApartment = apartment >= 0;
        try
        {
            MediaFactory.MFStartup(false).CheckError();
            mediaFoundationStarted = true;
            decoder = CreateDecoder();
        }
        catch
        {
            ReleaseInitialization();
            throw;
        }
    }

    /// <summary>
    /// Submits one Annex B access unit to the decoder and collects every frame that becomes available.
    /// </summary>
    /// <param name="annexBAccessUnit">
    /// A single self-contained Annex B access unit (start codes preserved). An empty span skips
    /// submission and only drains already-decoded output.
    /// </param>
    /// <param name="ptsUs">The presentation timestamp of the access unit, in microseconds.</param>
    /// <param name="reusableNv12Buffer">
    /// A caller-owned array reused for the NV12 output. It is (re)allocated when it is
    /// <see langword="null"/> or smaller than width * height * 3 / 2.
    /// </param>
    /// <param name="frame">
    /// When a frame was decoded, a view over the newest NV12 frame; otherwise the default value.
    /// </param>
    /// <param name="decodeUs">The wall-clock duration of the submit and drain work, in microseconds.</param>
    /// <returns><see langword="true"/> when at least one frame was decoded; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when the decoder has been disposed.</exception>
    /// <exception cref="SharpGenException">Thrown when the transform rejects the input or fails internally.</exception>
    public bool TryDecode(ReadOnlySpan<byte> annexBAccessUnit, long ptsUs, ref byte[]? reusableNv12Buffer, out DecodedNv12View frame, out long decodeUs)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        long startTimestamp = Stopwatch.GetTimestamp();
        bool decoded = DecodeAccessUnit(annexBAccessUnit, ptsUs, ref reusableNv12Buffer, out frame);
        long endTimestamp = Stopwatch.GetTimestamp();
        decodeUs = (endTimestamp - startTimestamp) * 1_000_000L / Stopwatch.Frequency;
        return decoded;
    }

    /// <summary>
    /// Flushes all pending input and output without tearing down the transform. When the flush command
    /// fails, the internal transform is recreated from scratch so the decoder keeps working.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when the decoder has been disposed.</exception>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            decoder.ProcessMessage(TMessageType.MessageCommandFlush, 0);
        }
        catch (SharpGenException)
        {
            decoder.Dispose();
            decoder = CreateDecoder();
        }
    }

    /// <summary>
    /// Releases the decoder transform, shuts Media Foundation down, and balances the COM initialization
    /// performed by the constructor. The method is idempotent and safe to call multiple times.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        decoder.Dispose();
        ReleaseInitialization();
    }

    private bool DecodeAccessUnit(ReadOnlySpan<byte> annexBAccessUnit, long ptsUs, ref byte[]? reusableNv12Buffer, out DecodedNv12View frame)
    {
        frame = default;
        if (annexBAccessUnit.Length > 0)
        {
            SubmitAccessUnit(annexBAccessUnit, ptsUs);
        }

        return DrainOutput(ref reusableNv12Buffer, ref frame);
    }

    private void SubmitAccessUnit(ReadOnlySpan<byte> annexBAccessUnit, long ptsUs)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(annexBAccessUnit.Length);
        buffer.Lock(out nint bytes, out _, out _);
        try
        {
            CopySpanToNativePointer(annexBAccessUnit, bytes);
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = annexBAccessUnit.Length;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = ptsUs * 10;
        sample.SampleDuration = FrameDuration;
        decoder.ProcessInput(0, sample, 0);
    }

    private bool DrainOutput(ref byte[]? reusableNv12Buffer, ref DecodedNv12View frame)
    {
        bool gotFrame = false;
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
            Result result = decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            using var events = output.Events;
            using var returned = supplied is null ? output.Sample : null;
            if (result == ResultCode.TransformNeedMoreInput)
            {
                return gotFrame;
            }

            if (result == ResultCode.TransformStreamChange)
            {
                SelectNv12Output(decoder);
                continue;
            }

            result.CheckError();
            CopyFrame(output.Sample, ref reusableNv12Buffer, ref frame);
            gotFrame = true;
        }
    }

    private void CopyFrame(IMFSample sample, ref byte[]? reusableNv12Buffer, ref DecodedNv12View frame)
    {
        int lumaLength = checked(displayWidth * displayHeight);
        int requiredBytes = checked(lumaLength * 3 / 2);
        byte[]? target = reusableNv12Buffer;
        if (target is null || target.Length < requiredBytes)
        {
            target = new byte[requiredBytes];
            reusableNv12Buffer = target;
        }

        using var buffer = sample.ConvertToContiguousBuffer();
        using var image = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (image is not null)
        {
            CopyFrame2D(image, target, lumaLength);
        }
        else
        {
            CopyFrameContiguous(buffer, target, lumaLength);
        }

        frame = new DecodedNv12View(displayWidth, displayHeight, target, requiredBytes);
    }

    private void CopyFrame2D(IMF2DBuffer image, byte[] target, int lumaLength)
    {
        image.Lock2D(out nint scanline0, out int pitch);
        try
        {
            if (pitch == 0)
            {
                throw new InvalidDataException("The decoder returned an NV12 surface without a stride.");
            }

            // Luma: copy only the visible rows/columns out of the aligned surface.
            CopyRows(scanline0, pitch, 0, displayHeight, displayWidth, target, 0);
            // Chroma: the UV plane starts after the full aligned luma plane, not after the cropped
            // display height. Starting at alignedHeight is what keeps the chroma rows lined up and
            // removes the bottom green band on 16-aligned decoder surfaces.
            CopyRows(scanline0, pitch, alignedHeight, displayHeight / 2, displayWidth, target, lumaLength);
        }
        finally
        {
            image.Unlock2D();
        }
    }

    private void CopyFrameContiguous(IMFMediaBuffer buffer, byte[] target, int lumaLength)
    {
        buffer.Lock(out nint bytes, out _, out int length);
        try
        {
            int alignedLumaLength = checked(alignedWidth * alignedHeight);
            if (length < checked(alignedLumaLength * 3 / 2))
            {
                throw new InvalidDataException("The decoder returned an NV12 buffer smaller than the aligned frame.");
            }

            for (int row = 0; row < displayHeight; row++)
            {
                Marshal.Copy(IntPtr.Add(bytes, row * alignedWidth), target, row * displayWidth, displayWidth);
            }

            for (int row = 0; row < displayHeight / 2; row++)
            {
                Marshal.Copy(IntPtr.Add(bytes, alignedLumaLength + row * alignedWidth), target, lumaLength + row * displayWidth, displayWidth);
            }
        }
        finally
        {
            buffer.Unlock();
        }
    }

    private static void CopyRows(nint scanline0, int pitch, int firstRow, int rows, int width, byte[] target, int destination)
    {
        for (int row = 0; row < rows; row++)
        {
            Marshal.Copy(IntPtr.Add(scanline0, (firstRow + row) * pitch), target, destination + row * width, width);
        }
    }

    private IMFTransform CreateDecoder()
    {
        var interfaceId = typeof(IMFTransform).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(DecoderClass, 0, InProcessServer, interfaceId, out nint pointer));
        var transform = new IMFTransform(pointer);
        try
        {
            TryEnableLowLatency(transform);
            using var inputType = MediaFactory.MFCreateMediaType();
            inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            inputType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264).CheckError();
            transform.SetInputType(0, inputType, 0);
            SelectNv12Output(transform);
            transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
            return transform;
        }
        catch
        {
            transform.Dispose();
            throw;
        }
    }

    private static void TryEnableLowLatency(IMFTransform transform)
    {
        try
        {
            using var attributes = transform.Attributes;
            attributes.Set(LowLatencyModeKey, 1u).CheckError();
        }
        catch (SharpGenException)
        {
            // Low-latency mode is an optional capability; the decoder works without it.
        }
    }

    private void SelectNv12Output(IMFTransform transform)
    {
        for (int index = 0; ; index++)
        {
            using var type = transform.GetOutputAvailableType(0, index);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12)
            {
                continue;
            }

            transform.SetOutputType(0, type, 0);
            ulong frameSize = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            alignedWidth = checked((int)(frameSize >> 32));
            alignedHeight = checked((int)(frameSize & uint.MaxValue));
            displayWidth = alignedWidth;
            displayHeight = alignedHeight;
            if (TryReadDisplayAperture(type, out int apertureWidth, out int apertureHeight) &&
                apertureWidth > 0 && apertureWidth <= alignedWidth &&
                apertureHeight > 0 && apertureHeight <= alignedHeight)
            {
                displayWidth = apertureWidth;
                displayHeight = apertureHeight;
            }

            return;
        }
    }

    private static bool TryReadDisplayAperture(IMFMediaType type, out int width, out int height)
    {
        return TryReadAperture(type, MediaTypeAttributeKeys.MinimumDisplayAperture, out width, out height) ||
            TryReadAperture(type, MediaTypeAttributeKeys.GeometricAperture, out width, out height);
    }

    private static bool TryReadAperture(IMFMediaType type, Guid key, out int width, out int height)
    {
        try
        {
            byte[] blob = type.GetBlob(key);
            if (blob.Length < 16)
            {
                width = 0;
                height = 0;
                return false;
            }

            // MFVideoArea: OffsetX(short frac, short val), OffsetY(short frac, short val),
            // Area(int cx, int cy) - the display extent lives in the trailing 8 bytes.
            width = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(8, 4));
            height = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(12, 4));
            return true;
        }
        catch (SharpGenException)
        {
            width = 0;
            height = 0;
            return false;
        }
    }

    private void ReleaseInitialization()
    {
        if (mediaFoundationStarted)
        {
            try
            {
                MediaFactory.MFShutdown().CheckError();
            }
            catch (SharpGenException)
            {
                // Shutdown is best effort during teardown.
            }
        }

        if (ownsComApartment)
        {
            CoUninitialize();
        }
    }

    private static void CopySpanToNativePointer(ReadOnlySpan<byte> source, nint destination)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(source.Length);
        try
        {
            source.CopyTo(rented);
            Marshal.Copy(rented, 0, destination, source.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, int flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid classId, nint outer, int context, in Guid interfaceId, out nint instance);
}

/// <summary>
/// Converts tightly packed NV12 frames to BGRA using the limited-range BT.601 formula with a
/// SIMD-accelerated fast path and an allocation-free scalar fallback.
/// </summary>
public static class Nv12ToBgraConverter
{
    private static readonly Vector128<byte> EvenChromaMask = Vector128.Create(
        (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0,
        (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0);
    private static readonly Vector128<byte> OddChromaMask = Vector128.Create(
        0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF,
        0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF, 0, (byte)0xFF);
    private static readonly Vector128<int> LumaOffset = Vector128.Create(16);
    private static readonly Vector128<int> ChromaOffset = Vector128.Create(128);
    private static readonly Vector128<int> ClampHigh = Vector128.Create(255);
    private static readonly Vector128<byte> OpaqueAlpha = Vector128.Create((byte)255);

    /// <summary>
    /// Converts one NV12 frame into tightly packed 32-bit BGRA pixels, fully opaque (A = 255).
    /// </summary>
    /// <param name="nv12">
    /// The tightly packed NV12 source: a width * height Y plane followed by a width * height / 2
    /// interleaved UV plane. Both width and height must be even.
    /// </param>
    /// <param name="width">The frame width in pixels. Must be positive and even.</param>
    /// <param name="height">The frame height in pixels. Must be positive and even.</param>
    /// <param name="bgraDestination">
    /// The destination buffer receiving width * height * 4 bytes of BGRA output.
    /// </param>
    /// <param name="convertUs">The wall-clock duration of the conversion, in microseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="width"/> or <paramref name="height"/> is not positive.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="width"/> or <paramref name="height"/> is odd, when
    /// <paramref name="nv12"/> is shorter than width * height * 3 / 2, or when
    /// <paramref name="bgraDestination"/> is shorter than width * height * 4.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The output uses the limited-range BT.601 formula: C = max(0, Y - 16), D = U - 128, E = V - 128,
    /// R = clamp((298*C + 409*E + 128) >> 8), G = clamp((298*C - 100*D - 208*E + 128) >> 8),
    /// B = clamp((298*C + 516*D + 128) >> 8).
    /// </para>
    /// <para>
    /// When SSE2 is available the conversion processes eight pixels per iteration with vectorized
    /// arithmetic; row tails and hosts without SSE2 use a scalar loop. Both paths produce identical
    /// pixel values and neither allocates.
    /// </para>
    /// </remarks>
    public static void Convert(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> bgraDestination, out long convertUs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if ((width & 1) != 0)
        {
            throw new ArgumentException("NV12 frames require an even width.", nameof(width));
        }

        if ((height & 1) != 0)
        {
            throw new ArgumentException("NV12 frames require an even height.", nameof(height));
        }

        long requiredNv12 = (long)width * height * 3 / 2;
        if (nv12.Length < requiredNv12)
        {
            throw new ArgumentException($"The NV12 source needs at least {requiredNv12} bytes for a {width}x{height} frame.", nameof(nv12));
        }

        long requiredBgra = (long)width * height * 4;
        if (bgraDestination.Length < requiredBgra)
        {
            throw new ArgumentException($"The BGRA destination needs at least {requiredBgra} bytes for a {width}x{height} frame.", nameof(bgraDestination));
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        if (Sse2.IsSupported)
        {
            ConvertSse2(nv12, width, height, bgraDestination);
        }
        else
        {
            ConvertScalar(nv12, width, height, bgraDestination);
        }

        long endTimestamp = Stopwatch.GetTimestamp();
        convertUs = (endTimestamp - startTimestamp) * 1_000_000L / Stopwatch.Frequency;
    }

    private static void ConvertSse2(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> bgraDestination)
    {
        var zeroBytes = Vector128<byte>.Zero;
        var zero = Vector128<int>.Zero;
        int lumaLength = width * height;

        for (int y = 0; y < height; y++)
        {
            int yRow = y * width;
            int uvRow = lumaLength + (y >> 1) * width;
            int destinationRow = yRow * 4;
            int x = 0;
            for (; x + 8 <= width; x += 8)
            {
                ulong y8 = MemoryMarshal.Read<ulong>(nv12.Slice(yRow + x));
                ulong uv8 = MemoryMarshal.Read<ulong>(nv12.Slice(uvRow + x));
                var yBytes = Vector128.Create(y8).AsByte();
                var uvBytes = Vector128.Create(uv8).AsByte();

                // Deinterleave chroma into u/u and v/v byte pairs so each pixel owns one lane.
                var uPairs = Sse2.Or(
                    Sse2.And(uvBytes, EvenChromaMask),
                    Sse2.ShiftLeftLogical(uvBytes.AsUInt16(), 8).AsByte());
                var vPairs = Sse2.Or(
                    Sse2.And(uvBytes, OddChromaMask),
                    Sse2.ShiftRightLogical(uvBytes.AsUInt16(), 8).AsByte());

                var yShorts = Sse2.UnpackLow(yBytes, zeroBytes).AsInt16();
                var uShorts = Sse2.UnpackLow(uPairs, zeroBytes).AsInt16();
                var vShorts = Sse2.UnpackLow(vPairs, zeroBytes).AsInt16();

                (var yLo, var yHi) = Vector128.Widen(yShorts);
                (var uLo, var uHi) = Vector128.Widen(uShorts);
                (var vLo, var vHi) = Vector128.Widen(vShorts);

                var pixels0To3 = ConvertQuad(yLo, uLo, vLo, zero);
                var pixels4To7 = ConvertQuad(yHi, uHi, vHi, zero);
                pixels0To3.CopyTo(bgraDestination.Slice(destinationRow + x * 4, 16));
                pixels4To7.CopyTo(bgraDestination.Slice(destinationRow + x * 4 + 16, 16));
            }

            for (; x < width; x++)
            {
                ConvertScalarPixel(nv12, bgraDestination, yRow + x, uvRow + (x & ~1), destinationRow + x * 4);
            }
        }
    }

    private static Vector128<byte> ConvertQuad(Vector128<int> y, Vector128<int> u, Vector128<int> v, Vector128<int> zero)
    {
        var c = Vector128.Max(y - LumaOffset, zero);
        var d = u - ChromaOffset;
        var e = v - ChromaOffset;
        var r = Vector128.Min(Vector128.Max((c * 298 + e * 409 + ChromaOffset) >> 8, zero), ClampHigh);
        var g = Vector128.Min(Vector128.Max((c * 298 - d * 100 - e * 208 + ChromaOffset) >> 8, zero), ClampHigh);
        var b = Vector128.Min(Vector128.Max((c * 298 + d * 516 + ChromaOffset) >> 8, zero), ClampHigh);

        var rWords = Vector128.Narrow(r, r);
        var gWords = Vector128.Narrow(g, g);
        var bWords = Vector128.Narrow(b, b);
        var rBytes = Sse2.PackUnsignedSaturate(rWords, rWords).AsByte();
        var gBytes = Sse2.PackUnsignedSaturate(gWords, gWords).AsByte();
        var bBytes = Sse2.PackUnsignedSaturate(bWords, bWords).AsByte();
        var bg = Sse2.UnpackLow(bBytes, gBytes);
        var ra = Sse2.UnpackLow(rBytes, OpaqueAlpha);
        return Sse2.UnpackLow(bg.AsInt16(), ra.AsInt16()).AsByte();
    }

    private static void ConvertScalar(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> bgraDestination)
    {
        int lumaLength = width * height;
        for (int y = 0; y < height; y++)
        {
            int yRow = y * width;
            int uvRow = lumaLength + (y >> 1) * width;
            int destinationRow = yRow * 4;
            for (int x = 0; x < width; x++)
            {
                ConvertScalarPixel(nv12, bgraDestination, yRow + x, uvRow + (x & ~1), destinationRow + x * 4);
            }
        }
    }

    private static void ConvertScalarPixel(ReadOnlySpan<byte> nv12, Span<byte> bgraDestination, int lumaIndex, int chromaIndex, int destinationIndex)
    {
        int c = Math.Max(nv12[lumaIndex] - 16, 0);
        int d = nv12[chromaIndex] - 128;
        int e = nv12[chromaIndex + 1] - 128;
        bgraDestination[destinationIndex] = ClampToByte((298 * c + 516 * d + 128) >> 8);
        bgraDestination[destinationIndex + 1] = ClampToByte((298 * c - 100 * d - 208 * e + 128) >> 8);
        bgraDestination[destinationIndex + 2] = ClampToByte((298 * c + 409 * e + 128) >> 8);
        bgraDestination[destinationIndex + 3] = 255;
    }

    private static byte ClampToByte(int value)
    {
        return (byte)Math.Clamp(value, 0, 255);
    }
}
