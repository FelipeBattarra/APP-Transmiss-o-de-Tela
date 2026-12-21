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
    private static Transmissao.Core.Streaming.AdaptiveBitrate New(int kbps, int fps) => new(kbps, fps, 0);

    [Fact]
    public void Cuts_once_to_what_was_delivered_and_waits_for_queue_to_drain()
    {
        var a = New(4000, 60);
        Assert.True(a.Update(10, 2000, 0));
        Assert.Equal(1700, a.CurrentKbps);       // 85% de 2000 entregues
        Assert.Equal(4000, a.CeilingKbps);
        Assert.False(a.Update(10, 1600, 1000));  // fila ainda esvaziando: não corta de novo
        a.Update(10, 1600, 1500);
        Assert.Equal(1360, a.CurrentKbps);       // continuou cheia depois de 1,5 s: corta de novo
    }

    [Fact]
    public void Recovers_to_just_below_ceiling_then_probes_slowly()
    {
        var a = New(4000, 60);
        a.Update(10, 3000, 0);                    // teto 4000, cai para 2550
        long t = 0;
        while (t < 15000) { t += 500; a.Update(0, 2500, t); }
        Assert.Equal(3600, a.CurrentKbps);        // 90% do teto, sem passar dele
        while (t < 60000) { t += 500; a.Update(0, 3600, t); }
        Assert.Equal(4000, a.CurrentKbps);        // depois de 20 s estável, sonda até o alvo
    }

    [Fact]
    public void Lowers_resolution_before_fps_and_keeps_30fps()
    {
        var a = New(8000, 60);
        long t = 0;
        // Banda real de ~1500 kbps.
        for (int i = 0; i < 20; i++) { a.Update(10, 1500, t); t += 1500; }
        Assert.True(a.ResolutionScale < 1);
        Assert.Equal(30, a.CurrentFps);
        var b = New(3000, 30);
        t = 0;
        for (int i = 0; i < 20; i++) { b.Update(10, 400, t); t += 1500; }
        Assert.Equal(30, b.CurrentFps);           // alvo 30: nunca cai para 15
        Assert.Equal(0.5, b.ResolutionScale);
        Assert.Equal(Transmissao.Core.Streaming.AdaptiveBitrate.MinKbps, b.CurrentKbps);
    }

    [Fact]
    public void Steady_medium_queue_holds()
    {
        var a = New(4000, 30);
        a.Update(10, 2000, 0);
        int reduced = a.CurrentKbps;
        for (long t = 1000; t < 30000; t += 500) a.Update(2, 2000, t);
        Assert.Equal(reduced, a.CurrentKbps);
    }
}
