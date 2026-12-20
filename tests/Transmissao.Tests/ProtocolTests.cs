using Transmissao.Core.Protocol;

namespace Transmissao.Tests;

public class ProtocolTests
{
    [Fact]
    public async Task Frame_roundtrip()
    {
        var ms = new MemoryStream();
        await FrameIO.WriteAsync(ms, MessageType.Video, new byte[] { 1, 2, 3 }, default);
        await FrameIO.WriteAsync(ms, MessageType.Bye, ReadOnlyMemory<byte>.Empty, default);
        ms.Position = 0;
        var a = await FrameIO.ReadAsync(ms, default);
        var b = await FrameIO.ReadAsync(ms, default);
        var c = await FrameIO.ReadAsync(ms, default);
        Assert.Equal(MessageType.Video, a!.Type);
        Assert.Equal(new byte[] { 1, 2, 3 }, a.Payload);
        Assert.Equal(MessageType.Bye, b!.Type);
        Assert.Null(c);
    }

    [Fact]
    public async Task Oversized_control_message_is_rejected()
    {
        var ms = new MemoryStream(new byte[] { (byte)MessageType.Hello, 0x00, 0x10, 0x00, 0x00 });
        await Assert.ThrowsAsync<ProtocolException>(() => FrameIO.ReadAsync(ms, default));
    }

    [Fact]
    public async Task Unknown_type_is_rejected()
    {
        var ms = new MemoryStream(new byte[] { 250, 0, 0, 0, 0 });
        await Assert.ThrowsAsync<ProtocolException>(() => FrameIO.ReadAsync(ms, default));
    }

    [Fact]
    public async Task Truncated_message_throws()
    {
        var ms = new MemoryStream(new byte[] { (byte)MessageType.Video, 0, 0, 0, 10, 1, 2 });
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameIO.ReadAsync(ms, default));
    }

    [Fact]
    public void Video_and_audio_packets_roundtrip()
    {
        var v = VideoPacket.Parse(new VideoPacket(123456789, true, new byte[] { 9, 8 }).Serialize());
        Assert.Equal(123456789, v.PtsUs);
        Assert.True(v.IsKeyframe);
        Assert.Equal(new byte[] { 9, 8 }, v.Data.ToArray());

        var a = AudioPacket.Parse(new AudioPacket(42, new byte[] { 7 }).Serialize());
        Assert.Equal(42, a.PtsUs);
        Assert.Equal(new byte[] { 7 }, a.Data.ToArray());
    }

    [Fact]
    public void Invalid_json_becomes_protocol_exception()
    {
        Assert.Throws<ProtocolException>(() => Json.Decode<HelloMsg>("{nope"u8.ToArray()));
    }
}
