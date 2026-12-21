using System.Text.Json;
using Cairn.Server.Tasks;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record TaskCommandResult(Guid ProjectId, Guid TaskId, long AppliedVersion, string Etag, string WebUrl,
    bool Replayed, long OpenTaskDelta = 0);

public sealed class TaskCommandService(CairnDbContext db, ProjectAccessService access,
    TaskReferenceResolver references, TimeProvider clock, CanonicalUrlBuilder? urls = null,
    TaskAttachmentService? attachments = null, ProjectWorkflowResolver? workflows = null,
    SearchDocumentWriter? searchDocs = null)
{
    private ProjectWorkflowResolver Workflows => workflows ?? new ProjectWorkflowResolver(db);
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);

    public Task<TaskCommandResult> CreateAsync(Guid projectId, RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, token => ApplyCreateAsync(projectId, actor, body, token), ct);

    private async Task<TaskCommandResult> ApplyCreateAsync(Guid projectId, RequestSourceAttribution actor,
        JsonElement body, CancellationToken token)
    {
        await RequireWriteAsync(projectId, actor.ActorId, token);
        var requestId = TaskValidation.RequestId(body);
        var defaultAssignee = actor.ActorId;
        var command = TaskValidation.Create(body, defaultAssignee);
        var hash = command.IntentHash(projectId);
        if (await ReceiptAsync(projectId, actor.ActorId, requestId, token) is { } receipt)
            return await ReplayAsync(receipt, hash, projectId, token);

        var fields = command.Fields!;
        if (fields.AssigneeId is Guid assigneeId)
            await ValidateAssigneeAsync(projectId, assigneeId, token);
        if (fields.RequirementId is Guid createReqId)
            await ValidateRequirementAsync(projectId, createReqId, token);
        var effectiveWorkflow = await Workflows.ResolveAsync(projectId, token);
        var initialState = effectiveWorkflow.Definition.FindState(effectiveWorkflow.Definition.InitialStatus)
            ?? ProjectWorkflowPresets.DefaultFourState.States[0];
        var now = clock.GetUtcNow();

        var createAttachmentIds = command.CreateAttachmentIds ?? [];
        List<TaskAttachment> stagedForCreate = [];
        if (createAttachmentIds.Length > 0)
        {
            var attService = attachments ?? throw new InvalidOperationException("TaskAttachmentService is not configured.");
            stagedForCreate = await attService.ValidateStagedForBindAsync(
                projectId, actor.ActorId, createAttachmentIds, now, "attachmentIds", token);
        }

        var task = new ProjectTask
        {
            ProjectId = projectId,
            RequirementId = fields.RequirementId,
            Title = fields.Title!,
            Description = fields.Description!,
            DescriptionFormat = fields.DescriptionFormat ?? "markdown",
            AssigneeId = fields.AssigneeId,
            DueDate = fields.DueDate,
            PlannedStartDate = fields.PlannedStartDate,
            Status = initialState.Key,
            StatusCategory = initialState.Category,
            EstimatedPoints = fields.EstimatedPoints,
            SpentPoints = 0m,
            CreatedBy = actor.ActorId,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ProjectTasks.Add(task);
        var tags = fields.Tags ?? [];
        for (short i = 0; i < tags.Length; i++)
        {
            db.TaskTags.Add(new TaskTag
            {
                TaskId = task.Id,
                ProjectId = projectId,
                TagKey = tags[i].TagKey,
                Tag = tags[i].Tag,
                SortOrder = i
            });
        }
        var refs = await references.ApplyAsync(projectId, task.Id, task.Version, actor.ActorId, command.References, token);
        var initial = new Dictionary<string, FieldChange>
        {
            ["title"] = new(null, task.Title),
            ["description"] = new(null, task.Description),
            ["descriptionFormat"] = new(null, task.DescriptionFormat),
            ["assigneeId"] = new(null, task.AssigneeId),
            ["plannedStartDate"] = new(null, task.PlannedStartDate),
            ["dueDate"] = new(null, task.DueDate),
            ["status"] = new(null, task.Status)
        };
        if (task.EstimatedPoints is decimal est)
            initial["estimatedPoints"] = new(null, est);
        if (task.RequirementId is Guid reqId)
            initial["requirementId"] = new(null, reqId);
        if (tags.Length > 0)
            initial["tags"] = new(null, tags.Select(t => t.Tag).ToArray());
        var attChanges = new AttachmentChanges(createAttachmentIds, []);
        Record(task, actor, requestId, hash, "created", null, null, null, initial, refs, attChanges, [], 201);

        if (stagedForCreate.Count > 0)
        {
            // Flush project_tasks & tags before binding attachments or writing attachment metadata.
            await db.SaveChangesAsync(token);
            if (stagedForCreate.Count > 0)
                TaskAttachmentService.BindRowsToTask(stagedForCreate, task.Id, task.Version);
        }

        await SearchDocs.UpsertTaskAsync(task, tags.Select(t => t.Tag).ToArray(), ct: token);
        var openTaskDelta = IsOpenCategory(initialState.Category) ? 1L : 0L;
        return Result(projectId, task.Id, task.Version, false, openTaskDelta);
    }


    public Task<TaskCommandResult> UpdateAsync(Guid projectId, Guid taskId, RequestSourceAttribution actor,
        string? ifMatch, JsonElement body, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            var projectRole = await RequireWriteAsync(projectId, actor.ActorId, token);
            var task = await db.ProjectTasks.SingleOrDefaultAsync(t => t.Id == taskId && t.ProjectId == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            if (string.IsNullOrWhiteSpace(ifMatch))
                throw new TrackingException(428, "if_match_required", "ifMatch");
            var requestId = TaskValidation.RequestId(body);
            if (await ReceiptAsync(projectId, actor.ActorId, requestId, token) is { } receipt)
                return await ReplayAsync(receipt, TaskValidation.Update(body).IntentHash(taskId), projectId, token);
            if (ifMatch != Etag(taskId, task.Version))
                throw new TrackingException(412, "version_conflict", "ifMatch");

            if (WorkflowDefinition.IsClosedCategory(task.StatusCategory) && body.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                && (kind.GetString() is "edit" or "progress" or "attachments"
                    || body.TryGetProperty("fields", out _)
                    || body.TryGetProperty("attachments", out _)
                    || body.TryGetProperty("pointsDelta", out _)
                    || (kind.GetString() == "references"
                        && (body.TryGetProperty("note", out _)
                            || body.TryGetProperty("noteFormat", out _)
                            || body.TryGetProperty("eventAttachmentIds", out _)))))
                throw new TrackingException(409, "task_closed");

            var command = TaskValidation.Update(body);
            var hash = command.IntentHash(taskId);
            var changes = new Dictionary<string, FieldChange>();
            var version = task.Version + 1;
            var now = clock.GetUtcNow();
            var previousOpen = IsOpenCategory(task.StatusCategory);

            List<TaskAttachment> toAddTaskAtts = [];
            List<TaskAttachment> toRemoveTaskAtts = [];
            List<TaskAttachment> toBindEventAtts = [];

            if (command.Attachments is { } attPatch && (attPatch.Add.Length > 0 || attPatch.Remove.Length > 0))
            {
                var attService = attachments ?? throw new InvalidOperationException("TaskAttachmentService is not configured.");
                (toAddTaskAtts, toRemoveTaskAtts) = await attService.PrepareTaskPatchAsync(
                    projectId, task.Id, actor.ActorId, attPatch, now, token);
            }

            var eventAttachmentIds = command.EventAttachmentIds ?? [];
            if (eventAttachmentIds.Length > 0)
            {
                var attService = attachments ?? throw new InvalidOperationException("TaskAttachmentService is not configured.");
                toBindEventAtts = await attService.ValidateStagedForBindAsync(
                    projectId, actor.ActorId, eventAttachmentIds, now, "eventAttachmentIds", token);
            }

            string eventKind = command.Kind switch
            {
                "edit" => "edited",
                "progress" => "progress",
                "transition" => "transitioned",
                "attachments" => "attachments_changed",
                _ => "references_changed"
            };

            if (command.Fields is { } fields)
            {
                if (fields.AssigneeId is { } assignee)
                    await ValidateAssigneeAsync(projectId, assignee, token);
                if (fields.HasRequirementId && fields.RequirementId is Guid editReqId)
                    await ValidateRequirementAsync(projectId, editReqId, token);
                await ApplyEditAsync(task, fields, changes, token);
            }
            var eventPointsDelta = command.PointsDelta;
            if (command.Kind == "progress" && command.PointsDelta is decimal pointsDelta)
            {
                var prevSpent = TaskValidation.NormalizePoints(task.SpentPoints);
                var nextSpent = TaskValidation.NormalizePoints(prevSpent + pointsDelta);
                if (nextSpent < 0m)
                    throw new TrackingException(422, "points_underflow", "pointsDelta", "Reversal cannot reduce total spent points below 0.");
                task.SpentPoints = nextSpent;
                changes["spentPoints"] = new(prevSpent, nextSpent);
            }
            if (command.Kind == "transition")
            {
                var effectiveWorkflow = await Workflows.ResolveAsync(projectId, token);
                var isAdmin = await db.IsOwnerAsync(actor.ActorId, token);
                eventPointsDelta = Transition(task, effectiveWorkflow, projectRole, isAdmin, command.To!, command.Note, command.NoteFormat, actor, now, version, changes);
            }

            var refs = await references.ApplyAsync(projectId, task.Id, version, actor.ActorId, command.References, token);
            var attChanges = toAddTaskAtts.Count > 0 || toRemoveTaskAtts.Count > 0
                ? new AttachmentChanges(toAddTaskAtts.Select(a => a.Id).ToArray(), toRemoveTaskAtts.Select(a => a.Id).ToArray())
                : AttachmentChanges.Empty;

            if (changes.Count == 0 && command.Kind != "progress")
            {
                var hasRefs = refs.Added.Length > 0 || refs.Removed.Length > 0;
                var hasAtts = attChanges.Added.Length > 0 || attChanges.Removed.Length > 0;
                if (!hasRefs && !hasAtts)
                    throw new TrackingException(422, "no_changes");
                if (hasAtts && !hasRefs)
                    eventKind = "attachments_changed";
                else if (hasRefs && !hasAtts)
                    eventKind = "references_changed";
            }

            task.UpdatedAt = now;
            task.Version = version;
            Record(task, actor, requestId, hash, eventKind, command.Note, command.NoteFormat, eventPointsDelta,
                changes, refs, attChanges, eventAttachmentIds, 200);

            var eventFlushed = false;
            if (toBindEventAtts.Count > 0)
            {
                // Flush project_task_events & updated tags before binding event attachments.
                await db.SaveChangesAsync(token);
                eventFlushed = true;
                if (toBindEventAtts.Count > 0)
                    TaskAttachmentService.BindRowsToEvent(toBindEventAtts, task.Id, version);
            }
            if (toAddTaskAtts.Count > 0 || toRemoveTaskAtts.Count > 0)
            {
                TaskAttachmentService.ApplyPreparedTaskPatch(toAddTaskAtts, toRemoveTaskAtts, task.Id, version);
            }

            string[] effectiveTags;
            if (command.Fields is { HasTags: true } editedFields)
            {
                effectiveTags = (editedFields.Tags ?? []).Select(t => t.Tag).ToArray();
            }
            else
            {
                effectiveTags = await db.TaskTags.AsNoTracking()
                    .Where(t => t.TaskId == task.Id)
                    .OrderBy(t => t.SortOrder).ThenBy(t => t.TagKey)
                    .Select(t => t.Tag)
                    .ToArrayAsync(token);
            }
            await SearchDocs.UpsertTaskAsync(
                task,
                effectiveTags,
                pendingProgressNote: !eventFlushed && eventKind == "progress" ? command.Note : null,
                pendingNoteFormat: !eventFlushed && eventKind == "progress" ? command.NoteFormat : null,
                ct: token,
                excludeEventVersion: version);

            var openTaskDelta = (IsOpenCategory(task.StatusCategory) ? 1L : 0L) - (previousOpen ? 1L : 0L);
            return Result(projectId, task.Id, version, false, openTaskDelta);
        }, ct);

    private async Task<WorkspaceRole> RequireWriteAsync(Guid projectId, Guid actorId, CancellationToken ct)
    {
        var role = await access.RoleAsync(projectId, actorId, ct);
        if (role == WorkspaceRole.None) throw new TrackingException(404, "not_found");
        if (role < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
        return role;
    }

    private async Task ValidateAssigneeAsync(Guid projectId, Guid assigneeId, CancellationToken ct)
    {
        if (!await access.HumanWritersIn(projectId).ContainsAsync(assigneeId, ct))
            throw new TrackingException(422, "validation_error", "assigneeId", "Choose a user with write access to this project.");
    }

    private async Task ValidateRequirementAsync(Guid projectId, Guid requirementId, CancellationToken ct)
    {
        var exists = await db.ProjectRequirements.AsNoTracking()
            .AnyAsync(r => r.Id == requirementId && r.ProjectId == projectId, ct);
        if (!exists)
            throw new TrackingException(422, "requirement_not_found", "requirementId",
                "Requirement must exist within the same project.");
    }

    private Task<ProjectTaskEvent?> ReceiptAsync(Guid projectId, Guid actorId, Guid requestId, CancellationToken ct) =>
        db.ProjectTaskEvents.AsNoTracking().SingleOrDefaultAsync(e =>
            e.ProjectId == projectId && e.ActorId == actorId && e.ClientRequestId == requestId, ct);

    private async Task ApplyEditAsync(ProjectTask task, TaskFields fields, Dictionary<string, FieldChange> changes, CancellationToken ct)
    {
        var start = fields.HasPlannedStart ? fields.PlannedStartDate : task.PlannedStartDate;
        var due = fields.HasDueDate ? fields.DueDate : task.DueDate;
        TaskValidation.DateRange(start, due);
        task.PlannedStartDate = Changed(changes, "plannedStartDate", task.PlannedStartDate, start);
        task.DueDate = Changed(changes, "dueDate", task.DueDate, due);
        task.Title = Changed(changes, "title", task.Title, fields.Title ?? task.Title);
        task.Description = Changed(changes, "description", task.Description, fields.Description ?? task.Description);
        task.DescriptionFormat = Changed(changes, "descriptionFormat", task.DescriptionFormat,
            fields.DescriptionFormat ?? task.DescriptionFormat);
        if (fields.HasAssignee)
            task.AssigneeId = Changed(changes, "assigneeId", task.AssigneeId, fields.AssigneeId);
        if (fields.HasEstimatedPoints)
        {
            var prevEst = task.EstimatedPoints is decimal p ? TaskValidation.NormalizePoints(p) : (decimal?)null;
            var nextEst = fields.EstimatedPoints is decimal n ? TaskValidation.NormalizePoints(n) : (decimal?)null;
            task.EstimatedPoints = Changed(changes, "estimatedPoints", prevEst, nextEst);
        }
        if (fields.HasRequirementId)
        {
            task.RequirementId = Changed(changes, "requirementId", task.RequirementId, fields.RequirementId);
        }

        if (fields.HasTags)
        {
            var existingTags = await db.TaskTags.AsNoTracking()
                .Where(t => t.TaskId == task.Id)
                .OrderBy(t => t.SortOrder).ThenBy(t => t.TagKey)
                .Select(t => t.Tag)
                .ToArrayAsync(ct);
            var nextTags = fields.Tags ?? [];
            var nextNames = nextTags.Select(t => t.Tag).ToArray();
            if (!existingTags.SequenceEqual(nextNames, StringComparer.Ordinal))
            {
                await db.TaskTags.Where(t => t.TaskId == task.Id).ExecuteDeleteAsync(ct);
                for (short i = 0; i < nextTags.Length; i++)
                {
                    db.TaskTags.Add(new TaskTag
                    {
                        TaskId = task.Id,
                        ProjectId = task.ProjectId,
                        TagKey = nextTags[i].TagKey,
                        Tag = nextTags[i].Tag,
                        SortOrder = i
                    });
                }
                changes["tags"] = new(existingTags, nextNames);
            }
        }
    }

    private static T Changed<T>(Dictionary<string, FieldChange> changes, string field, T previous, T next)
    {
        if (!EqualityComparer<T>.Default.Equals(previous, next))
            changes.Add(field, new(previous, next));
        return next;
    }

    private static decimal? Transition(
        ProjectTask task,
        EffectiveProjectWorkflow workflow,
        WorkspaceRole projectRole,
        bool isPlatformAdmin,
        string to,
        string? note,
        string? noteFormat,
        RequestSourceAttribution actor,
        DateTimeOffset now,
        long version,
        Dictionary<string, FieldChange> changes)
    {
        var edge = workflow.Definition.FindTransition(task.Status, to);
        var toState = workflow.Definition.FindState(to);
        if (edge is null || toState is null || string.Equals(task.Status, to, StringComparison.Ordinal))
        {
            var allowedNext = workflow.Definition.Transitions
                .Where(t => string.Equals(t.From, task.Status, StringComparison.Ordinal))
                .Select(t => t.To)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            throw new TrackingException(409, "invalid_transition", "to",
                details: new { currentStatus = task.Status, allowedNextStatuses = allowedNext });
        }

        if (!ProjectWorkflowResolver.CanExecuteTransition(edge, actor.ActorId, isPlatformAdmin, projectRole, task.AssigneeId))
        {
            throw new TrackingException(403, "transition_role_forbidden", "to",
                "Your role is not permitted to perform this status transition.");
        }

        if (edge.RequireNote && string.IsNullOrWhiteSpace(note))
        {
            throw new TrackingException(422, "validation_error", "note",
                "A note is required for this status transition.");
        }

        var wasClosed = WorkflowDefinition.IsClosedCategory(task.StatusCategory);
        var willBeClosed = WorkflowDefinition.IsClosedCategory(toState.Category);
        if (wasClosed && !willBeClosed)
        {
            task.ReopenedVersion = version;
            task.ClosedAt = null;
            task.ClosedBy = null;
            task.ClosedChannel = null;
            task.CancelReason = null;
            task.CancelReasonFormat = null;
        }
        if (willBeClosed)
        {
            // Fill in the closure metadata only when it is missing so closed -> closed moves keep
            // the original closure facts, then normalize cancellation by the target category.
            task.ClosedAt ??= now;
            task.ClosedBy ??= actor.ActorId;
            task.ClosedChannel ??= actor.Channel;
            task.CancelReason = toState.Category == "canceled" ? note : null;
            task.CancelReasonFormat = toState.Category == "canceled" ? (noteFormat ?? "markdown") : null;
        }
        task.Status = Changed(changes, "status", task.Status, toState.Key);
        task.StatusCategory = toState.Category;

        decimal? autoPointsDelta = null;
        if (toState.Category == "done" && task.EstimatedPoints is decimal est)
        {
            var normalizedEst = TaskValidation.NormalizePoints(est);
            var prevSpent = TaskValidation.NormalizePoints(task.SpentPoints);
            if (normalizedEst > prevSpent)
            {
                autoPointsDelta = TaskValidation.NormalizePoints(normalizedEst - prevSpent);
                task.SpentPoints = normalizedEst;
                changes["spentPoints"] = new(prevSpent, normalizedEst);
            }
        }
        return autoPointsDelta;
    }

    private sealed record FieldChange(object? From, object? To);

    private void Record(ProjectTask task, RequestSourceAttribution actor, Guid requestId, string hash, string kind,
        string? note, string? noteFormat, decimal? pointsDelta, Dictionary<string, FieldChange> fields, ReferenceChanges referencesChanged,
        AttachmentChanges attachmentsChanged, Guid[] eventAttachmentIds, short firstStatus)
    {
        var effectiveNoteFormat = noteFormat ?? "markdown";
        db.ProjectTaskEvents.Add(new ProjectTaskEvent
        {
            TaskId = task.Id,
            ProjectId = task.ProjectId,
            Version = task.Version,
            ClientRequestId = requestId,
            ActorId = actor.ActorId,
            Channel = actor.Channel,
            ClientId = actor.ClientId,
            At = task.UpdatedAt,
            Kind = kind,
            Note = note,
            NoteFormat = effectiveNoteFormat,
            NotePlainSummary = note is null ? null : TaskContentPlainText.ExtractSummary(note, effectiveNoteFormat),
            PointsDelta = pointsDelta,
            IntentHash = hash,
            FirstStatusCode = firstStatus,
            Changes = JsonSerializer.Serialize(new
            {
                fields,
                addedReferenceIds = referencesChanged.Added,
                removedReferenceIds = referencesChanged.Removed,
                addedAttachmentIds = attachmentsChanged.Added,
                removedAttachmentIds = attachmentsChanged.Removed,
                eventAttachmentIds
            }, JsonSerializerOptions.Web)
        });
    }

    private async Task<TaskCommandResult> ReplayAsync(ProjectTaskEvent receipt, string hash, Guid projectId,
        CancellationToken ct)
    {
        if (receipt.IntentHash != hash)
            throw new TrackingException(409, "request_id_reused", "clientRequestId");
        var openTaskDelta = await ReplayOpenDeltaAsync(receipt, projectId, receipt.TaskId, ct);
        return Result(receipt.ProjectId, receipt.TaskId, receipt.Version, true, openTaskDelta);
    }

    private async Task<long> ReplayOpenDeltaAsync(ProjectTaskEvent receipt, Guid projectId, Guid taskId,
        CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(receipt.Changes);
            if (document.RootElement.TryGetProperty("fields", out var fields)
                && fields.ValueKind == JsonValueKind.Object
                && fields.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
            {
                var from = status.TryGetProperty("from", out var previous) && previous.ValueKind == JsonValueKind.String
                    ? previous.GetString() : null;
                var to = status.TryGetProperty("to", out var next) && next.ValueKind == JsonValueKind.String
                    ? next.GetString() : null;
                if (from != to)
                {
                    var workflow = await Workflows.ResolveAsync(projectId, ct);
                    var fromState = from is null ? null : workflow.Definition.FindState(from);
                    var toState = to is null ? null : workflow.Definition.FindState(to);
                    if ((from is null || fromState is not null) && (to is null || toState is not null))
                        return ((toState is not null && IsOpenCategory(toState.Category)) ? 1L : 0L)
                            - ((fromState is not null && IsOpenCategory(fromState.Category)) ? 1L : 0L);
                }
            }
        }
        catch (JsonException) { }
        if (receipt.Kind == "created")
        {
            var category = await db.ProjectTasks.AsNoTracking()
                .Where(task => task.Id == taskId && task.ProjectId == projectId)
                .Select(task => task.StatusCategory).SingleOrDefaultAsync(ct);
            return IsOpenCategory(category) ? 1L : 0L;
        }
        return 0L;
    }

    private static bool IsOpenCategory(string? category) => category is "todo" or "in_progress";

    public static string Etag(Guid taskId, long version) => $"\"task-{taskId:D}-{version}\"";

    private TaskCommandResult Result(Guid projectId, Guid taskId, long version, bool replayed, long openTaskDelta = 0) =>
        new(projectId, taskId, version, Etag(taskId, version), (urls?.Origin ?? "") + $"/tasks/{projectId:D}/{taskId:D}", replayed,
            openTaskDelta);
}
