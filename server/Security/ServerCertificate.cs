using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Wiremote.Security;

/// <summary>The self-signed certificate the apps pin. Created once and never replaced silently.</summary>
public sealed class ServerCertificate : IDisposable
{
    public X509Certificate2 Certificate { get; }

    /// <summary>SHA-256 of the whole certificate.</summary>
    public byte[] Fingerprint { get; }

    private ServerCertificate(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = SHA256.HashData(certificate.RawData);
    }

    /// <summary>The first 100 bits of the fingerprint: short enough to type, too long to forge.</summary>
    public string ShortFingerprint => Base32.Encode(Fingerprint, 20);

    /// <summary>The form browsers show: AA:BB:...</summary>
    public string DisplayFingerprint => string.Join(':', Fingerprint.Select(b => b.ToString("X2")));

    public static ServerCertificate LoadOrCreate(string path)
    {
        if (!File.Exists(path)) AppPaths.WritePrivate(path, Create());
        try
        {
            // Windows' TLS stack cannot use ephemeral keys, so the default key storage is used there.
            var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            return new ServerCertificate(X509CertificateLoader.LoadPkcs12FromFile(path, null, flags));
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException(
                $"The certificate {path} cannot be read ({ex.Message}). Delete it to create a new one; all devices must then be paired again.");
        }
    }

    private static byte[] Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Wiremote", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        try { names.AddDnsName(Dns.GetHostName()); } catch { }
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    public void Dispose() => Certificate.Dispose();
}
