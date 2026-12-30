using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.AgentInstructions;

public sealed class ResourceAgentInstructionService(CairnDbContext db, WorkspaceAccessService workspaces,
    ProjectAccessService projects, SiteAccessService sites, TimeProvider clock, NpgsqlDataSource? dataSource = null)
{
    private const int MaxInheritedRunes = 60_000;
    private const int MaxAncestorDepth = 16;

    public async Task<AgentInstructionDocument> GetAsync(string kind, Guid id, Guid? actorId, bool browser, CancellationToken ct) =>
        await GetVisibleAsync(kind, id, actorId, browser, ct)
        ?? throw new TrackingException(actorId is null ? 401 : 404, actorId is null ? "unauthorized" : "not_found");

    internal async Task<AgentInstructionDocument?> GetVisibleAsync(string kind, Guid id, Guid? actorId, bool browser, CancellationToken ct)
    {
        if (actorId is not { } actor) return null;
        if (db.Database.CurrentTransaction is not null)
        {
            // Nested inside a caller transaction (for example a confirmation commit): use the
            // same chain lock plan without opening or committing a new transaction. Contention or
            // a stale snapshot propagates as the retryable stale-snapshot exception so the outer
            // SerializableRetry aborts the whole transaction and retries with a fresh snapshot;
            // it is never converted into a 503 that would keep the stale context alive.
            await AgentRuleChainLocks.LockAsync(db, [(kind, id)], exclusive: false, abortOnWait: true, ct, dataSource);
            var nestedTarget = await FindTargetAsync(kind, id, actor, browser, ct);
            if (nestedTarget is null) return null;
            var nestedRow = await RulesFor(kind, id).AsNoTracking().SingleOrDefaultAsync(ct);
            return await BuildDocumentAsync(nestedTarget, nestedRow, actor, ct);
        }
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            try
            {
                // Take the shared chain locks before reading any rule/resource row. The helper
                // locks target + all ancestors (including missing ancestor advisory keys) in the
                // same ascending (kind, id) order as Set and re-checks the ancestor set after.
                await AgentRuleChainLocks.LockAsync(db, [(kind, id)], exclusive: false, ct, dataSource);
                var target = await FindTargetAsync(kind, id, actor, browser, ct);
                if (target is null)
                {
                    await transaction.RollbackAsync(ct);
                    return null;
                }
                var row = await RulesFor(kind, id).AsNoTracking().SingleOrDefaultAsync(ct);
                var document = await BuildDocumentAsync(target, row, actor, ct);
                await transaction.CommitAsync(ct);
                return document;
            }
            catch (AgentRuleLockSnapshotStaleException)
            {
                db.ChangeTracker.Clear();
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception failure) when (SerializableRetry.IsSerializationFailure(failure))
            {
                db.ChangeTracker.Clear();
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }
        throw new TrackingException(503, "temporarily_unavailable");
    }

    public async Task<AgentInstructionDocument> SetAsync(string kind, Guid id, Guid actor, bool browser, string? rawContent,
        string? ifMatch, CancellationToken ct, Func<CancellationToken, Task>? guard = null,
        Func<AgentInstructionDocument, CancellationToken, Task>? recordResult = null)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
        try
        {
            return await SerializableRetry.ExecuteAsync(db, async (transaction, token) =>
            {
                if (guard is not null) await guard(token);
                // Acquire the exclusive chain locks before reading/mutating rule rows; the same
                // ordered advisory + resource/rule row plan used by readers prevents lock-order
                // reversal between a first-ancestor insert and an in-flight rule read.
                await AgentRuleChainLocks.LockAsync(db, [(kind, id)], exclusive: true, abortOnWait: true, token, dataSource);
                var target = await RequireEditorAsync(kind, id, actor, browser, token);
                var content = AgentInstructionTextValidator.Validate(rawContent, allowEmpty: true);
                var expected = ParseTag(id, ifMatch);
                var query = RulesFor(kind, id);
                var row = await query.AsNoTracking().SingleOrDefaultAsync(token);
                var current = row?.Version ?? 0;
                if (current != expected) throw Conflict(id, current);

                var changed = !string.Equals(row?.Content ?? string.Empty, content, StringComparison.Ordinal);
                // Capture the real pre-image and pre-chain inside the exclusive chain lock before
                // mutating anything. Callers must never infer previous version/chain by subtraction.
                var preVersion = row?.Version ?? 0;
                var prePresent = row is not null;
                var preChain = await ChainProofAsync(target, row, token);
                if (changed)
                {
                    var now = clock.GetUtcNow();
                    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
                    if (row is null)
                    {
                        row = new ResourceAgentInstruction
                        {
                            ResourceKind = kind,
                            WorkspaceId = kind == AgentResourceKind.Workspace ? id : null,
                            ProjectId = kind == AgentResourceKind.Project ? id : null,
                            SiteId = kind == AgentResourceKind.Site ? id : null,
                            Content = content, ContentSha256 = hash, UpdatedByUserId = actor,
                            CreatedAt = now, UpdatedAt = now
                        };
                        db.ResourceAgentInstructions.Add(row);
                        await db.SaveChangesAsync(token);
                    }
                    else
                    {
                        var updated = await query.Where(item => item.Version == expected)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(item => item.Content, content)
                                .SetProperty(item => item.ContentSha256, hash)
                                .SetProperty(item => item.UpdatedByUserId, actor)
                                .SetProperty(item => item.UpdatedAt, now)
                                .SetProperty(item => item.Version, item => item.Version + 1), token);
                        if (updated == 0) throw new DbUpdateConcurrencyException();
                        row.Content = content;
                        row.ContentSha256 = hash;
                        row.Version++;
                        row.UpdatedAt = now;
                        row.UpdatedByUserId = actor;
                    }
                }

                var result = (await BuildDocumentAsync(target, row, actor, token)) with
                {
                    Changed = changed,
                    PreviousVersion = preVersion,
                    PreviousTargetRulePresent = prePresent,
                    PreviousChainHash = preChain.Hash,
                    PreviousAncestryDigest = preChain.AncestryDigest
                };
                if (recordResult is not null) await recordResult(result, token);
                await SerializableRetry.CommitAsync(transaction, token);
                return result;
            }, ct);
        }
        catch (DbUpdateException failure) when (failure is DbUpdateConcurrencyException
            || failure.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "ux_resource_agent_instructions_workspace" or "ux_resource_agent_instructions_project"
                    or "ux_resource_agent_instructions_site"
            })
        {
            db.ChangeTracker.Clear();
            await RequireEditorAsync(kind, id, actor, browser, ct);
            var current = await RulesFor(kind, id).Select(item => item.Version).SingleOrDefaultAsync(ct);
            throw Conflict(id, current);
        }
        catch (AgentRuleLockSnapshotStaleException)
        {
            db.ChangeTracker.Clear();
        }
        catch (Exception failure) when (SerializableRetry.IsSerializationFailure(failure))
        {
            throw new TrackingException(503, "temporarily_unavailable");
        }
        }
        throw new TrackingException(503, "temporarily_unavailable");
    }

    internal Task<Dictionary<Guid, AgentInstructionSummary>> SummariesAsync(string kind, Guid[] ids, Guid actor, bool browser,
        CancellationToken ct)
    {
        if (ids.Length == 0) return Task.FromResult<Dictionary<Guid, AgentInstructionSummary>>([]);
        var allowed = kind switch
        {
            AgentResourceKind.Workspace => WorkspaceAccessService.ReadableBy(db, actor)
                .Select(item => item.Id),
            AgentResourceKind.Site => SiteAccessService.ReadableBy(db, actor)
                .Select(item => item.Id),
            AgentResourceKind.Project => projects.ProjectsFor(actor).Select(item => item.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var rows = db.ResourceAgentInstructions.Where(item => item.ResourceKind == kind)
            .Select(item => new
            {
                Id = kind == AgentResourceKind.Workspace ? item.WorkspaceId
                    : kind == AgentResourceKind.Project ? item.ProjectId : item.SiteId,
                UpdatedAt = (DateTimeOffset?)item.UpdatedAt,
                HasContent = (bool?)(item.Content != "")
            });
        var summaries = from id in allowed
                        where ids.Contains(id)
                        join row in rows on (Guid?)id equals row.Id into matched
                        from row in matched.DefaultIfEmpty()
                        select new { Id = id, HasContent = row.HasContent ?? false, row.UpdatedAt };
        return summaries.ToDictionaryAsync(item => item.Id,
            item => new AgentInstructionSummary(item.HasContent, item.UpdatedAt), ct);
    }

    internal Task<Guid[]> ProjectsWithInheritedRulesAsync(Guid[] projectIds, Guid actor, CancellationToken ct) =>
        AncestorRules(actor).Where(item => projectIds.Contains(item.DescendantId))
            .Select(item => item.DescendantId).Distinct().ToArrayAsync(ct);

    private async Task<Target?> FindTargetAsync(string kind, Guid id, Guid actor, bool browser, CancellationToken ct)
    {
        switch (kind)
        {
            case AgentResourceKind.Workspace:
                var (workspace, workspaceRole) = await workspaces.ResolveAsync(id, actor, ct);
                if (workspace is not null && workspaceRole >= WorkspaceRole.ReadOnly)
                    return new(kind, id, workspace.Name, workspaceRole, false);
                break;
            case AgentResourceKind.Site:
                var (site, siteRole) = await sites.ResolveAsync(id, actor, ct, includePublic: false);
                if (site is not null && siteRole >= WorkspaceRole.ReadOnly)
                    return new(kind, id, site.Title, siteRole, false);
                break;
            case AgentResourceKind.Project:
                var project = await projects.ProjectsOwnedBy(actor).Where(item => item.Id == id)
                    .Select(item => new
                    {
                        item.Name,
                        Role = WorkspaceRole.Owner,
                        Archived = item.ArchivedAt != null || db.ProjectClosures.Any(path => path.DescendantId == item.Id
                            && db.Projects.Any(parent => parent.Id == path.AncestorId && parent.ArchivedAt != null))
                    }).SingleOrDefaultAsync(ct);
                if (project is not null && project.Role >= WorkspaceRole.ReadOnly)
                    return new(kind, id, project.Name, project.Role, project.Archived);
                break;
            default:
                throw new TrackingException(422, "validation_error", "resourceKind");
        }
        return null;
    }

    private async Task<Target> RequireEditorAsync(string kind, Guid id, Guid actor, bool browser, CancellationToken ct)
    {
        var target = await FindTargetAsync(kind, id, actor, browser, ct) ?? throw new TrackingException(404, "not_found");
        if (target.Archived) throw new TrackingException(409, "project_archived");
        if (target.Role < WorkspaceRole.Admin) throw new TrackingException(403, "forbidden", message: "仅所有者可编辑 Agent 规则。");
        return target;
    }

    private IQueryable<ResourceAgentInstruction> RulesFor(string kind, Guid id) => kind switch
    {
        AgentResourceKind.Workspace => db.ResourceAgentInstructions.Where(item => item.WorkspaceId == id),
        AgentResourceKind.Project => db.ResourceAgentInstructions.Where(item => item.ProjectId == id),
        AgentResourceKind.Site => db.ResourceAgentInstructions.Where(item => item.SiteId == id),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private IQueryable<AncestorRule> AncestorRules(Guid actor) =>
        from path in db.ProjectClosures.AsNoTracking()
        join project in projects.ProjectsFor(actor) on path.AncestorId equals project.Id
        join rule in db.ResourceAgentInstructions.AsNoTracking() on project.Id equals rule.ProjectId
        where path.Depth > 0 && path.Depth <= MaxAncestorDepth && rule.Content != ""
        select new AncestorRule
        {
            DescendantId = path.DescendantId,
            Depth = path.Depth,
            ProjectId = project.Id,
            ProjectName = project.Name,
            Rule = rule
        };

    private async Task<AgentInstructionDocument> BuildDocumentAsync(Target target, ResourceAgentInstruction? row, Guid actor,
        CancellationToken ct)
    {
        var people = db.Owners.WithDisplayNames();
        var updatedBy = row is null ? null : await people.Where(item => item.Id == row.UpdatedByUserId)
            .Select(item => item.DisplayName).SingleOrDefaultAsync(ct);
        List<AgentInstructionAncestor> inherited = [];
        List<TruncatedAgentInstructionAncestor> truncated = [];
        if (target.Kind == AgentResourceKind.Project)
        {
            var rules = await AncestorRules(actor).Where(item => item.DescendantId == target.Id)
                .OrderBy(item => item.Depth)
                .Select(item => new
                {
                    item.ProjectId, item.ProjectName, item.Depth, item.Rule.Content, item.Rule.Version, item.Rule.UpdatedAt,
                    UpdatedBy = people.Where(person => person.Id == item.Rule.UpdatedByUserId)
                        .Select(person => person.DisplayName).FirstOrDefault()
                }).ToListAsync(ct);
            var remaining = MaxInheritedRunes;
            foreach (var rule in rules)
            {
                var length = rule.Content.EnumerateRunes().Count();
                if (length > remaining)
                {
                    remaining = 0;
                    truncated.Add(new(rule.ProjectId, rule.ProjectName, rule.Depth, rule.Version, length));
                }
                else
                {
                    remaining -= length;
                    inherited.Add(new(rule.ProjectId, rule.ProjectName, rule.Depth, rule.Content, rule.Version, rule.UpdatedAt, rule.UpdatedBy));
                }
            }
            inherited.Reverse();
        }
        var version = row?.Version ?? 0;
        var content = row?.Content ?? string.Empty;
        var chain = await ChainProofAsync(target, row, ct);
        return new(target.Kind, target.Id, target.Name, "开发流程与维护规则", "markdown", content, content.Length != 0,
            version, Tag(target.Id, version), row?.UpdatedAt, row?.UpdatedByUserId, updatedBy,
            !target.Archived && target.Role >= WorkspaceRole.Admin, [.. inherited], [.. truncated])
        {
            ChainHash = chain.Hash,
            TargetRulePresent = row is not null,
            ChainComplete = chain.Complete && truncated.Count == 0,
            ResourceVersion = chain.ResourceVersion,
            AncestryDigest = chain.AncestryDigest
        };
    }

    /// <summary>
    /// Builds the authoritative chain digest for one resource: an ancestry digest over the target
    /// resource's metadata version and every ancestor project's metadata version and rule row, and
    /// a full chain digest combining that ancestry digest with the target's own rule row (or an
    /// explicit absence marker). It is computed only from server rows inside the same transaction
    /// that holds the chain locks.
    /// </summary>
    private async Task<ChainProof> ChainProofAsync(Target target, ResourceAgentInstruction? row, CancellationToken ct)
    {
        var resourceVersion = target.Kind switch
        {
            AgentResourceKind.Workspace => await db.Workspaces.AsNoTracking().Where(item => item.Id == target.Id)
                .Select(item => item.MetadataVersion).SingleOrDefaultAsync(ct),
            AgentResourceKind.Site => await db.Sites.AsNoTracking().Where(item => item.Id == target.Id)
                .Select(item => item.MetadataVersion).SingleOrDefaultAsync(ct),
            _ => await db.Projects.AsNoTracking().Where(item => item.Id == target.Id)
                .Select(item => item.MetadataVersion).SingleOrDefaultAsync(ct)
        };
        var ancestry = new StringBuilder();
        ancestry.Append("v1|").Append(target.Kind).Append(':').Append(target.Id.ToString("D"))
            .Append('|').Append(resourceVersion.ToString(CultureInfo.InvariantCulture));
        var complete = true;
        if (target.Kind == AgentResourceKind.Project)
        {
            var paths = await db.ProjectClosures.AsNoTracking()
                .Where(item => item.DescendantId == target.Id && item.Depth > 0)
                .Select(item => new { item.AncestorId, item.Depth }).ToListAsync(ct);
            if (paths.Any(item => item.Depth > MaxAncestorDepth)) complete = false;
            var ancestors = paths.Where(item => item.Depth <= MaxAncestorDepth)
                .GroupBy(item => (item.AncestorId, item.Depth)).Select(group => group.First()).ToArray();
            var ids = ancestors.Select(item => item.AncestorId).Distinct().OrderBy(id => id).ToArray();
            var projects = await db.Projects.AsNoTracking().Where(item => ids.Contains(item.Id))
                .Select(item => new { item.Id, item.MetadataVersion }).ToDictionaryAsync(item => item.Id, ct);
            var rules = await db.ResourceAgentInstructions.AsNoTracking()
                .Where(item => item.ResourceKind == AgentResourceKind.Project && item.ProjectId != null
                    && ids.Contains(item.ProjectId.Value))
                .Select(item => new { item.ProjectId, item.Version, item.ContentSha256 })
                .ToDictionaryAsync(item => item.ProjectId!.Value, ct);
            foreach (var ancestor in ancestors.OrderBy(item => item.Depth).ThenBy(item => item.AncestorId))
            {
                // A visible ancestor with no project row or an unreadable path member means the
                // chain cannot be proven complete.
                if (!projects.TryGetValue(ancestor.AncestorId, out var project))
                {
                    complete = false;
                    ancestry.Append("|a:").Append(ancestor.AncestorId.ToString("D"))
                        .Append(':').Append(ancestor.Depth.ToString(CultureInfo.InvariantCulture)).Append(":missing");
                    continue;
                }
                ancestry.Append("|a:").Append(ancestor.AncestorId.ToString("D"))
                    .Append(':').Append(ancestor.Depth.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(project.MetadataVersion.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(rules.TryGetValue(ancestor.AncestorId, out var rule)
                        ? $"{rule.Version.ToString(CultureInfo.InvariantCulture)}:{rule.ContentSha256}"
                        : "absent");
            }
        }
        var ancestryDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ancestry.ToString())));
        var chain = new StringBuilder();
        chain.Append("v2|").Append(target.Kind).Append(':').Append(target.Id.ToString("D"))
            .Append('|').Append(resourceVersion.ToString(CultureInfo.InvariantCulture))
            .Append("|anc:").Append(ancestryDigest)
            .Append("|self:").Append(row is null ? "absent" : RuleDigest(row));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chain.ToString())));
        return new ChainProof(hash, ancestryDigest, complete, resourceVersion);
    }

    private static string RuleDigest(ResourceAgentInstruction row) =>
        $"{row.Version.ToString(CultureInfo.InvariantCulture)}:{row.ContentSha256}";

    private static string Tag(Guid id, long version) => FormattableString.Invariant($"\"ai-{id:D}-{version}\"");

    private static long ParseTag(Guid id, string? input)
    {
        if (string.IsNullOrEmpty(input)) throw new TrackingException(428, "if_match_required", "ifMatch");
        var prefix = $"\"ai-{id:D}-";
        if (!input.StartsWith(prefix, StringComparison.Ordinal) || !input.EndsWith('"')
            || input.Length <= prefix.Length + 1
            || !long.TryParse(input.AsSpan(prefix.Length, input.Length - prefix.Length - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var version) || input != Tag(id, version))
            throw new TrackingException(400, "invalid_if_match", "ifMatch");
        return version;
    }

    private static TrackingException Conflict(Guid id, long current) =>
        new(412, "version_conflict", details: new AgentInstructionConflict(current, Tag(id, current)));

    private sealed record ChainProof(string Hash, string AncestryDigest, bool Complete, long ResourceVersion);
    private sealed record Target(string Kind, Guid Id, string Name, WorkspaceRole Role, bool Archived);
    private sealed class AncestorRule
    {
        public Guid DescendantId { get; init; }
        public int Depth { get; init; }
        public Guid ProjectId { get; init; }
        public required string ProjectName { get; init; }
        public required ResourceAgentInstruction Rule { get; init; }
    }
}

internal sealed record AgentInstructionConflict(long CurrentVersion, string CurrentEtag);
