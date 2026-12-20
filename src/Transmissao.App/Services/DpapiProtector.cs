using System.Security.Cryptography;
using System.Text;
using Transmissao.Core.Security;

namespace Transmissao.App.Services;

/// <summary>Protege a chave privada com o DPAPI: só o usuário atual do Windows consegue ler.</summary>
public sealed class DpapiProtector : IKeyProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TransmissaoDeTela.identity.v1");
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}
