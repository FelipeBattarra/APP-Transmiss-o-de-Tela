using System.Diagnostics;
using System.Runtime.InteropServices;
using Transmissao.App.Audio;
using Transmissao.App.Capture;
using Transmissao.Core.Audio;
using Transmissao.Core.Logging;
using Transmissao.Core.Net;
using Transmissao.Core.Protocol;
using Transmissao.Core.Streaming;
using Transmissao.Media;

namespace Transmissao.App.Streaming;

public sealed record AudioAppSelection(string ProcessName, IReadOnlyList<uint> ProcessIds, float Volume);

public sealed record AudioSelection(AudioMode Mode, IReadOnlyList<AudioAppSelection> Apps, float MasterVolume)
{
    public static readonly AudioSelection Off = new(AudioMode.Off, [], 1f);
    public bool HasAudio => Mode == AudioMode.AllSystem || (Mode == AudioMode.SelectedApps && Apps.Count > 0);
}

/// <summary>
/// Uma transmissão em andamento: captura → codificador → servidor, e áudio → mixer → Opus → servidor.
/// </summary>
public sealed class StreamerSession : IAsyncDisposable
{
    private readonly StreamServer _server;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _videoLock = new();
    private WgcCapture? _capture;
    private H264Encoder? _encoder;
    private QualitySettings _quality;
    private int _sourceW, _sourceH;
    private long _lastAcceptedUs = long.MinValue, _lastEncodedUs;
    private int _keyframePending = 1;
    private byte[] _lastFrame = [];
    private int _lastStride, _lastW, _lastH;
    private Timer? _idleTimer;
    private Timer? _adaptTimer;
    private AdaptiveBitrate _adaptive;
    private long _lastEncoderRecreateMs;
    private int _stopped;
    private string? _forcedEncoder;

    private readonly AudioMixer _mixer = new();
    private readonly List<ProcessLoopbackCapture> _audioCaptures = [];
    private readonly List<string> _audioSourceIds = [];
    private bool _rebuildAudio;
    private AudioSelection _audio = AudioSelection.Off;
    private Thread? _audioThread;
    private volatile bool _audioStop;
    private OpusFrameEncoder? _opus;

    public CaptureTarget Target { get; }
    public QualitySettings Quality => _quality;
    public string? EncoderName { get; private set; }
    public string? OutputDescription { get; private set; }

    /// <summary>A transmissão parou sozinha (janela fechada, erro). Recebe o motivo.</summary>
    public event Action<string>? Faulted;

    public StreamerSession(StreamServer server, CaptureTarget target, QualitySettings quality)
    {
        _server = server;
        Target = target;
        _quality = quality.Normalize();
        _adaptive = new AdaptiveBitrate(_quality.VideoBitrateKbps, _quality.Fps, 0);
    }

    /// <summary>Altura de saída considerando a redução automática de resolução.</summary>
    private int? EffectiveHeight()
    {
        if (_adaptive.ResolutionScale >= 1) return _quality.Height;
        int baseHeight = _quality.Height is { } h ? Math.Min(h, _sourceH) : _sourceH;
        return Math.Max(240, (int)(baseHeight * _adaptive.ResolutionScale));
    }

    /// <summary>Taxa de bits em uso agora (pode estar abaixo da escolhida se a rede estiver apertada).</summary>
    public int CurrentBitrateKbps => _adaptive.CurrentKbps;
    public int CurrentFps => _adaptive.CurrentFps;
    public bool IsAdapting => _adaptive.IsReduced;

    private long NowMs => _clock.ElapsedMilliseconds;

    private long NowUs => _clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;

    public void Start(AudioSelection audio)
    {
        if (!WgcCapture.IsSupported)
            throw new PlatformNotSupportedException("Este Windows não suporta captura de tela (precisa do Windows 10 versão 1903 ou mais novo).");

        _capture = new WgcCapture(Target, OnFrame);
        _capture.Closed += () => _ = FaultAsync("A janela transmitida foi fechada.");
        var size = _capture.Size;
        _sourceW = Math.Max(size.Width, 16);
        _sourceH = Math.Max(size.Height, 16);

        _server.ViewerLimit = _quality.ViewerLimit;
        _server.KeyframeRequested += OnKeyframeRequested;
        _server.BeginLive(BuildInfo(_sourceW, _sourceH, audio.HasAudio));

        ApplyAudio(audio);
        _capture.Start();
        _idleTimer = new Timer(_ => OnIdleTick(), null, 250, 250);
        _adaptTimer = new Timer(_ => OnAdaptTick(), null, 500, 500);
    }

    private StreamInfoMsg BuildInfo(int srcW, int srcH, bool hasAudio)
    {
        var (w, h) = QualitySettings.OutputSize(srcW, srcH, EffectiveHeight());
        return new StreamInfoMsg(w, h, _quality.Fps, _quality.VideoBitrateKbps, hasAudio, AudioMixer.SampleRate, AudioMixer.Channels, Target.DisplayName);
    }

    private void OnKeyframeRequested() => Interlocked.Exchange(ref _keyframePending, 1);

    private void OnFrame(IntPtr bgra, int stride, int width, int height)
    {
        long now = NowUs;
        long interval = 1_000_000 / _adaptive.CurrentFps;
        // Limita ao FPS escolhido (a captura entrega na taxa do monitor).
        if (now - _lastAcceptedUs < interval * 9 / 10 && Volatile.Read(ref _keyframePending) == 0) return;
        _lastAcceptedUs = now;

        lock (_videoLock)
        {
            if (_stopped != 0) return;
            int bytes = stride * height;
            if (_lastFrame.Length != bytes) _lastFrame = new byte[bytes];
            Marshal.Copy(bgra, _lastFrame, 0, bytes);
            _lastStride = stride;
            _lastW = width;
            _lastH = height;
            EncodeLocked(bgra, stride, width, height, now);
        }
    }

    /// <summary>Se a imagem está parada, a captura não entrega quadros: reenviamos o último.</summary>
    private void OnIdleTick()
    {
        long now = NowUs;
        bool keyPending = Volatile.Read(ref _keyframePending) != 0;
        if (!(now - _lastEncodedUs > 1_000_000 || (keyPending && now - _lastEncodedUs > 150_000))) return;
        lock (_videoLock)
        {
            if (_stopped != 0 || _lastFrame.Length == 0) return;
            unsafe
            {
                fixed (byte* p = _lastFrame)
                    EncodeLocked((IntPtr)p, _lastStride, _lastW, _lastH, now);
            }
        }
    }

    /// <summary>Qualidade automática: olha a fila de envio e ajusta a taxa de bits do codificador.</summary>
    private void OnAdaptTick()
    {
        int backlog = _server.VideoBacklog;
        int delivered = _server.SampleSlowestDeliveredKbps();
        double scaleBefore = _adaptive.ResolutionScale;
        if (!_adaptive.Update(backlog, delivered, NowMs)) return;
        lock (_videoLock)
        {
            if (_stopped != 0 || _encoder == null) return;
            int kbps = _adaptive.CurrentKbps;
            Log.Info($"Qualidade automática: {kbps} kbps, {_adaptive.CurrentFps} fps, resolução x{_adaptive.ResolutionScale:0.##} " +
                     $"(fila {backlog} quadros, entregue {delivered} kbps, teto {_adaptive.CeilingKbps?.ToString() ?? "-"}).");
            if (_adaptive.ResolutionScale != scaleBefore)
            {
                // Mudou a resolução: novo codificador e aviso aos espectadores.
                RecreateEncoderLocked();
                _server.UpdateStreamInfo(BuildInfo(_sourceW, _sourceH, _audio.HasAudio));
            }
            else if (_encoder.SupportsDynamicBitrate)
            {
                _encoder.SetBitrate(kbps);
            }
            else if (Math.Abs(kbps - _encoder.BitrateKbps) * 4 >= _encoder.BitrateKbps && NowMs - _lastEncoderRecreateMs > 3000)
            {
                RecreateEncoderLocked(); // AMF/Media Foundation: sem troca dinâmica
            }
        }
    }

    private void EncodeLocked(IntPtr bgra, int stride, int width, int height, long nowUs)
    {
        try
        {
            if (_encoder == null || width != _sourceW || height != _sourceH)
            {
                bool sizeChanged = _encoder != null;
                _sourceW = width;
                _sourceH = height;
                RecreateEncoderLocked();
                if (sizeChanged) _server.UpdateStreamInfo(BuildInfo(width, height, _audio.HasAudio));
            }

            bool key = Interlocked.Exchange(ref _keyframePending, 0) != 0;
            _encoder!.Encode(bgra, stride, width, height, nowUs, key, p => _server.BroadcastVideo(p));
            _lastEncodedUs = nowUs;
        }
        catch (Exception e)
        {
            Log.Error($"Erro no codificador {_encoder?.CodecName}.", e);
            // Se o codificador por hardware falhou no meio, cai para o x264.
            if (_encoder is { IsHardware: true })
            {
                _forcedEncoder = "libx264";
                _encoder.Dispose();
                _encoder = null;
                Interlocked.Exchange(ref _keyframePending, 1);
            }
            else
            {
                _ = FaultAsync("O codificador de vídeo falhou. Veja o log para detalhes.");
            }
        }
    }

    private void RecreateEncoderLocked()
    {
        _encoder?.Dispose();
        var (w, h) = QualitySettings.OutputSize(_sourceW, _sourceH, EffectiveHeight());
        _encoder = H264Encoder.Create(w, h, _quality.Fps, _adaptive.CurrentKbps, _forcedEncoder is null ? null : [_forcedEncoder]);
        _lastEncoderRecreateMs = NowMs;
        EncoderName = _encoder.CodecName;
        OutputDescription = $"{w}x{h} · {_quality.Fps} fps · {_quality.VideoBitrateKbps} kbps";
        Interlocked.Exchange(ref _keyframePending, 1);
    }

    /// <summary>Muda a qualidade durante a transmissão, sem derrubar os espectadores.</summary>
    public void ApplyQuality(QualitySettings quality, AudioSelection audio)
    {
        quality = quality.Normalize();
        bool audioBitrateChanged = quality.AudioBitrateKbps != _quality.AudioBitrateKbps;
        lock (_videoLock)
        {
            _quality = quality;
            _adaptive = new AdaptiveBitrate(quality.VideoBitrateKbps, quality.Fps, NowMs);
            _server.ViewerLimit = quality.ViewerLimit;
            if (_encoder != null) RecreateEncoderLocked();
            _server.UpdateStreamInfo(BuildInfo(_sourceW, _sourceH, audio.HasAudio));
        }
        _rebuildAudio |= audioBitrateChanged; // o Opus precisa ser recriado com a nova taxa
        ApplyAudio(audio);
    }

    /// <summary>Liga/desliga fontes de áudio e ajusta volumes.</summary>
    public void ApplyAudio(AudioSelection audio)
    {
        bool sameSources = audio.Mode == _audio.Mode &&
                           audio.Apps.SelectMany(a => a.ProcessIds).Order().SequenceEqual(_audio.Apps.SelectMany(a => a.ProcessIds).Order());
        _mixer.MasterVolume = audio.MasterVolume;
        if (sameSources && _opus != null && !_rebuildAudio)
        {
            foreach (var app in audio.Apps)
            foreach (var pid in app.ProcessIds)
                _mixer.SetVolume(pid.ToString(), app.Volume);
            _audio = audio;
            return;
        }

        StopAudio();
        _rebuildAudio = false;
        _audio = audio;
        if (!audio.HasAudio) return;

        _opus = new OpusFrameEncoder(_quality.AudioBitrateKbps);
        if (audio.Mode == AudioMode.AllSystem)
        {
            // Tudo menos este app (evita capturar o som de quem assiste a outra transmissão aqui).
            AddCapture((uint)Environment.ProcessId, include: false, "sistema", 1f);
        }
        else
        {
            foreach (var app in audio.Apps)
            foreach (var pid in AudioApps.RemoveDescendants(app.ProcessIds))
                AddCapture(pid, include: true, app.ProcessName, app.Volume);
        }

        _audioStop = false;
        _audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "Mixer de áudio", Priority = ThreadPriority.AboveNormal };
        _audioThread.Start();
    }

    private void AddCapture(uint pid, bool include, string label, float volume)
    {
        var id = include ? pid.ToString() : "sistema";
        _mixer.AddSource(id, volume);
        _audioSourceIds.Add(id);
        var cap = new ProcessLoopbackCapture(pid, include, label, s => _mixer.Write(id, s));
        _audioCaptures.Add(cap);
        cap.Start();
    }

    private void AudioLoop()
    {
        var frame = new float[AudioMixer.FrameLength];
        long frameUs = 1_000_000L * AudioMixer.FrameSamples / AudioMixer.SampleRate;
        long next = NowUs + frameUs * 2; // pequena margem para os buffers encherem
        while (!_audioStop)
        {
            long wait = next - NowUs;
            if (wait > 2_000) Thread.Sleep((int)(wait / 1000) - 1);
            else if (wait > 0) Thread.SpinWait(200);
            if (NowUs < next) continue;

            _mixer.Mix(frame);
            try
            {
                var packet = _opus!.Encode(frame);
                _server.BroadcastAudio(new AudioPacket(next, packet));
            }
            catch (Exception e)
            {
                Log.Warn("Falha ao codificar áudio.", e);
            }
            next += frameUs;
            if (NowUs - next > 200_000) next = NowUs; // ficou muito para trás (PC travou): ressincroniza
        }
    }

    private void StopAudio()
    {
        _audioStop = true;
        _audioThread?.Join(500);
        _audioThread = null;
        foreach (var c in _audioCaptures) c.Dispose();
        _audioCaptures.Clear();
        foreach (var id in _audioSourceIds) _mixer.RemoveSource(id);
        _audioSourceIds.Clear();
        _opus = null;
    }

    private async Task FaultAsync(string reason)
    {
        if (Volatile.Read(ref _stopped) != 0) return;
        Log.Warn($"Transmissão interrompida: {reason}");
        await StopAsync(reason);
        Faulted?.Invoke(reason);
    }

    public async Task StopAsync(string reason = "A transmissão foi encerrada.")
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        _idleTimer?.Dispose();
        _adaptTimer?.Dispose();
        _server.KeyframeRequested -= OnKeyframeRequested;
        StopAudio();
        _capture?.Dispose();
        lock (_videoLock)
        {
            _encoder?.Dispose();
            _encoder = null;
        }
        await _server.EndLiveAsync(reason);
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
