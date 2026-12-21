using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

/// <summary>
/// Maintains the single-owner <c>search_documents</c> projection across workspaces, projects,
/// requirements, tasks, file nodes (documents/assets), and static sites.
/// Supports synchronous in-transaction upserts, subtree path refreshes, Fast/Slow lane updates
/// using <see cref="IndexMetadata"/>, and concurrency-safe bounded backfill yielding to <see cref="WriteFreeze"/>.
/// </summary>
public sealed class SearchDocumentWriter(
    CairnDbContext db,
    ISearchTokenizer tokenizer,
    WriteFreeze? freeze = null)
{
    public const int MaxTitleLength = 300;
    public const int MaxCanonicalPathLength = 1024;
    public const int MaxSnippetSourceLength = 2000;
    public const int MaxStatusLength = 32;
    public const int MaxTaskNotesCount = 20;
    public const int MaxTaskContentChars = 16_000;
    public const int DefaultBackfillBatchSize = 150;
    private const int DescriptionExcerptLength = 600;
    private const int MaxTitleTokens = 128;
    private const int MaxPathAndTagTokens = 256;
    private const int MaxSummaryTokens = 512;
    private const int MaxBodyTokens = 4096;

    /// <summary>
    /// Runs <paramref name="action"/> inside the active EF Core transaction if one exists,
    /// otherwise begins and commits a dedicated transaction so source mutations and
    /// <c>search_documents</c> updates commit atomically.
    /// </summary>
    internal static async Task<T> ExecuteAtomicAsync<T>(
        CairnDbContext db,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            return await action(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var result = await action(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    internal static async Task ExecuteAtomicAsync(
        CairnDbContext db,
        Func<CancellationToken, Task> action,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            await action(ct);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await action(ct);
        await tx.CommitAsync(ct);
    }

    // --- Workspaces ---

    public Task UpsertWorkspaceAsync(Workspace workspace, CancellationToken ct = default)
    {
        if (workspace.ArchivedAt is not null)
            return DeleteWorkspaceAsync(workspace.Id, ct);

        return UpsertRawAsync(
            SearchDocumentTypes.Workspace,
            workspace.Id,
            workspace.Id,
            canonicalPath: null,
            title: workspace.Name,
            summaryText: workspace.Description,
            bodyText: null,
            snippetSource: workspace.Description,
            tags: workspace.Tags,
            status: null,
            securityRiskLevel: ContentSecurityScanner.RiskNone,
            lexicalRevisionId: null,
            updatedAt: workspace.CreatedAt,
            ct);
    }

    public async Task UpsertWorkspaceAsync(Guid workspaceId, CancellationToken ct = default)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == workspaceId, ct);
        if (workspace is null || workspace.ArchivedAt is not null)
        {
            await DeleteWorkspaceAsync(workspaceId, ct);
            return;
        }
        await UpsertWorkspaceAsync(workspace, ct);
    }

    public Task DeleteWorkspaceAsync(Guid workspaceId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM search_documents
            WHERE ("ResourceType" = 'workspace' AND "ResourceId" = {workspaceId})
               OR ("ResourceType" IN ('document', 'asset') AND "ContainerId" = {workspaceId})
            """, ct);

    // --- Projects ---

    public async Task UpsertProjectAsync(Guid projectId, CancellationToken ct = default)
    {
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is null || project.ArchivedAt is not null || await HasArchivedAncestorAsync(projectId, ct))
        {
            await DeleteProjectSubtreeAsync(projectId, ct);
            return;
        }

        var path = await BuildProjectPathAsync(projectId, ct);
        await UpsertRawAsync(
            SearchDocumentTypes.Project,
            project.Id,
            project.Id,
            canonicalPath: path,
            title: project.Name,
            summaryText: project.Description,
            bodyText: null,
            snippetSource: project.Description,
            tags: [],
            status: null,
            securityRiskLevel: ContentSecurityScanner.RiskNone,
            lexicalRevisionId: null,
            updatedAt: project.UpdatedAt,
            ct);
    }

    public async Task RefreshProjectSubtreePathsAsync(Guid projectId, CancellationToken ct = default)
    {
        var subtreeIds = await db.ProjectClosures.AsNoTracking()
            .Where(c => c.AncestorId == projectId)
            .Select(c => c.DescendantId)
            .Distinct()
            .ToArrayAsync(ct);
        if (subtreeIds.Length == 0)
            return;

        var archivedAny = await db.Projects.AsNoTracking()
            .Where(p => subtreeIds.Contains(p.Id) && p.ArchivedAt != null)
            .Select(p => p.Id)
            .ToListAsync(ct);

        var archivedSubtreeSet = new HashSet<Guid>();
        if (archivedAny.Count > 0)
        {
            var archivedDesc = await db.ProjectClosures.AsNoTracking()
                .Where(c => archivedAny.Contains(c.AncestorId))
                .Select(c => c.DescendantId)
                .Distinct()
                .ToListAsync(ct);
            archivedSubtreeSet.UnionWith(archivedDesc);
        }

        var pathMap = await BuildProjectPathsAsync(subtreeIds, ct);
        var activeProjects = await db.Projects.AsNoTracking()
            .Where(p => subtreeIds.Contains(p.Id))
            .ToListAsync(ct);

        foreach (var proj in activeProjects)
        {
            if (proj.ArchivedAt is not null || archivedSubtreeSet.Contains(proj.Id) || !pathMap.TryGetValue(proj.Id, out var path))
            {
                await DeleteProjectSubtreeAsync(proj.Id, ct);
                continue;
            }
            await UpsertRawAsync(
                SearchDocumentTypes.Project,
                proj.Id,
                proj.Id,
                canonicalPath: path,
                title: proj.Name,
                summaryText: proj.Description,
                bodyText: null,
                snippetSource: proj.Description,
                tags: [],
                status: null,
                securityRiskLevel: ContentSecurityScanner.RiskNone,
                lexicalRevisionId: null,
                updatedAt: proj.UpdatedAt,
                ct);
        }

        var activeIds = activeProjects
            .Where(p => p.ArchivedAt is null && !archivedSubtreeSet.Contains(p.Id) && pathMap.ContainsKey(p.Id))
            .Select(p => p.Id)
            .ToArray();
        if (activeIds.Length == 0)
            return;

        var requirements = await db.ProjectRequirements.AsNoTracking()
            .Where(r => activeIds.Contains(r.ProjectId))
            .ToListAsync(ct);
        foreach (var req in requirements)
            await UpsertRequirementAsync(req, pathMap[req.ProjectId], guard: null, overwriteExisting: true, ct);

        var tasks = await db.ProjectTasks.AsNoTracking()
            .Where(t => activeIds.Contains(t.ProjectId))
            .ToListAsync(ct);
        if (tasks.Count > 0)
        {
            var taskIds = tasks.Select(t => t.Id).ToArray();
            var tagsByTask = await LoadTaskTagsMapAsync(taskIds, ct);
            var notesByTask = await LoadRecentTaskNotesMapAsync(taskIds, ct);
            foreach (var task in tasks)
            {
                await UpsertTaskCoreAsync(
                    task,
                    pathMap[task.ProjectId],
                    tagsByTask.GetValueOrDefault(task.Id, []),
                    notesByTask.GetValueOrDefault(task.Id, []),
                    guard: null,
                    overwriteExisting: true,
                    ct);
            }
        }
    }

    public Task DeleteProjectSubtreeAsync(Guid projectId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH subtree AS (
                SELECT "DescendantId" AS id
                FROM project_closures
                WHERE "AncestorId" = {projectId}
                UNION
                SELECT {projectId}
            )
            DELETE FROM search_documents
            WHERE "ResourceType" IN ('project', 'requirement', 'task')
              AND "ContainerId" IN (SELECT id FROM subtree)
            """, ct);

    // --- Requirements ---

    public async Task UpsertRequirementAsync(ProjectRequirement requirement, CancellationToken ct = default)
    {
        if (await IsProjectArchivedOrMissingAsync(requirement.ProjectId, ct))
        {
            await DeleteRequirementAsync(requirement.Id, ct);
            return;
        }
        var projectPath = await BuildProjectPathAsync(requirement.ProjectId, ct);
        await UpsertRequirementAsync(requirement, projectPath, guard: null, overwriteExisting: true, ct);
    }

    public async Task UpsertRequirementAsync(Guid requirementId, CancellationToken ct = default)
    {
        var req = await db.ProjectRequirements.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == requirementId, ct);
        if (req is null)
        {
            await DeleteRequirementAsync(requirementId, ct);
            return;
        }
        await UpsertRequirementAsync(req, ct);
    }

    private Task<int> UpsertRequirementAsync(
        ProjectRequirement requirement,
        string? projectPath,
        SourceGuard? guard,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var tags = ParseRequirementTags(requirement.TagsJson);
        var plainDesc = TaskContentPlainText.ExtractPlainText(
            requirement.Description, requirement.DescriptionFormat, MaxTaskContentChars);
        var excerpt = TruncateSurrogateSafe(plainDesc, DescriptionExcerptLength);
        return UpsertInternalAsync(
            SearchDocumentTypes.Requirement,
            requirement.Id,
            requirement.ProjectId,
            canonicalPath: projectPath,
            title: requirement.Title,
            summaryText: excerpt,
            bodyText: plainDesc,
            snippetSource: plainDesc,
            tags: tags,
            status: requirement.Status,
            securityRiskLevel: ContentSecurityScanner.RiskNone,
            lexicalRevisionId: null,
            updatedAt: requirement.UpdatedAt,
            guard: guard,
            overwriteExisting: overwriteExisting,
            ct);
    }

    public Task DeleteRequirementAsync(Guid requirementId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM search_documents
            WHERE "ResourceType" = 'requirement' AND "ResourceId" = {requirementId}
            """, ct);

    // --- Tasks ---

    public async Task UpsertTaskAsync(
        ProjectTask task,
        IReadOnlyList<string> tags,
        string? pendingProgressNote = null,
        string? pendingNoteFormat = null,
        CancellationToken ct = default,
        long? excludeEventVersion = null)
    {
        if (await IsProjectArchivedOrMissingAsync(task.ProjectId, ct))
        {
            await DeleteTaskAsync(task.Id, ct);
            return;
        }
        var projectPath = await BuildProjectPathAsync(task.ProjectId, ct);
        var hasPendingNote = !string.IsNullOrWhiteSpace(pendingProgressNote);
        var fetchPriorCount = hasPendingNote ? MaxTaskNotesCount - 1 : MaxTaskNotesCount;
        var priorNotes = await LoadRecentTaskNotesAsync(
            task.Id, fetchPriorCount, hasPendingNote ? excludeEventVersion ?? task.Version : null, ct);

        var notes = new List<string>(priorNotes.Count + (hasPendingNote ? 1 : 0));
        if (hasPendingNote)
        {
            var cleanedPending = TaskContentPlainText.ExtractPlainText(
                pendingProgressNote, pendingNoteFormat ?? "markdown", MaxTaskContentChars);
            if (cleanedPending.Length > 0)
                notes.Add(cleanedPending);
        }
        notes.AddRange(priorNotes);

        await UpsertTaskCoreAsync(task, projectPath, tags, notes, guard: null, overwriteExisting: true, ct);
    }

    public async Task UpsertTaskAsync(Guid taskId, CancellationToken ct = default)
    {
        var task = await db.ProjectTasks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null)
        {
            await DeleteTaskAsync(taskId, ct);
            return;
        }
        var tags = await db.TaskTags.AsNoTracking()
            .Where(t => t.TaskId == taskId)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.TagKey)
            .Select(t => t.Tag)
            .ToArrayAsync(ct);
        await UpsertTaskAsync(task, tags, pendingProgressNote: null, pendingNoteFormat: null, ct);
    }

    private Task<int> UpsertTaskCoreAsync(
        ProjectTask task,
        string? projectPath,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> recentNotes,
        SourceGuard? guard,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var plainDesc = TaskContentPlainText.ExtractPlainText(
            task.Description, task.DescriptionFormat, MaxTaskContentChars);
        var excerpt = TruncateSurrogateSafe(plainDesc, DescriptionExcerptLength);
        var combinedBody = CombineTaskContent(plainDesc, recentNotes, MaxTaskContentChars);
        var snippetSource = combinedBody.Length > 0 ? combinedBody : plainDesc;

        return UpsertInternalAsync(
            SearchDocumentTypes.Task,
            task.Id,
            task.ProjectId,
            canonicalPath: projectPath,
            title: task.Title,
            summaryText: excerpt,
            bodyText: combinedBody,
            snippetSource: snippetSource,
            tags: tags as string[] ?? tags.ToArray(),
            status: task.Status,
            securityRiskLevel: ContentSecurityScanner.RiskNone,
            lexicalRevisionId: null,
            updatedAt: task.UpdatedAt,
            guard: guard,
            overwriteExisting: overwriteExisting,
            ct);
    }

    public Task DeleteTaskAsync(Guid taskId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM search_documents
            WHERE "ResourceType" = 'task' AND "ResourceId" = {taskId}
            """, ct);

    // --- FileNodes (Documents / Assets) ---

    public async Task UpsertFileNodeAsync(Guid nodeId, CancellationToken ct = default)
    {
        var node = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(n => n.Id == nodeId, ct);
        if (node is null || node.DeletedAt is not null || node.ParentId is null || node.Kind == FileNodeKind.Folder)
        {
            await DeleteFileNodeAsync(nodeId, ct);
            return;
        }

        var path = await ResolveActiveFilePathAsync(node.WorkspaceId, node.Id, ct);
        if (path is null)
        {
            await DeleteFileNodeAsync(nodeId, ct);
            return;
        }

        var wsArchived = await db.Workspaces.AsNoTracking()
            .Where(w => w.Id == node.WorkspaceId)
            .Select(w => w.ArchivedAt != null)
            .FirstOrDefaultAsync(ct);
        if (wsArchived)
        {
            await DeleteFileNodeAsync(nodeId, ct);
            return;
        }

        var revUpdatedAt = node.CurrentRevisionId is Guid revId
            ? await db.FileRevisions.AsNoTracking()
                .Where(r => r.Id == revId)
                .Select(r => (DateTimeOffset?)r.CreatedAt)
                .SingleOrDefaultAsync(ct)
            : null;
        var updatedAt = revUpdatedAt ?? node.CreatedAt;

        var resourceType = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            ? SearchDocumentTypes.Document
            : SearchDocumentTypes.Asset;

        var projection = resourceType == SearchDocumentTypes.Document
            ? await db.FileSearchProjections.AsNoTracking()
                .SingleOrDefaultAsync(p => p.FileNodeId == node.Id, ct)
            : null;

        await UpsertFileNodeWithProjectionAsync(node, resourceType, path, updatedAt, projection, guard: null, overwriteExisting: true, ct);
    }

    public async Task RefreshFileSubtreePathsAsync(Guid rootNodeId, CancellationToken ct = default)
    {
        var root = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(n => n.Id == rootNodeId, ct);
        if (root is null)
            return;

        if (root.DeletedAt is not null)
        {
            await DeleteFileSubtreeAsync(rootNodeId, ct);
            return;
        }

        var subtreeRows = await db.Database.SqlQuery<FileSubtreeRow>($"""
            WITH RECURSIVE active_tree AS (
                SELECT "Id", "ParentId", "Name", "Kind", "WorkspaceId", "DeletedAt"
                FROM file_nodes
                WHERE "Id" = {rootNodeId}
                UNION ALL
                SELECT c."Id", c."ParentId", c."Name", c."Kind", c."WorkspaceId", c."DeletedAt"
                FROM file_nodes c
                JOIN active_tree p ON c."ParentId" = p."Id"
                WHERE c."DeletedAt" IS NULL
            )
            SELECT "Id"
            FROM active_tree
            WHERE "DeletedAt" IS NULL
              AND "ParentId" IS NOT NULL
              AND "Kind" <> 0
            """).ToListAsync(ct);

        if (subtreeRows.Count == 0)
            return;

        var nodeIds = subtreeRows.Select(r => r.Id).ToArray();
        var nodes = await db.FileNodes.AsNoTracking()
            .Where(n => nodeIds.Contains(n.Id) && n.DeletedAt == null)
            .ToListAsync(ct);
        var projections = await db.FileSearchProjections.AsNoTracking()
            .Where(p => nodeIds.Contains(p.FileNodeId))
            .ToDictionaryAsync(p => p.FileNodeId, ct);
        var revIds = nodes.Where(n => n.CurrentRevisionId.HasValue)
            .Select(n => n.CurrentRevisionId!.Value).Distinct().ToArray();
        var revTimes = revIds.Length == 0
            ? []
            : await db.FileRevisions.AsNoTracking()
                .Where(r => revIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.CreatedAt, ct);
        var paths = await ResolveActiveFilePathsAsync(root.WorkspaceId, nodeIds, ct);

        foreach (var node in nodes)
        {
            if (!paths.TryGetValue(node.Id, out var path))
            {
                await DeleteFileNodeAsync(node.Id, ct);
                continue;
            }
            var resourceType = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
                ? SearchDocumentTypes.Document
                : SearchDocumentTypes.Asset;
            var updatedAt = node.CurrentRevisionId is Guid revId && revTimes.TryGetValue(revId, out var rt)
                ? rt
                : node.CreatedAt;
            projections.TryGetValue(node.Id, out var proj);
            await UpsertFileNodeWithProjectionAsync(node, resourceType, path, updatedAt, proj, guard: null, overwriteExisting: true, ct);
        }
    }

    public Task DeleteFileNodeAsync(Guid nodeId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM search_documents
            WHERE "ResourceType" IN ('document', 'asset') AND "ResourceId" = {nodeId}
            """, ct);

    public Task DeleteFileSubtreeAsync(Guid rootNodeId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH RECURSIVE descendants AS (
                SELECT "Id" FROM file_nodes WHERE "Id" = {rootNodeId}
                UNION ALL
                SELECT c."Id" FROM file_nodes c JOIN descendants d ON c."ParentId" = d."Id"
            )
            DELETE FROM search_documents
            WHERE "ResourceType" IN ('document', 'asset')
              AND "ResourceId" IN (SELECT "Id" FROM descendants)
            """, ct);

    /// <summary>
    /// Fast Lane hook: called right after updating projection state and committing file lexical chunks
    /// (or failing/skipping scan). Uses <see cref="IndexMetadata.HasSafeMetadata(FileSearchProjection?, Guid)"/>
    /// so changed content with pending/skipped enrichment never republishes old summaries/tags,
    /// while legitimate equal-hash reuse is preserved.
    /// </summary>
    public async Task RefreshFileLexicalAsync(
        Guid nodeId,
        Guid revisionId,
        string? extractedText,
        string securityRiskLevel,
        bool lexicalChunksVerified,
        CancellationToken ct = default)
    {
        var node = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(n => n.Id == nodeId && n.DeletedAt == null && n.CurrentRevisionId == revisionId, ct);
        if (node is null || node.ParentId is null || node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
        {
            await DeleteFileNodeAsync(nodeId, ct);
            return;
        }
        var path = await ResolveActiveFilePathAsync(node.WorkspaceId, node.Id, ct);
        if (path is null)
        {
            await DeleteFileNodeAsync(nodeId, ct);
            return;
        }

        var proj = await db.FileSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(p => p.FileNodeId == nodeId, ct);
        var revAt = await db.FileRevisions.AsNoTracking()
            .Where(r => r.Id == revisionId)
            .Select(r => (DateTimeOffset?)r.CreatedAt)
            .SingleOrDefaultAsync(ct) ?? node.CreatedAt;

        var isHighRisk = string.Equals(securityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.OrdinalIgnoreCase)
            || (proj is not null && proj.TargetRevisionId == revisionId && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
        var hasSafeMeta = !isHighRisk && lexicalChunksVerified && proj.HasSafeMetadata(revisionId);
        var safeSummary = hasSafeMeta ? proj!.Summary : null;
        var visibleGenTags = IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk);
        var tags = MergeDistinctTags(node.Tags, visibleGenTags);
        var body = !isHighRisk && lexicalChunksVerified ? extractedText : null;
        var summaryText = !isHighRisk ? CombineNonEmpty(safeSummary, node.Description) : node.Description;
        var snippetSource = !isHighRisk
            ? FirstNonEmpty(safeSummary, node.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength))
            : node.Description;
        var lexicalRevisionId = !isHighRisk && lexicalChunksVerified ? revisionId : (Guid?)null;

        await UpsertRawAsync(
            SearchDocumentTypes.Document,
            node.Id,
            node.WorkspaceId,
            canonicalPath: path,
            title: node.Name,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: lexicalRevisionId,
            updatedAt: revAt,
            ct);
    }

    /// <summary>
    /// Slow Lane hook: refreshes C-weight summary and safe generated tags in-place using
    /// <see cref="IndexMetadata"/> without altering lexicalRevisionId unless security escalated to high risk
    /// or chunks were newly verified by Slow Lane clearance.
    /// </summary>
    public async Task RefreshFileEnrichmentAsync(
        Guid nodeId,
        Guid revisionId,
        string? summary,
        string[] generatedTags,
        string securityRiskLevel,
        CancellationToken ct = default)
    {
        var node = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(n => n.Id == nodeId && n.DeletedAt == null && n.CurrentRevisionId == revisionId, ct);
        if (node is null || node.ParentId is null)
            return;

        var path = await ResolveActiveFilePathAsync(node.WorkspaceId, node.Id, ct);
        if (path is null)
            return;

        var proj = await db.FileSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(p => p.FileNodeId == nodeId, ct);
        var revAt = await db.FileRevisions.AsNoTracking()
            .Where(r => r.Id == revisionId)
            .Select(r => (DateTimeOffset?)r.CreatedAt)
            .SingleOrDefaultAsync(ct) ?? node.CreatedAt;

        var isHighRisk = string.Equals(securityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.OrdinalIgnoreCase)
            || (proj is not null && proj.TargetRevisionId == revisionId && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
        var existingLexical = await db.SearchDocuments.AsNoTracking()
            .Where(d => d.ResourceType == SearchDocumentTypes.Document && d.ResourceId == nodeId)
            .Select(d => d.LexicalRevisionId)
            .SingleOrDefaultAsync(ct);

        var projectionVerified = !isHighRisk
            && proj?.LexicalState == LexicalIndexState.Complete
            && proj.TargetRevisionId == revisionId
            && proj.IndexedRevisionId == revisionId
            && proj.LexicalRevisionId == revisionId
            && proj.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            && proj.SecurityScannedAt is not null;
        var hasCurrentChunks = projectionVerified && (existingLexical == revisionId
            || await db.FileSearchChunks.AnyAsync(c => c.FileNodeId == nodeId && c.RevisionId == revisionId, ct));
        var safeLexicalId = isHighRisk
            ? (Guid?)null
            : hasCurrentChunks
                ? revisionId
                : existingLexical;
        var hasVerifiedBody = !isHighRisk && hasCurrentChunks && safeLexicalId == revisionId;

        var hasSafeMeta = !isHighRisk && hasCurrentChunks && proj.HasSafeMetadata(revisionId);
        var effectiveSummary = hasSafeMeta ? (proj!.Summary ?? summary) : null;
        var effectiveGenTags = IndexMetadata.VisibleTags(proj?.Tags ?? generatedTags, hasSafeMeta, isHighRisk);
        var tags = MergeDistinctTags(node.Tags, effectiveGenTags);
        var summaryText = isHighRisk ? node.Description : CombineNonEmpty(effectiveSummary, node.Description);
        var body = hasVerifiedBody ? proj?.ExtractedText : null;
        var snippetSource = isHighRisk
            ? node.Description
            : FirstNonEmpty(effectiveSummary, node.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength));

        await UpsertRawAsync(
            SearchDocumentTypes.Document,
            node.Id,
            node.WorkspaceId,
            canonicalPath: path,
            title: node.Name,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: safeLexicalId,
            updatedAt: revAt,
            ct);
    }

    // --- Sites ---

    public async Task UpsertSiteAsync(Guid siteId, CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
        {
            await DeleteSiteAsync(siteId, ct);
            return;
        }
        var proj = await db.SiteSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(p => p.SiteId == siteId, ct);
        var releaseAt = site.CurrentReleaseId is Guid relId
            ? await db.SiteReleases.AsNoTracking()
                .Where(r => r.Id == relId)
                .Select(r => (DateTimeOffset?)r.CreatedAt)
                .SingleOrDefaultAsync(ct)
            : null;
        var updatedAt = releaseAt ?? site.CreatedAt;

        await UpsertSiteWithProjectionAsync(site, updatedAt, proj, guard: null, overwriteExisting: true, ct);
    }

    public Task DeleteSiteAsync(Guid siteId, CancellationToken ct = default) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM search_documents
            WHERE "ResourceType" = 'site' AND "ResourceId" = {siteId}
            """, ct);

    public async Task RefreshSiteLexicalAsync(
        Guid siteId,
        Guid releaseId,
        string? extractedText,
        string securityRiskLevel,
        bool lexicalChunksVerified,
        CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == siteId && s.CurrentReleaseId == releaseId, ct);
        if (site is null)
            return;

        var proj = await db.SiteSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(p => p.SiteId == siteId, ct);
        var releaseAt = await db.SiteReleases.AsNoTracking()
            .Where(r => r.Id == releaseId)
            .Select(r => (DateTimeOffset?)r.CreatedAt)
            .SingleOrDefaultAsync(ct) ?? site.CreatedAt;

        var isHighRisk = string.Equals(securityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.OrdinalIgnoreCase)
            || (proj is not null && proj.TargetReleaseId == releaseId && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
        var hasSafeMeta = !isHighRisk && lexicalChunksVerified && proj.HasSafeMetadata(releaseId);
        var safeSummary = hasSafeMeta ? proj!.Summary : null;
        var visibleGenTags = IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk);
        var tags = MergeDistinctTags(site.Tags, visibleGenTags);
        var body = !isHighRisk && lexicalChunksVerified ? extractedText : null;
        var summaryText = !isHighRisk ? CombineNonEmpty(safeSummary, site.Description) : site.Description;
        var snippetSource = !isHighRisk
            ? FirstNonEmpty(safeSummary, site.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength))
            : site.Description;
        var lexicalId = !isHighRisk && lexicalChunksVerified ? releaseId : (Guid?)null;

        await UpsertRawAsync(
            SearchDocumentTypes.Site,
            site.Id,
            site.Id,
            canonicalPath: null,
            title: site.Title,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: lexicalId,
            updatedAt: releaseAt,
            ct);
    }

    public async Task RefreshSiteEnrichmentAsync(
        Guid siteId,
        Guid releaseId,
        string? summary,
        string[] generatedTags,
        string securityRiskLevel,
        CancellationToken ct = default)
    {
        var site = await db.Sites.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == siteId && s.CurrentReleaseId == releaseId, ct);
        if (site is null)
            return;

        var proj = await db.SiteSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(p => p.SiteId == siteId, ct);
        var releaseAt = await db.SiteReleases.AsNoTracking()
            .Where(r => r.Id == releaseId)
            .Select(r => (DateTimeOffset?)r.CreatedAt)
            .SingleOrDefaultAsync(ct) ?? site.CreatedAt;

        var isHighRisk = string.Equals(securityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.OrdinalIgnoreCase)
            || (proj is not null && proj.TargetReleaseId == releaseId && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
        var existingLexical = await db.SearchDocuments.AsNoTracking()
            .Where(d => d.ResourceType == SearchDocumentTypes.Site && d.ResourceId == siteId)
            .Select(d => d.LexicalRevisionId)
            .SingleOrDefaultAsync(ct);

        var projectionVerified = !isHighRisk
            && proj?.LexicalState == LexicalIndexState.Complete
            && proj.TargetReleaseId == releaseId
            && proj.IndexedReleaseId == releaseId
            && proj.LexicalReleaseId == releaseId
            && proj.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            && proj.SecurityScannedAt is not null;
        var hasCurrentChunks = projectionVerified && (existingLexical == releaseId
            || await db.SiteSearchChunks.AnyAsync(c => c.SiteId == siteId && c.ReleaseId == releaseId, ct));
        var safeLexicalId = isHighRisk
            ? (Guid?)null
            : hasCurrentChunks
                ? releaseId
                : existingLexical;
        var hasVerifiedBody = !isHighRisk && hasCurrentChunks && safeLexicalId == releaseId;

        var hasSafeMeta = !isHighRisk && hasCurrentChunks && proj.HasSafeMetadata(releaseId);
        var effectiveSummary = hasSafeMeta ? (proj!.Summary ?? summary) : null;
        var effectiveGenTags = IndexMetadata.VisibleTags(proj?.Tags ?? generatedTags, hasSafeMeta, isHighRisk);
        var tags = MergeDistinctTags(site.Tags, effectiveGenTags);
        var summaryText = isHighRisk ? site.Description : CombineNonEmpty(effectiveSummary, site.Description);
        var body = hasVerifiedBody ? proj?.ExtractedText : null;
        var snippetSource = isHighRisk
            ? site.Description
            : FirstNonEmpty(effectiveSummary, site.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength));

        await UpsertRawAsync(
            SearchDocumentTypes.Site,
            site.Id,
            site.Id,
            canonicalPath: null,
            title: site.Title,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: safeLexicalId,
            updatedAt: releaseAt,
            ct);
    }

    // --- Concurrency-Safe Idempotent Batched Backfill ---

    public Task<BackfillResult> BackfillAsync(int batchSize = DefaultBackfillBatchSize, CancellationToken ct = default) =>
        BackfillAsync(batchSize, overwriteExisting: false, ct);

    public async Task<BackfillResult> BackfillAsync(
        int batchSize,
        bool overwriteExisting,
        CancellationToken ct = default)
    {
        var effectiveBatch = Math.Clamp(batchSize, 10, 200);
        var processed = 0;

        bool TryAcquireFreezeSlot(out IDisposable? guard)
        {
            if (freeze is null)
            {
                guard = null;
                return true;
            }
            guard = freeze.TryEnter();
            return guard is not null;
        }

        // 1. Workspaces
        Guid? lastWsId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.Workspaces.AsNoTracking().Where(w => w.ArchivedAt == null);
                if (!overwriteExisting)
                    query = query.Where(w => !db.SearchDocuments.Any(sd => sd.ResourceType == SearchDocumentTypes.Workspace && sd.ResourceId == w.Id));
                if (lastWsId.HasValue)
                    query = query.Where(w => w.Id.CompareTo(lastWsId.Value) > 0);
                var batch = await query.OrderBy(w => w.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;
                foreach (var ws in batch)
                {
                    var affected = await UpsertInternalAsync(
                        SearchDocumentTypes.Workspace,
                        ws.Id,
                        ws.Id,
                        canonicalPath: null,
                        title: ws.Name,
                        summaryText: ws.Description,
                        bodyText: null,
                        snippetSource: ws.Description,
                        tags: ws.Tags,
                        status: null,
                        securityRiskLevel: ContentSecurityScanner.RiskNone,
                        lexicalRevisionId: null,
                        updatedAt: ws.CreatedAt,
                        guard: SourceGuard.ForWorkspace(ws.MetadataVersion),
                        overwriteExisting: overwriteExisting,
                        ct);
                    if (affected > 0) processed++;
                }
                lastWsId = batch[^1].Id;
            }
        }

        // 2. Projects (per-batch active ancestor checks and path resolution, zero stale cross-batch cache)
        Guid? lastProjId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.Projects.AsNoTracking()
                    .Where(p => p.ArchivedAt == null
                        && !db.ProjectClosures.Any(c => c.DescendantId == p.Id && c.Depth > 0
                            && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null)));
                if (!overwriteExisting)
                    query = query.Where(p => !db.SearchDocuments.Any(sd => sd.ResourceType == SearchDocumentTypes.Project && sd.ResourceId == p.Id));
                if (lastProjId.HasValue)
                    query = query.Where(p => p.Id.CompareTo(lastProjId.Value) > 0);
                var batch = await query.OrderBy(p => p.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;
                var projIds = batch.Select(p => p.Id).ToArray();
                var paths = await BuildProjectPathsAsync(projIds, ct);
                foreach (var proj in batch)
                {
                    if (!paths.TryGetValue(proj.Id, out var path))
                        continue;
                    var affected = await UpsertInternalAsync(
                        SearchDocumentTypes.Project,
                        proj.Id,
                        proj.Id,
                        canonicalPath: path,
                        title: proj.Name,
                        summaryText: proj.Description,
                        bodyText: null,
                        snippetSource: proj.Description,
                        tags: [],
                        status: null,
                        securityRiskLevel: ContentSecurityScanner.RiskNone,
                        lexicalRevisionId: null,
                        updatedAt: proj.UpdatedAt,
                        guard: SourceGuard.ForProject(proj.MetadataVersion),
                        overwriteExisting: overwriteExisting,
                        ct);
                    if (affected > 0) processed++;
                }
                lastProjId = batch[^1].Id;
            }
        }

        // 3. Requirements (per-batch active project check & path resolution)
        Guid? lastReqId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.ProjectRequirements.AsNoTracking()
                    .Where(r => db.Projects.Any(p => p.Id == r.ProjectId && p.ArchivedAt == null)
                        && !db.ProjectClosures.Any(c => c.DescendantId == r.ProjectId && c.Depth > 0
                            && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null)));
                if (!overwriteExisting)
                    query = query.Where(r => !db.SearchDocuments.Any(sd => sd.ResourceType == SearchDocumentTypes.Requirement && sd.ResourceId == r.Id));
                if (lastReqId.HasValue)
                    query = query.Where(r => r.Id.CompareTo(lastReqId.Value) > 0);
                var batch = await query.OrderBy(r => r.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;
                var projectIds = batch.Select(r => r.ProjectId).Distinct().ToArray();
                var paths = await BuildProjectPathsAsync(projectIds, ct);
                foreach (var req in batch)
                {
                    if (!paths.TryGetValue(req.ProjectId, out var path))
                        continue;
                    var affected = await UpsertRequirementAsync(
                        req, path, SourceGuard.ForRequirement(req.Version), overwriteExisting, ct);
                    if (affected > 0) processed++;
                }
                lastReqId = batch[^1].Id;
            }
        }

        // 4. Tasks (per-batch active project check & path resolution)
        Guid? lastTaskId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.ProjectTasks.AsNoTracking()
                    .Where(t => db.Projects.Any(p => p.Id == t.ProjectId && p.ArchivedAt == null)
                        && !db.ProjectClosures.Any(c => c.DescendantId == t.ProjectId && c.Depth > 0
                            && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null)));
                if (!overwriteExisting)
                    query = query.Where(t => !db.SearchDocuments.Any(sd => sd.ResourceType == SearchDocumentTypes.Task && sd.ResourceId == t.Id));
                if (lastTaskId.HasValue)
                    query = query.Where(t => t.Id.CompareTo(lastTaskId.Value) > 0);
                var batch = await query.OrderBy(t => t.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;
                var projectIds = batch.Select(t => t.ProjectId).Distinct().ToArray();
                var paths = await BuildProjectPathsAsync(projectIds, ct);
                var ids = batch.Select(t => t.Id).ToArray();
                var tagsByTask = await LoadTaskTagsMapAsync(ids, ct);
                var notesByTask = await LoadRecentTaskNotesMapAsync(ids, ct);
                foreach (var task in batch)
                {
                    if (!paths.TryGetValue(task.ProjectId, out var path))
                        continue;
                    var affected = await UpsertTaskCoreAsync(
                        task,
                        path,
                        tagsByTask.GetValueOrDefault(task.Id, []),
                        notesByTask.GetValueOrDefault(task.Id, []),
                        SourceGuard.ForTask(task.Version),
                        overwriteExisting,
                        ct);
                    if (affected > 0) processed++;
                }
                lastTaskId = batch[^1].Id;
            }
        }

        // 5. FileNodes (active non-folder nodes in non-archived workspaces)
        Guid? lastNodeId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.FileNodes.AsNoTracking()
                    .Where(n => n.DeletedAt == null
                        && n.ParentId != null
                        && n.Kind != FileNodeKind.Folder
                        && db.Workspaces.Any(w => w.Id == n.WorkspaceId && w.ArchivedAt == null));
                if (!overwriteExisting)
                    query = query.Where(n => !db.SearchDocuments.Any(sd =>
                        (sd.ResourceType == SearchDocumentTypes.Document || sd.ResourceType == SearchDocumentTypes.Asset)
                        && sd.ResourceId == n.Id));
                if (lastNodeId.HasValue)
                    query = query.Where(n => n.Id.CompareTo(lastNodeId.Value) > 0);
                var batch = await query.OrderBy(n => n.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;

                var nodeIds = batch.Select(n => n.Id).ToArray();
                var projections = await db.FileSearchProjections.AsNoTracking()
                    .Where(p => nodeIds.Contains(p.FileNodeId))
                    .ToDictionaryAsync(p => p.FileNodeId, ct);
                var revIds = batch.Where(n => n.CurrentRevisionId.HasValue)
                    .Select(n => n.CurrentRevisionId!.Value).Distinct().ToArray();
                var revTimes = revIds.Length == 0
                    ? []
                    : await db.FileRevisions.AsNoTracking()
                        .Where(r => revIds.Contains(r.Id))
                        .ToDictionaryAsync(r => r.Id, r => r.CreatedAt, ct);

                foreach (var wsGroup in batch.GroupBy(n => n.WorkspaceId))
                {
                    var wsNodeIds = wsGroup.Select(n => n.Id).ToArray();
                    var paths = await ResolveActiveFilePathsAsync(wsGroup.Key, wsNodeIds, ct);
                    foreach (var node in wsGroup)
                    {
                        if (!paths.TryGetValue(node.Id, out var path))
                            continue;
                        var resourceType = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
                            ? SearchDocumentTypes.Document
                            : SearchDocumentTypes.Asset;
                        var updatedAt = node.CurrentRevisionId is Guid revId && revTimes.TryGetValue(revId, out var rt)
                            ? rt
                            : node.CreatedAt;
                        projections.TryGetValue(node.Id, out var proj);
                        var affected = await UpsertFileNodeWithProjectionAsync(
                            node, resourceType, path, updatedAt, proj,
                            SourceGuard.ForFileNode(node.TreeVersion, node.CurrentRevisionId),
                            overwriteExisting, ct);
                        if (affected > 0) processed++;
                    }
                }
                lastNodeId = batch[^1].Id;
            }
        }

        // 6. Sites
        Guid? lastSiteId = null;
        while (!ct.IsCancellationRequested)
        {
            if (!TryAcquireFreezeSlot(out var freezeGuard))
                return new BackfillResult(processed, PausedForFreeze: true);
            using (freezeGuard)
            {
                var query = db.Sites.AsNoTracking();
                if (!overwriteExisting)
                    query = query.Where(s => !db.SearchDocuments.Any(sd => sd.ResourceType == SearchDocumentTypes.Site && sd.ResourceId == s.Id));
                if (lastSiteId.HasValue)
                    query = query.Where(s => s.Id.CompareTo(lastSiteId.Value) > 0);
                var batch = await query.OrderBy(s => s.Id).Take(effectiveBatch).ToListAsync(ct);
                if (batch.Count == 0)
                    break;
                var siteIds = batch.Select(s => s.Id).ToArray();
                var projections = await db.SiteSearchProjections.AsNoTracking()
                    .Where(p => siteIds.Contains(p.SiteId))
                    .ToDictionaryAsync(p => p.SiteId, ct);
                var relIds = batch.Where(s => s.CurrentReleaseId.HasValue)
                    .Select(s => s.CurrentReleaseId!.Value).Distinct().ToArray();
                var relTimes = relIds.Length == 0
                    ? []
                    : await db.SiteReleases.AsNoTracking()
                        .Where(r => relIds.Contains(r.Id))
                        .ToDictionaryAsync(r => r.Id, r => r.CreatedAt, ct);
                foreach (var site in batch)
                {
                    var updatedAt = site.CurrentReleaseId is Guid relId && relTimes.TryGetValue(relId, out var rt)
                        ? rt
                        : site.CreatedAt;
                    projections.TryGetValue(site.Id, out var proj);
                    var affected = await UpsertSiteWithProjectionAsync(
                        site, updatedAt, proj,
                        SourceGuard.ForSite(site.MetadataVersion, site.CurrentReleaseId),
                        overwriteExisting, ct);
                    if (affected > 0) processed++;
                }
                lastSiteId = batch[^1].Id;
            }
        }

        return new BackfillResult(processed, PausedForFreeze: false);
    }

    public sealed record BackfillResult(int ProcessedCount, bool PausedForFreeze);

    // --- Internal helpers ---

    private Task<int> UpsertFileNodeWithProjectionAsync(
        FileNode node,
        string resourceType,
        string path,
        DateTimeOffset updatedAt,
        FileSearchProjection? proj,
        SourceGuard? guard,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var isDoc = resourceType == SearchDocumentTypes.Document;
        var currentRev = node.CurrentRevisionId;
        var isHighRisk = isDoc && currentRev is Guid cr1 && proj is not null
            && proj.TargetRevisionId == cr1
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
        var lexicalVerified = isDoc && currentRev is Guid cr2 && proj is not null && !isHighRisk
            && proj.TargetRevisionId == cr2
            && proj.IndexedRevisionId == cr2
            && proj.LexicalState == LexicalIndexState.Complete
            && proj.LexicalRevisionId == cr2
            && proj.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            && proj.SecurityScannedAt is not null;
        var hasSafeMeta = isDoc && lexicalVerified && currentRev is Guid cr3 && !isHighRisk && proj.HasSafeMetadata(cr3);

        var summary = hasSafeMeta ? proj!.Summary : null;
        var genTags = isDoc ? IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk) : [];
        var tags = MergeDistinctTags(node.Tags, genTags);
        var body = lexicalVerified ? proj!.ExtractedText : null;
        var summaryText = isHighRisk ? node.Description : CombineNonEmpty(summary, node.Description);
        var snippetSource = isHighRisk
            ? node.Description
            : FirstNonEmpty(summary, node.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength));

        return UpsertInternalAsync(
            resourceType,
            node.Id,
            node.WorkspaceId,
            canonicalPath: path,
            title: node.Name,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: lexicalVerified ? node.CurrentRevisionId : null,
            updatedAt: updatedAt,
            guard: guard,
            overwriteExisting: overwriteExisting,
            ct);
    }

    private Task<int> UpsertSiteWithProjectionAsync(
        Site site,
        DateTimeOffset updatedAt,
        SiteSearchProjection? proj,
        SourceGuard? guard,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var currentRel = site.CurrentReleaseId;
        var isHighRisk = currentRel is Guid cr1 && proj is not null
            && proj.TargetReleaseId == cr1
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
        var lexicalVerified = currentRel is Guid cr2 && proj is not null && !isHighRisk
            && proj.TargetReleaseId == cr2
            && proj.IndexedReleaseId == cr2
            && proj.LexicalState == LexicalIndexState.Complete
            && proj.LexicalReleaseId == cr2
            && proj.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion
            && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            && proj.SecurityScannedAt is not null;
        var hasSafeMeta = lexicalVerified && currentRel is Guid cr3 && !isHighRisk && proj.HasSafeMetadata(cr3);

        var summary = hasSafeMeta ? proj!.Summary : null;
        var genTags = IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk);
        var tags = MergeDistinctTags(site.Tags, genTags);
        var body = lexicalVerified ? proj!.ExtractedText : null;
        var summaryText = isHighRisk ? site.Description : CombineNonEmpty(summary, site.Description);
        var snippetSource = isHighRisk
            ? site.Description
            : FirstNonEmpty(summary, site.Description, TruncateSurrogateSafe(body, DescriptionExcerptLength));

        return UpsertInternalAsync(
            SearchDocumentTypes.Site,
            site.Id,
            site.Id,
            canonicalPath: null,
            title: site.Title,
            summaryText: summaryText,
            bodyText: body,
            snippetSource: snippetSource,
            tags: tags,
            status: null,
            securityRiskLevel: isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
            lexicalRevisionId: lexicalVerified ? site.CurrentReleaseId : null,
            updatedAt: updatedAt,
            guard: guard,
            overwriteExisting: overwriteExisting,
            ct);
    }

    private Task UpsertRawAsync(
        string resourceType,
        Guid resourceId,
        Guid containerId,
        string? canonicalPath,
        string title,
        string? summaryText,
        string? bodyText,
        string? snippetSource,
        string[] tags,
        string? status,
        string securityRiskLevel,
        Guid? lexicalRevisionId,
        DateTimeOffset updatedAt,
        CancellationToken ct) =>
        UpsertInternalAsync(
            resourceType, resourceId, containerId, canonicalPath, title,
            summaryText, bodyText, snippetSource, tags, status,
            securityRiskLevel, lexicalRevisionId, updatedAt,
            guard: null, overwriteExisting: true, ct);

    private Task<int> UpsertInternalAsync(
        string resourceType,
        Guid resourceId,
        Guid containerId,
        string? canonicalPath,
        string title,
        string? summaryText,
        string? bodyText,
        string? snippetSource,
        string[] tags,
        string? status,
        string securityRiskLevel,
        Guid? lexicalRevisionId,
        DateTimeOffset updatedAt,
        SourceGuard? guard,
        bool overwriteExisting,
        CancellationToken ct)
    {
        var cleanTitle = TruncateSurrogateSafe(title.Trim(), MaxTitleLength);
        var cleanPath = string.IsNullOrWhiteSpace(canonicalPath)
            ? null
            : TruncateSurrogateSafe(canonicalPath.Trim(), MaxCanonicalPathLength);
        var cleanTags = tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var cleanSnippet = TruncateSurrogateSafe(
            CollapseWhitespace(snippetSource ?? string.Empty),
            MaxSnippetSourceLength);
        var cleanStatus = string.IsNullOrWhiteSpace(status)
            ? null
            : TruncateSurrogateSafe(status.Trim(), MaxStatusLength);
        var cleanRisk = string.Equals(securityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.OrdinalIgnoreCase)
            ? ContentSecurityScanner.RiskHigh
            : ContentSecurityScanner.RiskNone;

        var pathAndTags = cleanTags.Length == 0
            ? cleanPath
            : string.IsNullOrEmpty(cleanPath)
                ? string.Join(' ', cleanTags)
                : cleanPath + " " + string.Join(' ', cleanTags);

        var vector = CjkBigramSearchTokenizer.BuildWeightedTsVector(
            tokenizer,
            ('A', cleanTitle, MaxTitleTokens),
            ('B', pathAndTags, MaxPathAndTagTokens),
            ('C', summaryText, MaxSummaryTokens),
            ('D', bodyText, MaxBodyTokens));

        var id = Guid.NewGuid();
        var parameters = new List<object>(16)
        {
            new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id },
            new NpgsqlParameter("resourceType", NpgsqlDbType.Varchar) { Value = resourceType },
            new NpgsqlParameter("resourceId", NpgsqlDbType.Uuid) { Value = resourceId },
            new NpgsqlParameter("containerId", NpgsqlDbType.Uuid) { Value = containerId },
            new NpgsqlParameter("canonicalPath", NpgsqlDbType.Varchar) { Value = (object?)cleanPath ?? DBNull.Value },
            new NpgsqlParameter("title", NpgsqlDbType.Varchar) { Value = cleanTitle },
            new NpgsqlParameter("snippetSource", NpgsqlDbType.Varchar) { Value = cleanSnippet },
            new NpgsqlParameter("tags", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = cleanTags },
            new NpgsqlParameter("status", NpgsqlDbType.Varchar) { Value = (object?)cleanStatus ?? DBNull.Value },
            new NpgsqlParameter("securityRiskLevel", NpgsqlDbType.Varchar) { Value = cleanRisk },
            new NpgsqlParameter("lexicalRevisionId", NpgsqlDbType.Uuid) { Value = (object?)lexicalRevisionId ?? DBNull.Value },
            new NpgsqlParameter("updatedAt", NpgsqlDbType.TimestampTz) { Value = updatedAt.ToUniversalTime() },
            new NpgsqlParameter("searchVector", NpgsqlDbType.TsVector) { Value = vector }
        };

        string sql;
        if (guard is null)
        {
            sql = """
                INSERT INTO search_documents (
                    "Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath",
                    "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel",
                    "LexicalRevisionId", "UpdatedAt", "SearchVector"
                )
                VALUES (
                    @id, @resourceType, @resourceId, @containerId, @canonicalPath,
                    @title, @snippetSource, @tags, @status, @securityRiskLevel,
                    @lexicalRevisionId, @updatedAt, @searchVector
                )
                ON CONFLICT ("ResourceType", "ResourceId") DO UPDATE SET
                    "ContainerId" = EXCLUDED."ContainerId",
                    "CanonicalPath" = EXCLUDED."CanonicalPath",
                    "Title" = EXCLUDED."Title",
                    "SnippetSource" = EXCLUDED."SnippetSource",
                    "Tags" = EXCLUDED."Tags",
                    "Status" = EXCLUDED."Status",
                    "SecurityRiskLevel" = EXCLUDED."SecurityRiskLevel",
                    "LexicalRevisionId" = EXCLUDED."LexicalRevisionId",
                    "UpdatedAt" = EXCLUDED."UpdatedAt",
                    "SearchVector" = EXCLUDED."SearchVector"
                """;
        }
        else
        {
            parameters.Add(new NpgsqlParameter("expectedVersion", NpgsqlDbType.Bigint) { Value = guard.ExpectedVersion });
            if (guard.HasExpectedRevId)
                parameters.Add(new NpgsqlParameter("expectedRevId", NpgsqlDbType.Uuid) { Value = (object?)guard.ExpectedRevId ?? DBNull.Value });

            var onConflictClause = overwriteExisting
                ? """
                ON CONFLICT ("ResourceType", "ResourceId") DO UPDATE SET
                    "ContainerId" = EXCLUDED."ContainerId",
                    "CanonicalPath" = EXCLUDED."CanonicalPath",
                    "Title" = EXCLUDED."Title",
                    "SnippetSource" = EXCLUDED."SnippetSource",
                    "Tags" = EXCLUDED."Tags",
                    "Status" = EXCLUDED."Status",
                    "SecurityRiskLevel" = EXCLUDED."SecurityRiskLevel",
                    "LexicalRevisionId" = CASE
                        WHEN EXCLUDED."SecurityRiskLevel" = 'high' THEN NULL
                        WHEN EXCLUDED."LexicalRevisionId" IS NOT NULL THEN EXCLUDED."LexicalRevisionId"
                        ELSE search_documents."LexicalRevisionId"
                    END,
                    "UpdatedAt" = EXCLUDED."UpdatedAt",
                    "SearchVector" = EXCLUDED."SearchVector"
                WHERE search_documents."UpdatedAt" <= EXCLUDED."UpdatedAt"
                """
                : """
                ON CONFLICT ("ResourceType", "ResourceId") DO NOTHING
                """;

            sql = $"""
                WITH locked_src AS (
                    {guard.LockingSelectSql}
                )
                INSERT INTO search_documents (
                    "Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath",
                    "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel",
                    "LexicalRevisionId", "UpdatedAt", "SearchVector"
                )
                SELECT
                    @id, @resourceType, @resourceId, @containerId, @canonicalPath,
                    @title, @snippetSource, @tags, @status, @securityRiskLevel,
                    @lexicalRevisionId, @updatedAt, @searchVector
                FROM locked_src
                {onConflictClause}
                """;
        }

        return db.Database.ExecuteSqlRawAsync(sql, parameters.ToArray(), ct);
    }

    private sealed record SourceGuard(string LockingSelectSql, long ExpectedVersion, bool HasExpectedRevId, Guid? ExpectedRevId)
    {
        public static SourceGuard ForWorkspace(long metadataVersion) => new(
            """SELECT 1 FROM workspaces w WHERE w."Id" = @resourceId AND w."ArchivedAt" IS NULL AND w."MetadataVersion" = @expectedVersion FOR SHARE OF w""",
            metadataVersion, false, null);

        public static SourceGuard ForProject(long metadataVersion) => new(
            """
            SELECT 1 FROM projects p
            WHERE p."Id" = @resourceId
              AND p."ArchivedAt" IS NULL
              AND p."MetadataVersion" = @expectedVersion
              AND NOT EXISTS (
                  SELECT 1 FROM project_closures pc
                  JOIN projects a ON a."Id" = pc."AncestorId"
                  WHERE pc."DescendantId" = p."Id" AND pc."Depth" > 0 AND a."ArchivedAt" IS NOT NULL
              )
            FOR SHARE OF p
            """,
            metadataVersion, false, null);

        public static SourceGuard ForRequirement(long version) => new(
            """
            SELECT 1 FROM project_requirements pr
            JOIN projects p ON p."Id" = pr."ProjectId"
            WHERE pr."Id" = @resourceId
              AND pr."ProjectId" = @containerId
              AND pr."Version" = @expectedVersion
              AND p."ArchivedAt" IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM project_closures pc
                  JOIN projects a ON a."Id" = pc."AncestorId"
                  WHERE pc."DescendantId" = p."Id" AND pc."Depth" > 0 AND a."ArchivedAt" IS NOT NULL
              )
            FOR SHARE OF pr, p
            """,
            version, false, null);

        public static SourceGuard ForTask(long version) => new(
            """
            SELECT 1 FROM project_tasks pt
            JOIN projects p ON p."Id" = pt."ProjectId"
            WHERE pt."Id" = @resourceId
              AND pt."ProjectId" = @containerId
              AND pt."Version" = @expectedVersion
              AND p."ArchivedAt" IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM project_closures pc
                  JOIN projects a ON a."Id" = pc."AncestorId"
                  WHERE pc."DescendantId" = p."Id" AND pc."Depth" > 0 AND a."ArchivedAt" IS NOT NULL
              )
            FOR SHARE OF pt, p
            """,
            version, false, null);

        public static SourceGuard ForFileNode(long treeVersion, Guid? currentRevisionId) => new(
            """
            SELECT 1 FROM file_nodes fn
            JOIN workspaces w ON w."Id" = fn."WorkspaceId"
            WHERE fn."Id" = @resourceId
              AND fn."WorkspaceId" = @containerId
              AND fn."DeletedAt" IS NULL
              AND w."ArchivedAt" IS NULL
              AND fn."TreeVersion" = @expectedVersion
              AND (fn."CurrentRevisionId" IS NOT DISTINCT FROM @expectedRevId)
            FOR SHARE OF fn, w
            """,
            treeVersion, true, currentRevisionId);

        public static SourceGuard ForSite(long metadataVersion, Guid? currentReleaseId) => new(
            """
            SELECT 1 FROM sites s
            WHERE s."Id" = @resourceId
              AND s."MetadataVersion" = @expectedVersion
              AND (s."CurrentReleaseId" IS NOT DISTINCT FROM @expectedRevId)
            FOR SHARE OF s
            """,
            metadataVersion, true, currentReleaseId);
    }

    private async Task<bool> IsProjectArchivedOrMissingAsync(Guid projectId, CancellationToken ct)
    {
        var proj = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.ArchivedAt })
            .SingleOrDefaultAsync(ct);
        if (proj is null || proj.ArchivedAt is not null)
            return true;
        return await HasArchivedAncestorAsync(projectId, ct);
    }

    private Task<bool> HasArchivedAncestorAsync(Guid projectId, CancellationToken ct) =>
        db.ProjectClosures.AsNoTracking()
            .AnyAsync(c => c.DescendantId == projectId && c.Depth > 0
                && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null), ct);

    private async Task<string?> BuildProjectPathAsync(Guid projectId, CancellationToken ct)
    {
        var map = await BuildProjectPathsAsync([projectId], ct);
        return map.GetValueOrDefault(projectId);
    }

    private async Task<Dictionary<Guid, string>> BuildProjectPathsAsync(Guid[] projectIds, CancellationToken ct)
    {
        if (projectIds.Length == 0)
            return [];
        var rows = await (
            from c in db.ProjectClosures.AsNoTracking()
            join a in db.Projects.AsNoTracking() on c.AncestorId equals a.Id
            where projectIds.Contains(c.DescendantId)
            orderby c.DescendantId, c.Depth descending
            select new { c.DescendantId, a.Name, c.Depth }
        ).ToListAsync(ct);

        return rows
            .GroupBy(r => r.DescendantId)
            .ToDictionary(
                g => g.Key,
                g => string.Join(" / ", g.OrderByDescending(x => x.Depth).Select(x => x.Name)));
    }

    private async Task<string?> ResolveActiveFilePathAsync(Guid workspaceId, Guid nodeId, CancellationToken ct)
    {
        var map = await ResolveActiveFilePathsAsync(workspaceId, [nodeId], ct);
        return map.GetValueOrDefault(nodeId);
    }

    private async Task<Dictionary<Guid, string>> ResolveActiveFilePathsAsync(
        Guid workspaceId,
        Guid[] nodeIds,
        CancellationToken ct)
    {
        if (nodeIds.Length == 0)
            return [];

        var rows = await db.Database.SqlQuery<FilePathRow>($"""
            WITH RECURSIVE tree AS (
                SELECT "Id", "ParentId", "Name", "DeletedAt", ''::text AS "Path"
                FROM file_nodes
                WHERE "WorkspaceId" = {workspaceId}
                  AND "ParentId" IS NULL
                  AND "DeletedAt" IS NULL
                UNION ALL
                SELECT c."Id", c."ParentId", c."Name", c."DeletedAt",
                    CASE WHEN t."Path" = '' THEN c."Name" ELSE t."Path" || '/' || c."Name" END AS "Path"
                FROM file_nodes c
                JOIN tree t ON c."ParentId" = t."Id"
                WHERE c."DeletedAt" IS NULL
                  AND c."WorkspaceId" = {workspaceId}
            )
            SELECT "Id", "Path"
            FROM tree
            WHERE "Id" = ANY({nodeIds})
            """).ToListAsync(ct);

        return rows.ToDictionary(r => r.Id, r => r.Path);
    }

    private async Task<List<string>> LoadRecentTaskNotesAsync(
        Guid taskId, int limit, long? excludeEventVersion, CancellationToken ct)
    {
        if (limit <= 0)
            return [];
        var query = db.ProjectTaskEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId && e.Kind == "progress" && e.Note != null && e.Note != "");
        if (excludeEventVersion.HasValue)
            query = query.Where(e => e.Version != excludeEventVersion.Value);
        var rawEvents = await query
            .OrderByDescending(e => e.Version)
            .Take(limit)
            .Select(e => new { e.Note, e.NoteFormat })
            .ToListAsync(ct);

        var result = new List<string>(rawEvents.Count);
        foreach (var item in rawEvents)
        {
            var plain = TaskContentPlainText.ExtractPlainText(item.Note, item.NoteFormat, MaxTaskContentChars);
            if (plain.Length > 0)
                result.Add(plain);
        }
        return result;
    }

    private async Task<Dictionary<Guid, List<string>>> LoadRecentTaskNotesMapAsync(Guid[] taskIds, CancellationToken ct)
    {
        if (taskIds.Length == 0)
            return [];
        var rows = await db.Database.SqlQuery<TaskNoteRow>($"""
            SELECT "TaskId", "Note", "NoteFormat"
            FROM (
                SELECT "TaskId", "Note", "NoteFormat",
                    row_number() OVER (PARTITION BY "TaskId" ORDER BY "Version" DESC) AS rn
                FROM project_task_events
                WHERE "TaskId" = ANY({taskIds})
                  AND "Kind" = 'progress'
                  AND "Note" IS NOT NULL
                  AND btrim("Note") <> ''
            ) ranked
            WHERE rn <= {MaxTaskNotesCount}
            ORDER BY "TaskId", rn ASC
            """).ToListAsync(ct);

        var map = new Dictionary<Guid, List<string>>();
        foreach (var row in rows)
        {
            var plain = TaskContentPlainText.ExtractPlainText(row.Note, row.NoteFormat, MaxTaskContentChars);
            if (plain.Length == 0)
                continue;
            if (!map.TryGetValue(row.TaskId, out var list))
            {
                list = [];
                map[row.TaskId] = list;
            }
            list.Add(plain);
        }
        return map;
    }

    private async Task<Dictionary<Guid, string[]>> LoadTaskTagsMapAsync(Guid[] taskIds, CancellationToken ct)
    {
        if (taskIds.Length == 0)
            return [];
        var rows = await db.TaskTags.AsNoTracking()
            .Where(t => taskIds.Contains(t.TaskId))
            .OrderBy(t => t.TaskId).ThenBy(t => t.SortOrder).ThenBy(t => t.TagKey)
            .Select(t => new { t.TaskId, t.Tag })
            .ToListAsync(ct);
        return rows
            .GroupBy(r => r.TaskId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Tag).ToArray());
    }

    private static string CombineTaskContent(string plainDesc, IReadOnlyList<string> recentNotes, int maxChars)
    {
        if (recentNotes.Count == 0)
            return TruncateSurrogateSafe(plainDesc, maxChars);

        var remaining = maxChars;
        var parts = new List<string>(recentNotes.Count + 1);
        if (plainDesc.Length > 0)
        {
            var slice = TruncateSurrogateSafe(plainDesc, remaining);
            parts.Add(slice);
            remaining -= slice.Length;
        }
        foreach (var note in recentNotes)
        {
            if (remaining <= 1)
                break;
            if (string.IsNullOrWhiteSpace(note))
                continue;
            if (parts.Count > 0)
                remaining--; // space separator
            var slice = TruncateSurrogateSafe(note, remaining);
            if (slice.Length == 0)
                break;
            parts.Add(slice);
            remaining -= slice.Length;
        }
        return string.Join(' ', parts);
    }

    private static string[] ParseRequirementTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
            return [];
        try
        {
            return JsonSerializer.Deserialize<string[]>(tagsJson, JsonSerializerOptions.Web) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string[] MergeDistinctTags(string[] humanTags, string[] generatedTags)
    {
        if (humanTags.Length == 0 && generatedTags.Length == 0)
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(humanTags.Length + generatedTags.Length);
        foreach (var t in humanTags)
            if (!string.IsNullOrWhiteSpace(t) && seen.Add(t.Trim()))
                result.Add(t.Trim());
        foreach (var t in generatedTags)
            if (!string.IsNullOrWhiteSpace(t) && seen.Add(t.Trim()))
                result.Add(t.Trim());
        return result.ToArray();
    }

    private static string? CombineNonEmpty(string? a, string? b)
    {
        var hasA = !string.IsNullOrWhiteSpace(a);
        var hasB = !string.IsNullOrWhiteSpace(b);
        if (hasA && hasB) return $"{a!.Trim()} {b!.Trim()}";
        if (hasA) return a!.Trim();
        if (hasB) return b!.Trim();
        return null;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return string.Empty;
    }

    internal static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var span = text.AsSpan();
        var buffer = new char[text.Length];
        var len = 0;
        var pendingSpace = false;
        foreach (var ch in span)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (len > 0)
                    pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                buffer[len++] = ' ';
                pendingSpace = false;
            }
            buffer[len++] = ch;
        }
        return len == 0 ? string.Empty : new string(buffer, 0, len);
    }

    internal static string TruncateSurrogateSafe(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0)
            return string.Empty;
        if (value.Length <= maxLength)
            return value;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return cut <= 0 ? string.Empty : value[..cut];
    }

    private sealed class FileSubtreeRow
    {
        public Guid Id { get; set; }
    }

    private sealed class FilePathRow
    {
        public Guid Id { get; set; }
        public string Path { get; set; } = string.Empty;
    }

    private sealed class TaskNoteRow
    {
        public Guid TaskId { get; set; }
        public string Note { get; set; } = string.Empty;
        public string NoteFormat { get; set; } = "markdown";
    }
}

/// <summary>
/// Non-blocking startup background worker that idempotently backfills missing entities
/// into <c>search_documents</c> in bounded batches while yielding to <see cref="WriteFreeze"/>
/// and never overwriting concurrent live updates.
/// </summary>
public sealed class SearchDocumentBackfillWorker(
    IServiceScopeFactory scopes,
    ILogger<SearchDocumentBackfillWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<SearchDocumentWriter>();
                var result = await writer.BackfillAsync(
                    SearchDocumentWriter.DefaultBackfillBatchSize,
                    overwriteExisting: false,
                    stoppingToken);
                if (!result.PausedForFreeze)
                {
                    if (result.ProcessedCount > 0)
                        logger.LogInformation("Search documents backfill completed ({Count} rows).", result.ProcessedCount);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Search documents backfill pass failed; retrying shortly.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
