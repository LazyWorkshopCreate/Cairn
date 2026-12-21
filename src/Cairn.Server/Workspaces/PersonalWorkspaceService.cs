using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Workspaces;

public sealed class PersonalWorkspaceService(
    CairnDbContext db,
    FileTreeService tree,
    TimeProvider clock,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    internal async Task SeedAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO local_owner ("Id", "AuthVersion") VALUES ({LocalOwner.OwnerId}, 0) ON CONFLICT DO NOTHING""", ct);
        var owner = await LockOwnerAsync(LocalOwner.OwnerId, ct);
        if (owner.DefaultWorkspaceId is null)
        {
            var workspace = await InsertAsync(owner.Id, "个人空间", string.Empty, [], ct);
            owner.DefaultWorkspaceId = workspace.Id;
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<Workspace> CreateAsync(Guid ownerId, string name, string description, string[] tags, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var workspace = await InsertAsync(ownerId, name, description, tags, ct);
        await transaction.CommitAsync(ct);
        return workspace;
    }

    internal static WorkspaceMetadata? ValidateMetadata(string? name, string? description, string[] tags)
    {
        var cleanName = name?.Trim();
        var metadata = HumanMetadata.Validate(description, tags);
        return cleanName is { Length: >= 1 and <= 200 } && metadata is { } valid
            ? new(cleanName, valid.Description, valid.Tags) : null;
    }

    internal Task<bool> UpdateMetadataAsync(Guid ownerId, Guid workspaceId, long expectedVersion,
        WorkspaceMetadata metadata, CancellationToken ct) =>
        SearchDocumentWriter.ExecuteAtomicAsync(db, async token =>
        {
            var updated = await WorkspaceAccessService.ReadableBy(db, ownerId)
                .Where(item => item.Id == workspaceId && item.MetadataVersion == expectedVersion)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Name, metadata.Name)
                    .SetProperty(item => item.Description, metadata.Description)
                    .SetProperty(item => item.Tags, metadata.Tags)
                    .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1), token) == 1;
            if (updated)
                await SearchDocs.UpsertWorkspaceAsync(workspaceId, token);
            return updated;
        }, ct);

    internal sealed record WorkspaceMetadata(string Name, string Description, string[] Tags);

    public async Task<bool> SetDefaultAsync(Guid ownerId, Guid workspaceId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var owner = await LockOwnerAsync(ownerId, ct);
        if (!await WorkspaceAccessService.ReadableBy(db, ownerId).AnyAsync(w => w.Id == workspaceId, ct)) return false;
        owner.DefaultWorkspaceId = workspaceId;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ArchiveAsync(Guid ownerId, Guid workspaceId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var owner = await LockOwnerAsync(ownerId, ct);
        if (owner.DefaultWorkspaceId == workspaceId) return false;
        var changed = await WorkspaceAccessService.OwnedBy(db, ownerId)
            .Where(w => w.Id == workspaceId && w.ArchivedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.ArchivedAt, clock.GetUtcNow()), ct);
        if (changed == 1)
            await SearchDocs.DeleteWorkspaceAsync(workspaceId, ct);
        await transaction.CommitAsync(ct);
        return changed == 1;
    }

    private async Task<LocalOwner> LockOwnerAsync(Guid ownerId, CancellationToken ct)
    {
        var owners = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {ownerId} FOR UPDATE""").ToListAsync(ct);
        return owners.Single();
    }

    private async Task<Workspace> InsertAsync(Guid ownerId, string name, string description, string[] tags, CancellationToken ct)
    {
        var workspace = new Workspace
        {
            OwnerUserId = ownerId, Name = name, Description = description, Tags = tags, CreatedAt = clock.GetUtcNow()
        };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(ct);
        await tree.EnsureRootAsync(workspace.Id, ct);
        await SearchDocs.UpsertWorkspaceAsync(workspace, ct);
        return workspace;
    }
}
