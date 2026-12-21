using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Transmissao.Core.Protocol;
using Transmissao.Core.Security;

namespace Transmissao.Core.Net;

/// <summary>
/// Conexão TCP + TLS com autenticação mútua por certificados autoassinados.
/// A validação da cadeia é substituída pela verificação da impressão digital
/// contra a lista de dispositivos pareados (feita no <see cref="Handshake"/>).
/// </summary>
public sealed class SecureChannel : IAsyncDisposable
{
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private const string TargetHost = "transmissao-de-tela";

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;

    public string RemoteFingerprint { get; }
    public string LocalFingerprint { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public SslProtocols Protocol => _ssl.SslProtocol;

    private SecureChannel(TcpClient tcp, SslStream ssl, string localFp, string remoteFp)
    {
        _tcp = tcp;
        _ssl = ssl;
        LocalFingerprint = localFp;
        RemoteFingerprint = remoteFp;
        RemoteEndPoint = (IPEndPoint)tcp.Client.RemoteEndPoint!;
    }

    public static async Task<SecureChannel> ConnectAsync(IPEndPoint endpoint, DeviceIdentity identity, CancellationToken ct)
    {
        var tcp = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);
            await tcp.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
            ConfigureSocket(tcp);

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = TargetHost,
                ClientCertificates = new X509CertificateCollection { identity.Certificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = SslProtocols.None, // deixa o sistema escolher (TLS 1.3 no Win11, 1.2 no Win10)
            };
            await ssl.AuthenticateAsClientAsync(options, timeout.Token).ConfigureAwait(false);
            return Finish(tcp, ssl, identity);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static async Task<SecureChannel> AcceptAsync(TcpClient tcp, DeviceIdentity identity, CancellationToken ct)
    {
        try
        {
            ConfigureSocket(tcp);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HandshakeTimeout);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = SslProtocols.None,
            };
            await ssl.AuthenticateAsServerAsync(options, timeout.Token).ConfigureAwait(false);
            return Finish(tcp, ssl, identity);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static void ConfigureSocket(TcpClient tcp)
    {
        tcp.NoDelay = true;
        // Buffer de envio pequeno de propósito: com 1 MB, numa VPN/internet a 3 Mbps cabiam ~3 s de vídeo
        // "presos" no Windows, virando ping alto. Pequeno, o atraso aparece na nossa fila, onde dá para
        // reagir (baixar a taxa de bits ou pular quadros).
        tcp.SendBufferSize = 64 * 1024;
        tcp.ReceiveBufferSize = 1024 * 1024;
    }

    private static SecureChannel Finish(TcpClient tcp, SslStream ssl, DeviceIdentity identity)
    {
        // Recusa qualquer coisa abaixo de TLS 1.2 (os valores do enum crescem com a versão).
        if (ssl.SslProtocol < SslProtocols.Tls12)
        {
            ssl.Dispose();
            throw new AuthenticationException($"Protocolo TLS antigo recusado: {ssl.SslProtocol}.");
        }
        var remote = ssl.RemoteCertificate ?? throw new AuthenticationException("O outro lado não apresentou certificado.");
        return new SecureChannel(tcp, ssl, identity.Fingerprint, Fingerprints.Of(remote));
    }

    public async Task SendAsync(MessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FrameIO.WriteAsync(_ssl, type, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendJsonAsync<T>(MessageType type, T message, CancellationToken ct) =>
        SendAsync(type, Json.Encode(message), ct);

    public Task<Message?> ReceiveAsync(CancellationToken ct) => FrameIO.ReadAsync(_ssl, ct);

    /// <summary>Recebe a próxima mensagem e exige que seja do tipo esperado.</summary>
    public async Task<T> ExpectAsync<T>(MessageType type, CancellationToken ct)
    {
        var msg = await ReceiveAsync(ct).ConfigureAwait(false)
                  ?? throw new EndOfStreamException("A conexão foi encerrada pelo outro lado.");
        if (msg.Type != type)
            throw new ProtocolException($"Esperava {type}, recebeu {msg.Type}.");
        return Json.Decode<T>(msg.Payload);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { await _ssl.DisposeAsync().ConfigureAwait(false); } catch { /* ignora */ }
        _tcp.Dispose();
        _writeLock.Dispose();
    }
}
