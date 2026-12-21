using System.Security.Claims;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Sync;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Cairn.Server.Discussions;

/// <summary>
/// 评论 / 批注主链路。ADR-0003 A15：评论写与文件写解耦，但状态 / 锚点 / 治理动作分层判定。
/// 匿名不可读讨论（D2）；所有写操作由 AuditMiddleware 自动记录路径级审计。
/// </summary>
[ApiController]

[EnableRateLimiting("discussion-read")]
[Route("v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}/discussions")]

public sealed class DiscussionsController(
    CairnDbContext db,
    WorkspaceAccessService access,
    NormalizedTextService normalized,
    IOptions<DiscussionOptions> options,
    TimeProvider clock) : ControllerBase
{
    private DiscussionOptions Limits => options.Value;

    private sealed record Context(FileNode Node, WorkspaceRole Role, Guid? UserId, string? DisplayName);

    [HttpGet, Cairn.Server.Hosting.RequiresWriteLease]
    public async Task<IActionResult> List(Guid workspaceId, Guid nodeId,
        [FromQuery] Guid revision, [FromQuery] string state = "open",
        [FromQuery] string? anchor = null, [FromQuery] Guid? cursor = null,
        [FromQuery] int limit = 0, [FromQuery] bool include = false,
        [FromQuery] Guid? sourceRevisionId = null,
        CancellationToken cancellationToken = default)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if (ctx.Role < WorkspaceRole.ReadOnly || ctx.UserId is null) return NotFound();
        if (revision != ctx.Node.CurrentRevisionId)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = ctx.Node.CurrentRevisionId });
        if (state is not ("open" or "resolved" or "all")) return BadRequest();
        var pageSize = limit <= 0 ? Limits.ListPageSize : Math.Min(limit, Limits.ListPageSizeMax);

        var currentRevId = ctx.Node.CurrentRevisionId!.Value;
        var projection = await normalized.GetProjectionAsync(workspaceId, ctx.Node,
            currentRevId, cancellationToken);
        var stale = await db.DiscussionThreads.AsNoTracking()
            .Where(item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                && item.DeletedAt == null
                && (item.AnchorCheckedRevisionId == null
                    || item.AnchorCheckedRevisionId != currentRevId
                    || item.AnchorCheckedProfile == null
                    || item.AnchorCheckedProfile != NormalizedTextService.Profile))
            .OrderBy(item => item.CreatedAt)
            .Take(Limits.AnchorBatch + 1)
            .ToListAsync(cancellationToken);
        var partial = stale.Count > Limits.AnchorBatch;
        var reanchorBatch = stale.Take(Limits.AnchorBatch).ToList();
        if (reanchorBatch.Count > 0)
        {
            // A9 + S5b：只持久化当前修订下的派生状态与坐标，绝不改写原锚点，且不覆盖并发更高版本的人工重锚结果。
            await BulkReanchorAsync(workspaceId, nodeId, currentRevId, projection, reanchorBatch, cancellationToken);
        }

        var query = db.DiscussionThreads.AsNoTracking()
            .Where(item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                && item.DeletedAt == null);
        if (state != "all")
            query = query.Where(item => item.State == (state == "open"
                ? DiscussionThreadState.Open : DiscussionThreadState.Resolved));
        if (anchor is "orphaned" or "moved" or "anchored")
            query = query.Where(item => item.AnchorState == Enum.Parse<DiscussionAnchorState>(anchor, true));
        if (sourceRevisionId is { } sourceRev)
            query = query.Where(item => item.SourceRevisionId == sourceRev);
        if (cursor is { } after)
        {
            var cursorAnchor = await db.DiscussionThreads.AsNoTracking()
                .Where(item => item.Id == after && item.FileNodeId == nodeId
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                .Select(item => new { item.LastActivityAt, item.Id })
                .SingleOrDefaultAsync(cancellationToken);
            if (cursorAnchor is not null)
            {
                var at = cursorAnchor.LastActivityAt;
                var afterId = cursorAnchor.Id;
                query = query.Where(item => item.LastActivityAt < at
                    || (item.LastActivityAt == at && item.Id.CompareTo(afterId) < 0));
            }
        }
        var totalUnresolved = await db.DiscussionThreads.AsNoTracking().CountAsync(
            item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                && item.DeletedAt == null && item.State == DiscussionThreadState.Open, cancellationToken);
        var totalOrphaned = await db.DiscussionThreads.AsNoTracking().CountAsync(
            item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                && item.DeletedAt == null && item.AnchorState == DiscussionAnchorState.Orphaned,
            cancellationToken);
        var rows = await query
            .OrderByDescending(item => item.LastActivityAt)
            .ThenByDescending(item => item.Id)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > pageSize;
        var page = rows.Take(pageSize).ToList();
        var commentCounts = await db.DiscussionComments.AsNoTracking()
            .Where(item => page.Select(thread => thread.Id).Contains(item.ThreadId))
            .GroupBy(item => item.ThreadId)
            .Select(group => new { ThreadId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.ThreadId, item => item.Count, cancellationToken);
        var included = new Dictionary<Guid, List<object>>();
        if (include && page.Count > 0)
        {
            var ids = page.Select(item => item.Id).ToList();
            var all = await db.DiscussionComments.AsNoTracking()
                .Where(item => ids.Contains(item.ThreadId))
                .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
                .ToListAsync(cancellationToken);
            foreach (var group in all.GroupBy(item => item.ThreadId))
                included[group.Key] = group.Select(item => ViewComment(item, false, ctx.UserId)).ToList();
        }
        var items = page.Select(thread => ViewThread(thread,
            currentRevId, commentCounts.GetValueOrDefault(thread.Id, 0),
            included.GetValueOrDefault(thread.Id), projection)).ToList();
        var payload = new
        {
            revisionId = ctx.Node.CurrentRevisionId,
            items,
            nextCursor = hasMore ? page[^1].Id : (Guid?)null,
            unresolvedCount = totalUnresolved,
            orphanedCount = totalOrphaned,
            partial
        };
        var (json, etag) = SyncPayload.Serialize(payload);
        ApplyHeaders(etag);
        if (SyncPayload.NotModified(Request, etag)) return StatusCode(StatusCodes.Status304NotModified);
        return Content(json, "application/json; charset=utf-8");
    }

    [HttpPost]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Create(Guid workspaceId, Guid nodeId,
        [FromBody] CreateRequest request, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Comment)) is not null) return error;
        if (request.RevisionId != ctx.Node.CurrentRevisionId)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = ctx.Node.CurrentRevisionId });
        if (ValidateBody(request.Body) is { } bodyError)
            return BodyError(bodyError);
        var clientId = ClientCommentId(request.ClientCommentId);
        if (clientId is { } existingKey)
        {
            var existing = await db.DiscussionThreads.AsNoTracking().SingleOrDefaultAsync(
                item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                    && item.ClientThreadId == existingKey && item.DeletedAt == null, cancellationToken);
            if (existing is not null)
            {
                ApplyHeaders($"\"t{existing.Version}\"");
                return Ok(await DetailPayload(existing, ctx.UserId, cancellationToken));
            }
        }
        var threadCount = await db.DiscussionThreads.CountAsync(
            item => item.FileNodeId == nodeId && item.DeletedAt == null, cancellationToken);
        if (threadCount >= Limits.ThreadsPerDocument)
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "discussion_rate_limited" });
        var projection = await normalized.GetProjectionAsync(workspaceId, ctx.Node,
            ctx.Node.CurrentRevisionId!.Value, cancellationToken);
        var validation = normalized.ValidateAnchor(request.Anchor, projection);
        if (!validation.IsValid) return UnprocessableEntity(new { error = validation.Error });

        var now = clock.GetUtcNow();
        var thread = new DiscussionThread
        {
            WorkspaceId = workspaceId,
            FileNodeId = nodeId,
            ClientThreadId = clientId ?? Guid.NewGuid(),
            SourceRevisionId = ctx.Node.CurrentRevisionId.Value,
            AnchorKind = request.Anchor is null || request.Anchor.Kind == "none"
                ? DiscussionAnchorKind.None : DiscussionAnchorKind.TextQuote,
            AnchorExact = ValueOrEmpty(request.Anchor?.Exact),
            AnchorPrefix = ValueOrEmpty(request.Anchor?.Prefix),
            AnchorSuffix = ValueOrEmpty(request.Anchor?.Suffix),
            AnchorStart = validation.Start,
            AnchorEnd = validation.End,
            BlockKey = validation.BlockKey,
            BlockTextSha256 = validation.BlockTextSha256,
            NormalizationProfile = NormalizedTextService.Profile,
            NormalizedTextSha256 = validation.Start is null ? null : projection.Sha256,
            AnchorState = validation.Start is null
                ? DiscussionAnchorState.Unanchored : DiscussionAnchorState.Anchored,
            ResolvedStart = validation.Start,
            ResolvedEnd = validation.End,
            ResolvedBlockKey = validation.BlockKey,
            AnchorCheckedRevisionId = ctx.Node.CurrentRevisionId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = ctx.UserId!.Value,
            CreatedAt = now, UpdatedAt = now, LastActivityAt = now
        };
        var comment = new DiscussionComment
        {
            ThreadId = thread.Id,
            ClientCommentId = clientId,
            AuthorUserId = ctx.UserId.Value,
            AuthorDisplayName = ctx.DisplayName ?? string.Empty,
            BodyText = request.Body!.Trim(),
            CreatedAt = now, UpdatedAt = now
        };
        db.DiscussionThreads.Add(thread);
        db.DiscussionComments.Add(comment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (clientId is { } conflictKey && IsUniqueViolation(exception))
        {
            db.ChangeTracker.Clear();
            var existing = await db.DiscussionThreads.AsNoTracking().SingleOrDefaultAsync(
                item => item.FileNodeId == nodeId && item.WorkspaceId == workspaceId
                    && item.ClientThreadId == conflictKey && item.DeletedAt == null, cancellationToken);
            if (existing is null) throw;
            ApplyHeaders($"\"t{existing.Version}\"");
            return Ok(await DetailPayload(existing, ctx.UserId, cancellationToken));
        }
        Response.Headers.Location = $"{Request.Path}/{thread.Id}";
        ApplyHeaders($"\"t{thread.Version}\"");
        return StatusCode(StatusCodes.Status201Created, new
        {
            thread.Id, thread.State, thread.AnchorState, thread.SourceRevisionId,
            thread.Version, comment = ViewComment(comment, false, ctx.UserId)
        });
    }

    [HttpGet("{threadId:guid}")]
    public async Task<IActionResult> Detail(Guid workspaceId, Guid nodeId, Guid threadId,
        CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if (ctx.Role < WorkspaceRole.ReadOnly || ctx.UserId is null) return NotFound();
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        var payload = await DetailPayload(thread, ctx.UserId, cancellationToken);
        var (json, etag) = SyncPayload.SerializePrefixed(payload, "d-");
        ApplyHeaders(etag);
        if (SyncPayload.NotModified(Request, etag))
            return StatusCode(StatusCodes.Status304NotModified);
        return Content(json, "application/json; charset=utf-8");
    }

    [HttpPost("{threadId:guid}/comments")]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Reply(Guid workspaceId, Guid nodeId, Guid threadId,
        [FromBody] CommentRequest request, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Comment)) is not null) return error;
        if (ValidateBody(request.Body) is { } bodyError) return BodyError(bodyError);
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        if (thread.State == DiscussionThreadState.Archived)
            return Conflict(new { error = "thread_archived" });
        var clientId = ClientCommentId(request.ClientCommentId);
        if (clientId is { } key)
        {
            var existing = await db.DiscussionComments.AsNoTracking().SingleOrDefaultAsync(
                item => item.ThreadId == threadId && item.ClientCommentId == key, cancellationToken);
            if (existing is not null) return Ok(ViewComment(existing, false, ctx.UserId));
        }
        var count = await db.DiscussionComments.CountAsync(
            item => item.ThreadId == threadId, cancellationToken);
        if (count >= Limits.CommentsPerThread)
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "discussion_rate_limited" });
        var now = clock.GetUtcNow();
        var comment = new DiscussionComment
        {
            ThreadId = threadId,
            ClientCommentId = clientId,
            AuthorUserId = ctx.UserId!.Value,
            AuthorDisplayName = ctx.DisplayName ?? string.Empty,
            BodyText = request.Body!.Trim(),
            CreatedAt = now, UpdatedAt = now
        };
        db.DiscussionComments.Add(comment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (clientId is { } conflictKey && IsUniqueViolation(exception))
        {
            db.ChangeTracker.Clear();
            var existing = await db.DiscussionComments.AsNoTracking().SingleOrDefaultAsync(
                item => item.ThreadId == threadId && item.ClientCommentId == conflictKey, cancellationToken);
            if (existing is null) throw;
            return Ok(ViewComment(existing, false, ctx.UserId));
        }
        await db.DiscussionThreads
            .Where(item => item.Id == threadId && item.FileNodeId == nodeId
                && item.WorkspaceId == workspaceId && item.DeletedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.LastActivityAt, now)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        return StatusCode(StatusCodes.Status201Created, ViewComment(comment, false, ctx.UserId));
    }

    [HttpPatch("{threadId:guid}/comments/{commentId:guid}")]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> EditComment(Guid workspaceId, Guid nodeId, Guid threadId,
        Guid commentId, [FromBody] CommentRequest request, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Comment)) is not null) return error;
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        var comment = await db.DiscussionComments.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == commentId && item.ThreadId == thread.Id && item.DeletedAt == null,
            cancellationToken);
        if (comment is null) return NotFound();
        if ((error = Require(ctx, DiscussionAction.EditOwn, comment.AuthorUserId == ctx.UserId)) is not null)
            return error;
        if (thread.State == DiscussionThreadState.Archived)
            return Conflict(new { error = "thread_archived" });
        if ((error = Precondition($"\"c{comment.Version}\"")) is not null) return error;
        if (ValidateBody(request.Body) is { } bodyError) return BodyError(bodyError);
        var expectedVersion = comment.Version;
        var nextVersion = expectedVersion + 1;
        var now = clock.GetUtcNow();
        var trimmedBody = request.Body!.Trim();
        var affected = await db.DiscussionComments
            .Where(item => item.Id == commentId && item.ThreadId == thread.Id
                && item.DeletedAt == null && item.Version == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.BodyText, trimmedBody)
                .SetProperty(item => item.Version, nextVersion)
                .SetProperty(item => item.EditedAt, now)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (affected == 0)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "comment_version_conflict" });
        comment.BodyText = trimmedBody;
        comment.Version = nextVersion;
        comment.EditedAt = now;
        comment.UpdatedAt = now;
        ApplyHeaders($"\"c{nextVersion}\"");
        return Ok(ViewComment(comment, false, ctx.UserId));
    }

    [HttpDelete("{threadId:guid}/comments/{commentId:guid}")]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> DeleteComment(Guid workspaceId, Guid nodeId, Guid threadId,
        Guid commentId, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Comment)) is not null) return error;
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        var comment = await db.DiscussionComments.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == commentId && item.ThreadId == thread.Id && item.DeletedAt == null,
            cancellationToken);
        if (comment is null) return NotFound();
        var isAuthor = comment.AuthorUserId == ctx.UserId;
        if ((error = Require(ctx, isAuthor
                ? DiscussionAction.DeleteOwn : DiscussionAction.ModerateDelete, isAuthor)) is not null)
            return error;
        if (thread.State == DiscussionThreadState.Archived)
            return Conflict(new { error = "thread_archived" });
        if (!isAuthor && !string.Equals(Request.Headers["X-Moderation-Confirmed"].ToString(), "true",
                StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status428PreconditionRequired,
                new { error = "moderation_confirmation_required" });
        if ((error = Precondition($"\"c{comment.Version}\"")) is not null) return error;
        var expectedVersion = comment.Version;
        var deletionKind = isAuthor
            ? DiscussionDeletionKind.Self : DiscussionDeletionKind.OwnerModeration;
        var now = clock.GetUtcNow();
        var affected = await db.DiscussionComments
            .Where(item => item.Id == commentId && item.ThreadId == thread.Id
                && item.DeletedAt == null && item.Version == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.DeletedAt, now)
                .SetProperty(item => item.DeletedByUserId, ctx.UserId)
                .SetProperty(item => item.DeletionKind, deletionKind)
                .SetProperty(item => item.Version, expectedVersion + 1)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (affected == 0)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "comment_version_conflict" });
        return NoContent();
    }

    [HttpPatch("{threadId:guid}/state")]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> SetState(Guid workspaceId, Guid nodeId, Guid threadId,
        [FromBody] StateRequest request, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Resolve)) is not null) return error;
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        if ((error = Precondition($"\"t{thread.Version}\"")) is not null) return error;
        if (request.Action is not ("resolve" or "reopen" or "archive")) return BadRequest();
        var target = DiscussionPolicy.Transition(thread.State, request.Action);
        if (target is null) return Conflict(new { error = "thread_state_conflict" });
        var expectedVersion = thread.Version;
        var nextVersion = expectedVersion + 1;
        var now = clock.GetUtcNow();
        var resolvedBy = target == DiscussionThreadState.Resolved ? ctx.UserId : thread.ResolvedByUserId;
        var resolvedAt = target == DiscussionThreadState.Resolved ? now : thread.ResolvedAt;
        var resolvedRev = target == DiscussionThreadState.Resolved ? ctx.Node.CurrentRevisionId : thread.ResolvedRevisionId;
        var affected = await db.DiscussionThreads
            .Where(item => item.Id == threadId && item.FileNodeId == nodeId
                && item.WorkspaceId == workspaceId && item.DeletedAt == null
                && item.Version == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, target.Value)
                .SetProperty(item => item.Version, nextVersion)
                .SetProperty(item => item.UpdatedAt, now)
                .SetProperty(item => item.LastActivityAt, now)
                .SetProperty(item => item.ResolvedByUserId, resolvedBy)
                .SetProperty(item => item.ResolvedAt, resolvedAt)
                .SetProperty(item => item.ResolvedRevisionId, resolvedRev), cancellationToken);
        if (affected == 0)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "comment_version_conflict" });
        ApplyHeaders($"\"t{nextVersion}\"");
        return Ok(new { thread.Id, State = target.Value, Version = nextVersion, ResolvedAt = resolvedAt });
    }

    [HttpPatch("{threadId:guid}/anchor")]
    [EnableRateLimiting("discussion-write")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Reanchor(Guid workspaceId, Guid nodeId, Guid threadId,
        [FromBody] AnchorPatchRequest request, CancellationToken cancellationToken)
    {
        var (context, error) = await ResolveAsync(workspaceId, nodeId, cancellationToken);
        if (error is not null) return error;
        var ctx = context!;
        if ((error = Require(ctx, DiscussionAction.Resolve)) is not null) return error;
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken, tracked: false);
        if (thread is null) return NotFound();
        if (thread.State == DiscussionThreadState.Archived)
            return Conflict(new { error = "thread_archived" });
        if (thread.AnchorKind == DiscussionAnchorKind.None
            || thread.AnchorState == DiscussionAnchorState.Anchored)
            return Conflict(new { error = "thread_state_conflict" });
        if ((error = Precondition($"\"t{thread.Version}\"")) is not null) return error;
        if (request.RevisionId != ctx.Node.CurrentRevisionId)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = ctx.Node.CurrentRevisionId });
        var projection = await normalized.GetProjectionAsync(workspaceId, ctx.Node,
            ctx.Node.CurrentRevisionId!.Value, cancellationToken);
        var validation = normalized.ValidateAnchor(request.Anchor, projection);
        if (!validation.IsValid) return UnprocessableEntity(new { error = validation.Error });
        if (validation.Start is null) return UnprocessableEntity(new { error = "anchor_not_found" });
        var expectedVersion = thread.Version;
        var nextVersion = expectedVersion + 1;
        var now = clock.GetUtcNow();
        var exact = ValueOrEmpty(request.Anchor!.Exact);
        var prefix = ValueOrEmpty(request.Anchor.Prefix);
        var suffix = ValueOrEmpty(request.Anchor.Suffix);
        var checkedRev = ctx.Node.CurrentRevisionId;
        var affected = await db.DiscussionThreads
            .Where(item => item.Id == threadId && item.FileNodeId == nodeId
                && item.WorkspaceId == workspaceId && item.DeletedAt == null
                && item.State != DiscussionThreadState.Archived
                && item.Version == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.AnchorExact, exact)
                .SetProperty(item => item.AnchorPrefix, prefix)
                .SetProperty(item => item.AnchorSuffix, suffix)
                .SetProperty(item => item.AnchorStart, validation.Start)
                .SetProperty(item => item.AnchorEnd, validation.End)
                .SetProperty(item => item.BlockKey, validation.BlockKey)
                .SetProperty(item => item.BlockTextSha256, validation.BlockTextSha256)
                .SetProperty(item => item.NormalizedTextSha256, projection.Sha256)
                .SetProperty(item => item.AnchorState, DiscussionAnchorState.Anchored)
                .SetProperty(item => item.ResolvedStart, validation.Start)
                .SetProperty(item => item.ResolvedEnd, validation.End)
                .SetProperty(item => item.ResolvedBlockKey, validation.BlockKey)
                .SetProperty(item => item.AnchorCheckedRevisionId, checkedRev)
                .SetProperty(item => item.AnchorCheckedProfile, NormalizedTextService.Profile)
                .SetProperty(item => item.ReanchoredRevisionId, checkedRev)
                .SetProperty(item => item.ReanchoredAt, now)
                .SetProperty(item => item.ReanchoredByUserId, ctx.UserId)
                .SetProperty(item => item.Version, nextVersion)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        if (affected == 0)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "comment_version_conflict" });
        ApplyHeaders($"\"t{nextVersion}\"");
        return Ok(new { thread.Id, AnchorState = DiscussionAnchorState.Anchored, Version = nextVersion, ReanchoredAt = now });
    }

    private async Task BulkReanchorAsync(
        Guid workspaceId, Guid nodeId, Guid currentRevId, Projection projection,
        List<DiscussionThread> threads, CancellationToken cancellationToken)
    {
        var sql = new StringBuilder(512 + threads.Count * 64);
        var parameters = new List<object>(4 + threads.Count * 6)
        {
            new NpgsqlParameter("nodeId", NpgsqlDbType.Uuid) { Value = nodeId },
            new NpgsqlParameter("workspaceId", NpgsqlDbType.Uuid) { Value = workspaceId },
            new NpgsqlParameter("currentRevId", NpgsqlDbType.Uuid) { Value = currentRevId },
            new NpgsqlParameter("profile", NpgsqlDbType.Varchar) { Value = NormalizedTextService.Profile }
        };

        sql.Append("""
            UPDATE discussion_threads AS t
            SET "AnchorState" = v.anchor_state,
                "ResolvedStart" = v.resolved_start,
                "ResolvedEnd" = v.resolved_end,
                "ResolvedBlockKey" = v.resolved_block_key,
                "AnchorCheckedRevisionId" = @currentRevId,
                "AnchorCheckedProfile" = @profile
            FROM (VALUES
            """);

        for (var i = 0; i < threads.Count; i++)
        {
            var thread = threads[i];
            var result = normalized.Reanchor(thread, projection);
            var hasResolved = result.State is DiscussionAnchorState.Anchored or DiscussionAnchorState.Moved;
            var resolvedStart = hasResolved ? result.Start : null;
            var resolvedEnd = hasResolved ? result.End : null;
            var resolvedBlockKey = hasResolved ? result.BlockKey : null;

            if (i > 0) sql.Append(',');
            var pId = $"id_{i}";
            var pVer = $"ver_{i}";
            var pState = $"st_{i}";
            var pStart = $"rs_{i}";
            var pEnd = $"re_{i}";
            var pBlock = $"bk_{i}";
            if (i == 0)
                sql.Append($"(@{pId}::uuid, @{pVer}::bigint, @{pState}::integer, @{pStart}::integer, @{pEnd}::integer, @{pBlock}::varchar(64))");
            else
                sql.Append($"(@{pId}, @{pVer}, @{pState}, @{pStart}, @{pEnd}, @{pBlock})");

            parameters.Add(new NpgsqlParameter(pId, NpgsqlDbType.Uuid) { Value = thread.Id });
            parameters.Add(new NpgsqlParameter(pVer, NpgsqlDbType.Bigint) { Value = thread.Version });
            parameters.Add(new NpgsqlParameter(pState, NpgsqlDbType.Integer) { Value = (int)result.State });
            parameters.Add(new NpgsqlParameter(pStart, NpgsqlDbType.Integer) { Value = (object?)resolvedStart ?? DBNull.Value });
            parameters.Add(new NpgsqlParameter(pEnd, NpgsqlDbType.Integer) { Value = (object?)resolvedEnd ?? DBNull.Value });
            parameters.Add(new NpgsqlParameter(pBlock, NpgsqlDbType.Varchar) { Value = (object?)resolvedBlockKey ?? DBNull.Value });
        }

        sql.Append("""
            ) AS v(id, expected_version, anchor_state, resolved_start, resolved_end, resolved_block_key)
            WHERE t."Id" = v.id
              AND t."FileNodeId" = @nodeId
              AND t."WorkspaceId" = @workspaceId
              AND t."DeletedAt" IS NULL
              AND t."Version" = v.expected_version
              AND (t."AnchorCheckedRevisionId" IS NULL
                   OR t."AnchorCheckedRevisionId" <> @currentRevId
                   OR t."AnchorCheckedProfile" IS NULL
                   OR t."AnchorCheckedProfile" <> @profile)
            """);

        await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, cancellationToken);
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private Task<DiscussionThread?> ResolveThreadAsync(Guid workspaceId, Guid nodeId, Guid threadId,
        CancellationToken cancellationToken, bool tracked = true)
    {
        var query = tracked ? db.DiscussionThreads : db.DiscussionThreads.AsNoTracking();
        return query.SingleOrDefaultAsync(item => item.Id == threadId && item.FileNodeId == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null, cancellationToken);
    }

    private async Task<(Context? Context, IActionResult? Error)> ResolveAsync(
        Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return (null, NotFound());
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == nodeId && item.WorkspaceId == workspaceId && item.DeletedAt == null
                && (item.Kind == FileNodeKind.Markdown || item.Kind == FileNodeKind.Html)
                && item.CurrentRevisionId != null, cancellationToken);
        if (node is null) return (null, NotFound());
        string? displayName = null;
        if (userId is { } uid)
            displayName = await db.Owners.AsNoTracking().Where(item => item.Id == uid)
                .Select(item => item.DisplayName).SingleOrDefaultAsync(cancellationToken);
        return (new Context(node, role, userId, displayName), null);
    }

    private static IActionResult? Require(Context ctx, DiscussionAction action,
        bool isAuthor = false) =>
        DiscussionPolicy.Allowed(ctx.UserId, ctx.Role, action, isAuthor)
            ? null
            : new ObjectResult(new { error = "comment_forbidden" }) { StatusCode = 403 };

    private IActionResult? Precondition(string expected)
    {
        var header = Request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(header))
            return StatusCode(StatusCodes.Status428PreconditionRequired,
                new { error = "invalid_expected_revision" });
        if (!string.Equals(header, expected, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "comment_version_conflict", current = expected });
        return null;
    }

    /// <summary>Web 用 X-Client-Comment-Id 头；CLI 的 request 通用入口无法设置自定义头，改用 JSON body 字段。</summary>
    private Guid? ClientCommentId(Guid? fromBody) =>
        Guid.TryParse(Request.Headers["X-Client-Comment-Id"].ToString(), out var id) ? id : fromBody;

    private string? ValidateBody(string? body) => DiscussionPolicy.ValidateBodyText(body, Limits);

    private static IActionResult BodyError(string code) => new ObjectResult(new { error = code })
    {
        StatusCode = code == "comment_body_too_large" ? 413 : 422
    };

    private void ApplyHeaders(string etag)
    {
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string ValueOrEmpty(string? value) => value ?? string.Empty;

    private async Task<object> DetailPayload(DiscussionThread thread, Guid? userId,
        CancellationToken cancellationToken)
    {
        var comments = await db.DiscussionComments.AsNoTracking()
            .Where(item => item.ThreadId == thread.Id)
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        return new
        {
            thread.Id, thread.State, thread.AnchorState, thread.AnchorKind,
            thread.SourceRevisionId, thread.Version, thread.CreatedAt, thread.LastActivityAt,
            thread.ResolvedAt, thread.ReanchoredAt,
            anchor = new
            {
                kind = thread.AnchorKind == DiscussionAnchorKind.None ? "none" : "text_quote",
                exact = thread.AnchorExact,
                start = thread.AnchorStart, end = thread.AnchorEnd,
                blockKey = thread.BlockKey
            },
            comments = comments.Select(item => ViewComment(item, true, userId)).ToList()
        };
    }

    private object ViewThread(DiscussionThread thread, Guid currentRevisionId, int commentCount,
        List<object>? comments, Projection projection)
    {
        var exact = thread.AnchorExact ?? string.Empty;
        var excerpt = exact.Length == 0 ? string.Empty
            : NormalizedTextService.Slice(exact, 0,
                Math.Min(NormalizedTextService.CodePointLength(exact), Limits.QuoteExcerptLength));
        var isCurrent = thread.AnchorCheckedRevisionId == currentRevisionId
            && string.Equals(thread.AnchorCheckedProfile, NormalizedTextService.Profile, StringComparison.Ordinal);
        var resolvedStart = isCurrent ? thread.ResolvedStart : null;
        var resolvedEnd = isCurrent ? thread.ResolvedEnd : null;
        var resolvedBlockKey = isCurrent ? thread.ResolvedBlockKey : null;
        var block = resolvedBlockKey is null
            ? null
            : projection.Blocks.FirstOrDefault(item => item.Key == resolvedBlockKey);
        return new
        {
            thread.Id, thread.State, thread.AnchorState, thread.AnchorKind,
            thread.SourceRevisionId, thread.Version, thread.CreatedAt, thread.LastActivityAt,
            thread.ResolvedAt,
            anchor = new
            {
                kind = thread.AnchorKind == DiscussionAnchorKind.None ? "none" : "text_quote",
                exact = thread.AnchorExact,
                start = thread.AnchorStart, end = thread.AnchorEnd,
                blockKey = thread.BlockKey
            },
            resolvedStart,
            resolvedEnd,
            resolvedBlockKey,
            resolvedBlockStart = block?.Start,
            quoteExcerpt = excerpt,
            commentCount,
            comments
        };
    }

    private static object ViewComment(DiscussionComment comment, bool includeThreadId, Guid? userId) => new
    {
        comment.Id,
        threadId = includeThreadId ? comment.ThreadId : (Guid?)null,
        authorDisplayName = comment.DeletedAt is null ? comment.AuthorDisplayName : string.Empty,
        // 只返回布尔归属，不向客户端暴露 user_id / 邮箱 / 成员名单（ADR-0003 A11）。
        isOwn = comment.DeletedAt is null && userId is not null && comment.AuthorUserId == userId,
        body = comment.DeletedAt is null ? comment.BodyText
            : comment.DeletionKind == DiscussionDeletionKind.OwnerModeration
                ? "该评论已由资源所有者移除" : "该评论已由作者删除",
        deleted = comment.DeletedAt is not null,
        deletionKind = comment.DeletionKind,
        comment.CreatedAt, comment.EditedAt, comment.Version
    };

    public sealed record CreateRequest(Guid RevisionId, string? Body, AnchorRequest? Anchor,
        Guid? ClientCommentId);
    public sealed record CommentRequest(string? Body, Guid? ClientCommentId);
    public sealed record StateRequest(string Action);
    public sealed record AnchorPatchRequest(Guid RevisionId, AnchorRequest? Anchor);
}
