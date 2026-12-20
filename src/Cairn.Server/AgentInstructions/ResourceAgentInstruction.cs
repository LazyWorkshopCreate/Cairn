using System.Text.Json.Serialization;

namespace Cairn.Server.AgentInstructions;

public static class AgentResourceKind
{
    public const string Workspace = "workspace";
    public const string Project = "project";
    public const string Site = "site";

    public static bool IsValid(string? kind) => kind is Workspace or Project or Site;
    public static bool IsTemplateKind(string? kind) => IsValid(kind);
}

public sealed class ResourceAgentInstruction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ResourceKind { get; set; } = string.Empty;
    public Guid? WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? SiteId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedByUserId { get; set; }
}

public sealed record AgentInstructionDocument(string ResourceKind, Guid ResourceId, string ResourceName,
    string RuleScopeLabel, string Format, string Content, bool HasContent, long Version, string Etag,
    DateTimeOffset? UpdatedAt, Guid? UpdatedByUserId, string? UpdatedByDisplayName, bool CanEdit,
    AgentInstructionAncestor[] Inherited, TruncatedAgentInstructionAncestor[] TruncatedAncestors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Changed = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IfMatch { get; init; }

    /// <summary>
    /// Deterministic digest over the target rule (or its authoritative absence) and the complete
    /// visible ancestor chain, including each resource's metadata version. A later write or source
    /// validation must reproduce this exact digest; any chain drift invalidates it.
    /// </summary>
    public string ChainHash { get; init; } = "";

    /// <summary>False only when the resolver could prove that no rule row exists for this resource.</summary>
    public bool TargetRulePresent { get; init; } = true;

    /// <summary>False when truncation or a read failure means the inheritance chain is not complete.</summary>
    public bool ChainComplete { get; init; } = true;

    /// <summary>The locked resource row's metadata version at read time.</summary>
    public long ResourceVersion { get; init; }

    /// <summary>
    /// Digest over the resource metadata version and the complete visible ancestor chain only,
    /// independent of the target resource's own rule row. A self rule edit must keep this digest
    /// identical; a later source validation proves an ancestor/resource change never masquerades
    /// as the intended self edit.
    /// </summary>
    public string AncestryDigest { get; init; } = "";

    /// <summary>Server-observed pre-write rule version (null when the row was authoritatively absent).</summary>
    [JsonIgnore]
    public long? PreviousVersion { get; init; }

    /// <summary>Authoritative pre-write absence flag captured under the exclusive chain locks.</summary>
    [JsonIgnore]
    public bool? PreviousTargetRulePresent { get; init; }

    /// <summary>Exact pre-write chain digest captured before the rule row was mutated.</summary>
    [JsonIgnore]
    public string? PreviousChainHash { get; init; }

    /// <summary>Exact pre-write ancestry digest captured before the rule row was mutated.</summary>
    [JsonIgnore]
    public string? PreviousAncestryDigest { get; init; }
}

public sealed record AgentInstructionAncestor(Guid ProjectId, string ProjectName, int Depth, string Content,
    long Version, DateTimeOffset UpdatedAt, string? UpdatedByDisplayName);

public sealed record TruncatedAgentInstructionAncestor(Guid ProjectId, string ProjectName, int Depth, long Version,
    int RuneLength);

internal sealed record AgentInstructionSummary(bool HasContent, DateTimeOffset? UpdatedAt);
