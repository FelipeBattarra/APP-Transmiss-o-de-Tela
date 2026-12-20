using System.Collections.Concurrent;
using System.Net;
using Transmissao.Core.Audio;
using Transmissao.Core.Net;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;
using Transmissao.Media;

namespace Transmissao.MediaTests;

/// <summary>
/// Caminho completo sem a captura do Windows: codificador → servidor TLS → cliente → decodificador,
/// incluindo pareamento e áudio Opus.
/// </summary>
public class EndToEndTests
{
    public EndToEndTests() => FFmpegLoader.Initialize();

    private sealed class AcceptAll : IPairingPrompt, IJoinApprover
    {
        public Task<bool> ConfirmAsync(PairingRequest request, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ApproveAsync(string viewerName, string fingerprint, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class DecodingSink : IStreamSink, IDisposable
    {
        private readonly H264Decoder _decoder = new();
        private readonly OpusFrameDecoder _opus = new();
        public readonly ConcurrentQueue<(int w, int h, byte r, byte b)> Frames = new();
        public int AudioSamples;
        public StreamInfoMsg? Info;
        public void OnStreamInfo(StreamInfoMsg info) => Info = info;
        public void OnVideo(VideoPacket packet) =>
            _decoder.Decode(packet.Data.Span, packet.PtsUs, f =>
            {
                int center = (f.Height / 2 * f.Width + f.Width / 2) * 4;
                Frames.Enqueue((f.Width, f.Height, f.Pixels[center + 2], f.Pixels[center]));
            });
        public void OnAudio(AudioPacket packet) => Interlocked.Add(ref AudioSamples, _opus.Decode(packet.Data.Span).Length);
        public void OnRoundTrip(TimeSpan rtt) { }
        public void Dispose() => _decoder.Dispose();
    }

    [Fact]
    public async Task Stream_reaches_viewer_decoded()
    {
        using var streamerId = DeviceIdentity.Create();
        using var viewerId = DeviceIdentity.Create();
        var prompts = new AcceptAll();
        await using var server = new StreamServer(streamerId, new TrustStore(null), () => "Streamer", prompts, prompts);
        server.Start(0);
        server.BeginLive(new StreamInfoMsg(640, 360, 30, 1500, true, 48000, 2, "Jogo"));

        int keyRequests = 0;
        server.KeyframeRequested += () => Interlocked.Increment(ref keyRequests);

        await using var client = new StreamClient(viewerId, new TrustStore(null), prompts);
        Assert.Null(await client.JoinAsync(new IPEndPoint(IPAddress.Loopback, server.Port), streamerId.Fingerprint, "Viewer", default));
        using var sink = new DecodingSink();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = client.RunAsync(sink, cts.Token);
        while (server.Viewers.Count == 0) await Task.Delay(10);

        // Quadro vermelho 1280x720 reduzido para 640x360.
        var bgra = new byte[1280 * 720 * 4];
        for (int i = 0; i < bgra.Length; i += 4) { bgra[i + 2] = 230; bgra[i + 3] = 255; }
        using var encoder = H264Encoder.Create(640, 360, 30, 1500, ["libx264"]);
        var opus = new OpusFrameEncoder(128);
        unsafe
        {
            fixed (byte* p = bgra)
            {
                for (int f = 0; f < 15; f++)
                {
                    encoder.Encode((IntPtr)p, 1280 * 4, 1280, 720, f * 33_333, forceKeyframe: f == 0, server.BroadcastVideo);
                    server.BroadcastAudio(new AudioPacket(f * 20_000, opus.Encode(new float[AudioMixer.FrameLength])));
                }
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((sink.Frames.Count < 15 || sink.AudioSamples < 15 * AudioMixer.FrameLength) && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.Equal(15, sink.Frames.Count);
        Assert.All(sink.Frames, f =>
        {
            Assert.Equal((640, 360), (f.w, f.h));
            Assert.InRange(f.r, 200, 255);
            Assert.InRange(f.b, 0, 40);
        });
        Assert.Equal(15 * AudioMixer.FrameLength, sink.AudioSamples);
        Assert.Equal("Jogo", sink.Info!.Title);
        Assert.True(keyRequests >= 1);

        await server.EndLiveAsync("fim");
        Assert.Equal(EndReason.Ended, (await run).Reason);
    }
}
