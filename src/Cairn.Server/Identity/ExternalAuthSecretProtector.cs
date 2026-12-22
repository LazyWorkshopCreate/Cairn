using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Cairn.Server.Identity;

public enum SecretStatus
{
    Ok,
    Missing,
    NeedsReentry
}

public sealed record SecretDecryptResult(SecretStatus Status, string? Value);

public sealed class ExternalAuthSecretProtector(
    IDataProtectionProvider keys,
    ILogger<ExternalAuthSecretProtector> logger)
{
    private const string PurposeRoot = "Cairn.Server.ExternalAuthSecret.v1";

    public string Protect(Guid providerId, string plaintext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintext);
        return CreateProtector(providerId).Protect(plaintext);
    }

    public SecretDecryptResult TryUnprotect(Guid providerId, string? ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext))
            return new(SecretStatus.Missing, null);
        try
        {
            var value = CreateProtector(providerId).Unprotect(ciphertext);
            return string.IsNullOrEmpty(value)
                ? new(SecretStatus.NeedsReentry, null)
                : new(SecretStatus.Ok, value);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            logger.LogWarning(
                "External auth provider {ProviderId} secret could not be decrypted ({ErrorType}); marking as needs reentry.",
                providerId, error.GetType().Name);
            return new(SecretStatus.NeedsReentry, null);
        }
    }

    private IDataProtector CreateProtector(Guid providerId) =>
        keys.CreateProtector(PurposeRoot, providerId.ToString("N"));
}
