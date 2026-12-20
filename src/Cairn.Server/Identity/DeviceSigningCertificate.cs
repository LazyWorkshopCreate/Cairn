using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OpenIddict.Server;
using Cairn.Server.Hosting;

namespace Cairn.Server.Identity;

public static class DeviceSigningCertificate
{
    public static void Configure(OpenIddictServerBuilder options, IConfiguration configuration)
    {
        var keyPath = configuration["DataProtection:KeyPath"];
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
            return;
        }

        Directory.CreateDirectory(keyPath);
        var file = Path.Combine(keyPath, "device-token-certificate.pfx");
        if (!File.Exists(file))
        {
            using var rsa = RSA.Create(3072);
            var request = new CertificateRequest("CN=Cairn Device Tokens", rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddYears(5));
            var temporary = Path.Combine(keyPath, $".certificate-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = DataDirectory.CreateFile(temporary))
                {
                    stream.Write(certificate.Export(X509ContentType.Pkcs12));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, file);
            }
            finally { File.Delete(temporary); }
        }

        var persisted = X509CertificateLoader.LoadPkcs12FromFile(file, password: null,
            X509KeyStorageFlags.EphemeralKeySet);
        options.AddEncryptionCertificate(persisted).AddSigningCertificate(persisted);
    }
}
