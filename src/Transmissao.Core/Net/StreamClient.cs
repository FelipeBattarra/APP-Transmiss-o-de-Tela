using System.Diagnostics;
using System.Net;
using Transmissao.Core.Logging;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;

namespace Transmissao.Core.Net;

public interface IStreamSink
{
    void OnStreamInfo(StreamInfoMsg info);
    void OnVideo(VideoPacket packet);
    void OnAudio(AudioPacket packet);
    void OnRoundTrip(TimeSpan rtt);
}

public enum EndReason { Ended, Kicked, Rejected, ConnectionLost, Stopped }

public sealed record StreamEnd(EndReason Reason, string Message);

/// <summary>Lado de quem assiste: conecta, faz o handshake, pede para entrar e recebe a mídia.</summary>
public sealed class StreamClient : IAsyncDisposable
{
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(3);

    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trust;
    private readonly IPairingPrompt _prompt;
    private SecureChannel? _channel;

    public string? RemoteName { get; private set; }

    public StreamClient(DeviceIdentity identity, TrustStore trust, IPairingPrompt prompt)
    {
        _identity = identity;
        _trust = trust;
        _prompt = prompt;
    }

    /// <summary>Só pareia com o outro PC, sem assistir.</summary>
    public static async Task<HandshakeResult> PairAsync(IPEndPoint endpoint, string? expectedFingerprint, string localName,
        DeviceIdentity identity, TrustStore trust, IPairingPrompt prompt, CancellationToken ct)
    {
        await using var channel = await SecureChannel.ConnectAsync(endpoint, identity, ct).ConfigureAwait(false);
        var hs = await Handshake.RunInitiatorAsync(channel, localName, ConnectPurpose.Pair, trust, prompt, expectedFingerprint, ct)
            .ConfigureAwait(false);
        try { await channel.SendAsync(MessageType.Bye, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false); } catch { }
        return hs;
    }

    /// <summary>Conecta e pede para assistir. Retorna null se aceito, ou o motivo da recusa.</summary>
    public async Task<StreamEnd?> JoinAsync(IPEndPoint endpoint, string? expectedFingerprint, string localName, CancellationToken ct)
    {
        _channel = await SecureChannel.ConnectAsync(endpoint, _identity, ct).ConfigureAwait(false);
        var hs = await Handshake.RunInitiatorAsync(_channel, localName, ConnectPurpose.Watch, _trust, _prompt, expectedFingerprint, ct)
            .ConfigureAwait(false);
        RemoteName = hs.RemoteName;

        await _channel.SendJsonAsync(MessageType.JoinRequest, new JoinRequestMsg(), ct).ConfigureAwait(false);
        // A aprovação manual pode levar até 60 s do outro lado.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(75));
        var result = await _channel.ExpectAsync<JoinResultMsg>(MessageType.JoinResult, cts.Token).ConfigureAwait(false);
        return result.Accepted ? null : new StreamEnd(EndReason.Rejected, result.Reason ?? "Entrada recusada.");
    }

    /// <summary>Recebe a transmissão até ela acabar. Sempre retorna o motivo do fim.</summary>
    public async Task<StreamEnd> RunAsync(IStreamSink sink, CancellationToken ct)
    {
        var channel = _channel ?? throw new InvalidOperationException("Chame JoinAsync antes.");
        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pinger = PingLoop(channel, pingCts.Token);
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(ReceiveTimeout);
                Message? msg;
                try
                {
                    msg = await channel.ReceiveAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new StreamEnd(EndReason.ConnectionLost, "O outro PC parou de responder.");
                }

                if (msg == null) return new StreamEnd(EndReason.ConnectionLost, "A conexão foi encerrada.");
                switch (msg.Type)
                {
                    case MessageType.StreamInfo:
                        sink.OnStreamInfo(Json.Decode<StreamInfoMsg>(msg.Payload));
                        break;
                    case MessageType.Video:
                        sink.OnVideo(VideoPacket.Parse(msg.Payload));
                        break;
                    case MessageType.Audio:
                        sink.OnAudio(AudioPacket.Parse(msg.Payload));
                        break;
                    case MessageType.Pong:
                        var ping = Json.Decode<PingMsg>(msg.Payload);
                        sink.OnRoundTrip(TimeSpan.FromTicks((Stopwatch.GetTimestamp() - ping.TimestampUs) * TimeSpan.TicksPerSecond / Stopwatch.Frequency));
                        break;
                    case MessageType.Kicked:
                        return new StreamEnd(EndReason.Kicked, Json.Decode<KickedMsg>(msg.Payload).Reason);
                    case MessageType.StreamEnded:
                        return new StreamEnd(EndReason.Ended, Json.Decode<StreamEndedMsg>(msg.Payload).Reason);
                    default:
                        throw new ProtocolException($"Mensagem inesperada: {msg.Type}.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new StreamEnd(EndReason.Stopped, "Você saiu da transmissão.");
        }
        catch (Exception e) when (e is IOException or ProtocolException or EndOfStreamException or ObjectDisposedException)
        {
            Log.Info($"Transmissão interrompida: {e.Message}");
            return new StreamEnd(EndReason.ConnectionLost, "A conexão caiu.");
        }
        finally
        {
            pingCts.Cancel();
            try { await pinger.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>Avisa o outro lado que estamos saindo (antes de cancelar a leitura).</summary>
    public async Task SayByeAsync()
    {
        if (_channel == null) return;
        try
        {
            using var cts = new CancellationTokenSource(500);
            await _channel.SendAsync(MessageType.Bye, ReadOnlyMemory<byte>.Empty, cts.Token).ConfigureAwait(false);
        }
        catch { /* a conexão pode já ter caído */ }
    }

    public async Task RequestKeyframeAsync()
    {
        if (_channel == null) return;
        try { await _channel.SendAsync(MessageType.RequestKeyframe, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false); }
        catch { /* a conexão pode ter caído */ }
    }

    private static async Task PingLoop(SecureChannel channel, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PingInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            // Stopwatch "cru" no campo: só este PC interpreta o valor de volta.
            await channel.SendJsonAsync(MessageType.Ping, new PingMsg(Stopwatch.GetTimestamp()), ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel == null) return;
        try { await _channel.SendAsync(MessageType.Bye, ReadOnlyMemory<byte>.Empty, new CancellationTokenSource(500).Token).ConfigureAwait(false); }
        catch { }
        await _channel.DisposeAsync().ConfigureAwait(false);
        _channel = null;
    }
}
