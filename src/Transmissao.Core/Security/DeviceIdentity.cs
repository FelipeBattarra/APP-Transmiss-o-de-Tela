using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Transmissao.Core.Security;

/// <summary>
/// Identidade do dispositivo: par de chaves ECDSA P-256 e certificado autoassinado.
/// A impressão digital (SHA-256 do certificado) é o ID do dispositivo.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }

    private DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = Fingerprints.Of(certificate);
    }

    public static DeviceIdentity Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=TransmissaoDeTela-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        return FromPkcs12(cert.Export(X509ContentType.Pkcs12));
    }

    /// <summary>
    /// Recarrega a partir de PKCS#12. No Windows o Schannel não aceita chaves efêmeras
    /// de CertificateRequest, por isso o certificado sempre passa por PKCS#12.
    /// </summary>
    private static DeviceIdentity FromPkcs12(byte[] pfx)
    {
        var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var cert = X509CertificateLoader.LoadPkcs12(pfx, null, flags | X509KeyStorageFlags.Exportable);
        return new DeviceIdentity(cert);
    }

    public static DeviceIdentity LoadOrCreate(string path, IKeyProtector protector)
    {
        if (File.Exists(path))
        {
            try
            {
                return FromPkcs12(protector.Unprotect(File.ReadAllBytes(path)));
            }
            catch (Exception e)
            {
                Logging.Log.Error("Identidade do dispositivo corrompida; gerando uma nova.", e);
            }
        }

        var identity = Create();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, protector.Protect(identity.Certificate.Export(X509ContentType.Pkcs12)));
        File.Move(tmp, path, overwrite: true);
        return identity;
    }

    public void Dispose() => Certificate.Dispose();
}

public static class Fingerprints
{
    public static string Of(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    /// <summary>Forma curta, para mostrar na interface (ex.: "A1B2-C3D4-E5F6").</summary>
    public static string Short(string fingerprint) =>
        fingerprint.Length < 12 ? fingerprint : $"{fingerprint[..4]}-{fingerprint[4..8]}-{fingerprint[8..12]}";

    public static bool IsValid(string? fp) =>
        fp is { Length: 64 } && fp.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
