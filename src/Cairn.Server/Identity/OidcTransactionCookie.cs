using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Cairn.Server.Identity;

internal sealed class OidcTransaction
{
    public const string PurposeLogin = "login";
    public const string PurposeBind = "bind";
    public const string PurposeDeviceLogin = "device_login";

    public required string State { get; init; }
    public required string Nonce { get; init; }
    public required string CodeVerifier { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string ReturnTo { get; init; }
    public required string RedirectUri { get; init; }
    public string ProviderSlug { get; init; } = ExternalAuthConstants.LegacyEnvSlug;
    public string Purpose { get; init; } = PurposeLogin;
    public string? TxId { get; init; }
    public Guid? BindSessionId { get; init; }
    public long? BindAuthVersion { get; init; }
    public int? ProviderVersion { get; init; }
    public string? DeviceRequestIdHash { get; init; }
}

internal sealed class OidcTransactionCookie(
    IDataProtectionProvider keys,
    BrowserCookiePolicy cookies,
    TimeProvider clock,
    PersonalAuthOptions auth)
{
    internal const string Name = "cairn_oidc_tx";
    internal const string CookiePrefix = "cairn_oidc_tx_";
    internal const string LoggedOutCookieName = "cairn_auth_logged_out";
    internal const string AuthCookiePath = "/v1/auth";
    internal const string BindCookieName = "cairn_bind_tx";
    internal const string BindCookiePath = "/v1/auth/external-settings";
    internal const string DeviceAuthCookieName = "cairn_device_auth_tx";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BindTicketLifetime = TimeSpan.FromSeconds(120);

    private readonly IDataProtector legacyV1Protector = keys.CreateProtector(
        "Cairn.Server.OidcTx",
        auth.Oidc?.Authority ?? nameof(PersonalAuthMode.PersonalLocal),
        auth.Oidc?.ClientId ?? "-");
    private readonly IDataProtector loggedOutProtector = keys.CreateProtector("Cairn.Server.AuthLoggedOut.v1");

    internal OidcTransaction Create(
        ResolvedExternalProvider provider,
        string redirectUri,
        string? returnTo,
        string purpose = OidcTransaction.PurposeLogin,
        bool legacyCookie = false,
        Guid? bindSessionId = null,
        long? bindAuthVersion = null,
        string? deviceRequestIdHash = null)
    {
        var secret = PairingCodes.NewSecret();
        var txId = legacyCookie ? null : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return new OidcTransaction
        {
            State = txId is null ? secret : $"{txId}.{secret}",
            Nonce = PairingCodes.NewSecret(),
            CodeVerifier = PairingCodes.NewSecret(),
            CreatedAt = clock.GetUtcNow(),
            ReturnTo = LocalReturnPath(redirectUri, returnTo),
            RedirectUri = redirectUri,
            ProviderSlug = provider.Slug,
            Purpose = purpose,
            TxId = txId,
            BindSessionId = bindSessionId,
            BindAuthVersion = bindAuthVersion,
            ProviderVersion = provider.Version,
            DeviceRequestIdHash = deviceRequestIdHash
        };
    }

    internal void Write(HttpContext context, ResolvedExternalProvider provider, OidcTransaction transaction)
    {
        var toStore = transaction;
        if (ReadLoggedOutWatermark(context.Request) is { } loggedOutAt && loggedOutAt >= transaction.CreatedAt)
        {
            toStore = new OidcTransaction
            {
                State = transaction.State,
                Nonce = transaction.Nonce,
                CodeVerifier = transaction.CodeVerifier,
                CreatedAt = loggedOutAt.AddTicks(1),
                ReturnTo = transaction.ReturnTo,
                RedirectUri = transaction.RedirectUri,
                ProviderSlug = transaction.ProviderSlug,
                Purpose = transaction.Purpose,
                TxId = transaction.TxId,
                BindSessionId = transaction.BindSessionId,
                BindAuthVersion = transaction.BindAuthVersion,
                ProviderVersion = transaction.ProviderVersion,
                DeviceRequestIdHash = transaction.DeviceRequestIdHash
            };
        }

        var cookieName = toStore.TxId is null ? Name : CookiePrefix + toStore.TxId;
        var protector = CreateV2Protector(provider.Slug, provider.Authority, provider.ClientId);
        // Scope per-tx cookies to /v1/auth so POST /v1/auth/logout receives and deletes them directly.
        // Keep legacy cairn_oidc_tx at /v1/auth/oidc for backward compatibility.
        var options = toStore.TxId is null ? Options(context.Request) : PerTxOptions(context.Request);
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(cookieName, protector.Protect(JsonSerializer.Serialize(toStore)), options);
    }

    internal void WriteBindCookie(HttpContext context, string rawToken)
    {
        var options = cookies.Options(context.Request, SameSiteMode.Lax, BindCookiePath);
        options.MaxAge = BindTicketLifetime;
        context.Response.Cookies.Append(BindCookieName, rawToken, options);
    }

    internal void DeleteBindCookie(HttpContext context) =>
        context.Response.Cookies.Delete(BindCookieName, cookies.Options(context.Request, SameSiteMode.Lax, BindCookiePath));

    internal void DeleteDeviceAuthCookie(HttpContext context) =>
        context.Response.Cookies.Delete(DeviceAuthCookieName, Options(context.Request));

    internal void WriteDeviceAuthCookie(HttpContext context, Guid requestId, string browserToken, TimeSpan maxAge)
    {
        var protector = keys.CreateProtector("Cairn.Server.DeviceAuthTx.v1");
        var payload = JsonSerializer.Serialize(new DeviceAuthCookiePayload(requestId, browserToken, clock.GetUtcNow()));
        var options = Options(context.Request);
        options.MaxAge = maxAge > TimeSpan.Zero ? maxAge : TimeSpan.FromSeconds(1);
        context.Response.Cookies.Append(DeviceAuthCookieName, protector.Protect(payload), options);
    }

    internal DeviceAuthCookiePayload? ReadDeviceAuthCookie(HttpRequest request)
    {
        if (request.Cookies[DeviceAuthCookieName] is not { Length: > 0 and <= 4096 } protectedValue)
            return null;
        try
        {
            var protector = keys.CreateProtector("Cairn.Server.DeviceAuthTx.v1");
            var payload = JsonSerializer.Deserialize<DeviceAuthCookiePayload>(protector.Unprotect(protectedValue));
            var now = clock.GetUtcNow();
            return payload is not null && payload.CreatedAt <= now && now - payload.CreatedAt < Lifetime
                ? payload
                : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    internal static string DeviceBindingHash(Guid requestId, string browserToken) =>
        PairingCodes.Hash($"{requestId:N}:{browserToken}");

    internal sealed record DeviceAuthCookiePayload(Guid RequestId, string BrowserToken, DateTimeOffset CreatedAt);

    internal void Delete(HttpContext context, string? state = null)
    {
        context.Response.Cookies.Delete(Name, Options(context.Request));
        if (TryExtractTxId(state, out var txId))
            context.Response.Cookies.Delete(CookiePrefix + txId, PerTxOptions(context.Request));
    }

    internal void DeleteAll(HttpContext context)
    {
        context.Response.Cookies.Delete(Name, Options(context.Request));
        var perTxOptions = PerTxOptions(context.Request);
        foreach (var cookieName in context.Request.Cookies.Keys)
        {
            if (cookieName.StartsWith(CookiePrefix, StringComparison.Ordinal))
                context.Response.Cookies.Delete(cookieName, perTxOptions);
        }
        var watermarkOptions = PerTxOptions(context.Request);
        watermarkOptions.MaxAge = Lifetime;
        var watermark = loggedOutProtector.Protect(clock.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture));
        context.Response.Cookies.Append(LoggedOutCookieName, watermark, watermarkOptions);
        DeleteBindCookie(context);
        DeleteDeviceAuthCookie(context);
    }

    internal OidcTransaction? Read(
        HttpRequest request,
        ResolvedExternalProvider provider,
        string state,
        string redirectUri,
        bool allowLegacyV1Fallback)
    {
        var isPerTx = TryExtractTxId(state, out var txId);
        if (!allowLegacyV1Fallback && !isPerTx)
            return null;

        var cookieName = isPerTx ? CookiePrefix + txId : Name;
        if (request.Cookies[cookieName] is not { Length: > 0 and <= 4096 } protectedValue)
            return null;

        var transaction = TryUnprotectV2(protectedValue, provider);
        if (transaction is null && allowLegacyV1Fallback && !isPerTx)
        {
            // Legacy v1 protector fallback is strictly limited to the legacy /v1/auth/oidc/callback login flow.
            transaction = TryUnprotectLegacyV1(protectedValue);
            if (transaction is not null && !string.Equals(transaction.Purpose, OidcTransaction.PurposeLogin, StringComparison.Ordinal))
                return null;
        }
        if (transaction is null)
            return null;

        var now = clock.GetUtcNow();
        if (transaction.CreatedAt > now.AddSeconds(1) || now - transaction.CreatedAt >= Lifetime)
            return null;
        if (ReadLoggedOutWatermark(request) is { } loggedOutAt && transaction.CreatedAt <= loggedOutAt)
            return null;
        if (!string.Equals(transaction.RedirectUri, redirectUri, StringComparison.Ordinal))
            return null;
        if (!string.Equals(transaction.ProviderSlug, provider.Slug, StringComparison.Ordinal))
            return null;
        if (!MatchesSecret(transaction.State, state))
            return null;
        if (isPerTx && !string.Equals(transaction.TxId, txId, StringComparison.Ordinal))
            return null;

        return transaction;
    }

    private OidcTransaction? TryUnprotectV2(string protectedValue, ResolvedExternalProvider provider)
    {
        try
        {
            var protector = CreateV2Protector(provider.Slug, provider.Authority, provider.ClientId);
            return JsonSerializer.Deserialize<OidcTransaction>(protector.Unprotect(protectedValue));
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private OidcTransaction? TryUnprotectLegacyV1(string protectedValue)
    {
        try
        {
            return JsonSerializer.Deserialize<OidcTransaction>(legacyV1Protector.Unprotect(protectedValue));
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private IDataProtector CreateV2Protector(string providerSlug, string authority, string clientId) =>
        keys.CreateProtector("Cairn.Server.OidcTx.v2", providerSlug, authority, clientId);

    internal static bool TryExtractTxId(string? state, out string txId)
    {
        txId = string.Empty;
        if (string.IsNullOrEmpty(state)) return false;
        var dot = state.IndexOf('.');
        if (dot != 32 || state.Length <= 33) return false;
        var candidate = state[..32];
        foreach (var ch in candidate)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                return false;
        }
        txId = candidate;
        return true;
    }

    internal static bool MatchesSecret(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private DateTimeOffset? ReadLoggedOutWatermark(HttpRequest request)
    {
        if (request.Cookies[LoggedOutCookieName] is not { Length: > 0 and <= 1024 } protectedValue)
            return null;
        try
        {
            var raw = loggedOutProtector.Unprotect(protectedValue);
            if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                return null;
            if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
                return null;
            var loggedOutAt = new DateTimeOffset(ticks, TimeSpan.Zero);
            var now = clock.GetUtcNow();
            if (loggedOutAt > now.AddSeconds(1) || now - loggedOutAt >= Lifetime)
                return null;
            return loggedOutAt;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private CookieOptions Options(HttpRequest request) => cookies.Options(request, SameSiteMode.Lax, OidcRequest.Path);

    private CookieOptions PerTxOptions(HttpRequest request) => cookies.Options(request, SameSiteMode.Lax, AuthCookiePath);

    internal static string LocalReturnPath(string redirectUri, string? value)
    {
        if (value is not { Length: <= 1024 } || !value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)
            || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\'))
            return "/";
        // Keep the post-login redirect on the workbench, away from auth and visitor surfaces.
        var path = value.Split('?', '#')[0];
        var decoded = Uri.UnescapeDataString(path);
        if (decoded.StartsWith("//", StringComparison.Ordinal) || decoded.Contains('\\')
            || decoded.Any(char.IsControl) || decoded.Split('/').Any(segment => segment is "." or ".."))
            return "/";
        string[] reserved = ["/v1", "/connect", "/mcp", "/pair-web", "/login", "/share", "/p", "/s", "/_site-host"];
        if (reserved.Any(prefix => new PathString(decoded).StartsWithSegments(prefix))) return "/";
        return Uri.TryCreate(new Uri(redirectUri), value, out var target) ? target.PathAndQuery + target.Fragment : "/";
    }
}
