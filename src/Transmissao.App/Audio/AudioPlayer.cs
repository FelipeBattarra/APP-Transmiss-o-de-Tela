using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Transmissao.Core.Audio;
using Transmissao.Core.Logging;

namespace Transmissao.App.Audio;

/// <summary>Toca o áudio recebido com buffer pequeno; descarta o excesso para não acumular atraso.</summary>
public sealed class AudioPlayer : IDisposable
{
    private static readonly TimeSpan MaxBuffered = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TargetAfterTrim = TimeSpan.FromMilliseconds(60);

    private readonly BufferedWaveProvider _buffer;
    private readonly VolumeSampleProvider _volume;
    private readonly WasapiOut? _output;
    private byte[] _bytes = [];

    public AudioPlayer(float volume)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioMixer.SampleRate, AudioMixer.Channels);
        _buffer = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(1),
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
        _volume = new VolumeSampleProvider(_buffer.ToSampleProvider()) { Volume = volume };
        try
        {
            _output = new WasapiOut(AudioClientShareMode.Shared, true, 40);
            _output.Init(new SampleToWaveProvider(_volume));
            _output.Play();
        }
        catch (Exception e)
        {
            Log.Error("Não foi possível abrir a saída de áudio.", e);
            _output = null;
        }
    }

    public float Volume
    {
        get => _volume.Volume;
        set => _volume.Volume = Math.Clamp(value, 0f, 1f);
    }

    public void Add(ReadOnlySpan<float> samples)
    {
        if (_output == null) return;
        int bytes = samples.Length * sizeof(float);
        if (_bytes.Length < bytes) _bytes = new byte[bytes];
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples).CopyTo(_bytes);
        if (_buffer.BufferedDuration > MaxBuffered)
        {
            // Atraso acumulado (relógios diferentes ou rede): joga fora o excesso.
            int keep = (int)(_buffer.WaveFormat.AverageBytesPerSecond * TargetAfterTrim.TotalSeconds);
            int drop = _buffer.BufferedBytes - keep;
            drop -= drop % _buffer.WaveFormat.BlockAlign;
            if (drop > 0)
            {
                var trash = new byte[drop];
                _buffer.Read(trash, 0, drop);
            }
        }
        _buffer.AddSamples(_bytes, 0, bytes);
    }

    public void Reset() => _buffer.ClearBuffer();

    public void Dispose()
    {
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
    }
}
