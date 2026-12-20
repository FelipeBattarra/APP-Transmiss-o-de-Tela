using Concentus;
using Concentus.Enums;
using Transmissao.Core.Audio;

namespace Transmissao.Media;

/// <summary>Opus estéreo 48 kHz, quadros de 20 ms.</summary>
public sealed class OpusFrameEncoder
{
    private readonly IOpusEncoder _encoder;
    private readonly byte[] _buffer = new byte[4000];

    public OpusFrameEncoder(int bitrateKbps)
    {
        _encoder = OpusCodecFactory.CreateEncoder(AudioMixer.SampleRate, AudioMixer.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = bitrateKbps * 1000;
        _encoder.Complexity = 8;
        _encoder.UseVBR = true;
        _encoder.UseConstrainedVBR = true;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
    }

    public byte[] Encode(ReadOnlySpan<float> frame)
    {
        int n = _encoder.Encode(frame, AudioMixer.FrameSamples, _buffer, _buffer.Length);
        return _buffer.AsSpan(0, n).ToArray();
    }
}

public sealed class OpusFrameDecoder
{
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(AudioMixer.SampleRate, AudioMixer.Channels);
    private readonly float[] _buffer = new float[AudioMixer.FrameLength * 6]; // até 120 ms

    /// <summary>Decodifica e devolve as amostras intercaladas (válidas até a próxima chamada).</summary>
    public ReadOnlySpan<float> Decode(ReadOnlySpan<byte> packet)
    {
        int samples = _decoder.Decode(packet, _buffer, _buffer.Length / AudioMixer.Channels, false);
        return _buffer.AsSpan(0, samples * AudioMixer.Channels);
    }
}
