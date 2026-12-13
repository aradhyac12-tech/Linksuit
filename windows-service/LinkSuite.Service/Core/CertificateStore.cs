using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LinkSuite.Service.Core;

/// <summary>
/// The server certificate is created once and kept forever (valid for 100 years). The phone pins
/// this certificate's SHA-256 fingerprint at pairing time, so regenerating it would silently
/// break every pairing. It is only ever created when no usable file exists.
/// </summary>
internal static class CertificateStore
{
    public static X509Certificate2 LoadOrCreate()
    {
        if (File.Exists(AppPaths.CertFile))
        {
            try
            {
                var cert = new X509Certificate2(AppPaths.CertFile, (string?)null, X509KeyStorageFlags.Exportable);
                if (cert.HasPrivateKey) return cert;
                cert.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"Existing certificate could not be loaded, creating a new one (phones must re-pair): {ex.Message}");
            }
        }
        return CreateNew();
    }

    private static X509Certificate2 CreateNew()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN=LinkSuite {Environment.MachineName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(100));
        var pfx = ephemeral.Export(X509ContentType.Pfx);
        File.WriteAllBytes(AppPaths.CertFile, pfx);

        // Re-import from the PFX so SChannel gets a usable (non-ephemeral) private key.
        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }
}
