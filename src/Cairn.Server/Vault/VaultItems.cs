using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed record VaultQuery(int Page, int PageSize, string? State, int? Target = null)
{
    internal static VaultQuery From(IQueryCollection query)
    {
        int Number(string key, int fallback) => !query.TryGetValue(key, out var raw) ? fallback
            : int.TryParse(raw, out var n) ? n : 0;
        return new(Number("page", 1), Number("pageSize", 50), query["state"].FirstOrDefault(),
            query.ContainsKey("target") ? Number("target", 0) : null);
    }
}

internal sealed record FieldDiff(string Field, string Status);

internal sealed record VaultPayload(string Type, string Title, string? Folder, string[] Tags, Dictionary<string, string> Fields)
{
    internal static VaultPayload Apply(VaultInput input, VaultPayload? previous)
    {
        var type = input.Type ?? previous?.Type;
        var title = input.Title ?? previous?.Title;
        var tags = input.Tags ?? previous?.Tags ?? [];
        var folder = input.Folder ?? previous?.Folder;
        if (type is not ("password" or "token" or "text") || previous != null && previous.Type != type
            || string.IsNullOrWhiteSpace(title) || title.EnumerateRunes().Count() > 120
            || tags.Length > 10 || tags.Any(t => string.IsNullOrWhiteSpace(t) || t.EnumerateRunes().Count() > 40)
            || folder?.EnumerateRunes().Count() > 120) throw VaultError.Invalid();
        Dictionary<string, string> fields = previous == null ? [] : new(previous.Fields);
        foreach (var (name, value) in input.Fields ?? [])
        {
            if (value == null || !(name == type || name == "notes" && type != "text"
                || type == "password" && name is "username" or "url")) throw VaultError.Invalid();
            if (value.Length == 0) fields.Remove(name);
            else fields[name] = value;
        }
        if (!fields.ContainsKey(type)) throw VaultError.Invalid();
        return new(type, title, string.IsNullOrEmpty(folder) ? null : folder, tags, fields);
    }

    internal bool Matches(VaultInput filter) =>
        (string.IsNullOrEmpty(filter.Folder) || Folder == filter.Folder)
        && (string.IsNullOrEmpty(filter.Tag) || Tags.Contains(filter.Tag))
        && (string.IsNullOrEmpty(filter.Query) || Title.Contains(filter.Query, StringComparison.OrdinalIgnoreCase)
            || Folder?.Contains(filter.Query, StringComparison.OrdinalIgnoreCase) == true
            || Tags.Any(t => t.Contains(filter.Query, StringComparison.OrdinalIgnoreCase)));

    internal object Project(VaultItem item) => new { item.Id, Type, Title, Folder, Tags, fields = Fields.Keys,
        item.Version, item.Revision, item.State, item.CreatedAt, item.DeletedAt, item.DisabledAt };

    // Field-level change status only. Values, lengths and digests never leave this method.
    internal static List<FieldDiff> Diff(VaultPayload before, VaultPayload after)
    {
        static string? Joined(string[] tags) => tags.Length == 0 ? null : string.Join('\n', tags);
        static string Status(string? left, string? right)
        {
            if (left == null) return right == null ? "unchanged" : "added";
            if (right == null) return "removed";
            var a = System.Text.Encoding.UTF8.GetBytes(left);
            var b = System.Text.Encoding.UTF8.GetBytes(right);
            try { return CryptographicOperations.FixedTimeEquals(a, b) ? "unchanged" : "changed"; }
            finally
            {
                CryptographicOperations.ZeroMemory(a);
                CryptographicOperations.ZeroMemory(b);
            }
        }
        List<FieldDiff> result =
        [
            new("title", Status(before.Title, after.Title)),
            new("folder", Status(before.Folder, after.Folder)),
            new("tags", Status(Joined(before.Tags), Joined(after.Tags)))
        ];
        foreach (var name in before.Fields.Keys.Union(after.Fields.Keys).Order(StringComparer.Ordinal))
            result.Add(new(name, Status(before.Fields.GetValueOrDefault(name), after.Fields.GetValueOrDefault(name))));
        return result;
    }
}

internal sealed partial class VaultApi
{
    private static readonly JsonSerializerOptions PayloadJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private VaultPayload Read(ItemVersion row)
    {
        var data = slot.Read(row);
        try { return JsonSerializer.Deserialize<VaultPayload>(data, PayloadJson) ?? throw new CryptographicException(); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private IQueryable<VaultItem> Visible => db.Set<VaultItem>().Where(i => i.State == "active"
        || i.State == "trashed" && i.DeletedAt > now.AddDays(-30));

    private IQueryable<ItemVersion> History(Guid id) => db.Set<ItemVersion>().Where(x => x.ItemId == id
        && (x.ReplacedAt == null || x.ReplacedAt > now.AddDays(-90)));

    private async Task<ItemVersion> Current(VaultItem item) =>
        await History(item.Id).SingleOrDefaultAsync(x => x.Version == item.Version, Ct) ?? throw new CryptographicException();

    private async Task Append(VaultItem item, VaultPayload payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJson);
        try
        {
            if (bytes.Length > 65536) throw VaultError.Invalid();
            if (item.Version > 0) (await Current(item)).ReplacedAt = now;
            var row = new ItemVersion { ItemId = item.Id, Version = ++item.Version, CreatedAt = now };
            slot.Seal(row, bytes);
            db.Add(row);
            await db.Set<ItemVersion>().Where(x => x.ItemId == item.Id && x.Version < item.Version - 10)
                .ExecuteDeleteAsync(Ct);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private (int Skip, int Size) Page()
    {
        var query = http.Features.Get<VaultQuery>()!;
        var page = input.Page ?? query.Page;
        var size = input.PageSize ?? query.PageSize;
        if (size is < 1 or > 100 || page is < 1 or > 1000000) throw VaultError.Invalid();
        return ((page - 1) * size, size);
    }

    private async Task<IResult> List()
    {
        var (skip, size) = Page();
        var status = input.State ?? http.Features.Get<VaultQuery>()?.State ?? "active";
        if (status is not ("active" or "trashed")) throw VaultError.Invalid();
        var rows = from item in Visible.AsNoTracking()
                   where item.State == status
                   join row in db.Set<ItemVersion>().AsNoTracking() on new { ItemId = item.Id, item.Version }
                       equals new { row.ItemId, row.Version }
                   orderby item.CreatedAt descending, item.Id
                   select new { item, row };
        var total = 0;
        List<object> items = [];
        await foreach (var pair in rows.AsAsyncEnumerable().WithCancellation(Ct))
        {
            var payload = Read(pair.row);
            if (payload.Matches(input) && total++ >= skip && items.Count < size) items.Add(payload.Project(pair.item));
        }
        return Results.Ok(new { items, total });
    }

    private async Task<IResult> Links(Guid note)
    {
        var items = new List<object>();
        var rows = from link in db.Set<NoteLink>()
                   where link.FileNodeId == note
                   join item in Visible.AsNoTracking() on link.ItemId equals item.Id
                   join row in db.Set<ItemVersion>().AsNoTracking() on new { ItemId = item.Id, item.Version }
                       equals new { row.ItemId, row.Version }
                   orderby item.Id select new { item.Id, item.State, row };
        await foreach (var item in rows.AsAsyncEnumerable().WithCancellation(Ct))
        {
            var available = item.State == "active";
            items.Add(new { itemId = item.Id, available, title = available ? Read(item.row).Title : null });
        }
        return Results.Ok(items);
    }

    private IResult Receipt(VaultReceipt receipt)
    {
        http.Response.Headers.ETag = $"\"{receipt.Revision}\"";
        return Results.Ok(new { receipt.Action, receipt.ItemId, receipt.Version, receipt.Revision, receipt.State });
    }

    private async Task<IResult> Items(string action)
    {
        var id = RouteId("id");
        var note = RouteId("note");
        int? target = int.TryParse(Request.RouteValues["n"]?.ToString(), out var n) ? n : null;
        var receipts = db.Set<VaultReceipt>().Where(x => x.SessionId == identity.SessionId && x.CreatedAt > now.AddDays(-1));
        if (action == "receipt")
        {
            var key = RouteId("key");
            return Receipt(await receipts.SingleOrDefaultAsync(x => x.Key == key, Ct) ?? throw VaultError.Missing());
        }
        if (action == "audit")
        {
            var (skip, size) = Page();
            var audit = db.Set<VaultAudit>().Where(a => a.CreatedAt > now.AddDays(-180));
            return Results.Ok(new { total = await audit.CountAsync(Ct), items = await audit.OrderByDescending(x => x.CreatedAt)
                .ThenBy(x => x.Id).Skip(skip).Take(size).Select(x => new { x.CreatedAt, x.Action, x.Actor, x.Result, x.ItemId,
                    x.Version, x.NoteId, x.RequestId, x.Count }).ToListAsync(Ct) });
        }
        if (action is "list" or "search") return await List();
        if (note != null)
        {
            var editable = from file in db.FileNodes.FromSqlInterpolated(
                               $"""SELECT * FROM file_nodes WHERE "Id" = {note} FOR SHARE""")
                           join workspace in WorkspaceAccessService.ReadableBy(db, LocalOwner.OwnerId)
                               on file.WorkspaceId equals workspace.Id
                           where file.Kind == FileNodeKind.Markdown && file.DeletedAt == null
                           select file.Id;
            if (!await editable.AnyAsync(Ct)) throw VaultError.Missing();
            if (action == "links") return await Links(note.Value);
        }
        if (action is "item" or "versions" or "field" or "diff")
        {
            var found = await Visible.SingleOrDefaultAsync(x => x.Id == id, Ct) ?? throw VaultError.Missing();
            if (action == "versions")
                return Results.Ok(await History(found.Id).OrderByDescending(x => x.Version)
                    .Select(x => new { x.Version, x.CreatedAt }).ToListAsync(Ct));
            if (action == "diff")
            {
                var compared = http.Features.Get<VaultQuery>()?.Target ?? found.Version;
                if (target == null || compared < 1 || target == compared) throw VaultError.Invalid();
                var rows = await History(found.Id).Where(x => x.Version == target || x.Version == compared).ToListAsync(Ct);
                if (rows.Count != 2) throw VaultError.Missing();
                var fields = VaultPayload.Diff(Read(rows.Single(x => x.Version == target)),
                    Read(rows.Single(x => x.Version == compared)));
                Audit(action, found);
                return Results.Ok(new { baseVersion = target, targetVersion = compared, fields });
            }
            if (action == "item") return Results.Ok(Read(await Current(found)).Project(found));
            Recent();
            if (found.State != "active" || found.Version != input.Version) throw VaultError.Conflict();
            if (input.Action is not ("reveal" or "copy") || input.Field == null
                || !Read(await Current(found)).Fields.TryGetValue(input.Field, out var value)) throw VaultError.Invalid();
            Audit(input.Action, found);
            return Results.Ok(new { value, expiresAt = new[] { now.AddSeconds(20), tab.ExpiresAt, tab.ConfirmedUntil }.Min() });
        }
        if (!Guid.TryParse(Request.Headers["Idempotency-Key"], out var operation) || operation == Guid.Empty)
            throw VaultError.Invalid();
        var old = await receipts.SingleOrDefaultAsync(x => x.Key == operation, Ct);
        if (old != null)
        {
            if (old.Action != action || old.NoteId != note || old.TargetVersion != target || id != null && old.ItemId != id)
                throw VaultError.Conflict();
            return Receipt(old);
        }
        if (action is not ("purge" or "promote")) Recent();
        VaultItem item;
        if (action == "create")
        {
            if (await Visible.CountAsync(Ct) >= 2000) throw VaultError.Conflict();
            db.Add(item = new VaultItem { CreatedAt = now });
        }
        else
        {
            item = await db.Set<VaultItem>().FromSqlInterpolated(
                $"""SELECT * FROM vault_items WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(Ct) ?? throw VaultError.Missing();
            if (item.State == "purged" || item.DeletedAt <= now.AddDays(-30)) throw VaultError.Missing();
            if (note == null)
            {
                if (Request.Headers.IfMatch.Count == 0) throw new VaultError(428, "version_required");
                if (Request.Headers.IfMatch != $"\"{item.Revision}\"") throw new VaultError(412, "version_conflict");
            }
            if (action != "unlink" && (action is "restore" or "purge") != (item.State == "trashed")) throw VaultError.Conflict();
        }
        switch (action)
        {
            case "create":
            case "edit":
            case "rotate":
                await Append(item, VaultPayload.Apply(input, action == "create" ? null : Read(await Current(item))));
                break;
            case "promote":
                ConfirmAction(action, item, target);
                var prior = await History(item.Id).SingleOrDefaultAsync(x => x.Version == target && x.ReplacedAt != null, Ct);
                await Append(item, Read(prior ?? throw VaultError.Missing()));
                break;
            case "trash":
                item.State = "trashed";
                item.DeletedAt = now;
                break;
            case "restore":
                item.State = "active";
                item.DeletedAt = null;
                break;
            case "disable_item":
            case "enable_item":
                if ((item.DisabledAt == null) != (action == "disable_item")) throw VaultError.Conflict();
                item.DisabledAt = action == "disable_item" ? now : null;
                break;
            case "purge":
                ConfirmAction(action, item, null);
                await VaultCleanup.Purge(db, item, Ct);
                break;
            case "link":
            case "unlink":
                var links = db.Set<NoteLink>().Where(x => x.FileNodeId == note && x.ItemId == item.Id);
                if (action == "unlink") await links.ExecuteDeleteAsync(Ct);
                else if (!await links.AnyAsync(Ct)) db.Add(new NoteLink { FileNodeId = note!.Value, ItemId = item.Id });
                break;
            default: throw VaultError.Invalid();
        }
        if (note == null)
        {
            item.Revision++;
            if (action != "create" && await db.Set<ConsumerGrant>().Where(g => g.ItemId == item.Id && !g.Revoked)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.Revoked, true), Ct) != 0)
                revokedItems.Add(item.Id);
        }
        Audit(action, item, note);
        await db.Set<VaultReceipt>().Where(x => x.SessionId == identity.SessionId && x.Key == operation
            && x.CreatedAt <= now.AddDays(-1)).ExecuteDeleteAsync(Ct);
        var result = new VaultReceipt { SessionId = identity.SessionId, Key = operation, CreatedAt = now,
            Action = action, ItemId = item.Id, NoteId = note, TargetVersion = target, Version = item.Version,
            Revision = item.Revision, State = item.State };
        db.Add(result);
        return Receipt(result);
    }
}
