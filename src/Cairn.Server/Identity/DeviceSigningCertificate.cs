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

        var persisted = LoadOrCreate(keyPath, ResolveKeyStorageFlags(OperatingSystem.IsMacOS()));
        options.AddEncryptionCertificate(persisted).AddSigningCertificate(persisted);
    }

    internal static X509KeyStorageFlags ResolveKeyStorageFlags(bool isMacOS) =>
        // macOS throws PlatformNotSupportedException for EphemeralKeySet; DefaultKeySet uses an
        // isolated temporary keychain without persisting into the user's login keychain.
        isMacOS ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;

    internal static X509Certificate2 LoadOrCreate(string keyPath, X509KeyStorageFlags keyStorageFlags)
    {
        DataDirectory.CreatePrivate(keyPath);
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
            byte[]? pkcs12 = null;
            try
            {
                pkcs12 = certificate.Export(X509ContentType.Pkcs12);
                using (var stream = DataDirectory.CreateFile(temporary))
                {
                    stream.Write(pkcs12);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, file);
            }
            finally
            {
                if (pkcs12 is not null) CryptographicOperations.ZeroMemory(pkcs12);
                File.Delete(temporary);
            }
        }

        return X509CertificateLoader.LoadPkcs12FromFile(file, password: null, keyStorageFlags);
    }
}
