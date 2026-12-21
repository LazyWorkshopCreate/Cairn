using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record AdminProjectWorkflowView(
    Guid ProjectId,
    string ProjectName,
    string Mode,
    string? PresetKey,
    string SourceKind,
    Guid? SourceProjectId,
    string? SourceProjectName,
    long Version,
    string Etag,
    WorkflowDefinition EffectiveDefinition,
    int InheritingDescendantCount);

public sealed record WorkflowTaskConflict(string Status, int TaskCount, Guid[] SampleTaskIds);


public sealed record WorkflowPlannedMigration(string FromStatus, string ToStatus, int TaskCount);

public sealed record WorkflowValidationResult(
    bool Valid,
    string[] GraphErrors,
    int AffectedProjectCount,
    WorkflowTaskConflict[] TaskConflicts,
    WorkflowPlannedMigration[] PlannedMigrations,
    WorkflowDefinition? TargetDefinition);

public sealed record SetProjectWorkflowRequest(
    Guid ClientRequestId,
    string Mode,
    string? PresetKey = null,
    WorkflowDefinition? Definition = null,
    Dictionary<string, string>? StatusMigrationMap = null);

public sealed record ValidateProjectWorkflowRequest(
    string Mode,
    string? PresetKey = null,
    WorkflowDefinition? Definition = null,
    Dictionary<string, string>? StatusMigrationMap = null);

public sealed record TransitionDenyInput(string From, string To);

public sealed record PatchProjectWorkflowTransitionsRequest(
    Guid ClientRequestId,
    WorkflowTransitionDefinition[]? Allow = null,
    TransitionDenyInput[]? Deny = null);

public sealed class ProjectWorkflowService(
    CairnDbContext db,
    ProjectWorkflowResolver resolver,
    TimeProvider clock,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    public async Task<AdminProjectWorkflowView> GetAsync(Guid projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == projectId && p.ArchivedAt == null, ct)
            ?? throw new TrackingException(404, "not_found");

        var effective = await resolver.ResolveAsync(projectId, ct);
        var affected = await GetAffectedProjectIdsAsync(projectId, ct);
        var inheritingDescendants = affected.Count(id => id != projectId);

        return new AdminProjectWorkflowView(
            project.Id,
            project.Name,
            effective.Mode,
            effective.PresetKey,
            effective.SourceKind,
            effective.SourceProjectId,
            effective.SourceProjectName,
            effective.Version,
            effective.Etag,
            effective.Definition,
            inheritingDescendants);
    }

    public async Task<WorkflowValidationResult> ValidateAsync(
        Guid projectId, ValidateProjectWorkflowRequest request, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new TrackingException(404, "not_found");
        if (project.ArchivedAt is not null)
            throw new TrackingException(409, "project_archived", "projectId");

        var (targetDef, _, graphErrors) = await ResolveTargetDefinitionAsync(
            project, request.Mode, request.PresetKey, request.Definition, ct);
        if (targetDef is null)
        {
            return new WorkflowValidationResult(false, graphErrors, 0, [], [], null);
        }

        var migrationMap = NormalizeMigrationMap(request.StatusMigrationMap, targetDef, out var mapErrors);
        var affectedIds = await GetAffectedProjectIdsAsync(projectId, ct);
        var (taskConflicts, plannedMigrations) = await InspectTaskConflictsAsync(affectedIds, targetDef, migrationMap, ct);

        var valid = graphErrors.Length == 0 && mapErrors.Length == 0 && taskConflicts.Length == 0;
        return new WorkflowValidationResult(
            valid,
            [.. graphErrors, .. mapErrors],
            affectedIds.Length,
            taskConflicts,
            plannedMigrations,
            targetDef);
    }

    public Task<AutomationCommandResult> SetAsync(
        RequestSourceAttribution actor, Guid projectId, string? ifMatch, SetProjectWorkflowRequest request, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            if (request.ClientRequestId == Guid.Empty)
                throw new TrackingException(422, "validation_error", "clientRequestId");
            if (string.IsNullOrWhiteSpace(ifMatch))
                throw new TrackingException(428, "if_match_required", "ifMatch");

            var mode = NormalizeMode(request.Mode);
            var hash = TrackingWrite.IntentHash("project_workflow.set", projectId, new
            {
                mode,
                presetKey = request.PresetKey?.Trim(),
                request.Definition,
                migration = request.StatusMigrationMap?.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToArray()
            });
            if (await AutomationCommandReceipts.TryReplayAsync(
                db, actor.ActorId, request.ClientRequestId, "project_workflow.set", projectId, hash, token) is { } replayed)
            {
                return replayed;
            }

            var project = await db.Projects.AsNoTracking()
                .SingleOrDefaultAsync(p => p.Id == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            if (project.ArchivedAt is not null)
                throw new TrackingException(409, "project_archived", "projectId");

            var existingRow = await db.ProjectWorkflows.SingleOrDefaultAsync(w => w.ProjectId == projectId, token);
            var currentVersion = existingRow?.Version ?? 0;
            if (ifMatch != ProjectWorkflowResolver.Etag(projectId, currentVersion))
                throw new TrackingException(412, "version_conflict", "ifMatch");

            var (targetDef, normalizedPresetKey, graphErrors) = await ResolveTargetDefinitionAsync(
                project, mode, request.PresetKey, request.Definition, token);
            if (targetDef is null)
                throw new TrackingException(422, "invalid_workflow", "definition", "Workflow definition is invalid.", new { errors = graphErrors });

            var migrationMap = NormalizeMigrationMap(request.StatusMigrationMap, targetDef, out var mapErrors);
            if (mapErrors.Length > 0)
                throw new TrackingException(422, "invalid_migration_map", "statusMigrationMap", mapErrors[0], new { errors = mapErrors });

            var affectedIds = await GetAffectedProjectIdsAsync(projectId, token);
            var (taskConflicts, _) = await InspectTaskConflictsAsync(affectedIds, targetDef, migrationMap, token);
            if (taskConflicts.Length > 0)
            {
                throw new TrackingException(409, "workflow_status_in_use", "definition",
                    "Existing tasks use statuses removed by this workflow. Provide statusMigrationMap to migrate them.",
                    new { conflicts = taskConflicts });
            }

            var now = clock.GetUtcNow();
            var migratedTaskCount = await ApplyTaskMigrationsAsync(affectedIds, targetDef, migrationMap, actor, now, token);

            var nextVersion = currentVersion + 1;
            var definitionJson = mode == "custom"
                ? JsonSerializer.Serialize(targetDef, JsonSerializerOptions.Web)
                : null;
            if (existingRow is null)
            {
                db.ProjectWorkflows.Add(new ProjectWorkflow
                {
                    ProjectId = projectId,
                    Mode = mode,
                    PresetKey = mode == "custom" ? normalizedPresetKey : null,
                    DefinitionJson = definitionJson,
                    Version = nextVersion,
                    UpdatedBy = actor.ActorId,
                    UpdatedAt = now
                });
            }
            else
            {
                existingRow.Mode = mode;
                existingRow.PresetKey = mode == "custom" ? normalizedPresetKey : null;
                existingRow.DefinitionJson = definitionJson;
                existingRow.Version = nextVersion;
                existingRow.UpdatedBy = actor.ActorId;
                existingRow.UpdatedAt = now;
            }

            await db.SaveChangesAsync(token);
            var view = await GetAsync(projectId, token);
            var payload = new
            {
                workflow = view,
                migratedTaskCount,
                etag = view.Etag
            };
            return AutomationCommandReceipts.Record(
                db, actor.ActorId, request.ClientRequestId, "project_workflow.set", projectId, hash, 200, payload, now, view.Etag);
        }, ct);

    public Task<AutomationCommandResult> PatchTransitionsAsync(
        RequestSourceAttribution actor, Guid projectId, string? ifMatch, PatchProjectWorkflowTransitionsRequest request, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            if (request.ClientRequestId == Guid.Empty)
                throw new TrackingException(422, "validation_error", "clientRequestId");
            if (string.IsNullOrWhiteSpace(ifMatch))
                throw new TrackingException(428, "if_match_required", "ifMatch");

            var allow = request.Allow ?? [];
            var deny = request.Deny ?? [];
            if (allow.Length == 0 && deny.Length == 0)
                throw new TrackingException(422, "no_changes");

            var hash = TrackingWrite.IntentHash("project_workflow.patch_transitions", projectId, new { allow, deny });
            if (await AutomationCommandReceipts.TryReplayAsync(
                db, actor.ActorId, request.ClientRequestId, "project_workflow.patch_transitions", projectId, hash, token) is { } replayed)
            {
                return replayed;
            }

            var project = await db.Projects.AsNoTracking()
                .SingleOrDefaultAsync(p => p.Id == projectId, token)
                ?? throw new TrackingException(404, "not_found");
            if (project.ArchivedAt is not null)
                throw new TrackingException(409, "project_archived", "projectId");

            var existingRow = await db.ProjectWorkflows.SingleOrDefaultAsync(w => w.ProjectId == projectId, token);
            var currentVersion = existingRow?.Version ?? 0;
            if (ifMatch != ProjectWorkflowResolver.Etag(projectId, currentVersion))
                throw new TrackingException(412, "version_conflict", "ifMatch");

            var currentEffective = await resolver.ResolveAsync(projectId, token);
            var edges = currentEffective.Definition.Transitions
                .ToDictionary(t => (t.From, t.To));

            foreach (var d in deny)
            {
                edges.Remove((d.From?.Trim() ?? string.Empty, d.To?.Trim() ?? string.Empty));
            }
            foreach (var a in allow)
            {
                var key = (a.From?.Trim() ?? string.Empty, a.To?.Trim() ?? string.Empty);
                edges[key] = a;
            }

            var candidate = currentEffective.Definition with { Transitions = edges.Values.ToArray() };
            var validated = ProjectWorkflowValidator.ValidateOrThrow(candidate);

            var now = clock.GetUtcNow();
            var nextVersion = currentVersion + 1;
            var json = JsonSerializer.Serialize(validated, JsonSerializerOptions.Web);
            if (existingRow is null)
            {
                db.ProjectWorkflows.Add(new ProjectWorkflow
                {
                    ProjectId = projectId,
                    Mode = "custom",
                    PresetKey = null,
                    DefinitionJson = json,
                    Version = nextVersion,
                    UpdatedBy = actor.ActorId,
                    UpdatedAt = now
                });
            }
            else
            {
                existingRow.Mode = "custom";
                existingRow.PresetKey = null;
                existingRow.DefinitionJson = json;
                existingRow.Version = nextVersion;
                existingRow.UpdatedBy = actor.ActorId;
                existingRow.UpdatedAt = now;
            }

            await db.SaveChangesAsync(token);
            var view = await GetAsync(projectId, token);
            return AutomationCommandReceipts.Record(
                db, actor.ActorId, request.ClientRequestId, "project_workflow.patch_transitions", projectId, hash, 200, view, now, view.Etag);
        }, ct);

    private async Task<(WorkflowDefinition? Definition, string? PresetKey, string[] Errors)> ResolveTargetDefinitionAsync(
        Project project, string? rawMode, string? presetKey, WorkflowDefinition? definition, CancellationToken ct)
    {
        var mode = NormalizeMode(rawMode);
        if (mode == "inherit")
        {
            if (project.ParentId is Guid parentId)
            {
                var parentWf = await resolver.ResolveAsync(parentId, ct);
                return (parentWf.Definition, parentWf.PresetKey, []);
            }
            return (ProjectWorkflowPresets.DefaultFourState, ProjectWorkflowPresets.DefaultFourStateKey, []);
        }

        if (!string.IsNullOrWhiteSpace(presetKey) && definition is not null)
            return (null, null, ["Specify either presetKey or definition, not both."]);

        if (!string.IsNullOrWhiteSpace(presetKey))
        {
            var preset = ProjectWorkflowPresets.TryGet(presetKey);
            if (preset is null)
                return (null, null, [$"Unknown workflow preset '{presetKey}'."]);
            return (preset.Definition, preset.Key, []);
        }

        var (normalized, errors) = ProjectWorkflowValidator.ValidateAndNormalize(definition);
        return (normalized, null, errors);
    }

    private static string NormalizeMode(string? mode) => mode?.Trim() switch
    {
        "inherit" => "inherit",
        "custom" => "custom",
        _ => throw new TrackingException(422, "validation_error", "mode", "mode must be 'custom' or 'inherit'.")
    };

    private static Dictionary<string, string> NormalizeMigrationMap(
        Dictionary<string, string>? raw, WorkflowDefinition targetDef, out string[] errors)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw is null || raw.Count == 0)
        {
            errors = [];
            return result;
        }

        var errList = new List<string>();
        var targetStates = targetDef.States.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (fromRaw, toRaw) in raw)
        {
            var from = fromRaw?.Trim() ?? string.Empty;
            var to = toRaw?.Trim() ?? string.Empty;
            if (!ProjectWorkflowValidator.IsValidStatusKey(from))
                errList.Add($"Invalid source status key '{from}' in statusMigrationMap.");
            else if (targetStates.Contains(from))
                continue;
            else if (!targetStates.Contains(to))
                errList.Add($"Migration target status '{to}' for '{from}' does not exist in target workflow.");
            else
                result[from] = to;
        }
        errors = errList.ToArray();
        return result;
    }

    private async Task<Guid[]> GetAffectedProjectIdsAsync(Guid projectId, CancellationToken ct)
    {
        var subtree = await (
            from c in db.ProjectClosures.AsNoTracking()
            join p in db.Projects.AsNoTracking() on c.DescendantId equals p.Id
            where c.AncestorId == projectId && p.ArchivedAt == null
            select c.DescendantId)
            .Distinct()
            .ToArrayAsync(ct);

        var overriddenRoots = await db.ProjectWorkflows.AsNoTracking()
            .Where(w => w.Mode == "custom" && w.ProjectId != projectId && subtree.Contains(w.ProjectId))
            .Select(w => w.ProjectId)
            .ToArrayAsync(ct);

        if (overriddenRoots.Length == 0)
            return subtree;

        var excluded = await db.ProjectClosures.AsNoTracking()
            .Where(c => overriddenRoots.Contains(c.AncestorId) && subtree.Contains(c.DescendantId))
            .Select(c => c.DescendantId)
            .Distinct()
            .ToHashSetAsync(ct);

        return subtree.Where(id => !excluded.Contains(id)).ToArray();
    }

    private async Task<(WorkflowTaskConflict[] Conflicts, WorkflowPlannedMigration[] Planned)> InspectTaskConflictsAsync(
        Guid[] affectedIds, WorkflowDefinition targetDef, Dictionary<string, string> migrationMap, CancellationToken ct)
    {
        var allowedKeys = targetDef.States.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var targetCategories = targetDef.States.ToDictionary(s => s.Key, s => s.Category, StringComparer.Ordinal);
        var grouped = await db.ProjectTasks.AsNoTracking()
            .Where(t => affectedIds.Contains(t.ProjectId))
            .GroupBy(t => new { t.Status, t.StatusCategory })
            .Select(g => new { g.Key.Status, g.Key.StatusCategory, Count = g.Count() })
            .ToListAsync(ct);

        var conflicts = new List<WorkflowTaskConflict>();
        var planned = new Dictionary<(string From, string To), int>();

        foreach (var g in grouped.OrderBy(x => x.Status, StringComparer.Ordinal))
        {
            var isRemoved = !allowedKeys.Contains(g.Status);
            if (migrationMap.TryGetValue(g.Status, out var mappedTo) && mappedTo != g.Status)
            {
                AddPlanned(g.Status, mappedTo, g.Count);
                continue;
            }
            if (isRemoved)
            {
                // Return anonymous task IDs only (never titles/content) to preserve admin privacy boundary.
                var samples = await db.ProjectTasks.AsNoTracking()
                    .Where(t => affectedIds.Contains(t.ProjectId) && t.Status == g.Status)
                    .OrderBy(t => t.Id)
                    .Select(t => t.Id)
                    .Take(10)
                    .ToArrayAsync(ct);
                conflicts.Add(new(g.Status, g.Count, samples));
                continue;
            }
            if (targetCategories.TryGetValue(g.Status, out var expectedCategory)
                && !string.Equals(g.StatusCategory, expectedCategory, StringComparison.Ordinal))
            {
                // Same key, different category: the preview must count exactly what the commit recategorizes.
                AddPlanned(g.Status, g.Status, g.Count);
            }
        }

        return (conflicts.ToArray(),
            planned.Select(item => new WorkflowPlannedMigration(item.Key.From, item.Key.To, item.Value))
                .OrderBy(item => item.FromStatus, StringComparer.Ordinal)
                .ThenBy(item => item.ToStatus, StringComparer.Ordinal)
                .ToArray());

        void AddPlanned(string from, string to, int count)
        {
            var key = (from, to);
            planned[key] = planned.GetValueOrDefault(key) + count;
        }
    }

    private async Task<int> ApplyTaskMigrationsAsync(
        Guid[] affectedIds,
        WorkflowDefinition targetDef,
        Dictionary<string, string> migrationMap,
        RequestSourceAttribution actor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var statesByKey = targetDef.States.ToDictionary(s => s.Key, StringComparer.Ordinal);
        // Merge key migrations and same-key category changes into one pass. A category-only edit
        // produces an empty migrationMap, but it must still touch the same tasks the preview counted.
        var relevantStatuses = migrationMap.Keys.Concat(statesByKey.Keys).Distinct(StringComparer.Ordinal).ToArray();
        var tasks = await db.ProjectTasks
            .Where(t => affectedIds.Contains(t.ProjectId) && relevantStatuses.Contains(t.Status))
            .ToListAsync(ct);

        var migrated = 0;
        var migratedTasks = new List<ProjectTask>();

        foreach (var task in tasks)
        {
            var nextStatusKey = migrationMap.TryGetValue(task.Status, out var mapped) ? mapped : task.Status;
            if (!statesByKey.TryGetValue(nextStatusKey, out var nextState))
                continue;

            var prevStatus = task.Status;
            var prevCategory = task.StatusCategory;
            var keyChanged = !string.Equals(nextStatusKey, prevStatus, StringComparison.Ordinal);
            var categoryChanged = !string.Equals(prevCategory, nextState.Category, StringComparison.Ordinal);
            if (!keyChanged && !categoryChanged)
                continue;

            var prevClosed = WorkflowDefinition.IsClosedCategory(prevCategory);
            var nextClosed = WorkflowDefinition.IsClosedCategory(nextState.Category);
            var nextVersion = task.Version + 1;

            if (!nextClosed)
            {
                // Open target: every closure and cancellation field must be gone. Leaving a closed
                // category records the version that reopened the task.
                if (prevClosed) task.ReopenedVersion = nextVersion;
                task.ClosedAt = null;
                task.ClosedBy = null;
                task.ClosedChannel = null;
                task.CancelReason = null;
                task.CancelReasonFormat = null;
            }
            else
            {
                // Normalize by the *target* category, not by whether the task was already closed:
                // canceled -> done keeps the closed category and therefore used to leave the old
                // CancelReason behind on a completed task (SOL-R1-19).
                task.ClosedAt ??= now;
                task.ClosedBy ??= actor.ActorId;
                task.ClosedChannel ??= actor.Channel;
                if (nextState.Category == "canceled")
                {
                    task.CancelReason ??= "工作流调整自动迁移";
                    task.CancelReasonFormat ??= "markdown";
                }
                else
                {
                    task.CancelReason = null;
                    task.CancelReasonFormat = null;
                }
            }

            task.Status = nextState.Key;
            task.StatusCategory = nextState.Category;
            task.Version = nextVersion;
            task.UpdatedAt = now;

            var eventFields = new Dictionary<string, object>();
            if (keyChanged) eventFields["status"] = new { from = prevStatus, to = nextState.Key };
            if (categoryChanged) eventFields["statusCategory"] = new { from = prevCategory, to = nextState.Category };

            decimal? autoPointsDelta = null;
            if (nextState.Category == "done" && task.EstimatedPoints is decimal est)
            {
                var normalizedEst = TaskValidation.NormalizePoints(est);
                var prevSpent = TaskValidation.NormalizePoints(task.SpentPoints);
                if (normalizedEst > prevSpent)
                {
                    autoPointsDelta = TaskValidation.NormalizePoints(normalizedEst - prevSpent);
                    task.SpentPoints = normalizedEst;
                    eventFields["spentPoints"] = new { from = prevSpent, to = normalizedEst };
                }
            }

            var changesJson = JsonSerializer.Serialize(new
            {
                fields = eventFields,
                addedReferenceIds = Array.Empty<Guid>(),
                removedReferenceIds = Array.Empty<Guid>(),
                addedAttachmentIds = Array.Empty<Guid>(),
                removedAttachmentIds = Array.Empty<Guid>(),
                eventAttachmentIds = Array.Empty<Guid>()
            }, JsonSerializerOptions.Web);

            var note = keyChanged
                ? $"工作流调整迁移状态：{prevStatus} -> {nextState.Key}"
                : $"工作流调整迁移类别：{prevCategory} -> {nextState.Category}";
            db.ProjectTaskEvents.Add(new ProjectTaskEvent
            {
                TaskId = task.Id,
                ProjectId = task.ProjectId,
                Version = nextVersion,
                ClientRequestId = Guid.NewGuid(),
                ActorId = actor.ActorId,
                Channel = actor.Channel,
                ClientId = actor.ClientId,
                At = now,
                Kind = "workflow_migrated",
                Note = note,
                NoteFormat = "markdown",
                NotePlainSummary = note,
                PointsDelta = autoPointsDelta,
                IntentHash = TrackingWrite.IntentHash("workflow_migrated", task.Id,
                    new { prevStatus, prevCategory, nextStatusKey, nextState.Category, nextVersion }),
                FirstStatusCode = 200,
                Changes = changesJson
            });
            migratedTasks.Add(task);
            migrated++;
        }

        if (migratedTasks.Count > 0)
        {
            var ids = migratedTasks.Select(t => t.Id).ToArray();
            var tagsByTask = (await db.TaskTags.AsNoTracking()
                .Where(t => ids.Contains(t.TaskId))
                .OrderBy(t => t.TaskId).ThenBy(t => t.SortOrder).ThenBy(t => t.TagKey)
                .Select(t => new { t.TaskId, t.Tag })
                .ToListAsync(ct))
                .GroupBy(x => x.TaskId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Tag).ToArray());
            foreach (var task in migratedTasks)
                await SearchDocs.UpsertTaskAsync(task, tagsByTask.GetValueOrDefault(task.Id, []), ct: ct);
        }

        return migrated;
    }
}
