using System.Net;
using System.Threading.Channels;
using Transmissao.App.Audio;
using Transmissao.Core.Logging;
using Transmissao.Core.Net;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;
using Transmissao.Media;

namespace Transmissao.App.Streaming;

/// <summary>Quadro pronto para a tela (BGRA). Só é lido sob o lock do <see cref="ViewerSession"/>.</summary>
public sealed class FrameBuffer
{
    public byte[] Pixels = [];
    public int Width, Height, Stride;
    public long Version;
}

/// <summary>
/// Assistir a uma transmissão: conecta, decodifica vídeo/áudio e reconecta sozinho se a rede cair.
/// </summary>
public sealed class ViewerSession : IStreamSink, IAsyncDisposable
{
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);
    private const int MaxQueuedVideo = 15;

    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trust;
    private readonly IPairingPrompt _prompt;
    private readonly string _localName;
    private readonly string? _fingerprint;
    private readonly Func<IPEndPoint> _endpoint;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<VideoPacket> _videoQueue = Channel.CreateUnbounded<VideoPacket>(new() { SingleReader = true });
    private readonly OpusFrameDecoder _opus = new();
    private readonly AudioPlayer _player;
    private StreamClient? _client;
    private Task? _loop, _decodeLoop;
    private volatile bool _waitKeyframe = true;
    private int _queued;

    // Estatísticas (lidas pela interface a cada segundo)
    private long _bytesReceived, _framesDecoded;

    public FrameBuffer Frame { get; } = new();
    public object FrameLock { get; } = new();
    public StreamInfoMsg? Info { get; private set; }
    public TimeSpan? RoundTrip { get; private set; }
    public string RemoteName { get; private set; }

    public event Action<string?>? StatusChanged;
    public event Action<StreamEnd>? Ended;

    public ViewerSession(DeviceIdentity identity, TrustStore trust, IPairingPrompt prompt, string localName,
        string remoteName, string? fingerprint, Func<IPEndPoint> endpoint, float volume)
    {
        _identity = identity;
        _trust = trust;
        _prompt = prompt;
        _localName = localName;
        RemoteName = remoteName;
        _fingerprint = fingerprint;
        _endpoint = endpoint;
        _player = new AudioPlayer(volume);
    }

    public float Volume
    {
        get => _player.Volume;
        set => _player.Volume = value;
    }

    public void Start()
    {
        _decodeLoop = Task.Run(() => DecodeLoop(_cts.Token));
        _loop = Task.Run(() => ConnectionLoop(_cts.Token));
    }

    public (long bytes, long frames) TakeStats() =>
        (Interlocked.Exchange(ref _bytesReceived, 0), Interlocked.Exchange(ref _framesDecoded, 0));

    private async Task ConnectionLoop(CancellationToken ct)
    {
        var lastGood = DateTime.UtcNow;
        bool everConnected = false;
        while (!ct.IsCancellationRequested)
        {
            StatusChanged?.Invoke(everConnected ? "Conexão perdida. Reconectando…" : "Conectando…");
            StreamEnd end;
            try
            {
                _client = new StreamClient(_identity, _trust, _prompt);
                var rejected = await _client.JoinAsync(_endpoint(), _fingerprint, _localName, ct);
                if (rejected != null)
                {
                    Ended?.Invoke(rejected);
                    return;
                }
                RemoteName = _client.RemoteName ?? RemoteName;
                everConnected = true;
                _waitKeyframe = true;
                StatusChanged?.Invoke(null);
                end = await _client.RunAsync(this, ct);
                lastGood = DateTime.UtcNow;
            }
            catch (PairingRejectedException e)
            {
                Ended?.Invoke(new StreamEnd(EndReason.Rejected, e.Message));
                return;
            }
            catch (ProtocolException e)
            {
                Ended?.Invoke(new StreamEnd(EndReason.Rejected, e.Message));
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Log.Info($"Falha ao conectar em {RemoteName}: {e.Message}");
                end = new StreamEnd(EndReason.ConnectionLost, everConnected ? "A conexão caiu." : "Não foi possível conectar ao outro PC.");
            }
            finally
            {
                if (_client != null) await _client.DisposeAsync();
                _client = null;
            }

            if (end.Reason == EndReason.Stopped) return;
            if (end.Reason != EndReason.ConnectionLost || DateTime.UtcNow - lastGood > ReconnectWindow)
            {
                Ended?.Invoke(end);
                return;
            }
            _player.Reset();
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void OnStreamInfo(StreamInfoMsg info)
    {
        Info = info;
        _waitKeyframe = true;
    }

    public void OnVideo(VideoPacket packet)
    {
        Interlocked.Add(ref _bytesReceived, packet.Data.Length);
        if (_waitKeyframe)
        {
            if (!packet.IsKeyframe) return;
            _waitKeyframe = false;
        }
        if (Volatile.Read(ref _queued) >= MaxQueuedVideo)
        {
            // A decodificação não está dando conta: pula para o próximo quadro-chave.
            _waitKeyframe = true;
            _ = _client?.RequestKeyframeAsync();
            return;
        }
        Interlocked.Increment(ref _queued);
        _videoQueue.Writer.TryWrite(packet);
    }

    public void OnAudio(AudioPacket packet)
    {
        Interlocked.Add(ref _bytesReceived, packet.Data.Length);
        try
        {
            _player.Add(_opus.Decode(packet.Data.Span));
        }
        catch (Exception e)
        {
            Log.Warn("Pacote de áudio inválido.", e);
        }
    }

    public void OnRoundTrip(TimeSpan rtt) => RoundTrip = rtt;

    private async Task DecodeLoop(CancellationToken ct)
    {
        using var decoder = new H264Decoder();
        try
        {
            await foreach (var packet in _videoQueue.Reader.ReadAllAsync(ct))
            {
                Interlocked.Decrement(ref _queued);
                if (_waitKeyframe && !packet.IsKeyframe) continue;
                bool ok;
                try
                {
                    ok = decoder.Decode(packet.Data.Span, packet.PtsUs, OnDecoded);
                }
                catch (Exception e)
                {
                    Log.Warn("Erro ao decodificar vídeo.", e);
                    ok = false;
                }
                if (!ok)
                {
                    _waitKeyframe = true;
                    _ = _client?.RequestKeyframeAsync();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnDecoded(DecodedFrame f)
    {
        lock (FrameLock)
        {
            if (Frame.Pixels.Length != f.Pixels.Length) Frame.Pixels = new byte[f.Pixels.Length];
            Buffer.BlockCopy(f.Pixels, 0, Frame.Pixels, 0, f.Pixels.Length);
            Frame.Width = f.Width;
            Frame.Height = f.Height;
            Frame.Stride = f.Stride;
            Frame.Version++;
        }
        Interlocked.Increment(ref _framesDecoded);
    }

    public async ValueTask DisposeAsync()
    {
        // Primeiro avisa quem transmite, para sair da lista de espectadores na hora.
        if (_client is { } client) await client.SayByeAsync();
        _cts.Cancel();
        _videoQueue.Writer.TryComplete();
        foreach (var t in new[] { _loop, _decodeLoop })
        {
            if (t == null) continue;
            try { await t.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
        _player.Dispose();
        _cts.Dispose();
    }
}
