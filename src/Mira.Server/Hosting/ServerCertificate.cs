using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Mira.Server.Hosting;

/// <summary>
/// Self-signed TLS certificate for the device API (NFR-SEC-001). LAN servers have no public domain
/// (FR-CON-006), so mobile clients pin this certificate's SHA-256 fingerprint, which is delivered
/// inside the pairing QR code.
/// </summary>
internal static class ServerCertificate
{
    private const string FileName = "device-api.pfx";

    public static X509Certificate2 LoadOrCreate(string directory, ILogger logger)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        if (File.Exists(path))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.UserKeySet);
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(30))
                {
                    return existing;
                }

                logger.LogWarning("Device API certificate is expiring or invalid; generating a new one. Devices must re-pair.");
                existing.Dispose();
            }
            catch (CryptographicException ex)
            {
                logger.LogWarning(ex, "Device API certificate could not be loaded; generating a new one. Devices must re-pair.");
            }

            File.Move(path, path + $".{DateTime.UtcNow:yyyyMMddHHmmss}.bak", overwrite: true);
        }

        var pfx = CreateSelfSigned();
        File.WriteAllBytes(path, pfx);
        logger.LogInformation("Generated a new device API certificate at {Path}", path);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
    }

    public static byte[] CreateSelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=MIRA {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        return certificate.Export(X509ContentType.Pfx);
    }

    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
}
