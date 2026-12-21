using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Tasks;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Mcp;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record RequirementCommandResult(
    Guid ProjectId,
    Guid RequirementId,
    long AppliedVersion,
    string Etag,
    string WebUrl,
    bool Replayed,
    int? AffectedTaskCount = null);

public sealed class RequirementCommandService(
    CairnDbContext db,
    ProjectAccessService access,
    TimeProvider clock,
    TaskReferenceResolver references,
    TaskAttachmentService attachments,
    CanonicalUrlBuilder? urls = null,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    public static string Etag(Guid requirementId, long version) => $"\"req-{requirementId:D}-{version}\"";

    public Task<RequirementCommandResult> CreateAsync(
        Guid projectId, RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, token => ApplyCreateAsync(projectId, actor, body, token), ct);

    private async Task<RequirementCommandResult> ApplyCreateAsync(
        Guid projectId, RequestSourceAttribution actor, JsonElement body, CancellationToken token)
    {
        await RequireWriteAsync(projectId, actor.ActorId, token);
        var input = RequirementValidation.ParseCreate(body, actor.ActorId);
        var hash = input.IntentHash(projectId);
        if (await ReceiptAsync(actor.ActorId, input.ClientRequestId, token) is { } receipt)
            return Replay(receipt, hash);

        await ValidateOwnersAsync(projectId, input.OwnerIds, body, token);
        await ValidateDocumentRefsAsync(input.DocumentReferences, actor.ActorId, token);
        var now = clock.GetUtcNow();
        var attachmentRows = await attachments.ValidateStagedForRequirementAsync(
            projectId, actor.ActorId, input.AttachmentIds, now, "attachmentIds", token);
        var req = new ProjectRequirement
        {
            ProjectId = projectId,
            Title = input.Title,
            Description = input.Description,
            DescriptionFormat = input.DescriptionFormat,
            Status = input.Status,
            Priority = input.Priority,
            TargetDate = input.TargetDate,
            TagsJson = JsonSerializer.Serialize(input.Tags, JsonSerializerOptions.Web),
            CreatedBy = actor.ActorId,
            CreatedAt = now,
            UpdatedAt = now,
            ClosedAt = RequirementValidation.IsClosedStatus(input.Status) ? now : null,
            ClosedBy = RequirementValidation.IsClosedStatus(input.Status) ? actor.ActorId : null,
            Version = 1
        };
        db.ProjectRequirements.Add(req);
        AddOwners(req.Id, input.OwnerIds);
        TaskAttachmentService.BindRowsToRequirement(attachmentRows, req.Id, req.Version);
        foreach (var r in input.DocumentReferences)
        {
            db.RequirementReferences.Add(new RequirementReference
            {
                ProjectId = projectId,
                RequirementId = req.Id,
                WorkspaceId = r.WorkspaceId,
                NodeId = r.NodeId,
                AddedAt = now,
                AddedBy = actor.ActorId
            });
        }
        db.RequirementCommandReceipts.Add(new RequirementCommandReceipt
        {
            ActorId = actor.ActorId,
            ClientRequestId = input.ClientRequestId,
            ProjectId = projectId,
            RequirementId = req.Id,
            AppliedVersion = req.Version,
            IntentHash = hash,
            FirstStatusCode = 201,
            CreatedAt = now
        });
        await SearchDocs.UpsertRequirementAsync(req, token);
        return Result(projectId, req.Id, req.Version, replayed: false);
    }

    public Task<RequirementCommandResult> UpdateAsync(Guid projectId, Guid requirementId, RequestSourceAttribution actor,
        string? ifMatch, JsonElement body, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            await RequireWriteAsync(projectId, actor.ActorId, token);
            var req = await db.ProjectRequirements
                .SingleOrDefaultAsync(r => r.Id == requirementId && r.ProjectId == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            if (string.IsNullOrWhiteSpace(ifMatch))
                throw new TrackingException(428, "if_match_required", "ifMatch");

            var input = RequirementValidation.ParseUpdate(body);
            var hash = input.IntentHash(requirementId);
            if (await ReceiptAsync(actor.ActorId, input.ClientRequestId, token) is { } receipt)
                return Replay(receipt, hash);
            if (ifMatch != Etag(requirementId, req.Version))
                throw new TrackingException(412, "version_conflict", "ifMatch");

            if (input.AddDocumentReferences is { Length: > 0 } toAdd)
                await ValidateDocumentRefsAsync(toAdd, actor.ActorId, token);

            var changed = false;
            var now = clock.GetUtcNow();
            var nextVersion = req.Version + 1;

            var attachmentChanges = AttachmentChanges.Empty;
            if (input.AddAttachmentIds is not null || input.RemoveAttachmentIds is not null)
            {
                var patch = new TaskAttachmentPatch(
                    input.AddAttachmentIds ?? [], input.RemoveAttachmentIds ?? []);
                var (attachToAdd, attachToRemove) = await attachments.PrepareRequirementPatchAsync(
                    projectId, requirementId, actor.ActorId, patch, now, token);
                attachmentChanges = TaskAttachmentService.ApplyPreparedRequirementPatch(
                    attachToAdd, attachToRemove, requirementId, nextVersion);
                changed |= attachmentChanges.Added.Length > 0 || attachmentChanges.Removed.Length > 0;
            }

            if (input.Title is not null && input.Title != req.Title) { req.Title = input.Title; changed = true; }
            if (input.Description is not null && input.Description != req.Description) { req.Description = input.Description; changed = true; }
            if (input.DescriptionFormat is not null && input.DescriptionFormat != req.DescriptionFormat) { req.DescriptionFormat = input.DescriptionFormat; changed = true; }
            if (input.Priority is not null && input.Priority != req.Priority) { req.Priority = input.Priority; changed = true; }
            if (input.OwnerIds is { } owners)
            {
                var current = await db.RequirementOwners.Where(owner => owner.RequirementId == req.Id)
                    .OrderBy(owner => owner.UserId).ToListAsync(token);
                if (!input.ReplaceOwners && current.Count > 1)
                {
                    if (owners[0] != current[0].UserId)
                        throw new TrackingException(422, "validation_error", "ownerIds", "Use ownerIds to edit multiple owners.");
                }
                else
                {
                    var added = owners.Except(current.Select(owner => owner.UserId)).ToArray();
                    var removed = current.Where(owner => !owners.Contains(owner.UserId)).ToArray();
                    await ValidateOwnersAsync(projectId, added, body, token);
                    db.RequirementOwners.RemoveRange(removed);
                    AddOwners(req.Id, added);
                    changed |= added.Length > 0 || removed.Length > 0;
                }
            }
            if (input.HasTargetDate && input.TargetDate != req.TargetDate) { req.TargetDate = input.TargetDate; changed = true; }
            if (input.HasTags)
            {
                var nextTagsJson = JsonSerializer.Serialize(input.Tags ?? [], JsonSerializerOptions.Web);
                if (nextTagsJson != req.TagsJson) { req.TagsJson = nextTagsJson; changed = true; }
            }
            if (input.Status is not null && input.Status != req.Status)
            {
                var wasClosed = RequirementValidation.IsClosedStatus(req.Status);
                var willBeClosed = RequirementValidation.IsClosedStatus(input.Status);
                req.Status = input.Status;
                if (willBeClosed)
                {
                    req.ClosedAt = now;
                    req.ClosedBy = actor.ActorId;
                }
                else if (wasClosed)
                {
                    req.ClosedAt = null;
                    req.ClosedBy = null;
                }
                changed = true;
            }

            if (input.RemoveDocumentReferences is { Length: > 0 } removeRefs)
            {
                var existing = await db.RequirementReferences
                    .Where(r => r.RequirementId == requirementId && r.ProjectId == projectId)
                    .ToListAsync(token);
                var removeSet = removeRefs.Select(x => (x.WorkspaceId, x.NodeId)).ToHashSet();
                foreach (var row in existing.Where(e => removeSet.Contains((e.WorkspaceId, e.NodeId))))
                {
                    db.RequirementReferences.Remove(row);
                    changed = true;
                }
            }

            if (input.AddDocumentReferences is { Length: > 0 } addRefs)
            {
                var existingKeys = (await db.RequirementReferences.AsNoTracking()
                    .Where(r => r.RequirementId == requirementId && r.ProjectId == projectId)
                    .Select(r => new { r.WorkspaceId, r.NodeId })
                    .ToListAsync(token))
                    .Select(x => (x.WorkspaceId, x.NodeId))
                    .ToHashSet();
                var currentCount = existingKeys.Count;
                foreach (var add in addRefs)
                {
                    if (!existingKeys.Add((add.WorkspaceId, add.NodeId)))
                        continue;
                    if (++currentCount > RequirementValidation.MaxDocRefs)
                        throw new TrackingException(422, "validation_error", "addDocumentReferences");
                    db.RequirementReferences.Add(new RequirementReference
                    {
                        ProjectId = projectId,
                        RequirementId = requirementId,
                        WorkspaceId = add.WorkspaceId,
                        NodeId = add.NodeId,
                        AddedAt = now,
                        AddedBy = actor.ActorId
                    });
                    changed = true;
                }
            }

            if (!changed)
                throw new TrackingException(422, "no_changes");

            req.Version += 1;
            req.UpdatedAt = now;
            db.RequirementCommandReceipts.Add(new RequirementCommandReceipt
            {
                ActorId = actor.ActorId,
                ClientRequestId = input.ClientRequestId,
                ProjectId = projectId,
                RequirementId = requirementId,
                AppliedVersion = req.Version,
                IntentHash = hash,
                FirstStatusCode = 200,
                CreatedAt = now
            });
            await SearchDocs.UpsertRequirementAsync(req, token);
            return Result(projectId, req.Id, req.Version, replayed: false);
        }, ct);

    public Task<RequirementCommandResult> AttachTasksAsync(
        Guid projectId, Guid requirementId, RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        AttachTasksAsync(projectId, requirementId, actor, body, ct, null, null);

    internal Task<RequirementCommandResult> AttachTasksAsync(Guid projectId, Guid requirementId, RequestSourceAttribution actor,
        JsonElement body, CancellationToken ct, Func<CancellationToken, Task>? guard,
        Func<RequirementCommandResult, CancellationToken, Task>? record) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            if (guard is not null) await guard(token);
            await RequireWriteAsync(projectId, actor.ActorId, token);
            var req = await db.ProjectRequirements
                .SingleOrDefaultAsync(r => r.Id == requirementId && r.ProjectId == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            var input = RequirementValidation.ParseTaskLinks(body, allowReassignField: true);
            var hash = input.IntentHash("requirement_attach_tasks", requirementId);
            if (await ReceiptAsync(actor.ActorId, input.ClientRequestId, token) is { } receipt)
                return Replay(receipt, hash);

            var tasks = await db.ProjectTasks
                .Where(t => t.ProjectId == projectId && input.TaskIds.Contains(t.Id))
                .ToListAsync(token);
            if (tasks.Count != input.TaskIds.Length)
                throw new TrackingException(422, "task_not_found", "taskIds",
                    "All tasks must exist within the same project as the requirement.");

            if (!input.AllowReassign)
            {
                var conflicting = tasks.FirstOrDefault(t => t.RequirementId is Guid existing && existing != requirementId);
                if (conflicting is not null)
                    throw new TrackingException(409, "task_already_assigned_to_requirement", "taskIds",
                        "One or more tasks are already linked to another requirement.",
                        new { taskId = conflicting.Id, currentRequirementId = conflicting.RequirementId });
            }

            var now = clock.GetUtcNow();
            var affected = 0;
            var changedTasks = new List<ProjectTask>();
            foreach (var task in tasks.OrderBy(t => t.Id))
            {
                if (task.RequirementId == requirementId)
                    continue;
                var prevReq = task.RequirementId;
                task.RequirementId = requirementId;
                task.Version += 1;
                task.UpdatedAt = now;
                affected++;
                changedTasks.Add(task);
                db.ProjectTaskEvents.Add(new ProjectTaskEvent
                {
                    TaskId = task.Id,
                    ProjectId = projectId,
                    Version = task.Version,
                    ClientRequestId = DeriveChildRequestId(input.ClientRequestId, task.Id),
                    ActorId = actor.ActorId,
                    Channel = actor.Channel,
                    ClientId = actor.ClientId,
                    At = now,
                    Kind = "requirement_linked",
                    Note = null,
                    NoteFormat = "markdown",
                    NotePlainSummary = null,
                    PointsDelta = null,
                    IntentHash = hash,
                    FirstStatusCode = 200,
                    Changes = JsonSerializer.Serialize(new
                    {
                        fields = new Dictionary<string, object>
                        {
                            ["requirementId"] = new { from = prevReq, to = requirementId }
                        },
                        addedReferenceIds = Array.Empty<Guid>(),
                        removedReferenceIds = Array.Empty<Guid>(),
                        addedAttachmentIds = Array.Empty<Guid>(),
                        removedAttachmentIds = Array.Empty<Guid>(),
                        eventAttachmentIds = Array.Empty<Guid>()
                    }, JsonSerializerOptions.Web)
                });
            }

            if (affected > 0)
            {
                req.Version += 1;
                req.UpdatedAt = now;
                await SearchDocs.UpsertRequirementAsync(req, token);
                var tagsByTask = await LoadTaskTagsMapAsync(changedTasks.Select(t => t.Id).ToArray(), token);
                foreach (var task in changedTasks)
                    await SearchDocs.UpsertTaskAsync(task, tagsByTask.GetValueOrDefault(task.Id, []), ct: token);
            }
            db.RequirementCommandReceipts.Add(new RequirementCommandReceipt
            {
                ActorId = actor.ActorId,
                ClientRequestId = input.ClientRequestId,
                ProjectId = projectId,
                RequirementId = requirementId,
                AppliedVersion = req.Version,
                IntentHash = hash,
                FirstStatusCode = 200,
                CreatedAt = now
            });
            return Result(projectId, req.Id, req.Version, replayed: false, affectedTaskCount: affected);
        }, ct, record);

    public Task<RequirementCommandResult> DetachTasksAsync(
        Guid projectId, Guid requirementId, RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            await RequireWriteAsync(projectId, actor.ActorId, token);
            var req = await db.ProjectRequirements
                .SingleOrDefaultAsync(r => r.Id == requirementId && r.ProjectId == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            var input = RequirementValidation.ParseTaskLinks(body, allowReassignField: false);
            var hash = input.IntentHash("requirement_detach_tasks", requirementId);
            if (await ReceiptAsync(actor.ActorId, input.ClientRequestId, token) is { } receipt)
                return Replay(receipt, hash);

            var tasks = await db.ProjectTasks
                .Where(t => t.ProjectId == projectId && t.RequirementId == requirementId && input.TaskIds.Contains(t.Id))
                .ToListAsync(token);

            var now = clock.GetUtcNow();
            var affected = 0;
            var changedTasks = new List<ProjectTask>();
            foreach (var task in tasks.OrderBy(t => t.Id))
            {
                task.RequirementId = null;
                task.Version += 1;
                task.UpdatedAt = now;
                affected++;
                changedTasks.Add(task);
                db.ProjectTaskEvents.Add(new ProjectTaskEvent
                {
                    TaskId = task.Id,
                    ProjectId = projectId,
                    Version = task.Version,
                    ClientRequestId = DeriveChildRequestId(input.ClientRequestId, task.Id),
                    ActorId = actor.ActorId,
                    Channel = actor.Channel,
                    ClientId = actor.ClientId,
                    At = now,
                    Kind = "requirement_unlinked",
                    Note = null,
                    NoteFormat = "markdown",
                    NotePlainSummary = null,
                    PointsDelta = null,
                    IntentHash = hash,
                    FirstStatusCode = 200,
                    Changes = JsonSerializer.Serialize(new
                    {
                        fields = new Dictionary<string, object>
                        {
                            ["requirementId"] = new { from = requirementId, to = (Guid?)null }
                        },
                        addedReferenceIds = Array.Empty<Guid>(),
                        removedReferenceIds = Array.Empty<Guid>(),
                        addedAttachmentIds = Array.Empty<Guid>(),
                        removedAttachmentIds = Array.Empty<Guid>(),
                        eventAttachmentIds = Array.Empty<Guid>()
                    }, JsonSerializerOptions.Web)
                });
            }

            if (affected > 0)
            {
                req.Version += 1;
                req.UpdatedAt = now;
                await SearchDocs.UpsertRequirementAsync(req, token);
                var tagsByTask = await LoadTaskTagsMapAsync(changedTasks.Select(t => t.Id).ToArray(), token);
                foreach (var task in changedTasks)
                    await SearchDocs.UpsertTaskAsync(task, tagsByTask.GetValueOrDefault(task.Id, []), ct: token);
            }
            db.RequirementCommandReceipts.Add(new RequirementCommandReceipt
            {
                ActorId = actor.ActorId,
                ClientRequestId = input.ClientRequestId,
                ProjectId = projectId,
                RequirementId = requirementId,
                AppliedVersion = req.Version,
                IntentHash = hash,
                FirstStatusCode = 200,
                CreatedAt = now
            });
            return Result(projectId, req.Id, req.Version, replayed: false, affectedTaskCount: affected);
        }, ct);

    public async Task DeleteAsync(Guid projectId, Guid requirementId, Guid actorId, string? ifMatch, CancellationToken ct)
    {
        var blobKeys = await TrackingWrite.ExecuteAsync(db, async token =>
        {
            await RequireWriteAsync(projectId, actorId, token);
            var req = await db.ProjectRequirements
                .SingleOrDefaultAsync(r => r.Id == requirementId && r.ProjectId == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            if (string.IsNullOrWhiteSpace(ifMatch))
                throw new TrackingException(428, "if_match_required", "ifMatch");
            if (ifMatch != Etag(requirementId, req.Version))
                throw new TrackingException(412, "version_conflict", "ifMatch");
            var hasTasks = await db.ProjectTasks.AsNoTracking()
                .AnyAsync(t => t.ProjectId == projectId && t.RequirementId == requirementId, token);
            if (hasTasks)
                throw new TrackingException(409, "requirement_has_tasks",
                    message: "Cannot delete a requirement that still has linked tasks. Detach tasks or cancel the requirement instead.");
            // fk_task_attachments_requirement is ON DELETE RESTRICT: purge every row (active and
            // previously soft-removed history) in this transaction before deleting the requirement.
            var keys = await attachments.DeleteRequirementAttachmentsAsync(projectId, requirementId, token);
            db.ProjectRequirements.Remove(req);
            await SearchDocs.DeleteRequirementAsync(requirementId, token);
            return keys;
        }, ct);
        await attachments.DeleteBlobsAsync(blobKeys);
    }

    private async Task RequireWriteAsync(Guid projectId, Guid actorId, CancellationToken ct)
    {
        var role = await access.RoleAsync(projectId, actorId, ct);
        if (role == WorkspaceRole.None) throw new TrackingException(404, "not_found");
        if (role < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
    }

    private async Task ValidateOwnersAsync(Guid projectId, Guid[] owners, JsonElement body, CancellationToken ct)
    {
        if (owners.Length == 0) return;
        var count = await access.HumanWritersIn(projectId).CountAsync(id => owners.Contains(id), ct);
        if (count != owners.Length)
            throw new TrackingException(422, "validation_error", body.TryGetProperty("ownerIds", out _) ? "ownerIds" : "ownerId",
                "Choose users with write access to this project.");
    }

    private void AddOwners(Guid requirementId, Guid[] users) =>
        db.RequirementOwners.AddRange(users.Select(id => new RequirementOwner { RequirementId = requirementId, UserId = id }));

    private async Task ValidateDocumentRefsAsync(RequirementDocRefInput[] refs, Guid actorId, CancellationToken ct)
    {
        if (refs.Length == 0) return;
        var documents = await references.ResolveDocumentsAsync(refs.Select(row => (row.WorkspaceId, row.NodeId)), actorId, ct);
        if (documents.Values.Any(row => !row.CanRead || row.Name is null))
            throw new TrackingException(422, "validation_error", "documentReferences", "Referenced document is unavailable.");
    }

    private Task<RequirementCommandReceipt?> ReceiptAsync(Guid actorId, Guid requestId, CancellationToken ct) =>
        db.RequirementCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(r => r.ActorId == actorId && r.ClientRequestId == requestId, ct);

    private RequirementCommandResult Replay(RequirementCommandReceipt receipt, string hash)
    {
        if (receipt.IntentHash != hash)
            throw new TrackingException(409, "request_id_reused", "clientRequestId");
        return Result(receipt.ProjectId, receipt.RequirementId, receipt.AppliedVersion, replayed: true);
    }

    private RequirementCommandResult Result(Guid projectId, Guid requirementId, long version, bool replayed, int? affectedTaskCount = null) =>
        new(projectId, requirementId, version, Etag(requirementId, version),
            (urls?.Origin ?? "") + $"/tasks/{projectId:D}/requirements/{requirementId:D}", replayed, affectedTaskCount);

    private async Task<Dictionary<Guid, string[]>> LoadTaskTagsMapAsync(Guid[] taskIds, CancellationToken ct)
    {
        if (taskIds.Length == 0)
            return [];
        var rows = await db.TaskTags.AsNoTracking()
            .Where(t => taskIds.Contains(t.TaskId))
            .OrderBy(t => t.TaskId).ThenBy(t => t.SortOrder).ThenBy(t => t.TagKey)
            .Select(t => new { t.TaskId, t.Tag })
            .ToListAsync(ct);
        return rows
            .GroupBy(r => r.TaskId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Tag).ToArray());
    }

    internal static Guid DeriveChildRequestId(Guid parentRequestId, Guid taskId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"req-link:{parentRequestId:N}:{taskId:N}"));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
