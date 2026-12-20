using System.Data;
using System.Globalization;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.AgentInstructions;

public sealed class AgentRuleTemplateService(CairnDbContext db, TimeProvider clock)
{
    public Task<bool> CanManageTemplatesAsync(Guid actor, CancellationToken ct) =>
        db.Owners.AnyAsync(owner => owner.Id == actor, ct);

    public async Task<AgentRuleTemplatePage> ListAsync(Guid actor, string? resourceKind, string? category, string? search,
        bool includeDisabled, bool includeDeletedBuiltIns, bool includeContent, int page, int pageSize, CancellationToken ct)
    {
        if (resourceKind is not null && !AgentResourceKind.IsTemplateKind(resourceKind)) throw Invalid("resourceKind");
        if (page is < 1 or > 100_000) throw Invalid("page");
        if (pageSize < 1 || pageSize > (includeContent ? 50 : 100)) throw Invalid("pageSize");
        if (category?.Length > 60 || category?.Contains('\0') == true) throw Invalid("category");
        if (search?.Length > 120 || search?.Contains('\0') == true) throw Invalid("q");

        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await RequireActiveAsync(actor, ct);
        var canManage = await CanManageTemplatesAsync(actor, ct);
        if (!canManage && (includeDisabled || includeDeletedBuiltIns)) throw Forbidden();
        var available = db.AgentRuleTemplates.AsNoTracking();
        if (resourceKind is not null) available = available.Where(item => item.ResourceKind == resourceKind);
        if (!string.IsNullOrWhiteSpace(category))
        {
            var normalized = category.Trim();
            available = available.Where(item => item.Category == normalized);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            available = available.Where(item => EF.Functions.ILike(item.Name, pattern, "\\")
                || EF.Functions.ILike(item.Description, pattern, "\\"));
        }

        var active = available.Where(item => item.DeletedAt == null && (includeDisabled || item.IsEnabled));
        var total = await active.CountAsync(ct);
        var items = await Project(active.OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ThenBy(item => item.Id)
            .Skip((page - 1) * pageSize).Take(pageSize), includeContent).ToArrayAsync(ct);
        for (var i = 0; i < items.Length; i++) items[i] = WithCatalogFields(items[i]);

        DeletedBuiltInTemplate[]? deleted = null;
        if (includeDeletedBuiltIns)
        {
            var tombstones = await available.Where(item => item.IsBuiltIn && item.DeletedAt != null)
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name)
                .Select(item => new { item.Id, item.TemplateKey, item.ResourceKind, item.Category, item.Name,
                    item.Description, item.BaselineVersion, item.Version, item.DeletedAt }).ToArrayAsync(ct);
            deleted = tombstones.Select(item => new DeletedBuiltInTemplate(item.Id, item.TemplateKey!, item.ResourceKind,
                item.Category, item.Name, item.Description, item.BaselineVersion!.Value, item.Version, Tag(item.Id, item.Version),
                item.DeletedAt!.Value)).ToArray();
        }
        return new(items, total, page, pageSize, canManage, deleted);
    }

    public async Task<AgentRuleTemplateView> GetAsync(Guid actor, Guid? id, string? key, CancellationToken ct)
    {
        if (id is null && string.IsNullOrEmpty(key)) throw Invalid("templateId");
        if (key is not null && !ValidKey(key)) throw Missing();
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await RequireActiveAsync(actor, ct);
        var canManage = await CanManageTemplatesAsync(actor, ct);
        var query = db.AgentRuleTemplates.AsNoTracking().Where(item => item.DeletedAt == null
            && (canManage || item.IsEnabled) && (id != null ? item.Id == id : item.TemplateKey == key));
        var item = await Project(query, includeContent: true).SingleOrDefaultAsync(ct);
        return item is null ? throw Missing() : WithCatalogFields(item);
    }

    public Task<AgentRuleTemplateView> CreateAsync(Guid actor, AgentRuleTemplateInput input, CancellationToken ct) =>
        WriteAsync(actor, async token =>
        {
            var fields = Validate(input, complete: false);
            var now = clock.GetUtcNow();
            var row = new AgentRuleTemplate { CreatedByUserId = actor, CreatedAt = now };
            Apply(row, fields, actor, now);
            await db.AgentRuleTemplates.AddAsync(row, token);
            return row;
        }, ct);

    public Task<AgentRuleTemplateView> UpdateAsync(Guid actor, Guid id, string? ifMatch, AgentRuleTemplateInput input,
        CancellationToken ct) => ChangeAsync(actor, id, null, ifMatch, Change.Update, input, ct);

    public Task<AgentRuleTemplateView> DeleteAsync(Guid actor, Guid id, string? ifMatch, CancellationToken ct) =>
        ChangeAsync(actor, id, null, ifMatch, Change.Delete, null, ct);

    public Task<AgentRuleTemplateView> ResetAsync(Guid actor, Guid id, string? ifMatch, CancellationToken ct) =>
        ChangeAsync(actor, id, null, ifMatch, Change.Reset, null, ct);

    public Task<AgentRuleTemplateView> RestoreAsync(Guid actor, string key, string? ifMatch, CancellationToken ct) =>
        ChangeAsync(actor, null, key, ifMatch, Change.Restore, null, ct);

    private Task<AgentRuleTemplateView> ChangeAsync(Guid actor, Guid? id, string? key, string? ifMatch, Change action,
        AgentRuleTemplateInput? input, CancellationToken ct) => WriteAsync(actor, async token =>
    {
        if (id is null && !ValidKey(key)) throw Missing();
        var row = await db.AgentRuleTemplates.SingleOrDefaultAsync(item => id != null ? item.Id == id : item.TemplateKey == key,
            token) ?? throw Missing();
        var expected = ParseTag(row.Id, ifMatch);
        if (action == Change.Reset && row.DeletedAt != null) throw new TrackingException(409, "template_deleted");
        if (action == Change.Restore && row.DeletedAt == null) throw new TrackingException(409, "template_already_active");
        if (row.Version != expected || (row.DeletedAt != null && action is Change.Update or Change.Delete))
            throw Conflict(row.Id, row.Version);

        var now = clock.GetUtcNow();
        switch (action)
        {
            case Change.Delete:
                row.DeletedAt = now;
                break;
            case Change.Update:
                var fields = Validate(input!, complete: true);
                if (row.IsBuiltIn && row.ResourceKind != fields.ResourceKind)
                    throw new TrackingException(422, "immutable_built_in_field", "resourceKind");
                Apply(row, fields, actor, now);
                if (row.IsBuiltIn && row.TemplateKey is { } keyValue && BuiltInAgentRuleTemplates.All.TryGetValue(keyValue, out var reference))
                    row.IsCustomized = fields != BaselineFields(reference);
                break;
            case Change.Reset:
            case Change.Restore:
                if (row.TemplateKey is null || !BuiltInAgentRuleTemplates.All.TryGetValue(row.TemplateKey, out var baseline))
                    throw new TrackingException(422, "not_built_in");
                Apply(row, BaselineFields(baseline), actor, now);
                row.DeletedAt = null;
                row.BaselineVersion = baseline.Version;
                row.IsCustomized = false;
                break;
        }
        row.UpdatedByUserId = actor;
        row.UpdatedAt = now;
        row.Version++;
        return row;
    }, ct);

    private async Task<AgentRuleTemplateView> WriteAsync(Guid actor, Func<CancellationToken, Task<AgentRuleTemplate>> mutation,
        CancellationToken ct)
    {
        try
        {
            return await SerializableRetry.ExecuteAsync(db, async (transaction, token) =>
            {
                if (!await CanManageTemplatesAsync(actor, token)) throw Forbidden();
                var row = await mutation(token);
                await db.SaveChangesAsync(token);
                var view = await Project(db.AgentRuleTemplates.AsNoTracking().Where(item => item.Id == row.Id), includeContent: true)
                    .SingleAsync(token);
                await transaction.CommitAsync(token);
                return WithCatalogFields(view);
            }, ct);
        }
        catch (DbUpdateException failure) when (failure.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_agent_rule_templates_kind_name" })
        {
            db.ChangeTracker.Clear();
            throw new TrackingException(409, "template_name_in_use");
        }
        catch (DbUpdateConcurrencyException failure)
        {
            var id = ((AgentRuleTemplate)failure.Entries.Single().Entity).Id;
            db.ChangeTracker.Clear();
            if (!await CanManageTemplatesAsync(actor, ct)) throw Forbidden();
            var version = await db.AgentRuleTemplates.Where(item => item.Id == id).Select(item => item.Version).SingleAsync(ct);
            throw Conflict(id, version);
        }
        catch (Exception failure) when (SerializableRetry.IsSerializationFailure(failure))
        {
            throw new TrackingException(503, "temporarily_unavailable");
        }
    }

    private async Task RequireActiveAsync(Guid actor, CancellationToken ct)
    {
        if (!await db.IsOwnerAsync(actor, ct)) throw Forbidden();
    }

    private IQueryable<AgentRuleTemplateView> Project(IQueryable<AgentRuleTemplate> query, bool includeContent)
    {
        var people = db.Owners.WithDisplayNames();
        return query.Select(item => new AgentRuleTemplateView(item.Id, item.TemplateKey, item.IsBuiltIn, item.BaselineVersion,
            false, item.IsCustomized, item.ResourceKind, item.Category, item.Name, item.Description, item.SortOrder,
            item.IsEnabled, item.Version, "", item.UpdatedAt,
            people.Where(person => person.Id == item.UpdatedByUserId).Select(person => person.DisplayName).FirstOrDefault(),
            includeContent ? item.Content : null));
    }

    private static AgentRuleTemplateView WithCatalogFields(AgentRuleTemplateView template) => template with
    {
        Etag = Tag(template.Id, template.Version),
        HasBaselineUpdate = template.TemplateKey is { } key && BuiltInAgentRuleTemplates.All.TryGetValue(key, out var baseline)
            && template.BaselineVersion < baseline.Version
    };

    private static Fields Validate(AgentRuleTemplateInput input, bool complete)
    {
        if (!AgentResourceKind.IsTemplateKind(input.ResourceKind)) throw Invalid("resourceKind");
        var name = input.Name?.Trim();
        var category = input.Category?.Trim();
        var description = input.Description?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl)) throw Invalid("name");
        if (string.IsNullOrWhiteSpace(category) || category.Length > 60 || category.Any(char.IsControl)) throw Invalid("category");
        if (description.Length > 500 || description.Contains('\0') || complete && input.Description is null)
            throw Invalid("description");
        if (complete && input.SortOrder is null) throw Invalid("sortOrder");
        if (complete && input.IsEnabled is null) throw Invalid("isEnabled");
        var content = AgentInstructionTextValidator.Validate(input.Content, allowEmpty: false);
        return new(input.ResourceKind!, category, name, description, content, input.SortOrder ?? 100, input.IsEnabled ?? true);
    }

    private static void Apply(AgentRuleTemplate row, Fields fields, Guid actor, DateTimeOffset now)
    {
        row.ResourceKind = fields.ResourceKind;
        row.Category = fields.Category;
        row.Name = fields.Name;
        row.NormalizedName = fields.Name.ToUpperInvariant();
        row.Description = fields.Description;
        row.Content = fields.Content;
        row.SortOrder = fields.SortOrder;
        row.IsEnabled = fields.IsEnabled;
        row.UpdatedAt = now;
        row.UpdatedByUserId = actor;
    }

    private static Fields BaselineFields(BuiltInAgentRuleTemplates.Baseline baseline) =>
        new(baseline.ResourceKind, baseline.Category, baseline.Name, baseline.Description, baseline.Content, baseline.SortOrder, true);

    private static bool ValidKey(string? key) => key is { Length: > 0 and <= 64 }
        && key.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static string Tag(Guid id, long version) => FormattableString.Invariant($"\"art-{id:D}-{version}\"");

    private static long ParseTag(Guid id, string? input)
    {
        if (string.IsNullOrEmpty(input)) throw new TrackingException(428, "if_match_required", "ifMatch");
        var prefix = $"\"art-{id:D}-";
        if (!input.StartsWith(prefix, StringComparison.Ordinal) || !input.EndsWith('"')
            || input.Length <= prefix.Length + 1
            || !long.TryParse(input.AsSpan(prefix.Length, input.Length - prefix.Length - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var version) || input != Tag(id, version) || version <= 0)
            throw new TrackingException(400, "invalid_if_match", "ifMatch");
        return version;
    }

    private static TrackingException Invalid(string field) => new(422, "validation_error", field);
    private static TrackingException Forbidden() => new(403, "forbidden");
    private static TrackingException Missing() => new(404, "not_found");
    private static TrackingException Conflict(Guid id, long current) =>
        new(412, "version_conflict", details: new AgentInstructionConflict(current, Tag(id, current)));

    private enum Change { Update, Delete, Reset, Restore }
    private sealed record Fields(string ResourceKind, string Category, string Name, string Description, string Content,
        int SortOrder, bool IsEnabled);
}
