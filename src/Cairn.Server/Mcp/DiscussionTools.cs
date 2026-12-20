using System.ComponentModel;
using Cairn.Server.Data;
using Cairn.Server.Discussions;
using Cairn.Server.Files;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Npgsql;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class DiscussionTools(
    CairnDbContext db,
    NormalizedTextService normalized,
    IOptions<DiscussionOptions> options,
    TimeProvider clock,
    McpRequestContext ctx)
{
    private DiscussionOptions Limits => options.Value;

    [McpServerTool(Name = "discussion_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List discussion threads and comments for a Markdown/HTML document, performing lazy anchor evaluation against the current revision.")]
    public async Task<DiscussionListDto> List(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Document node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative document path (alternative to 'nodeId').")] string? path = null,
        [Description("Optional revisionId consistency check against current revision.")] Guid? expectedRevisionId = null,
        [Description("Filter by thread state: 'open' | 'resolved' | 'archived' | 'all' (default 'open').")] string state = "open",
        [Description("Optional anchor state filter: 'anchored' | 'moved' | 'orphaned'.")] string? anchor = null,
        [Description("Pagination cursor (last threadId from previous page).")] Guid? cursor = null,
        [Description("Page size (1-200, default 50).")] int limit = 0,
        [Description("Include comments inside each thread item (default true).")] bool includeComments = true,
        CancellationToken cancellationToken = default)
    {
        var (_, _, node, resolvedPath) = await RequireDiscussionDocAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, cancellationToken);

        var currentRevId = node.CurrentRevisionId!.Value;
        if (expectedRevisionId is Guid expectedRev && expectedRev != currentRevId)
        {
            throw McpToolException.RevisionConflict("Document revision changed.", currentRevisionId: currentRevId);
        }

        var normalizedState = state.Trim().ToLowerInvariant();
        if (normalizedState is not ("open" or "resolved" or "archived" or "all"))
        {
            throw McpToolException.Validation("Invalid 'state'. Allowed values: 'open', 'resolved', 'archived', 'all'.");
        }

        DiscussionAnchorState? anchorFilter = null;
        if (!string.IsNullOrWhiteSpace(anchor))
        {
            var normalizedAnchor = anchor.Trim().ToLowerInvariant();
            anchorFilter = normalizedAnchor switch
            {
                "anchored" => DiscussionAnchorState.Anchored,
                "moved" => DiscussionAnchorState.Moved,
                "orphaned" => DiscussionAnchorState.Orphaned,
                _ => throw McpToolException.Validation("Invalid 'anchor' filter. Allowed values: 'anchored', 'moved', 'orphaned'.")
            };
        }

        var projection = await normalized.GetProjectionAsync(workspaceId, node, currentRevId, cancellationToken);
        var partial = await RunLazyReanchorBatchAsync(workspaceId, node.Id, currentRevId, projection, cancellationToken);

        var pageSize = limit <= 0 ? Limits.ListPageSize : Math.Clamp(limit, 1, Limits.ListPageSizeMax);
        var query = db.DiscussionThreads.AsNoTracking()
            .Where(item => item.FileNodeId == node.Id && item.WorkspaceId == workspaceId && item.DeletedAt == null);
        if (normalizedState != "all")
        {
            var targetState = normalizedState switch
            {
                "open" => DiscussionThreadState.Open,
                "resolved" => DiscussionThreadState.Resolved,
                _ => DiscussionThreadState.Archived
            };
            query = query.Where(item => item.State == targetState);
        }
        if (anchorFilter is { } af)
        {
            query = query.Where(item => item.AnchorState == af);
        }
        if (cursor is { } afterId)
        {
            var cursorAnchor = await db.DiscussionThreads.AsNoTracking()
                .Where(item => item.Id == afterId && item.FileNodeId == node.Id
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                .Select(item => new { item.LastActivityAt, item.Id })
                .SingleOrDefaultAsync(cancellationToken);
            if (cursorAnchor is not null)
            {
                query = query.Where(item => item.LastActivityAt < cursorAnchor.LastActivityAt
                    || (item.LastActivityAt == cursorAnchor.LastActivityAt && item.Id.CompareTo(cursorAnchor.Id) < 0));
            }
        }

        var unresolvedCount = await db.DiscussionThreads.AsNoTracking().CountAsync(
            item => item.FileNodeId == node.Id && item.WorkspaceId == workspaceId
                && item.DeletedAt == null && item.State == DiscussionThreadState.Open, cancellationToken);
        var orphanedCount = await db.DiscussionThreads.AsNoTracking().CountAsync(
            item => item.FileNodeId == node.Id && item.WorkspaceId == workspaceId
                && item.DeletedAt == null && item.AnchorState == DiscussionAnchorState.Orphaned, cancellationToken);

        var rows = await query
            .OrderByDescending(item => item.LastActivityAt)
            .ThenByDescending(item => item.Id)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > pageSize;
        var page = rows.Take(pageSize).ToList();
        var pageIds = page.Select(item => item.Id).ToList();

        var commentCounts = pageIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await db.DiscussionComments.AsNoTracking()
                .Where(item => pageIds.Contains(item.ThreadId))
                .GroupBy(item => item.ThreadId)
                .Select(group => new { ThreadId = group.Key, Count = group.Count() })
                .ToDictionaryAsync(item => item.ThreadId, item => item.Count, cancellationToken);

        var included = new Dictionary<Guid, IReadOnlyList<DiscussionCommentDto>>();
        if (includeComments && pageIds.Count > 0)
        {
            var allComments = await db.DiscussionComments.AsNoTracking()
                .Where(item => pageIds.Contains(item.ThreadId))
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.Id)
                .ToListAsync(cancellationToken);
            foreach (var group in allComments.GroupBy(item => item.ThreadId))
            {
                included[group.Key] = group.Select(item => ToCommentDto(item, ctx.RequireAuthorizationSubject())).ToList();
            }
        }

        var items = page
            .Select(thread => ToThreadSummaryDto(
                thread,
                currentRevId,
                commentCounts.GetValueOrDefault(thread.Id, 0),
                includeComments ? included.GetValueOrDefault(thread.Id, []) : null,
                projection))
            .ToList();

        return new DiscussionListDto(
            workspaceId,
            node.Id,
            resolvedPath,
            currentRevId,
            NormalizedTextService.Profile,
            NormalizedTextService.CodePointLength(projection.Text),
            projection.Sha256,
            unresolvedCount,
            orphanedCount,
            partial,
            hasMore,
            hasMore ? page[^1].Id : null,
            items);
    }

    [McpServerTool(Name = "discussion_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get a discussion thread and all its comments by 'threadId'.")]
    public async Task<DiscussionThreadDetailDto> Get(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Discussion thread GUID.")] Guid threadId,
        [Description("Optional document node GUID check.")] Guid? nodeId = null,
        CancellationToken cancellationToken = default)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, cancellationToken);
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken);

        var comments = await db.DiscussionComments.AsNoTracking()
            .Where(item => item.ThreadId == thread.Id)
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);

        return ToThreadDetailDto(thread, comments, ctx.RequireAuthorizationSubject());
    }

    [McpServerTool(Name = "discussion_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a document-level comment thread or a text-quote anchored annotation on a Markdown/HTML document.")]
    public async Task<DiscussionThreadDetailDto> Create(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Comment body (plain text, 1-2000 chars).")] string body,
        [Description("Document node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative document path (alternative to 'nodeId').")] string? path = null,
        [Description("Current document revisionId (required when creating an anchored annotation; defaults to current revision for unanchored comments).")] Guid? revisionId = null,
        [Description("Optional idempotency key GUID to safely retry creation.")] Guid? clientCommentId = null,
        [Description("Exact quote text for range annotations (omit for document-level comment).")] string? exact = null,
        [Description("Optional leading context before 'exact' (max 32 code points).")] string? prefix = null,
        [Description("Optional trailing context after 'exact' (max 32 code points).")] string? suffix = null,
        [Description("Zero-based Unicode code-point start offset in normalized document text.")] int? start = null,
        [Description("Exclusive Unicode code-point end offset in normalized document text.")] int? end = null,
        [Description("Optional block key identifier within normalized projection.")] string? blockKey = null,
        CancellationToken cancellationToken = default)
    {
        Task<DiscussionThreadDetailDto> CreateThread(CancellationToken token) => CreateCoreAsync(workspaceId, body, nodeId,
            path, revisionId, clientCommentId, exact, prefix, suffix, start, end, blockKey, token);
        return await CreateThread(cancellationToken);
    }

    internal async Task RequireCreateAccessAsync(Guid workspaceId, Guid? nodeId, string? path, CancellationToken ct)
    {
        var (_, role, _, _) = await RequireDiscussionDocAsync(workspaceId, nodeId, path, WorkspaceRole.ReadOnly, ct);
        RequireAction(role, DiscussionAction.Comment);
    }

    private async Task<DiscussionThreadDetailDto> CreateCoreAsync(Guid workspaceId, string body, Guid? nodeId, string? path,
        Guid? revisionId, Guid? clientCommentId, string? exact, string? prefix, string? suffix, int? start, int? end,
        string? blockKey, CancellationToken cancellationToken)
    {
        var (_, role, node, _) = await RequireDiscussionDocAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, cancellationToken);
        RequireAction(role, DiscussionAction.Comment);

        var currentRevId = node.CurrentRevisionId!.Value;
        var hasAnchorInput = !string.IsNullOrEmpty(exact) || start is not null || end is not null;
        if (hasAnchorInput && revisionId is null)
        {
            throw McpToolException.Validation(
                "'revisionId' is required when creating an anchored annotation.",
                "Read the document via 'file_get' first to get its 'revisionId' and 'normalizedCodePoints'.");
        }
        if (revisionId is Guid expectedRev && expectedRev != currentRevId)
        {
            throw McpToolException.RevisionConflict("Document revision changed.", currentRevisionId: currentRevId);
        }

        ValidateBodyOrThrow(body);

        if (clientCommentId is Guid existingKey)
        {
            var existing = await db.DiscussionThreads.AsNoTracking()
                .SingleOrDefaultAsync(item => item.FileNodeId == node.Id
                    && item.WorkspaceId == workspaceId
                    && item.ClientThreadId == existingKey
                    && item.DeletedAt == null, cancellationToken);
            if (existing is not null)
            {
                return await BuildDetailDtoAsync(existing, cancellationToken);
            }
        }

        var threadCount = await db.DiscussionThreads.CountAsync(
            item => item.FileNodeId == node.Id && item.DeletedAt == null, cancellationToken);
        if (threadCount >= Limits.ThreadsPerDocument)
        {
            throw McpToolException.TooManyRequests("discussion_rate_limited", "Maximum discussion thread count reached for this document.");
        }

        var projection = await normalized.GetProjectionAsync(workspaceId, node, currentRevId, cancellationToken);
        var anchorRequest = BuildAnchorRequest(exact, prefix, suffix, start, end, blockKey, projection);
        var validation = normalized.ValidateAnchor(anchorRequest, projection);
        if (!validation.IsValid)
        {
            throw McpToolException.UnsupportedFormat(validation.Error!, "Discussion anchor validation failed.");
        }

        var displayName = await GetUserDisplayNameAsync(ctx.RequireAuthorizationSubject(), cancellationToken);
        var now = clock.GetUtcNow();
        var thread = new DiscussionThread
        {
            WorkspaceId = workspaceId,
            FileNodeId = node.Id,
            ClientThreadId = clientCommentId ?? Guid.NewGuid(),
            SourceRevisionId = currentRevId,
            AnchorKind = anchorRequest is null ? DiscussionAnchorKind.None : DiscussionAnchorKind.TextQuote,
            AnchorExact = anchorRequest?.Exact ?? string.Empty,
            AnchorPrefix = anchorRequest?.Prefix ?? string.Empty,
            AnchorSuffix = anchorRequest?.Suffix ?? string.Empty,
            AnchorStart = validation.Start,
            AnchorEnd = validation.End,
            BlockKey = validation.BlockKey,
            BlockTextSha256 = validation.BlockTextSha256,
            NormalizationProfile = NormalizedTextService.Profile,
            NormalizedTextSha256 = validation.Start is null ? null : projection.Sha256,
            AnchorState = validation.Start is null ? DiscussionAnchorState.Unanchored : DiscussionAnchorState.Anchored,
            ResolvedStart = validation.Start,
            ResolvedEnd = validation.End,
            ResolvedBlockKey = validation.BlockKey,
            AnchorCheckedRevisionId = currentRevId,
            AnchorCheckedProfile = NormalizedTextService.Profile,
            CreatedByUserId = ctx.RequireAuthorizationSubject(),
            CreatedAt = now,
            UpdatedAt = now,
            LastActivityAt = now
        };
        var comment = new DiscussionComment
        {
            ThreadId = thread.Id,
            ClientCommentId = clientCommentId,
            AuthorUserId = ctx.RequireAuthorizationSubject(),
            AuthorDisplayName = displayName,
            BodyText = body.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };

        db.DiscussionThreads.Add(thread);
        db.DiscussionComments.Add(comment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (clientCommentId is Guid conflictKey && IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            var winner = await db.DiscussionThreads.AsNoTracking()
                .SingleOrDefaultAsync(item => item.FileNodeId == node.Id
                    && item.WorkspaceId == workspaceId
                    && item.ClientThreadId == conflictKey
                    && item.DeletedAt == null, cancellationToken);
            if (winner is null)
            {
                throw;
            }
            return await BuildDetailDtoAsync(winner, cancellationToken);
        }

        return ToThreadDetailDto(thread, [comment], ctx.RequireAuthorizationSubject());
    }

    [McpServerTool(Name = "discussion_reply_or_edit", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Reply to a discussion thread or edit your own comment (pass 'action': 'reply' | 'edit').")]
    public async Task<DiscussionCommentDto> ReplyOrEdit(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Discussion thread GUID.")] Guid threadId,
        [Description("Operation: 'reply' or 'edit'.")] string action,
        [Description("Comment body (plain text, 1-2000 chars).")] string body,
        [Description("Optional document node GUID check.")] Guid? nodeId = null,
        [Description("For 'edit': comment GUID to modify.")] Guid? commentId = null,
        [Description("For 'edit': current comment ETag (e.g. 'c1') or version number from 'discussion_get'.")] string? ifMatch = null,
        [Description("For 'reply': optional idempotency GUID to safely retry.")] Guid? clientCommentId = null,
        CancellationToken cancellationToken = default)
    {
        Task<DiscussionCommentDto> ApplyComment(CancellationToken token) =>
            ReplyOrEditCoreAsync(workspaceId, threadId, action, body, nodeId, commentId, ifMatch, clientCommentId, token);
        return await ApplyComment(cancellationToken);
    }

    internal async Task RequireReplyAccessAsync(Guid workspaceId, Guid threadId, Guid? nodeId, string action,
        Guid? commentId, CancellationToken ct)
    {
        var (_, role) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, ct);
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, ct);
        switch (action.Trim().ToLowerInvariant())
        {
            case "reply":
                RequireAction(role, DiscussionAction.Comment);
                break;
            case "edit":
                var actor = ctx.RequireAuthorizationSubject();
                var isAuthor = await db.DiscussionComments.AnyAsync(item => item.Id == commentId && item.ThreadId == thread.Id
                    && item.AuthorUserId == actor && item.DeletedAt == null, ct);
                RequireAction(role, DiscussionAction.EditOwn, isAuthor);
                break;
            default:
                throw McpToolException.Validation("Invalid 'action'. Specify 'reply' or 'edit'.");
        }
    }

    private async Task<DiscussionCommentDto> ReplyOrEditCoreAsync(Guid workspaceId, Guid threadId, string action, string body,
        Guid? nodeId, Guid? commentId, string? ifMatch, Guid? clientCommentId, CancellationToken cancellationToken)
    {
        var (_, role) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, cancellationToken);
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken);
        await EnsureDocExistsAsync(workspaceId, thread.FileNodeId, cancellationToken);

        var normalizedAction = action.Trim().ToLowerInvariant();
        if (normalizedAction == "reply")
        {
            RequireAction(role, DiscussionAction.Comment);
            ValidateBodyOrThrow(body);
            if (thread.State == DiscussionThreadState.Archived)
            {
                throw McpToolException.Conflict("thread_archived", "Cannot reply to an archived discussion thread.");
            }

            if (clientCommentId is Guid key)
            {
                var existing = await db.DiscussionComments.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.ThreadId == thread.Id && item.ClientCommentId == key, cancellationToken);
                if (existing is not null)
                {
                    return ToCommentDto(existing, ctx.RequireAuthorizationSubject());
                }
            }

            var count = await db.DiscussionComments.CountAsync(item => item.ThreadId == thread.Id, cancellationToken);
            if (count >= Limits.CommentsPerThread)
            {
                throw McpToolException.TooManyRequests("discussion_rate_limited", "Maximum comments per thread reached.");
            }

            var now = clock.GetUtcNow();
            var comment = new DiscussionComment
            {
                ThreadId = thread.Id,
                ClientCommentId = clientCommentId,
                AuthorUserId = ctx.RequireAuthorizationSubject(),
                AuthorDisplayName = await GetUserDisplayNameAsync(ctx.RequireAuthorizationSubject(), cancellationToken),
                BodyText = body.Trim(),
                CreatedAt = now,
                UpdatedAt = now
            };
            db.DiscussionComments.Add(comment);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (clientCommentId is Guid conflictKey && IsUniqueViolation(ex))
            {
                db.ChangeTracker.Clear();
                var winner = await db.DiscussionComments.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.ThreadId == thread.Id && item.ClientCommentId == conflictKey, cancellationToken);
                if (winner is null)
                {
                    throw;
                }
                return ToCommentDto(winner, ctx.RequireAuthorizationSubject());
            }

            await db.DiscussionThreads
                .Where(item => item.Id == thread.Id && item.FileNodeId == thread.FileNodeId
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.LastActivityAt, now)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);

            return ToCommentDto(comment, ctx.RequireAuthorizationSubject());
        }

        if (normalizedAction == "edit")
        {
            var cid = commentId ?? throw McpToolException.Validation("'commentId' is required when editing a comment.");
            var comment = await db.DiscussionComments.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == cid && item.ThreadId == thread.Id && item.DeletedAt == null, cancellationToken)
                ?? throw McpToolException.NotFound("Comment was not found.");

            RequireAction(role, DiscussionAction.EditOwn, comment.AuthorUserId == ctx.RequireAuthorizationSubject());
            if (thread.State == DiscussionThreadState.Archived)
            {
                throw McpToolException.Conflict("thread_archived", "Cannot edit comments in an archived thread.");
            }

            var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'c', comment.Version, "comment");
            ValidateBodyOrThrow(body);

            var trimmedBody = body.Trim();
            var nextVersion = expectedVersion + 1;
            var now = clock.GetUtcNow();
            var affected = await db.DiscussionComments
                .Where(item => item.Id == cid && item.ThreadId == thread.Id
                    && item.DeletedAt == null && item.Version == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.BodyText, trimmedBody)
                    .SetProperty(item => item.Version, nextVersion)
                    .SetProperty(item => item.EditedAt, now)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (affected == 0)
            {
                throw McpToolException.RevisionConflict("Comment version changed concurrently.", errorCode: "comment_version_conflict");
            }

            comment.BodyText = trimmedBody;
            comment.Version = nextVersion;
            comment.EditedAt = now;
            comment.UpdatedAt = now;
            return ToCommentDto(comment, ctx.RequireAuthorizationSubject());
        }

        throw McpToolException.Validation("Invalid 'action'. Specify 'reply' or 'edit'.");
    }

    [McpServerTool(Name = "discussion_manage_state", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Manage discussion thread lifecycle or delete comments. Actions: 'resolve', 'reopen', 'archive', 'reanchor', 'delete_comment'.")]
    public async Task<DiscussionMutationResultDto> ManageState(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Discussion thread GUID.")] Guid threadId,
        [Description("Action: 'resolve' | 'reopen' | 'archive' | 'reanchor' | 'delete_comment'.")] string action,
        [Description("CAS version ETag: 'tN' for thread actions or 'cN' for 'delete_comment'.")] string ifMatch,
        [Description("Optional document node GUID check.")] Guid? nodeId = null,
        [Description("For 'delete_comment': comment GUID.")] Guid? commentId = null,
        [Description("Required 'true' when workspace owner deletes another user's comment for moderation.")] bool moderateConfirm = false,
        [Description("For 'reanchor': current document revisionId.")] Guid? revisionId = null,
        [Description("For 'reanchor': exact anchor quote text.")] string? exact = null,
        [Description("For 'reanchor': optional leading context.")] string? prefix = null,
        [Description("For 'reanchor': optional trailing context.")] string? suffix = null,
        [Description("For 'reanchor': optional zero-based code-point start offset.")] int? start = null,
        [Description("For 'reanchor': optional exclusive code-point end offset.")] int? end = null,
        [Description("For 'reanchor': optional block key.")] string? blockKey = null,
        CancellationToken cancellationToken = default)
    {
        var (_, role) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, cancellationToken);
        var thread = await ResolveThreadAsync(workspaceId, nodeId, threadId, cancellationToken);
        var node = await EnsureDocExistsAsync(workspaceId, thread.FileNodeId, cancellationToken);
        var normalizedAction = action.Trim().ToLowerInvariant();

        if (normalizedAction == "delete_comment")
        {
            var cid = commentId ?? throw McpToolException.Validation("'commentId' is required for 'delete_comment'.");
            var comment = await db.DiscussionComments.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == cid && item.ThreadId == thread.Id && item.DeletedAt == null, cancellationToken)
                ?? throw McpToolException.NotFound("Comment was not found.");

            var isAuthor = comment.AuthorUserId == ctx.RequireAuthorizationSubject();
            RequireAction(role, isAuthor ? DiscussionAction.DeleteOwn : DiscussionAction.ModerateDelete, isAuthor);
            if (thread.State == DiscussionThreadState.Archived)
            {
                throw McpToolException.Conflict("thread_archived", "Cannot delete comments in an archived thread.");
            }
            if (!isAuthor && !moderateConfirm)
            {
                throw McpToolException.PreconditionRequired(
                    "Moderation deletion of another user's comment requires 'moderateConfirm: true'.",
                    currentVersion: comment.Version,
                    hint: "Confirm with the user before moderating someone else's comment, then pass moderateConfirm=true and ifMatch='cN'.");
            }

            var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'c', comment.Version, "comment");
            var deletionKind = isAuthor ? DiscussionDeletionKind.Self : DiscussionDeletionKind.OwnerModeration;
            var now = clock.GetUtcNow();
            var nextVersion = expectedVersion + 1;
            var affected = await db.DiscussionComments
                .Where(item => item.Id == cid && item.ThreadId == thread.Id
                    && item.DeletedAt == null && item.Version == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.DeletedAt, now)
                    .SetProperty(item => item.DeletedByUserId, ctx.RequireAuthorizationSubject())
                    .SetProperty(item => item.DeletionKind, deletionKind)
                    .SetProperty(item => item.Version, nextVersion)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (affected == 0)
            {
                throw McpToolException.RevisionConflict("Comment version changed concurrently.", errorCode: "comment_version_conflict");
            }

            return new DiscussionMutationResultDto(
                thread.Id, cid, normalizedAction, thread.State.ToString().ToLowerInvariant(),
                thread.AnchorState.ToString().ToLowerInvariant(), nextVersion, $"c{nextVersion}");
        }

        if (normalizedAction is "resolve" or "reopen" or "archive")
        {
            var required = normalizedAction switch
            {
                "resolve" => DiscussionAction.Resolve,
                "reopen" => DiscussionAction.Reopen,
                _ => DiscussionAction.Archive
            };
            RequireAction(role, required);

            var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 't', thread.Version, "discussion thread");
            var targetState = DiscussionPolicy.Transition(thread.State, normalizedAction)
                ?? throw McpToolException.Conflict("thread_state_conflict", $"Cannot transition thread from '{thread.State}' with '{normalizedAction}'.");

            var nextVersion = expectedVersion + 1;
            var now = clock.GetUtcNow();
            var resolvedBy = targetState == DiscussionThreadState.Resolved ? ctx.RequireAuthorizationSubject() : thread.ResolvedByUserId;
            var resolvedAt = targetState == DiscussionThreadState.Resolved ? now : thread.ResolvedAt;
            var resolvedRev = targetState == DiscussionThreadState.Resolved ? node.CurrentRevisionId : thread.ResolvedRevisionId;

            var affected = await db.DiscussionThreads
                .Where(item => item.Id == thread.Id && item.FileNodeId == node.Id
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.Version == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.State, targetState)
                    .SetProperty(item => item.Version, nextVersion)
                    .SetProperty(item => item.UpdatedAt, now)
                    .SetProperty(item => item.LastActivityAt, now)
                    .SetProperty(item => item.ResolvedByUserId, resolvedBy)
                    .SetProperty(item => item.ResolvedAt, resolvedAt)
                    .SetProperty(item => item.ResolvedRevisionId, resolvedRev), cancellationToken);
            if (affected == 0)
            {
                throw McpToolException.RevisionConflict("Discussion thread version changed concurrently.", errorCode: "comment_version_conflict");
            }

            return new DiscussionMutationResultDto(
                thread.Id, null, normalizedAction, targetState.ToString().ToLowerInvariant(),
                thread.AnchorState.ToString().ToLowerInvariant(), nextVersion, $"t{nextVersion}");
        }

        if (normalizedAction == "reanchor")
        {
            RequireAction(role, DiscussionAction.Reanchor);
            if (thread.State == DiscussionThreadState.Archived)
            {
                throw McpToolException.Conflict("thread_archived", "Cannot reanchor an archived discussion thread.");
            }
            if (thread.AnchorKind == DiscussionAnchorKind.None || thread.AnchorState == DiscussionAnchorState.Anchored)
            {
                throw McpToolException.Conflict("thread_state_conflict", "Only moved or orphaned text-quote threads can be reanchored.");
            }

            var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 't', thread.Version, "discussion thread");
            var currentRevId = node.CurrentRevisionId!.Value;
            if (revisionId is null || revisionId.Value != currentRevId)
            {
                throw McpToolException.RevisionConflict("Current 'revisionId' must match the active document revision.", currentRevisionId: currentRevId);
            }
            if (string.IsNullOrEmpty(exact))
            {
                throw McpToolException.Validation("'exact' quote text is required when reanchoring.");
            }

            var projection = await normalized.GetProjectionAsync(workspaceId, node, currentRevId, cancellationToken);
            var anchorRequest = BuildAnchorRequest(exact, prefix, suffix, start, end, blockKey, projection);
            var validation = normalized.ValidateAnchor(anchorRequest, projection);
            if (!validation.IsValid)
            {
                throw McpToolException.UnsupportedFormat(validation.Error!, "Reanchor target failed validation.");
            }
            if (validation.Start is null)
            {
                throw McpToolException.UnsupportedFormat("anchor_not_found", "Could not locate anchor coordinates in current document.");
            }

            var nextVersion = expectedVersion + 1;
            var now = clock.GetUtcNow();
            var affected = await db.DiscussionThreads
                .Where(item => item.Id == thread.Id && item.FileNodeId == node.Id
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null
                    && item.State != DiscussionThreadState.Archived && item.Version == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.AnchorExact, anchorRequest!.Exact ?? string.Empty)
                    .SetProperty(item => item.AnchorPrefix, anchorRequest.Prefix ?? string.Empty)
                    .SetProperty(item => item.AnchorSuffix, anchorRequest.Suffix ?? string.Empty)
                    .SetProperty(item => item.AnchorStart, validation.Start)
                    .SetProperty(item => item.AnchorEnd, validation.End)
                    .SetProperty(item => item.BlockKey, validation.BlockKey)
                    .SetProperty(item => item.BlockTextSha256, validation.BlockTextSha256)
                    .SetProperty(item => item.NormalizedTextSha256, projection.Sha256)
                    .SetProperty(item => item.AnchorState, DiscussionAnchorState.Anchored)
                    .SetProperty(item => item.ResolvedStart, validation.Start)
                    .SetProperty(item => item.ResolvedEnd, validation.End)
                    .SetProperty(item => item.ResolvedBlockKey, validation.BlockKey)
                    .SetProperty(item => item.AnchorCheckedRevisionId, currentRevId)
                    .SetProperty(item => item.AnchorCheckedProfile, NormalizedTextService.Profile)
                    .SetProperty(item => item.ReanchoredRevisionId, currentRevId)
                    .SetProperty(item => item.ReanchoredAt, now)
                    .SetProperty(item => item.ReanchoredByUserId, ctx.RequireAuthorizationSubject())
                    .SetProperty(item => item.Version, nextVersion)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (affected == 0)
            {
                throw McpToolException.RevisionConflict("Discussion thread version changed concurrently.", errorCode: "comment_version_conflict");
            }

            return new DiscussionMutationResultDto(
                thread.Id, null, normalizedAction, thread.State.ToString().ToLowerInvariant(),
                DiscussionAnchorState.Anchored.ToString().ToLowerInvariant(), nextVersion, $"t{nextVersion}");
        }

        throw McpToolException.Validation("Invalid 'action'. Allowed: 'resolve', 'reopen', 'archive', 'reanchor', 'delete_comment'.");
    }

    private async Task<(Workspace Workspace, WorkspaceRole Role, FileNode Node, string Path)> RequireDiscussionDocAsync(
        Guid workspaceId,
        Guid? nodeId,
        string? path,
        WorkspaceRole minRole,
        CancellationToken cancellationToken)
    {
        var (workspace, role, node, resolvedPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, minRole, allowFolder: false, cancellationToken);
        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
        {
            throw McpToolException.UnsupportedFormat(
                "discussion_unsupported_kind",
                "Discussions are only supported on Markdown and HTML documents.");
        }
        if (node.CurrentRevisionId is null)
        {
            throw McpToolException.NotFound("Document has no active revision.");
        }
        return (workspace, role, node, resolvedPath);
    }

    private async Task<DiscussionThread> ResolveThreadAsync(
        Guid workspaceId,
        Guid? nodeId,
        Guid threadId,
        CancellationToken cancellationToken)
    {
        var query = db.DiscussionThreads.AsNoTracking()
            .Where(item => item.Id == threadId && item.WorkspaceId == workspaceId && item.DeletedAt == null);
        if (nodeId is Guid nid)
        {
            query = query.Where(item => item.FileNodeId == nid);
        }
        var thread = await query.SingleOrDefaultAsync(cancellationToken)
            ?? throw McpToolException.NotFound("Discussion thread was not found.");
        await EnsureDocExistsAsync(workspaceId, thread.FileNodeId, cancellationToken);
        return thread;
    }

    private async Task<FileNode> EnsureDocExistsAsync(Guid workspaceId, Guid fileNodeId, CancellationToken cancellationToken)
    {
        var (_, _, node, _) = await ctx.RequireActiveNodeAsync(workspaceId, fileNodeId, null,
            WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html) || node.CurrentRevisionId is null)
            throw McpToolException.NotFound("Discussion document node was not found.");
        return node;
    }

    private async Task<bool> RunLazyReanchorBatchAsync(
        Guid workspaceId,
        Guid nodeId,
        Guid currentRevId,
        Projection projection,
        CancellationToken cancellationToken)
    {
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
        foreach (var thread in stale.Take(Limits.AnchorBatch))
        {
            var result = normalized.Reanchor(thread, projection);
            var hasResolved = result.State is DiscussionAnchorState.Anchored or DiscussionAnchorState.Moved;
            var resolvedStart = hasResolved ? result.Start : null;
            var resolvedEnd = hasResolved ? result.End : null;
            var resolvedBlockKey = hasResolved ? result.BlockKey : null;
            var readVersion = thread.Version;

            await db.DiscussionThreads
                .Where(item => item.Id == thread.Id && item.FileNodeId == nodeId
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null
                    && item.Version == readVersion
                    && (item.AnchorCheckedRevisionId == null
                        || item.AnchorCheckedRevisionId != currentRevId
                        || item.AnchorCheckedProfile == null
                        || item.AnchorCheckedProfile != NormalizedTextService.Profile))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.AnchorState, result.State)
                    .SetProperty(item => item.ResolvedStart, resolvedStart)
                    .SetProperty(item => item.ResolvedEnd, resolvedEnd)
                    .SetProperty(item => item.ResolvedBlockKey, resolvedBlockKey)
                    .SetProperty(item => item.AnchorCheckedRevisionId, currentRevId)
                    .SetProperty(item => item.AnchorCheckedProfile, NormalizedTextService.Profile),
                    cancellationToken);

            thread.AnchorState = result.State;
            thread.ResolvedStart = resolvedStart;
            thread.ResolvedEnd = resolvedEnd;
            thread.ResolvedBlockKey = resolvedBlockKey;
            thread.AnchorCheckedRevisionId = currentRevId;
            thread.AnchorCheckedProfile = NormalizedTextService.Profile;
        }
        return partial;
    }

    private AnchorRequest? BuildAnchorRequest(
        string? exact,
        string? prefix,
        string? suffix,
        int? start,
        int? end,
        string? blockKey,
        Projection projection)
    {
        if (string.IsNullOrEmpty(exact))
        {
            if (start is not null || end is not null)
            {
                throw McpToolException.Validation("'exact' quote text must be provided with 'start'/'end' offsets.");
            }
            return null;
        }

        // If caller omitted start/end but provided exact (+ optional prefix/suffix), resolve unique match automatically.
        var resolvedStart = start;
        var resolvedEnd = end;
        if (resolvedStart is null && resolvedEnd is null)
        {
            var fullNeedle = (prefix ?? string.Empty) + exact + (suffix ?? string.Empty);
            var matches = NormalizedTextService.FindMatches(projection.Text, fullNeedle);
            if (matches.Count == 0)
            {
                throw McpToolException.UnsupportedFormat("anchor_not_found", "Could not find the quoted text in the current revision.");
            }
            if (matches.Count > 1)
            {
                throw McpToolException.UnsupportedFormat("anchor_ambiguous", "Quoted text matched multiple locations; provide 'prefix'/'suffix' or exact code-point 'start'/'end' offsets.");
            }
            resolvedStart = matches[0] + NormalizedTextService.CodePointLength(prefix ?? string.Empty);
            resolvedEnd = resolvedStart + NormalizedTextService.CodePointLength(exact);
        }

        return new AnchorRequest(
            "text_quote",
            exact,
            prefix,
            suffix,
            resolvedStart,
            resolvedEnd,
            blockKey,
            "unicode-code-point",
            NormalizedTextService.Profile);
    }

    private void ValidateBodyOrThrow(string? body)
    {
        var bodyError = DiscussionPolicy.ValidateBodyText(body, Limits);
        if (bodyError == "comment_body_too_large")
        {
            throw McpToolException.PayloadTooLarge($"Comment body exceeds {Limits.BodyMaxLength} code points.");
        }
        if (bodyError is not null)
        {
            throw McpToolException.Validation("Comment body cannot be empty or contain invalid control/bidi characters.", errorCode: bodyError);
        }
    }

    private static void RequireAction(WorkspaceRole role, DiscussionAction action, bool isAuthor = false)
    {
        if (!DiscussionPolicy.Allowed(Guid.Empty, role, action, isAuthor))
        {
            throw McpToolException.Forbidden($"Permission denied for discussion action '{action}'.", errorCode: "comment_forbidden");
        }
    }

    private async Task<string> GetUserDisplayNameAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Owners.AsNoTracking()
            .Where(item => item.Id == userId)
            .Select(item => item.DisplayName)
            .SingleOrDefaultAsync(cancellationToken) ?? string.Empty;

    private async Task<DiscussionThreadDetailDto> BuildDetailDtoAsync(DiscussionThread thread, CancellationToken cancellationToken)
    {
        var comments = await db.DiscussionComments.AsNoTracking()
            .Where(item => item.ThreadId == thread.Id)
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        return ToThreadDetailDto(thread, comments, ctx.RequireAuthorizationSubject());
    }

    private DiscussionThreadSummaryDto ToThreadSummaryDto(
        DiscussionThread thread,
        Guid currentRevId,
        int commentCount,
        IReadOnlyList<DiscussionCommentDto>? comments,
        Projection projection)
    {
        var exact = thread.AnchorExact ?? string.Empty;
        var excerpt = exact.Length == 0
            ? string.Empty
            : NormalizedTextService.Slice(exact, 0, Math.Min(NormalizedTextService.CodePointLength(exact), Limits.QuoteExcerptLength));

        var isCurrent = thread.AnchorCheckedRevisionId == currentRevId
            && string.Equals(thread.AnchorCheckedProfile, NormalizedTextService.Profile, StringComparison.Ordinal);
        var resolvedStart = isCurrent ? thread.ResolvedStart : null;
        var resolvedEnd = isCurrent ? thread.ResolvedEnd : null;
        var resolvedBlockKey = isCurrent ? thread.ResolvedBlockKey : null;
        var block = resolvedBlockKey is null
            ? null
            : projection.Blocks.FirstOrDefault(item => item.Key == resolvedBlockKey);

        return new DiscussionThreadSummaryDto(
            thread.Id,
            thread.FileNodeId,
            thread.State.ToString().ToLowerInvariant(),
            thread.AnchorState.ToString().ToLowerInvariant(),
            thread.SourceRevisionId,
            thread.Version,
            $"t{thread.Version}",
            thread.CreatedAt,
            thread.LastActivityAt,
            thread.ResolvedAt,
            new DiscussionAnchorDto(
                thread.AnchorKind == DiscussionAnchorKind.None ? "none" : "text_quote",
                thread.AnchorExact,
                thread.AnchorStart,
                thread.AnchorEnd,
                thread.BlockKey),
            resolvedStart,
            resolvedEnd,
            resolvedBlockKey,
            block?.Start,
            excerpt,
            commentCount,
            comments);
    }

    private static DiscussionThreadDetailDto ToThreadDetailDto(
        DiscussionThread thread,
        IReadOnlyList<DiscussionComment> comments,
        Guid currentUserId) =>
        new(
            thread.Id,
            thread.FileNodeId,
            thread.State.ToString().ToLowerInvariant(),
            thread.AnchorState.ToString().ToLowerInvariant(),
            thread.SourceRevisionId,
            thread.Version,
            $"t{thread.Version}",
            thread.CreatedAt,
            thread.LastActivityAt,
            thread.ResolvedAt,
            thread.ReanchoredAt,
            new DiscussionAnchorDto(
                thread.AnchorKind == DiscussionAnchorKind.None ? "none" : "text_quote",
                thread.AnchorExact,
                thread.AnchorStart,
                thread.AnchorEnd,
                thread.BlockKey),
            comments.Select(item => ToCommentDto(item, currentUserId)).ToList());

    private static DiscussionCommentDto ToCommentDto(DiscussionComment comment, Guid currentUserId) => new(
        comment.Id,
        comment.ThreadId,
        comment.DeletedAt is null ? comment.AuthorDisplayName : string.Empty,
        comment.DeletedAt is null && comment.AuthorUserId == currentUserId,
        comment.DeletedAt is null
            ? comment.BodyText
            : comment.DeletionKind == DiscussionDeletionKind.OwnerModeration
                ? "该评论已由资源所有者移除"
                : "该评论已由作者删除",
        comment.DeletedAt is not null,
        comment.DeletionKind?.ToString(),
        comment.Version,
        $"c{comment.Version}",
        comment.CreatedAt,
        comment.EditedAt);

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    public sealed record DiscussionAnchorDto(string Kind, string? Exact, int? Start, int? End, string? BlockKey);

    public sealed record DiscussionCommentDto(
        Guid CommentId,
        Guid ThreadId,
        string AuthorDisplayName,
        bool IsOwn,
        string Body,
        bool Deleted,
        string? DeletionKind,
        long Version,
        string Etag,
        DateTimeOffset CreatedAt,
        DateTimeOffset? EditedAt);

    public sealed record DiscussionThreadSummaryDto(
        Guid ThreadId,
        Guid NodeId,
        string State,
        string AnchorState,
        Guid SourceRevisionId,
        long Version,
        string Etag,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastActivityAt,
        DateTimeOffset? ResolvedAt,
        DiscussionAnchorDto Anchor,
        int? ResolvedStart,
        int? ResolvedEnd,
        string? ResolvedBlockKey,
        int? ResolvedBlockStart,
        string QuoteExcerpt,
        int CommentCount,
        IReadOnlyList<DiscussionCommentDto>? Comments);

    public sealed record DiscussionThreadDetailDto(
        Guid ThreadId,
        Guid NodeId,
        string State,
        string AnchorState,
        Guid SourceRevisionId,
        long Version,
        string Etag,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastActivityAt,
        DateTimeOffset? ResolvedAt,
        DateTimeOffset? ReanchoredAt,
        DiscussionAnchorDto Anchor,
        IReadOnlyList<DiscussionCommentDto> Comments);

    public sealed record DiscussionListDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid CurrentRevisionId,
        string NormalizationProfile,
        int NormalizedCodePoints,
        string NormalizedTextSha256,
        int UnresolvedCount,
        int OrphanedCount,
        bool Partial,
        bool HasMore,
        Guid? NextCursor,
        IReadOnlyList<DiscussionThreadSummaryDto> Items);

    public sealed record DiscussionMutationResultDto(
        Guid ThreadId,
        Guid? CommentId,
        string Action,
        string State,
        string AnchorState,
        long Version,
        string Etag);
}
