using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Transmissao.Core.Security;

/// <summary>
/// Pareamento por comparação de código (estilo Bluetooth "numeric comparison" / ZRTP):
///  1. O cliente envia H(nonceC) (compromisso).
///  2. O servidor responde com nonceS.
///  3. O cliente revela nonceC; o servidor confere o compromisso.
///  4. Os dois calculam código = H(fpServidor | fpCliente | nonceS | nonceC) mod 10^6.
/// Como o cliente se compromete antes de ver nonceS, e o servidor escolhe nonceS antes de ver nonceC,
/// um atacante no meio não consegue "procurar" valores que façam os códigos das duas pontas coincidirem:
/// tem 1 chance em 1.000.000 por tentativa.
/// </summary>
public static class PairingCode
{
    public const int NonceSize = 32;

    public static byte[] NewNonce() => RandomNumberGenerator.GetBytes(NonceSize);

    public static byte[] Commit(byte[] nonce)
    {
        var data = Concat(Encoding.ASCII.GetBytes("TDT-commit-v1"), nonce);
        return SHA256.HashData(data);
    }

    public static bool VerifyCommit(byte[] commitment, byte[] nonce) =>
        commitment.Length == 32 && CryptographicOperations.FixedTimeEquals(commitment, Commit(nonce));

    public static string Compute(string serverFingerprint, string clientFingerprint, byte[] serverNonce, byte[] clientNonce)
    {
        var data = Concat(
            Encoding.ASCII.GetBytes("TDT-sas-v1|"),
            Encoding.ASCII.GetBytes(serverFingerprint.ToUpperInvariant()),
            Encoding.ASCII.GetBytes("|"),
            Encoding.ASCII.GetBytes(clientFingerprint.ToUpperInvariant()),
            serverNonce,
            clientNonce);
        var hash = SHA256.HashData(data);
        uint value = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        var s = value.ToString("D6");
        return $"{s[..3]} {s[3..]}";
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int offset = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, offset);
            offset += p.Length;
        }
        return result;
    }
}
