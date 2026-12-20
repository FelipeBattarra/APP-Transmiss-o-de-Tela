namespace Transmissao.Core.Security;

/// <summary>Protege segredos em disco (no Windows: DPAPI do usuário atual).</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>Sem proteção. Usado apenas em testes.</summary>
public sealed class NoOpKeyProtector : IKeyProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}
