using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Npgsql;

namespace Cairn.Server.AgentInstructions;

/// <summary>Raised when the ancestor set observed before waiting for a lock no longer matches.</summary>
internal sealed class AgentRuleLockSnapshotStaleException : Exception;

/// <summary>
/// Shared deterministic lock plan for resource Agent rules. Every caller builds one union of
/// target/ancestor advisory keys and resource/rule rows, takes the strongest required mode
/// (exclusive when any mutated target covers the chain) in ascending (kind, id) order, and then
/// validates fresh ancestry/depth. On an established serializable snapshot a wait or NOWAIT
/// contention aborts the whole outer transaction so the caller can retry it cleanly instead of
/// re-querying the stale snapshot.
/// </summary>
internal static class AgentRuleChainLocks
{
    internal const int MaxAncestorDepth = 16;
    // Chains already fenced against fresh committed state in this transaction. Subsequent calls in
    // the same transaction hold the deterministic locks continuously, so only this transaction's
    // own legitimate mutations can change the snapshot afterwards; re-checking those would turn
    // the transaction's own uncommitted writes into false stale conflicts.
    private static readonly ConditionalWeakTable<IDbContextTransaction, HashSet<string>> VerifiedChains = new();

    /// <summary>
    /// Extracts the exact rule chain mutated by a frozen/direct <c>resource_agent_instructions_set</c>
    /// call so confirmations and delegated writes can include it in the one lock union with the
    /// strongest exclusive mode before any shared dependency rule lock is taken.
    /// </summary>
    internal static bool TryExclusiveRuleTarget(string? tool, JsonElement arguments,
        out (string Kind, Guid Id) target)
    {
        target = default;
        if (tool != "resource_agent_instructions_set" || arguments.ValueKind != JsonValueKind.Object)
            return false;
        if (!arguments.TryGetProperty("resourceKind", out var kindValue)
            || kindValue.ValueKind != JsonValueKind.String
            || kindValue.GetString() is not ("workspace" or "project" or "site")
            || !arguments.TryGetProperty("resourceId", out var idValue)
            || idValue.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idValue.GetString(), out var id) || id == Guid.Empty)
            return false;
        target = (kindValue.GetString()!, id);
        return true;
    }

    internal static Task LockAsync(CairnDbContext db, IEnumerable<(string Kind, Guid Id)> resources,
        bool exclusive, CancellationToken ct, NpgsqlDataSource? dataSource = null) =>
        LockAsync(db, resources, exclusive, abortOnWait: false, ct, dataSource);

    internal static Task LockAsync(CairnDbContext db, IEnumerable<(string Kind, Guid Id)> resources,
        bool exclusive, bool abortOnWait, CancellationToken ct, NpgsqlDataSource? dataSource = null) =>
        LockUnionAsync(db, resources.Select(item => (item.Kind, item.Id, Exclusive: exclusive)), abortOnWait, ct, dataSource);

    internal static async Task LockUnionAsync(CairnDbContext db,
        IEnumerable<(string Kind, Guid Id, bool Exclusive)> resources, bool abortOnWait, CancellationToken ct,
        NpgsqlDataSource? dataSource = null)
    {
        var requested = resources
            .Where(item => item.Id != Guid.Empty
                && item.Kind is AgentResourceKind.Workspace or AgentResourceKind.Project or AgentResourceKind.Site)
            .GroupBy(item => (item.Kind, item.Id))
            .Select(group => (group.Key.Kind, group.Key.Id, Exclusive: group.Any(item => item.Exclusive)))
            .OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id)
            .ToArray();
        if (requested.Length == 0) return;
        var before = new Dictionary<(string Kind, Guid Id), (Guid Id, int Depth)[]>();
        var modes = new Dictionary<(string Kind, Guid Id), bool>();
        foreach (var resource in requested)
        {
            var ancestors = await AncestorsAsync(db, resource.Kind, resource.Id, ct);
            before[(resource.Kind, resource.Id)] = ancestors;
            modes[(resource.Kind, resource.Id)] = modes.GetValueOrDefault((resource.Kind, resource.Id))
                || resource.Exclusive;
            if (resource.Kind != AgentResourceKind.Project) continue;
            foreach (var ancestor in ancestors)
            {
                // Ancestors of an exclusive target need the same strongest mode so a concurrent
                // ancestor move/insert cannot slip between lock acquisition and chain validation.
                var key = (AgentResourceKind.Project, ancestor.Id);
                modes[key] = modes.GetValueOrDefault(key) || resource.Exclusive;
            }
        }
        // 1. Advisory locks in deterministic ascending (kind, id) order.
        foreach (var key in modes.Keys.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id))
        {
            var exclusive = modes[key];
            var lockKey = $"agent-rule:{key.Kind}:{key.Id:D}";
            if (abortOnWait)
            {
                var acquired = exclusive
                    ? await db.Database.SqlQuery<bool>($"""
                        SELECT pg_try_advisory_xact_lock(hashtext({lockKey})) AS "Value"
                        """).SingleAsync(ct)
                    : await db.Database.SqlQuery<bool>($"""
                        SELECT pg_try_advisory_xact_lock_shared(hashtext({lockKey})) AS "Value"
                        """).SingleAsync(ct);
                if (!acquired)
                {
                    // Wait so the holder can make progress, then force a whole-transaction retry
                    // with a fresh snapshot rather than trusting the old serializable snapshot.
                    if (exclusive)
                        await db.Database.SqlQuery<int>($"""
                            SELECT 1 AS "Value" FROM (SELECT pg_advisory_xact_lock(hashtext({lockKey}))) AS "Lock"
                            """).ToListAsync(ct);
                    else
                        await db.Database.SqlQuery<int>($"""
                            SELECT 1 AS "Value" FROM (SELECT pg_advisory_xact_lock_shared(hashtext({lockKey}))) AS "Lock"
                            """).ToListAsync(ct);
                    throw new AgentRuleLockSnapshotStaleException();
                }
            }
            else if (exclusive)
            {
                await db.Database.SqlQuery<int>($"""
                    SELECT 1 AS "Value" FROM (SELECT pg_advisory_xact_lock(hashtext({lockKey}))) AS "Lock"
                    """).ToListAsync(ct);
            }
            else
            {
                await db.Database.SqlQuery<int>($"""
                    SELECT 1 AS "Value" FROM (SELECT pg_advisory_xact_lock_shared(hashtext({lockKey}))) AS "Lock"
                    """).ToListAsync(ct);
            }
        }
        // 2. Resource rows and rule rows in deterministic ascending kind/id order with strongest mode.
        foreach (var kind in new[] { AgentResourceKind.Project, AgentResourceKind.Site, AgentResourceKind.Workspace })
        {
            var keys = modes.Where(item => item.Key.Kind == kind).Select(item => item.Key.Id).OrderBy(id => id).ToArray();
            if (keys.Length == 0) continue;
            var exclusive = modes.Any(item => item.Key.Kind == kind && item.Value);
            try
            {
                await LockChainRowsAsync(db, kind, keys, exclusive, abortOnWait, ct);
            }
            catch (PostgresException failure) when (abortOnWait && failure.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                throw new AgentRuleLockSnapshotStaleException();
            }
        }
        // 3. Validate fresh ancestry and depth after waiting; drift aborts so the outer retries.
        foreach (var resource in requested)
        {
            var after = await AncestorsAsync(db, resource.Kind, resource.Id, ct);
            if (!before[(resource.Kind, resource.Id)].SequenceEqual(after)
                || after.Any(item => item.Depth > MaxAncestorDepth))
                throw new AgentRuleLockSnapshotStaleException();
        }
        // 4. Fence a no-wait stale snapshot: a concurrent first ancestor-rule insert (or rule /
        // metadata change) may have committed after this transaction's snapshot was established
        // and before the try-lock succeeded, so the transaction sees neither the row nor any wait.
        // With the deterministic locks now held, compare the snapshot view against the latest
        // committed state read on an independent read-committed connection. Any difference aborts
        // the whole outer transaction so SerializableRetry restarts with a fresh snapshot.
        if (requested.Length > 0 && db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            var verified = db.Database.CurrentTransaction is { } transaction
                ? VerifiedChains.GetOrCreateValue(transaction) : null;
            var pending = requested
                .Where(item => verified is null || !verified.Contains(ChainKey(item.Kind, item.Id)))
                .ToArray();
            if (pending.Length > 0)
            {
                foreach (var resource in pending)
                {
                    var snapshot = await SnapshotChainStateAsync(db, resource.Kind, resource.Id, ct);
                    var committed = await FreshChainStateAsync(db, dataSource, resource.Kind, resource.Id, ct);
                    if (!string.Equals(ChainStateKey(snapshot), ChainStateKey(committed), StringComparison.Ordinal))
                        throw new AgentRuleLockSnapshotStaleException();
                }
                if (verified is not null)
                    foreach (var key in modes.Keys)
                        verified.Add(ChainKey(key.Kind, key.Id));
            }
        }
    }

    private static string ChainKey(string kind, Guid id) => $"{kind}:{id:D}";

    private sealed record ChainStateSnapshot(
        (Guid AncestorId, int Depth)[] Ancestors,
        (Guid ProjectId, long MetadataVersion, Guid? ParentId)[] Projects,
        (Guid ResourceId, long? MetadataVersion)[] Resources,
        (Guid RuleResourceId, long Version, string? ContentSha256)[] Rules);

    private static string ChainStateKey(ChainStateSnapshot state)
    {
        static string Format(Guid id) => id.ToString("D");
        static string Version(long value) => value.ToString(CultureInfo.InvariantCulture);
        return string.Join('|', state.Ancestors.OrderBy(item => item.Depth).ThenBy(item => item.AncestorId)
                   .Select(item => $"a:{Format(item.AncestorId)}:{item.Depth}"))
               + "||" + string.Join('|', state.Projects.OrderBy(item => item.ProjectId)
                   .Select(item => $"p:{Format(item.ProjectId)}:{Version(item.MetadataVersion)}:{item.ParentId?.ToString("D") ?? "-"}"))
               + "||" + string.Join('|', state.Resources.OrderBy(item => item.ResourceId)
                   .Select(item => $"r:{Format(item.ResourceId)}:{(item.MetadataVersion is { } version ? Version(version) : "-")}"))
               + "||" + string.Join('|', state.Rules.OrderBy(item => item.RuleResourceId)
                   .Select(item => $"u:{Format(item.RuleResourceId)}:{Version(item.Version)}:{item.ContentSha256 ?? "-"}"));
    }

    private static async Task<ChainStateSnapshot> SnapshotChainStateAsync(CairnDbContext db, string kind, Guid id,
        CancellationToken ct)
    {
        if (kind == AgentResourceKind.Project)
        {
            var closures = await db.ProjectClosures.AsNoTracking()
                .Where(path => path.DescendantId == id)
                .Select(path => new { path.AncestorId, path.Depth }).ToListAsync(ct);
            var ancestors = closures.Select(item => (item.AncestorId, item.Depth)).ToArray();
            var projectIds = ancestors.Select(item => item.AncestorId).Append(id).Distinct().ToArray();
            var projects = await db.Projects.AsNoTracking().Where(item => projectIds.Contains(item.Id))
                .Select(item => new { item.Id, item.MetadataVersion, item.ParentId }).ToListAsync(ct);
            var projectRows = projects.Select(item => (item.Id, item.MetadataVersion, item.ParentId)).ToArray();
            var rules = await db.ResourceAgentInstructions.AsNoTracking()
                .Where(item => item.ResourceKind == AgentResourceKind.Project && item.ProjectId != null
                    && projectIds.Contains(item.ProjectId.Value))
                .Select(item => new { ProjectId = item.ProjectId!.Value, item.Version, item.ContentSha256 }).ToListAsync(ct);
            return new(ancestors, projectRows, [],
                rules.Select(item => (RuleResourceId: (Guid)item.ProjectId, item.Version,
                    ContentSha256: (string?)item.ContentSha256)).ToArray());
        }
        if (kind == AgentResourceKind.Workspace)
        {
            var versions = await db.Workspaces.AsNoTracking().Where(item => item.Id == id)
                .Select(item => (long?)item.MetadataVersion).ToListAsync(ct);
            var rules = await db.ResourceAgentInstructions.AsNoTracking()
                .Where(item => item.ResourceKind == AgentResourceKind.Workspace && item.WorkspaceId == id)
                .Select(item => new { ResourceId = item.WorkspaceId!.Value, item.Version, item.ContentSha256 }).ToListAsync(ct);
            return new([], [], versions.Select(version => (id, version)).ToArray(),
                rules.Select(item => (RuleResourceId: item.ResourceId, item.Version,
                    ContentSha256: (string?)item.ContentSha256)).ToArray());
        }
        if (kind == AgentResourceKind.Site)
        {
            var versions = await db.Sites.AsNoTracking().Where(item => item.Id == id)
                .Select(item => (long?)item.MetadataVersion).ToListAsync(ct);
            var rules = await db.ResourceAgentInstructions.AsNoTracking()
                .Where(item => item.ResourceKind == AgentResourceKind.Site && item.SiteId == id)
                .Select(item => new { ResourceId = item.SiteId!.Value, item.Version, item.ContentSha256 }).ToListAsync(ct);
            return new([], [], versions.Select(version => (id, version)).ToArray(),
                rules.Select(item => (RuleResourceId: item.ResourceId, item.Version,
                    ContentSha256: (string?)item.ContentSha256)).ToArray());
        }
        return new([], [], [], []);
    }

    private static async Task<NpgsqlConnection> OpenFreshConnectionAsync(CairnDbContext db,
        NpgsqlDataSource? dataSource, CancellationToken ct)
    {
        if (dataSource is not null)
            return await dataSource.OpenConnectionAsync(ct);

        // Clone the DbContext's NpgsqlConnection when no NpgsqlDataSource was supplied directly:
        // cloning keeps internal _dataSource/credentials intact even when ConnectionString is sanitized.
        var connection = db.Database.GetDbConnection() is NpgsqlConnection current
            ? (NpgsqlConnection)((ICloneable)current).Clone()
            : new NpgsqlConnection(db.Database.GetConnectionString()
                ?? db.Database.GetDbConnection().ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<ChainStateSnapshot> FreshChainStateAsync(CairnDbContext db, NpgsqlDataSource? dataSource,
        string kind, Guid id, CancellationToken ct)
    {
        await using var connection = await OpenFreshConnectionAsync(db, dataSource, ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (kind == AgentResourceKind.Project)
        {
            var ancestors = new List<(Guid AncestorId, int Depth)>();
            await using (var command = new NpgsqlCommand("""
                SELECT "AncestorId", "Depth" FROM project_closures WHERE "DescendantId" = @id
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("id", id);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    ancestors.Add((reader.GetGuid(0), reader.GetInt32(1)));
            }
            var projectIds = ancestors.Select(item => item.AncestorId).Append(id).Distinct().ToArray();
            var projects = new List<(Guid ProjectId, long MetadataVersion, Guid? ParentId)>();
            await using (var command = new NpgsqlCommand("""
                SELECT "Id", "MetadataVersion", "ParentId" FROM projects WHERE "Id" = ANY(@ids)
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("ids", projectIds);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    projects.Add((reader.GetGuid(0), reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetGuid(2)));
            }
            var rules = new List<(Guid RuleResourceId, long Version, string? ContentSha256)>();
            await using (var command = new NpgsqlCommand("""
                SELECT "ProjectId", "Version", "ContentSha256" FROM resource_agent_instructions
                WHERE "ResourceKind" = 'project' AND "ProjectId" = ANY(@ids)
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("ids", projectIds);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    rules.Add((reader.GetGuid(0), reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
            return new(ancestors.ToArray(), projects.ToArray(), [], rules.ToArray());
        }
        var table = kind == AgentResourceKind.Workspace ? "workspaces"
            : kind == AgentResourceKind.Site ? "sites" : null;
        if (table is null) return new([], [], [], []);
        var resourceVersions = new List<(Guid ResourceId, long? MetadataVersion)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT "MetadataVersion" FROM {table} WHERE "Id" = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                resourceVersions.Add((id, reader.GetInt64(0)));
        }
        var column = kind == AgentResourceKind.Workspace ? "WorkspaceId" : "SiteId";
        var ruleRows = new List<(Guid RuleResourceId, long Version, string? ContentSha256)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT "{column}", "Version", "ContentSha256" FROM resource_agent_instructions
            WHERE "ResourceKind" = @kind AND "{column}" = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("kind", kind);
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                ruleRows.Add((reader.GetGuid(0), reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return new([], [], resourceVersions.ToArray(), ruleRows.ToArray());
    }

    private static async Task LockChainRowsAsync(CairnDbContext db, string kind, Guid[] ids, bool exclusive,
        bool abortOnWait, CancellationToken ct)
    {
        var nowait = abortOnWait;
        if (kind == AgentResourceKind.Project)
        {
            await db.Database.SqlQuery<Guid>(ProjectRowSql(ids, exclusive, nowait)).ToListAsync(ct);
            await db.Database.SqlQuery<Guid>(ProjectRuleRowSql(ids, exclusive, nowait)).ToListAsync(ct);
            return;
        }
        if (kind == AgentResourceKind.Site)
        {
            await db.Database.SqlQuery<Guid>(SiteRowSql(ids, exclusive, nowait)).ToListAsync(ct);
            await db.Database.SqlQuery<Guid>(SiteRuleRowSql(ids, exclusive, nowait)).ToListAsync(ct);
            return;
        }
        await db.Database.SqlQuery<Guid>(WorkspaceRowSql(ids, exclusive, nowait)).ToListAsync(ct);
        await db.Database.SqlQuery<Guid>(WorkspaceRuleRowSql(ids, exclusive, nowait)).ToListAsync(ct);
    }

    private static FormattableString Pick(bool exclusive, bool nowait, FormattableString exclusiveNowait,
        FormattableString exclusiveBlocking, FormattableString sharedNowait, FormattableString sharedBlocking) =>
        exclusive ? nowait ? exclusiveNowait : exclusiveBlocking : nowait ? sharedNowait : sharedBlocking;

    private static FormattableString ProjectRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM projects WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM projects WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM projects WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM projects WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static FormattableString ProjectRuleRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'project' AND \"ProjectId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'project' AND \"ProjectId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'project' AND \"ProjectId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'project' AND \"ProjectId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static FormattableString SiteRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM sites WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM sites WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM sites WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM sites WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static FormattableString SiteRuleRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'site' AND \"SiteId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'site' AND \"SiteId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'site' AND \"SiteId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'site' AND \"SiteId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static FormattableString WorkspaceRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM workspaces WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM workspaces WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM workspaces WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM workspaces WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static FormattableString WorkspaceRuleRowSql(Guid[] ids, bool exclusive, bool nowait) => Pick(exclusive, nowait,
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'workspace' AND \"WorkspaceId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'workspace' AND \"WorkspaceId\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'workspace' AND \"WorkspaceId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE NOWAIT",
        $"SELECT \"Id\" AS \"Value\" FROM resource_agent_instructions WHERE \"ResourceKind\" = 'workspace' AND \"WorkspaceId\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE");

    private static async Task<(Guid Id, int Depth)[]> AncestorsAsync(CairnDbContext db, string kind, Guid id,
        CancellationToken ct)
    {
        if (kind != AgentResourceKind.Project) return [];
        var rows = await db.ProjectClosures.AsNoTracking()
            .Where(path => path.DescendantId == id && path.Depth > 0 && path.Depth <= MaxAncestorDepth + 1)
            .Select(path => new { path.AncestorId, path.Depth })
            .Distinct()
            .ToListAsync(ct);
        return rows
            .OrderBy(item => item.Depth).ThenBy(item => item.AncestorId)
            .Select(item => (item.AncestorId, item.Depth)).ToArray();
    }
}
