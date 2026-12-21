using Transmissao.Core.Audio;
using Transmissao.Core.Streaming;

namespace Transmissao.Tests;

public class MediaLogicTests
{
    [Theory]
    [InlineData(1920, 1080, 720, 1280, 720)]
    [InlineData(2560, 1440, 1080, 1920, 1080)]
    [InlineData(1280, 720, 1080, 1280, 720)]   // não amplia
    [InlineData(1921, 1081, null, 1920, 1080)] // pares
    [InlineData(7680, 2160, null, 4096, 1152)] // limite de largura
    [InlineData(1000, 3, 720, 1000, 16)]       // mínimo
    public void Output_size(int sw, int sh, int? target, int ew, int eh)
    {
        Assert.Equal((ew, eh), QualitySettings.OutputSize(sw, sh, target));
    }

    [Fact]
    public void Normalize_fixes_out_of_range_values()
    {
        var q = new QualitySettings { Fps = 999, VideoBitrateKbps = 1, AudioBitrateKbps = 7, ViewerLimit = -3, Height = 99999 }.Normalize();
        Assert.Equal(30, q.Fps);
        Assert.Equal(QualitySettings.MinVideoBitrate, q.VideoBitrateKbps);
        Assert.Equal(128, q.AudioBitrateKbps);
        Assert.Equal(0, q.ViewerLimit);
        Assert.Equal(2160, q.Height);
    }

    [Fact]
    public void Mixer_applies_volumes_and_pads_silence()
    {
        var mixer = new AudioMixer();
        mixer.AddSource("a", 0.5f);
        mixer.AddSource("b", 1f);
        mixer.Write("a", Enumerable.Repeat(0.4f, AudioMixer.FrameLength).ToArray());
        mixer.Write("b", Enumerable.Repeat(0.2f, 10).ToArray());
        var output = new float[AudioMixer.FrameLength];
        mixer.Mix(output);
        Assert.Equal(0.4f, output[0], 3);              // 0.4*0.5 + 0.2
        Assert.Equal(0.2f, output[100], 3);            // só a fonte "a"
    }

    [Fact]
    public void Mixer_drops_excess_latency()
    {
        var mixer = new AudioMixer();
        mixer.AddSource("a", 1f);
        for (int i = 0; i < 20; i++)
            mixer.Write("a", new float[AudioMixer.FrameLength]);
        var output = new float[AudioMixer.FrameLength];
        // Depois de cortar, sobram no máximo ~100 ms (5 quadros).
        int frames = 0;
        mixer.Write("a", Enumerable.Repeat(0.1f, AudioMixer.FrameLength).ToArray());
        while (frames < 10)
        {
            mixer.Mix(output);
            frames++;
            if (output[0] > 0.05f) break;
        }
        Assert.True(frames <= 6, $"atraso acumulado demais: {frames} quadros");
    }

    [Fact]
    public void Soft_clip_keeps_range()
    {
        Assert.Equal(0.5f, AudioMixer.SoftClip(0.5f));
        Assert.InRange(AudioMixer.SoftClip(5f), 0.9f, 1f);
        Assert.InRange(AudioMixer.SoftClip(-5f), -1f, -0.9f);
    }

    [Fact]
    public void Ring_buffer_wraps()
    {
        var rb = new FloatRingBuffer(4);
        rb.Write(new float[] { 1, 2, 3 });
        var tmp = new float[2];
        rb.Read(tmp);
        rb.Write(new float[] { 4, 5, 6 });
        var all = new float[4];
        Assert.Equal(4, rb.Read(all));
        Assert.Equal(new float[] { 3, 4, 5, 6 }, all);
    }
}

public class AdaptiveBitrateTests
{
    [Fact]
    public void Drops_fast_on_congestion_and_recovers_slowly()
    {
        var a = new Transmissao.Core.Streaming.AdaptiveBitrate(8000, 60, 0);
        Assert.True(a.Update(10, 0));
        Assert.Equal(5200, a.CurrentKbps);
        Assert.False(a.Update(10, 500));          // espera 1 s entre reduções
        a.Update(10, 1000);
        a.Update(10, 2000);
        a.Update(10, 3000);
        Assert.True(a.CurrentKbps < 1500);
        Assert.Equal(15, a.CurrentFps);           // muito pouca banda: menos FPS

        // Conexão melhora: não sobe antes de 5 s calmos.
        Assert.False(a.Update(0, 4000));
        Assert.False(a.Update(0, 7500));
        Assert.True(a.Update(0, 8000));          // 5 s depois da última fila cheia (3000)
        long t = 8000;
        while (a.IsReduced) { t += 500; a.Update(0, t); }
        Assert.Equal(8000, a.CurrentKbps);
        Assert.Equal(60, a.CurrentFps);
    }

    [Fact]
    public void Never_goes_below_minimum()
    {
        var a = new Transmissao.Core.Streaming.AdaptiveBitrate(1000, 30, 0);
        for (long t = 0; t < 20000; t += 1000) a.Update(50, t);
        Assert.Equal(Transmissao.Core.Streaming.AdaptiveBitrate.MinKbps, a.CurrentKbps);
    }

    [Fact]
    public void Medium_backlog_holds_steady()
    {
        var a = new Transmissao.Core.Streaming.AdaptiveBitrate(4000, 30, 0);
        a.Update(10, 0);
        int reduced = a.CurrentKbps;
        for (long t = 1000; t < 30000; t += 500) a.Update(2, t);
        Assert.Equal(reduced, a.CurrentKbps);
    }
}
