using System.Buffers.Binary;

namespace HongChuangLink.Media;

/// <summary>
/// Bit flags carried in a <see cref="MediaFrameHeader"/> that describe how a single media frame
/// must be interpreted and handled by the receiving side.
/// </summary>
[Flags]
public enum MediaFrameFlags : byte
{
    /// <summary>
    /// No flag is set. A frame without <see cref="KeyFrame"/> that also lacks <see cref="CodecConfig"/>
    /// is an ordinary inter frame.
    /// </summary>
    None = 0,

    /// <summary>
    /// Bit 0: the access unit is an IDR key frame and can be used to (re)start a decode session.
    /// </summary>
    KeyFrame = 0x01,

    /// <summary>
    /// Bit 1: the access unit carries codec configuration data (SPS/PPS for H.264).
    /// </summary>
    CodecConfig = 0x02,

    /// <summary>
    /// Bit 2: the frame belongs to a droppable temporal enhancement layer and may be discarded
    /// under bandwidth or CPU pressure without breaking the decode chain.
    /// </summary>
    Droppable = 0x04,

    /// <summary>
    /// Bit 3: the frame is a privacy-mask overlay frame rendered on top of the live video.
    /// </summary>
    PrivacyMask = 0x08,
}

/// <summary>
/// A fixed 32-byte big-endian header that frames one encoded media access unit on the wire.
/// </summary>
/// <remarks>
/// <para>Wire layout, all multi-byte fields in big-endian order:</para>
/// <list type="table">
/// <item><term>[0..1]</term><description>Magic bytes 'H' (0x48) and 'L' (0x4C).</description></item>
/// <item><term>[2]</term><description><see cref="Version"/></description></item>
/// <item><term>[3]</term><description><see cref="Flags"/></description></item>
/// <item><term>[4..7]</term><description><see cref="Seq"/> (UInt32)</description></item>
/// <item><term>[8..15]</term><description><see cref="CaptureTsUs"/> (Int64)</description></item>
/// <item><term>[16..23]</term><description><see cref="EncodeDoneTsUs"/> (Int64)</description></item>
/// <item><term>[24..25]</term><description><see cref="Width"/> (UInt16)</description></item>
/// <item><term>[26..27]</term><description><see cref="Height"/> (UInt16)</description></item>
/// <item><term>[28..29]</term><description><see cref="Rotation"/> (UInt16)</description></item>
/// <item><term>[30]</term><description><see cref="TemporalLayer"/></description></item>
/// <item><term>[31]</term><description><see cref="DegradationLevel"/></description></item>
/// </list>
/// </remarks>
public readonly record struct MediaFrameHeader
{
    /// <summary>
    /// The fixed wire size of the header, in bytes.
    /// </summary>
    public const int Size = 32;

    /// <summary>
    /// The high magic byte written at offset 0: 'H' (0x48).
    /// </summary>
    public const byte MagicH = (byte)'H';

    /// <summary>
    /// The low magic byte written at offset 1: 'L' (0x4C).
    /// </summary>
    public const byte MagicL = (byte)'L';

    /// <summary>
    /// The only header version currently produced and accepted on the wire.
    /// </summary>
    public const byte CurrentVersion = 1;

    /// <summary>
    /// The header format version, written to and read from byte 2.
    /// </summary>
    public byte Version { get; init; }

    /// <summary>
    /// Frame handling flags, written to and read from byte 3.
    /// </summary>
    public MediaFrameFlags Flags { get; init; }

    /// <summary>
    /// A monotonically increasing frame sequence number.
    /// </summary>
    public uint Seq { get; init; }

    /// <summary>
    /// The capture timestamp of the frame, in microseconds.
    /// </summary>
    public long CaptureTsUs { get; init; }

    /// <summary>
    /// The encoder completion timestamp of the frame, in microseconds.
    /// </summary>
    public long EncodeDoneTsUs { get; init; }

    /// <summary>
    /// The encoded frame width in pixels.
    /// </summary>
    public ushort Width { get; init; }

    /// <summary>
    /// The encoded frame height in pixels.
    /// </summary>
    public ushort Height { get; init; }

    /// <summary>
    /// The clockwise rotation of the frame in degrees (0, 90, 180, or 270).
    /// </summary>
    public ushort Rotation { get; init; }

    /// <summary>
    /// The SVC temporal layer the frame belongs to (0 is the base layer).
    /// </summary>
    public byte TemporalLayer { get; init; }

    /// <summary>
    /// The encoder degradation level applied to this frame (0 is no degradation).
    /// </summary>
    public byte DegradationLevel { get; init; }

    /// <summary>
    /// Gets a value indicating whether the frame is an IDR key frame.
    /// </summary>
    public bool IsKeyFrame => (Flags & MediaFrameFlags.KeyFrame) != 0;

    /// <summary>
    /// Gets a value indicating whether the frame carries codec configuration data (SPS/PPS).
    /// </summary>
    public bool HasCodecConfig => (Flags & MediaFrameFlags.CodecConfig) != 0;

    /// <summary>
    /// Gets a value indicating whether the frame may be dropped under resource pressure.
    /// </summary>
    public bool IsDroppable => (Flags & MediaFrameFlags.Droppable) != 0;

    /// <summary>
    /// Gets a value indicating whether the frame is a privacy-mask overlay frame.
    /// </summary>
    public bool IsPrivacyMask => (Flags & MediaFrameFlags.PrivacyMask) != 0;

    /// <summary>
    /// Serializes the header into <paramref name="destination"/> using big-endian byte order.
    /// </summary>
    /// <param name="destination">The buffer that receives the 32 header bytes.</param>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="destination"/> is shorter than <see cref="Size"/>.
    /// </exception>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < Size)
        {
            throw new ArgumentException($"The destination buffer must provide at least {Size} bytes.", nameof(destination));
        }

        destination[0] = MagicH;
        destination[1] = MagicL;
        destination[2] = Version;
        destination[3] = (byte)Flags;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), Seq);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(8, 8), CaptureTsUs);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(16, 8), EncodeDoneTsUs);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(24, 2), Width);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(26, 2), Height);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(28, 2), Rotation);
        destination[30] = TemporalLayer;
        destination[31] = DegradationLevel;
    }

    /// <summary>
    /// Packs the header and a payload into a single wire packet.
    /// </summary>
    /// <param name="payload">The encoded frame bytes that follow the header.</param>
    /// <returns>
    /// A newly allocated array of <see cref="Size"/> + <paramref name="payload"/>.Length bytes
    /// containing the header followed by the payload.
    /// </returns>
    public byte[] ToPacket(ReadOnlySpan<byte> payload)
    {
        byte[] packet = new byte[Size + payload.Length];
        WriteTo(packet.AsSpan(0, Size));
        payload.CopyTo(packet.AsSpan(Size));
        return packet;
    }

    /// <summary>
    /// Attempts to parse a header from the start of a received packet.
    /// </summary>
    /// <param name="packet">The received bytes, starting with a candidate header.</param>
    /// <param name="header">When successful, the parsed header; otherwise the default value.</param>
    /// <param name="payload">When successful, the packet bytes that follow the header; otherwise empty.</param>
    /// <returns>
    /// <see langword="true"/> when the packet is at least <see cref="Size"/> bytes long, starts with the
    /// magic bytes 'H''L', and declares <see cref="CurrentVersion"/>; otherwise <see langword="false"/>.
    /// </returns>
    public static bool TryParse(ReadOnlySpan<byte> packet, out MediaFrameHeader header, out ReadOnlySpan<byte> payload)
    {
        if (packet.Length < Size || packet[0] != MagicH || packet[1] != MagicL || packet[2] != CurrentVersion)
        {
            header = default;
            payload = default;
            return false;
        }

        header = new MediaFrameHeader
        {
            Version = packet[2],
            Flags = (MediaFrameFlags)packet[3],
            Seq = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            CaptureTsUs = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(8, 8)),
            EncodeDoneTsUs = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(16, 8)),
            Width = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(24, 2)),
            Height = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(26, 2)),
            Rotation = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(28, 2)),
            TemporalLayer = packet[30],
            DegradationLevel = packet[31],
        };
        payload = packet.Slice(Size);
        return true;
    }
}
