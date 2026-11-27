using System.Text;

namespace IpadDisplay.Core.Media;

public enum VideoCodec
{
    H264,
    Hevc,
}

/// <summary>
/// Decoder configuration derived from the FLV sequence header (avcC / hvcC record).
/// Sent to the browser as the WebCodecs <c>VideoDecoderConfig</c> (codec string + description).
/// Frames are then passed through unchanged as length-prefixed NAL units ("avc"/"hevc" format).
/// </summary>
public sealed record VideoConfig(VideoCodec Codec, string CodecString, byte[] Description, int NalLengthSize)
{
    public static VideoConfig FromAvcC(byte[] avcC)
    {
        if (avcC.Length < 7 || avcC[0] != 1) throw new FormatException($"Invalid avcC record (length {avcC.Length}).");
        var codec = $"avc1.{avcC[1]:X2}{avcC[2]:X2}{avcC[3]:X2}";
        return new VideoConfig(VideoCodec.H264, codec, avcC, (avcC[4] & 0x03) + 1);
    }

    public static VideoConfig FromHvcC(byte[] hvcC)
    {
        if (hvcC.Length < 23 || hvcC[0] != 1) throw new FormatException($"Invalid hvcC record (length {hvcC.Length}).");
        return new VideoConfig(VideoCodec.Hevc, HevcCodecString(hvcC), hvcC, (hvcC[21] & 0x03) + 1);
    }

    /// <summary>
    /// RFC 6381 / ISO 14496-15 Annex E codec string, e.g. "hvc1.1.6.L153.B0".
    /// </summary>
    internal static string HevcCodecString(byte[] hvcC)
    {
        int profileSpace = hvcC[1] >> 6;
        bool highTier = (hvcC[1] & 0x20) != 0;
        int profileIdc = hvcC[1] & 0x1F;
        uint compat = (uint)(hvcC[2] << 24 | hvcC[3] << 16 | hvcC[4] << 8 | hvcC[5]);
        int level = hvcC[12];

        // Compatibility flags are written in reverse bit order.
        uint reversed = 0;
        for (int i = 0; i < 32; i++)
        {
            if ((compat & (1u << i)) != 0) reversed |= 1u << (31 - i);
        }

        var sb = new StringBuilder("hvc1.");
        if (profileSpace > 0) sb.Append((char)('A' + profileSpace - 1));
        sb.Append(profileIdc).Append('.');
        sb.Append(reversed.ToString("X")).Append('.');
        sb.Append(highTier ? 'H' : 'L').Append(level);

        // Six constraint bytes, trailing zero bytes omitted.
        int last = -1;
        for (int i = 0; i < 6; i++) if (hvcC[6 + i] != 0) last = i;
        for (int i = 0; i <= last; i++) sb.Append('.').Append(hvcC[6 + i].ToString("X"));
        return sb.ToString();
    }

    /// <summary>
    /// Builds an avcC record from in-band SPS/PPS (fallback for encoders that do not emit global headers).
    /// </summary>
    public static byte[]? BuildAvcCFromNalus(IEnumerable<ReadOnlyMemory<byte>> nalus)
    {
        var sps = new List<byte[]>();
        var pps = new List<byte[]>();
        foreach (var n in nalus)
        {
            if (n.Length == 0) continue;
            var type = n.Span[0] & 0x1F;
            if (type == 7) sps.Add(n.ToArray());
            else if (type == 8) pps.Add(n.ToArray());
        }
        if (sps.Count == 0 || pps.Count == 0 || sps[0].Length < 4) return null;

        using var ms = new MemoryStream();
        ms.WriteByte(1);
        ms.WriteByte(sps[0][1]);
        ms.WriteByte(sps[0][2]);
        ms.WriteByte(sps[0][3]);
        ms.WriteByte(0xFF); // 4-byte NAL lengths
        ms.WriteByte((byte)(0xE0 | sps.Count));
        foreach (var s in sps) { ms.WriteByte((byte)(s.Length >> 8)); ms.WriteByte((byte)s.Length); ms.Write(s); }
        ms.WriteByte((byte)pps.Count);
        foreach (var p in pps) { ms.WriteByte((byte)(p.Length >> 8)); ms.WriteByte((byte)p.Length); ms.Write(p); }
        return ms.ToArray();
    }

    /// <summary>Splits a length-prefixed access unit into NAL units.</summary>
    public static IEnumerable<ReadOnlyMemory<byte>> SplitNalus(ReadOnlyMemory<byte> data, int lengthSize)
    {
        int pos = 0;
        while (pos + lengthSize <= data.Length)
        {
            int len = 0;
            var span = data.Span;
            for (int i = 0; i < lengthSize; i++) len = (len << 8) | span[pos + i];
            pos += lengthSize;
            if (len < 0 || pos + len > data.Length) yield break;
            yield return data.Slice(pos, len);
            pos += len;
        }
    }
}
