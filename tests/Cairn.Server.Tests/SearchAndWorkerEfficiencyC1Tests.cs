using System.Data.Common;
using System.Text;
using System.Text.Json;
using Cairn.Server.Archiving;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Extensions;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Releases;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed class SearchAndWorkerEfficiencyC1Tests(SharedPostgresFixture postgres)
{
    private const string InitialMigration = "20261216104139_InitialPersonalSchema";
    private const string C1MigrationSuffix = "_AddSearchAndWorkerEfficiencyIndexes";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] ExpectedIndexes =
    [
        "ix_tasks_project_updated",
        "ix_tasks_updated_id",
        "ix_tasks_project_status_cat_due",
        "ix_tasks_project_ungrouped",
        "ix_tasks_schedule_span",
        "ix_requirements_updated_id",
        "ix_release_entries_root_seq",
        "ix_discussion_threads_anchor_check",
        "ix_index_runs_running_started",
        "ix_file_proj_backfill_queue",
        "ix_file_proj_pending_lease",
        "ix_file_proj_policy_outdated",
        "ix_site_proj_backfill_queue",
        "ix_site_proj_pending_lease",
        "ix_site_proj_policy_outdated"
    ];

    [Fact]
    public void LogStreamNamesPlacesModelCallAttemptsBeforeIndexRuns()
    {
        Assert.Equal(
            [LogStreamNames.AuditEvents, LogStreamNames.DiagnosticLogs, LogStreamNames.ModelCallAttempts, LogStreamNames.IndexRuns],
            LogStreamNames.All);
        var modelIdx = Array.IndexOf(LogStreamNames.All, LogStreamNames.ModelCallAttempts);
        var indexIdx = Array.IndexOf(LogStreamNames.All, LogStreamNames.IndexRuns);
        Assert.True(modelIdx < indexIdx, "model_call_attempts must be archived before index_runs.");
    }

    [Fact]
    public async Task FreshColdStartCreatesAllC1IndexesGeneratedColumnsAndConstraints()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(Ct);

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        var applied = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.Contains(InitialMigration, applied);
        Assert.Contains(applied, id => id.EndsWith(C1MigrationSuffix, StringComparison.Ordinal));

        var indexes = await db.Database.SqlQuery<string>($"""
            SELECT indexname AS "Value"
            FROM pg_indexes
            WHERE schemaname = 'public'
            """).ToListAsync(Ct);
        foreach (var index in ExpectedIndexes)
            Assert.Contains(index, indexes);

        var generatedCols = await db.Database.SqlQuery<string>($"""
            SELECT column_name AS "Value"
            FROM information_schema.columns
            WHERE table_schema = 'public'
                AND table_name = 'project_tasks'
                AND column_name IN ('ScheduleStart', 'ScheduleEnd')
                AND is_generated = 'ALWAYS'
            """).ToListAsync(Ct);
        Assert.Equal(2, generatedCols.Count);

        var needsBackfillTables = await db.Database.SqlQuery<string>($"""
            SELECT table_name AS "Value"
            FROM information_schema.columns
            WHERE table_schema = 'public'
                AND table_name IN ('file_search_projections', 'site_search_projections')
                AND column_name = 'NeedsBackfill'
                AND data_type = 'boolean'
                AND is_nullable = 'NO'
            """).ToListAsync(Ct);
        Assert.Equal(2, needsBackfillTables.Count);

        var checkDef = await db.Database.SqlQuery<string>($"""
            SELECT pg_get_constraintdef(oid) AS "Value"
            FROM pg_constraint
            WHERE conname = 'ck_log_archive_run_state_state'
            """).SingleAsync(Ct);
        Assert.Contains("partial", checkDef);
    }

    [Fact]
    public async Task UpgradeFromInitialPersonalSchemaBackfillsFlagsAndRollsBackCleanly()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(InitialMigration, Ct);
        Assert.Equal([InitialMigration], await db.Database.GetAppliedMigrationsAsync(Ct));

        var now = DateTimeOffset.UtcNow;
        var ownerId = LocalOwner.OwnerId;
        var workspaceId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO local_owner ("Id", "DefaultWorkspaceId", "AuthVersion")
            VALUES ({ownerId}, NULL, 1);

            INSERT INTO workspaces ("Id", "OwnerUserId", "Name", "Description", "Tags", "MetadataVersion", "CreatedAt")
            VALUES ({workspaceId}, {ownerId}, 'C1Ws', '', ARRAY[]::text[], 0, {now});

            UPDATE local_owner SET "DefaultWorkspaceId" = {workspaceId} WHERE "Id" = {ownerId};

            INSERT INTO file_nodes ("Id", "WorkspaceId", "ParentId", "Name", "NormalizedName", "Description", "Tags", "Kind", "SortOrder", "TreeVersion", "CreatedAt")
            VALUES ({rootId}, {workspaceId}, NULL, '', '', '', ARRAY[]::text[], 0, 0, 0, {now});

            INSERT INTO projects ("Id", "Name", "NormalizedName", "Description", "OwnerUserId", "CreatedBy", "CreatedAt", "UpdatedAt", "MetadataVersion")
            VALUES ({projectId}, 'C1Proj', 'C1PROJ', '', {ownerId}, {ownerId}, {now}, {now}, 0);
            """, Ct);

        var taskBoth = Guid.NewGuid();
        var taskStartOnly = Guid.NewGuid();
        var taskDueOnly = Guid.NewGuid();
        var taskNone = Guid.NewGuid();
        var startDate = new DateOnly(2026, 12, 10);
        var dueDate = new DateOnly(2026, 12, 20);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO project_tasks ("Id", "ProjectId", "Title", "Description", "DescriptionFormat", "PlannedStartDate", "DueDate", "Status", "StatusCategory", "CreatedBy", "CreatedAt", "UpdatedAt", "Version", "ReopenedVersion", "SpentPoints")
            VALUES
                ({taskBoth}, {projectId}, 'Both', '', 'markdown', {startDate}, {dueDate}, 'todo', 'todo', {ownerId}, {now}, {now}, 1, 0, 0),
                ({taskStartOnly}, {projectId}, 'StartOnly', '', 'markdown', {startDate}, NULL, 'todo', 'todo', {ownerId}, {now}, {now}, 1, 0, 0),
                ({taskDueOnly}, {projectId}, 'DueOnly', '', 'markdown', NULL, {dueDate}, 'todo', 'todo', {ownerId}, {now}, {now}, 1, 0, 0),
                ({taskNone}, {projectId}, 'None', '', 'markdown', NULL, NULL, 'todo', 'todo', {ownerId}, {now}, {now}, 1, 0, 0);
            """, Ct);

        var docNullErr = await SeedPreUpgradeDocAsync(db, workspaceId, rootId, ownerId, "null-err.md", now, lastError: null, risk: "none", withChunk: false);
        var docNoModel = await SeedPreUpgradeDocAsync(db, workspaceId, rootId, ownerId, "no-model.md", now, lastError: "model_not_configured", risk: "none", withChunk: false);
        var docChunked = await SeedPreUpgradeDocAsync(db, workspaceId, rootId, ownerId, "chunked.md", now, lastError: null, risk: "none", withChunk: true);
        var docHighRisk = await SeedPreUpgradeDocAsync(db, workspaceId, rootId, ownerId, "high-risk.md", now, lastError: null, risk: "high", withChunk: false);

        // Migrate up to C1.
        await migrator.MigrateAsync(targetMigration: "20261220125331_AddSearchAndWorkerEfficiencyIndexes", Ct);
        var applied = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.Contains(InitialMigration, applied);
        Assert.Contains(applied, id => id.EndsWith(C1MigrationSuffix, StringComparison.Ordinal));
        Assert.Equal([InitialMigration, "20261220125331_AddSearchAndWorkerEfficiencyIndexes"], applied);

        // Verify stored generated columns.
        var tasks = await db.ProjectTasks.AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToDictionaryAsync(t => t.Id, Ct);
        Assert.Equal(startDate, tasks[taskBoth].ScheduleStart);
        Assert.Equal(dueDate, tasks[taskBoth].ScheduleEnd);
        Assert.Equal(startDate, tasks[taskStartOnly].ScheduleStart);
        Assert.Equal(startDate, tasks[taskStartOnly].ScheduleEnd);
        Assert.Equal(dueDate, tasks[taskDueOnly].ScheduleStart);
        Assert.Equal(dueDate, tasks[taskDueOnly].ScheduleEnd);
        Assert.Null(tasks[taskNone].ScheduleStart);
        Assert.Null(tasks[taskNone].ScheduleEnd);

        // Verify selective NeedsBackfill marking via raw SQL (C3 columns do not exist at the C1 snapshot).
        var projections = new Dictionary<Guid, bool>();
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = """SELECT "FileNodeId", "NeedsBackfill" FROM file_search_projections""";
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
                projections[reader.GetGuid(0)] = reader.GetBoolean(1);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        Assert.True(projections[docNullErr]);
        Assert.True(projections[docNoModel]);
        Assert.False(projections[docChunked]);
        Assert.False(projections[docHighRisk]);

        // Insert a 'partial' row and verify rollback downgrades it cleanly to 'failed'.
        var date = new DateOnly(2026, 12, 19);
        db.LogArchiveRunStates.Add(new LogArchiveRunState
        {
            Stream = LogStreamNames.AuditEvents,
            ScheduledDate = date,
            State = "partial",
            AttemptId = Guid.NewGuid(),
            StartedAt = now
        });
        await db.SaveChangesAsync(Ct);

        await migrator.MigrateAsync(InitialMigration, Ct);
        Assert.Equal([InitialMigration], await db.Database.GetAppliedMigrationsAsync(Ct));

        var downgradedState = await db.Database.SqlQuery<string>($"""
            SELECT "State" AS "Value"
            FROM log_archive_run_states
            WHERE "Stream" = {LogStreamNames.AuditEvents} AND "ScheduledDate" = {date}
            """).SingleAsync(Ct);
        Assert.Equal("failed", downgradedState);

        var remaining = await db.Database.SqlQuery<string>($"""
            SELECT indexname AS "Value"
            FROM pg_indexes
            WHERE schemaname = 'public'
            """).ToListAsync(Ct);
        foreach (var index in ExpectedIndexes)
            Assert.DoesNotContain(index, remaining);

        // Re-migrate forward to verify idempotent round-trip.
        await migrator.MigrateAsync(targetMigration: null, Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task ExplainShowsIndexScansAndZeroSeqScanForIdlePollsExpirationBackfillAndHotQueries()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync(Ct);

        var now = DateTimeOffset.UtcNow;
        var ownerId = LocalOwner.OwnerId;
        var workspaceId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var otherProjectId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var reqId = Guid.NewGuid();

        var owner = new LocalOwner { Id = ownerId, AuthVersion = 1 };
        db.Owners.Add(owner);
        await db.SaveChangesAsync(Ct);
        db.Workspaces.Add(new Workspace { Id = workspaceId, OwnerUserId = ownerId, Name = "ExplainWs", CreatedAt = now });
        await db.SaveChangesAsync(Ct);
        owner.DefaultWorkspaceId = workspaceId;
        db.FileNodes.Add(new FileNode { Id = rootId, WorkspaceId = workspaceId, ParentId = null, Name = "", NormalizedName = "", Kind = FileNodeKind.Folder, CreatedAt = now });
        db.Projects.AddRange(
            new Project { Id = projectId, Name = "ExplainProj", NormalizedName = "EXPLAINPROJ", OwnerUserId = ownerId, CreatedBy = ownerId, CreatedAt = now, UpdatedAt = now },
            new Project { Id = otherProjectId, Name = "OtherProj", NormalizedName = "OTHERPROJ", OwnerUserId = ownerId, CreatedBy = ownerId, CreatedAt = now, UpdatedAt = now });
        db.Sites.Add(new Site { Id = siteId, OwnerUserId = ownerId, Title = "ExplainSite", CreatedAt = now });
        db.SoftwareReleases.Add(new SoftwareRelease
        {
            Id = releaseId, ProjectId = projectId, Component = "api", ComponentKey = "api",
            VersionLabel = "1.0.0", VersionKey = "1.0.0", RegisteredBy = ownerId, RegisteredAt = now
        });
        db.ProjectRequirements.Add(new ProjectRequirement
        {
            Id = reqId, ProjectId = projectId, Title = "Req", CreatedBy = ownerId, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync(Ct);

        // Bulk seed skewed realistic data so PG planner naturally picks the partial/composite indexes.
        var filePolicy = DeepSeekSummaryClient.PolicyVersion;
        var sitePolicy = SiteSearchProjection.CurrentPolicyVersion;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH nodes AS (
                INSERT INTO file_nodes ("Id", "WorkspaceId", "ParentId", "Name", "NormalizedName", "Description", "Tags", "Kind", "SortOrder", "TreeVersion", "CreatedAt")
                SELECT gen_random_uuid(), {workspaceId}, {rootId}, 'doc-' || g || '.md', 'doc-' || g || '.md', '', ARRAY[]::text[], 1, g, 0, {now}
                FROM generate_series(1, 500) AS g
                RETURNING "Id", "SortOrder"
            )
            INSERT INTO file_search_projections ("FileNodeId", "TargetRevisionId", "Tags", "PolicyVersion", "State", "Attempts", "NextAttemptAt", "NeedsBackfill", "SecurityRiskLevel", "SecurityCategories", "UpdatedAt")
            SELECT "Id", gen_random_uuid(), ARRAY[]::text[], {filePolicy}, 2, 0, {now.AddHours(-1)}, ("SortOrder" = 1), 'none', ARRAY[]::text[], {now.AddMinutes(-1)}
            FROM nodes;

            WITH s AS (
                INSERT INTO sites ("Id", "OwnerUserId", "Title", "Description", "Tags", "IsPublic", "PublicLinksOnly", "SharingGeneration", "MetadataVersion", "CreatedAt")
                SELECT gen_random_uuid(), {ownerId}, 'site-' || g, '', ARRAY[]::text[], false, false, 0, 0, {now}
                FROM generate_series(1, 500) AS g
                RETURNING "Id", "Title"
            )
            INSERT INTO site_search_projections ("SiteId", "TargetReleaseId", "Tags", "PolicyVersion", "State", "Attempts", "NextAttemptAt", "NeedsBackfill", "SecurityRiskLevel", "SecurityCategories", "UpdatedAt")
            SELECT "Id", gen_random_uuid(), ARRAY[]::text[], {sitePolicy}, 2, 0, {now.AddHours(-1)}, ("Title" = 'site-1'), 'none', ARRAY[]::text[], {now.AddMinutes(-1)}
            FROM s;

            INSERT INTO index_runs ("Id", "ResourceType", "ResourceId", "ResourceName", "TargetVersionId", "Attempt", "Outcome", "StartedAt", "SecurityCategories")
            SELECT gen_random_uuid(), 'file', gen_random_uuid(), 'run-' || g, gen_random_uuid(), 1, CASE WHEN g = 1 THEN 0 ELSE 1 END, {now.AddHours(-1)}, ARRAY[]::text[]
            FROM generate_series(1, 600) AS g;

            INSERT INTO project_tasks ("Id", "ProjectId", "RequirementId", "Title", "Description", "DescriptionFormat", "PlannedStartDate", "DueDate", "Status", "StatusCategory", "CreatedBy", "CreatedAt", "UpdatedAt", "Version", "ReopenedVersion", "SpentPoints")
            SELECT gen_random_uuid(),
                   CASE WHEN g <= 10 THEN {projectId} ELSE {otherProjectId} END,
                   CASE WHEN g BETWEEN 2 AND 10 THEN {reqId} ELSE NULL END,
                   'task-' || g, '', 'markdown', DATE '2026-12-01', DATE '2026-12-20',
                   CASE WHEN g <= 5 THEN 'todo' ELSE 'done' END,
                   CASE WHEN g <= 5 THEN 'todo' ELSE 'done' END,
                   {ownerId}, {now}, {now} - (g || ' seconds')::interval, 1, 0, 0
            FROM generate_series(1, 800) AS g;

            INSERT INTO project_requirements ("Id", "ProjectId", "Title", "Description", "DescriptionFormat", "Status", "Priority", "TagsJson", "CreatedBy", "CreatedAt", "UpdatedAt", "Version")
            SELECT gen_random_uuid(), {otherProjectId}, 'req-' || g, '', 'markdown', 'active', 'medium', '[]'::jsonb, {ownerId}, {now}, {now} - (g || ' seconds')::interval, 1
            FROM generate_series(1, 800) AS g;

            INSERT INTO discussion_threads ("Id", "WorkspaceId", "FileNodeId", "SourceRevisionId", "AnchorKind", "AnchorState", "State", "NormalizationProfile", "AnchorCheckedRevisionId", "Version", "CreatedByUserId", "CreatedAt", "LastActivityAt", "UpdatedAt", "DeletedAt")
            SELECT gen_random_uuid(), {workspaceId}, {rootId}, gen_random_uuid(), 0, 0, 0, 'v1', gen_random_uuid(), 1, {ownerId}, {now}, {now}, {now},
                   CASE WHEN g = 1 THEN NULL ELSE {now} END
            FROM generate_series(1, 500) AS g;

            INSERT INTO software_release_entries ("Id", "ProjectId", "ReleaseId", "Seq", "RootSeq", "Kind", "Environment", "EnvironmentKey", "ActorId", "Channel", "OccurredAt", "RecordedAt", "Note", "CorrectionReason")
            SELECT gen_random_uuid(), {projectId}, {releaseId}, g, g, 'result', 'prod', 'prod', {ownerId}, 'web', {now}, {now}, '', ''
            FROM generate_series(1, 600) AS g;

            ANALYZE file_search_projections, site_search_projections, index_runs, project_tasks, project_requirements, discussion_threads, software_release_entries;
            """, Ct);

        // Seed skewed data so PG planner selects the partial/composite indexes naturally (enable_seqscan remains ON).
        // Keep projectId selective (~2.5% of table) while giving it enough 'done' tasks for ix_tasks_project_status_cat_due.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO project_tasks ("Id", "ProjectId", "RequirementId", "Title", "Description", "DescriptionFormat", "PlannedStartDate", "DueDate", "Status", "StatusCategory", "CreatedBy", "CreatedAt", "UpdatedAt", "Version", "ReopenedVersion", "SpentPoints")
            SELECT gen_random_uuid(),
                   CASE WHEN g <= 60 THEN {projectId} ELSE {otherProjectId} END,
                   CASE WHEN g <= 60 THEN {reqId} ELSE NULL END,
                   'extra-task-' || g, '', 'markdown', DATE '2026-12-01', DATE '2026-12-20',
                   'done', 'done', {ownerId}, {now}, {now} - (g || ' seconds')::interval, 1, 0, 0
            FROM generate_series(1, 2000) AS g;
            ANALYZE project_tasks;
            """, Ct);

        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync(Ct);

        // --- Live C1 worker SQL probes (exact SQL including FOR UPDATE SKIP LOCKED and mutating UPDATEs) ---
        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            SELECT * FROM file_search_projections
            WHERE "State" IN (0, 1)
                AND (("State" = 0 AND "NextAttemptAt" <= @now)
                    OR ("State" = 1 AND "LeaseUntil" <= @now))
                AND "Attempts" < @maxAttempts
            ORDER BY "NextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """,
            "ix_file_proj_pending_lease", ("now", now), ("maxAttempts", 5));

        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            SELECT * FROM file_search_projections
            WHERE "State" = 2
                AND ("PolicyVersion" IS NULL OR "PolicyVersion" < @pv OR "PolicyVersion" > @pv)
                AND "NextAttemptAt" <= @now
            ORDER BY "NextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """,
            "ix_file_proj_policy_outdated", ("now", now), ("pv", filePolicy));

        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            UPDATE file_search_projections
            SET "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "SecurityScannedAt" = CASE WHEN "PolicyVersion" = @pv THEN "SecurityScannedAt" END,
                "PolicyVersion" = @pv,
                "GeneratedRevisionId" = NULL, "Summary" = NULL, "Model" = NULL, "SystemFingerprint" = NULL,
                "Tags" = CASE WHEN "SecurityRiskLevel" = @riskHigh THEN ARRAY(
                    SELECT tag FROM unnest("Tags") WITH ORDINALITY AS tags(tag, position)
                    WHERE btrim(tag) = @highTag OR lower(btrim(tag)) LIKE 'security:%'
                        OR btrim(tag) LIKE '高危:%' OR btrim(tag) LIKE '高危：%'
                    ORDER BY position) ELSE ARRAY[]::text[] END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'), "NeedsBackfill" = false, "UpdatedAt" = @now
            WHERE "State" IN (0, 1) AND ("State" = 0 OR "LeaseUntil" <= @now) AND "Attempts" >= @maxAttempts
            """,
            "ix_file_proj_pending_lease",
            ("now", now), ("pv", filePolicy), ("maxAttempts", 5),
            ("riskHigh", ContentSecurityScanner.RiskHigh), ("highTag", ContentSecurityScanner.HighRiskPrimaryTag));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM file_search_projections WHERE \"NeedsBackfill\" = true ORDER BY \"UpdatedAt\" LIMIT 1",
            "ix_file_proj_backfill_queue");

        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            SELECT * FROM site_search_projections
            WHERE "State" IN (0, 1)
                AND (("State" = 0 AND "NextAttemptAt" <= @now)
                    OR ("State" = 1 AND "LeaseUntil" <= @now))
                AND "Attempts" < @maxAttempts
            ORDER BY "NextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """,
            "ix_site_proj_pending_lease", ("now", now), ("maxAttempts", 5));

        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            SELECT * FROM site_search_projections
            WHERE "State" = 2
                AND ("PolicyVersion" IS NULL OR "PolicyVersion" < @pv OR "PolicyVersion" > @pv)
                AND "NextAttemptAt" <= @now
            ORDER BY "NextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """,
            "ix_site_proj_policy_outdated", ("now", now), ("pv", sitePolicy));

        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            UPDATE site_search_projections
            SET "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "SecurityScannedAt" = CASE WHEN "PolicyVersion" = @pv THEN "SecurityScannedAt" END,
                "PolicyVersion" = @pv,
                "GeneratedReleaseId" = NULL, "Summary" = NULL, "Model" = NULL, "SystemFingerprint" = NULL,
                "Tags" = CASE WHEN "SecurityRiskLevel" = @riskHigh THEN ARRAY(
                    SELECT tag FROM unnest("Tags") WITH ORDINALITY AS tags(tag, position)
                    WHERE btrim(tag) = @highTag OR lower(btrim(tag)) LIKE 'security:%'
                        OR btrim(tag) LIKE '高危:%' OR btrim(tag) LIKE '高危：%'
                    ORDER BY position) ELSE ARRAY[]::text[] END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'), "NeedsBackfill" = false, "UpdatedAt" = @now
            WHERE "State" IN (0, 1) AND ("State" = 0 OR "LeaseUntil" <= @now) AND "Attempts" >= @maxAttempts
            """,
            "ix_site_proj_pending_lease",
            ("now", now), ("pv", sitePolicy), ("maxAttempts", 5),
            ("riskHigh", ContentSecurityScanner.RiskHigh), ("highTag", ContentSecurityScanner.HighRiskPrimaryTag));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM site_search_projections WHERE \"NeedsBackfill\" = true ORDER BY \"UpdatedAt\" LIMIT 1",
            "ix_site_proj_backfill_queue");

        // Exact IndexRunRecorder.ExpireAsync UPDATE statement (Outcome = 0 -> Interrupted = 5).
        await AssertUsesIndexNoSeqScanAsync(conn,
            """
            UPDATE index_runs
            SET "Outcome" = @interrupted, "FinishedAt" = @now, "ErrorCode" = 'lease_expired'
            WHERE "ResourceType" = 'file' AND "Outcome" = 0 AND "StartedAt" < @cutoff
            """,
            "ix_index_runs_running_started",
            ("interrupted", (int)IndexRunOutcome.Interrupted), ("now", now), ("cutoff", now.AddMinutes(-3)));

        // --- Hot domain & forward-looking C2 probes (Gantt ScheduleStart/ScheduleEnd, status category, updatedDesc) ---
        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM project_tasks WHERE \"ProjectId\" = @p ORDER BY \"UpdatedAt\" DESC, \"Id\" LIMIT 20",
            "ix_tasks_project_updated", ("p", projectId));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM project_tasks ORDER BY \"UpdatedAt\" DESC, \"Id\" LIMIT 20",
            "ix_tasks_updated_id");

        // Query 'done' bucket so ix_tasks_project_open (open-only partial index) cannot satisfy it.
        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM project_tasks WHERE \"ProjectId\" = @p AND \"StatusCategory\" = 'done' ORDER BY \"DueDate\", \"Id\" LIMIT 20",
            "ix_tasks_project_status_cat_due", ("p", projectId));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT \"StatusCategory\", count(*) FROM project_tasks WHERE \"ProjectId\" = @p AND \"RequirementId\" IS NULL GROUP BY \"StatusCategory\"",
            "ix_tasks_project_ungrouped", ("p", projectId));

        // Forward-looking C2 Gantt query probe on ScheduleStart / ScheduleEnd stored generated columns.
        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM project_tasks WHERE \"ProjectId\" = @p AND \"StatusCategory\" IN ('todo', 'in_progress') AND \"ScheduleEnd\" >= DATE '2026-12-01' AND \"ScheduleStart\" <= DATE '2026-12-31'",
            "ix_tasks_schedule_span", ("p", projectId));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM project_requirements ORDER BY \"UpdatedAt\" DESC, \"Id\" LIMIT 20",
            "ix_requirements_updated_id");

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM discussion_threads WHERE \"DeletedAt\" IS NULL AND \"FileNodeId\" = @n AND \"AnchorCheckedRevisionId\" IS DISTINCT FROM @r",
            "ix_discussion_threads_anchor_check", ("n", rootId), ("r", Guid.NewGuid()));

        await AssertUsesIndexNoSeqScanAsync(conn,
            "SELECT * FROM software_release_entries WHERE \"ReleaseId\" = @r AND \"RootSeq\" = 1 AND \"Kind\" = 'result'",
            "ix_release_entries_root_seq", ("r", releaseId));
    }

    [Fact]
    public async Task BackfillDrainsViaNeedsBackfillResetsOnEnqueueAndFencesConcurrentNewerRevision()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var tempDir = Directory.CreateTempSubdirectory("cairn-c1-backfill-");
        try
        {
            var blobRoot = Path.Combine(tempDir.FullName, "blobs");
            Directory.CreateDirectory(blobRoot);
            var interceptor = new BackfillRaceInterceptor();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Blob:RootPath"] = blobRoot,
                ["Archive:RootPath"] = Path.Combine(tempDir.FullName, "archives"),
                ["Indexing:MaxAttempts"] = "3"
            }).Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddSingleton(NpgsqlDataSource.Create(database.ConnectionString));
            services.AddDbContext<CairnDbContext>(options => options
                .UseNpgsql(database.ConnectionString)
                .UseOpenIddict()
                .AddInterceptors(interceptor));
            services.AddCairnModules(config);
            await using var provider = services.BuildServiceProvider();

            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<CairnDbContext>();
                await db.Database.MigrateAsync(Ct);
            }

            var now = DateTimeOffset.UtcNow;
            var ownerId = LocalOwner.OwnerId;
            var workspaceId = Guid.NewGuid();
            var rootId = Guid.NewGuid();
            var blobs = provider.GetRequiredService<IImmutableBlobStore>();

            // 1. Normal backfill drain through NeedsBackfill = true.
            var drainNodeId = Guid.NewGuid();
            var drainRevId = Guid.NewGuid();
            var drainBytes = Encoding.UTF8.GetBytes("# Drain Title\n\nDrain body marker c1drain.");
            var drainKey = $"file/{workspaceId:N}/{drainNodeId:N}/{drainRevId:N}";
            var drainSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(drainBytes));
            await blobs.PutAsync(drainKey, drainBytes, Ct);
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var bfOwner = new LocalOwner { Id = ownerId, AuthVersion = 1 };
                db.Owners.Add(bfOwner);
                await db.SaveChangesAsync(Ct);
                db.Workspaces.Add(new Workspace { Id = workspaceId, OwnerUserId = ownerId, Name = "BfWs", CreatedAt = now });
                await db.SaveChangesAsync(Ct);
                bfOwner.DefaultWorkspaceId = workspaceId;
                db.FileNodes.Add(new FileNode { Id = rootId, WorkspaceId = workspaceId, ParentId = null, Name = "", NormalizedName = "", Kind = FileNodeKind.Folder, CreatedAt = now });
                db.FileNodes.Add(new FileNode
                {
                    Id = drainNodeId, WorkspaceId = workspaceId, ParentId = rootId,
                    Name = "drain.md", NormalizedName = "drain.md", Kind = FileNodeKind.Markdown,
                    CurrentRevisionId = drainRevId, CreatedAt = now
                });
                db.FileRevisions.Add(new FileRevision
                {
                    Id = drainRevId, FileNodeId = drainNodeId, AuthorUserId = ownerId, RevisionNumber = 1,
                    BlobKey = drainKey, ContentType = "text/markdown", Length = drainBytes.Length,
                    Sha256 = drainSha, CreatedAt = now
                });
                db.FileSearchProjections.Add(new FileSearchProjection
                {
                    FileNodeId = drainNodeId, TargetRevisionId = drainRevId, IndexedRevisionId = drainRevId,
                    State = FileIndexState.Complete, PolicyVersion = DeepSeekSummaryClient.PolicyVersion,
                    SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = now,
                    NeedsBackfill = true, NextAttemptAt = now, UpdatedAt = now
                });
                await db.SaveChangesAsync(Ct);
            }

            var worker = ActivatorUtilities.CreateInstance<FileIndexWorker>(provider);
            Assert.True(await worker.ProcessOnceAsync(Ct));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var p = await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == drainNodeId, Ct);
                Assert.Equal(FileIndexState.Pending, p.State);
                Assert.False(p.NeedsBackfill);
                Assert.Equal(0, p.Attempts);
            }

            // Second cycle leases and indexes the requeued doc into file_search_chunks.
            Assert.True(await worker.ProcessOnceAsync(Ct));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var p = await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == drainNodeId, Ct);
                Assert.Equal(FileIndexState.Complete, p.State);
                Assert.False(p.NeedsBackfill);
                Assert.True(await db.FileSearchChunks.AnyAsync(c => c.FileNodeId == drainNodeId && c.RevisionId == drainRevId, Ct));
            }

            // Idle cycle returns false immediately.
            Assert.False(await worker.ProcessOnceAsync(Ct));

            // 2. WriteFreeze blocks both workers even when claimable pending jobs exist, and resumes after thaw.
            var frozenFileNodeId = Guid.NewGuid();
            var frozenFileRevId = Guid.NewGuid();
            var frozenSiteId = Guid.NewGuid();
            var frozenReleaseId = Guid.NewGuid();
            var frozenBytes = Encoding.UTF8.GetBytes("# Frozen\n\nPending while frozen.");
            var frozenKey = $"file/{workspaceId:N}/{frozenFileNodeId:N}/{frozenFileRevId:N}";
            var frozenSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(frozenBytes));
            await blobs.PutAsync(frozenKey, frozenBytes, Ct);
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                db.FileNodes.Add(new FileNode
                {
                    Id = frozenFileNodeId, WorkspaceId = workspaceId, ParentId = rootId,
                    Name = "frozen.md", NormalizedName = "frozen.md", Kind = FileNodeKind.Markdown,
                    CurrentRevisionId = frozenFileRevId, CreatedAt = now
                });
                db.FileRevisions.Add(new FileRevision
                {
                    Id = frozenFileRevId, FileNodeId = frozenFileNodeId, AuthorUserId = ownerId, RevisionNumber = 1,
                    BlobKey = frozenKey, ContentType = "text/markdown", Length = frozenBytes.Length,
                    Sha256 = frozenSha, CreatedAt = now
                });
                db.FileSearchProjections.Add(new FileSearchProjection
                {
                    FileNodeId = frozenFileNodeId, TargetRevisionId = frozenFileRevId,
                    State = FileIndexState.Pending, NextAttemptAt = now.AddMinutes(-1), UpdatedAt = now
                });
                db.Sites.Add(new Site
                {
                    Id = frozenSiteId, OwnerUserId = ownerId, Title = "FrozenSite",
                    CurrentReleaseId = frozenReleaseId, CreatedAt = now
                });
                db.SiteReleases.Add(new SiteRelease
                {
                    Id = frozenReleaseId, SiteId = frozenSiteId, AuthorUserId = ownerId, CreatedAt = now
                });
                db.SiteSearchProjections.Add(new SiteSearchProjection
                {
                    SiteId = frozenSiteId, TargetReleaseId = frozenReleaseId,
                    State = FileIndexState.Pending, NextAttemptAt = now.AddMinutes(-1), UpdatedAt = now
                });
                await db.SaveChangesAsync(Ct);
            }

            var freeze = provider.GetRequiredService<WriteFreeze>();
            var siteWorker = ActivatorUtilities.CreateInstance<SiteIndexWorker>(provider);
            using (await freeze.FreezeAsync(Ct))
            {
                Assert.False(await worker.ProcessOnceAsync(Ct));
                Assert.False(await siteWorker.ProcessOnceAsync(Ct));
                await using var checkScope = provider.CreateAsyncScope();
                var checkDb = checkScope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var fp = await checkDb.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == frozenFileNodeId, Ct);
                var sp = await checkDb.SiteSearchProjections.AsNoTracking().SingleAsync(x => x.SiteId == frozenSiteId, Ct);
                Assert.Equal(FileIndexState.Pending, fp.State);
                Assert.Null(fp.LeaseId);
                Assert.Equal(FileIndexState.Pending, sp.State);
                Assert.Null(sp.LeaseId);
            }

            Assert.True(await worker.ProcessOnceAsync(Ct));
            Assert.True(await siteWorker.ProcessOnceAsync(Ct));
            await using (var afterScope = provider.CreateAsyncScope())
            {
                var afterDb = afterScope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var fp = await afterDb.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == frozenFileNodeId, Ct);
                var sp = await afterDb.SiteSearchProjections.AsNoTracking().SingleAsync(x => x.SiteId == frozenSiteId, Ct);
                Assert.Equal(FileIndexState.Complete, fp.State);
                Assert.Equal(FileIndexState.Complete, sp.State);
            }

            // 3. Concurrency fence: newer revision commits between candidate capture and authority re-read.
            var raceNodeId = Guid.NewGuid();
            var rev1 = Guid.NewGuid();
            var rev2 = Guid.NewGuid();
            var rev2Bytes = Encoding.UTF8.GetBytes("# Rev2\n\nFresh content.");
            var rev2Key = $"file/{workspaceId:N}/{raceNodeId:N}/{rev2:N}";
            var rev2Sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rev2Bytes));
            await blobs.PutAsync(rev2Key, rev2Bytes, Ct);
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                db.FileNodes.Add(new FileNode
                {
                    Id = raceNodeId, WorkspaceId = workspaceId, ParentId = rootId,
                    Name = "race.md", NormalizedName = "race.md", Kind = FileNodeKind.Markdown,
                    CurrentRevisionId = rev1, CreatedAt = now
                });
                db.FileRevisions.AddRange(
                    new FileRevision
                    {
                        Id = rev1, FileNodeId = raceNodeId, AuthorUserId = ownerId, RevisionNumber = 1,
                        BlobKey = drainKey, ContentType = "text/markdown", Length = drainBytes.Length,
                        Sha256 = drainSha, CreatedAt = now
                    },
                    new FileRevision
                    {
                        Id = rev2, FileNodeId = raceNodeId, AuthorUserId = ownerId, RevisionNumber = 2,
                        BlobKey = rev2Key, ContentType = "text/markdown", Length = rev2Bytes.Length,
                        Sha256 = rev2Sha, CreatedAt = now.AddSeconds(1)
                    });
                db.FileSearchProjections.Add(new FileSearchProjection
                {
                    FileNodeId = raceNodeId, TargetRevisionId = rev1, IndexedRevisionId = rev1,
                    State = FileIndexState.Complete, PolicyVersion = DeepSeekSummaryClient.PolicyVersion,
                    SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = now,
                    NeedsBackfill = true, NextAttemptAt = now, UpdatedAt = now
                });
                await db.SaveChangesAsync(Ct);
            }

            interceptor.Arm(() =>
            {
                using var raceDb = database.CreateContext();
                raceDb.FileNodes.Where(n => n.Id == raceNodeId)
                    .ExecuteUpdate(s => s.SetProperty(n => n.CurrentRevisionId, rev2));
                raceDb.FileSearchProjections.Where(p => p.FileNodeId == raceNodeId)
                    .ExecuteUpdate(s => s
                        .SetProperty(p => p.TargetRevisionId, rev2)
                        .SetProperty(p => p.IndexedRevisionId, rev2)
                        .SetProperty(p => p.LastErrorCode, "newer_sentinel")
                        .SetProperty(p => p.NeedsBackfill, false)
                        .SetProperty(p => p.UpdatedAt, now.AddSeconds(2)));
                raceDb.FileSearchChunks.Add(new FileSearchChunk
                {
                    Id = Guid.NewGuid(), WorkspaceId = workspaceId, FileNodeId = raceNodeId, RevisionId = rev2,
                    ChunkIndex = 0, HeadingPath = "Rev2", ContentText = "Fresh content.",
                    ContentSha256 = new string('a', 64), ByteLength = 14, UpdatedAt = now.AddSeconds(2)
                });
                raceDb.SaveChanges();
            });

            Assert.True(await worker.ProcessOnceAsync(Ct));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var p = await db.FileSearchProjections.AsNoTracking().SingleAsync(x => x.FileNodeId == raceNodeId, Ct);
                Assert.Equal(rev2, p.TargetRevisionId);
                Assert.Equal("newer_sentinel", p.LastErrorCode);
                Assert.False(p.NeedsBackfill);
                Assert.True(await db.FileSearchChunks.AnyAsync(c => c.FileNodeId == raceNodeId && c.RevisionId == rev2, Ct));
            }

            // 4. Both queues reset NeedsBackfill = false on enqueue.
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                await db.FileSearchProjections.Where(p => p.FileNodeId == drainNodeId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.NeedsBackfill, true), Ct);
                await FileIndexQueue.EnqueueAsync(db, drainNodeId, drainRevId, now.AddMinutes(1), TimeSpan.Zero, Ct);
                Assert.False((await db.FileSearchProjections.AsNoTracking().SingleAsync(p => p.FileNodeId == drainNodeId, Ct)).NeedsBackfill);

                var siteId = Guid.NewGuid();
                var releaseId = Guid.NewGuid();
                db.Sites.Add(new Site { Id = siteId, OwnerUserId = ownerId, Title = "QueueSite", CreatedAt = now });
                db.SiteReleases.Add(new SiteRelease { Id = releaseId, SiteId = siteId, AuthorUserId = ownerId, CreatedAt = now });
                db.SiteSearchProjections.Add(new SiteSearchProjection
                {
                    SiteId = siteId, TargetReleaseId = releaseId, IndexedReleaseId = releaseId,
                    State = FileIndexState.Complete, PolicyVersion = SiteSearchProjection.CurrentPolicyVersion,
                    SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = now,
                    NeedsBackfill = true, NextAttemptAt = now, UpdatedAt = now
                });
                await db.SaveChangesAsync(Ct);
                await SiteIndexQueue.EnqueueAsync(db, siteId, releaseId, now.AddMinutes(1), TimeSpan.Zero, Ct);
                Assert.False((await db.SiteSearchProjections.AsNoTracking().SingleAsync(p => p.SiteId == siteId, Ct)).NeedsBackfill);
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ArchiveMarksPartialWhenHittingMaxBatchesAndResumesOnNextCycle()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var tempDir = Directory.CreateTempSubdirectory("cairn-c1-archive-");
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Archive:RootPath"] = Path.Combine(tempDir.FullName, "archives"),
                ["Archive:BatchSize"] = "100",
                ["Archive:MaxBatchesPerRun"] = "1",
                ["Archive:MinFreeDiskBytes"] = "0",
                ["Archive:WorkerEnabled"] = "false",
                ["Diagnostics:LogDirectory"] = Path.Combine(tempDir.FullName, "logs")
            }).Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddSingleton(NpgsqlDataSource.Create(database.ConnectionString));
            services.AddDbContext<CairnDbContext>(options => options.UseNpgsql(database.ConnectionString).UseOpenIddict());
            services.AddCairnModules(config);
            services.RemoveAll<IStagingDiskSpaceProbe>();
            services.AddSingleton<IStagingDiskSpaceProbe>(new UnlimitedDiskProbe());
            await using var provider = services.BuildServiceProvider();

            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<CairnDbContext>();
                await db.Database.MigrateAsync(Ct);
                var old = DateTimeOffset.UtcNow.AddDays(-120);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO audit_events ("Id", "OccurredAt", "AuthMethod", "Method", "Path", "StatusCode", "IfNoneMatchPresent", "TraceId")
                    SELECT gen_random_uuid(), {old} + (g || ' seconds')::interval, 'loopback', 'GET', '/v1/workspaces', 200, false, 'trace-' || g
                    FROM generate_series(1, 200) AS g;
                    """, Ct);
            }

            var plannedDate = new DateOnly(2026, 12, 18);
            await using (var run1Scope = provider.CreateAsyncScope())
            {
                var archive = run1Scope.ServiceProvider.GetRequiredService<LogArchiveService>();
                var outcomes = await archive.RunAsync(new ArchiveRunRequest(Stream: LogStreamNames.AuditEvents),
                    triggerKind: "scheduled", triggeredByUserId: null, Ct, afterPublish: null, plannedDate: plannedDate);
                var outcome = Assert.Single(outcomes);
                Assert.True(outcome.Partial);
                Assert.Equal(100, outcome.ArchivedDbRows);
                Assert.Equal(1, outcome.BatchesCreated);

                var db = run1Scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var state = await db.LogArchiveRunStates.AsNoTracking()
                    .SingleAsync(x => x.Stream == LogStreamNames.AuditEvents && x.ScheduledDate == plannedDate, Ct);
                Assert.Equal("partial", state.State);
                Assert.Null(state.CompletedAt);

                Assert.True(await archive.HasOutstandingScheduledRunAsync(LogStreamNames.AuditEvents, plannedDate.AddDays(1), Ct));
                Assert.Equal(plannedDate, await archive.LatestOutstandingEarlierDateAsync(LogStreamNames.AuditEvents, plannedDate.AddDays(1), Ct));
            }

            // Second cycle with the exact same MaxBatchesPerRun = 1 drains the exact remaining 100 rows and completes the date.
            await using (var run2Scope = provider.CreateAsyncScope())
            {
                var archive = run2Scope.ServiceProvider.GetRequiredService<LogArchiveService>();
                var outcomes = await archive.RunAsync(new ArchiveRunRequest(Stream: LogStreamNames.AuditEvents),
                    triggerKind: "scheduled", triggeredByUserId: null, Ct, afterPublish: null, plannedDate: plannedDate);
                var outcome = Assert.Single(outcomes);
                Assert.False(outcome.Partial);
                Assert.Equal(100, outcome.ArchivedDbRows);

                var db = run2Scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                var state = await db.LogArchiveRunStates.AsNoTracking()
                    .SingleAsync(x => x.Stream == LogStreamNames.AuditEvents && x.ScheduledDate == plannedDate, Ct);
                Assert.Equal("completed", state.State);
                Assert.NotNull(state.CompletedAt);
                Assert.Equal(0, await db.AuditEvents.CountAsync(Ct));
                Assert.False(await archive.HasOutstandingScheduledRunAsync(LogStreamNames.AuditEvents, plannedDate.AddDays(1), Ct));
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ArchiveDefersIndexRunsWhenModelCallAttemptsIsPartialAndPreservesForeignKey()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var tempDir = Directory.CreateTempSubdirectory("cairn-c1-archive-defer-");
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Archive:RootPath"] = Path.Combine(tempDir.FullName, "archives"),
                ["Archive:BatchSize"] = "100",
                ["Archive:MaxBatchesPerRun"] = "1",
                ["Archive:MinFreeDiskBytes"] = "0",
                ["Archive:WorkerEnabled"] = "false",
                ["Diagnostics:LogDirectory"] = Path.Combine(tempDir.FullName, "logs")
            }).Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddSingleton(NpgsqlDataSource.Create(database.ConnectionString));
            services.AddDbContext<CairnDbContext>(options => options.UseNpgsql(database.ConnectionString).UseOpenIddict());
            services.AddCairnModules(config);
            services.RemoveAll<IStagingDiskSpaceProbe>();
            services.AddSingleton<IStagingDiskSpaceProbe>(new UnlimitedDiskProbe());
            await using var provider = services.BuildServiceProvider();

            var indexRunId = Guid.NewGuid();
            var old = DateTimeOffset.UtcNow.AddDays(-120);
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<CairnDbContext>();
                await db.Database.MigrateAsync(Ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO index_runs ("Id", "ResourceType", "ResourceId", "ResourceName", "TargetVersionId", "Attempt", "Outcome", "StartedAt", "FinishedAt", "SecurityCategories")
                    VALUES ({indexRunId}, 'file', gen_random_uuid(), 'old.md', gen_random_uuid(), 1, 1, {old}, {old.AddSeconds(1)}, ARRAY[]::text[]);

                    INSERT INTO model_call_attempts (
                        "Id", "LogicalCallId", "AttemptNo", "StartedAt", "FinishedAt", "DurationMs", "Outcome",
                        "CallPurpose", "Channel", "IndexRunId", "Provider", "RequestedModel", "UsageSource",
                        "PromptTokens", "PromptCacheHitTokens", "PromptCacheMissTokens", "CompletionTokens", "TotalTokens",
                        "InputBytes", "AudioDurationMs", "SelectedTools", "TraceId")
                    SELECT gen_random_uuid(), gen_random_uuid(), 1, {old} + (g || ' seconds')::interval, {old} + ((g + 1) || ' seconds')::interval,
                           10, 'succeeded', 'index_summary_scan', 'worker', {indexRunId}, 'deepseek', 'deepseek-flash', 'not_reported',
                           0, 0, 0, 0, 0, 0, 0, ARRAY[]::text[], 'trace-' || g
                    FROM generate_series(1, 150) AS g;
                    """, Ct);
            }

            var plannedDate = new DateOnly(2026, 12, 18);
            await using (var run1Scope = provider.CreateAsyncScope())
            {
                var archive = run1Scope.ServiceProvider.GetRequiredService<LogArchiveService>();
                var outcomes = await archive.RunAsync(new ArchiveRunRequest(Stream: "all"),
                    triggerKind: "scheduled", triggeredByUserId: null, Ct, afterPublish: null, plannedDate: plannedDate);
                var modelOutcome = outcomes.Single(o => o.Stream == LogStreamNames.ModelCallAttempts);
                var indexOutcome = outcomes.Single(o => o.Stream == LogStreamNames.IndexRuns);
                Assert.True(modelOutcome.Partial);
                Assert.Equal(100, modelOutcome.ArchivedDbRows);
                Assert.True(indexOutcome.Partial);
                Assert.Equal(0, indexOutcome.ArchivedDbRows);
                Assert.Equal("deferred_model_call_attempts_partial", indexOutcome.Error);

                var db = run1Scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                Assert.Equal(1, await db.IndexRuns.CountAsync(r => r.Id == indexRunId, Ct));
                var remainingAttempts = await db.ModelCallAttempts.AsNoTracking().ToListAsync(Ct);
                Assert.Equal(50, remainingAttempts.Count);
                Assert.All(remainingAttempts, a => Assert.Equal(indexRunId, a.IndexRunId));
                Assert.False(await db.LogArchiveRunStates.AnyAsync(
                    x => x.Stream == LogStreamNames.IndexRuns && x.ScheduledDate == plannedDate && x.State == "completed", Ct));
            }

            await using (var run2Scope = provider.CreateAsyncScope())
            {
                var archive = run2Scope.ServiceProvider.GetRequiredService<LogArchiveService>();
                var outcomes = await archive.RunAsync(new ArchiveRunRequest(Stream: "all"),
                    triggerKind: "scheduled", triggeredByUserId: null, Ct, afterPublish: null, plannedDate: plannedDate);
                var modelOutcome = outcomes.Single(o => o.Stream == LogStreamNames.ModelCallAttempts);
                var indexOutcome = outcomes.Single(o => o.Stream == LogStreamNames.IndexRuns);
                Assert.False(modelOutcome.Partial);
                Assert.Equal(50, modelOutcome.ArchivedDbRows);
                Assert.False(indexOutcome.Partial);
                Assert.Equal(1, indexOutcome.ArchivedDbRows);
                Assert.Null(indexOutcome.Error);

                var db = run2Scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                Assert.Equal(0, await db.ModelCallAttempts.CountAsync(Ct));
                Assert.Equal(0, await db.IndexRuns.CountAsync(Ct));
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static async Task<Guid> SeedPreUpgradeDocAsync(
        CairnDbContext db, Guid workspaceId, Guid parentId, Guid ownerId, string name,
        DateTimeOffset now, string? lastError, string risk, bool withChunk)
    {
        var nodeId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO file_nodes ("Id", "WorkspaceId", "ParentId", "Name", "NormalizedName", "Description", "Tags", "Kind", "CurrentRevisionId", "SortOrder", "TreeVersion", "CreatedAt")
            VALUES ({nodeId}, {workspaceId}, {parentId}, {name}, {name}, '', ARRAY[]::text[], 1, {revId}, 0, 0, {now});

            INSERT INTO file_revisions ("Id", "FileNodeId", "AuthorUserId", "RevisionNumber", "SourceKind", "BlobKey", "ContentType", "Length", "Sha256", "SecurityRiskLevel", "SecurityCategories", "CreatedAt")
            VALUES ({revId}, {nodeId}, {ownerId}, 1, 'unknown', {$"blob-{revId:N}"}, 'text/markdown', 10, {new string('0', 64)}, {risk}, ARRAY[]::text[], {now});

            INSERT INTO file_search_projections ("FileNodeId", "TargetRevisionId", "IndexedRevisionId", "Tags", "PolicyVersion", "State", "Attempts", "NextAttemptAt", "LastErrorCode", "SecurityRiskLevel", "SecurityCategories", "SecurityScannedAt", "UpdatedAt")
            VALUES ({nodeId}, {revId}, {revId}, ARRAY[]::text[], {DeepSeekSummaryClient.PolicyVersion}, 2, 0, {now}, {lastError}, {risk}, ARRAY[]::text[], {now}, {now});
            """, Ct);
        if (withChunk)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO file_search_chunks ("Id", "WorkspaceId", "FileNodeId", "RevisionId", "ChunkIndex", "HeadingPath", "ContentText", "ContentSha256", "ByteLength", "UpdatedAt")
                VALUES ({Guid.NewGuid()}, {workspaceId}, {nodeId}, {revId}, 0, 'H', 'body', {new string('1', 64)}, 4, {now});
                """, Ct);
        }
        return nodeId;
    }

    private static async Task AssertUsesIndexNoSeqScanAsync(
        NpgsqlConnection conn, string sql, string expectedIndex, params (string Name, object Value)[] parameters)
    {
        await using var tx = await conn.BeginTransactionAsync(Ct);
        await using var cmd = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + sql, conn, tx);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        var json = (string)(await cmd.ExecuteScalarAsync(Ct))!;
        await tx.RollbackAsync(Ct);
        using var doc = JsonDocument.Parse(json);
        var rootPlan = doc.RootElement[0].GetProperty("Plan");
        var nodeTypes = new List<string>();
        var indexNames = new List<string>();
        CollectPlanNodes(rootPlan, nodeTypes, indexNames);
        Assert.DoesNotContain("Seq Scan", nodeTypes);
        Assert.Contains(expectedIndex, indexNames);
    }

    private static void CollectPlanNodes(JsonElement node, List<string> nodeTypes, List<string> indexNames)
    {
        if (node.TryGetProperty("Node Type", out var nt) && nt.GetString() is { } type)
            nodeTypes.Add(type);
        if (node.TryGetProperty("Index Name", out var ix) && ix.GetString() is { } name)
            indexNames.Add(name);
        if (node.TryGetProperty("Plans", out var children))
            foreach (var child in children.EnumerateArray())
                CollectPlanNodes(child, nodeTypes, indexNames);
    }

    private sealed class BackfillRaceInterceptor : DbCommandInterceptor
    {
        private Action? pending;

        public void Arm(Action action) => pending = action;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (pending is { } action && command.CommandText.Contains("backfill-authority-reread", StringComparison.Ordinal))
            {
                pending = null;
                action();
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class UnlimitedDiskProbe : IStagingDiskSpaceProbe
    {
        public long? GetAvailableFreeSpace(string path) => 100L * 1024 * 1024 * 1024;
    }
}
