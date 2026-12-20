using System.Security.Claims;
using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Cairn.Server.Identity;

[ApiController]
[Authorize]
[Route("v1/auth/mcp-tokens")]
public sealed class McpTokensController(
    CairnDbContext db,
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictServerFactory serverFactory,
    IOpenIddictServerDispatcher dispatcher,
    IOptionsMonitor<OpenIddictServerOptions> serverOptions,
    TimeProvider clock, AuthorizationCatalog catalog) : ControllerBase
{
    public sealed record CreateMcpTokenRequest(string Name, string ScopeMode, int? ExpiresInDays);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await catalog.ListAsync(mcp: true, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct) =>
        await catalog.RevokeAsync(id.ToString(), mcp: true, ct) ? NoContent() : NotFound();

    [HttpPost("{id:guid}/rotate")]
    public Task<IActionResult> Rotate(Guid id, CreateMcpTokenRequest body, CancellationToken ct) =>
        IssueAsync(body, id, ct);

    [HttpPost]
    [BrowserAntiforgery]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Create(
        [FromBody] CreateMcpTokenRequest? body,
        CancellationToken cancellationToken) => await IssueAsync(body, null, cancellationToken);

    private async Task<IActionResult> IssueAsync(CreateMcpTokenRequest? body, Guid? previous,
        CancellationToken cancellationToken)
    {
        if (McpAuthConstants.HasDeviceAuthMethod(User) || McpAuthConstants.HasMcpAuthMethod(User))
            return Forbid();
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();

        var name = body?.Name?.Trim();
        if (body is null || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            return BadRequest(new { error = "invalid_name" });
        if (body.ScopeMode is not ("read" or "read_write"))
            return BadRequest(new { error = "invalid_scope_mode" });
        var days = body.ExpiresInDays ?? 30;
        if (days is < 1 or > 365)
            return BadRequest(new { error = "invalid_expiration" });

        var user = await db.Owners.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
        if (user is null)
            return Unauthorized();

        var app = await applications.FindByClientIdAsync(McpAuthConstants.PersonalMcpTokenClientId, cancellationToken)
            ?? throw new InvalidOperationException("Personal MCP token application is not registered.");
        var appId = await applications.GetIdAsync(app, cancellationToken)
            ?? throw new InvalidOperationException("Personal MCP token application id is missing.");

        var now = clock.GetUtcNow();
        var expiresAt = now.AddDays(days);
        var scopes = body.ScopeMode == "read_write"
            ? new[] { McpAuthConstants.ReadScope, McpAuthConstants.WriteScope }
            : new[] { McpAuthConstants.ReadScope };

        await using var dbTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (previous is { } id && !await catalog.RevokeAsync(id.ToString(), mcp: true, cancellationToken, requireActive: true))
            return NotFound();
        var descriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = appId,
            CreationDate = now,
            Subject = userId.ToString(),
            Status = Statuses.Valid,
            Type = AuthorizationTypes.Permanent,
            Properties =
            {
                ["device_name"] = JsonSerializer.SerializeToElement(name),
                ["auth_source"] = JsonSerializer.SerializeToElement("personal_mcp_token"),
                ["auth_version"] = JsonSerializer.SerializeToElement(user.AuthVersion),
                ["client_name"] = JsonSerializer.SerializeToElement("MCP 个人访问令牌"),
                ["authorized_at"] = JsonSerializer.SerializeToElement(now),
                ["expires_at"] = JsonSerializer.SerializeToElement(expiresAt),
                ["scopes"] = JsonSerializer.SerializeToElement(scopes)
            }
        };
        descriptor.Scopes.UnionWith(scopes);
        var authorization = await authorizations.CreateAsync(descriptor, cancellationToken);
        var authorizationId = await authorizations.GetIdAsync(authorization, cancellationToken)
            ?? throw new InvalidOperationException("Authorization id could not be resolved.");

        var issuerUri = serverOptions.CurrentValue.Issuer
            ?? throw new InvalidOperationException("The token issuer has no canonical origin.");

        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
        identity.SetClaim(Claims.Subject, userId.ToString())
            .SetClaim("oi_iss", issuerUri.AbsoluteUri)
            .SetClaim("auth_method", McpAuthConstants.AuthMethodMcp)
            .SetClaim("auth_version", user.AuthVersion.ToString())
            .SetClaim(Claims.ClientId, McpAuthConstants.PersonalMcpTokenClientId)
            .SetClaim("mcp_client_name", name);
        identity.SetDestinations(_ => [Destinations.AccessToken]);

        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(scopes);
        principal.SetResources(McpAuthConstants.Audience);
        principal.SetAudiences(McpAuthConstants.Audience);
        principal.SetAuthorizationId(authorizationId);
        principal.SetCreationDate(now);
        principal.SetExpirationDate(expiresAt);

        var transaction = await serverFactory.CreateTransactionAsync();
        transaction.BaseUri = issuerUri;

        var tokenContext = new OpenIddictServerEvents.GenerateTokenContext(transaction)
        {
            ClientId = McpAuthConstants.PersonalMcpTokenClientId,
            CreateTokenEntry = true,
            IsReferenceToken = true,
            PersistTokenPayload = true,
            Principal = principal,
            TokenFormat = TokenFormats.Private.JsonWebToken,
            TokenType = TokenTypeIdentifiers.AccessToken
        };
        await dispatcher.DispatchAsync(tokenContext);
        if (tokenContext.IsRejected || string.IsNullOrEmpty(tokenContext.Token))
        {
            return Problem(statusCode: StatusCodes.Status500InternalServerError,
                title: "Could not issue personal MCP access token.");
        }

        await dbTransaction.CommitAsync(cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return StatusCode(StatusCodes.Status201Created, new
        {
            authorizationId,
            name,
            scopeMode = body.ScopeMode,
            scopes,
            expiresAt,
            token = tokenContext.Token
        });
    }
}
