using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Transmissao.Core.Logging;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;

namespace Transmissao.Core.Net;

/// <summary>Decide se um espectador pareado pode entrar (quando a aprovação manual está ligada).</summary>
public interface IJoinApprover
{
    Task<bool> ApproveAsync(string viewerName, string fingerprint, CancellationToken ct);
}

public sealed record ViewerInfo(Guid Id, string Name, string Fingerprint, IPEndPoint EndPoint, DateTime JoinedAt);

/// <summary>
/// Servidor que roda sempre (para pareamento) e distribui a transmissão quando está ao vivo.
/// O vídeo é codificado uma vez e cada espectador recebe uma cópia, com fila própria.
/// </summary>
public sealed class StreamServer : IAsyncDisposable
{
    public const int DefaultPort = 47801;
    private const int MaxConcurrentHandshakes = 8;
    private const int MaxPendingVideo = 30;
    private const int MaxPendingAudio = 50;
    private static readonly TimeSpan ViewerIdleTimeout = TimeSpan.FromSeconds(10); // o espectador manda ping a cada 3 s
    private static readonly TimeSpan JoinApprovalTimeout = TimeSpan.FromSeconds(60);

    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trust;
    private readonly Func<string> _localName;
    private readonly IPairingPrompt _pairingPrompt;
    private readonly IJoinApprover _approver;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _handshakeSlots = new(MaxConcurrentHandshakes, MaxConcurrentHandshakes);
    private readonly PairingGate _pairingGate = new();
    private readonly object _gate = new();
    private readonly List<ViewerConnection> _viewers = [];
    private TcpListener? _listener;
    private Task? _acceptTask;
    private StreamInfoMsg? _info;
    private long _lastKeyframeRequestTicks;

    public int Port { get; private set; }
    public int ViewerLimit { get; set; }
    public bool RequireApproval { get; set; }
    public bool IsLive { get { lock (_gate) return _info != null; } }

    public event Action? ViewersChanged;
    public event Action? KeyframeRequested;
    public event Action<string>? Paired;

    public StreamServer(DeviceIdentity identity, TrustStore trust, Func<string> localName,
        IPairingPrompt pairingPrompt, IJoinApprover approver)
    {
        _identity = identity;
        _trust = trust;
        _localName = localName;
        _pairingPrompt = pairingPrompt;
        _approver = approver;
    }

    public void Start(int preferredPort = DefaultPort)
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, preferredPort);
            _listener.Start();
        }
        catch (SocketException)
        {
            Log.Warn($"Porta {preferredPort} ocupada; usando uma porta livre.");
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoop(_cts.Token));
        Log.Info($"Servidor ouvindo na porta {Port}.");
    }

    /// <summary>Maior fila de vídeo entre os espectadores (quadros esperando para sair). Mede congestionamento.</summary>
    public int VideoBacklog
    {
        get { lock (_gate) return _viewers.Count == 0 ? 0 : _viewers.Max(v => v.PendingVideo); }
    }

    /// <summary>
    /// Taxa (kbps) realmente enviada ao espectador mais lento desde a última chamada. -1 se não há espectadores.
    /// </summary>
    public int SampleSlowestDeliveredKbps()
    {
        ViewerConnection[] viewers;
        lock (_gate) viewers = _viewers.ToArray();
        int min = -1;
        foreach (var v in viewers)
        {
            int k = v.SampleDeliveredKbps();
            if (k >= 0 && (min < 0 || k < min)) min = k;
        }
        return min;
    }

    public IReadOnlyList<ViewerInfo> Viewers
    {
        get { lock (_gate) return _viewers.Select(v => v.Info).ToList(); }
    }

    public void BeginLive(StreamInfoMsg info)
    {
        lock (_gate) _info = info;
        Log.Info($"Ao vivo: {info.Width}x{info.Height} {info.Fps} fps {info.VideoBitrateKbps} kbps.");
    }

    /// <summary>Envia a nova configuração (ex.: mudou a resolução) e exige um quadro-chave.</summary>
    public void UpdateStreamInfo(StreamInfoMsg info)
    {
        ViewerConnection[] viewers;
        lock (_gate)
        {
            _info = info;
            viewers = _viewers.ToArray();
        }
        var payload = Json.Encode(info);
        foreach (var v in viewers)
        {
            v.WaitingKeyframe = true;
            v.Enqueue(new Outgoing(MessageType.StreamInfo, payload, OutKind.Control));
        }
        KeyframeRequested?.Invoke();
    }

    public async Task EndLiveAsync(string reason)
    {
        ViewerConnection[] viewers;
        lock (_gate)
        {
            _info = null;
            viewers = _viewers.ToArray();
        }
        var payload = Json.Encode(new StreamEndedMsg(reason));
        foreach (var v in viewers)
            v.EnqueueFinal(new Outgoing(MessageType.StreamEnded, payload, OutKind.Control));
        await Task.WhenAll(viewers.Select(v => v.Completion.WaitAsync(TimeSpan.FromSeconds(3)).ContinueWith(_ => { })));
        Log.Info("Transmissão encerrada.");
    }

    public void BroadcastVideo(VideoPacket packet)
    {
        ViewerConnection[] viewers;
        lock (_gate) viewers = _viewers.ToArray();
        if (viewers.Length == 0) return;

        var payload = packet.Serialize();
        bool needKeyframe = false;
        // Mais de ~0,5 s de vídeo na fila de alguém = atraso visível: descarta e recomeça do próximo quadro-chave.
        int maxPending;
        lock (_gate) maxPending = Math.Clamp((_info?.Fps ?? 30) / 2, 8, MaxPendingVideo);
        foreach (var v in viewers)
        {
            if (v.WaitingKeyframe)
            {
                if (!packet.IsKeyframe) { needKeyframe = true; continue; }
                v.WaitingKeyframe = false;
            }
            if (v.PendingVideo >= maxPending)
            {
                // Espectador atrasado: descarta até o próximo quadro-chave, sem atrasar os outros.
                v.WaitingKeyframe = true;
                needKeyframe = true;
                continue;
            }
            v.Enqueue(new Outgoing(MessageType.Video, payload, OutKind.Video));
        }
        if (needKeyframe) RequestKeyframeThrottled();
    }

    public void BroadcastAudio(AudioPacket packet)
    {
        ViewerConnection[] viewers;
        lock (_gate) viewers = _viewers.ToArray();
        if (viewers.Length == 0) return;
        var payload = packet.Serialize();
        foreach (var v in viewers)
        {
            if (v.PendingAudio < MaxPendingAudio)
                v.Enqueue(new Outgoing(MessageType.Audio, payload, OutKind.Audio));
        }
    }

    public void Kick(Guid viewerId, string reason)
    {
        ViewerConnection? v;
        lock (_gate) v = _viewers.FirstOrDefault(x => x.Info.Id == viewerId);
        v?.EnqueueFinal(new Outgoing(MessageType.Kicked, Json.Encode(new KickedMsg(reason)), OutKind.Control));
    }

    private void RequestKeyframeThrottled()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastKeyframeRequestTicks);
        if (now - last < 500) return;
        if (Interlocked.CompareExchange(ref _lastKeyframeRequestTicks, now, last) == last)
            KeyframeRequested?.Invoke();
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                Log.Warn("Falha ao aceitar conexão.", e);
                continue;
            }

            if (!_handshakeSlots.Wait(0))
            {
                tcp.Dispose(); // muitas conexões simultâneas: recusa
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleConnectionAsync(tcp, ct).ConfigureAwait(false); }
                finally { _handshakeSlots.Release(); }
            }, ct);
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        var remote = tcp.Client.RemoteEndPoint;
        SecureChannel? channel = null;
        try
        {
            channel = await SecureChannel.AcceptAsync(tcp, _identity, ct).ConfigureAwait(false);
            var hs = await Handshake.RunResponderAsync(channel, _localName(), _trust, _pairingPrompt, _pairingGate.TryEnter, ct)
                .ConfigureAwait(false);
            if (hs.NewlyPaired) Paired?.Invoke(hs.RemoteName);

            if (hs.Purpose == ConnectPurpose.Pair)
            {
                await WaitForCloseAsync(channel, ct).ConfigureAwait(false);
                return;
            }

            await channel.ExpectAsync<JoinRequestMsg>(MessageType.JoinRequest, ct).ConfigureAwait(false);
            var (accepted, reason) = await DecideJoinAsync(hs, ct).ConfigureAwait(false);
            if (!accepted)
            {
                await channel.SendJsonAsync(MessageType.JoinResult, new JoinResultMsg(false, reason), ct).ConfigureAwait(false);
                await WaitForCloseAsync(channel, ct).ConfigureAwait(false);
                return;
            }

            var viewer = new ViewerConnection(channel, new ViewerInfo(Guid.NewGuid(), hs.RemoteName, hs.RemoteFingerprint, channel.RemoteEndPoint, DateTime.Now));
            StreamInfoMsg? info;
            List<ViewerConnection> replaced;
            lock (_gate)
            {
                // Mesmo PC entrando de novo (reconexão, ou saiu e voltou): a conexão antiga é substituída,
                // para não contar a mesma pessoa duas vezes.
                replaced = _viewers.Where(v => string.Equals(v.Info.Fingerprint, hs.RemoteFingerprint, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var old in replaced) _viewers.Remove(old);
                info = _info;
                if (info == null || (ViewerLimit > 0 && _viewers.Count >= ViewerLimit))
                {
                    info = null;
                }
                else
                {
                    _viewers.Add(viewer);
                }
            }
            foreach (var old in replaced)
            {
                old.EnqueueFinal(new Outgoing(MessageType.Kicked, Json.Encode(new KickedMsg("Você abriu esta transmissão em outra janela.")), OutKind.Control));
                Log.Info($"Conexão antiga de {old.Info.Name} substituída pela nova.");
            }
            if (info == null)
            {
                await channel.SendJsonAsync(MessageType.JoinResult, new JoinResultMsg(false, "A transmissão não está disponível."), ct).ConfigureAwait(false);
                return;
            }

            viewer.Enqueue(new Outgoing(MessageType.JoinResult, Json.Encode(new JoinResultMsg(true, null)), OutKind.Control));
            viewer.Enqueue(new Outgoing(MessageType.StreamInfo, Json.Encode(info), OutKind.Control));
            Log.Info($"Espectador entrou: {hs.RemoteName} ({channel.RemoteEndPoint}).");
            ViewersChanged?.Invoke();
            KeyframeRequested?.Invoke();

            channel = null; // agora pertence ao ViewerConnection
            await viewer.RunAsync(OnViewerMessage, ct).ConfigureAwait(false);

            lock (_gate) _viewers.Remove(viewer);
            Log.Info($"Espectador saiu: {hs.RemoteName}.");
            ViewersChanged?.Invoke();
        }
        catch (PairingRejectedException e)
        {
            Log.Info($"Pareamento com {remote} não concluído: {e.Message}");
            _pairingGate.RecordFailure();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warn($"Conexão de {remote} encerrada.", e);
        }
        finally
        {
            if (channel != null) await channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<(bool, string?)> DecideJoinAsync(HandshakeResult hs, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_info == null) return (false, "Este PC não está transmitindo agora.");
            int others = _viewers.Count(v => !string.Equals(v.Info.Fingerprint, hs.RemoteFingerprint, StringComparison.OrdinalIgnoreCase));
            if (ViewerLimit > 0 && others >= ViewerLimit) return (false, "O limite de espectadores foi atingido.");
        }
        if (!RequireApproval) return (true, null);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(JoinApprovalTimeout);
        try
        {
            return await _approver.ApproveAsync(hs.RemoteName, hs.RemoteFingerprint, cts.Token).ConfigureAwait(false)
                ? (true, null)
                : (false, "Quem está transmitindo recusou a entrada.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Quem está transmitindo não respondeu a tempo.");
        }
    }

    private void OnViewerMessage(ViewerConnection viewer, Message msg)
    {
        switch (msg.Type)
        {
            case MessageType.RequestKeyframe:
                viewer.WaitingKeyframe = true;
                RequestKeyframeThrottled();
                break;
            case MessageType.Ping:
                viewer.Enqueue(new Outgoing(MessageType.Pong, msg.Payload, OutKind.Control));
                break;
            case MessageType.Bye:
                viewer.Close();
                break;
            default:
                throw new ProtocolException($"Mensagem inesperada do espectador: {msg.Type}.");
        }
    }

    private static async Task WaitForCloseAsync(SecureChannel channel, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (await channel.ReceiveAsync(cts.Token).ConfigureAwait(false) is { Type: not MessageType.Bye }) { }
        }
        catch { /* encerrando */ }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        ViewerConnection[] viewers;
        lock (_gate) viewers = _viewers.ToArray();
        foreach (var v in viewers) v.Close();
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { /* encerrando */ }
        }
        _cts.Dispose();
    }

    private enum OutKind { Control, Video, Audio }

    private readonly record struct Outgoing(MessageType Type, byte[] Payload, OutKind Kind);

    /// <summary>Um espectador conectado: fila de saída própria e leitura de controle.</summary>
    private sealed class ViewerConnection
    {
        private readonly SecureChannel _channel;
        private readonly Channel<Outgoing> _queue = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pendingVideo, _pendingAudio;
        private long _sentBytes, _lastSampleBytes, _lastSampleTicks = Environment.TickCount64;

        public ViewerInfo Info { get; }
        public volatile bool WaitingKeyframe = true;
        public int PendingVideo => Volatile.Read(ref _pendingVideo);
        public int PendingAudio => Volatile.Read(ref _pendingAudio);
        public Task Completion => _completion.Task;

        public ViewerConnection(SecureChannel channel, ViewerInfo info)
        {
            _channel = channel;
            Info = info;
        }

        public int SampleDeliveredKbps()
        {
            long now = Environment.TickCount64, bytes = Interlocked.Read(ref _sentBytes);
            long elapsed = now - _lastSampleTicks;
            if (elapsed < 200) return -1;
            int kbps = (int)((bytes - _lastSampleBytes) * 8 / elapsed);
            _lastSampleBytes = bytes;
            _lastSampleTicks = now;
            return kbps;
        }

        public void Enqueue(Outgoing item)
        {
            if (item.Kind == OutKind.Video) Interlocked.Increment(ref _pendingVideo);
            if (item.Kind == OutKind.Audio) Interlocked.Increment(ref _pendingAudio);
            if (!_queue.Writer.TryWrite(item))
            {
                if (item.Kind == OutKind.Video) Interlocked.Decrement(ref _pendingVideo);
                if (item.Kind == OutKind.Audio) Interlocked.Decrement(ref _pendingAudio);
            }
        }

        /// <summary>Envia uma última mensagem e encerra a conexão.</summary>
        public void EnqueueFinal(Outgoing item)
        {
            _queue.Writer.TryWrite(item);
            _queue.Writer.TryComplete();
        }

        public void Close()
        {
            _queue.Writer.TryComplete();
            _cts.Cancel();
        }

        public async Task RunAsync(Action<ViewerConnection, Message> onMessage, CancellationToken serverCt)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCt, _cts.Token);
            var ct = linked.Token;
            var send = SendLoop(ct);
            var receive = ReceiveLoop(onMessage, ct);
            try
            {
                await Task.WhenAny(send, receive).ConfigureAwait(false);
            }
            finally
            {
                _cts.Cancel();
                try { await Task.WhenAll(send, receive).ConfigureAwait(false); } catch { /* encerrando */ }
                await _channel.DisposeAsync().ConfigureAwait(false);
                _completion.TrySetResult();
            }
        }

        private async Task SendLoop(CancellationToken ct)
        {
            try
            {
                await foreach (var item in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (item.Kind == OutKind.Video) Interlocked.Decrement(ref _pendingVideo);
                    if (item.Kind == OutKind.Audio) Interlocked.Decrement(ref _pendingAudio);
                    await _channel.SendAsync(item.Type, item.Payload, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _sentBytes, item.Payload.Length + 5);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Info($"Envio para {Info.Name} interrompido: {e.Message}"); }
        }

        private async Task ReceiveLoop(Action<ViewerConnection, Message> onMessage, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(ViewerIdleTimeout);
                    var msg = await _channel.ReceiveAsync(idle.Token).ConfigureAwait(false);
                    if (msg == null) break;
                    onMessage(this, msg);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Info($"Leitura de {Info.Name} interrompida: {e.Message}"); }
        }
    }

    /// <summary>Um pareamento por vez e no máximo 5 falhas por minuto.</summary>
    private sealed class PairingGate
    {
        private readonly object _gate = new();
        private readonly Queue<DateTime> _failures = new();
        private bool _busy;

        public IDisposable? TryEnter()
        {
            lock (_gate)
            {
                while (_failures.Count > 0 && DateTime.UtcNow - _failures.Peek() > TimeSpan.FromMinutes(1))
                    _failures.Dequeue();
                if (_busy || _failures.Count >= 5) return null;
                _busy = true;
                return new Releaser(this);
            }
        }

        public void RecordFailure()
        {
            lock (_gate) _failures.Enqueue(DateTime.UtcNow);
        }

        private sealed class Releaser(PairingGate owner) : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                lock (owner._gate) owner._busy = false;
            }
        }
    }
}
