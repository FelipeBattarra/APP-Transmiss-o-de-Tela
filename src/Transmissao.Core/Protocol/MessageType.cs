namespace Transmissao.Core.Protocol;

/// <summary>Tipos de mensagem trocados dentro do canal TLS.</summary>
public enum MessageType : byte
{
    // Handshake e pareamento (JSON)
    Hello = 1,
    PairCommit = 2,
    PairNonce = 3,
    PairReveal = 4,
    PairDecision = 5,
    Ready = 6,

    // Controle (JSON)
    JoinRequest = 10,
    JoinResult = 11,
    StreamInfo = 12,
    RequestKeyframe = 13,
    Kicked = 14,
    StreamEnded = 15,
    Bye = 16,
    Ping = 17,
    Pong = 18,

    // Mídia (binário)
    Video = 30,
    Audio = 31,
}

public static class MessageLimits
{
    /// <summary>Tamanho máximo de qualquer mensagem. Protege contra alocação abusiva.</summary>
    public const int MaxPayload = 8 * 1024 * 1024;

    /// <summary>Tamanho máximo de mensagens de controle (JSON).</summary>
    public const int MaxControlPayload = 16 * 1024;

    public static bool IsControl(MessageType t) => t is not (MessageType.Video or MessageType.Audio);
}
