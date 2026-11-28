using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace IpadDisplay.Core.Media;

public enum FlvPacketKind
{
    SequenceHeader,
    Frame,
    SequenceEnd,
}

public readonly record struct FlvVideoPacket(FlvPacketKind Kind, VideoCodec Codec, bool IsKeyframe, uint TimestampMs, byte[] Data);

/// <summary>
/// Streaming FLV demuxer for ffmpeg's flv muxer output (legacy AVC tags and "enhanced FLV" HEVC tags).
///
/// Why FLV instead of a raw Annex-B elementary stream: with ddagrab dup_frames=0 a static desktop produces no
/// new frames, and in a raw Annex-B stream the end of an access unit is only known when the next one starts.
/// That would hold back the last change on screen until something else changes. FLV writes every packet
/// immediately with an explicit size and keyframe flag, so each frame is forwarded the moment it is encoded.
/// </summary>
public sealed class FlvReader
{
    private const int MaxTagSize = 16 * 1024 * 1024;
    private readonly Stream _stream;

    public FlvReader(Stream stream) => _stream = stream;

    public long BytesRead { get; private set; }

    public async IAsyncEnumerable<FlvVideoPacket> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var header = new byte[9];
        if (!await ReadExactAsync(header, ct)) yield break;
        if (header[0] != 'F' || header[1] != 'L' || header[2] != 'V')
            throw new FormatException("Not an FLV stream (bad signature). Is ffmpeg writing something else to stdout?");
        var dataOffset = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
        if (dataOffset > 9)
        {
            var skip = new byte[dataOffset - 9];
            if (!await ReadExactAsync(skip, ct)) yield break;
        }
        var prev = new byte[4];
        if (!await ReadExactAsync(prev, ct)) yield break;

        var tagHeader = new byte[11];
        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(tagHeader, ct)) yield break;
            int type = tagHeader[0] & 0x1F;
            int size = tagHeader[1] << 16 | tagHeader[2] << 8 | tagHeader[3];
            uint ts = (uint)(tagHeader[4] << 16 | tagHeader[5] << 8 | tagHeader[6] | tagHeader[7] << 24);
            if (size > MaxTagSize) throw new FormatException($"FLV tag too large ({size} bytes); stream is corrupt.");
            var body = new byte[size];
            if (!await ReadExactAsync(body, ct)) yield break;
            if (!await ReadExactAsync(prev, ct)) yield break;

            if (type != 9 || size < 1) continue; // only video tags matter
            var pkt = ParseVideoTag(body, ts);
            if (pkt.HasValue) yield return pkt.Value;
        }
    }

    internal static FlvVideoPacket? ParseVideoTag(byte[] body, uint ts)
    {
        byte b0 = body[0];
        if ((b0 & 0x80) != 0)
        {
            // Enhanced RTMP/FLV: [IsExHeader:1][FrameType:3][PacketType:4][FourCC:4]...
            if (body.Length < 5) return null;
            int frameType = (b0 >> 4) & 0x07;
            int packetType = b0 & 0x0F;
            var fourcc = System.Text.Encoding.ASCII.GetString(body, 1, 4);
            VideoCodec codec;
            if (fourcc is "hvc1") codec = VideoCodec.Hevc;
            else if (fourcc is "avc1") codec = VideoCodec.H264;
            else return null; // av01 / vp09 etc. are not produced by our pipeline
            if (frameType == 5) return null; // command frame
            switch (packetType)
            {
                case 0: // SequenceStart
                    return new FlvVideoPacket(FlvPacketKind.SequenceHeader, codec, false, ts, body[5..]);
                case 1: // CodedFrames (3-byte composition time follows)
                    if (body.Length < 8) return null;
                    return new FlvVideoPacket(FlvPacketKind.Frame, codec, frameType == 1, ts, body[8..]);
                case 3: // CodedFramesX (no composition time)
                    return new FlvVideoPacket(FlvPacketKind.Frame, codec, frameType == 1, ts, body[5..]);
                case 2: // SequenceEnd
                    return new FlvVideoPacket(FlvPacketKind.SequenceEnd, codec, false, ts, Array.Empty<byte>());
                default:
                    return null; // metadata / multitrack: not used
            }
        }
        else
        {
            // Legacy: [FrameType:4][CodecID:4][AVCPacketType:8][CompositionTime:24]
            int frameType = b0 >> 4;
            int codecId = b0 & 0x0F;
            VideoCodec codec;
            if (codecId == 7) codec = VideoCodec.H264;
            else if (codecId == 12) codec = VideoCodec.Hevc; // non-standard legacy HEVC id used by some builds
            else return null;
            if (frameType == 5 || body.Length < 5) return null;
            return body[1] switch
            {
                0 => new FlvVideoPacket(FlvPacketKind.SequenceHeader, codec, false, ts, body[5..]),
                1 => new FlvVideoPacket(FlvPacketKind.Frame, codec, frameType == 1, ts, body[5..]),
                2 => new FlvVideoPacket(FlvPacketKind.SequenceEnd, codec, false, ts, Array.Empty<byte>()),
                _ => null,
            };
        }
    }

    private async ValueTask<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException($"FLV stream ended in the middle of a tag ({read}/{buffer.Length} bytes).");
            }
            read += n;
        }
        BytesRead += read;
        return true;
    }
}
