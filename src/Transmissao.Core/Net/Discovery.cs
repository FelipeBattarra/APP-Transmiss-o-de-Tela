using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Transmissao.Core.Logging;
using Transmissao.Core.Security;

namespace Transmissao.Core.Net;

public sealed record DiscoveredDevice(string Fingerprint, string Name, IPEndPoint EndPoint, bool IsLive, DateTime LastSeenUtc);

internal sealed record Announcement(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("live")] bool Live);

[JsonSerializable(typeof(Announcement))]
internal partial class DiscoveryJsonContext : JsonSerializerContext;

/// <summary>
/// Descoberta na LAN por UDP multicast (e broadcast como reserva).
/// O anúncio não é confiável por si só: a identidade é confirmada pelo TLS ao conectar.
/// </summary>
public sealed class Discovery : IAsyncDisposable
{
    public const int DiscoveryPort = 47800;
    public static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.84.84");
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Expiry = TimeSpan.FromSeconds(7);
    private const int MaxPacket = 1024;

    private readonly string _fingerprint;
    private readonly Func<(string name, int port, bool live)> _state;
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly int _port;
    private Socket? _receiver;
    private Task? _receiveTask, _announceTask;

    public event Action? DevicesChanged;

    public Discovery(string fingerprint, Func<(string name, int port, bool live)> state, int port = DiscoveryPort)
    {
        _fingerprint = fingerprint;
        _state = state;
        _port = port;
    }

    public IReadOnlyList<DiscoveredDevice> Devices =>
        _devices.Values.Where(d => DateTime.UtcNow - d.LastSeenUtc < Expiry).OrderBy(d => d.Name).ToList();

    public void Start()
    {
        _receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _receiver.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _receiver.Bind(new IPEndPoint(IPAddress.Any, _port));
        foreach (var local in LocalAddresses())
        {
            try
            {
                _receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(MulticastGroup, local));
            }
            catch (SocketException e)
            {
                Log.Warn($"Não foi possível entrar no grupo multicast pela interface {local}.", e);
            }
        }
        _receiveTask = Task.Run(() => ReceiveLoop(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoop(_cts.Token));
    }

    /// <summary>Força um anúncio imediato (ex.: ao entrar ou sair do ao vivo).</summary>
    public void AnnounceNow() => _ = Task.Run(SendAnnouncement);

    private async Task AnnounceLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(AnnounceInterval);
        do
        {
            SendAnnouncement();
            PruneExpired();
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void SendAnnouncement()
    {
        var (name, port, live) = _state();
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new Announcement(1, _fingerprint, Handshake.Sanitize(name), port, live), DiscoveryJsonContext.Default.Announcement);

        foreach (var (address, broadcast) in LocalInterfaces())
        {
            try
            {
                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
                // Força a saída do multicast por esta interface (PCs com VPN/VirtualBox têm várias).
                sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                sender.Bind(new IPEndPoint(address, 0));
                sender.SendTo(payload, new IPEndPoint(MulticastGroup, _port));
                if (broadcast != null) sender.SendTo(payload, new IPEndPoint(broadcast, _port));
            }
            catch (SocketException)
            {
                // Interface sem rota, desconectada etc.
            }
        }
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[MaxPacket];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _receiver!.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                Handle(buffer.AsSpan(0, result.ReceivedBytes), (IPEndPoint)result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { /* pacote grande demais: ignora */ }
            catch (Exception e)
            {
                Log.Warn("Erro ao receber anúncio de descoberta.", e);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    internal void Handle(ReadOnlySpan<byte> data, IPEndPoint from)
    {
        Announcement? a;
        try { a = JsonSerializer.Deserialize(data, DiscoveryJsonContext.Default.Announcement); }
        catch (JsonException) { return; }

        if (a is null || a.Version != 1 || !Fingerprints.IsValid(a.Id) || a.Port is < 1 or > 65535) return;
        if (string.Equals(a.Id, _fingerprint, StringComparison.OrdinalIgnoreCase)) return;

        var device = new DiscoveredDevice(a.Id, Handshake.Sanitize(a.Name), new IPEndPoint(from.Address, a.Port), a.Live, DateTime.UtcNow);
        bool changed = !_devices.TryGetValue(a.Id, out var old)
                       || old.Name != device.Name || old.IsLive != device.IsLive || !old.EndPoint.Equals(device.EndPoint);
        _devices[a.Id] = device;
        if (changed) DevicesChanged?.Invoke();
    }

    private void PruneExpired()
    {
        bool changed = false;
        foreach (var (id, d) in _devices)
        {
            if (DateTime.UtcNow - d.LastSeenUtc >= Expiry && _devices.TryRemove(id, out _))
                changed = true;
        }
        if (changed) DevicesChanged?.Invoke();
    }

    private static IEnumerable<IPAddress> LocalAddresses() => LocalInterfaces().Select(i => i.address);

    private static List<(IPAddress address, IPAddress? broadcast)> LocalInterfaces()
    {
        var list = new List<(IPAddress, IPAddress?)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (!ni.SupportsMulticast) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                IPAddress? broadcast = null;
                if (ua.IPv4Mask is { } mask)
                {
                    var a = ua.Address.GetAddressBytes();
                    var m = mask.GetAddressBytes();
                    var b = new byte[4];
                    for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                    broadcast = new IPAddress(b);
                }
                list.Add((ua.Address, broadcast));
            }
        }
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _receiver?.Dispose();
        foreach (var t in new[] { _receiveTask, _announceTask })
        {
            if (t == null) continue;
            try { await t.ConfigureAwait(false); } catch { /* encerrando */ }
        }
        _cts.Dispose();
    }
}
