using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record ReferenceChanges(Guid[] Added, Guid[] Removed);

public sealed class TaskReferenceResolver(CairnDbContext db, ProjectAccessService access,
    CanonicalUrlBuilder? urls = null)
{
    public static object NormalizeForIntent(JsonElement? references) => ReferencePatch.Parse(references);

    public async Task<ReferenceChanges> ApplyAsync(Guid projectId, Guid taskId, long version, Guid actorId,
        JsonElement? references, CancellationToken ct)
    {
        var patch = ReferencePatch.Parse(references);
        if (patch.Add.Length == 0 && patch.Remove.Length == 0) return new([], []);

        await TaskReleaseReferences.ValidateAsync(db, access, projectId, actorId,
            patch.Add.Where(x => x.Kind == "release").ToArray(), ct);
        var documents = await ResolveDocumentsAsync(patch.Add.Where(x => x.Kind == "document")
            .Select(x => (x.WorkspaceId!.Value, x.NodeId!.Value)), actorId, ct);
        if (documents.Values.Any(file => !file.CanRead || file.Name == null)) throw NotFound("nodeId");

        var active = await db.TaskReferences.Where(x => x.ProjectId == projectId && x.TaskId == taskId
            && x.RemovedVersion == null).ToListAsync(ct);
        var byId = active.ToDictionary(x => x.Id);
        if (patch.Remove.Any(id => !byId.ContainsKey(id))) throw NotFound("references.remove");
        var byIdentity = active.ToDictionary(x => (x.Kind, x.IdentityKey));
        var additions = patch.Add.ToDictionary(x => (x.Kind, IdentityKey: x.IdentityKey()));
        // Removing and adding the same identity in one command leaves the existing reference and its ID intact.
        var removed = patch.Remove.Where(id => !additions.ContainsKey((byId[id].Kind, byId[id].IdentityKey))).ToArray();
        var added = additions.Where(pair => !byIdentity.ContainsKey(pair.Key)).Select(pair =>
        {
            var input = pair.Value;
            return new TaskReference
            {
                ProjectId = projectId, TaskId = taskId, AddedVersion = version, Kind = input.Kind,
                IdentityKey = pair.Key.IdentityKey, WorkspaceId = input.WorkspaceId, NodeId = input.NodeId,
                RepositoryUrl = input.RepositoryUrl, CommitSha = input.Commit, RepoPath = input.Path,
                LineStart = input.LineStart, LineEnd = input.LineEnd, Permalink = input.Permalink,
                ReleaseId = input.ReleaseId, ResultId = input.ResultId
            };
        }).ToArray();
        if (active.Count - removed.Length + added.Length > ReferencePatch.Limit)
            throw TaskReferenceInput.Invalid("references");

        foreach (var id in removed) byId[id].RemovedVersion = version;
        db.TaskReferences.AddRange(added);
        return new(added.Select(x => x.Id).ToArray(), removed);
    }

    public async Task<Dictionary<Guid, object>> ProjectAsync(IReadOnlyCollection<Guid> referenceIds,
        Guid viewerId, CancellationToken ct)
    {
        if (referenceIds.Count == 0) return [];
        var rows = await db.TaskReferences.AsNoTracking().Where(x => referenceIds.Contains(x.Id)).ToListAsync(ct);
        var documents = await ResolveDocumentsAsync(rows.Where(x => x.Kind == "document")
            .Select(x => (x.WorkspaceId!.Value, x.NodeId!.Value)), viewerId, ct);
        var releases = await TaskReleaseReferences.ProjectAsync(db, access, viewerId,
            rows.Where(x => x.Kind == "release").Select(x => x.Id).ToArray(), urls?.Origin ?? "", ct);
        var result = new Dictionary<Guid, object>();
        foreach (var row in rows)
        {
            var referenceId = row.Id;
            var kind = row.Kind;
            if (kind == "git")
            {
                result[referenceId] = new { referenceId, kind, accessible = true, repositoryUrl = row.RepositoryUrl,
                    commit = row.CommitSha, path = row.RepoPath, lineStart = row.LineStart, lineEnd = row.LineEnd,
                    permalink = row.Permalink };
            }
            else if (kind == "document")
            {
                var file = documents[(row.WorkspaceId!.Value, row.NodeId!.Value)];
                result[referenceId] = file.Name != null && file.CanRead
                    ? new { referenceId, kind, accessible = true, workspaceId = file.WorkspaceId, nodeId = file.NodeId,
                        name = file.Name, webUrl = (urls?.Origin ?? "") + $"/knowledge/{file.WorkspaceId}/file/{file.NodeId}" }
                    : new { referenceId, kind, accessible = false, reason = file.WorkspaceOwned ? "unavailable" : "restricted",
                        label = file.WorkspaceOwned ? "关联文档不可用" : "无权访问该文档" };
            }
            else
            {
                result[referenceId] = releases.TryGetValue(referenceId, out var release) ? release :
                    new { referenceId, kind, accessible = false, reason = "restricted", label = "无权访问该发布记录" };
            }
        }
        return result;
    }

    internal async Task<Dictionary<(Guid, Guid), DocumentAccess>> ResolveDocumentsAsync(
        IEnumerable<(Guid WorkspaceId, Guid NodeId)> candidates, Guid actor, CancellationToken ct)
    {
        var requested = candidates.Distinct().ToArray();
        if (requested.Length == 0) return [];
        var workspaces = requested.Select(item => item.WorkspaceId).ToArray();
        var nodes = requested.Select(item => item.NodeId).ToArray();
        var rows = await db.Database.SqlQuery<DocumentAccess>($"""
            WITH RECURSIVE requested AS (
                SELECT DISTINCT ws, node FROM unnest({workspaces}, {nodes}) AS r(ws, node)
            ), chain AS (
                SELECT r.ws, r.node, f."Name", f."ParentId", 1 AS depth
                FROM requested r
                JOIN workspaces w ON w."Id" = r.ws AND w."OwnerUserId" = {actor} AND w."ArchivedAt" IS NULL
                JOIN file_nodes f ON f."Id" = r.node AND f."WorkspaceId" = r.ws
                WHERE f."Kind" IN (1, 2) AND f."DeletedAt" IS NULL
                UNION ALL
                SELECT c.ws, c.node, c."Name", p."ParentId", c.depth + 1
                FROM chain c
                JOIN file_nodes p ON p."Id" = c."ParentId" AND p."WorkspaceId" = c.ws
                WHERE p."DeletedAt" IS NULL AND c.depth < {FileTreeService.MaximumAncestorNodes}
            )
            SELECT r.ws AS "WorkspaceId", r.node AS "NodeId", c.node IS NOT NULL AS "CanRead", c."Name",
                EXISTS (SELECT 1 FROM workspaces ow WHERE ow."Id" = r.ws AND ow."OwnerUserId" = {actor}) AS "WorkspaceOwned"
            FROM requested r LEFT JOIN chain c ON c.ws = r.ws AND c.node = r.node AND c."ParentId" IS NULL
            """).ToListAsync(ct);
        return rows.ToDictionary(row => (row.WorkspaceId, row.NodeId));
    }

    internal sealed record DocumentAccess(Guid WorkspaceId, Guid NodeId, bool CanRead, string? Name, bool WorkspaceOwned = false);
    private static TrackingException NotFound(string field) => new(404, "not_found", field);
}
