using Transmissao.Core.Security;

namespace Transmissao.Tests;

public class SecurityTests
{
    [Fact]
    public void Identity_persists_and_reloads()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "id.bin");
        using var a = DeviceIdentity.LoadOrCreate(path, new NoOpKeyProtector());
        using var b = DeviceIdentity.LoadOrCreate(path, new NoOpKeyProtector());
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.True(Fingerprints.IsValid(a.Fingerprint));
        Assert.True(b.Certificate.HasPrivateKey);
    }

    [Fact]
    public void Commit_verification()
    {
        var n = PairingCode.NewNonce();
        Assert.True(PairingCode.VerifyCommit(PairingCode.Commit(n), n));
        Assert.False(PairingCode.VerifyCommit(PairingCode.Commit(n), PairingCode.NewNonce()));
    }

    [Fact]
    public void Code_is_six_digits_and_depends_on_all_inputs()
    {
        var fpS = new string('A', 64);
        var fpC = new string('B', 64);
        var nS = PairingCode.NewNonce();
        var nC = PairingCode.NewNonce();
        var code = PairingCode.Compute(fpS, fpC, nS, nC);
        Assert.Matches(@"^\d{3} \d{3}$", code);
        Assert.Equal(code, PairingCode.Compute(fpS, fpC, nS, nC));
        // Trocar qualquer entrada muda o código (com altíssima probabilidade).
        Assert.NotEqual(code, PairingCode.Compute(fpC, fpS, nS, nC));
        Assert.NotEqual(code, PairingCode.Compute(fpS, fpC, PairingCode.NewNonce(), nC));
    }

    [Fact]
    public void Trust_store_persists()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "trust.json");
        var fp = new string('C', 64);
        new TrustStore(path).Add(fp, "PC da sala");
        var reloaded = new TrustStore(path);
        Assert.True(reloaded.IsTrusted(fp));
        Assert.Equal("PC da sala", reloaded.Get(fp)!.Name);
        reloaded.Remove(fp);
        Assert.False(new TrustStore(path).IsTrusted(fp));
    }

    [Fact]
    public void Trust_store_rejects_invalid_fingerprint()
    {
        Assert.Throws<ArgumentException>(() => new TrustStore(null).Add("xyz", "x"));
    }
}
