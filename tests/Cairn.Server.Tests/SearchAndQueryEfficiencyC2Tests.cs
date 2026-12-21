using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Discussions;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Sync;
using Cairn.Server.Tasks;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;

namespace Cairn.Server.Tests;

public sealed class SearchAndQueryEfficiencyC2Tests(SharedPostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturedSql(string sql, (string Name, object? Value, NpgsqlTypes.NpgsqlDbType DbType)[] parameters)
    {
        public string Sql { get; } = sql;
        public (string Name, object? Value, NpgsqlTypes.NpgsqlDbType DbType)[] Parameters { get; } = parameters;
    }

    private sealed class SqlRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public List<CapturedSql> Captured { get; } = [];
        public Func<DbCommand, CancellationToken, Task>? BeforeExecuteAsync { get; set; }

        public void Clear()
        {
            Commands.Clear();
            Captured.Clear();
        }

        private void Capture(DbCommand command)
        {
            Commands.Add(command.CommandText);
            var parameters = new (string Name, object? Value, NpgsqlTypes.NpgsqlDbType DbType)[command.Parameters.Count];
            for (var i = 0; i < command.Parameters.Count; i++)
            {
                var p = (NpgsqlParameter)command.Parameters[i];
                parameters[i] = (p.ParameterName, p.Value, p.NpgsqlDbType);
            }
            Captured.Add(new CapturedSql(command.CommandText, parameters));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Capture(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            if (BeforeExecuteAsync is not null)
                await BeforeExecuteAsync(command, cancellationToken);
            return result;
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Capture(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            if (BeforeExecuteAsync is not null)
                await BeforeExecuteAsync(command, cancellationToken);
            return result;
        }
    }

    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        public int StartedCount;
        public void Reset() => Interlocked.Exchange(ref StartedCount, 0);

        public override DbTransaction TransactionStarted(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
        {
            Interlocked.Increment(ref StartedCount);
            return result;
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref StartedCount);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FakeBlobStore : IImmutableBlobStore
    {
        public Task PutAsync(string key, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PutAsync(string key, Stream source, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Blob store should not be called when projection is cached.");
        public Stream OpenRead(string key) =>
            throw new NotSupportedException("Blob store should not be called when projection is cached.");
        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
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

    private static async Task<Guid> SeedOwnerAndProjectAsync(CairnDbContext db, string projectName = "C2 Project")
    {
        var owner = await db.Owners.SingleOrDefaultAsync(x => x.Id == LocalOwner.OwnerId, Ct);
        if (owner is null)
        {
            db.Owners.Add(new LocalOwner { Id = LocalOwner.OwnerId });
        }
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = projectName,
            Description = "C2 test project",
            OwnerUserId = LocalOwner.OwnerId,
            CreatedBy = LocalOwner.OwnerId,
            MetadataVersion = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Projects.Add(project);
        db.ProjectClosures.Add(new ProjectClosure
        {
            AncestorId = project.Id,
            DescendantId = project.Id,
            Depth = 0
        });
        await db.SaveChangesAsync(Ct);
        return project.Id;
    }

    private static ClaimsPrincipal OwnerPrincipal() => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, LocalOwner.OwnerId.ToString("D")),
        new Claim(ClaimTypes.Name, "Owner")
    ], "Test"));

    private static TaskCursor CreateCursor() => new(DataProtectionProvider.Create("Cairn.C2.Tests"));

    [Fact]
    public async Task TaskListDefersNeedsReassignmentAndGanttUsesScheduleSpanWithoutNPlusOne()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var recorder = new SqlRecorder();
        await using var db = CreateDb(database.ConnectionString, recorder);
        await db.Database.MigrateAsync(Ct);

        var projectId = await SeedOwnerAndProjectAsync(db);
        var today = new ShanghaiBusinessClock(TimeProvider.System).Today;
        var windowFrom = new DateOnly(today.Year, today.Month, 1);
        var windowTo = windowFrom.AddDays(27);
        var now = DateTimeOffset.UtcNow;

        // Seed 210 tasks for LocalOwner and 210 unassigned tasks (both exceed MaxGanttItemsPerAssignee = 200)
        // plus 20 out-of-window done tasks so planner has realistic cardinality.
        var tasks = new List<ProjectTask>(440);
        for (var i = 0; i < 210; i++)
        {
            var start = windowFrom.AddDays(i % 10);
            var end = start.AddDays(3);
            tasks.Add(new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = $"Owner task {i:000}",
                AssigneeId = LocalOwner.OwnerId,
                PlannedStartDate = start,
                DueDate = end,
                Status = "todo",
                StatusCategory = "todo",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = now,
                UpdatedAt = now.AddSeconds(-i),
                Version = 1
            });
            tasks.Add(new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = $"Unassigned task {i:000}",
                AssigneeId = null,
                PlannedStartDate = start,
                DueDate = end,
                Status = "in_progress",
                StatusCategory = "in_progress",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = now,
                UpdatedAt = now.AddSeconds(-i),
                Version = 1
            });
        }
        for (var i = 0; i < 20; i++)
        {
            tasks.Add(new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = $"Done archived {i}",
                AssigneeId = LocalOwner.OwnerId,
                PlannedStartDate = windowFrom.AddDays(-60),
                DueDate = windowFrom.AddDays(-55),
                Status = "done",
                StatusCategory = "done",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = now,
                UpdatedAt = now.AddDays(-40),
                Version = 1
            });
        }
        db.ProjectTasks.AddRange(tasks);
        await db.SaveChangesAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("ANALYZE project_tasks;", Ct);

        var access = new ProjectAccessService(db);
        var refs = new TaskReferenceResolver(db, access);
        var clock = new ShanghaiBusinessClock(TimeProvider.System);
        var service = new TaskQueryService(db, access, CreateCursor(), refs, clock);

        var jsonOpts = JsonSerializerOptions.Web;
        // 1. Default list query must NOT emit per-row correlated NeedsReassignment subquery (no NOT EXISTS against projects).
        recorder.Clear();
        var listJson = JsonSerializer.SerializeToElement(
            await service.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new TaskListOptions(Page: 1, PageSize: 20), Ct), jsonOpts);
        Assert.Equal(420, listJson.GetProperty("totalCount").GetInt32());
        Assert.Equal(20, listJson.GetProperty("items").GetArrayLength());
        Assert.All(listJson.GetProperty("items").EnumerateArray(),
            item => Assert.False(item.GetProperty("needsReassignment").GetBoolean()));
        var listMainSql = recorder.Commands.First(sql => sql.Contains("FROM project_tasks", StringComparison.Ordinal)
            && sql.Contains("\"NeedsReassignment\"", StringComparison.Ordinal));
        var selectClause = listMainSql[..listMainSql.IndexOf("FROM project_tasks", StringComparison.Ordinal)];
        Assert.DoesNotContain("NOT EXISTS", selectClause, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FALSE AS \"NeedsReassignment\"", selectClause, StringComparison.OrdinalIgnoreCase);

        // Explicit NeedsReassignment filter still works cleanly.
        var reassignedJson = JsonSerializer.SerializeToElement(
            await service.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new TaskListOptions(NeedsReassignment: true, Limit: 20), Ct), jsonOpts);
        Assert.Equal(0, reassignedJson.GetProperty("items").GetArrayLength());

        // Cursor pagination contract preserved.
        var cursorPage = JsonSerializer.SerializeToElement(
            await service.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new TaskListOptions(Limit: 10), Ct), jsonOpts);
        Assert.Equal(10, cursorPage.GetProperty("items").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(cursorPage.GetProperty("nextCursor").GetString()));

        // 2. Gantt by assignee with >200 tasks for 2 groups must NOT issue N+1 per truncated assignee and uses ScheduleStart/ScheduleEnd.
        recorder.Clear();
        var ganttObj = await service.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
            new TaskListOptions(
                Presentation: "gantt",
                GroupBy: "assignee",
                From: windowFrom.ToString("yyyy-MM-dd"),
                To: windowTo.ToString("yyyy-MM-dd"),
                Limit: 20), Ct);
        var ganttJson = JsonSerializer.SerializeToElement(ganttObj, jsonOpts);
        Assert.Equal(420, ganttJson.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, ganttJson.GetProperty("assigneeCount").GetInt32());
        var groups = ganttJson.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(2, groups.Length);
        foreach (var g in groups)
        {
            Assert.Equal(210, g.GetProperty("taskCount").GetInt32());
            Assert.True(g.GetProperty("itemsTruncated").GetBoolean());
            Assert.Equal(200, g.GetProperty("items").GetArrayLength());
            Assert.Equal(13, g.GetProperty("overlapDays").GetInt32()); // windowFrom..windowFrom+12 inclusive
            Assert.Equal(0, g.GetProperty("needsReassignmentCount").GetInt32());
        }
        Assert.Contains(recorder.Commands, sql => sql.Contains("\"ScheduleEnd\"", StringComparison.Ordinal)
            && sql.Contains("\"ScheduleStart\"", StringComparison.Ordinal));
        // Only ONE item-fetch query across both truncated assignees (no per-assignee Take(200) loop).
        var itemFetchQueries = recorder.Commands.Count(sql => sql.Contains("project_tasks", StringComparison.Ordinal)
            && sql.Contains("\"NeedsReassignment\"", StringComparison.Ordinal));
        Assert.Equal(1, itemFetchQueries);
        Assert.True(recorder.Commands.Count <= 14, $"Expected bounded Gantt query count, got {recorder.Commands.Count}");

        // 3. Seed 2 open tasks in a selective future window and EXPLAIN the ACTUAL captured Gantt SQL with enable_seqscan = on.
        var selectiveFrom = windowFrom.AddMonths(3);
        var selectiveTo = selectiveFrom.AddDays(6);
        db.ProjectTasks.AddRange(
            new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = "Selective future 1",
                AssigneeId = LocalOwner.OwnerId,
                PlannedStartDate = selectiveFrom,
                DueDate = selectiveFrom.AddDays(2),
                Status = "todo",
                StatusCategory = "todo",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1
            },
            new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = "Selective future 2",
                AssigneeId = LocalOwner.OwnerId,
                PlannedStartDate = selectiveFrom.AddDays(1),
                DueDate = selectiveFrom.AddDays(3),
                Status = "in_progress",
                StatusCategory = "in_progress",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1
            });
        await db.SaveChangesAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("ANALYZE project_tasks;", Ct);

        recorder.Clear();
        var selectiveGantt = JsonSerializer.SerializeToElement(await service.ListAsync(
            projectId.ToString("D"), LocalOwner.OwnerId,
            new TaskListOptions(
                Presentation: "gantt",
                GroupBy: "task",
                From: selectiveFrom.ToString("yyyy-MM-dd"),
                To: selectiveTo.ToString("yyyy-MM-dd"),
                Limit: 20), Ct), jsonOpts);
        Assert.Equal(2, selectiveGantt.GetProperty("totalCount").GetInt32());

        var ganttCountQuery = recorder.Captured.First(c =>
            c.Sql.Contains("count(*)", StringComparison.OrdinalIgnoreCase)
            && c.Sql.Contains("\"ScheduleEnd\"", StringComparison.Ordinal)
            && c.Sql.Contains("\"ScheduleStart\"", StringComparison.Ordinal));

        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync(Ct);
        await using (var showCmd = new NpgsqlCommand("SHOW enable_seqscan;", conn))
        {
            var seqScan = (string)(await showCmd.ExecuteScalarAsync(Ct))!;
            Assert.Equal("on", seqScan);
        }
        await using var explainCmd = new NpgsqlCommand("EXPLAIN (FORMAT JSON)\n" + ganttCountQuery.Sql, conn);
        foreach (var (name, value, dbType) in ganttCountQuery.Parameters)
            explainCmd.Parameters.Add(new NpgsqlParameter(name, dbType) { Value = value ?? DBNull.Value });
        var planJson = (string)(await explainCmd.ExecuteScalarAsync(Ct))!;
        Assert.Contains("ix_tasks_schedule_span", planJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequirementCursorPaginationAndSingleTransactionDetailWork()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var txCounter = new TransactionCounter();
        await using var db = CreateDb(database.ConnectionString, txCounter);
        await db.Database.MigrateAsync(Ct);

        var projectId = await SeedOwnerAndProjectAsync(db, "Req Project");
        var baseTime = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        var reqs = new List<ProjectRequirement>();
        for (var i = 0; i < 5; i++)
        {
            // Tie three timestamps at the top so Limit=2 splits the tie RIGHT ACROSS the page 1 -> page 2 boundary.
            var updatedAt = i < 3 ? baseTime.AddHours(10) : baseTime.AddHours(10 - i);
            var req = new ProjectRequirement
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Title = $"Requirement {i}",
                Status = "active",
                Priority = "medium",
                TagsJson = "[]",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = baseTime,
                UpdatedAt = updatedAt,
                Version = 1
            };
            reqs.Add(req);
            db.ProjectRequirements.Add(req);
        }
        var targetReq = reqs[0];
        db.ProjectTasks.AddRange(
            new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                RequirementId = targetReq.Id,
                Title = "Child Task A",
                AssigneeId = LocalOwner.OwnerId,
                Status = "todo",
                StatusCategory = "todo",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = baseTime,
                UpdatedAt = baseTime,
                Version = 1
            },
            new ProjectTask
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                RequirementId = targetReq.Id,
                Title = "Child Task B",
                AssigneeId = LocalOwner.OwnerId,
                Status = "done",
                StatusCategory = "done",
                CreatedBy = LocalOwner.OwnerId,
                CreatedAt = baseTime,
                UpdatedAt = baseTime,
                Version = 1
            });
        await db.SaveChangesAsync(Ct);

        var access = new ProjectAccessService(db);
        var cursor = CreateCursor();
        var refs = new TaskReferenceResolver(db, access);
        var clock = new ShanghaiBusinessClock(TimeProvider.System);
        var taskQueries = new TaskQueryService(db, access, cursor, refs, clock);
        var config = new ConfigurationBuilder().Build();
        var attachments = new TaskAttachmentService(db, access, new FakeBlobStore(),
            new UploadStagingBudget(config), TimeProvider.System, config);
        var reqQueries = new RequirementQueryService(db, access, taskQueries, cursor, clock, refs, attachments);

        var jsonOpts = JsonSerializerOptions.Web;
        // Cursor pagination traverses all 5 rows without duplicates or gaps.
        var collected = new List<Guid>();
        string? next = null;
        var pages = 0;
        do
        {
            var resp = JsonSerializer.SerializeToElement(await reqQueries.ListAsync(
                projectId.ToString("D"), LocalOwner.OwnerId,
                new RequirementListOptions(Cursor: next, Limit: 2), Ct), jsonOpts);
            pages++;
            foreach (var item in resp.GetProperty("items").EnumerateArray())
                collected.Add(item.GetProperty("requirementId").GetGuid());
            next = resp.GetProperty("nextCursor").GetString();
            var hasMore = resp.GetProperty("hasMore").GetBoolean();
            Assert.Equal(next is not null, hasMore);
            Assert.Equal(2, resp.GetProperty("limit").GetInt32());
        } while (next is not null);
        Assert.Equal(3, pages);
        Assert.Equal(5, collected.Count);
        Assert.Equal(5, collected.Distinct().Count());
        var expectedOrder = reqs.OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.Id).Select(r => r.Id).ToArray();
        Assert.Equal(expectedOrder, collected);

        // Offset pagination contract remains backward compatible.
        var offsetResp = JsonSerializer.SerializeToElement(await reqQueries.ListAsync(
            projectId.ToString("D"), LocalOwner.OwnerId,
            new RequirementListOptions(Page: 1, PageSize: 2), Ct), jsonOpts);
        Assert.Equal(5, offsetResp.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, offsetResp.GetProperty("page").GetInt32());
        Assert.Equal(2, offsetResp.GetProperty("pageSize").GetInt32());
        Assert.Equal(2, offsetResp.GetProperty("items").GetArrayLength());

        // Mixing cursor and page throws 400 invalid_layout.
        var ex = await Assert.ThrowsAsync<TrackingException>(() =>
            reqQueries.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new RequirementListOptions(Page: 1, Limit: 2), Ct));
        Assert.Equal(400, ex.StatusCode);

        // Malformed cursor and mismatched-filter cursor are rejected with 400 invalid_cursor.
        var malformedEx = await Assert.ThrowsAsync<TrackingException>(() =>
            reqQueries.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new RequirementListOptions(Cursor: "not-a-valid-cursor", Limit: 2), Ct));
        Assert.Equal(400, malformedEx.StatusCode);
        Assert.Equal("invalid_cursor", malformedEx.Error);

        var firstCursorResp = JsonSerializer.SerializeToElement(await reqQueries.ListAsync(
            projectId.ToString("D"), LocalOwner.OwnerId,
            new RequirementListOptions(Limit: 2), Ct), jsonOpts);
        var page1Cursor = firstCursorResp.GetProperty("nextCursor").GetString();
        Assert.NotNull(page1Cursor);
        var mismatchedEx = await Assert.ThrowsAsync<TrackingException>(() =>
            reqQueries.ListAsync(projectId.ToString("D"), LocalOwner.OwnerId,
                new RequirementListOptions(Priority: "high", Cursor: page1Cursor, Limit: 2), Ct));
        Assert.Equal(400, mismatchedEx.StatusCode);
        Assert.Equal("invalid_cursor", mismatchedEx.Error);

        // DetailAsync reads rollup and child tasks in ONE RepeatableRead transaction.
        txCounter.Reset();
        var detail = JsonSerializer.SerializeToElement(
            await reqQueries.DetailAsync(projectId, targetReq.Id, LocalOwner.OwnerId, Ct), jsonOpts);
        Assert.Equal(1, Volatile.Read(ref txCounter.StartedCount));
        Assert.Equal(2, detail.GetProperty("taskCount").GetInt32());
        Assert.Equal(1, detail.GetProperty("doneTaskCount").GetInt32());
        Assert.Equal(2, detail.GetProperty("tasks").GetArrayLength());
    }

    [Fact]
    public async Task ProjectTreeSkipsOpenTaskGroupByOn304AndInvalidatesOnChange()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var recorder = new SqlRecorder();
        await using var db = CreateDb(database.ConnectionString, recorder);
        await db.Database.MigrateAsync(Ct);

        var projectId = await SeedOwnerAndProjectAsync(db, "Tree Project");
        var baseTime = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var olderTask = new ProjectTask
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Title = "Older open task A",
            AssigneeId = LocalOwner.OwnerId,
            Status = "todo",
            StatusCategory = "todo",
            CreatedBy = LocalOwner.OwnerId,
            CreatedAt = baseTime,
            UpdatedAt = baseTime,
            Version = 1
        };
        var newerTask = new ProjectTask
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Title = "Newer open task B",
            AssigneeId = LocalOwner.OwnerId,
            Status = "todo",
            StatusCategory = "todo",
            CreatedBy = LocalOwner.OwnerId,
            CreatedAt = baseTime.AddMinutes(10),
            UpdatedAt = baseTime.AddMinutes(10),
            Version = 1
        };
        db.ProjectTasks.AddRange(olderTask, newerTask);
        await db.SaveChangesAsync(Ct);

        var access = new ProjectAccessService(db);
        var siteAccess = new SiteAccessService(db, new SiteWriteCheckpoint());
        var config = new ConfigurationBuilder().Build();
        var urls = new CanonicalUrlBuilder(new CanonicalOriginResolver(new HttpContextAccessor(), config));
        var instructions = new ResourceAgentInstructionService(db, new WorkspaceAccessService(db), access, siteAccess, TimeProvider.System);
        var service = new ProjectService(db, access, TimeProvider.System, urls, instructions);

        ProjectsController CreateController(ProjectService svc, string? ifNoneMatch = null)
        {
            var http = new DefaultHttpContext { User = OwnerPrincipal() };
            if (ifNoneMatch is not null)
                http.Request.Headers[HeaderNames.IfNoneMatch] = ifNoneMatch;
            return new ProjectsController(svc) { ControllerContext = new ControllerContext { HttpContext = http } };
        }

        // First request computes ETag with a SINGLE open-task GROUP BY and returns 200 with full tree.
        recorder.Clear();
        var firstCtrl = CreateController(service);
        var first = Assert.IsType<ContentResult>(await firstCtrl.Tree(Ct));
        var etag = firstCtrl.Response.Headers.ETag.ToString();
        Assert.StartsWith("W/\"pt-", etag, StringComparison.Ordinal);
        var firstGroupByCount = recorder.Commands.Count(sql => sql.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("project_tasks", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, firstGroupByCount);
        Assert.Contains("\"openTaskCount\":2", first.Content, StringComparison.Ordinal);
        Assert.Contains("\"totalOpenTaskCount\":2", first.Content, StringComparison.Ordinal);

        var firstClosuresRollupCount = recorder.Commands.Count(sql =>
            sql.Contains("SELECT p.\"AncestorId\", p.\"DescendantId\"", StringComparison.Ordinal)
            && sql.Contains("FROM project_closures", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, firstClosuresRollupCount);
        var firstCommandCount = recorder.Commands.Count;

        // Second request with matching If-None-Match returns 304 and skips FinalizeNodesAsync's ProjectClosures rollup.
        recorder.Clear();
        var secondCtrl = CreateController(service, etag);
        var second = Assert.IsType<StatusCodeResult>(await secondCtrl.Tree(Ct));
        Assert.Equal(StatusCodes.Status304NotModified, second.StatusCode);
        Assert.Equal(etag, secondCtrl.Response.Headers.ETag.ToString());
        Assert.DoesNotContain(recorder.Commands, sql =>
            sql.Contains("SELECT p.\"AncestorId\", p.\"DescendantId\"", StringComparison.Ordinal)
            && sql.Contains("FROM project_closures", StringComparison.OrdinalIgnoreCase));
        Assert.True(recorder.Commands.Count < firstCommandCount);

        // Out-of-order commit regression: close older task A while keeping A.UpdatedAt < B.UpdatedAt.
        olderTask.Status = "done";
        olderTask.StatusCategory = "done";
        olderTask.Version = 2;
        olderTask.UpdatedAt = baseTime.AddMinutes(5); // Still strictly earlier than newerTask.UpdatedAt (+10m).
        await db.SaveChangesAsync(Ct);

        var outOfOrderCtrl = CreateController(service, etag);
        var outOfOrder = Assert.IsType<ContentResult>(await outOfOrderCtrl.Tree(Ct));
        var afterCloseAEtag = outOfOrderCtrl.Response.Headers.ETag.ToString();
        Assert.NotEqual(etag, afterCloseAEtag);
        Assert.Contains("\"openTaskCount\":1", outOfOrder.Content, StringComparison.Ordinal);
        Assert.Contains("\"totalOpenTaskCount\":1", outOfOrder.Content, StringComparison.Ordinal);

        // Canonical URL origin change invalidates ETag (200 OK, not 304).
        var customOriginConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CAIRN_PUBLIC_BASE_URL"] = "https://cairn.example.test"
            })
            .Build();
        var customOriginUrls = new CanonicalUrlBuilder(new CanonicalOriginResolver(new HttpContextAccessor(), customOriginConfig));
        var customOriginService = new ProjectService(db, access, TimeProvider.System, customOriginUrls, instructions);
        var originChangedCtrl = CreateController(customOriginService, afterCloseAEtag);
        var originChanged = Assert.IsType<ContentResult>(await originChangedCtrl.Tree(Ct));
        var originEtag = originChangedCtrl.Response.Headers.ETag.ToString();
        Assert.NotEqual(afterCloseAEtag, originEtag);
        Assert.Contains("https://cairn.example.test/tasks/", originChanged.Content, StringComparison.Ordinal);

        // Project rename also invalidates ETag.
        var project = await db.Projects.SingleAsync(p => p.Id == projectId, Ct);
        project.Name = "Renamed Tree Project";
        project.MetadataVersion = 2;
        await db.SaveChangesAsync(Ct);

        var fourthCtrl = CreateController(customOriginService, originEtag);
        var fourth = Assert.IsType<ContentResult>(await fourthCtrl.Tree(Ct));
        Assert.NotEqual(originEtag, fourthCtrl.Response.Headers.ETag.ToString());
        Assert.Contains("Renamed Tree Project", fourth.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscussionsListReanchorsStaleThreadsInSingleBulkUpdateAndProtectsConcurrentVersions()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var recorder = new SqlRecorder();
        await using var db = CreateDb(database.ConnectionString, recorder);
        await db.Database.MigrateAsync(Ct);

        var now = DateTimeOffset.UtcNow;
        if (!await db.Owners.AnyAsync(x => x.Id == LocalOwner.OwnerId, Ct))
            db.Owners.Add(new LocalOwner { Id = LocalOwner.OwnerId });
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "C2 WS",
            OwnerUserId = LocalOwner.OwnerId,
            CreatedAt = now
        };
        var rootId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        var oldRevId = Guid.NewGuid();
        db.Workspaces.Add(workspace);
        db.FileNodes.AddRange(
            new FileNode
            {
                Id = rootId,
                WorkspaceId = workspace.Id,
                ParentId = null,
                Name = "/",
                Kind = FileNodeKind.Folder,
                CreatedAt = now
            },
            new FileNode
            {
                Id = nodeId,
                WorkspaceId = workspace.Id,
                ParentId = rootId,
                Name = "doc.md",
                Kind = FileNodeKind.Markdown,
                CurrentRevisionId = revId,
                CreatedAt = now
            });
        db.FileRevisions.AddRange(
            new FileRevision
            {
                Id = oldRevId,
                FileNodeId = nodeId,
                AuthorUserId = LocalOwner.OwnerId,
                RevisionNumber = 1,
                BlobKey = "blob-1",
                ContentType = "text/markdown",
                Length = 10,
                Sha256 = new string('a', 64),
                CreatedAt = now.AddMinutes(-5)
            },
            new FileRevision
            {
                Id = revId,
                FileNodeId = nodeId,
                AuthorUserId = LocalOwner.OwnerId,
                RevisionNumber = 2,
                BlobKey = "blob-2",
                ContentType = "text/markdown",
                Length = 20,
                Sha256 = new string('b', 64),
                CreatedAt = now
            });
        var normalizedDoc = NormalizedTextService.Normalize("<article class=\"knowledge-preview\"><p>Alpha beta gamma delta</p><p>Second paragraph marker</p></article>");
        db.DiscussionTextProjections.Add(new DiscussionTextProjection
        {
            RevisionId = revId,
            Profile = NormalizedTextService.Profile,
            NormalizedText = normalizedDoc.Text,
            BlocksJson = JsonSerializer.Serialize(normalizedDoc.Blocks, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Sha256 = normalizedDoc.Sha256,
            CreatedAt = now
        });

        // 4 stale threads: 1 anchored, 1 moved/orphaned, 1 to be concurrently reanchored, 1 unanchored.
        var anchoredThread = new DiscussionThread
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            FileNodeId = nodeId,
            SourceRevisionId = oldRevId,
            AnchorKind = DiscussionAnchorKind.TextQuote,
            AnchorExact = "Alpha beta",
            AnchorStart = 0,
            AnchorEnd = 10,
            BlockKey = "b0",
            AnchorState = DiscussionAnchorState.Anchored,
            AnchorCheckedRevisionId = oldRevId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = LocalOwner.OwnerId,
            Version = 1,
            CreatedAt = now.AddSeconds(-4),
            UpdatedAt = now,
            LastActivityAt = now.AddSeconds(-1)
        };
        var orphanThread = new DiscussionThread
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            FileNodeId = nodeId,
            SourceRevisionId = oldRevId,
            AnchorKind = DiscussionAnchorKind.TextQuote,
            AnchorExact = "Removed text nowhere in doc",
            AnchorStart = 0,
            AnchorEnd = 27,
            BlockKey = "b0",
            AnchorState = DiscussionAnchorState.Anchored,
            AnchorCheckedRevisionId = oldRevId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = LocalOwner.OwnerId,
            Version = 1,
            CreatedAt = now.AddSeconds(-3),
            UpdatedAt = now,
            LastActivityAt = now.AddSeconds(-2)
        };
        var concurrentThread = new DiscussionThread
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            FileNodeId = nodeId,
            SourceRevisionId = oldRevId,
            AnchorKind = DiscussionAnchorKind.TextQuote,
            AnchorExact = "Missing before manual reanchor",
            AnchorStart = 0,
            AnchorEnd = 30,
            BlockKey = "b0",
            AnchorState = DiscussionAnchorState.Orphaned,
            AnchorCheckedRevisionId = oldRevId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = LocalOwner.OwnerId,
            Version = 1,
            CreatedAt = now.AddSeconds(-2),
            UpdatedAt = now,
            LastActivityAt = now.AddSeconds(-3)
        };
        var unanchoredThread = new DiscussionThread
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspace.Id,
            FileNodeId = nodeId,
            SourceRevisionId = oldRevId,
            AnchorKind = DiscussionAnchorKind.None,
            AnchorState = DiscussionAnchorState.Unanchored,
            AnchorCheckedRevisionId = oldRevId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = LocalOwner.OwnerId,
            Version = 1,
            CreatedAt = now.AddSeconds(-1),
            UpdatedAt = now,
            LastActivityAt = now.AddSeconds(-4)
        };
        db.DiscussionThreads.AddRange(anchoredThread, orphanThread, concurrentThread, unanchoredThread);
        await db.SaveChangesAsync(Ct);

        // Simulate a concurrent manual reanchor right before the bulk UPDATE runs:
        // bump concurrentThread.Version to 2 and set sentinel AnchorState/Resolved* values
        // while keeping AnchorCheckedRevisionId = oldRevId (still stale!) so ONLY t."Version" = v.expected_version protects it.
        var simulated = false;
        recorder.BeforeExecuteAsync = async (cmd, token) =>
        {
            if (!simulated && cmd.CommandText.StartsWith("UPDATE discussion_threads", StringComparison.OrdinalIgnoreCase))
            {
                simulated = true;
                await using var conn = new NpgsqlConnection(database.ConnectionString);
                await conn.OpenAsync(token);
                await using var raceCmd = new NpgsqlCommand("""
                    UPDATE discussion_threads
                    SET "Version" = 2,
                        "AnchorState" = 1,
                        "ResolvedStart" = 777,
                        "ResolvedEnd" = 787,
                        "ResolvedBlockKey" = 'b1',
                        "AnchorCheckedRevisionId" = @oldRev,
                        "AnchorCheckedProfile" = @prof
                    WHERE "Id" = @id
                    """, conn);
                raceCmd.Parameters.AddWithValue("oldRev", oldRevId);
                raceCmd.Parameters.AddWithValue("prof", NormalizedTextService.Profile);
                raceCmd.Parameters.AddWithValue("id", concurrentThread.Id);
                await raceCmd.ExecuteNonQueryAsync(token);
            }
        };

        var wsAccess = new WorkspaceAccessService(db);
        var opts = Options.Create(new DiscussionOptions());
        var normalized = new NormalizedTextService(db, new FileTreeService(db, TimeProvider.System),
            new FakeBlobStore(), opts, TimeProvider.System);
        var controller = new DiscussionsController(db, wsAccess, normalized, opts, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = OwnerPrincipal() } }
        };

        recorder.Clear();
        var result = Assert.IsType<ContentResult>(await controller.List(
            workspace.Id, nodeId, revId, state: "all", cancellationToken: Ct));
        Assert.True(simulated);

        var updates = recorder.Commands
            .Where(sql => sql.StartsWith("UPDATE discussion_threads", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Single(updates);
        Assert.Contains("FROM (VALUES", updates[0], StringComparison.OrdinalIgnoreCase);

        await using var verifyDb = CreateDb(database.ConnectionString);
        var refreshedAnchored = await verifyDb.DiscussionThreads.SingleAsync(t => t.Id == anchoredThread.Id, Ct);
        var refreshedOrphan = await verifyDb.DiscussionThreads.SingleAsync(t => t.Id == orphanThread.Id, Ct);
        var refreshedConcurrent = await verifyDb.DiscussionThreads.SingleAsync(t => t.Id == concurrentThread.Id, Ct);
        var refreshedUnanchored = await verifyDb.DiscussionThreads.SingleAsync(t => t.Id == unanchoredThread.Id, Ct);

        Assert.Equal(revId, refreshedAnchored.AnchorCheckedRevisionId);
        Assert.Equal(DiscussionAnchorState.Anchored, refreshedAnchored.AnchorState);
        Assert.Equal(revId, refreshedOrphan.AnchorCheckedRevisionId);
        Assert.Equal(DiscussionAnchorState.Orphaned, refreshedOrphan.AnchorState);
        Assert.Equal(revId, refreshedUnanchored.AnchorCheckedRevisionId);
        // Concurrent higher-version thread must NOT be overwritten even though AnchorCheckedRevisionId stayed stale.
        Assert.Equal(2, refreshedConcurrent.Version);
        Assert.Equal(DiscussionAnchorState.Anchored, refreshedConcurrent.AnchorState);
        Assert.Equal(777, refreshedConcurrent.ResolvedStart);
        Assert.Equal(787, refreshedConcurrent.ResolvedEnd);
        Assert.Equal("b1", refreshedConcurrent.ResolvedBlockKey);
        Assert.Equal(oldRevId, refreshedConcurrent.AnchorCheckedRevisionId);

        using var doc = JsonDocument.Parse(result.Content!);
        Assert.False(doc.RootElement.GetProperty("partial").GetBoolean());
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(4, items.Length);
        var concurrentDto = items.Single(x => x.GetProperty("id").GetGuid() == concurrentThread.Id);
        Assert.Equal(2, concurrentDto.GetProperty("version").GetInt64());
        Assert.Equal((int)DiscussionAnchorState.Anchored, concurrentDto.GetProperty("anchorState").GetInt32());
        var anchoredDto = items.Single(x => x.GetProperty("id").GetGuid() == anchoredThread.Id);
        Assert.Equal((int)DiscussionAnchorState.Anchored, anchoredDto.GetProperty("anchorState").GetInt32());
        var orphanDto = items.Single(x => x.GetProperty("id").GetGuid() == orphanThread.Id);
        Assert.Equal((int)DiscussionAnchorState.Orphaned, orphanDto.GetProperty("anchorState").GetInt32());
    }

    [Fact]
    public async Task WorkspaceManifestProjectsLightweightColumnsAndExcludesExtractedText()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var recorder = new SqlRecorder();
        await using var db = CreateDb(database.ConnectionString, recorder);
        await db.Database.MigrateAsync(Ct);

        var now = DateTimeOffset.UtcNow;
        if (!await db.Owners.AnyAsync(x => x.Id == LocalOwner.OwnerId, Ct))
            db.Owners.Add(new LocalOwner { Id = LocalOwner.OwnerId });
        var workspace = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "Manifest WS",
            OwnerUserId = LocalOwner.OwnerId,
            MetadataVersion = 1,
            CreatedAt = now
        };
        var rootId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        db.Workspaces.Add(workspace);
        db.FileNodes.AddRange(
            new FileNode
            {
                Id = rootId,
                WorkspaceId = workspace.Id,
                ParentId = null,
                Name = "/",
                Kind = FileNodeKind.Folder,
                CreatedAt = now
            },
            new FileNode
            {
                Id = nodeId,
                WorkspaceId = workspace.Id,
                ParentId = rootId,
                Name = "guide.md",
                Kind = FileNodeKind.Markdown,
                CurrentRevisionId = revId,
                CreatedAt = now
            });
        db.FileRevisions.Add(new FileRevision
        {
            Id = revId,
            FileNodeId = nodeId,
            AuthorUserId = LocalOwner.OwnerId,
            RevisionNumber = 1,
            BlobKey = "heavy-blob-key",
            Note = "heavy-note-sentinel",
            ContentType = "text/markdown",
            Length = 123,
            Sha256 = new string('c', 64),
            SecurityFindingsJson = "{\"sentinel\":true}",
            CreatedAt = now
        });
        db.FileSearchProjections.Add(new FileSearchProjection
        {
            FileNodeId = nodeId,
            TargetRevisionId = revId,
            IndexedRevisionId = revId,
            GeneratedRevisionId = revId,
            ExtractedText = "HEAVY_EXTRACTED_TEXT_SENTINEL_" + new string('X', 5000),
            Summary = "Safe summary",
            Tags = ["guide", "c2"],
            PolicyVersion = DeepSeekSummaryClient.PolicyVersion,
            State = FileIndexState.Complete,
            SecurityRiskLevel = ContentSecurityScanner.RiskNone,
            SecurityFindingsJson = "{\"proj\":true}",
            SecurityScannedAt = now,
            NextAttemptAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync(Ct);

        var controller = new WorkspaceManifestController(db, new WorkspaceAccessService(db), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = OwnerPrincipal() } }
        };

        recorder.Clear();
        var result = Assert.IsType<ContentResult>(await controller.Manifest(workspace.Id, Ct));
        var etag = controller.Response.Headers.ETag.ToString();
        Assert.False(string.IsNullOrEmpty(etag));

        var projSql = recorder.Commands.Single(sql => sql.Contains("FROM file_search_projections", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("ExtractedText", projSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecurityFindingsJson", projSql, StringComparison.OrdinalIgnoreCase);

        var revSql = recorder.Commands.Single(sql => sql.Contains("FROM file_revisions", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("BlobKey", revSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecurityFindingsJson", revSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"Note\"", revSql, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(result.Content!);
        var node = doc.RootElement.GetProperty("nodes")[0];
        Assert.Equal("guide.md", node.GetProperty("name").GetString());
        Assert.Equal(123, node.GetProperty("revision").GetProperty("length").GetInt64());
        Assert.Equal("Safe summary", node.GetProperty("generated").GetProperty("summary").GetString());
        Assert.Equal(2, node.GetProperty("generated").GetProperty("tags").GetArrayLength());

        // Matching ETag returns 304.
        var notModCtrl = new WorkspaceManifestController(db, new WorkspaceAccessService(db), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = OwnerPrincipal() }
            }
        };
        notModCtrl.HttpContext.Request.Headers[HeaderNames.IfNoneMatch] = etag;
        var notMod = Assert.IsType<StatusCodeResult>(await notModCtrl.Manifest(workspace.Id, Ct));
        Assert.Equal(StatusCodes.Status304NotModified, notMod.StatusCode);
    }
}
