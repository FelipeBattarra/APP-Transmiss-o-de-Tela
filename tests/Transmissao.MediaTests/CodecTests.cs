using Transmissao.Core.Audio;
using Transmissao.Core.Protocol;
using Transmissao.Media;

namespace Transmissao.MediaTests;

public class CodecTests
{
    public CodecTests() => FFmpegLoader.Initialize();

    [Fact]
    public void H264_roundtrip_with_scaling_and_forced_keyframe()
    {
        const int srcW = 1920, srcH = 1080;
        var bgra = new byte[srcW * srcH * 4];
        // Metade esquerda vermelha, direita azul.
        for (int y = 0; y < srcH; y++)
        for (int x = 0; x < srcW; x++)
        {
            int i = (y * srcW + x) * 4;
            if (x < srcW / 2) { bgra[i + 2] = 255; } else { bgra[i] = 255; }
            bgra[i + 3] = 255;
        }

        using var encoder = H264Encoder.Create(1280, 720, 30, 3000, ["libx264"]);
        using var decoder = new H264Decoder();
        var packets = new List<VideoPacket>();
        unsafe
        {
            fixed (byte* p = bgra)
            {
                for (int f = 0; f < 10; f++)
                    encoder.Encode((IntPtr)p, srcW * 4, srcW, srcH, f * 33_333, forceKeyframe: f == 0 || f == 5, packets.Add);
            }
        }

        // tune=zerolatency: um pacote por quadro, sem atraso.
        Assert.Equal(10, packets.Count);
        Assert.True(packets[0].IsKeyframe);
        Assert.True(packets[5].IsKeyframe);
        Assert.False(packets[1].IsKeyframe);
        Assert.Equal(5 * 33_333, packets[5].PtsUs);

        // Começar a decodificar do quadro-chave do meio (como um espectador que entra depois).
        DecodedFrame? last = null;
        foreach (var p in packets.Skip(5))
            Assert.True(decoder.Decode(p.Data.Span, p.PtsUs, f => last = f with { Pixels = (byte[])f.Pixels.Clone() }));

        Assert.NotNull(last);
        Assert.Equal(1280, last!.Value.Width);
        Assert.Equal(720, last.Value.Height);
        var px = last.Value.Pixels;
        int left = (360 * 1280 + 100) * 4, right = (360 * 1280 + 1180) * 4;
        Assert.True(px[left + 2] > 200 && px[left] < 60, $"esquerda deveria ser vermelha: B={px[left]} R={px[left + 2]}");
        Assert.True(px[right] > 200 && px[right + 2] < 60, $"direita deveria ser azul: B={px[right]} R={px[right + 2]}");
    }

    [Fact]
    public void AnnexB_parameter_sets_are_found_and_can_be_prepended()
    {
        using var encoder = H264Encoder.Create(320, 240, 30, 500, ["libx264"]);
        var packets = new List<VideoPacket>();
        var frame = new byte[320 * 240 * 4];
        unsafe
        {
            fixed (byte* p = frame)
                for (int i = 0; i < 3; i++) encoder.Encode((IntPtr)p, 320 * 4, 320, 240, i * 33_333, i == 2, packets.Add);
        }
        var sets = AnnexB.ExtractParameterSets(packets[0].Data.Span);
        Assert.NotNull(sets);
        Assert.True(AnnexB.HasParameterSets(packets[2].Data.Span));
        Assert.False(AnnexB.HasParameterSets(packets[1].Data.Span));

        // Um quadro-chave sem SPS/PPS não decodifica sozinho; com os parâmetros na frente, sim.
        var key = packets[2].Data.ToArray();
        var withoutSets = key.Skip(sets!.Length).ToArray();
        Assert.False(AnnexB.HasParameterSets(withoutSets));
        using var decoder = new H264Decoder();
        int decoded = 0;
        decoder.Decode(sets.Concat(withoutSets).ToArray(), 0, _ => decoded++);
        Assert.Equal(1, decoded);
    }

    [Fact]
    public void Dynamic_bitrate_change_takes_effect()
    {
        using var encoder = H264Encoder.Create(640, 360, 30, 6000, ["libx264"]);
        Assert.True(encoder.SupportsDynamicBitrate);
        var rnd = new Random(7);
        var frame = new byte[640 * 360 * 4];
        long high = 0, low = 0;
        unsafe
        {
            fixed (byte* p = frame)
            {
                for (int i = 0; i < 120; i++)
                {
                    rnd.NextBytes(frame); // ruído: o codificador gasta toda a taxa disponível
                    if (i == 60) encoder.SetBitrate(600);
                    encoder.Encode((IntPtr)p, 640 * 4, 640, 360, i * 33_333, false, pk =>
                    {
                        if (i is >= 20 and < 60) high += pk.Data.Length;
                        if (i >= 80) low += pk.Data.Length;
                    });
                }
            }
        }
        Assert.True(low * 3 < high, $"esperava queda grande: antes {high}, depois {low}");
    }

    [Fact]
    public void Decoder_reports_garbage_without_crashing()
    {
        using var decoder = new H264Decoder();
        var garbage = new byte[5000];
        new Random(1).NextBytes(garbage);
        garbage[0] = 0; garbage[1] = 0; garbage[2] = 0; garbage[3] = 1; garbage[4] = 0x65;
        decoder.Decode(garbage, 0, _ => { }); // não pode lançar nem travar
    }

    [Fact]
    public void Missing_encoder_falls_back_to_next()
    {
        using var enc = H264Encoder.Create(640, 360, 30, 1000, ["h264_inexistente", "libx264"]);
        Assert.Equal("libx264", enc.CodecName);
    }

    [Fact]
    public void Default_order_survives_failing_hardware_encoders()
    {
        // Nesta máquina não há GPU: nvenc/qsv falham ao abrir e o x264 assume.
        using var enc = H264Encoder.Create(640, 360, 30, 1000);
        Assert.False(string.IsNullOrEmpty(enc.CodecName));
    }

    [Fact]
    public void Opus_roundtrip_preserves_tone()
    {
        var enc = new OpusFrameEncoder(128);
        var dec = new OpusFrameDecoder();
        var frame = new float[AudioMixer.FrameLength];
        double energyIn = 0, energyOut = 0;
        for (int f = 0; f < 20; f++)
        {
            for (int i = 0; i < AudioMixer.FrameSamples; i++)
            {
                float s = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (f * AudioMixer.FrameSamples + i) / AudioMixer.SampleRate);
                frame[2 * i] = s;
                frame[2 * i + 1] = s;
            }
            var packet = enc.Encode(frame);
            Assert.InRange(packet.Length, 1, 1500);
            var output = dec.Decode(packet);
            Assert.Equal(AudioMixer.FrameLength, output.Length);
            if (f >= 10)
            {
                foreach (var s in frame) energyIn += s * s;
                foreach (var s in output) energyOut += s * s;
            }
        }
        Assert.InRange(energyOut / energyIn, 0.8, 1.2);
    }
}
