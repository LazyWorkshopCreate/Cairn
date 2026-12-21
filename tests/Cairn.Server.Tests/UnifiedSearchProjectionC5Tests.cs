using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Cairn.Server.Tests;

public sealed class UnifiedSearchProjectionC5Tests(SharedPostgresFixture postgres)
{
    private const string C4Migration = "20261220142825_AddTokenizedVectorsAndSiteSearchChunks";
    private const string C5MigrationSuffix = "_AddSearchDocumentsProjection";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration4ColdStartUpgradeFromC4RollbackAndSingleOwnerSchema()
    {
        await using (var cold = await postgres.RentEmptyDatabaseAsync(Ct))
        {
            await using var db = cold.CreateContext();
            await db.Database.MigrateAsync(Ct);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
            var applied = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
            Assert.Contains(applied, id => id.EndsWith(C5MigrationSuffix, StringComparison.Ordinal));

            var indexes = await db.Database.SqlQuery<string>($"""
                SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = 'public'
                """).ToListAsync(Ct);
            Assert.Contains("ux_search_docs_resource", indexes);
            Assert.Contains("ix_search_docs_vector_gin", indexes);
            Assert.Contains("ix_search_docs_tags_gin", indexes);
            Assert.Contains("ix_search_docs_title_trgm", indexes);
            Assert.Contains("ix_search_docs_container_type_updated", indexes);

            // DEC-07 legacy indexes retained.
            Assert.Contains(indexes, i => i.Contains("file_search_chunks_ContentText", StringComparison.Ordinal));
            Assert.Contains(indexes, i => i.Contains("file_search_projections_ExtractedText", StringComparison.Ordinal));

            // Strictly single-owner: exact 13-column allow-list.
            var columns = await db.Database.SqlQuery<string>($"""
                SELECT column_name AS "Value"
                FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'search_documents'
                """).ToListAsync(Ct);
            string[] expectedColumns =
            [
                "Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath",
                "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel",
                "LexicalRevisionId", "UpdatedAt", "SearchVector"
            ];
            Assert.Equal(expectedColumns.Order(StringComparer.Ordinal), columns.Order(StringComparer.Ordinal));
        }

        await using var upgrade = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var ctx = upgrade.CreateContext();
        var migrator = ctx.GetService<IMigrator>();
        await migrator.MigrateAsync(C4Migration, Ct);
        Assert.Equal(C4Migration, (await ctx.Database.GetAppliedMigrationsAsync(Ct)).Last());

        var now = DateTimeOffset.UtcNow;
        var ownerId = LocalOwner.OwnerId;
        var wsId = Guid.NewGuid();
        await ctx.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO local_owner ("Id", "DefaultWorkspaceId", "AuthVersion") VALUES ({ownerId}, NULL, 1);
            INSERT INTO workspaces ("Id", "OwnerUserId", "Name", "Description", "Tags", "MetadataVersion", "CreatedAt")
            VALUES ({wsId}, {ownerId}, 'LegacyC4Workspace', 'Pre-upgrade space', ARRAY['legacy']::text[], 0, {now});
            UPDATE local_owner SET "DefaultWorkspaceId" = {wsId} WHERE "Id" = {ownerId};
            """, Ct);

        await migrator.MigrateAsync(targetMigration: null, Ct);
        var writer = new SearchDocumentWriter(ctx, CjkBigramSearchTokenizer.Default);
        var bf = await writer.BackfillAsync(100, Ct);
        Assert.False(bf.PausedForFreeze);
        Assert.True(bf.ProcessedCount >= 1);
        Assert.True(await ctx.SearchDocuments.AnyAsync(d => d.ResourceType == "workspace" && d.ResourceId == wsId, Ct));

        await migrator.MigrateAsync(C4Migration, Ct);
        var hasSearchDocs = await ctx.Database.SqlQuery<bool>($"""
            SELECT to_regclass('public.search_documents') IS NOT NULL AS "Value"
            """).SingleAsync(Ct);
        Assert.False(hasSearchDocs);
        var triggerCount = await ctx.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value"
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            WHERE t.tgname LIKE 'trg_search_docs_%'
            """).SingleAsync(Ct);
        Assert.Equal(0, triggerCount);
        Assert.Equal("LegacyC4Workspace", await ctx.Workspaces.Where(w => w.Id == wsId).Select(w => w.Name).SingleAsync(Ct));
    }

    [Fact]
    public async Task ExplainProductionUnifiedSearchQueryUsesGinIndexesWithZeroSeqScan()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var setupDb = lease.CreateContext();
        await setupDb.Database.MigrateAsync(Ct);

        var now = DateTimeOffset.UtcNow;
        var ownerId = LocalOwner.OwnerId;
        var wsId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var targetDocId = Guid.NewGuid();
        var targetRevId = Guid.NewGuid();
        var targetNodeId = Guid.NewGuid();
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var needleVector = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', "needlealpha", 64), ('D', "独特锁定关键词", 128));

        await setupDb.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO local_owner ("Id", "DefaultWorkspaceId", "AuthVersion") VALUES ({ownerId}, NULL, 1);
            INSERT INTO workspaces ("Id", "OwnerUserId", "Name", "Description", "Tags", "MetadataVersion", "CreatedAt")
            VALUES ({wsId}, {ownerId}, 'ExplainWs', '', ARRAY[]::text[], 0, {now});
            UPDATE local_owner SET "DefaultWorkspaceId" = {wsId} WHERE "Id" = {ownerId};
            INSERT INTO file_nodes ("Id", "WorkspaceId", "ParentId", "Name", "NormalizedName", "Description", "Tags", "Kind", "SortOrder", "TreeVersion", "CreatedAt")
            VALUES
                ({rootId}, {wsId}, NULL, '', '', '', ARRAY[]::text[], 0, 0, 0, {now}),
                ({targetNodeId}, {wsId}, {rootId}, 'needle.md', 'needle.md', '', ARRAY[]::text[], 1, 1, 0, {now});
            INSERT INTO file_revisions ("Id", "FileNodeId", "RevisionNumber", "AuthorUserId", "BlobKey", "ContentType", "Length", "Sha256", "SourceKind", "CreatedAt")
            VALUES ({targetRevId}, {targetNodeId}, 1, {ownerId}, 'k1', 'text/markdown', 10, repeat('a', 64), 'web', {now});
            UPDATE file_nodes SET "CurrentRevisionId" = {targetRevId} WHERE "Id" = {targetNodeId};
            INSERT INTO file_search_projections (
                "FileNodeId", "TargetRevisionId", "IndexedRevisionId", "State", "Attempts", "NextAttemptAt", "UpdatedAt",
                "SecurityRiskLevel", "SecurityCategories", "SecurityScannedAt", "NeedsBackfill",
                "LexicalState", "LexicalRevisionId", "LexicalPolicyVersion", "LexicalAttempts", "LexicalNextAttemptAt",
                "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt", "Tags")
            VALUES ({targetNodeId}, {targetRevId}, {targetRevId}, 2, 1, {now}, {now}, 'none', ARRAY[]::text[], {now}, false,
                2, {targetRevId}, {DeepSeekSummaryClient.PolicyVersion}, 1, {now}, 2, 1, {now}, ARRAY[]::text[]);
            INSERT INTO sites ("Id", "OwnerUserId", "Title", "Description", "Tags", "MetadataVersion", "IsPublic", "PublicLinksOnly", "SharingGeneration", "CreatedAt")
            VALUES ({siteId}, {ownerId}, 'ExplainSite', '', ARRAY[]::text[], 0, false, false, 0, {now});
            INSERT INTO site_releases ("Id", "SiteId", "AuthorUserId", "CreatedAt", "SecurityRiskLevel", "SecurityCategories", "SecurityTags")
            VALUES ({releaseId}, {siteId}, {ownerId}, {now}, 'none', ARRAY[]::text[], ARRAY[]::text[]);
            UPDATE sites SET "CurrentReleaseId" = {releaseId} WHERE "Id" = {siteId};
            INSERT INTO site_search_projections (
                "SiteId", "TargetReleaseId", "IndexedReleaseId", "State", "Attempts", "NextAttemptAt", "UpdatedAt",
                "SecurityRiskLevel", "SecurityCategories", "SecurityScannedAt", "NeedsBackfill",
                "LexicalState", "LexicalReleaseId", "LexicalPolicyVersion", "LexicalAttempts", "LexicalNextAttemptAt",
                "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt", "Tags")
            VALUES ({siteId}, {releaseId}, {releaseId}, 2, 1, {now}, {now}, 'none', ARRAY[]::text[], {now}, false,
                2, {releaseId}, {SiteSearchProjection.CurrentPolicyVersion}, 1, {now}, 2, 1, {now}, ARRAY[]::text[]);
            """, Ct);

        await using var conn = new NpgsqlConnection(lease.ConnectionString);
        await conn.OpenAsync(Ct);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO search_documents ("Id", "ResourceType", "ResourceId", "ContainerId", "Title", "SnippetSource", "Tags", "SecurityRiskLevel", "LexicalRevisionId", "UpdatedAt", "SearchVector")
                VALUES
                    (@id, 'document', @resId, @wsId, 'needlealpha 锁定', '独特锁定关键词', ARRAY[]::text[], 'none', @revId, @now, @needleVec),
                    (gen_random_uuid(), 'site', @siteId, @siteId, 'ExplainSite needlealpha', '站点正文摘要', ARRAY[]::text[], 'none', @relId, @now, @needleVec);
                INSERT INTO search_documents ("Id", "ResourceType", "ResourceId", "ContainerId", "Title", "SnippetSource", "Tags", "SecurityRiskLevel", "LexicalRevisionId", "UpdatedAt", "SearchVector")
                SELECT gen_random_uuid(), 'document', gen_random_uuid(), @wsId, 'doc-' || g || '-item-' || (g % 97), 'filler body ' || g || ' ' || repeat('lorem ipsum dolor sit amet ', 10), ARRAY[]::text[], 'none', NULL, @now - (g || ' seconds')::interval,
                    to_tsvector('simple', 'item_' || g || ' topic_' || (g % 311) || ' alpha_' || (g % 503))
                FROM generate_series(1, 9998) AS g;
                INSERT INTO file_search_chunks ("Id", "WorkspaceId", "FileNodeId", "RevisionId", "ChunkIndex", "HeadingPath", "ContentText", "ContentSha256", "ByteLength", "TokenizedVector", "UpdatedAt")
                SELECT gen_random_uuid(), @wsId, @resId, @revId, g, '', CASE WHEN g = 1 THEN '独特锁定关键词 needlealpha' ELSE 'filler chunk ' || g || ' ' || repeat('alpha beta gamma delta ', 10) END, repeat('b', 64), 250,
                    CASE WHEN g = 1 THEN @needleVec ELSE to_tsvector('simple', 'chunk_' || g || ' sec_' || (g % 277) || ' beta_' || (g % 419)) END, @now
                FROM generate_series(0, 4999) AS g;
                INSERT INTO site_search_chunks ("Id", "SiteId", "ReleaseId", "PagePath", "ChunkIndex", "HeadingPath", "ContentText", "ContentSha256", "ByteLength", "SearchVector", "UpdatedAt")
                SELECT gen_random_uuid(), @siteId, @relId, 'page-' || g || '.html', 0, '', CASE WHEN g = 1 THEN '独特锁定关键词 needlealpha' ELSE 'filler site ' || g || ' ' || repeat('omega sigma theta ', 10) END, repeat('c', 64), 250,
                    CASE WHEN g = 1 THEN @needleVec ELSE to_tsvector('simple', 'site_' || g || ' psec_' || (g % 281) || ' gamma_' || (g % 431)) END, @now
                FROM generate_series(0, 4999) AS g;
                """;
            cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = targetDocId });
            cmd.Parameters.Add(new NpgsqlParameter("resId", NpgsqlDbType.Uuid) { Value = targetNodeId });
            cmd.Parameters.Add(new NpgsqlParameter("wsId", NpgsqlDbType.Uuid) { Value = wsId });
            cmd.Parameters.Add(new NpgsqlParameter("revId", NpgsqlDbType.Uuid) { Value = targetRevId });
            cmd.Parameters.Add(new NpgsqlParameter("siteId", NpgsqlDbType.Uuid) { Value = siteId });
            cmd.Parameters.Add(new NpgsqlParameter("relId", NpgsqlDbType.Uuid) { Value = releaseId });
            cmd.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
            cmd.Parameters.Add(new NpgsqlParameter("needleVec", NpgsqlDbType.TsVector) { Value = needleVector });
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        foreach (var table in new[] { "search_documents", "file_search_chunks", "site_search_chunks", "file_search_projections", "site_search_projections" })
        {
            await using var analyze = conn.CreateCommand();
            analyze.CommandText = $"VACUUM ANALYZE {table};";
            await analyze.ExecuteNonQueryAsync(Ct);
        }

        // Capture the EXACT production SQL + parameters emitted by UnifiedSearchService.SearchAsync.
        var interceptor = new SearchSqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql(lease.ConnectionString)
            .AddInterceptors(interceptor)
            .Options;
        await using var capturedDb = new CairnDbContext(options);
        var search = new UnifiedSearchService(capturedDb, new ProjectAccessService(capturedDb), tokenizer, new TestClock(now));
        var cursor = UnifiedSearchService.EncodeCursor(10.0, now, Guid.Empty, now);
        var res = await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "needlealpha", Cursor: cursor, Limit: 10), Ct);
        Assert.NotEmpty(res.Results);
        Assert.NotNull(interceptor.CapturedSql);
        Assert.Contains("matched_ids", interceptor.CapturedSql, StringComparison.Ordinal);

        await using (var show = conn.CreateCommand())
        {
            show.CommandText = "SHOW enable_seqscan;";
            Assert.Equal("on", (string)(await show.ExecuteScalarAsync(Ct))!);
        }

        await using var explainCmd = conn.CreateCommand();
        explainCmd.CommandText = "EXPLAIN (FORMAT JSON)\n" + interceptor.CapturedSql;
        foreach (var p in interceptor.CapturedParameters)
            explainCmd.Parameters.Add(p);

        var planJson = (string)(await explainCmd.ExecuteScalarAsync(Ct))!;
        using var doc = JsonDocument.Parse(planJson);
        var seqScans = new List<string>();
        var ginIndexes = new HashSet<string>(StringComparer.Ordinal);
        InspectPlan(doc.RootElement[0].GetProperty("Plan"), seqScans, ginIndexes);

        Assert.True(
            !seqScans.Contains("search_documents") && !seqScans.Contains("file_search_chunks") && !seqScans.Contains("site_search_chunks"),
            $"Unexpected Seq Scan(s) [{string.Join(", ", seqScans)}]. SQL:\n{interceptor.CapturedSql}\nPlan:\n{planJson}");
        Assert.Contains("ix_search_docs_vector_gin", ginIndexes);
        Assert.Contains("ix_search_docs_title_trgm", ginIndexes);
        Assert.Contains("ix_file_search_chunks_tokenized_gin", ginIndexes);
        Assert.Contains("ix_site_search_chunks_vector_gin", ginIndexes);
    }

    private sealed class SearchSqlCaptureInterceptor : DbCommandInterceptor
    {
        public string? CapturedSql { get; private set; }
        public List<NpgsqlParameter> CapturedParameters { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (CapturedSql is null && command.CommandText.Contains("WITH matched_ids AS", StringComparison.Ordinal))
            {
                CapturedSql = command.CommandText;
                foreach (DbParameter p in command.Parameters)
                {
                    if (p is NpgsqlParameter np)
                        CapturedParameters.Add(np.Clone());
                }
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static void InspectPlan(JsonElement node, List<string> seqScans, HashSet<string> indexNames)
    {
        if (node.TryGetProperty("Node Type", out var nt))
        {
            var type = nt.GetString();
            if (type == "Seq Scan" && node.TryGetProperty("Relation Name", out var rel))
                seqScans.Add(rel.GetString()!);
            if (node.TryGetProperty("Index Name", out var idx) && idx.GetString() is { } name)
                indexNames.Add(name);
        }
        if (node.TryGetProperty("Plans", out var plans))
        {
            foreach (var child in plans.EnumerateArray())
                InspectPlan(child, seqScans, indexNames);
        }
    }

    [Fact]
    public async Task SyncUpsertsTaskProgressWithAttachmentCapSubtreePathsDeadlockRunEndingAndRealProjectArchive()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = lease.CreateContext();
        await db.Database.MigrateAsync(Ct);

        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var writer = new SearchDocumentWriter(db, tokenizer);
        var tree = new FileTreeService(db, clock);
        var wsService = new PersonalWorkspaceService(db, tree, clock, writer);
        var projectAccess = new ProjectAccessService(db);
        var siteAccess = new SiteAccessService(db, new SiteWriteCheckpoint());
        var config = new ConfigurationBuilder().Build();
        var urls = new CanonicalUrlBuilder(new CanonicalOriginResolver(new HttpContextAccessor(), config));
        var instructions = new ResourceAgentInstructionService(db, new WorkspaceAccessService(db), projectAccess, siteAccess, clock);
        var search = new UnifiedSearchService(db, projectAccess, tokenizer, clock);

        var ownerId = LocalOwner.OwnerId;
        await wsService.SeedAsync(Ct);
        var ws = await db.Workspaces.AsNoTracking().SingleAsync(Ct);
        Assert.True(await db.SearchDocuments.AnyAsync(d => d.ResourceType == "workspace" && d.ResourceId == ws.Id, Ct));

        var projService = new ProjectService(db, projectAccess, clock, urls, instructions, searchDocs: writer);
        var source = new RequestSourceAttribution(ownerId, "web", "web");
        var parentProj = await projService.CreateAsync(source, new CreateProjectRequest(Guid.NewGuid(), null, "AlphaProj", "Parent desc", null, null), Ct);
        var childProj = await projService.CreateAsync(source, new CreateProjectRequest(Guid.NewGuid(), parentProj.ProjectId, "BetaSub", "Child desc", null, null), Ct);
        var archiveProj = await projService.CreateAsync(source, new CreateProjectRequest(Guid.NewGuid(), null, "ArchiveMeProj", "Will be archived", null, null), Ct);

        var refResolver = new TaskReferenceResolver(db, projectAccess);
        var attachments = new TaskAttachmentService(db, projectAccess, new NoOpBlobStore(), new UploadStagingBudget(config), clock, config);
        var reqService = new RequirementCommandService(db, projectAccess, clock, refResolver, attachments, urls, searchDocs: writer);
        using var reqBody = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            clientRequestId = Guid.NewGuid(),
            title = "需求锁定方案",
            description = "统一锁定流程与权限边界",
            tags = new[] { "security", "v1" }
        }));
        var reqRes = await reqService.CreateAsync(childProj.ProjectId, source, reqBody.RootElement, Ct);

        var taskService = new TaskCommandService(db, projectAccess, refResolver, clock, attachments: attachments, searchDocs: writer);
        using var taskBody = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            clientRequestId = Guid.NewGuid(),
            title = "并发检测",
            description = "排查死锁。",
            requirementId = reqRes.RequirementId,
            tags = new[] { "backend" }
        }));
        var taskRes = await taskService.CreateAsync(childProj.ProjectId, source, taskBody.RootElement, Ct);

        // Append 24 plain progress notes, then a 25th note WITH a staged event attachment (triggers db.SaveChangesAsync).
        // All 20 most recent DISTINCT notes (06..25) MUST remain searchable (no duplicate flush dropping note 06!).
        var etag = taskRes.Etag;
        for (var i = 1; i <= 24; i++)
        {
            clock.Now = clock.Now.AddMinutes(1);
            using var noteBody = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                clientRequestId = Guid.NewGuid(),
                kind = "progress",
                note = $"progressmarker_{i:D2} 更新说明"
            }));
            var updated = await taskService.UpdateAsync(childProj.ProjectId, taskRes.TaskId, source, etag, noteBody.RootElement, Ct);
            etag = updated.Etag;
        }
        var attId = Guid.NewGuid();
        db.TaskAttachments.Add(new TaskAttachment
        {
            Id = attId, ProjectId = childProj.ProjectId, ScopeKind = "staged",
            UploadedBy = ownerId, FileName = "diag.txt", ContentType = "text/plain",
            PreviewKind = "text", SizeBytes = 5, Sha256 = new string('d', 64), BlobKey = "att/diag",
            UploadedAt = clock.Now, ExpiresAt = clock.Now.AddHours(1)
        });
        await db.SaveChangesAsync(Ct);
        clock.Now = clock.Now.AddMinutes(1);
        using (var note25Body = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            clientRequestId = Guid.NewGuid(),
            kind = "progress",
            note = "progressmarker_25 带附件进度说明",
            eventAttachmentIds = new[] { attId }
        })))
        {
            await taskService.UpdateAsync(childProj.ProjectId, taskRes.TaskId, source, etag, note25Body.RootElement, Ct);
        }

        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "progressmarker_05"), Ct)).Results);
        Assert.Contains((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "progressmarker_06"), Ct)).Results, h => h.TaskId == taskRes.TaskId);
        var taskHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "progressmarker_25"), Ct)).Results, h => h.TaskId == taskRes.TaskId);
        Assert.Equal("AlphaProj / BetaSub", taskHit.Path);
        Assert.Equal(reqRes.RequirementId, taskHit.RequirementId);
        Assert.Equal(childProj.ProjectId, taskHit.ProjectId);

        // True run-ending single-char CJK query "锁" matches BOTH "锁定" (leading) AND "排查死锁。" (run-ending).
        var cjkHits = await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "锁"), Ct);
        Assert.Contains(cjkHits.Results, h => h.Type == "requirement" && h.RequirementId == reqRes.RequirementId);
        Assert.Contains(cjkHits.Results, h => h.Type == "task" && h.TaskId == taskRes.TaskId);

        // Rename parent project refreshes subtree CanonicalPath.
        await projService.UpdateAsync(source, parentProj.ProjectId, parentProj.Etag,
            new UpdateProjectRequest(Guid.NewGuid(), "GammaProj", null, null, null, null, null), Ct);
        Assert.Equal("GammaProj / BetaSub", (await db.SearchDocuments.AsNoTracking()
            .SingleAsync(d => d.ResourceType == "task" && d.ResourceId == taskRes.TaskId, Ct)).CanonicalPath);
        Assert.Equal("GammaProj / BetaSub", (await db.SearchDocuments.AsNoTracking()
            .SingleAsync(d => d.ResourceType == "requirement" && d.ResourceId == reqRes.RequirementId, Ct)).CanonicalPath);

        // Real ProjectService.ArchiveAsync removes project from search_documents.
        Assert.Contains((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "ArchiveMeProj"), Ct)).Results,
            h => h.ProjectId == archiveProj.ProjectId);
        await projService.ArchiveAsync(source, archiveProj.ProjectId, archiveProj.Etag,
            new ArchiveProjectRequest(Guid.NewGuid()), Ct);
        Assert.False(await db.SearchDocuments.AnyAsync(d => d.ResourceType == "project" && d.ResourceId == archiveProj.ProjectId, Ct));
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "ArchiveMeProj"), Ct)).Results);

        // Format-only query without tag returns empty (never full scope).
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "\u200B"), Ct)).Results);
    }

    [Fact]
    public async Task SecurityIsolationReusedMetadataPendingEnrichmentDeletedRowsAndConcurrentBackfillGuard()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = lease.CreateContext();
        await db.Database.MigrateAsync(Ct);

        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var writer = new SearchDocumentWriter(db, tokenizer);
        var tree = new FileTreeService(db, clock);
        var wsService = new PersonalWorkspaceService(db, tree, clock, writer);
        var projectAccess = new ProjectAccessService(db);
        var search = new UnifiedSearchService(db, projectAccess, tokenizer, clock);
        var ownerId = LocalOwner.OwnerId;

        await wsService.SeedAsync(Ct);
        var ws1 = await db.Workspaces.AsNoTracking().SingleAsync(Ct);
        var ws2 = await wsService.CreateAsync(ownerId, "SecondSpace", "other workspace", ["other"], Ct);
        var root1 = await tree.EnsureRootAsync(ws1.Id, Ct);
        var root2 = await tree.EnsureRootAsync(ws2.Id, Ct);

        // Seed 1 verified document + chunk AND 1 verified site + chunk.
        var docId = Guid.NewGuid();
        var docRevId = Guid.NewGuid();
        var docPrevRevId = Guid.NewGuid();
        var docNode = new FileNode
        {
            Id = docId, WorkspaceId = ws1.Id, ParentId = root1.Id,
            Name = "secguard-doc-title.md", NormalizedName = "secguard-doc-title.md",
            Description = "human safe doc desc", Tags = ["doc-human-tag"],
            Kind = FileNodeKind.Markdown, SortOrder = 1, CreatedAt = clock.Now
        };
        var docRevPrev = new FileRevision
        {
            Id = docPrevRevId, FileNodeId = docId, RevisionNumber = 1, AuthorUserId = ownerId,
            BlobKey = "b/d1", ContentType = "text/markdown", Length = 20,
            Sha256 = new string('1', 64), SourceKind = "web", CreatedAt = clock.Now.AddMinutes(-5)
        };
        var docRevCur = new FileRevision
        {
            Id = docRevId, FileNodeId = docId, RevisionNumber = 2, AuthorUserId = ownerId,
            BlobKey = "b/d2", ContentType = "text/markdown", Length = 20,
            Sha256 = new string('1', 64), SourceKind = "web", CreatedAt = clock.Now
        };
        docNode.CurrentRevisionId = docRevId;
        db.FileNodes.Add(docNode);
        db.FileRevisions.AddRange(docRevPrev, docRevCur);

        // Equal-hash metadata reuse: GeneratedRevisionId points to docPrevRevId while State=Complete & IndexedRevisionId=docRevId.
        const string docBody = "secret_doc_body_token";
        const string docSummary = "reused_doc_summary_token";
        db.FileSearchProjections.Add(new FileSearchProjection
        {
            FileNodeId = docId, TargetRevisionId = docRevId, IndexedRevisionId = docRevId,
            GeneratedRevisionId = docPrevRevId, LexicalRevisionId = docRevId,
            State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            PolicyVersion = DeepSeekSummaryClient.PolicyVersion,
            LexicalPolicyVersion = DeepSeekSummaryClient.PolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = docBody, Summary = docSummary, Tags = ["doc-gen-tag"],
            UpdatedAt = clock.Now, NextAttemptAt = clock.Now,
            LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        db.FileSearchChunks.Add(new FileSearchChunk
        {
            Id = Guid.NewGuid(), WorkspaceId = ws1.Id, FileNodeId = docId, RevisionId = docRevId,
            ChunkIndex = 0, HeadingPath = "SecHeading", ContentText = docBody,
            ContentSha256 = new string('a', 64), ByteLength = docBody.Length,
            TokenizedVector = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('D', docBody, 64)),
            UpdatedAt = clock.Now
        });

        // Site + site chunk.
        var siteId = Guid.NewGuid();
        var relId = Guid.NewGuid();
        var site = new Site
        {
            Id = siteId, OwnerUserId = ownerId, Title = "secguard-site-title",
            Description = "human safe site desc", Tags = ["site-human-tag"],
            MetadataVersion = 0, CurrentReleaseId = relId, CreatedAt = clock.Now
        };
        db.Sites.Add(site);
        db.SiteReleases.Add(new SiteRelease { Id = relId, SiteId = siteId, AuthorUserId = ownerId, CreatedAt = clock.Now });
        const string siteBody = "secret_site_body_token";
        const string siteSummary = "site_summary_token";
        db.SiteSearchProjections.Add(new SiteSearchProjection
        {
            SiteId = siteId, TargetReleaseId = relId, IndexedReleaseId = relId,
            GeneratedReleaseId = relId, LexicalReleaseId = relId,
            State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            PolicyVersion = SiteSearchProjection.CurrentPolicyVersion,
            LexicalPolicyVersion = SiteSearchProjection.CurrentPolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = siteBody, Summary = siteSummary, Tags = ["site-gen-tag"],
            UpdatedAt = clock.Now, NextAttemptAt = clock.Now,
            LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        db.SiteSearchChunks.Add(new SiteSearchChunk
        {
            Id = Guid.NewGuid(), SiteId = siteId, ReleaseId = relId,
            PagePath = "deep/page.html", ChunkIndex = 0, HeadingPath = "SiteHeading",
            ContentText = siteBody, ContentSha256 = new string('b', 64), ByteLength = siteBody.Length,
            SearchVector = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('D', siteBody, 64)),
            UpdatedAt = clock.Now
        });

        // Also seed a deleted file with stale search_documents row.
        var deletedId = Guid.NewGuid();
        db.FileNodes.Add(new FileNode
        {
            Id = deletedId, WorkspaceId = ws1.Id, ParentId = root1.Id,
            Name = "deleted-ghost.md", NormalizedName = "deleted-ghost.md",
            Description = "ghost", Tags = [], Kind = FileNodeKind.Markdown,
            SortOrder = 2, CreatedAt = clock.Now, DeletedAt = clock.Now
        });
        await db.SaveChangesAsync(Ct);

        // Backfill preserves equal-hash reused metadata (doc-gen-tag + docSummary) for docId!
        var bf = await writer.BackfillAsync(100, overwriteExisting: false, Ct);
        Assert.False(bf.PausedForFreeze);
        var docSd = await db.SearchDocuments.AsNoTracking().SingleAsync(d => d.ResourceId == docId, Ct);
        Assert.Contains("doc-gen-tag", docSd.Tags);
        Assert.Equal(docSummary, docSd.SnippetSource);
        Assert.False(await db.SearchDocuments.AnyAsync(d => d.ResourceId == deletedId, Ct));

        // Baseline: doc & site match title, body, human tag, generated tag, and chunk metadata.
        var docHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: docBody), Ct)).Results);
        Assert.Equal("SecHeading", docHit.HeadingPath);
        Assert.Equal(docSummary, docHit.Summary);
        var siteHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: siteBody), Ct)).Results);
        Assert.Equal("deep/page.html", siteHit.PagePath);
        Assert.Equal("SiteHeading", siteHit.HeadingPath);
        Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-gen-tag"), Ct)).Results);
        Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-gen-tag"), Ct)).Results);

        // A) Clear SecurityScannedAt on BOTH doc & site -> title/body/generated-tag blocked, human tag returns ONLY human description (no cached SnippetSource!).
        await db.FileSearchProjections.Where(p => p.FileNodeId == docId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SecurityScannedAt, (DateTimeOffset?)null), Ct);
        await db.SiteSearchProjections.Where(p => p.SiteId == siteId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SecurityScannedAt, (DateTimeOffset?)null), Ct);

        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "secguard-doc-title"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: docBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-gen-tag"), Ct)).Results);
        var docHumanUnscanned = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-human-tag"), Ct)).Results);
        Assert.Equal("human safe doc desc", docHumanUnscanned.Snippet);
        Assert.Null(docHumanUnscanned.Summary);
        Assert.Null(docHumanUnscanned.HeadingPath);

        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "secguard-site-title"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: siteBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-gen-tag"), Ct)).Results);
        var siteHumanUnscanned = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-human-tag"), Ct)).Results);
        Assert.Equal("human safe site desc", siteHumanUnscanned.Snippet);
        Assert.Null(siteHumanUnscanned.Summary);
        Assert.Null(siteHumanUnscanned.PagePath);

        // B) Expire LexicalPolicyVersion -> title/body/generated-tag blocked, human tag leaks ZERO Summary/GeneratedTags/SnippetSource.
        await db.FileSearchProjections.Where(p => p.FileNodeId == docId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SecurityScannedAt, clock.Now).SetProperty(p => p.LexicalPolicyVersion, "old"), Ct);
        await db.SiteSearchProjections.Where(p => p.SiteId == siteId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SecurityScannedAt, clock.Now).SetProperty(p => p.LexicalPolicyVersion, "old"), Ct);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: docBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: siteBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "secguard-doc-title"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "secguard-site-title"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-gen-tag"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-gen-tag"), Ct)).Results);
        var docExpiredHuman = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-human-tag"), Ct)).Results);
        Assert.Null(docExpiredHuman.Summary);
        Assert.Empty(docExpiredHuman.GeneratedTags);
        Assert.Equal("human safe doc desc", docExpiredHuman.Snippet);
        Assert.Null(docExpiredHuman.HeadingPath);
        var siteExpiredHuman = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-human-tag"), Ct)).Results);
        Assert.Null(siteExpiredHuman.Summary);
        Assert.Empty(siteExpiredHuman.GeneratedTags);
        Assert.Equal("human safe site desc", siteExpiredHuman.Snippet);
        Assert.Null(siteExpiredHuman.PagePath);
        Assert.Null(siteExpiredHuman.HeadingPath);

        // C) Escalate to RiskHigh -> title/body/generated-tag blocked, human tag leaks ZERO cached snippet/summary/pagePath.
        await db.FileSearchProjections.Where(p => p.FileNodeId == docId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.LexicalPolicyVersion, DeepSeekSummaryClient.PolicyVersion)
                .SetProperty(p => p.SecurityRiskLevel, ContentSecurityScanner.RiskHigh), Ct);
        await db.SiteSearchProjections.Where(p => p.SiteId == siteId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.LexicalPolicyVersion, SiteSearchProjection.CurrentPolicyVersion)
                .SetProperty(p => p.SecurityRiskLevel, ContentSecurityScanner.RiskHigh), Ct);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: docBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: siteBody), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-gen-tag"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "site-gen-tag"), Ct)).Results);
        var docHigh = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "doc-human-tag"), Ct)).Results);
        Assert.Equal("human safe doc desc", docHigh.Snippet);
        Assert.Null(docHigh.Summary);
        Assert.Equal(ContentSecurityScanner.RiskHigh, docHigh.SecurityRiskLevel);

        // D) Changed content with pending enrichment: Fast Lane RefreshFileLexicalAsync MUST NOT republish old summary/tags!
        await db.FileSearchProjections.Where(p => p.FileNodeId == docId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.SecurityRiskLevel, ContentSecurityScanner.RiskNone)
                .SetProperty(p => p.State, FileIndexState.Pending)
                .SetProperty(p => p.Summary, "stale_old_summary")
                .SetProperty(p => p.Tags, new[] { "stale-old-tag" }), Ct);
        await writer.RefreshFileLexicalAsync(docId, docRevId, "fresh_lexical_body", ContentSecurityScanner.RiskNone, true, Ct);
        var afterFast = await db.SearchDocuments.AsNoTracking().SingleAsync(d => d.ResourceId == docId, Ct);
        Assert.DoesNotContain("stale-old-tag", afterFast.Tags);
        Assert.DoesNotContain("stale_old_summary", afterFast.SnippetSource);

        // E) Concurrent backfill guard: live rename or delete is NEVER overwritten or resurrected by BackfillAsync.
        var renamedWs = await wsService.CreateAsync(ownerId, "LiveNameV1", "desc", [], Ct);
        await db.Workspaces.Where(w => w.Id == renamedWs.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Name, "LiveNameV2").SetProperty(w => w.MetadataVersion, 1L), Ct);
        await writer.UpsertWorkspaceAsync(renamedWs.Id, Ct);
        await writer.BackfillAsync(100, overwriteExisting: false, Ct);
        Assert.Equal("LiveNameV2", (await db.SearchDocuments.AsNoTracking().SingleAsync(d => d.ResourceId == renamedWs.Id, Ct)).Title);

        // Stale row in search_documents for a soft-deleted file is NEVER returned by UnifiedSearchService.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO search_documents ("Id", "ResourceType", "ResourceId", "ContainerId", "Title", "SnippetSource", "Tags", "SecurityRiskLevel", "UpdatedAt", "SearchVector")
            VALUES (gen_random_uuid(), 'document', {deletedId}, {ws1.Id}, 'deleted-ghost.md', 'ghost', ARRAY[]::text[], 'none', {clock.Now}, {CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', "deleted-ghost", 16))})
            """, Ct);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "deleted-ghost"), Ct)).Results);

        // F) Atomic transaction rollback: failing projection write inside ExecuteAtomicAsync rolls back source mutation.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
            {
                await db.Workspaces.Where(w => w.Id == ws2.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.Name, "ShouldRollBack"), ct);
                throw new InvalidOperationException("simulated projection failure");
            }, Ct);
        });
        Assert.Equal("SecondSpace", await db.Workspaces.AsNoTracking().Where(w => w.Id == ws2.Id).Select(w => w.Name).SingleAsync(Ct));
    }

    [Fact]
    public async Task TiedScoreCursorPaginationWorkspaceScopeAndWriteFreezeBackfill()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = lease.CreateContext();
        await db.Database.MigrateAsync(Ct);

        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var writer = new SearchDocumentWriter(db, tokenizer);
        var tree = new FileTreeService(db, clock);
        var wsService = new PersonalWorkspaceService(db, tree, clock, writer);
        var projectAccess = new ProjectAccessService(db);
        var search = new UnifiedSearchService(db, projectAccess, tokenizer, clock);
        var ownerId = LocalOwner.OwnerId;

        await wsService.SeedAsync(Ct);
        var ws1 = await db.Workspaces.AsNoTracking().SingleAsync(Ct);
        var ws2 = await wsService.CreateAsync(ownerId, "SecondSpace", "other workspace", ["other"], Ct);
        var root1 = await tree.EnsureRootAsync(ws1.Id, Ct);
        var root2 = await tree.EnsureRootAsync(ws2.Id, Ct);

        for (var i = 0; i < 5; i++)
        {
            var node = new FileNode
            {
                Id = Guid.NewGuid(), WorkspaceId = ws1.Id, ParentId = root1.Id,
                Name = $"tied-note-{i}.md", NormalizedName = $"tied-note-{i}.md",
                Description = "identical tied description", Tags = ["tiedtag"],
                Kind = FileNodeKind.Markdown, SortOrder = i + 1, CreatedAt = clock.Now
            };
            var rev = new FileRevision
            {
                Id = Guid.NewGuid(), FileNodeId = node.Id, RevisionNumber = 1, AuthorUserId = ownerId,
                BlobKey = $"b/{i}", ContentType = "text/markdown", Length = 10,
                Sha256 = new string('a', 64), SourceKind = "web", CreatedAt = clock.Now
            };
            node.CurrentRevisionId = rev.Id;
            db.FileNodes.Add(node);
            db.FileRevisions.Add(rev);
        }
        var htmlNode = new FileNode
        {
            Id = Guid.NewGuid(), WorkspaceId = ws2.Id, ParentId = root2.Id,
            Name = "tied-page.html", NormalizedName = "tied-page.html",
            Description = "html doc", Tags = ["tiedtag"],
            Kind = FileNodeKind.Html, SortOrder = 1, CreatedAt = clock.Now
        };
        var htmlRev = new FileRevision
        {
            Id = Guid.NewGuid(), FileNodeId = htmlNode.Id, RevisionNumber = 1, AuthorUserId = ownerId,
            BlobKey = "b/html", ContentType = "text/html", Length = 10,
            Sha256 = new string('b', 64), SourceKind = "web", CreatedAt = clock.Now
        };
        htmlNode.CurrentRevisionId = htmlRev.Id;
        db.FileNodes.Add(htmlNode);
        db.FileRevisions.Add(htmlRev);
        await db.SaveChangesAsync(Ct);

        var freeze = new WriteFreeze();
        var freezeWriter = new SearchDocumentWriter(db, tokenizer, freeze);
        using (var held = await freeze.FreezeAsync(Ct))
        {
            var paused = await freezeWriter.BackfillAsync(100, Ct);
            Assert.True(paused.PausedForFreeze);
            Assert.Equal(0, paused.ProcessedCount);
        }

        var run1 = await freezeWriter.BackfillAsync(100, Ct);
        Assert.False(run1.PausedForFreeze);
        var count1 = await db.SearchDocuments.CountAsync(Ct);
        var run2 = await freezeWriter.BackfillAsync(100, Ct);
        Assert.False(run2.PausedForFreeze);
        Assert.Equal(0, run2.ProcessedCount);
        Assert.Equal(count1, await db.SearchDocuments.CountAsync(Ct));

        var collected = new List<Guid>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var res = await search.SearchAsync(new UnifiedSearchRequest(
                ownerId, Tag: "tiedtag", Type: "DOCUMENT", Cursor: cursor, Limit: 2), Ct);
            collected.AddRange(res.Results.Select(r => r.FileNodeId!.Value));
            clock.Now = clock.Now.AddDays(5);
            if (!res.HasMore)
            {
                Assert.Null(res.NextCursor);
                break;
            }
            Assert.NotNull(res.NextCursor);
            cursor = res.NextCursor;
        }
        Assert.Equal(6, collected.Count);
        Assert.Equal(6, collected.Distinct().Count());

        var scoped = await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "tiedtag", WorkspaceId: ws1.Id), Ct);
        Assert.Equal(5, scoped.Results.Count);
        Assert.DoesNotContain(scoped.Results, r => r.FileNodeId == htmlNode.Id);

        var mdOnly = await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "tiedtag", Type: "markdown"), Ct);
        Assert.Equal(5, mdOnly.Results.Count);
        var htmlOnly = await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "tiedtag", Type: "html"), Ct);
        Assert.Single(htmlOnly.Results);
        Assert.Equal(htmlNode.Id, htmlOnly.Results[0].FileNodeId);
    }

    [Fact]
    public async Task Round2MissingProjectionStaleRevisionAndSurrogatePathBoundary()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var db = lease.CreateContext();
        await db.Database.MigrateAsync(Ct);

        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var writer = new SearchDocumentWriter(db, tokenizer);
        var tree = new FileTreeService(db, clock);
        var wsService = new PersonalWorkspaceService(db, tree, clock, writer);
        var search = new UnifiedSearchService(db, new ProjectAccessService(db), tokenizer, clock);
        var ownerId = LocalOwner.OwnerId;

        await wsService.SeedAsync(Ct);
        var ws = await db.Workspaces.AsNoTracking().SingleAsync(Ct);
        var root = await tree.EnsureRootAsync(ws.Id, Ct);

        // 1) Missing projection + stale LexicalRevisionId on BOTH doc and site.
        var docId = Guid.NewGuid();
        var rev1 = Guid.NewGuid();
        var rev2 = Guid.NewGuid();
        var docNode = new FileNode
        {
            Id = docId, WorkspaceId = ws.Id, ParentId = root.Id,
            Name = "rev-doc.md", NormalizedName = "rev-doc.md",
            Description = "human doc description", Tags = ["r2tag"],
            Kind = FileNodeKind.Markdown, SortOrder = 1, CreatedAt = clock.Now,
            CurrentRevisionId = rev1
        };
        db.FileNodes.Add(docNode);
        db.FileRevisions.AddRange(
            new FileRevision { Id = rev1, FileNodeId = docId, RevisionNumber = 1, AuthorUserId = ownerId, BlobKey = "r1", ContentType = "text/markdown", Length = 10, Sha256 = new string('1', 64), SourceKind = "web", CreatedAt = clock.Now },
            new FileRevision { Id = rev2, FileNodeId = docId, RevisionNumber = 2, AuthorUserId = ownerId, BlobKey = "r2", ContentType = "text/markdown", Length = 10, Sha256 = new string('2', 64), SourceKind = "web", CreatedAt = clock.Now.AddMinutes(1) });
        db.FileSearchProjections.Add(new FileSearchProjection
        {
            FileNodeId = docId, TargetRevisionId = rev1, IndexedRevisionId = rev1,
            LexicalRevisionId = rev1, State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            LexicalPolicyVersion = DeepSeekSummaryClient.PolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = "stale_rev1_doc_secret", UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });

        var siteId = Guid.NewGuid();
        var rel1 = Guid.NewGuid();
        var rel2 = Guid.NewGuid();
        db.Sites.Add(new Site { Id = siteId, OwnerUserId = ownerId, Title = "RevSite", Description = "human site description", Tags = ["r2tag"], CurrentReleaseId = rel1, CreatedAt = clock.Now });
        db.SiteReleases.AddRange(
            new SiteRelease { Id = rel1, SiteId = siteId, AuthorUserId = ownerId, CreatedAt = clock.Now },
            new SiteRelease { Id = rel2, SiteId = siteId, AuthorUserId = ownerId, CreatedAt = clock.Now.AddMinutes(1) });
        db.SiteSearchProjections.Add(new SiteSearchProjection
        {
            SiteId = siteId, TargetReleaseId = rel1, IndexedReleaseId = rel1,
            LexicalReleaseId = rel1, State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            LexicalPolicyVersion = SiteSearchProjection.CurrentPolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = "stale_rel1_site_secret", UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        await db.SaveChangesAsync(Ct);

        await writer.RefreshFileLexicalAsync(docId, rev1, "stale_rev1_doc_secret", ContentSecurityScanner.RiskNone, true, Ct);
        await writer.RefreshSiteLexicalAsync(siteId, rel1, "stale_rel1_site_secret", ContentSecurityScanner.RiskNone, true, Ct);

        // (a) Delete projections while search_documents still carries non-null LexicalRevisionId -> cached body blocked.
        await db.FileSearchProjections.Where(p => p.FileNodeId == docId).ExecuteDeleteAsync(Ct);
        await db.SiteSearchProjections.Where(p => p.SiteId == siteId).ExecuteDeleteAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "stale_rev1_doc_secret"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "stale_rel1_site_secret"), Ct)).Results);
        var docNoProj = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "r2tag", Type: "document"), Ct)).Results);
        Assert.Equal("human doc description", docNoProj.Snippet);
        var siteNoProj = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "r2tag", Type: "site"), Ct)).Results);
        Assert.Equal("human site description", siteNoProj.Snippet);

        // (b) Switch to Rev2/Rel2 with valid Rev2/Rel2 projections while search_documents STILL holds Rev1/Rel1:
        // stale Rev1/Rel1 body match is blocked AND Rev1 SnippetSource never leaks on human-tag hit!
        await db.FileNodes.Where(n => n.Id == docId).ExecuteUpdateAsync(s => s.SetProperty(n => n.CurrentRevisionId, rev2), Ct);
        await db.Sites.Where(s => s.Id == siteId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CurrentReleaseId, rel2), Ct);
        db.FileSearchProjections.Add(new FileSearchProjection
        {
            FileNodeId = docId, TargetRevisionId = rev2, IndexedRevisionId = rev2,
            LexicalRevisionId = rev2, State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            LexicalPolicyVersion = DeepSeekSummaryClient.PolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = "fresh_rev2_doc_text", UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        db.SiteSearchProjections.Add(new SiteSearchProjection
        {
            SiteId = siteId, TargetReleaseId = rel2, IndexedReleaseId = rel2,
            LexicalReleaseId = rel2, State = FileIndexState.Complete, LexicalState = LexicalIndexState.Complete,
            LexicalPolicyVersion = SiteSearchProjection.CurrentPolicyVersion,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, SecurityScannedAt = clock.Now,
            ExtractedText = "fresh_rel2_site_text", UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        await db.SaveChangesAsync(Ct);

        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "stale_rev1_doc_secret"), Ct)).Results);
        Assert.Empty((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Query: "stale_rel1_site_secret"), Ct)).Results);
        var docRevMismatch = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "r2tag", Type: "document"), Ct)).Results);
        Assert.Equal("human doc description", docRevMismatch.Snippet);
        Assert.DoesNotContain("stale_rev1_doc_secret", docRevMismatch.Snippet ?? "");
        var siteRelMismatch = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "r2tag", Type: "site"), Ct)).Results);
        Assert.Equal("human site description", siteRelMismatch.Snippet);
        Assert.DoesNotContain("stale_rel1_site_secret", siteRelMismatch.Snippet ?? "");

        // 2) Surrogate-pair boundary at UTF-16 index 1023..1024 resolves full untruncated path.
        var parentId = root.Id;
        var fullParts = new List<string>();
        // 6 folders of 160 chars + 6 slashes = 966; target emoji at index 1023..1024 -> TruncateSurrogateSafe(..., 1024) yields length 1023!
        for (var i = 0; i < 6; i++)
        {
            var seg = new string((char)('a' + i), 160);
            fullParts.Add(seg);
            var folder = new FileNode
            {
                Id = Guid.NewGuid(), WorkspaceId = ws.Id, ParentId = parentId,
                Name = seg, NormalizedName = seg, Kind = FileNodeKind.Folder,
                SortOrder = i + 1, CreatedAt = clock.Now
            };
            db.FileNodes.Add(folder);
            parentId = folder.Id;
        }
        var prefixLen = string.Join('/', fullParts).Length + 1;
        Assert.True(prefixLen < 1024);
        var padLen = 1023 - prefixLen; // puts high surrogate right at index 1023
        var emojiLeafName = new string('z', padLen) + "🚀tail.md";
        var emojiNode = new FileNode
        {
            Id = Guid.NewGuid(), WorkspaceId = ws.Id, ParentId = parentId,
            Name = emojiLeafName, NormalizedName = emojiLeafName,
            Description = "surrogate boundary test", Tags = ["surrogate-tag"],
            Kind = FileNodeKind.Markdown, SortOrder = 1, CreatedAt = clock.Now
        };
        db.FileNodes.Add(emojiNode);
        await db.SaveChangesAsync(Ct);
        await writer.UpsertFileNodeAsync(emojiNode.Id, Ct);

        var expectedFullPath = string.Join('/', fullParts) + "/" + emojiLeafName;
        var storedPath = await db.SearchDocuments.AsNoTracking()
            .Where(d => d.ResourceId == emojiNode.Id)
            .Select(d => d.CanonicalPath)
            .SingleAsync(Ct);
        Assert.Equal(1023, storedPath!.Length);

        var emojiHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "surrogate-tag"), Ct)).Results);
        Assert.Equal(expectedFullPath, emojiHit.Path);
    }

    [Fact]
    public async Task Round2DeterministicConcurrentDeleteVsBackfillAndMetadataVsFastLane()
    {
        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using var setupDb = lease.CreateContext();
        await setupDb.Database.MigrateAsync(Ct);

        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.Zero));
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var wsService = new PersonalWorkspaceService(setupDb, new FileTreeService(setupDb, clock), clock, new SearchDocumentWriter(setupDb, tokenizer));
        await wsService.SeedAsync(Ct);
        var ws = await setupDb.Workspaces.AsNoTracking().SingleAsync(Ct);
        var root = await new FileTreeService(setupDb, clock).EnsureRootAsync(ws.Id, Ct);
        var ownerId = LocalOwner.OwnerId;

        // --- Test 1: Concurrent DELETE on site vs BackfillAsync (FOR SHARE OF s prevents resurrection) ---
        var siteId = Guid.NewGuid();
        setupDb.Sites.Add(new Site { Id = siteId, OwnerUserId = ownerId, Title = "RaceDeleteSite", Description = "", Tags = [], CreatedAt = clock.Now });
        await setupDb.SaveChangesAsync(Ct);
        // Ensure search_documents has NO row yet so BackfillAsync attempts to insert it.
        await setupDb.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM search_documents WHERE \"ResourceId\" = {siteId}", Ct);

        await using (var db1 = lease.CreateContext())
        await using (var db2 = lease.CreateContext())
        await using (var probeDb = lease.CreateContext())
        {
            await using var tx1 = await db1.Database.BeginTransactionAsync(Ct);
            await db1.Sites.Where(s => s.Id == siteId).ExecuteDeleteAsync(Ct);

            var writer2 = new SearchDocumentWriter(db2, tokenizer);
            var backfillTask = Task.Run(() => writer2.BackfillAsync(100, overwriteExisting: false, Ct), Ct);

            // Wait deterministically until Connection 2 is blocked inside PostgreSQL on a Lock (FOR SHARE OF s).
            var observedLockWait = false;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline && !backfillTask.IsCompleted)
            {
                var waiting = await probeDb.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value"
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND wait_event_type = 'Lock'
                      AND query LIKE '%search_documents%'
                    """).SingleAsync(Ct);
                if (waiting > 0)
                {
                    observedLockWait = true;
                    break;
                }
                await Task.Delay(20, Ct);
            }
            Assert.True(observedLockWait, "Expected BackfillAsync to block on FOR SHARE OF s before tx1 committed.");

            await tx1.CommitAsync(Ct);
            await backfillTask;
        }

        Assert.False(await setupDb.SearchDocuments.AnyAsync(d => d.ResourceType == "site" && d.ResourceId == siteId, Ct));

        // --- Test 2: Real FileNodesController.SetMetadata vs real FileLexicalIndexWorker failTx (exhausted retries) ---
        var docId = Guid.NewGuid();
        var rev1 = Guid.NewGuid();
        setupDb.FileNodes.Add(new FileNode
        {
            Id = docId, WorkspaceId = ws.Id, ParentId = root.Id,
            Name = "race-meta.md", NormalizedName = "race-meta.md",
            Description = "old desc", Tags = ["old"], Kind = FileNodeKind.Markdown,
            SortOrder = 1, TreeVersion = 0, CurrentRevisionId = rev1, CreatedAt = clock.Now
        });
        setupDb.FileRevisions.Add(new FileRevision
        {
            Id = rev1, FileNodeId = docId, RevisionNumber = 1, AuthorUserId = ownerId,
            BlobKey = "race/missing-file", ContentType = "text/markdown", Length = 10,
            Sha256 = new string('f', 64), SourceKind = "web", CreatedAt = clock.Now
        });
        setupDb.FileSearchProjections.Add(new FileSearchProjection
        {
            FileNodeId = docId, TargetRevisionId = rev1,
            State = FileIndexState.Pending, LexicalState = LexicalIndexState.Pending,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        await setupDb.SaveChangesAsync(Ct);

        var filePause = new PauseInsideFailTxInterceptor("UPDATE file_search_projections", "blob_missing");
        var workerConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Indexing:MaxAttempts"] = "1"
        }).Build();
        var fileServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(workerConfig)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ISearchTokenizer>(tokenizer)
            .AddSingleton<IImmutableBlobStore>(new MissingBlobStore())
            .AddSingleton(new WriteFreeze())
            .AddSingleton(new LocalIndexWakeupBus())
            .AddSingleton<ModelCallAttemptRecorder>()
            .AddScoped(_ =>
            {
                var opts = new DbContextOptionsBuilder<CairnDbContext>()
                    .UseNpgsql(lease.ConnectionString)
                    .AddInterceptors(filePause)
                    .Options;
                return new CairnDbContext(opts);
            })
            .AddScoped<SearchDocumentWriter>()
            .BuildServiceProvider();
        await using (fileServices)
        await using (var metaDb = lease.CreateContext())
        await using (var probeDb = lease.CreateContext())
        {
            var fileWorker = new FileLexicalIndexWorker(
                fileServices.GetRequiredService<IServiceScopeFactory>(),
                fileServices.GetRequiredService<LocalIndexWakeupBus>(),
                workerConfig,
                NullLogger<FileLexicalIndexWorker>.Instance,
                clock,
                fileServices.GetRequiredService<WriteFreeze>(),
                tokenizer);

            var workerTask = Task.Run(() => fileWorker.ProcessOnceAsync(Ct), Ct);
            await filePause.Entered.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            var fileController = new FileNodesController(
                metaDb,
                new WorkspaceAccessService(metaDb),
                new FileTreeService(metaDb, clock),
                clock,
                new SearchDocumentWriter(metaDb, tokenizer))
            {
                ControllerContext = BuildOwnerControllerContext(ownerId, "\"v0\"")
            };
            var metaTask = Task.Run(() => fileController.SetMetadata(
                ws.Id, docId, new FileNodesController.FileMetadataRequest("updated meta desc", ["new-human-tag"]), Ct), Ct);

            var observedLockWait = false;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline && !metaTask.IsCompleted)
            {
                var waiting = await probeDb.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value"
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND wait_event_type = 'Lock'
                      AND query LIKE '%pg_advisory_xact_lock%'
                    """).SingleAsync(Ct);
                if (waiting > 0)
                {
                    observedLockWait = true;
                    break;
                }
                await Task.Delay(20, Ct);
            }
            Assert.True(observedLockWait, "Expected FileNodesController.SetMetadata to block on FileLexicalIndexWorker failTx LockWorkspaceAsync.");

            filePause.Release();
            Assert.True(await workerTask);
            var actionResult = await metaTask;
            Assert.IsType<OkObjectResult>(actionResult);
        }

        var fileProj = await setupDb.FileSearchProjections.AsNoTracking().SingleAsync(p => p.FileNodeId == docId, Ct);
        Assert.Equal("blob_missing", fileProj.LexicalErrorCode);
        var search = new UnifiedSearchService(setupDb, new ProjectAccessService(setupDb), tokenizer, clock);
        var fileTagHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "new-human-tag"), Ct)).Results);
        Assert.Equal(docId, fileTagHit.FileNodeId);
        Assert.Equal("updated meta desc", fileTagHit.Description);

        // --- Test 3: Real SitesController.SetMetadata vs real SiteLexicalIndexWorker failTx (exhausted retries) ---
        var raceSiteId = Guid.NewGuid();
        var raceRelId = Guid.NewGuid();
        setupDb.Sites.Add(new Site
        {
            Id = raceSiteId, OwnerUserId = ownerId, Title = "RaceSite",
            Description = "old site desc", Tags = ["old-site-tag"],
            MetadataVersion = 0, CurrentReleaseId = raceRelId, CreatedAt = clock.Now
        });
        setupDb.SiteReleases.Add(new SiteRelease
        {
            Id = raceRelId, SiteId = raceSiteId, AuthorUserId = ownerId, CreatedAt = clock.Now
        });
        setupDb.SiteAssets.Add(new SiteAsset
        {
            Id = Guid.NewGuid(), SiteReleaseId = raceRelId, Path = "index.html",
            NormalizedPath = "INDEX.HTML", BlobKey = "race/missing-site",
            ContentType = "text/html", Length = 20, Sha256 = new string('a', 64)
        });
        setupDb.SiteSearchProjections.Add(new SiteSearchProjection
        {
            SiteId = raceSiteId, TargetReleaseId = raceRelId,
            State = FileIndexState.Pending, LexicalState = LexicalIndexState.Pending,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone, UpdatedAt = clock.Now,
            NextAttemptAt = clock.Now, LexicalNextAttemptAt = clock.Now, EnrichmentNextAttemptAt = clock.Now
        });
        await setupDb.SaveChangesAsync(Ct);

        var sitePause = new PauseInsideFailTxInterceptor("UPDATE site_search_projections", "blob_missing");
        var siteServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(workerConfig)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ISearchTokenizer>(tokenizer)
            .AddSingleton<IImmutableBlobStore>(new MissingBlobStore())
            .AddSingleton(new WriteFreeze())
            .AddSingleton(new LocalIndexWakeupBus())
            .AddSingleton<ModelCallAttemptRecorder>()
            .AddScoped(_ =>
            {
                var opts = new DbContextOptionsBuilder<CairnDbContext>()
                    .UseNpgsql(lease.ConnectionString)
                    .AddInterceptors(sitePause)
                    .Options;
                return new CairnDbContext(opts);
            })
            .AddScoped<SearchDocumentWriter>()
            .BuildServiceProvider();
        await using (siteServices)
        await using (var siteMetaDb = lease.CreateContext())
        await using (var probeDb = lease.CreateContext())
        {
            var siteWorker = new SiteLexicalIndexWorker(
                siteServices.GetRequiredService<IServiceScopeFactory>(),
                siteServices.GetRequiredService<LocalIndexWakeupBus>(),
                workerConfig,
                NullLogger<SiteLexicalIndexWorker>.Instance,
                clock,
                siteServices.GetRequiredService<WriteFreeze>(),
                tokenizer);

            var workerTask = Task.Run(() => siteWorker.ProcessOnceAsync(Ct), Ct);
            await sitePause.Entered.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            var siteAccess = new SiteAccessService(siteMetaDb, new SiteWriteCheckpoint());
            var siteController = new SitesController(
                siteMetaDb,
                siteAccess,
                clock,
                NullLogger<SitesController>.Instance,
                new ResourceAgentInstructionService(siteMetaDb, new WorkspaceAccessService(siteMetaDb), new ProjectAccessService(siteMetaDb), siteAccess, clock),
                new SiteHostPolicy(workerConfig),
                workerConfig,
                new SearchDocumentWriter(siteMetaDb, tokenizer))
            {
                ControllerContext = BuildOwnerControllerContext(ownerId, "\"m0\"")
            };
            var metaTask = Task.Run(() => siteController.SetMetadata(
                raceSiteId, new SitesController.SiteMetadataRequest("RaceSite", "updated site desc", ["new-site-tag"]), Ct), Ct);

            var observedLockWait = false;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline && !metaTask.IsCompleted)
            {
                var waiting = await probeDb.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value"
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND wait_event_type = 'Lock'
                      AND query LIKE '%pg_advisory_xact_lock%'
                    """).SingleAsync(Ct);
                if (waiting > 0)
                {
                    observedLockWait = true;
                    break;
                }
                await Task.Delay(20, Ct);
            }
            Assert.True(observedLockWait, "Expected SitesController.SetMetadata to block on SiteLexicalIndexWorker failTx LockSiteAsync.");

            sitePause.Release();
            Assert.True(await workerTask);
            var actionResult = await metaTask;
            Assert.IsType<OkObjectResult>(actionResult);
        }

        var siteProj = await setupDb.SiteSearchProjections.AsNoTracking().SingleAsync(p => p.SiteId == raceSiteId, Ct);
        Assert.Equal("blob_missing", siteProj.LexicalErrorCode);
        var siteTagHit = Assert.Single((await search.SearchAsync(new UnifiedSearchRequest(ownerId, Tag: "new-site-tag"), Ct)).Results);
        Assert.Equal(raceSiteId, siteTagHit.SiteId);
        Assert.Equal("updated site desc", siteTagHit.Description);
    }

    private static ControllerContext BuildOwnerControllerContext(Guid ownerId, string ifMatch)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ownerId.ToString("D"))
            ], "Test"))
        };
        httpContext.Request.Headers.IfMatch = ifMatch;
        return new ControllerContext { HttpContext = httpContext };
    }

    private sealed class PauseInsideFailTxInterceptor(string tableUpdatePrefix, string errorCodeMarker) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int triggered;

        public Task Entered => entered.Task;
        public void Release() => release.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await MaybePauseAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await MaybePauseAsync(command, cancellationToken);
            return result;
        }

        private async Task MaybePauseAsync(DbCommand command, CancellationToken ct)
        {
            if (command.CommandText.Contains(tableUpdatePrefix, StringComparison.OrdinalIgnoreCase)
                && command.Parameters.Cast<DbParameter>().Any(p => string.Equals(p.Value?.ToString(), errorCodeMarker, StringComparison.Ordinal))
                && Interlocked.CompareExchange(ref triggered, 1, 0) == 0)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    private sealed class MissingBlobStore : IImmutableBlobStore
    {
        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PutAsync(string key, Stream content, CancellationToken cancellationToken) => Task.CompletedTask;
        public Stream OpenRead(string key) => throw new FileNotFoundException($"Missing blob {key}");
        public Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken) => throw new FileNotFoundException($"Missing blob {key}");
        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestClock(DateTimeOffset initial) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = initial;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoOpBlobStore : IImmutableBlobStore
    {
        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PutAsync(string key, Stream content, CancellationToken cancellationToken) => Task.CompletedTask;
        public Stream OpenRead(string key) => Stream.Null;
        public Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<byte>());
        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
