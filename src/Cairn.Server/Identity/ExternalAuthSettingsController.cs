using System.Security.Claims;
using Cairn.Server.Audit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Identity;

[ApiController, Route("v1/auth/external-settings")]
public sealed class ExternalAuthSettingsController : ControllerBase
{
    private ExternalAuthSettingsService service =>
        HttpContext.RequestServices.GetRequiredService<ExternalAuthSettingsService>();
    private OidcTransactionCookie txCookie =>
        HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>();
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        return Ok(await service.GetAsync(ct));
    }

    [HttpPut("policy"), EnableRateLimiting("admin-write")]
    public async Task<IActionResult> UpdatePolicy(ExternalAuthPolicyUpdateRequest request, CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        var result = await service.UpdatePolicyAsync(request, ct);
        RecordAudit("external_auth_policy", null, result.Ok ? "policy_updated" : result.Error);
        return ToActionResult(result);
    }

    [HttpPost("providers"), EnableRateLimiting("admin-write")]
    public async Task<IActionResult> CreateProvider(CreateExternalAuthProviderRequest request, CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        var result = await service.CreateProviderAsync(request, ct);
        RecordAudit("external_auth_provider", result.Value?.Id, result.Ok ? "provider_created" : result.Error);
        return ToActionResult(result);
    }

    [HttpPut("providers/{id:guid}"), EnableRateLimiting("admin-write")]
    public async Task<IActionResult> UpdateProvider(Guid id, UpdateExternalAuthProviderRequest request, CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        var result = await service.UpdateProviderAsync(id, request, ct);
        RecordAudit("external_auth_provider", id, result.Ok ? "provider_updated" : result.Error);
        return ToActionResult(result);
    }

    [HttpDelete("providers/{id:guid}"), EnableRateLimiting("admin-write")]
    public async Task<IActionResult> DeleteProvider(Guid id, CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        var options = HttpContext.Features.Get<ExternalAuthDeleteOptions>() ?? new ExternalAuthDeleteOptions();
        var result = await service.DeleteProviderAsync(id, options, ct);
        RecordAudit("external_auth_provider", id, result.Ok ? "provider_deleted" : result.Error);
        return result.Ok ? NoContent() : ToError(result);
    }

    [HttpPost("providers/{id:guid}/test"), EnableRateLimiting("auth")]
    public async Task<IActionResult> TestProvider(Guid id, CancellationToken ct)
    {
        if (!TryGetSessionId(out _)) return Forbid();
        SetNoStore();
        var result = await service.TestProviderAsync(id, ct);
        RecordAudit("external_auth_provider", id, result.Ok ? "provider_tested" : result.Error);
        return ToActionResult(result);
    }

    [HttpPost("providers/{id:guid}/bind/start"), EnableRateLimiting("auth")]
    public async Task<IActionResult> StartBind(Guid id, CancellationToken ct)
    {
        if (!TryGetSessionId(out var sessionId)) return Forbid();
        SetNoStore();
        var result = await service.StartBindAsync(id, sessionId, HttpContext, ct);
        RecordAudit("external_auth_binding", id, result.Ok ? "bind_started" : result.Error);
        return ToActionResult(result);
    }

    [HttpPost("bind/complete"), EnableRateLimiting("auth")]
    public async Task<IActionResult> CompleteBind(CancellationToken ct)
    {
        SetNoStore();
        // Always delete cairn_bind_tx unconditionally regardless of outcome.
        var rawToken = Request.Cookies[OidcTransactionCookie.BindCookieName];
        txCookie.DeleteBindCookie(HttpContext);

        if (!TryGetSessionId(out var sessionId)) return Forbid();
        var result = await service.CompleteBindAsync(sessionId, rawToken, ct);
        RecordAudit("external_auth_binding", result.Value?.Binding.Id, result.Ok ? "bind_completed" : result.Error);
        return ToActionResult(result);
    }

    [HttpDelete("bindings/{id:guid}"), EnableRateLimiting("admin-write")]
    public async Task<IActionResult> DeleteBinding(Guid id, CancellationToken ct)
    {
        if (!TryGetSessionId(out var sessionId)) return Forbid();
        SetNoStore();
        var options = HttpContext.Features.Get<ExternalAuthDeleteOptions>() ?? new ExternalAuthDeleteOptions();
        var (result, currentRevoked) = await service.DeleteBindingAsync(id, sessionId, options, ct);
        RecordAudit("external_auth_binding", id, result.Ok ? "binding_deleted" : result.Error);
        if (result.Ok && currentRevoked)
            await WebSessionIssuer.ClearCookiesAsync(HttpContext);
        return result.Ok ? NoContent() : ToError(result);
    }

    private bool TryGetSessionId(out Guid sessionId) =>
        Guid.TryParse(User.FindFirstValue("cairn_session_id"), out sessionId);

    private void SetNoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private void RecordAudit(string resourceType, Guid? resourceId, string? reasonCode)
    {
        if (HttpContext.Features.Get<AuditRequestData>() is not { } audit)
            return;
        if (Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
            audit.ActorUserId = actor;
        audit.ResourceType = resourceType;
        audit.ResourceId = resourceId;
        audit.PolicyReasonCode = reasonCode is { Length: > 64 } ? reasonCode[..64] : reasonCode;
    }

    private IActionResult ToActionResult<T>(ExternalAuthOpResult<T> result) =>
        result.Ok
            ? StatusCode(result.StatusCode, result.Value)
            : ToError(result);

    private IActionResult ToError<T>(ExternalAuthOpResult<T> result)
    {
        if (result.Error == "version_conflict" && result.CurrentVersion is { } currentVersion)
            return StatusCode(result.StatusCode, new { error = result.Error, message = result.Message, currentVersion });
        if (result.Error == "canonical_origin_required")
            return StatusCode(result.StatusCode, new { error = result.Error, message = result.Message, canonicalOrigin = result.CanonicalOrigin ?? string.Empty });
        return StatusCode(result.StatusCode, new { error = result.Error, message = result.Message });
    }
}
