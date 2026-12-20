using Transmissao.Core.Protocol;
using Transmissao.Core.Security;

namespace Transmissao.Core.Net;

public sealed record PairingRequest(string RemoteName, string RemoteFingerprint, string Code, bool Incoming);

/// <summary>Mostra o código para a pessoa e devolve se ela confirmou que é igual nos dois PCs.</summary>
public interface IPairingPrompt
{
    Task<bool> ConfirmAsync(PairingRequest request, CancellationToken ct);
}

public sealed record HandshakeResult(string RemoteName, string RemoteFingerprint, ConnectPurpose Purpose, bool NewlyPaired);

public sealed class PairingRejectedException(string message) : Exception(message);

/// <summary>
/// Troca de Hello, verificação de confiança e, se preciso, pareamento por código.
/// O cliente (quem conecta) é o "iniciador"; o servidor é o "respondedor".
/// </summary>
public static class Handshake
{
    public static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);
    public const int MaxNameLength = 48;

    public static async Task<HandshakeResult> RunInitiatorAsync(
        SecureChannel channel, string localName, ConnectPurpose purpose, TrustStore trust,
        IPairingPrompt prompt, string? expectedFingerprint, CancellationToken ct)
    {
        if (expectedFingerprint != null &&
            !string.Equals(expectedFingerprint, channel.RemoteFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new PairingRejectedException("A identidade do outro PC não confere com a anunciada na rede.");

        await channel.SendJsonAsync(MessageType.Hello, new HelloMsg(ProtocolInfo.Version, Sanitize(localName), purpose), ct);
        var hello = await channel.ExpectAsync<HelloMsg>(MessageType.Hello, ct);
        CheckVersion(hello);
        var remoteName = Sanitize(hello.DeviceName);

        var (bothTrusted, _) = await ExchangeTrustAsync(channel, trust, ct);
        if (bothTrusted)
        {
            trust.Rename(channel.RemoteFingerprint, remoteName);
            return new HandshakeResult(remoteName, channel.RemoteFingerprint, purpose, false);
        }

        using var pairingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pairingCts.CancelAfter(PairingTimeout);
        var pct = pairingCts.Token;

        var clientNonce = PairingCode.NewNonce();
        await channel.SendJsonAsync(MessageType.PairCommit, new PairCommitMsg(Convert.ToBase64String(PairingCode.Commit(clientNonce))), pct);
        var serverNonce = DecodeNonce((await channel.ExpectAsync<PairNonceMsg>(MessageType.PairNonce, pct)).Nonce);
        await channel.SendJsonAsync(MessageType.PairReveal, new PairRevealMsg(Convert.ToBase64String(clientNonce)), pct);

        var code = PairingCode.Compute(channel.RemoteFingerprint, channel.LocalFingerprint, serverNonce, clientNonce);
        await DecideAsync(channel, prompt, new PairingRequest(remoteName, channel.RemoteFingerprint, code, Incoming: false), pct);

        trust.Add(channel.RemoteFingerprint, remoteName);
        return new HandshakeResult(remoteName, channel.RemoteFingerprint, purpose, true);
    }

    /// <param name="pairingAllowed">Chamado antes de iniciar um pareamento; permite limitar tentativas.</param>
    public static async Task<HandshakeResult> RunResponderAsync(
        SecureChannel channel, string localName, TrustStore trust, IPairingPrompt prompt,
        Func<IDisposable?> pairingAllowed, CancellationToken ct)
    {
        var hello = await channel.ExpectAsync<HelloMsg>(MessageType.Hello, ct);
        CheckVersion(hello);
        var remoteName = Sanitize(hello.DeviceName);
        await channel.SendJsonAsync(MessageType.Hello, new HelloMsg(ProtocolInfo.Version, Sanitize(localName), hello.Purpose), ct);

        var (bothTrusted, _) = await ExchangeTrustAsync(channel, trust, ct);
        if (bothTrusted)
        {
            trust.Rename(channel.RemoteFingerprint, remoteName);
            return new HandshakeResult(remoteName, channel.RemoteFingerprint, hello.Purpose, false);
        }

        using var slot = pairingAllowed()
                         ?? throw new PairingRejectedException("Pareamento temporariamente bloqueado (muitas tentativas ou outro em andamento).");

        using var pairingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pairingCts.CancelAfter(PairingTimeout);
        var pct = pairingCts.Token;

        var commitment = Convert.FromBase64String((await channel.ExpectAsync<PairCommitMsg>(MessageType.PairCommit, pct)).Commitment);
        var serverNonce = PairingCode.NewNonce();
        await channel.SendJsonAsync(MessageType.PairNonce, new PairNonceMsg(Convert.ToBase64String(serverNonce)), pct);
        var clientNonce = DecodeNonce((await channel.ExpectAsync<PairRevealMsg>(MessageType.PairReveal, pct)).Nonce);
        if (!PairingCode.VerifyCommit(commitment, clientNonce))
            throw new PairingRejectedException("Falha na verificação do pareamento (compromisso inválido).");

        var code = PairingCode.Compute(channel.LocalFingerprint, channel.RemoteFingerprint, serverNonce, clientNonce);
        await DecideAsync(channel, prompt, new PairingRequest(remoteName, channel.RemoteFingerprint, code, Incoming: true), pct);

        trust.Add(channel.RemoteFingerprint, remoteName);
        return new HandshakeResult(remoteName, channel.RemoteFingerprint, hello.Purpose, true);
    }

    private static async Task<(bool bothTrusted, bool remoteTrustsUs)> ExchangeTrustAsync(SecureChannel channel, TrustStore trust, CancellationToken ct)
    {
        bool weTrust = trust.IsTrusted(channel.RemoteFingerprint);
        await channel.SendJsonAsync(MessageType.Ready, new ReadyMsg(weTrust), ct);
        var remote = await channel.ExpectAsync<ReadyMsg>(MessageType.Ready, ct);
        return (weTrust && remote.Paired, remote.Paired);
    }

    private static async Task DecideAsync(SecureChannel channel, IPairingPrompt prompt, PairingRequest request, CancellationToken ct)
    {
        // A pessoa decide enquanto a decisão do outro lado chega em paralelo.
        var remoteDecisionTask = channel.ExpectAsync<PairDecisionMsg>(MessageType.PairDecision, ct);
        bool accepted;
        try
        {
            accepted = await prompt.ConfirmAsync(request, ct);
        }
        catch (OperationCanceledException)
        {
            accepted = false;
        }

        try
        {
            await channel.SendJsonAsync(MessageType.PairDecision, new PairDecisionMsg(accepted), ct);
        }
        catch when (!accepted)
        {
            // Se recusamos e a conexão já caiu, não importa.
        }

        if (!accepted)
        {
            _ = remoteDecisionTask.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // evita exceção não observada
            throw new PairingRejectedException("Pareamento recusado neste PC.");
        }

        var remote = await remoteDecisionTask;
        if (!remote.Accepted)
            throw new PairingRejectedException("Pareamento recusado no outro PC.");
    }

    private static byte[] DecodeNonce(string value)
    {
        byte[] nonce;
        try { nonce = Convert.FromBase64String(value); }
        catch (FormatException) { throw new ProtocolException("Nonce inválido."); }
        if (nonce.Length != PairingCode.NonceSize) throw new ProtocolException("Nonce com tamanho inválido.");
        return nonce;
    }

    private static void CheckVersion(HelloMsg hello)
    {
        if (hello.ProtocolVersion != ProtocolInfo.Version)
            throw new ProtocolException($"Versão incompatível do app no outro PC (protocolo {hello.ProtocolVersion}, esperado {ProtocolInfo.Version}). Atualize os dois.");
    }

    public static string Sanitize(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = "PC sem nome";
        return clean.Length > MaxNameLength ? clean[..MaxNameLength] : clean;
    }
}
