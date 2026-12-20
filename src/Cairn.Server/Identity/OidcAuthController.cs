using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

[ApiController, Route(OidcRequest.Path), PublicSurface, EnableRateLimiting("auth")]
public sealed class OidcAuthController(PersonalAuthOptions auth, IPersonalAuthStrategy strategy, CairnDbContext db,
    WebSessionIssuer sessions, CanonicalUrlBuilder urls, CanonicalOriginResolver origins) : ControllerBase
{
    private OidcTransactionCookie TransactionCookie => HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>();

    [HttpGet("login")]
    public async Task<IActionResult> Login(CancellationToken ct)
    {
        SetResponseHeaders();
        if (auth.Oidc is null) return NotFound();
        var requestOrigin = origins.ForRequest(Request);
        var canonicalOrigin = urls.Origin;
        if (requestOrigin is null || canonicalOrigin.Length == 0) return Denied();
        var redirectUri = canonicalOrigin + OidcRequest.CallbackPath;
        var returnTo = HttpContext.Features.Get<OidcRequest>()?.ReturnTo;
        if (!string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal))
        {
            var loginUrl = canonicalOrigin + OidcRequest.LoginPath;
            var path = OidcTransactionCookie.LocalReturnPath(redirectUri, returnTo);
            return RedirectWithoutLogging(path == "/" ? loginUrl : QueryHelpers.AddQueryString(loginUrl, "returnTo", path));
        }
        var transaction = TransactionCookie.Create(redirectUri, returnTo);
        try
        {
            var location = await strategy.AuthorizeAsync(redirectUri, transaction.State, transaction.Nonce,
                transaction.CodeVerifier, ct);
            TransactionCookie.Write(HttpContext, transaction);
            return RedirectWithoutLogging(location);
        }
        catch (OidcProviderUnavailable) { return LoginError("provider_unavailable"); }
    }

    [HttpGet("callback")]
    public async Task<IActionResult> Callback(CancellationToken ct)
    {
        if (auth.Oidc is not { } options) return NotFound();
        if (RedirectUri() is not { } redirectUri) return Denied();
        var request = HttpContext.Features.Get<OidcRequest>();
        if (request?.ProviderError == true) return LoginError("provider_error");
        if (request is not { Code: { } code, State: { } state }) return LoginError("invalid_callback");
        if (TransactionCookie.Read(Request, state, redirectUri) is not { } transaction) return Denied();

        OidcOwnerIdentity? identity;
        try
        {
            identity = await strategy.VerifyAsync(redirectUri, code, transaction.Nonce, transaction.CodeVerifier,
                request.Issuer, ct);
        }
        catch (OidcProviderUnavailable) { return LoginError("provider_unavailable"); }
        if (identity is null) return Denied();

        await using var binding = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").ToListAsync(ct);
        var owner = rows.Single();
        if (owner.OidcIssuer is not null || owner.OidcSubject is not null)
        {
            if (!string.Equals(owner.OidcIssuer, identity.Issuer, StringComparison.Ordinal)
                || !string.Equals(owner.OidcSubject, identity.Subject, StringComparison.Ordinal))
                return Denied();
        }
        else
        {
            if (options.OwnerSubject is { } subject && !string.Equals(subject, identity.Subject, StringComparison.Ordinal)
                || options.OwnerEmail is { } email && (!identity.EmailVerified
                    || !string.Equals(email, identity.Email?.Trim(), StringComparison.OrdinalIgnoreCase)))
                return Denied();
            owner.OidcIssuer = identity.Issuer;
            owner.OidcSubject = identity.Subject;
        }

        var (session, secret) = await sessions.CreateAsync(owner, "oidc", Request.Headers.UserAgent, ct);
        await binding.CommitAsync(ct);
        await sessions.WriteCookiesAsync(HttpContext, session, secret);
        return RedirectWithoutLogging(transaction.ReturnTo);
    }

    internal static void PrepareCallback(HttpContext context)
    {
        SetResponseHeaders(context.Response);
        context.RequestServices.GetRequiredService<OidcTransactionCookie>().Delete(context);
    }

    private string? RedirectUri()
    {
        var origin = urls.Origin;
        return origin.Length != 0 && string.Equals(origins.ForRequest(Request), origin, StringComparison.Ordinal)
            ? origin + OidcRequest.CallbackPath : null;
    }

    private void SetResponseHeaders() => SetResponseHeaders(Response);

    private static void SetResponseHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private IActionResult LoginError(string error) => RedirectWithoutLogging("/?oidc_error=" + error);

    private IActionResult RedirectWithoutLogging(string location)
    {
        Response.Headers.Location = location;
        return StatusCode(StatusCodes.Status302Found);
    }

    private IActionResult Denied()
    {
        const string message = "OIDC 登录被拒绝。此身份无法登录 Cairn。";
        if (Request.GetTypedHeaders().Accept.Any(value => value.MediaType.Value == "text/html" && value.Quality != 0))
        {
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
            return new ContentResult
            {
                StatusCode = StatusCodes.Status403Forbidden,
                ContentType = "text/html; charset=utf-8",
                Content = $"""
                    <!doctype html>
                    <html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                    <title>OIDC 登录被拒绝 · Cairn</title>
                    <main><h1>{message}</h1><p><a href="/?oidc_error=access_denied">返回 Cairn</a></p></main>
                    </html>
                    """
            };
        }
        return StatusCode(StatusCodes.Status403Forbidden, new { error = "access_denied", message });
    }
}
