using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace Cairn.Server.Tests;

/// <summary>
/// Reproducible, sanitized search performance benchmark, production EXPLAIN (FORMAT JSON) check,
/// and 12-query golden recall suite for C7 (FR-11, NFR §3).
/// Defaults to 20,000 synthetic entities across all 16 domain/index tables;
/// set <c>CAIRN_BENCH_SCALE=100000</c> to run at 100k scale.
/// </summary>
public sealed class SearchPerformanceBenchmarkC7Tests(SharedPostgresFixture postgres)
{
    private const int DefaultScale = 20_000;
    private const int WarmupIterations = 5;
    private const int TimedIterations = 25;
    private const double SearchP95TargetMs = 80.0;
    private const double ListP95TargetMs = 100.0;

    private const string SentinelTrapText = "孤立陷阱哨兵词";
    private const string TrapGeneratedTag = "c7gentrap";
    private const string TrapHumanTag = "c7humantrap";
    private const string ScopedHumanTag = "c7tag_alpha";
    private const string NearScopedHumanTag = "c7tag_alpha_extra";
    private const string DeepSiteNeedle = "深层站点独特内容五二";
    private const string DeepSiteExplainToken = "c7sitedeep";
    private const string DeepDocChunkNeedle = "独特文档块词七一";
    private const string DeepSitePagePath = "/docs/deep/section-015.html";
    private const string DeepSiteHeadingPath = "运维手册 > 隔离策略 > 深层配置";
    private const string ReqDescNeedle = "需求正文独特锚点七九";
    private const string TaskNoteNeedle = "任务进度独特备注八三";

    private static readonly string[] SyntheticTopics =
    [
        "架构演练", "接口契约", "日志归档", "版本发布", "备份恢复", "性能采样", "缓存策略", "队列调度",
        "监控告警", "配置校验", "网络超时", "证书轮换", "部署流程", "容器隔离", "磁盘清理", "数据迁徙",
        "事务保护", "乐观并发", "游标翻页", "字段校验", "路由映射", "静态资源", "样式审计", "键盘导航",
        "离线同步", "增量差分", "文档修订", "批注锚点", "项目看板", "甘特排期", "燃尽统计", "里程碑",
        "标签归类", "附件下载", "媒体流", "预览沙箱", "构建脚本", "回归测试", "故障复盘", "巡检清单"
    ];

    private static readonly string[] SyntheticTags =
    [
        "arch", "api", "ops", "release", "backup", "perf", "cache", "queue",
        "monitor", "config", "timeout", "tls", "deploy", "sandbox", "storage", "migrate"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BenchmarkProductionExplainAndTwelveQueryGoldenRecall()
    {
        var totalSw = Stopwatch.StartNew();
        var scale = ParseScale();
        var now = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        var tokenizer = CjkBigramSearchTokenizer.Default;
        var report = new StringBuilder();

        await using var lease = await postgres.RentEmptyDatabaseAsync(Ct);
        await using (var migrateDb = lease.CreateContext())
        {
            await migrateDb.Database.MigrateAsync(Ct);
        }

        // 1. Bulk-seed deterministic sanitized corpus via PostgreSQL binary COPY + VACUUM ANALYZE.
        var seedSw = Stopwatch.StartNew();
        var seeded = await SeedCorpusWithBinaryCopyAsync(lease.ConnectionString, tokenizer, scale, now, Ct);
        seedSw.Stop();

        report.AppendLine($"=== C7 Search Performance Benchmark Report (scale={scale:N0}, seeded={seeded.TotalSearchDocs:N0} search_documents) ===");
        report.AppendLine($"Seed + VACUUM ANALYZE: {seedSw.Elapsed.TotalSeconds:F2}s ({seeded.TotalSearchDocs / Math.Max(0.001, seedSw.Elapsed.TotalSeconds):F0} entities/s)");
        report.AppendLine($"Table counts: ws={seeded.WorkspaceCount}, proj={seeded.ProjectCount}, req={seeded.RequirementCount}, task={seeded.TaskCount}, taskEvents={seeded.TaskEventCount}, taskTags={seeded.TaskTagCount}, fileNodes={seeded.FileNodeCount}, fileChunks={seeded.FileChunkCount}, sites={seeded.SiteCount}, siteChunks={seeded.SiteChunkCount}");

        // 2. Execute 12-query golden recall suite (100% recall + negative isolation assertions).
        await using (var searchDb = CreateDb(lease.ConnectionString))
        {
            var search = new UnifiedSearchService(searchDb, new ProjectAccessService(searchDb), tokenizer, new FixedClock(now));
            var recallLines = await RunTwelveQueryGoldenRecallAsync(search, seeded, Ct);
            report.AppendLine();
            report.AppendLine("Golden Recall Suite (12/12):");
            foreach (var line in recallLines)
                report.AppendLine($"  - {line}");
        }

        // 3. Capture REAL production SQL & parameters via DbCommandInterceptor and verify EXPLAIN (FORMAT JSON).
        var explainReports = await RunProductionExplainChecksAsync(lease.ConnectionString, tokenizer, seeded, now, Ct);
        report.AppendLine();
        report.AppendLine("EXPLAIN (FORMAT JSON) Verification (enable_seqscan = on):");
        foreach (var ex in explainReports)
        {
            report.AppendLine($"  - [{ex.Pattern}] SeqScans=[{string.Join(", ", ex.SeqScans)}] Indexes=[{string.Join(", ", ex.IndexNames)}]");
            Assert.False(ex.SeqScans.Contains("search_documents", StringComparer.Ordinal),
                $"Unexpected Seq Scan on search_documents for [{ex.Pattern}].\nSQL:\n{ex.Sql}\nPlan:\n{ex.PlanJson}");
            Assert.False(ex.SeqScans.Contains("file_search_chunks", StringComparer.Ordinal),
                $"Unexpected Seq Scan on file_search_chunks for [{ex.Pattern}].\nSQL:\n{ex.Sql}\nPlan:\n{ex.PlanJson}");
            Assert.False(ex.SeqScans.Contains("site_search_chunks", StringComparer.Ordinal),
                $"Unexpected Seq Scan on site_search_chunks for [{ex.Pattern}].\nSQL:\n{ex.Sql}\nPlan:\n{ex.PlanJson}");
        }

        var allUsedIndexes = explainReports.SelectMany(e => e.IndexNames).ToHashSet(StringComparer.Ordinal);
        string[] requiredGinIndexes =
        [
            "ix_search_docs_vector_gin",
            "ix_search_docs_title_trgm",
            "ix_search_docs_tags_gin",
            "ix_file_search_chunks_tokenized_gin",
            "ix_site_search_chunks_vector_gin"
        ];
        foreach (var idx in requiredGinIndexes)
        {
            Assert.True(allUsedIndexes.Contains(idx),
                $"Expected GIN index '{idx}' to be used across captured production EXPLAIN plans. Observed: [{string.Join(", ", allUsedIndexes.Order(StringComparer.Ordinal))}]");
        }

        // 4. Latency benchmarks: UnifiedSearchService (single-keyword + multi-word + domain + tag).
        var enforceP95 = ShouldEnforceWallClockLatencyGates();
        await using var benchDb = CreateDb(lease.ConnectionString);
        var benchSearch = new UnifiedSearchService(benchDb, new ProjectAccessService(benchDb), tokenizer, new FixedClock(now));
        var searchBenchmarks = await BenchmarkSearchLatencyAsync(benchSearch, seeded, Ct);
        Assert.NotEmpty(searchBenchmarks.PerPattern);

        report.AppendLine();
        report.AppendLine($"UnifiedSearchService Latency (warmup={WarmupIterations}, runs={TimedIterations}, target P95 <= {SearchP95TargetMs:F0}ms at {scale:N0}):");
        report.AppendLine($"  {"Pattern",-28} {"P50 (ms)",10} {"P95 (ms)",10} {"P99 (ms)",10}");
        foreach (var row in searchBenchmarks.PerPattern)
            report.AppendLine($"  {row.Label,-28} {row.P50Ms,10:F2} {row.P95Ms,10:F2} {row.P99Ms,10:F2}");
        report.AppendLine($"  {"OVERALL",-28} {searchBenchmarks.Overall.P50Ms,10:F2} {searchBenchmarks.Overall.P95Ms,10:F2} {searchBenchmarks.Overall.P99Ms,10:F2}");

        // 5. Latency benchmarks: TaskQueryService & RequirementQueryService filtered/sorted list queries.
        var listBenchmarks = await BenchmarkListQueriesAsync(benchDb, seeded, now, Ct);
        Assert.NotEmpty(listBenchmarks.PerPattern);

        report.AppendLine();
        report.AppendLine($"Task/Requirement List Latency (warmup={WarmupIterations}, runs={TimedIterations}, target P95 <= {ListP95TargetMs:F0}ms at {scale:N0}):");
        report.AppendLine($"  {"Pattern",-28} {"P50 (ms)",10} {"P95 (ms)",10} {"P99 (ms)",10}");
        foreach (var row in listBenchmarks.PerPattern)
            report.AppendLine($"  {row.Label,-28} {row.P50Ms,10:F2} {row.P95Ms,10:F2} {row.P99Ms,10:F2}");
        report.AppendLine($"  {"OVERALL",-28} {listBenchmarks.Overall.P50Ms,10:F2} {listBenchmarks.Overall.P95Ms,10:F2} {listBenchmarks.Overall.P99Ms,10:F2}");

        if (!enforceP95)
        {
            report.AppendLine();
            report.AppendLine("[CI note] Wall-clock P95 gates skipped under shared CI runner contention; set CAIRN_ENFORCE_BENCH_P95=1 to enforce.");
        }

        totalSw.Stop();
        report.AppendLine();
        report.AppendLine($"Total test runtime: {totalSw.Elapsed.TotalSeconds:F2}s");

        var text = report.ToString();
        Console.WriteLine(text);
        TestContext.Current.TestOutputHelper?.WriteLine(text);

        if (enforceP95)
        {
            Assert.True(searchBenchmarks.Overall.P95Ms <= SearchP95TargetMs,
                $"Expected overall search P95 <= {SearchP95TargetMs:F0}ms at {scale:N0} entities, observed {searchBenchmarks.Overall.P95Ms:F2}ms.");
            foreach (var row in searchBenchmarks.PerPattern)
            {
                Assert.True(row.P95Ms <= SearchP95TargetMs,
                    $"Expected search pattern [{row.Label}] P95 <= {SearchP95TargetMs:F0}ms at {scale:N0} entities, observed {row.P95Ms:F2}ms.");
            }

            Assert.True(listBenchmarks.Overall.P95Ms <= ListP95TargetMs,
                $"Expected overall list P95 <= {ListP95TargetMs:F0}ms at {scale:N0} entities, observed {listBenchmarks.Overall.P95Ms:F2}ms.");
            foreach (var row in listBenchmarks.PerPattern)
            {
                Assert.True(row.P95Ms <= ListP95TargetMs,
                    $"Expected list pattern [{row.Label}] P95 <= {ListP95TargetMs:F0}ms at {scale:N0} entities, observed {row.P95Ms:F2}ms.");
            }
        }
    }

    private static bool ShouldEnforceWallClockLatencyGates()
    {
        var explicitOverride = Environment.GetEnvironmentVariable("CAIRN_ENFORCE_BENCH_P95");
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return explicitOverride is "1" or "true" or "TRUE" or "True";

        var ci = Environment.GetEnvironmentVariable("CI");
        return !string.Equals(ci, "true", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ci, "1", StringComparison.Ordinal);
    }

    private static int ParseScale()
    {
        var raw = Environment.GetEnvironmentVariable("CAIRN_BENCH_SCALE");
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return Math.Max(DefaultScale, parsed);
        return DefaultScale;
    }

    private static CairnDbContext CreateDb(string connectionString, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql(connectionString)
            .UseOpenIddict();
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new CairnDbContext(builder.Options);
    }

    private static async Task<IReadOnlyList<string>> RunTwelveQueryGoldenRecallAsync(
        UnifiedSearchService search,
        SeededCorpus s,
        CancellationToken ct)
    {
        var results = new List<string>(12);

        // 1. Single-char CJK prefix ("锁" matching "锁定策略")
        var q1 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "锁", Type: "document", Limit: 50), ct);
        Assert.Contains(q1.Results, h => h.FileNodeId == s.GoldenDocLockPrefixId);
        results.Add("Q1 single-char CJK prefix '锁' -> 锁定策略: PASS");

        // 2. Single-char CJK run-ending ("锁" matching "排查死锁。", isolated from "锁定")
        var q2 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "锁", Type: "document", Limit: 50), ct);
        var q2Hit = Assert.Single(q2.Results, h => h.FileNodeId == s.GoldenDocDeadlockId);
        Assert.DoesNotContain("锁定", q2Hit.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("锁定", q2Hit.Snippet ?? string.Empty, StringComparison.Ordinal);
        results.Add("Q2 single-char CJK run-ending '锁' -> 排查死锁。 (isolated): PASS");

        // 3. 2-char CJK short term ("权限")
        var q3 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "权限", Type: "document", Limit: 50), ct);
        Assert.Contains(q3.Results, h => h.FileNodeId == s.GoldenDocPermId);
        results.Add("Q3 2-char CJK short term '权限': PASS");

        // 4. Multi-word CJK combination ("站点 权限") with single-term decoys excluded
        var q4 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "站点 权限", Type: null, Limit: 50), ct);
        Assert.Contains(q4.Results, h => h.SiteId == s.GoldenSiteId);
        Assert.DoesNotContain(q4.Results, h => h.FileNodeId == s.DecoyPermOnlyDocId);
        Assert.DoesNotContain(q4.Results, h => h.SiteId == s.DecoySiteOnlySiteId);
        results.Add("Q4 multi-word CJK '站点 权限' (single-term decoys excluded): PASS");

        // 5. Code / issue identifier ("PROJ-123")
        var q5 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "PROJ-123", Type: null, Limit: 50), ct);
        Assert.Contains(q5.Results, h => h.RequirementId == s.GoldenReqId);
        results.Add("Q5 issue identifier 'PROJ-123': PASS");

        // 6. Semver / release tag ("v0.1.0-rc.1")
        var q6 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "v0.1.0-rc.1", Type: null, Limit: 50), ct);
        Assert.Contains(q6.Results, h => h.FileNodeId == s.GoldenDocSemverId);
        results.Add("Q6 semver release tag 'v0.1.0-rc.1': PASS");

        // 7. Underscore technical identifier ("HTTP_429")
        var q7 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "HTTP_429", Type: null, Limit: 50), ct);
        Assert.Contains(q7.Results, h => h.TaskId == s.GoldenTaskId);
        results.Add("Q7 underscore identifier 'HTTP_429': PASS");

        // 8. Requirement description (type = "requirement")
        var q8 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: ReqDescNeedle, Type: "requirement", Limit: 50), ct);
        Assert.Contains(q8.Results, h => h.RequirementId == s.GoldenReqId);
        results.Add($"Q8 requirement description '{ReqDescNeedle}': PASS");

        // 9. Task recent progress note (type = "task")
        var q9 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: TaskNoteNeedle, Type: "task", Limit: 50), ct);
        Assert.Contains(q9.Results, h => h.TaskId == s.GoldenTaskId);
        results.Add($"Q9 task recent progress note '{TaskNoteNeedle}': PASS");

        // 10. Deep multi-page site chunk (type = "site", verifying PagePath + HeadingPath)
        var q10 = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: DeepSiteNeedle, Type: "site", Limit: 50), ct);
        var q10Hit = Assert.Single(q10.Results, h => h.SiteId == s.GoldenSiteId);
        Assert.Equal(DeepSitePagePath, q10Hit.PagePath);
        Assert.Equal(DeepSiteHeadingPath, q10Hit.HeadingPath);
        results.Add($"Q10 deep site chunk '{DeepSiteNeedle}' (PagePath={q10Hit.PagePath}, HeadingPath={q10Hit.HeadingPath}): PASS");

        // 11. Exact tag filter + workspaceId scoped document search (near-tag decoy excluded)
        var q11 = await search.SearchAsync(new UnifiedSearchRequest(
            LocalOwner.OwnerId,
            Query: null,
            Tag: ScopedHumanTag,
            Type: "document",
            Limit: 50,
            WorkspaceId: s.SecondaryWorkspaceId), ct);
        Assert.Contains(q11.Results, h => h.FileNodeId == s.GoldenDocScopedTagId);
        Assert.DoesNotContain(q11.Results, h => h.FileNodeId == s.DistractorPrimaryWsTagDocId);
        Assert.DoesNotContain(q11.Results, h => h.FileNodeId == s.DecoySecondaryWsNearTagDocId);
        Assert.All(q11.Results, h => Assert.Equal(s.SecondaryWorkspaceId, h.WorkspaceId));
        results.Add($"Q11 exact tag '{ScopedHumanTag}' + workspaceId scoped document search (near-tag '{NearScopedHumanTag}' decoy excluded): PASS");

        // 12. Negative / isolation assertions: ancestor-only archived child project subtree,
        // high-risk doc/site, and lexical-only expired LexicalPolicyVersion doc/site
        // NEVER leak body or generated metadata (body, generated tag, and non-vacuous human-tag hydration).
        var q12Body = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: SentinelTrapText, Type: null, Limit: 50), ct);
        Assert.Empty(q12Body.Results);

        var q12GenTag = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: null, Tag: TrapGeneratedTag, Type: null, Limit: 50), ct);
        Assert.Empty(q12GenTag.Results);

        var q12HumanTag = await search.SearchAsync(new UnifiedSearchRequest(LocalOwner.OwnerId, Query: null, Tag: TrapHumanTag, Type: null, Limit: 50), ct);
        Assert.DoesNotContain(q12HumanTag.Results, h => h.RequirementId == s.TrapArchivedReqId);
        Assert.DoesNotContain(q12HumanTag.Results, h => h.TaskId == s.TrapArchivedTaskId);
        Assert.DoesNotContain(q12HumanTag.Results, h => h.ProjectId == s.TrapArchivedProjectId);

        var highRiskDocHit = Assert.Single(q12HumanTag.Results, h => h.FileNodeId == s.TrapHighRiskDocId);
        var highRiskSiteHit = Assert.Single(q12HumanTag.Results, h => h.SiteId == s.TrapHighRiskSiteId);
        var expiredDocHit = Assert.Single(q12HumanTag.Results, h => h.FileNodeId == s.TrapExpiredDocId);
        var expiredSiteHit = Assert.Single(q12HumanTag.Results, h => h.SiteId == s.TrapExpiredSiteId);

        foreach (var hit in new[] { highRiskDocHit, highRiskSiteHit })
        {
            Assert.Null(hit.Summary);
            Assert.Equal([ContentSecurityScanner.HighRiskPrimaryTag], hit.GeneratedTags);
            Assert.DoesNotContain(TrapGeneratedTag, hit.GeneratedTags, StringComparer.Ordinal);
            Assert.DoesNotContain(SentinelTrapText, hit.Snippet ?? string.Empty, StringComparison.Ordinal);
            Assert.Null(hit.PagePath);
            Assert.Null(hit.HeadingPath);
        }

        foreach (var hit in new[] { expiredDocHit, expiredSiteHit })
        {
            Assert.Null(hit.Summary);
            Assert.Empty(hit.GeneratedTags);
            Assert.DoesNotContain(SentinelTrapText, hit.Snippet ?? string.Empty, StringComparison.Ordinal);
            Assert.Null(hit.PagePath);
            Assert.Null(hit.HeadingPath);
        }
        results.Add("Q12 negative isolation (ancestor-only archive, high-risk, lexical-only expired LexicalPolicyVersion across body/genTag/non-vacuous humanTag hydration): PASS");

        return results;
    }

    private static async Task<IReadOnlyList<ExplainReport>> RunProductionExplainChecksAsync(
        string connectionString,
        CjkBigramSearchTokenizer tokenizer,
        SeededCorpus s,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using (var showCmd = conn.CreateCommand())
        {
            showCmd.CommandText = "SHOW enable_seqscan;";
            var setting = (string)(await showCmd.ExecuteScalarAsync(ct))!;
            Assert.Equal("on", setting);
        }

        var cases = new (string Pattern, UnifiedSearchRequest Request)[]
        {
            (
                "vector search ('权限')",
                new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "权限", Type: null, Limit: 20)
            ),
            (
                "title trgm >=3 chars ('PROJ-123')",
                new UnifiedSearchRequest(LocalOwner.OwnerId, Query: "PROJ-123", Type: null, Limit: 20)
            ),
            (
                "exact tag search ('c7tag_alpha')",
                new UnifiedSearchRequest(LocalOwner.OwnerId, Query: null, Tag: ScopedHumanTag, Type: "document", Limit: 20)
            ),
            (
                $"document chunk search ('{DeepDocChunkNeedle}')",
                new UnifiedSearchRequest(LocalOwner.OwnerId, Query: DeepDocChunkNeedle, Type: "document", Limit: 20)
            ),
            (
                $"site chunk search ('{DeepSiteExplainToken}')",
                new UnifiedSearchRequest(LocalOwner.OwnerId, Query: DeepSiteExplainToken, Type: "site", Limit: 20)
            )
        };

        var reports = new List<ExplainReport>(cases.Length);
        foreach (var (pattern, request) in cases)
        {
            var interceptor = new ProductionSqlCaptureInterceptor();
            await using var capturedDb = CreateDb(connectionString, interceptor);
            var search = new UnifiedSearchService(capturedDb, new ProjectAccessService(capturedDb), tokenizer, new FixedClock(now));
            var res = await search.SearchAsync(request, ct);
            Assert.NotEmpty(res.Results);
            Assert.NotNull(interceptor.CapturedSql);

            await using var explainCmd = conn.CreateCommand();
            explainCmd.CommandText = "EXPLAIN (FORMAT JSON)\n" + interceptor.CapturedSql;
            foreach (var p in interceptor.CapturedParameters)
                explainCmd.Parameters.Add(p);

            var planJson = (string)(await explainCmd.ExecuteScalarAsync(ct))!;
            using var doc = JsonDocument.Parse(planJson);
            var seqScans = new HashSet<string>(StringComparer.Ordinal);
            var indexNames = new HashSet<string>(StringComparer.Ordinal);
            InspectPlan(doc.RootElement[0].GetProperty("Plan"), seqScans, indexNames);
            reports.Add(new ExplainReport(
                pattern,
                seqScans.Order(StringComparer.Ordinal).ToArray(),
                indexNames.Order(StringComparer.Ordinal).ToArray(),
                interceptor.CapturedSql,
                planJson));
        }

        // Verify exact index ownership per pattern with actionable plan diagnostics.
        string[] expectedPerPattern =
        [
            "ix_search_docs_vector_gin",
            "ix_search_docs_title_trgm",
            "ix_search_docs_tags_gin",
            "ix_file_search_chunks_tokenized_gin",
            "ix_site_search_chunks_vector_gin"
        ];
        for (var i = 0; i < reports.Count; i++)
        {
            Console.WriteLine($"EXPLAIN [{reports[i].Pattern}] -> SeqScans=[{string.Join(", ", reports[i].SeqScans)}] Indexes=[{string.Join(", ", reports[i].IndexNames)}]");
            Assert.True(
                reports[i].IndexNames.Contains(expectedPerPattern[i], StringComparer.Ordinal),
                $"Expected [{reports[i].Pattern}] to use '{expectedPerPattern[i]}', got [{string.Join(", ", reports[i].IndexNames)}].\nPlan:\n{reports[i].PlanJson}");
        }

        return reports;
    }

    private static async Task<BenchmarkSuiteResult> BenchmarkSearchLatencyAsync(
        UnifiedSearchService search,
        SeededCorpus s,
        CancellationToken ct)
    {
        var cases = new (string Label, UnifiedSearchRequest Request)[]
        {
            ("single CJK '锁'", new(LocalOwner.OwnerId, Query: "锁", Type: "document", Limit: 20)),
            ("2-char CJK '权限'", new(LocalOwner.OwnerId, Query: "权限", Type: null, Limit: 20)),
            ("multi-word '站点 权限'", new(LocalOwner.OwnerId, Query: "站点 权限", Type: null, Limit: 20)),
            ("issue id 'PROJ-123'", new(LocalOwner.OwnerId, Query: "PROJ-123", Type: null, Limit: 20)),
            ("semver 'v0.1.0-rc.1'", new(LocalOwner.OwnerId, Query: "v0.1.0-rc.1", Type: null, Limit: 20)),
            ("underscore 'HTTP_429'", new(LocalOwner.OwnerId, Query: "HTTP_429", Type: null, Limit: 20)),
            ("req desc needle", new(LocalOwner.OwnerId, Query: ReqDescNeedle, Type: "requirement", Limit: 20)),
            ("task progress note", new(LocalOwner.OwnerId, Query: TaskNoteNeedle, Type: "task", Limit: 20)),
            ("site deep chunk", new(LocalOwner.OwnerId, Query: DeepSiteNeedle, Type: "site", Limit: 20)),
            ("tag+ws scoped doc", new(LocalOwner.OwnerId, Query: null, Tag: ScopedHumanTag, Type: "document", Limit: 20, WorkspaceId: s.SecondaryWorkspaceId))
        };

        var perPattern = new List<LatencyRow>(cases.Length);
        var allSamples = new List<double>(cases.Length * TimedIterations);

        foreach (var (label, req) in cases)
        {
            for (var w = 0; w < WarmupIterations; w++)
            {
                var warm = await search.SearchAsync(req, ct);
                Assert.NotEmpty(warm.Results);
            }

            var samples = new List<double>(TimedIterations);
            for (var i = 0; i < TimedIterations; i++)
            {
                var sw = Stopwatch.StartNew();
                var res = await search.SearchAsync(req, ct);
                sw.Stop();
                Assert.NotEmpty(res.Results);
                samples.Add(sw.Elapsed.TotalMilliseconds);
                allSamples.Add(sw.Elapsed.TotalMilliseconds);
            }

            perPattern.Add(ComputeLatencyRow(label, samples));
        }

        return new BenchmarkSuiteResult(perPattern, ComputeLatencyRow("OVERALL", allSamples));
    }

    private static async Task<BenchmarkSuiteResult> BenchmarkListQueriesAsync(
        CairnDbContext db,
        SeededCorpus s,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var access = new ProjectAccessService(db);
        var cursor = new TaskCursor(DataProtectionProvider.Create("Cairn.C7.Bench"));
        var refs = new TaskReferenceResolver(db, access);
        var clock = new ShanghaiBusinessClock(new FixedClock(now));
        var config = new ConfigurationBuilder().Build();
        var attachments = new TaskAttachmentService(db, access, new NoOpBlobStore(), new UploadStagingBudget(config), new FixedClock(now), config);
        var taskQueries = new TaskQueryService(db, access, cursor, refs, clock);
        var reqQueries = new RequirementQueryService(db, access, taskQueries, cursor, clock, refs, attachments);

        var scopeId = s.PrimaryProjectId.ToString("D");
        var cases = new (string Label, Func<Task<object>> Run)[]
        {
            (
                "tasks open (project)",
                () => taskQueries.ListAsync(scopeId, LocalOwner.OwnerId, new TaskListOptions(Status: "open", Limit: 25), ct)
            ),
            (
                "tasks tag+ungrouped",
                () => taskQueries.ListAsync(scopeId, LocalOwner.OwnerId, new TaskListOptions(Status: "all", Tags: "perf", Ungrouped: true, Limit: 25), ct)
            ),
            (
                "tasks all (descendants)",
                () => taskQueries.ListAsync("all", LocalOwner.OwnerId, new TaskListOptions(Status: "open", Limit: 25), ct)
            ),
            (
                "reqs open cursor (project)",
                () => reqQueries.ListAsync(scopeId, LocalOwner.OwnerId, new RequirementListOptions(Status: "open", Limit: 25), ct)
            ),
            (
                "reqs high prio (all)",
                () => reqQueries.ListAsync("all", LocalOwner.OwnerId, new RequirementListOptions(Status: "active", Priority: "high", Limit: 25), ct)
            )
        };

        var perPattern = new List<LatencyRow>(cases.Length);
        var allSamples = new List<double>(cases.Length * TimedIterations);

        foreach (var (label, run) in cases)
        {
            for (var w = 0; w < WarmupIterations; w++)
            {
                var warmRes = await run();
                Assert.True(ReadItemsCount(warmRes) > 0, $"Expected non-empty warmup result for list pattern [{label}].");
            }

            var samples = new List<double>(TimedIterations);
            for (var i = 0; i < TimedIterations; i++)
            {
                var sw = Stopwatch.StartNew();
                var res = await run();
                sw.Stop();
                Assert.True(ReadItemsCount(res) > 0, $"Expected non-empty timed result for list pattern [{label}].");
                samples.Add(sw.Elapsed.TotalMilliseconds);
                allSamples.Add(sw.Elapsed.TotalMilliseconds);
            }

            perPattern.Add(ComputeLatencyRow(label, samples));
        }

        return new BenchmarkSuiteResult(perPattern, ComputeLatencyRow("OVERALL", allSamples));
    }

    private static int ReadItemsCount(object response)
    {
        var elem = JsonSerializer.SerializeToElement(response, JsonSerializerOptions.Web);
        return elem.GetProperty("items").GetArrayLength();
    }

    private static LatencyRow ComputeLatencyRow(string label, List<double> samples)
    {
        samples.Sort();
        return new LatencyRow(
            label,
            Percentile(samples, 0.50),
            Percentile(samples, 0.95),
            Percentile(samples, 0.99));
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static Guid DeterministicGuid(ref int counter)
    {
        var value = Interlocked.Increment(ref counter);
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), value);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), 0x4337_4245); // "C7BE"
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private static string HexSha256(int seed)
    {
        var s = seed.ToString("x16", CultureInfo.InvariantCulture);
        return s + s + s + s;
    }

    private static async Task<SeededCorpus> SeedCorpusWithBinaryCopyAsync(
        string connectionString,
        CjkBigramSearchTokenizer tokenizer,
        int targetScale,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var rng = new Random(20261220);
        var idSeq = 0;
        Guid NextId() => DeterministicGuid(ref idSeq);

        // Exact counts summing to targetScale background searchable entities, plus golden/trap fixtures.
        var docCount = (int)(targetScale * 0.38);
        var taskCount = (int)(targetScale * 0.35);
        var reqCount = (int)(targetScale * 0.15);
        var siteCount = Math.Clamp(targetScale / 2000, 10, 50);
        const int pagesPerSite = 100;
        const int chunksPerSitePage = 5; // 100 pages * 5 chunks = 500 chunks/site (within allowed MaxChunks 1..5000)
        const int goldenSitePages = 200;
        const int goldenChunksPerPage = 5; // 200 pages * 5 chunks = 1,000 chunks (default Indexing:Site:MaxChunks)
        var assetCount = Math.Max(0, targetScale - docCount - taskCount - reqCount - siteCount);

        var ownerId = LocalOwner.OwnerId;
        var primaryWsId = NextId();
        var secondaryWsId = NextId();
        var primaryRootId = NextId();
        var secondaryRootId = NextId();

        var primaryProjectId = NextId();
        var childProjectIds = Enumerable.Range(0, 5).Select(_ => NextId()).ToArray();
        var archivedProjectId = NextId();
        var archivedChildProjectId = NextId();
        var activeProjectIds = new[] { primaryProjectId }.Concat(childProjectIds).ToArray();

        // Precompute topic vectors once so bulk COPY runs in a few seconds even at 100k scale.
        var docTopicVectors = SyntheticTopics.Select(t =>
            CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                ('A', t, 32),
                ('D', $"{t} 常规技术手册 架构说明 校验记录 运维流程", 128))).ToArray();
        var permDocVector = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
            ('A', "权限 架构演练", 32),
            ('D', "常规技术手册 权限校验 运维流程", 128));
        var taskTopicVectors = SyntheticTopics.Select(t =>
            CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                ('A', t, 32),
                ('D', $"{t} 常规工程事项 接口联调 发布验证", 128))).ToArray();
        var reqTopicVectors = SyntheticTopics.Select(t =>
            CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                ('A', t, 32),
                ('D', $"{t} 常规产品迭代 排期计划 交付验收", 128))).ToArray();
        var siteTopicVectors = SyntheticTopics.Select(t =>
            CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                ('A', t, 32),
                ('D', $"{t} 静态帮助页面 接入说明 运维手册", 128))).ToArray();
        var assetVector = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
            ('A', "示例附件 静态资源", 32));
        var fillerChunkVectors = Enumerable.Range(0, 32).Select(idx =>
            CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                ('B', $"chapter_{idx:D2} section_{idx % 11:D2}", 32),
                ('D', $"filler_tok_{idx:D2} topic_{SyntheticTopics[idx % SyntheticTopics.Length]} alpha_{idx % 7} beta_{idx % 13} gamma_{idx % 17}", 64))).ToArray();

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        // --- local_owner & workspaces ---
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO local_owner ("Id", "DefaultWorkspaceId", "AuthVersion") VALUES (@owner, NULL, 1);
                """;
            cmd.Parameters.AddWithValue("owner", ownerId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY workspaces ("Id", "OwnerUserId", "Name", "Description", "Tags", "MetadataVersion", "CreatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var (wsId, name, desc) in new[]
            {
                (primaryWsId, "主基准工作空间", "合成主知识与文档工作空间"),
                (secondaryWsId, "次基准工作空间", "合成作用域隔离测试工作空间")
            })
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(wsId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(name, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(desc, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(new[] { "benchmark" }, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """UPDATE local_owner SET "DefaultWorkspaceId" = @ws WHERE "Id" = @owner;""";
            cmd.Parameters.AddWithValue("ws", primaryWsId);
            cmd.Parameters.AddWithValue("owner", ownerId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // --- projects & project_closures (ancestor-only archive on parent; child ArchivedAt stays null) ---
        var projectRows = new List<(Guid Id, Guid? ParentId, string Name, DateTimeOffset? ArchivedAt)>
        {
            (primaryProjectId, null, "主基准项目", null),
            (archivedProjectId, null, "已归档父项目", now.AddDays(-10)),
            (archivedChildProjectId, archivedProjectId, "已归档子项目", null)
        };
        for (var i = 0; i < childProjectIds.Length; i++)
            projectRows.Add((childProjectIds[i], primaryProjectId, $"子基准项目-{i + 1}", null));

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY projects ("Id", "ParentId", "Name", "NormalizedName", "Description", "OwnerUserId", "CreatedBy", "CreatedAt", "UpdatedAt", "MetadataVersion", "ArchivedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var p in projectRows)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(p.Id, NpgsqlDbType.Uuid, ct);
                if (p.ParentId.HasValue) await writer.WriteAsync(p.ParentId.Value, NpgsqlDbType.Uuid, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(p.Name, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(p.Name.ToUpperInvariant(), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"合成项目 {p.Name}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                if (p.ArchivedAt.HasValue) await writer.WriteAsync(p.ArchivedAt.Value, NpgsqlDbType.TimestampTz, ct);
                else await writer.WriteNullAsync(ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY project_closures ("AncestorId", "DescendantId", "Depth") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var p in projectRows)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(p.Id, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(p.Id, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                if (p.ParentId is Guid parentId)
                {
                    await writer.StartRowAsync(ct);
                    await writer.WriteAsync(parentId, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(p.Id, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                }
            }
            await writer.CompleteAsync(ct);
        }

        // --- Golden & trap identifiers ---
        var goldenDocLockPrefixId = NextId();
        var goldenDocDeadlockId = NextId();
        var goldenDocPermId = NextId();
        var goldenDocSemverId = NextId();
        var goldenDocScopedTagId = NextId();
        var distractorPrimaryWsTagDocId = NextId();
        var decoySecondaryWsNearTagDocId = NextId();
        var decoyPermOnlyDocId = NextId();
        var goldenDocDeepChunkId = NextId();
        var goldenReqId = NextId();
        var goldenTaskId = NextId();
        var goldenSiteId = NextId();
        var goldenSiteReleaseId = NextId();
        var decoySiteOnlySiteId = NextId();
        var decoySiteOnlyRelId = NextId();

        var trapArchivedReqId = NextId();
        var trapArchivedTaskId = NextId();
        var trapHighRiskDocId = NextId();
        var trapHighRiskSiteId = NextId();
        var trapHighRiskSiteRelId = NextId();
        var trapExpiredDocId = NextId();
        var trapExpiredSiteId = NextId();
        var trapExpiredSiteRelId = NextId();

        var reqIds = new Guid[reqCount];
        var reqProjIds = new Guid[reqCount];
        for (var i = 0; i < reqCount; i++)
        {
            reqIds[i] = NextId();
            reqProjIds[i] = i < reqCount / 2 ? primaryProjectId : activeProjectIds[1 + (i % childProjectIds.Length)];
        }

        // --- project_requirements ---
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY project_requirements ("Id", "ProjectId", "Title", "Description", "DescriptionFormat", "Status", "Priority", "TagsJson", "CreatedBy", "CreatedAt", "UpdatedAt", "Version") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < reqCount; i++)
            {
                var status = (i % 4) switch { 0 => "active", 1 => "draft", 2 => "completed", _ => "active" };
                var priority = (i % 4) switch { 0 => "high", 1 => "medium", 2 => "low", _ => "urgent" };
                var ts = now.AddSeconds(-i - 10);
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(reqIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(reqProjIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"合成需求-{i:D6}-{topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"常规产品需求说明 {i} {topic}", NpgsqlDbType.Text, ct);
                await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(status, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(priority, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("""["iteration"]""", NpgsqlDbType.Jsonb, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
            }

            // Golden requirement
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(goldenReqId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(primaryProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("PROJ-123 检索性能基线优化", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync($"支撑工作台全领域检索，{ReqDescNeedle}。", NpgsqlDbType.Text, ct);
            await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("active", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("high", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("""["PROJ-123","perf"]""", NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);

            // Archived subtree trap requirement
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(trapArchivedReqId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(archivedChildProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("归档需求陷阱", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync($"包含 {SentinelTrapText} 的已归档需求。", NpgsqlDbType.Text, ct);
            await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("active", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("high", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync($"""["{TrapHumanTag}"]""", NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(now.AddDays(-11), NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(now.AddDays(-11), NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);

            await writer.CompleteAsync(ct);
        }

        // --- project_tasks (ScheduleStart/ScheduleEnd are generated columns: omit!) ---
        var taskIds = new Guid[taskCount];
        var taskProjIds = new Guid[taskCount];
        for (var i = 0; i < taskCount; i++)
        {
            taskIds[i] = NextId();
            taskProjIds[i] = i < taskCount / 2 ? primaryProjectId : activeProjectIds[1 + (i % childProjectIds.Length)];
        }

        var taskEventCount = 0;
        var taskTagCount = 0;
        var baseDate = DateOnly.FromDateTime(now.UtcDateTime);

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY project_tasks ("Id", "ProjectId", "RequirementId", "Title", "Description", "DescriptionFormat", "AssigneeId", "PlannedStartDate", "DueDate", "Status", "StatusCategory", "CreatedBy", "CreatedAt", "UpdatedAt", "Version", "ReopenedVersion", "SpentPoints") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < taskCount; i++)
            {
                var cat = (i % 5) switch { 0 => "todo", 1 => "in_progress", 2 => "done", 3 => "todo", _ => "in_progress" };
                var status = cat;
                var ts = now.AddSeconds(-i - 10);
                var ungrouped = i % 10 == 0;
                Guid? linkedReq = ungrouped ? null : reqIds[i % (reqCount / 2)];
                var projId = ungrouped ? taskProjIds[i] : reqProjIds[i % (reqCount / 2)];
                taskProjIds[i] = projId;
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(taskIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(projId, NpgsqlDbType.Uuid, ct);
                if (linkedReq.HasValue) await writer.WriteAsync(linkedReq.Value, NpgsqlDbType.Uuid, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync($"合成任务-{i:D6}-{topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"常规工程任务说明 {i} {topic}", NpgsqlDbType.Text, ct);
                await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(baseDate.AddDays(-(i % 14)), NpgsqlDbType.Date, ct);
                await writer.WriteAsync(baseDate.AddDays((i % 21) + 1), NpgsqlDbType.Date, ct);
                await writer.WriteAsync(status, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(cat, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(0L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(0m, NpgsqlDbType.Numeric, ct);
            }

            // Golden task
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(goldenTaskId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(primaryProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(goldenReqId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("慢通道限流与 HTTP_429 退避", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("处理上游 HTTP_429 响应并触发全局冷却退避策略。", NpgsqlDbType.Text, ct);
            await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(baseDate.AddDays(-2), NpgsqlDbType.Date, ct);
            await writer.WriteAsync(baseDate.AddDays(5), NpgsqlDbType.Date, ct);
            await writer.WriteAsync("in_progress", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("in_progress", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(2L, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(0L, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(0m, NpgsqlDbType.Numeric, ct);

            // Archived subtree trap task
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(trapArchivedTaskId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(archivedChildProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(trapArchivedReqId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("归档任务陷阱", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync($"包含 {SentinelTrapText} 的已归档任务。", NpgsqlDbType.Text, ct);
            await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteNullAsync(ct);
            await writer.WriteNullAsync(ct);
            await writer.WriteAsync("todo", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("todo", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(now.AddDays(-11), NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(now.AddDays(-11), NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(0L, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(0m, NpgsqlDbType.Numeric, ct);

            await writer.CompleteAsync(ct);
        }

        // --- project_task_events (recent progress notes on 20% of tasks + golden task) ---
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY project_task_events ("TaskId", "Version", "ProjectId", "ActorId", "Channel", "At", "Kind", "Note", "NoteFormat", "NotePlainSummary", "Changes", "ClientRequestId", "IntentHash", "FirstStatusCode") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < taskCount; i += 5)
            {
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                var note = $"常规进度说明 {i}：完成 {topic} 联调。";
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(taskIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(taskProjIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync("web", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(now.AddSeconds(-i), NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync("progress", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(note, NpgsqlDbType.Text, ct);
                await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(note, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("{}", NpgsqlDbType.Jsonb, ct);
                await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(HexSha256(i + 1), NpgsqlDbType.Char, ct);
                await writer.WriteAsync((short)200, NpgsqlDbType.Smallint, ct);
                taskEventCount++;
            }

            // Golden task progress event
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(goldenTaskId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(2L, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(primaryProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("web", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync("progress", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync($"{TaskNoteNeedle}：已完成全局冷却压测验证。", NpgsqlDbType.Text, ct);
            await writer.WriteAsync("markdown", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(TaskNoteNeedle, NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync("{}", NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(HexSha256(999_999), NpgsqlDbType.Char, ct);
            await writer.WriteAsync((short)200, NpgsqlDbType.Smallint, ct);
            taskEventCount++;

            await writer.CompleteAsync(ct);
        }

        // --- task_tags (ensure ungrouped tasks include "perf" tag so tag+ungrouped benchmark is non-empty) ---
        static string TaskTagFor(int index)
        {
            var ungrouped = index % 10 == 0;
            return ungrouped && (index / 10) % 4 == 0
                ? "perf"
                : SyntheticTags[index % SyntheticTags.Length];
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY task_tags ("TaskId", "TagKey", "ProjectId", "Tag", "SortOrder") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < taskCount; i++)
            {
                var ungrouped = i % 10 == 0;
                if (i % 2 != 0 && !ungrouped)
                    continue;
                var tag = TaskTagFor(i);
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(taskIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(tag, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(taskProjIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(tag, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync((short)0, NpgsqlDbType.Smallint, ct);
                taskTagCount++;
            }

            await writer.StartRowAsync(ct);
            await writer.WriteAsync(goldenTaskId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("http_429", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(primaryProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync("HTTP_429", NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync((short)0, NpgsqlDbType.Smallint, ct);
            taskTagCount++;

            await writer.StartRowAsync(ct);
            await writer.WriteAsync(trapArchivedTaskId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(TrapHumanTag, NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync(archivedChildProjectId, NpgsqlDbType.Uuid, ct);
            await writer.WriteAsync(TrapHumanTag, NpgsqlDbType.Varchar, ct);
            await writer.WriteAsync((short)0, NpgsqlDbType.Smallint, ct);
            taskTagCount++;

            await writer.CompleteAsync(ct);
        }

        // --- Prepare file_nodes (roots + bg docs + bg assets + golden docs + trap docs) ---
        var docIds = new Guid[docCount];
        var docRevIds = new Guid[docCount];
        for (var i = 0; i < docCount; i++)
        {
            docIds[i] = NextId();
            docRevIds[i] = NextId();
        }
        var assetIds = new Guid[assetCount];
        var assetRevIds = new Guid[assetCount];
        for (var i = 0; i < assetCount; i++)
        {
            assetIds[i] = NextId();
            assetRevIds[i] = NextId();
        }

        var specialDocs = new List<SpecialDoc>
        {
            new(goldenDocLockPrefixId, NextId(), primaryWsId, primaryRootId, "锁定策略说明.md", "", [], [],
                "锁定策略与并发控制说明，不含其他词。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(goldenDocDeadlockId, NextId(), primaryWsId, primaryRootId, "并发故障记录.md", "", [], [],
                "排查死锁。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(goldenDocPermId, NextId(), primaryWsId, primaryRootId, "权限模型设计.md", "", [], [],
                "精细化权限控制与单用户访问边界规范。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(decoyPermOnlyDocId, NextId(), primaryWsId, primaryRootId, "权限单独干扰文档.md", "", [], [],
                "仅讨论权限边界，不提及任何静态发布概念。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(goldenDocSemverId, NextId(), primaryWsId, primaryRootId, "发布说明-v0.1.0-rc.1.md", "", [], [],
                "版本 v0.1.0-rc.1 索引升级与回滚核验记录。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(goldenDocScopedTagId, NextId(), secondaryWsId, secondaryRootId, "隔离空间标签文档.md", "次空间专属文档", [ScopedHumanTag], [],
                "用于验证精确标签过滤与工作空间作用域。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(decoySecondaryWsNearTagDocId, NextId(), secondaryWsId, secondaryRootId, "近似标签干扰文档.md", "次空间近似标签干扰项", [NearScopedHumanTag], [],
                "用于验证精确标签匹配不会误命中前缀标签。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(distractorPrimaryWsTagDocId, NextId(), primaryWsId, primaryRootId, "主空间同标签文档.md", "主空间干扰文档", [ScopedHumanTag], [],
                "不应出现在次空间作用域过滤结果中。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(goldenDocDeepChunkId, NextId(), primaryWsId, primaryRootId, "深层文档分块样例.md", "", [], [],
                $"本分块包含 {DeepDocChunkNeedle} 以便验证 GIN 倒排分块命中。", null, DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "none"),
            new(trapHighRiskDocId, NextId(), primaryWsId, primaryRootId, "风险文档样本.md", "", [TrapHumanTag], [TrapGeneratedTag, ContentSecurityScanner.HighRiskPrimaryTag],
                $"包含 {SentinelTrapText} 的高危文档正文。", $"{SentinelTrapText} 高危摘要", DeepSeekSummaryClient.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, "high"),
            new(trapExpiredDocId, NextId(), primaryWsId, primaryRootId, "旧策略文档样本.md", "", [TrapHumanTag], [TrapGeneratedTag],
                $"包含 {SentinelTrapText} 的旧策略文档正文。", $"{SentinelTrapText} 旧策略摘要", DeepSeekSummaryClient.PolicyVersion, "v0-expired", "none")
        };

        // --- file_nodes ---
        var fileNodeCount = 0;
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY file_nodes ("Id", "WorkspaceId", "ParentId", "Name", "NormalizedName", "Description", "Tags", "Kind", "SortOrder", "TreeVersion", "CurrentRevisionId", "CreatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var (rootId, wsId) in new[] { (primaryRootId, primaryWsId), (secondaryRootId, secondaryWsId) })
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(rootId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(wsId, NpgsqlDbType.Uuid, ct);
                await writer.WriteNullAsync(ct);
                await writer.WriteAsync("root", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("ROOT", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync((int)FileNodeKind.Folder, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(0L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteNullAsync(ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                fileNodeCount++;
            }

            for (var i = 0; i < docCount; i++)
            {
                var name = $"doc-{i:D6}-t{i % SyntheticTopics.Length:D2}.md";
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(docIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(primaryWsId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(primaryRootId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(name, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(name.ToUpperInvariant(), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"合成技术文档 {i}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(new[] { SyntheticTags[i % SyntheticTags.Length] }, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync((int)FileNodeKind.Markdown, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync((long)(i + 1), NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
                fileNodeCount++;
            }

            for (var i = 0; i < assetCount; i++)
            {
                var name = $"asset-{i:D6}.png";
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(assetIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(primaryWsId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(primaryRootId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(name, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(name.ToUpperInvariant(), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"静态资源附件 {i}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(new[] { "asset" }, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync((int)FileNodeKind.Image, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync((long)(docCount + i + 1), NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(assetRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
                fileNodeCount++;
            }

            foreach (var sd in specialDocs)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sd.NodeId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.WorkspaceId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.ParentId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.Name, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sd.Name.ToUpperInvariant(), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sd.Description, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sd.HumanTags, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync((int)FileNodeKind.Markdown, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(0L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                fileNodeCount++;
            }

            await writer.CompleteAsync(ct);
        }

        // --- file_revisions ---
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY file_revisions ("Id", "FileNodeId", "RevisionNumber", "AuthorUserId", "BlobKey", "ContentType", "Length", "Sha256", "SourceKind", "SecurityRiskLevel", "SecurityCategories", "CreatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < docCount; i++)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"bench/doc/{i:D6}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("text/markdown", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(256L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(HexSha256(i + 10_000), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("web", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("none", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
            }
            for (var i = 0; i < assetCount; i++)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(assetRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(assetIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"bench/asset/{i:D6}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("image/png", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(1024L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(HexSha256(i + 200_000), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("web", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("none", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
            }
            foreach (var sd in specialDocs)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.NodeId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"bench/special/{sd.NodeId:N}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("text/markdown", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(256L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(HexSha256(sd.NodeId.GetHashCode()), NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync("web", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sd.RiskLevel, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            }
            await writer.CompleteAsync(ct);
        }

        // --- file_search_projections ---
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY file_search_projections ("FileNodeId", "TargetRevisionId", "IndexedRevisionId", "GeneratedRevisionId", "ExtractedText", "Summary", "Tags", "PolicyVersion", "State", "Attempts", "NextAttemptAt", "LexicalState", "LexicalRevisionId", "LexicalPolicyVersion", "LexicalAttempts", "LexicalNextAttemptAt", "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt", "SecurityRiskLevel", "SecurityCategories", "SecurityScannedAt", "NeedsBackfill", "UpdatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < docCount; i++)
            {
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                var ts = now.AddSeconds(-i - 10);
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(docIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"常规技术手册 {i} {topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"摘要 {i} {topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(DeepSeekSummaryClient.PolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync((int)FileIndexState.Complete, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)LexicalIndexState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(DeepSeekSummaryClient.PolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)EnrichmentState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync("none", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
            }

            foreach (var sd in specialDocs)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sd.NodeId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.ChunkBody, NpgsqlDbType.Varchar, ct);
                if (sd.Summary is not null) await writer.WriteAsync(sd.Summary, NpgsqlDbType.Varchar, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(sd.GeneratedTags, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(sd.PolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync((int)FileIndexState.Complete, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)LexicalIndexState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.LexicalPolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)EnrichmentState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(sd.RiskLevel, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            }

            await writer.CompleteAsync(ct);
        }

        // --- file_search_chunks (SearchVector is generated: omit!) ---
        var fileChunkCount = 0;
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY file_search_chunks ("Id", "WorkspaceId", "FileNodeId", "RevisionId", "ChunkIndex", "HeadingPath", "ContentText", "ContentSha256", "ByteLength", "TokenizedVector", "UpdatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < docCount; i++)
            {
                var vec = fillerChunkVectors[i % fillerChunkVectors.Length];
                var body = $"filler chunk {i} {SyntheticTopics[i % SyntheticTopics.Length]} "
                    + "alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho sigma tau";
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(primaryWsId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(docRevIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync($"第 {i % 12 + 1} 章", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(body, NpgsqlDbType.Text, ct);
                await writer.WriteAsync(HexSha256(i + 300_000), NpgsqlDbType.Char, ct);
                await writer.WriteAsync(Encoding.UTF8.GetByteCount(body), NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
                fileChunkCount++;
            }

            foreach (var sd in specialDocs)
            {
                var vec = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('B', sd.Name, 32),
                    ('D', sd.ChunkBody, 256));
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.WorkspaceId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.NodeId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sd.RevId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync("核心章节", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sd.ChunkBody, NpgsqlDbType.Text, ct);
                await writer.WriteAsync(HexSha256(sd.RevId.GetHashCode()), NpgsqlDbType.Char, ct);
                await writer.WriteAsync(Encoding.UTF8.GetByteCount(sd.ChunkBody), NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                fileChunkCount++;
            }

            await writer.CompleteAsync(ct);
        }

        // --- sites, site_releases, site_search_projections, site_search_chunks ---
        var siteIds = new Guid[siteCount];
        var siteRelIds = new Guid[siteCount];
        for (var i = 0; i < siteCount; i++)
        {
            siteIds[i] = NextId();
            siteRelIds[i] = NextId();
        }

        var specialSites = new[]
        {
            (Id: goldenSiteId, RelId: goldenSiteReleaseId, Title: "门户指南站点", Desc: "", HumanTags: Array.Empty<string>(), GenTags: Array.Empty<string>(),
                Summary: (string?)"站点权限与访问控制指南摘要。", Policy: SiteSearchProjection.CurrentPolicyVersion, LexicalPolicy: SiteSearchProjection.CurrentPolicyVersion, Risk: "none"),
            (Id: decoySiteOnlySiteId, RelId: decoySiteOnlyRelId, Title: "站点单独干扰项", Desc: "", HumanTags: Array.Empty<string>(), GenTags: Array.Empty<string>(),
                Summary: (string?)"仅介绍站点基础布局，不含另一检索词。", Policy: SiteSearchProjection.CurrentPolicyVersion, LexicalPolicy: SiteSearchProjection.CurrentPolicyVersion, Risk: "none"),
            (Id: trapHighRiskSiteId, RelId: trapHighRiskSiteRelId, Title: "高危站点样本", Desc: "", HumanTags: new[] { TrapHumanTag }, GenTags: new[] { TrapGeneratedTag, ContentSecurityScanner.HighRiskPrimaryTag },
                Summary: (string?)$"{SentinelTrapText} 高危站点摘要", Policy: SiteSearchProjection.CurrentPolicyVersion, LexicalPolicy: SiteSearchProjection.CurrentPolicyVersion, Risk: "high"),
            (Id: trapExpiredSiteId, RelId: trapExpiredSiteRelId, Title: "旧策略站点样本", Desc: "", HumanTags: new[] { TrapHumanTag }, GenTags: new[] { TrapGeneratedTag },
                Summary: (string?)$"{SentinelTrapText} 旧策略站点摘要", Policy: SiteSearchProjection.CurrentPolicyVersion, LexicalPolicy: "v0-expired", Risk: "none")
        };

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY sites ("Id", "OwnerUserId", "Title", "Description", "Tags", "IsPublic", "PublicLinksOnly", "SharingGeneration", "MetadataVersion", "CurrentReleaseId", "CreatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < siteCount; i++)
            {
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(siteIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"静态站点-{i:D4}-{topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"静态帮助站点说明 {i} {topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(new[] { "site" }, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
            }
            foreach (var sp in specialSites)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sp.Id, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.Title, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sp.Desc, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(sp.HumanTags, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint, ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY site_releases ("Id", "SiteId", "AuthorUserId", "CreatedAt", "SecurityRiskLevel", "SecurityCategories", "SecurityTags") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < siteCount; i++)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(siteIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now.AddSeconds(-i - 10), NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync("none", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
            }
            foreach (var sp in specialSites)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.Id, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(ownerId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(sp.Risk, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
            }
            await writer.CompleteAsync(ct);
        }

        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY site_search_projections ("SiteId", "TargetReleaseId", "IndexedReleaseId", "GeneratedReleaseId", "ExtractedText", "Summary", "Tags", "PolicyVersion", "State", "Attempts", "NextAttemptAt", "LexicalState", "LexicalReleaseId", "LexicalPolicyVersion", "LexicalAttempts", "LexicalNextAttemptAt", "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt", "SecurityRiskLevel", "SecurityCategories", "SecurityScannedAt", "NeedsBackfill", "UpdatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < siteCount; i++)
            {
                var topic = SyntheticTopics[i % SyntheticTopics.Length];
                var ts = now.AddSeconds(-i - 10);
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(siteIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync($"静态帮助站点 {i} {topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync($"站点摘要 {i} {topic}", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(SiteSearchProjection.CurrentPolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync((int)FileIndexState.Complete, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)LexicalIndexState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(SiteSearchProjection.CurrentPolicyVersion, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)EnrichmentState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync("none", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
            }
            foreach (var sp in specialSites)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(sp.Id, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.Title, NpgsqlDbType.Varchar, ct);
                if (sp.Summary is not null) await writer.WriteAsync(sp.Summary, NpgsqlDbType.Varchar, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(sp.GenTags, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(sp.Policy, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync((int)FileIndexState.Complete, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)LexicalIndexState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(sp.RelId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(sp.LexicalPolicy, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync((short)EnrichmentState.Complete, NpgsqlDbType.Smallint, ct);
                await writer.WriteAsync(1, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(sp.Risk, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(Array.Empty<string>(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(false, NpgsqlDbType.Boolean, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
            }
            await writer.CompleteAsync(ct);
        }

        // --- site_search_chunks (multi-page sites + golden deep page chunk + trap site chunks) ---
        var siteChunkCount = 0;
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY site_search_chunks ("Id", "SiteId", "ReleaseId", "PagePath", "ChunkIndex", "HeadingPath", "ContentText", "ContentSha256", "ByteLength", "SearchVector", "UpdatedAt") FROM STDIN (FORMAT BINARY)""", ct))
        {
            for (var i = 0; i < siteCount; i++)
            {
                var ts = now.AddSeconds(-i - 10);
                for (var p = 0; p < pagesPerSite; p++)
                {
                    for (var c = 0; c < chunksPerSitePage; c++)
                    {
                        var vec = fillerChunkVectors[(i + p + c) % fillerChunkVectors.Length];
                        var pagePath = $"/docs/site-{i:D4}/page-{p:D3}.html";
                        var body = $"site {i} page {p} chunk {c} {SyntheticTopics[(i + p) % SyntheticTopics.Length]} "
                            + "omega sigma theta lambda delta gamma kappa zeta epsilon beta alpha static portal content";
                        await writer.StartRowAsync(ct);
                        await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                        await writer.WriteAsync(siteIds[i], NpgsqlDbType.Uuid, ct);
                        await writer.WriteAsync(siteRelIds[i], NpgsqlDbType.Uuid, ct);
                        await writer.WriteAsync(pagePath, NpgsqlDbType.Varchar, ct);
                        await writer.WriteAsync(c, NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync($"指南 > 第 {p + 1} 节", NpgsqlDbType.Varchar, ct);
                        await writer.WriteAsync(body, NpgsqlDbType.Text, ct);
                        await writer.WriteAsync(HexSha256(400_000 + i * 1000 + p * 10 + c), NpgsqlDbType.Char, ct);
                        await writer.WriteAsync(Encoding.UTF8.GetByteCount(body), NpgsqlDbType.Integer, ct);
                        await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                        await writer.WriteAsync(ts, NpgsqlDbType.TimestampTz, ct);
                        siteChunkCount++;
                    }
                }
            }

            // Golden multi-page site (200 pages * 5 chunks = 1,000 chunks; deep page #15 holds DeepSiteNeedle ONLY in site_search_chunks!)
            for (var p = 1; p <= goldenSitePages; p++)
            {
                for (var c = 0; c < goldenChunksPerPage; c++)
                {
                    var isDeep = p == 15 && c == 0;
                    var pagePath = $"/docs/deep/section-{p:D3}.html";
                    var heading = isDeep ? DeepSiteHeadingPath : $"运维手册 > 第 {p} 章 > 节 {c + 1}";
                    var body = isDeep
                        ? $"{DeepSiteNeedle} {DeepSiteExplainToken}：静态发布页深层分块定位校验。"
                        : $"门户常规章节 {p}-{c}，站点基础说明与静态页面结构 "
                            + "omega sigma theta lambda delta gamma kappa zeta epsilon beta alpha.";
                    var vec = isDeep
                        ? CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                            ('B', $"{pagePath} {heading}", 64),
                            ('D', body, 256))
                        : fillerChunkVectors[(p + c) % fillerChunkVectors.Length];
                    await writer.StartRowAsync(ct);
                    await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(goldenSiteId, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(goldenSiteReleaseId, NpgsqlDbType.Uuid, ct);
                    await writer.WriteAsync(pagePath, NpgsqlDbType.Varchar, ct);
                    await writer.WriteAsync(c, NpgsqlDbType.Integer, ct);
                    await writer.WriteAsync(heading, NpgsqlDbType.Varchar, ct);
                    await writer.WriteAsync(body, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(HexSha256(900_000 + p * 10 + c), NpgsqlDbType.Char, ct);
                    await writer.WriteAsync(Encoding.UTF8.GetByteCount(body), NpgsqlDbType.Integer, ct);
                    await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                    await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                    siteChunkCount++;
                }
            }

            // Trap site chunks containing SentinelTrapText
            foreach (var trap in new[] { (trapHighRiskSiteId, trapHighRiskSiteRelId), (trapExpiredSiteId, trapExpiredSiteRelId) })
            {
                var body = $"包含 {SentinelTrapText} 的受隔离站点正文。";
                var vec = CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('D', body, 128));
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(trap.Item1, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(trap.Item2, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync("/index.html", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(0, NpgsqlDbType.Integer, ct);
                await writer.WriteAsync("陷阱", NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(body, NpgsqlDbType.Text, ct);
                await writer.WriteAsync(HexSha256(trap.Item1.GetHashCode()), NpgsqlDbType.Char, ct);
                await writer.WriteAsync(Encoding.UTF8.GetByteCount(body), NpgsqlDbType.Integer, ct);
                await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                await writer.WriteAsync(now, NpgsqlDbType.TimestampTz, ct);
                siteChunkCount++;
            }

            await writer.CompleteAsync(ct);
        }

        // --- search_documents ---
        var totalSearchDocs = 0;
        await using (var writer = await conn.BeginBinaryImportAsync(
            """COPY search_documents ("Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath", "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel", "LexicalRevisionId", "UpdatedAt", "SearchVector") FROM STDIN (FORMAT BINARY)""", ct))
        {
            async Task WriteSearchDocAsync(
                string type, Guid resId, Guid containerId, string? path, string title, string snippet,
                string[] tags, string? status, string risk, Guid? lexRev, DateTimeOffset updatedAt, NpgsqlTsVector vec)
            {
                await writer.StartRowAsync(ct);
                await writer.WriteAsync(NextId(), NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(type, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(resId, NpgsqlDbType.Uuid, ct);
                await writer.WriteAsync(containerId, NpgsqlDbType.Uuid, ct);
                if (path is not null) await writer.WriteAsync(path, NpgsqlDbType.Varchar, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(title, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(snippet, NpgsqlDbType.Varchar, ct);
                await writer.WriteAsync(tags, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                if (status is not null) await writer.WriteAsync(status, NpgsqlDbType.Varchar, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(risk, NpgsqlDbType.Varchar, ct);
                if (lexRev.HasValue) await writer.WriteAsync(lexRev.Value, NpgsqlDbType.Uuid, ct);
                else await writer.WriteNullAsync(ct);
                await writer.WriteAsync(updatedAt, NpgsqlDbType.TimestampTz, ct);
                await writer.WriteAsync(vec, NpgsqlDbType.TsVector, ct);
                totalSearchDocs++;
            }

            // Workspaces
            await WriteSearchDocAsync("workspace", primaryWsId, primaryWsId, null, "主基准工作空间", "合成主知识与文档工作空间",
                ["benchmark"], null, "none", null, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', "主基准工作空间", 32)));
            await WriteSearchDocAsync("workspace", secondaryWsId, secondaryWsId, null, "次基准工作空间", "合成作用域隔离测试工作空间",
                ["benchmark"], null, "none", null, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', "次基准工作空间", 32)));

            // Projects (including archived ones to verify negative filtering)
            foreach (var p in projectRows)
            {
                await WriteSearchDocAsync("project", p.Id, p.Id, p.Name, p.Name, $"合成项目 {p.Name}",
                    [], null, "none", null, now,
                    CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', p.Name, 32)));
            }

            // Background documents (~1.5% include "权限" for realistic GIN multi-hit latency testing)
            for (var i = 0; i < docCount; i++)
            {
                var topicIdx = i % SyntheticTopics.Length;
                var topic = SyntheticTopics[topicIdx];
                var includePerm = i % 200 == 0;
                var code = rng.Next(1000, 999999).ToString("x", CultureInfo.InvariantCulture);
                var title = includePerm
                    ? $"权限规范-{i:D6}-{code}"
                    : $"doc-{i:D6}-{topic}-{code}";
                await WriteSearchDocAsync(
                    "document", docIds[i], primaryWsId, $"docs/doc-{i:D6}.md", title,
                    $"常规技术手册 {i} {topic}",
                    [SyntheticTags[i % SyntheticTags.Length]],
                    null, "none", docRevIds[i], now.AddSeconds(-i - 10),
                    includePerm ? permDocVector : docTopicVectors[topicIdx]);
            }

            // Background assets
            for (var i = 0; i < assetCount; i++)
            {
                var name = $"asset-{i:D6}.png";
                await WriteSearchDocAsync(
                    "asset", assetIds[i], primaryWsId, $"assets/{name}", name,
                    $"静态资源附件 {i}",
                    ["asset"], null, "none", null, now.AddSeconds(-i - 10), assetVector);
            }

            // Background requirements
            for (var i = 0; i < reqCount; i++)
            {
                var topicIdx = i % SyntheticTopics.Length;
                var topic = SyntheticTopics[topicIdx];
                var status = (i % 4) switch { 0 => "active", 1 => "draft", 2 => "completed", _ => "active" };
                await WriteSearchDocAsync(
                    "requirement", reqIds[i], reqProjIds[i], "主基准项目", $"合成需求-{i:D6}-{topic}",
                    $"常规产品需求说明 {i} {topic}",
                    ["iteration"], status, "none", null, now.AddSeconds(-i - 10), reqTopicVectors[topicIdx]);
            }

            // Background tasks (keep search_documents tags synced with task_tags)
            for (var i = 0; i < taskCount; i++)
            {
                var topicIdx = i % SyntheticTopics.Length;
                var topic = SyntheticTopics[topicIdx];
                var cat = (i % 5) switch { 0 => "todo", 1 => "in_progress", 2 => "done", 3 => "todo", _ => "in_progress" };
                var taskTag = TaskTagFor(i);
                await WriteSearchDocAsync(
                    "task", taskIds[i], taskProjIds[i], "主基准项目", $"合成任务-{i:D6}-{topic}",
                    $"常规工程任务说明 {i} {topic}",
                    [taskTag], cat, "none", null, now.AddSeconds(-i - 10), taskTopicVectors[topicIdx]);
            }

            // Background sites
            for (var i = 0; i < siteCount; i++)
            {
                var topicIdx = i % SyntheticTopics.Length;
                var topic = SyntheticTopics[topicIdx];
                await WriteSearchDocAsync(
                    "site", siteIds[i], siteIds[i], $"静态站点-{i:D4}", $"静态站点-{i:D4}-{topic}",
                    $"静态帮助站点说明 {i} {topic}",
                    ["site"], null, "none", siteRelIds[i], now.AddSeconds(-i - 10), siteTopicVectors[topicIdx]);
            }

            // Special golden + trap docs
            foreach (var sd in specialDocs)
            {
                var allTags = sd.HumanTags.Concat(sd.GeneratedTags).Distinct(StringComparer.Ordinal).ToArray();
                var vec = sd.NodeId == goldenDocDeepChunkId
                    // Keep DeepDocChunkNeedle ONLY in file_search_chunks to verify chunk GIN branch directly!
                    ? CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer, ('A', sd.Name, 32))
                    : CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                        ('A', sd.Name, 32),
                        ('B', string.Join(' ', allTags), 32),
                        ('D', sd.ChunkBody, 256));
                await WriteSearchDocAsync(
                    "document", sd.NodeId, sd.WorkspaceId, $"golden/{sd.Name}", sd.Name,
                    sd.ChunkBody, allTags, null, sd.RiskLevel, sd.RevId, now, vec);
            }

            // Golden requirement
            await WriteSearchDocAsync(
                "requirement", goldenReqId, primaryProjectId, "主基准项目",
                "PROJ-123 检索性能基线优化",
                $"支撑工作台全领域检索，{ReqDescNeedle}。",
                ["PROJ-123", "perf"], "active", "none", null, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "PROJ-123 检索性能基线优化", 64),
                    ('B', "PROJ-123 perf", 32),
                    ('D', $"支撑工作台全领域检索，{ReqDescNeedle}。", 128)));

            // Archived trap requirement
            await WriteSearchDocAsync(
                "requirement", trapArchivedReqId, archivedChildProjectId, "已归档父项目 / 已归档子项目",
                "归档需求陷阱",
                $"包含 {SentinelTrapText} 的已归档需求。",
                [TrapHumanTag], "active", "none", null, now.AddDays(-11),
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "归档需求陷阱", 32),
                    ('D', $"包含 {SentinelTrapText} 的已归档需求。", 64)));

            // Golden task (includes recent progress note needle)
            await WriteSearchDocAsync(
                "task", goldenTaskId, primaryProjectId, "主基准项目",
                "慢通道限流与 HTTP_429 退避",
                $"处理上游 HTTP_429 响应。进度：{TaskNoteNeedle}：已完成全局冷却压测验证。",
                ["HTTP_429"], "in_progress", "none", null, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "慢通道限流与 HTTP_429 退避", 64),
                    ('B', "HTTP_429", 32),
                    ('D', $"处理上游 HTTP_429 响应并触发全局冷却退避策略。{TaskNoteNeedle}：已完成全局冷却压测验证。", 128)));

            // Archived trap task
            await WriteSearchDocAsync(
                "task", trapArchivedTaskId, archivedChildProjectId, "已归档父项目 / 已归档子项目",
                "归档任务陷阱",
                $"包含 {SentinelTrapText} 的已归档任务。",
                [TrapHumanTag], "todo", "none", null, now.AddDays(-11),
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "归档任务陷阱", 32),
                    ('D', $"包含 {SentinelTrapText} 的已归档任务。", 64)));

            // Golden site (DeepSiteNeedle intentionally omitted here so Q10 proves deep site_search_chunks hit)
            await WriteSearchDocAsync(
                "site", goldenSiteId, goldenSiteId, "门户指南站点",
                "门户指南站点",
                "站点权限与访问控制指南摘要。",
                [], null, "none", goldenSiteReleaseId, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "门户指南站点", 32),
                    ('D', "站点权限与访问控制指南摘要。", 128)));

            // Single-term site decoy ("站点" only)
            await WriteSearchDocAsync(
                "site", decoySiteOnlySiteId, decoySiteOnlySiteId, "站点单独干扰项",
                "站点单独干扰项",
                "仅介绍站点基础布局，不含另一检索词。",
                [], null, "none", decoySiteOnlyRelId, now,
                CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                    ('A', "站点单独干扰项", 32),
                    ('D', "仅介绍站点基础布局，不含另一检索词。", 64)));

            // Trap sites
            foreach (var sp in specialSites.Skip(2))
            {
                var allTags = sp.HumanTags.Concat(sp.GenTags).Distinct(StringComparer.Ordinal).ToArray();
                await WriteSearchDocAsync(
                    "site", sp.Id, sp.Id, sp.Title, sp.Title,
                    $"包含 {SentinelTrapText} 的站点正文。",
                    allTags, null, sp.Risk, sp.RelId, now,
                    CjkBigramSearchTokenizer.BuildWeightedTsVector(tokenizer,
                        ('A', sp.Title, 32),
                        ('B', string.Join(' ', allTags), 32),
                        ('D', $"包含 {SentinelTrapText} 的站点正文。", 128)));
            }

            await writer.CompleteAsync(ct);
        }

        // Run VACUUM ANALYZE on all seeded tables so PG 18 cost planner has accurate stats and visibility maps.
        string[] tables =
        [
            "workspaces", "projects", "project_closures", "project_requirements", "project_tasks",
            "project_task_events", "task_tags", "file_nodes", "file_revisions",
            "file_search_projections", "file_search_chunks", "sites", "site_releases",
            "site_search_projections", "site_search_chunks", "search_documents"
        ];
        foreach (var table in tables)
        {
            await using var vacuum = conn.CreateCommand();
            vacuum.CommandTimeout = 120;
            vacuum.CommandText = $"VACUUM ANALYZE {table};";
            await vacuum.ExecuteNonQueryAsync(ct);
        }

        return new SeededCorpus(
            primaryWsId,
            secondaryWsId,
            primaryProjectId,
            archivedChildProjectId,
            goldenDocLockPrefixId,
            goldenDocDeadlockId,
            goldenDocPermId,
            decoyPermOnlyDocId,
            goldenDocSemverId,
            goldenDocScopedTagId,
            distractorPrimaryWsTagDocId,
            decoySecondaryWsNearTagDocId,
            goldenReqId,
            goldenTaskId,
            goldenSiteId,
            decoySiteOnlySiteId,
            trapArchivedReqId,
            trapArchivedTaskId,
            trapHighRiskDocId,
            trapHighRiskSiteId,
            trapExpiredDocId,
            trapExpiredSiteId,
            2,
            projectRows.Count,
            reqCount + 2,
            taskCount + 2,
            taskEventCount,
            taskTagCount,
            fileNodeCount,
            fileChunkCount,
            siteCount + specialSites.Length,
            siteChunkCount,
            totalSearchDocs);
    }

    private sealed class ProductionSqlCaptureInterceptor : DbCommandInterceptor
    {
        public string? CapturedSql { get; private set; }
        public List<NpgsqlParameter> CapturedParameters { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (CapturedSql is null && (
                command.CommandText.Contains("WITH matched_ids AS", StringComparison.Ordinal)
                || command.CommandText.Contains("WITH scored AS", StringComparison.Ordinal)))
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

    private static void InspectPlan(JsonElement node, HashSet<string> seqScans, HashSet<string> indexNames)
    {
        if (node.TryGetProperty("Node Type", out var nt))
        {
            var type = nt.GetString();
            if (type == "Seq Scan" && node.TryGetProperty("Relation Name", out var rel) && rel.GetString() is { } relName)
                seqScans.Add(relName);
            if (node.TryGetProperty("Index Name", out var idx) && idx.GetString() is { } idxName)
                indexNames.Add(idxName);
        }
        if (node.TryGetProperty("Plans", out var plans))
        {
            foreach (var child in plans.EnumerateArray())
                InspectPlan(child, seqScans, indexNames);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoOpBlobStore : IImmutableBlobStore
    {
        public Task PutAsync(string key, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PutAsync(string key, Stream source, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Stream OpenRead(string key) => throw new NotSupportedException();
        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record SpecialDoc(
        Guid NodeId,
        Guid RevId,
        Guid WorkspaceId,
        Guid ParentId,
        string Name,
        string Description,
        string[] HumanTags,
        string[] GeneratedTags,
        string ChunkBody,
        string? Summary,
        string PolicyVersion,
        string LexicalPolicyVersion,
        string RiskLevel);

    private sealed record SeededCorpus(
        Guid PrimaryWorkspaceId,
        Guid SecondaryWorkspaceId,
        Guid PrimaryProjectId,
        Guid TrapArchivedProjectId,
        Guid GoldenDocLockPrefixId,
        Guid GoldenDocDeadlockId,
        Guid GoldenDocPermId,
        Guid DecoyPermOnlyDocId,
        Guid GoldenDocSemverId,
        Guid GoldenDocScopedTagId,
        Guid DistractorPrimaryWsTagDocId,
        Guid DecoySecondaryWsNearTagDocId,
        Guid GoldenReqId,
        Guid GoldenTaskId,
        Guid GoldenSiteId,
        Guid DecoySiteOnlySiteId,
        Guid TrapArchivedReqId,
        Guid TrapArchivedTaskId,
        Guid TrapHighRiskDocId,
        Guid TrapHighRiskSiteId,
        Guid TrapExpiredDocId,
        Guid TrapExpiredSiteId,
        int WorkspaceCount,
        int ProjectCount,
        int RequirementCount,
        int TaskCount,
        int TaskEventCount,
        int TaskTagCount,
        int FileNodeCount,
        int FileChunkCount,
        int SiteCount,
        int SiteChunkCount,
        int TotalSearchDocs);

    private sealed record ExplainReport(string Pattern, string[] SeqScans, string[] IndexNames, string Sql, string PlanJson);
    private sealed record LatencyRow(string Label, double P50Ms, double P95Ms, double P99Ms);
    private sealed record BenchmarkSuiteResult(IReadOnlyList<LatencyRow> PerPattern, LatencyRow Overall);
}
