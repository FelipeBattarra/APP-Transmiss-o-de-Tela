using System.Collections.Concurrent;
using System.Net;
using Transmissao.Core.Net;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;

namespace Transmissao.Tests;

public class NetworkTests
{
    private sealed class Prompt(bool accept) : IPairingPrompt
    {
        public ConcurrentQueue<PairingRequest> Requests { get; } = new();
        public Task<bool> ConfirmAsync(PairingRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            return Task.FromResult(accept);
        }
    }

    private sealed class Approver(bool accept) : IJoinApprover
    {
        public int Calls;
        public Task<bool> ApproveAsync(string viewerName, string fingerprint, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(accept);
        }
    }

    private sealed class Sink : IStreamSink
    {
        public readonly ConcurrentQueue<VideoPacket> Video = new();
        public readonly ConcurrentQueue<AudioPacket> Audio = new();
        public readonly TaskCompletionSource<StreamInfoMsg> Info = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnStreamInfo(StreamInfoMsg info) => Info.TrySetResult(info);
        public void OnVideo(VideoPacket packet) => Video.Enqueue(packet);
        public void OnAudio(AudioPacket packet) => Audio.Enqueue(packet);
        public void OnRoundTrip(TimeSpan rtt) { }
    }

    private sealed class Peer : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public TrustStore Trust { get; } = new(null);
        public required string Name { get; init; }
        public StreamServer? Server { get; set; }
        public async ValueTask DisposeAsync()
        {
            if (Server != null) await Server.DisposeAsync();
            Identity.Dispose();
        }
    }

    private static readonly StreamInfoMsg Info = new(1280, 720, 30, 3000, true, 48000, 2, "Teste");

    private static async Task<Peer> StartStreamer(Prompt prompt, IJoinApprover? approver = null, bool live = true)
    {
        var p = new Peer { Name = "Streamer" };
        p.Server = new StreamServer(p.Identity, p.Trust, () => p.Name, prompt, approver ?? new Approver(true));
        p.Server.Start(0);
        if (live) p.Server.BeginLive(Info);
        await Task.Yield();
        return p;
    }

    private static IPEndPoint Ep(Peer p) => new(IPAddress.Loopback, p.Server!.Port);

    [Fact]
    public async Task First_connection_pairs_with_matching_codes_then_reconnects_without_prompt()
    {
        var streamerPrompt = new Prompt(true);
        await using var streamer = await StartStreamer(streamerPrompt);
        await using var viewer = new Peer { Name = "Viewer" };
        var viewerPrompt = new Prompt(true);

        var hs = await StreamClient.PairAsync(Ep(streamer), streamer.Identity.Fingerprint, viewer.Name, viewer.Identity, viewer.Trust, viewerPrompt, default);
        Assert.True(hs.NewlyPaired);
        Assert.Equal("Streamer", hs.RemoteName);

        Assert.True(viewerPrompt.Requests.TryDequeue(out var v));
        await WaitUntil(() => streamerPrompt.Requests.Count == 1);
        streamerPrompt.Requests.TryDequeue(out var s);
        Assert.Equal(v.Code, s!.Code);
        Assert.False(v.Incoming);
        Assert.True(s.Incoming);

        Assert.True(viewer.Trust.IsTrusted(streamer.Identity.Fingerprint));
        await WaitUntil(() => streamer.Trust.IsTrusted(viewer.Identity.Fingerprint));

        // Segunda vez: sem pedir código.
        var hs2 = await StreamClient.PairAsync(Ep(streamer), null, viewer.Name, viewer.Identity, viewer.Trust, viewerPrompt, default);
        Assert.False(hs2.NewlyPaired);
        Assert.Empty(viewerPrompt.Requests);
    }

    [Fact]
    public async Task Rejected_pairing_trusts_nobody()
    {
        await using var streamer = await StartStreamer(new Prompt(false));
        await using var viewer = new Peer { Name = "Viewer" };
        await Assert.ThrowsAsync<PairingRejectedException>(() =>
            StreamClient.PairAsync(Ep(streamer), null, viewer.Name, viewer.Identity, viewer.Trust, new Prompt(true), default));
        Assert.False(viewer.Trust.IsTrusted(streamer.Identity.Fingerprint));
        Assert.False(streamer.Trust.IsTrusted(viewer.Identity.Fingerprint));
    }

    [Fact]
    public async Task Removing_trust_on_one_side_forces_new_pairing()
    {
        var streamerPrompt = new Prompt(true);
        await using var streamer = await StartStreamer(streamerPrompt);
        await using var viewer = new Peer { Name = "Viewer" };
        var viewerPrompt = new Prompt(true);
        await StreamClient.PairAsync(Ep(streamer), null, viewer.Name, viewer.Identity, viewer.Trust, viewerPrompt, default);
        await WaitUntil(() => streamer.Trust.IsTrusted(viewer.Identity.Fingerprint));

        streamer.Trust.Remove(viewer.Identity.Fingerprint);
        var hs = await StreamClient.PairAsync(Ep(streamer), null, viewer.Name, viewer.Identity, viewer.Trust, viewerPrompt, default);
        Assert.True(hs.NewlyPaired);
        Assert.Equal(2, viewerPrompt.Requests.Count);
    }

    [Fact]
    public async Task Wrong_expected_fingerprint_is_refused()
    {
        await using var streamer = await StartStreamer(new Prompt(true));
        await using var viewer = new Peer { Name = "Viewer" };
        await Assert.ThrowsAsync<PairingRejectedException>(() =>
            StreamClient.PairAsync(Ep(streamer), new string('F', 64), viewer.Name, viewer.Identity, viewer.Trust, new Prompt(true), default));
    }

    [Fact]
    public async Task Viewer_receives_info_video_and_audio_starting_at_keyframe()
    {
        await using var streamer = await StartStreamer(new Prompt(true));
        int keyframeRequests = 0;
        streamer.Server!.KeyframeRequested += () => Interlocked.Increment(ref keyframeRequests);
        await using var viewer = new Peer { Name = "Viewer" };

        await using var client = new StreamClient(viewer.Identity, viewer.Trust, new Prompt(true));
        Assert.Null(await client.JoinAsync(Ep(streamer), null, viewer.Name, default));
        var sink = new Sink();
        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(sink, cts.Token);

        Assert.Equal(1280, (await sink.Info.Task.WaitAsync(TimeSpan.FromSeconds(5))).Width);
        await WaitUntil(() => streamer.Server.Viewers.Count == 1);
        Assert.True(keyframeRequests >= 1);

        streamer.Server.BroadcastVideo(new VideoPacket(1, false, new byte[] { 1 }));  // descartado: espera quadro-chave
        streamer.Server.BroadcastVideo(new VideoPacket(2, true, new byte[] { 2 }));
        streamer.Server.BroadcastVideo(new VideoPacket(3, false, new byte[] { 3 }));
        streamer.Server.BroadcastAudio(new AudioPacket(4, new byte[] { 4 }));

        await WaitUntil(() => sink.Video.Count == 2 && sink.Audio.Count == 1);
        Assert.Equal(new long[] { 2, 3 }, sink.Video.Select(v => v.PtsUs));

        await streamer.Server.EndLiveAsync("fim");
        var end = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EndReason.Ended, end.Reason);
        Assert.Equal("fim", end.Message);
    }

    [Fact]
    public async Task Not_live_rejects_join()
    {
        await using var streamer = await StartStreamer(new Prompt(true), live: false);
        await using var viewer = new Peer { Name = "Viewer" };
        await using var client = new StreamClient(viewer.Identity, viewer.Trust, new Prompt(true));
        var r = await client.JoinAsync(Ep(streamer), null, viewer.Name, default);
        Assert.Equal(EndReason.Rejected, r!.Reason);
    }

    [Fact]
    public async Task Viewer_limit_is_enforced()
    {
        await using var streamer = await StartStreamer(new Prompt(true));
        streamer.Server!.ViewerLimit = 1;

        await using var v1 = new Peer { Name = "V1" };
        await using var c1 = new StreamClient(v1.Identity, v1.Trust, new Prompt(true));
        Assert.Null(await c1.JoinAsync(Ep(streamer), null, v1.Name, default));
        using var cts = new CancellationTokenSource();
        var run1 = c1.RunAsync(new Sink(), cts.Token);
        await WaitUntil(() => streamer.Server.Viewers.Count == 1);

        await using var v2 = new Peer { Name = "V2" };
        await using var c2 = new StreamClient(v2.Identity, v2.Trust, new Prompt(true));
        var r2 = await c2.JoinAsync(Ep(streamer), null, v2.Name, default);
        Assert.Equal(EndReason.Rejected, r2!.Reason);
        Assert.Contains("limite", r2.Message);
        cts.Cancel();
        await run1;
    }

    [Fact]
    public async Task Manual_approval_can_refuse()
    {
        var approver = new Approver(false);
        await using var streamer = await StartStreamer(new Prompt(true), approver);
        streamer.Server!.RequireApproval = true;
        await using var viewer = new Peer { Name = "Viewer" };
        await using var client = new StreamClient(viewer.Identity, viewer.Trust, new Prompt(true));
        var r = await client.JoinAsync(Ep(streamer), null, viewer.Name, default);
        Assert.Equal(EndReason.Rejected, r!.Reason);
        Assert.Equal(1, approver.Calls);
    }

    [Fact]
    public async Task Kick_ends_viewer_session()
    {
        await using var streamer = await StartStreamer(new Prompt(true));
        await using var viewer = new Peer { Name = "Viewer" };
        await using var client = new StreamClient(viewer.Identity, viewer.Trust, new Prompt(true));
        Assert.Null(await client.JoinAsync(Ep(streamer), null, viewer.Name, default));
        var run = client.RunAsync(new Sink(), default);
        await WaitUntil(() => streamer.Server!.Viewers.Count == 1);

        streamer.Server!.Kick(streamer.Server.Viewers[0].Id, "tchau");
        var end = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EndReason.Kicked, end.Reason);
        await WaitUntil(() => streamer.Server.Viewers.Count == 0);
    }

    [Fact]
    public async Task Garbage_connection_does_not_break_server()
    {
        await using var streamer = await StartStreamer(new Prompt(true));
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(Ep(streamer));
            await tcp.GetStream().WriteAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        }
        await using var viewer = new Peer { Name = "Viewer" };
        await StreamClient.PairAsync(Ep(streamer), null, viewer.Name, viewer.Identity, viewer.Trust, new Prompt(true), default);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("Condição não atingida.");
            await Task.Delay(20);
        }
    }
}

public class ViewerDedupTests
{
    private sealed class Yes : IPairingPrompt, IJoinApprover
    {
        public Task<bool> ConfirmAsync(PairingRequest request, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ApproveAsync(string viewerName, string fingerprint, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class NullSink : IStreamSink
    {
        public void OnStreamInfo(StreamInfoMsg info) { }
        public void OnVideo(VideoPacket packet) { }
        public void OnAudio(AudioPacket packet) { }
        public void OnRoundTrip(TimeSpan rtt) { }
    }

    [Fact]
    public async Task Same_pc_joining_again_replaces_old_connection_and_counts_once()
    {
        using var sid = DeviceIdentity.Create();
        using var vid = DeviceIdentity.Create();
        var yes = new Yes();
        await using var server = new StreamServer(sid, new TrustStore(null), () => "S", yes, yes) { ViewerLimit = 1 };
        server.Start(0);
        server.BeginLive(new StreamInfoMsg(640, 360, 30, 1000, false, 48000, 2, "x"));
        var ep = new IPEndPoint(IPAddress.Loopback, server.Port);
        var trust = new TrustStore(null);

        await using var c1 = new StreamClient(vid, trust, yes);
        Assert.Null(await c1.JoinAsync(ep, null, "V", default));
        var run1 = c1.RunAsync(new NullSink(), default);
        while (server.Viewers.Count == 0) await Task.Delay(10);

        // Mesmo PC de novo (limite 1 não pode barrar).
        await using var c2 = new StreamClient(vid, trust, yes);
        Assert.Null(await c2.JoinAsync(ep, null, "V", default));
        using var cts = new CancellationTokenSource();
        var run2 = c2.RunAsync(new NullSink(), cts.Token);

        var end1 = await run1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EndReason.Kicked, end1.Reason);
        await Task.Delay(200);
        Assert.Single(server.Viewers);

        // Sair avisando: some da lista na hora.
        await c2.SayByeAsync();
        var start = Environment.TickCount64;
        while (server.Viewers.Count > 0 && Environment.TickCount64 - start < 3000) await Task.Delay(20);
        Assert.Empty(server.Viewers);
        cts.Cancel();
        await run2;
    }
}
