using NpgsqlTypes;

namespace Cairn.Server.Indexing;

public static class SearchDocumentTypes
{
    public const string Workspace = "workspace";
    public const string Project = "project";
    public const string Requirement = "requirement";
    public const string Task = "task";
    public const string Document = "document";
    public const string Asset = "asset";
    public const string Site = "site";

    public static readonly string[] All =
    [
        Workspace, Project, Requirement, Task, Document, Asset, Site
    ];

    public static bool IsTrackingType(string resourceType) =>
        resourceType is Project or Requirement or Task;
}

/// <summary>
/// Single-owner unified cross-domain entity-level search projection backing <see cref="UnifiedSearchService"/>.
/// Stores pre-tokenized weighted tsvectors, canonical paths, tags, and lexical/security metadata.
/// </summary>
public sealed class SearchDocument
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ResourceType { get; set; } = string.Empty;
    public Guid ResourceId { get; set; }
    public Guid ContainerId { get; set; }
    public string? CanonicalPath { get; set; }
    public string Title { get; set; } = string.Empty;
    public string SnippetSource { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public string? Status { get; set; }
    public string SecurityRiskLevel { get; set; } = ContentSecurityScanner.RiskNone;
    public Guid? LexicalRevisionId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public NpgsqlTsVector SearchVector { get; set; } = null!;
}
