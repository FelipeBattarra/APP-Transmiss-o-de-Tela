using System.Net;
using System.Text;
using Transmissao.Core.Net;

namespace Transmissao.Tests;

public class DiscoveryTests
{
    [Fact]
    public async Task Parses_valid_and_ignores_invalid_announcements()
    {
        var self = new string('A', 64);
        await using var d = new Discovery(self, () => ("me", 1, false), port: 0);
        var from = new IPEndPoint(IPAddress.Parse("192.168.0.10"), 5555);

        d.Handle(Encoding.UTF8.GetBytes($$"""{"v":1,"id":"{{new string('B', 64)}}","name":"Sala","port":47801,"live":true}"""), from);
        d.Handle(Encoding.UTF8.GetBytes($$"""{"v":1,"id":"{{self}}","name":"eu","port":47801,"live":true}"""), from);
        d.Handle(Encoding.UTF8.GetBytes("""{"v":1,"id":"curto","name":"x","port":1,"live":true}"""), from);
        d.Handle(Encoding.UTF8.GetBytes("lixo"), from);
        d.Handle(Encoding.UTF8.GetBytes($$"""{"v":1,"id":"{{new string('C', 64)}}","name":"x","port":0,"live":true}"""), from);

        var list = d.Devices;
        var only = Assert.Single(list);
        Assert.Equal("Sala", only.Name);
        Assert.True(only.IsLive);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.0.10"), 47801), only.EndPoint);
    }

    [Fact]
    public void Names_are_sanitized()
    {
        Assert.Equal("PC sem nome", Handshake.Sanitize("\u0000\u0007"));
        Assert.Equal(Handshake.MaxNameLength, Handshake.Sanitize(new string('x', 500)).Length);
    }
}
