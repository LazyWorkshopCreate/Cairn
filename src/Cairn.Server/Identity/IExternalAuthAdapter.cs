namespace Cairn.Server.Identity;

internal sealed record ExternalOwnerIdentity(
    string Issuer,
    string Subject,
    string? Email,
    bool EmailVerified,
    string? HostedDomain,
    string? ExternalLogin,
    string? DisplayName);

internal sealed record ExternalCallbackInput(string Code, string? ResponseIssuer);

internal sealed record ExternalAuthCheck(string Name, bool Ok, string Detail);

internal sealed record ExternalProviderTestResult(
    bool Ok,
    string Kind,
    IReadOnlyList<ExternalAuthCheck> Checks,
    IReadOnlyList<string> Warnings,
    long DurationMs);

internal sealed class OidcProviderUnavailable : Exception;

internal interface IExternalAuthAdapter
{
    Task<string> BuildAuthorizeUrlAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        string state,
        string nonce,
        string codeVerifier,
        CancellationToken ct);

    Task<ExternalOwnerIdentity?> ExchangeAndVerifyAsync(
        ResolvedExternalProvider provider,
        string redirectUri,
        ExternalCallbackInput callback,
        string nonce,
        string codeVerifier,
        CancellationToken ct);

    Task<ExternalProviderTestResult> TestConfigurationAsync(
        ResolvedExternalProvider provider,
        CancellationToken ct);
}

internal static class ExternalAuthIdentityMatcher
{
    /// <summary>
    /// Verifies an existing bound repeat login strictly by (Issuer, Subject).
    /// Does NOT reject email changes or email_verified=false.
    /// </summary>
    internal static bool MatchesBoundIdentity(OwnerExternalIdentity binding, ExternalOwnerIdentity identity) =>
        string.Equals(binding.Issuer, identity.Issuer, StringComparison.Ordinal)
        && string.Equals(binding.Subject, identity.Subject, StringComparison.Ordinal);

    /// <summary>
    /// Verifies a first-time login against provider preauthorization rules.
    /// If both AllowedOwnerSubject and AllowedOwnerEmail are configured, both must match (AND).
    /// For Google email-only first bind, restricts to @gmail.com / @googlemail.com or matching AllowedGoogleHostedDomain.
    /// </summary>
    internal static bool MatchesPreauthorization(ResolvedExternalProvider provider, ExternalOwnerIdentity identity)
    {
        var hasSubject = !string.IsNullOrWhiteSpace(provider.AllowedOwnerSubject);
        var hasEmail = !string.IsNullOrWhiteSpace(provider.AllowedOwnerEmail);
        if (!hasSubject && !hasEmail)
            return false;

        if (hasSubject && !string.Equals(provider.AllowedOwnerSubject!.Trim(), identity.Subject, StringComparison.Ordinal))
            return false;

        if (hasEmail)
        {
            if (!identity.EmailVerified
                || string.IsNullOrWhiteSpace(identity.Email)
                || !string.Equals(provider.AllowedOwnerEmail!.Trim(), identity.Email.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var isGoogleIssuer = provider.Kind == ExternalAuthConstants.KindGoogle
                || string.Equals(ExternalAuthConstants.NormalizeIssuer(identity.Issuer), ExternalAuthConstants.GoogleAuthority, StringComparison.Ordinal);
            if (isGoogleIssuer && !hasSubject)
            {
                var isConsumer = ExternalAuthConstants.IsGoogleConsumerEmail(identity.Email);
                var hostedDomainAllowed = !string.IsNullOrWhiteSpace(provider.AllowedGoogleHostedDomain)
                    && !string.IsNullOrWhiteSpace(identity.HostedDomain)
                    && string.Equals(
                        provider.AllowedGoogleHostedDomain.Trim(),
                        identity.HostedDomain.Trim(),
                        StringComparison.OrdinalIgnoreCase);
                if (!isConsumer && !hostedDomainAllowed)
                    return false;
            }
        }

        return true;
    }

    internal static string BuildIdentitySummary(ResolvedExternalProvider provider, ExternalOwnerIdentity identity)
    {
        var prefix = provider.Kind switch
        {
            ExternalAuthConstants.KindGoogle => "Google",
            ExternalAuthConstants.KindGitHub => "GitHub",
            _ => provider.DisplayName
        };
        var detail = provider.Kind == ExternalAuthConstants.KindGitHub
            ? (string.IsNullOrWhiteSpace(identity.ExternalLogin)
                ? $"#{identity.Subject}"
                : $"@{identity.ExternalLogin} (#{identity.Subject})")
            : (identity.Email ?? identity.DisplayName ?? identity.Subject);
        var summary = $"{prefix} · {detail}";
        return summary.Length <= 200 ? summary : summary[..200];
    }
}
