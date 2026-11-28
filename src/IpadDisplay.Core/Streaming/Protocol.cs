using System.Buffers.Binary;
using System.Text.Json;

namespace IpadDisplay.Core.Streaming;

/// <summary>
/// Wire protocol between host and browser (WebSocket, one connection per client).
///
/// Binary host -> client, one encoded frame per message, 16-byte little-endian header:
///   [0]    u8   type      1 = video frame
///   [1]    u8   flags     bit0 = keyframe
///   [2..3] u16  reserved
///   [4..7] u32  generation (matches the "config" message; frames of an older generation must be ignored)
///   [8..15] f64 timestamp in microseconds (host monotonic clock)
///   [16..]      length-prefixed NAL units (WebCodecs "avc"/"hevc" format, decoder configured with description)
///
/// Text messages are JSON objects with a "t" field. Host -> client: welcome, config, pong, notice.
/// Client -> host: hello, ping, resync, stats, log.
/// </summary>
public static class Protocol
{
    public const int Version = 1;
    public const int HeaderSize = 16;
    public const byte TypeVideo = 1;
    public const byte FlagKey = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] BuildVideoMessage(uint generation, bool key, double timestampUs, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[HeaderSize + payload.Length];
        buf[0] = TypeVideo;
        buf[1] = key ? FlagKey : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), generation);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(8), timestampUs);
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static byte[] JsonBytes(object o) => JsonSerializer.SerializeToUtf8Bytes(o, Json);
}

/// <summary>Immutable encoded frame shared by all clients.</summary>
public sealed class FrameMessage
{
    public FrameMessage(uint generation, bool key, byte[] buffer, long createdTicks)
    {
        Generation = generation;
        IsKey = key;
        Buffer = buffer;
        CreatedTicks = createdTicks;
    }

    public uint Generation { get; }
    public bool IsKey { get; }
    public byte[] Buffer { get; }
    public long CreatedTicks { get; }
}

public sealed class ClientCapabilities
{
    public bool H264 { get; set; } = true;
    public bool Hevc { get; set; }
    public string UserAgent { get; set; } = "";
    public string BuildId { get; set; } = "";
    public JsonElement? Screen { get; set; }

    public bool Supports(Media.VideoCodec c) => c == Media.VideoCodec.Hevc ? Hevc : H264;
}

/// <summary>Abstracts the WebSocket so congestion logic can be unit tested.</summary>
public interface IMessageSink
{
    Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken ct);
    void Abort();
}
