using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;

namespace Cairn.Server.Identity;

[ApiController, Route("v1/auth")]
public sealed class DevicesController(AuthorizationCatalog catalog) : ControllerBase
{
    [HttpGet("me")]
    public IActionResult Status() =>
        McpAuthConstants.HasDeviceAuthMethod(User)
            ? Ok(new { paired = true })
            : Forbid();

    [HttpGet("devices")]
    public async Task<IActionResult> ListDevices(CancellationToken ct) =>
        Ok(await catalog.ListAsync(mcp: false, ct));

    [HttpGet("web-sessions")]
    public async Task<IActionResult> ListWeb(CancellationToken ct) =>
        Ok((await catalog.WebSessionsAsync(ct)).Select(session => new
        {
            session.Id, session.LoginMethod, session.UserAgent, session.CreatedAt,
            session.ExpiresAt, session.RefreshExpiresAt, session.RevokedAt,
            session.AuthSource, session.ProviderSlug, session.ProviderDisplayName, session.ExternalIdentityId,
            current = User.HasClaim("cairn_session_id", session.Id.ToString())
        }));

    [HttpDelete("devices/{id:guid}")]
    public async Task<IActionResult> RevokeDevice(Guid id, CancellationToken ct) =>
        await catalog.RevokeAsync(id.ToString(), mcp: false, ct) ? NoContent() : NotFound();

    [HttpDelete("devices/current")]
    public async Task<IActionResult> RevokeCurrent(CancellationToken ct) =>
        McpAuthConstants.HasDeviceAuthMethod(User) && User.GetAuthorizationId() is { } id
            && await catalog.RevokeAsync(id, mcp: false, ct) ? NoContent() : Forbid();

    [HttpDelete("web-sessions/{id:guid}")]
    public async Task<IActionResult> RevokeWeb(Guid id, CancellationToken ct)
    {
        if (!await catalog.RevokeWebAsync(id, ct)) return NotFound();
        if (User.HasClaim("cairn_session_id", id.ToString())) await WebSessionIssuer.ClearCookiesAsync(HttpContext);
        return NoContent();
    }
}
