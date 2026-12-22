using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;

namespace Cairn.Server.Tests;

[Trait("Category", "Unit")]
public sealed class DeviceSigningCertificateTests
{
    [Fact]
    public void ResolveKeyStorageFlagsUsesDefaultKeySetOnlyOnMacOS()
    {
        var macFlags = DeviceSigningCertificate.ResolveKeyStorageFlags(isMacOS: true);
        Assert.Equal(X509KeyStorageFlags.DefaultKeySet, macFlags);
        Assert.False(macFlags.HasFlag(X509KeyStorageFlags.EphemeralKeySet));
        Assert.False(macFlags.HasFlag(X509KeyStorageFlags.PersistKeySet));

        var nonMacFlags = DeviceSigningCertificate.ResolveKeyStorageFlags(isMacOS: false);
        Assert.Equal(X509KeyStorageFlags.EphemeralKeySet, nonMacFlags);
    }

    [Fact]
    public void LoadOrCreateRoundTripsPrivateKeyWithCurrentOsAndDefaultKeySetFlags()
    {
        var temp = Directory.CreateTempSubdirectory("cairn-cert-unit-");
        try
        {
            var keyPath = Path.Combine(temp.FullName, "keys");
            var currentOsFlags = DeviceSigningCertificate.ResolveKeyStorageFlags(OperatingSystem.IsMacOS());

            using var first = DeviceSigningCertificate.LoadOrCreate(keyPath, currentOsFlags);
            var file = Path.Combine(keyPath, "device-token-certificate.pfx");
            Assert.True(File.Exists(file));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(DataDirectory.FileMode, File.GetUnixFileMode(file));
            AssertPrivateKeyWorks(first);

            using var second = DeviceSigningCertificate.LoadOrCreate(keyPath, currentOsFlags);
            Assert.Equal(first.Thumbprint, second.Thumbprint);
            AssertPrivateKeyWorks(second);

            using var withDefault = DeviceSigningCertificate.LoadOrCreate(keyPath, X509KeyStorageFlags.DefaultKeySet);
            Assert.Equal(first.Thumbprint, withDefault.Thumbprint);
            AssertPrivateKeyWorks(withDefault);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ConfigureRegistersPersistedCertificateAndFallsBackToEphemeralWithoutKeyPath()
    {
        var temp = Directory.CreateTempSubdirectory("cairn-cert-config-");
        var certificates = new HashSet<X509Certificate2>(ReferenceEqualityComparer.Instance);
        try
        {
            var keyPath = Path.Combine(temp.FullName, "keys");
            var persistedConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataProtection:KeyPath"] = keyPath })
                .Build();

            var firstOptions = BuildOpenIddictOptions(persistedConfig);
            var secondOptions = BuildOpenIddictOptions(persistedConfig);

            var firstSigning = Assert.IsType<X509SecurityKey>(Assert.Single(firstOptions.SigningCredentials).Key);
            var firstEncryption = Assert.IsType<X509SecurityKey>(Assert.Single(firstOptions.EncryptionCredentials).Key);
            var secondSigning = Assert.IsType<X509SecurityKey>(Assert.Single(secondOptions.SigningCredentials).Key);
            var secondEncryption = Assert.IsType<X509SecurityKey>(Assert.Single(secondOptions.EncryptionCredentials).Key);

            certificates.Add(firstSigning.Certificate);
            certificates.Add(firstEncryption.Certificate);
            certificates.Add(secondSigning.Certificate);
            certificates.Add(secondEncryption.Certificate);

            Assert.True(firstSigning.Certificate.HasPrivateKey);
            Assert.True(firstEncryption.Certificate.HasPrivateKey);
            Assert.True(secondSigning.Certificate.HasPrivateKey);
            Assert.True(secondEncryption.Certificate.HasPrivateKey);

            var file = Path.Combine(keyPath, "device-token-certificate.pfx");
            Assert.True(File.Exists(file));
            using var diskCert = X509CertificateLoader.LoadPkcs12FromFile(file, password: null,
                X509KeyStorageFlags.DefaultKeySet);

            Assert.Equal(diskCert.Thumbprint, firstSigning.Certificate.Thumbprint);
            Assert.Equal(diskCert.Thumbprint, firstEncryption.Certificate.Thumbprint);
            Assert.Equal(diskCert.Thumbprint, secondSigning.Certificate.Thumbprint);
            Assert.Equal(diskCert.Thumbprint, secondEncryption.Certificate.Thumbprint);

            var ephemeralConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataProtection:KeyPath"] = "" })
                .Build();
            var ephemeralOptions = BuildOpenIddictOptions(ephemeralConfig);
            Assert.IsType<RsaSecurityKey>(Assert.Single(ephemeralOptions.SigningCredentials).Key);
            Assert.IsType<RsaSecurityKey>(Assert.Single(ephemeralOptions.EncryptionCredentials).Key);
            Assert.Single(Directory.GetFileSystemEntries(temp.FullName));
        }
        finally
        {
            foreach (var certificate in certificates)
                certificate.Dispose();
            temp.Delete(recursive: true);
        }
    }

    private static OpenIddictServerOptions BuildOpenIddictOptions(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddOpenIddict().AddServer(options =>
        {
            options.SetTokenEndpointUris("connect/token");
            options.AllowRefreshTokenFlow();
            DeviceSigningCertificate.Configure(options, configuration);
        });
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<OpenIddictServerOptions>>().Value;
    }

    private static void AssertPrivateKeyWorks(X509Certificate2 certificate)
    {
        Assert.True(certificate.HasPrivateKey);
        using var privateKey = certificate.GetRSAPrivateKey();
        using var publicKey = certificate.GetRSAPublicKey();
        Assert.NotNull(privateKey);
        Assert.NotNull(publicKey);

        var payload = "cairn-device-certificate-check"u8.ToArray();
        var signature = privateKey.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Assert.True(publicKey.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        var ciphertext = publicKey.Encrypt(payload, RSAEncryptionPadding.OaepSHA256);
        var plaintext = privateKey.Decrypt(ciphertext, RSAEncryptionPadding.OaepSHA256);
        Assert.Equal(payload, plaintext);
    }
}
