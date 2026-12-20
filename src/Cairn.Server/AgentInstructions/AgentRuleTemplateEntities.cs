using System.Text.Json.Serialization;

namespace Cairn.Server.AgentInstructions;

public sealed class AgentRuleTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TemplateKey { get; set; }
    public bool IsBuiltIn { get; set; }
    public int? BaselineVersion { get; set; }
    public bool IsCustomized { get; set; }
    public string ResourceKind { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public int SortOrder { get; set; } = 100;
    public bool IsEnabled { get; set; } = true;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public Guid? UpdatedByUserId { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed record AgentRuleTemplateInput(string? ResourceKind, string? Category, string? Name,
    string? Description, string? Content, int? SortOrder, bool? IsEnabled);

public sealed record AgentRuleTemplateView(Guid Id, string? TemplateKey, bool IsBuiltIn, int? BaselineVersion,
    bool HasBaselineUpdate, bool IsCustomized, string ResourceKind, string Category, string Name, string Description,
    int SortOrder, bool IsEnabled, long Version, string Etag, DateTimeOffset UpdatedAt, string? UpdatedByDisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Content);

public sealed record DeletedBuiltInTemplate(Guid Id, string TemplateKey, string ResourceKind, string Category, string Name,
    string Description, int BaselineVersion, long Version, string Etag, DateTimeOffset DeletedAt);

public sealed record AgentRuleTemplatePage(IReadOnlyList<AgentRuleTemplateView> Items, int Total, int Page, int PageSize,
    bool CanManage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DeletedBuiltInTemplate>? DeletedBuiltIns);
