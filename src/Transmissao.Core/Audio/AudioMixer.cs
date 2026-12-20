namespace Transmissao.Core.Audio;

/// <summary>
/// Mixer de áudio float intercalado (estéreo 48 kHz). Cada fonte (app) escreve no seu buffer;
/// a cada 20 ms o mixer tira um quadro de cada uma, aplica o volume individual e o master.
/// Fontes sem dados contribuem silêncio; fontes adiantadas demais perdem o excesso
/// para não acumular atraso.
/// </summary>
public sealed class AudioMixer
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameSamples = 960; // 20 ms por canal
    public const int FrameLength = FrameSamples * Channels;

    private const int MaxBufferedFrames = 5;   // 100 ms
    private const int TrimToFrames = 2;        // ao passar do limite, mantém 40 ms

    private readonly object _gate = new();
    private readonly Dictionary<string, Source> _sources = new();

    public float MasterVolume { get; set; } = 1f;

    public void SetVolume(string sourceId, float volume)
    {
        lock (_gate)
        {
            if (_sources.TryGetValue(sourceId, out var s)) s.Volume = volume;
        }
    }

    public void AddSource(string sourceId, float volume)
    {
        lock (_gate) _sources[sourceId] = new Source { Volume = volume };
    }

    public void RemoveSource(string sourceId)
    {
        lock (_gate) _sources.Remove(sourceId);
    }

    public void Write(string sourceId, ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue(sourceId, out var s)) return;
            s.Buffer.Write(samples);
            if (s.Buffer.Count > MaxBufferedFrames * FrameLength)
                s.Buffer.Skip(s.Buffer.Count - TrimToFrames * FrameLength);
        }
    }

    /// <summary>Mistura um quadro de 20 ms em <paramref name="output"/> (tamanho <see cref="FrameLength"/>).</summary>
    public void Mix(Span<float> output)
    {
        if (output.Length != FrameLength) throw new ArgumentException("Tamanho de quadro inválido.", nameof(output));
        output.Clear();
        Span<float> temp = stackalloc float[FrameLength];
        lock (_gate)
        {
            foreach (var s in _sources.Values)
            {
                int read = s.Buffer.Read(temp);
                float v = s.Volume;
                for (int i = 0; i < read; i++) output[i] += temp[i] * v;
            }
        }
        float master = MasterVolume;
        for (int i = 0; i < output.Length; i++)
            output[i] = SoftClip(output[i] * master);
    }

    /// <summary>Limita picos acima de ±1 de forma suave, sem distorcer sinais normais.</summary>
    internal static float SoftClip(float x)
    {
        const float knee = 0.9f;
        float a = MathF.Abs(x);
        if (a <= knee) return x;
        float over = a - knee;
        float y = knee + (1 - knee) * (over / (over + (1 - knee)));
        return MathF.CopySign(MathF.Min(y, 1f), x);
    }

    private sealed class Source
    {
        public float Volume = 1f;
        public readonly FloatRingBuffer Buffer = new(MaxBufferedFrames * FrameLength * 2);
    }
}

public sealed class FloatRingBuffer(int capacity)
{
    private readonly float[] _data = new float[capacity];
    private int _start;

    public int Count { get; private set; }
    public int Capacity => _data.Length;

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.Length >= _data.Length)
        {
            samples[^_data.Length..].CopyTo(_data);
            _start = 0;
            Count = _data.Length;
            return;
        }
        int overflow = Count + samples.Length - _data.Length;
        if (overflow > 0) Skip(overflow);
        int end = (_start + Count) % _data.Length;
        int first = Math.Min(samples.Length, _data.Length - end);
        samples[..first].CopyTo(_data.AsSpan(end));
        samples[first..].CopyTo(_data);
        Count += samples.Length;
    }

    public int Read(Span<float> destination)
    {
        int n = Math.Min(destination.Length, Count);
        int first = Math.Min(n, _data.Length - _start);
        _data.AsSpan(_start, first).CopyTo(destination);
        _data.AsSpan(0, n - first).CopyTo(destination[first..]);
        Skip(n);
        return n;
    }

    public void Skip(int n)
    {
        n = Math.Min(n, Count);
        _start = (_start + n) % _data.Length;
        Count -= n;
    }

    public void Clear()
    {
        _start = 0;
        Count = 0;
    }
}
