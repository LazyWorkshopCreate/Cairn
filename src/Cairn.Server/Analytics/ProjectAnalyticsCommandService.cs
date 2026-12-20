using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Analytics;

public sealed class ProjectAnalyticsCommandService(CairnDbContext db, AnalyticsScopeService scopes, TimeProvider clock, CanonicalUrlBuilder urls)
{
    public Task<AnalyticsWriteReceipt> CreateAsync(string scope, AnalyticsDefinitionKind kind,
        RequestSourceAttribution actor, JsonElement body, CancellationToken ct) =>
        WriteAsync(scope, kind, "create", null, actor, null, body, null, ct);

    public Task<AnalyticsWriteReceipt> CreateFromTemplateAsync(string scope, AnalyticsDefinitionKind kind,
        RequestSourceAttribution actor, JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new TrackingException(400, "invalid_request");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in body.EnumerateObject())
        {
            if (prop.Name is not ("clientRequestId" or "templateKey" or "name") || !seen.Add(prop.Name))
                throw new TrackingException(400, "invalid_request", prop.Name);
        }
        if (!body.TryGetProperty("clientRequestId", out var reqProp) || reqProp.ValueKind != JsonValueKind.String)
            throw new TrackingException(422, "validation_error", "clientRequestId");
        var clientRequestId = reqProp.GetString()!;
        if (!body.TryGetProperty("templateKey", out var keyProp) || keyProp.ValueKind != JsonValueKind.String)
            throw new TrackingException(422, "validation_error", "templateKey");
        var templateKey = keyProp.GetString()!;

        string? customName = null;
        if (body.TryGetProperty("name", out var nameProp) && nameProp.ValueKind != JsonValueKind.Null)
        {
            if (nameProp.ValueKind != JsonValueKind.String)
                throw new TrackingException(422, "validation_error", "name");
            var trimmed = nameProp.GetString()!.Trim();
            if (trimmed.Length > 0) customName = trimmed;
        }

        JsonElement materialized;
        if (kind == AnalyticsDefinitionKind.Report)
        {
            var template = AnalyticsTemplates.RequireReport(templateKey);
            materialized = JsonSerializer.SerializeToElement(new
            {
                clientRequestId,
                name = customName ?? template.Name,
                spec = template.ParsedSpec.Canonical
            });
        }
        else
        {
            var template = AnalyticsTemplates.RequireDashboard(templateKey);
            var cards = template.Cards.Select((card, idx) =>
            {
                var rep = AnalyticsTemplates.RequireReport(card.ReportTemplateKey);
                return new
                {
                    clientKey = $"tpl-{idx}-{card.ReportTemplateKey}",
                    title = card.Title ?? rep.Name,
                    newReport = new
                    {
                        name = rep.Name,
                        spec = rep.ParsedSpec.Canonical
                    }
                };
            }).ToArray();
            materialized = JsonSerializer.SerializeToElement(new
            {
                clientRequestId,
                name = customName ?? template.Name,
                cards
            });
        }

        return CreateAsync(scope, kind, actor, materialized, ct);
    }

    public Task<AnalyticsWriteReceipt> UpdateAsync(string scope, AnalyticsDefinitionKind kind, Guid id,
        RequestSourceAttribution actor, string? ifMatch, JsonElement body, CancellationToken ct) =>
        WriteAsync(scope, kind, "update", id, actor, ifMatch, body, null, ct);

    public Task<AnalyticsWriteReceipt> DeleteAsync(string scope, AnalyticsDefinitionKind kind, Guid id,
        RequestSourceAttribution actor, string? ifMatch, Guid? clientRequestId, CancellationToken ct) =>
        WriteAsync(scope, kind, "delete", id, actor, ifMatch, null, clientRequestId, ct);

    private Task<AnalyticsWriteReceipt> WriteAsync(string scope, AnalyticsDefinitionKind kind, string verb,
        Guid? target, RequestSourceAttribution actor, string? ifMatch, JsonElement? payload, Guid? deleteKey, CancellationToken ct) =>
        TrackingWrite.ExecuteAsync(db, async token =>
        {
            var resolved = await scopes.ResolveAsync(scope, actor.ActorId, true, token);
            var creating = verb == "create";
            if (!creating && string.IsNullOrWhiteSpace(ifMatch)) throw new TrackingException(428, "if_match_required", "ifMatch");
            var command = payload is JsonElement body ? AnalyticsDefinitionInput.Parse(kind, body, creating) : null;
            var requestId = command?.RequestId ?? deleteKey;
            if (requestId == null || requestId == Guid.Empty)
                throw new TrackingException(400, "invalid_request", "clientRequestId");
            var operation = $"{(kind == AnalyticsDefinitionKind.Report ? "report" : "dashboard")}_{verb}";
            var hash = TrackingWrite.IntentHash(operation, target ?? Guid.Empty,
                new { name = command?.Name, spec = command?.Spec, cards = command?.Cards });
            var receipt = await db.AnalyticsCommands.AsNoTracking().SingleOrDefaultAsync(c =>
                c.ScopeKey == resolved.Key && c.ActorId == actor.ActorId && c.ClientRequestId == requestId, token);
            if (receipt != null)
            {
                if (receipt.IntentHash != hash) throw new TrackingException(409, "request_id_reused", "clientRequestId");
                return Receipt(resolved, kind, receipt, replayed: true);
            }

            var now = clock.GetUtcNow();
            AnalyticsDefinition definition;
            if (creating)
            {
                definition = kind == AnalyticsDefinitionKind.Report ? new AnalyticsReport() : new AnalyticsDashboard();
                Initialize(definition, resolved, actor, now);
                db.Add(definition);
            }
            else
            {
                definition = await LockDefinitionAsync(kind, resolved.Key, target!.Value, token);
                if (ifMatch != AnalyticsDefinitionService.Tag(kind, definition.Id, definition.Version))
                    throw new TrackingException(412, "version_conflict", "ifMatch");
            }
            string? cardSnapshot = null;
            if (command != null)
            {
                definition.Name = command.Name;
                if (!creating) definition.Version++;
                definition.UpdatedAt = now;
                definition.UpdatedBy = actor.ActorId;
                definition.UpdatedChannel = actor.Channel;
                definition.ClientId = actor.ClientId;
                if (definition is AnalyticsReport report)
                    report.SpecJson = command.Spec!.Value.GetRawText();
                else
                    cardSnapshot = await ApplyCardsAsync(resolved, definition.Id, command.Cards!, actor, now, token);
            }
            else
            {
                if (kind == AnalyticsDefinitionKind.Report)
                {
                    var dashboards = await db.AnalyticsDashboards.AsNoTracking().Where(d => d.ScopeKey == resolved.Key
                        && db.AnalyticsDashboardCards.Any(c => c.DashboardId == d.Id && c.ReportId == definition.Id))
                        .OrderBy(d => d.Name).ThenBy(d => d.Id).Select(d => new { id = d.Id, name = d.Name }).ToListAsync(token);
                    if (dashboards.Count > 0)
                        throw new TrackingException(409, "report_in_use", "reportId", details: new { referencingDashboards = dashboards });
                }
                db.Remove(definition);
            }
            receipt = new AnalyticsCommand
            {
                ScopeKey = resolved.Key, ActorId = actor.ActorId, ClientRequestId = requestId.Value,
                Operation = operation, TargetId = definition.Id, IntentHash = hash,
                FirstStatusCode = (short)(creating ? 201 : 200),
                AppliedVersion = command != null ? definition.Version : null,
                InlineReportsJson = cardSnapshot
            };
            db.AnalyticsCommands.Add(receipt);
            return Receipt(resolved, kind, receipt, replayed: false);
        }, ct);

    private async Task<AnalyticsDefinition> LockDefinitionAsync(AnalyticsDefinitionKind kind, string key, Guid id, CancellationToken ct)
    {
        if (kind == AnalyticsDefinitionKind.Report)
            return await db.AnalyticsReports.FromSql($"""
                SELECT * FROM analytics_reports WHERE "ScopeKey" = {key} AND "Id" = {id} FOR UPDATE
                """).SingleOrDefaultAsync(ct) ?? throw Missing();
        return await db.AnalyticsDashboards.FromSql($"""
            SELECT * FROM analytics_dashboards WHERE "ScopeKey" = {key} AND "Id" = {id} FOR UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw Missing();
    }

    private async Task<string> ApplyCardsAsync(AnalyticsScope scope, Guid dashboardId, CardInput[] cards,
        RequestSourceAttribution actor, DateTimeOffset now, CancellationToken ct)
    {
        var old = await db.AnalyticsDashboardCards.Where(c => c.ScopeKey == scope.Key && c.DashboardId == dashboardId)
            .ToDictionaryAsync(c => c.CardId, ct);
        if (cards.Any(c => c.CardId is Guid id && !old.ContainsKey(id)))
            throw new TrackingException(422, "validation_error", "cardId");
        var ids = cards.Where(c => c.ReportId.HasValue).Select(c => c.ReportId!.Value).Distinct().ToArray();
        if (ids.Length > 0)
        {
            // Coordinate an attachment with report deletion. Lock referenced reports in deterministic order.
            var visible = await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM analytics_reports WHERE "ScopeKey" = {scope.Key}
                    AND "Id" = ANY({ids}) ORDER BY "Id" FOR KEY SHARE
                """).ToListAsync(ct);
            if (visible.Count != ids.Length) throw new TrackingException(404, "not_found", "reportId");
        }

        var created = new List<AnalyticsInlineReport>();
        var views = new List<AnalyticsCardView>(cards.Length);
        for (var index = 0; index < cards.Length; index++)
        {
            var input = cards[index];
            Guid reportId;
            if (input.NewReport is { } inline)
            {
                var report = new AnalyticsReport { Name = inline.Name, SpecJson = inline.Spec.GetRawText() };
                Initialize(report, scope, actor, now);
                db.AnalyticsReports.Add(report);
                reportId = report.Id;
                created.Add(new(input.ClientKey!, reportId));
            }
            else reportId = input.ReportId!.Value;

            AnalyticsDashboardCard card;
            if (input.CardId is Guid id)
            {
                card = old[id];
                old.Remove(id);
            }
            else
            {
                card = new AnalyticsDashboardCard { DashboardId = dashboardId, ScopeKey = scope.Key };
                db.AnalyticsDashboardCards.Add(card);
            }
            card.ReportId = reportId;
            card.Title = input.Title;
            card.Position = index;
            views.Add(new(card.CardId, index, card.Title, reportId));
        }
        db.AnalyticsDashboardCards.RemoveRange(old.Values);
        return JsonSerializer.Serialize(new CardReceipt(views.ToArray(), created.ToArray()), JsonSerializerOptions.Web);
    }

    private static void Initialize(AnalyticsDefinition item, AnalyticsScope scope, RequestSourceAttribution actor, DateTimeOffset now)
    {
        item.ScopeKey = scope.Key;
        item.ScopeKind = scope.ProjectId.HasValue ? "project" : "personal_root";
        item.ProjectId = scope.ProjectId;
        item.OwnerUserId = scope.ProjectId.HasValue ? null : actor.ActorId;
        item.CreatedBy = item.UpdatedBy = actor.ActorId;
        item.CreatedAt = item.UpdatedAt = now;
        item.CreatedChannel = item.UpdatedChannel = actor.Channel;
        item.ClientId = actor.ClientId;
    }

    private sealed record CardReceipt(AnalyticsCardView[] Cards, AnalyticsInlineReport[] CreatedReports);

    private AnalyticsWriteReceipt Receipt(AnalyticsScope scope, AnalyticsDefinitionKind kind, AnalyticsCommand receipt, bool replayed)
    {
        var id = receipt.TargetId;
        var result = new Dictionary<string, object?> { [kind == AnalyticsDefinitionKind.Report ? "reportId" : "dashboardId"] = id };
        if (receipt.AppliedVersion is long version)
        {
            result["appliedVersion"] = version;
            result["ifMatch"] = AnalyticsDefinitionService.Tag(kind, id, version);
            result["webUrl"] = urls.Build(AnalyticsDefinitionService.Path(scope, kind, id));
        }
        else result["deleted"] = true;
        if (receipt.InlineReportsJson != null)
        {
            var snapshot = JsonSerializer.Deserialize<CardReceipt>(receipt.InlineReportsJson, JsonSerializerOptions.Web)!;
            result["cards"] = snapshot.Cards;
            result["createdReports"] = snapshot.CreatedReports;
        }
        return new(replayed ? 200 : receipt.FirstStatusCode, JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web));
    }

    private static TrackingException Missing() => new(404, "not_found");
}
