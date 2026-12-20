namespace Cairn.Server.Data;

/// <summary>
/// 短生命周期 OAuth 2.1 授权请求票据：用于在未登录或等待同意时把较长的 OAuth 参数保存在服务端，
/// 避免超过登录回跳路径长度限制并防止参数被篡改或跨会话重放。
/// </summary>
public sealed class OAuthAuthorizationRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RequestHandle { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string ClientKind { get; set; } = string.Empty;
    public string RedirectUri { get; set; } = string.Empty;
    public string? Resource { get; set; }
    public string ScopesJson { get; set; } = "[]";
    public string RawParametersJson { get; set; } = "{}";
    public Guid? ApprovedByUserId { get; set; }
    public long? ApprovalAuthVersion { get; set; }
    public string? Decision { get; set; }
    public string? GrantedScopesJson { get; set; }
    public string? ClientLabel { get; set; }
    public string? ConsentTokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}
