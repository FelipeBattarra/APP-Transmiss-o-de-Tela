using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Transmissao.Core.Protocol;

public static class ProtocolInfo
{
    public const int Version = 1;
}

public enum ConnectPurpose { Pair, Watch }

public sealed record HelloMsg(int ProtocolVersion, string DeviceName, ConnectPurpose Purpose);
public sealed record PairCommitMsg(string Commitment);
public sealed record PairNonceMsg(string Nonce);
public sealed record PairRevealMsg(string Nonce);
public sealed record PairDecisionMsg(bool Accepted);
public sealed record ReadyMsg(bool Paired);

public sealed record JoinRequestMsg();
public sealed record JoinResultMsg(bool Accepted, string? Reason);
public sealed record StreamInfoMsg(int Width, int Height, int Fps, int VideoBitrateKbps, bool HasAudio, int AudioSampleRate, int AudioChannels, string Title);
public sealed record KickedMsg(string Reason);
public sealed record StreamEndedMsg(string Reason);
public sealed record PingMsg(long TimestampUs);

[JsonSerializable(typeof(HelloMsg))]
[JsonSerializable(typeof(PairCommitMsg))]
[JsonSerializable(typeof(PairNonceMsg))]
[JsonSerializable(typeof(PairRevealMsg))]
[JsonSerializable(typeof(PairDecisionMsg))]
[JsonSerializable(typeof(ReadyMsg))]
[JsonSerializable(typeof(JoinRequestMsg))]
[JsonSerializable(typeof(JoinResultMsg))]
[JsonSerializable(typeof(StreamInfoMsg))]
[JsonSerializable(typeof(KickedMsg))]
[JsonSerializable(typeof(StreamEndedMsg))]
[JsonSerializable(typeof(PingMsg))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal partial class ProtocolJsonContext : JsonSerializerContext;

public static class Json
{
    public static byte[] Encode<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, typeof(T), ProtocolJsonContext.Default);

    public static T Decode<T>(byte[] payload)
    {
        try
        {
            var value = (T?)JsonSerializer.Deserialize(payload, typeof(T), ProtocolJsonContext.Default);
            return value ?? throw new ProtocolException($"Mensagem {typeof(T).Name} vazia.");
        }
        catch (JsonException e)
        {
            throw new ProtocolException($"Mensagem {typeof(T).Name} inválida: {e.Message}");
        }
    }
}

/// <summary>Pacote de vídeo: [pts us:8][flags:1][dados H.264 Annex-B].</summary>
public readonly record struct VideoPacket(long PtsUs, bool IsKeyframe, ReadOnlyMemory<byte> Data)
{
    public byte[] Serialize()
    {
        var buf = new byte[9 + Data.Length];
        BinaryPrimitives.WriteInt64BigEndian(buf, PtsUs);
        buf[8] = (byte)(IsKeyframe ? 1 : 0);
        Data.Span.CopyTo(buf.AsSpan(9));
        return buf;
    }

    public static VideoPacket Parse(byte[] payload)
    {
        if (payload.Length < 9) throw new ProtocolException("Pacote de vídeo curto demais.");
        return new VideoPacket(BinaryPrimitives.ReadInt64BigEndian(payload), (payload[8] & 1) != 0, payload.AsMemory(9));
    }
}

/// <summary>Pacote de áudio: [pts us:8][dados Opus].</summary>
public readonly record struct AudioPacket(long PtsUs, ReadOnlyMemory<byte> Data)
{
    public byte[] Serialize()
    {
        var buf = new byte[8 + Data.Length];
        BinaryPrimitives.WriteInt64BigEndian(buf, PtsUs);
        Data.Span.CopyTo(buf.AsSpan(8));
        return buf;
    }

    public static AudioPacket Parse(byte[] payload)
    {
        if (payload.Length < 8) throw new ProtocolException("Pacote de áudio curto demais.");
        return new AudioPacket(BinaryPrimitives.ReadInt64BigEndian(payload), payload.AsMemory(8));
    }
}
