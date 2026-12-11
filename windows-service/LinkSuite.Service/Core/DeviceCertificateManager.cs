using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LinkSuite.Service.Core;

/// <summary>
/// Generates/loads a self-signed TLS certificate identifying this PC.
/// Used for TOFU pairing — the fingerprint is pinned by the phone after
/// pairing, not a password or PIN.
/// </summary>
public class DeviceCertificateManager
{
    private readonly string _certPath;
    public X509Certificate2 Certificate { get; }
    public string Fingerprint => Certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public DeviceCertificateManager()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LinkSuite");
        Directory.CreateDirectory(dir);
        _certPath = Path.Combine(dir, "device.pfx");

        Certificate = File.Exists(_certPath)
            ? new X509Certificate2(_certPath, (string?)null, X509KeyStorageFlags.Exportable)
            : GenerateAndSave();
    }

    private X509Certificate2 GenerateAndSave()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN=LinkSuite-{Environment.MachineName}",
            rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = req.CreateSelfSigned(DateTimeOffset.Now, DateTimeOffset.Now.AddYears(10));
        var bytes = cert.Export(X509ContentType.Pfx);
        File.WriteAllBytes(_certPath, bytes);
        return new X509Certificate2(bytes, (string?)null, X509KeyStorageFlags.Exportable);
    }
}
