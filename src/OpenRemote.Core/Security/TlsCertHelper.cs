using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OpenRemote.Core.Network;

namespace OpenRemote.Core.Security;

/// <summary>
/// Generates and caches a persistent self-signed X.509 certificate for optional local network (Wi-Fi / LAN) HTTPS/WSS.
/// </summary>
public static class TlsCertHelper
{
    public static X509Certificate2 GetOrCreateSelfSignedCert(string dataDirectory)
    {
        var pfxPath = Path.Combine(dataDirectory, "tls-cert.pfx");
        var keyPath = Path.Combine(dataDirectory, "tls-cert.key");

        if (File.Exists(pfxPath) && File.Exists(keyPath))
        {
            try
            {
                var pwd = File.ReadAllText(keyPath).Trim();
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    pfxPath,
                    pwd,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                if (loaded.NotAfter > DateTime.UtcNow.AddDays(7))
                    return loaded;
                loaded.Dispose();
            }
            catch
            {
                // Regenerate cleanly if unreadable or expired
            }
        }

        Directory.CreateDirectory(dataDirectory);
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN=OpenRemote ({Environment.MachineName})",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        foreach (var addr in NetworkHelper.GetLanAddresses())
        {
            if (IPAddress.TryParse(addr.IpAddress, out var ip))
                san.AddIpAddress(ip);
        }
        req.CertificateExtensions.Add(san.Build());

        using var selfSigned = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(2));

        var newPwd = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pfxBytes = selfSigned.Export(X509ContentType.Pfx, newPwd);
        File.WriteAllBytes(pfxPath, pfxBytes);
        File.WriteAllText(keyPath, newPwd);

        return X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            newPwd,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }
}
