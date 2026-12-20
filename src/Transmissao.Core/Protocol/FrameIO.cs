using System.Buffers;
using System.Buffers.Binary;

namespace Transmissao.Core.Protocol;

/// <summary>
/// Enquadramento: [tipo:1][tamanho:4 big-endian][payload].
/// </summary>
public static class FrameIO
{
    public const int HeaderSize = 5;

    public static async Task WriteAsync(Stream stream, MessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MessageLimits.MaxPayload)
            throw new ProtocolException($"Mensagem grande demais ({payload.Length} bytes).");

        var header = ArrayPool<byte>.Shared.Rent(HeaderSize);
        try
        {
            header[0] = (byte)type;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1, 4), payload.Length);
            await stream.WriteAsync(header.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
            if (payload.Length > 0)
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    /// <summary>Lê uma mensagem completa. Retorna null se a conexão foi fechada de forma limpa.</summary>
    public static async Task<Message?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        if (!await ReadExactAsync(stream, header, allowEof: true, ct).ConfigureAwait(false))
            return null;

        var type = (MessageType)header[0];
        if (!Enum.IsDefined(type))
            throw new ProtocolException($"Tipo de mensagem desconhecido: {header[0]}.");

        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        int max = MessageLimits.IsControl(type) ? MessageLimits.MaxControlPayload : MessageLimits.MaxPayload;
        if (length < 0 || length > max)
            throw new ProtocolException($"Tamanho de mensagem inválido: {length}.");

        var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0)
            await ReadExactAsync(stream, payload, allowEof: false, ct).ConfigureAwait(false);
        return new Message(type, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, bool allowEof, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (allowEof && read == 0) return false;
                throw new EndOfStreamException("Conexão encerrada no meio de uma mensagem.");
            }
            read += n;
        }
        return true;
    }
}

public sealed record Message(MessageType Type, byte[] Payload);

public sealed class ProtocolException(string message) : Exception(message);
