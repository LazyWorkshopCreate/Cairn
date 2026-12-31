using Cairn.Server.Files;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Vault;

internal sealed class VaultState
{
    public int Id { get; set; } = 1;
    public Guid VaultId { get; set; } = Guid.NewGuid();
    public Guid InstanceId { get; set; }
    public Guid OwnerId { get; set; } = LocalOwner.OwnerId;
    public Guid? SlotId { get; set; }
    public long Generation { get; set; }
    public byte[]? KeyCheck { get; set; }
    public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; }
    public byte[]? Salt { get; set; }
    public byte[]? Verifier { get; set; }
    public int Iterations { get; set; }
    public string State => Verifier != null ? "enabled" : "awaiting_setup";
}

internal sealed class SetupIntent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public long AuthVersion { get; set; }
    public long Epoch { get; set; }
    public required string Origin { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public byte[]? CodeHash { get; set; }
}

internal sealed class VaultItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Version { get; set; }
    public int Revision { get; set; }
    public string State { get; set; } = "active";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    // Paused in place: kept visible and editable, but never usable by derived consumers.
    public DateTimeOffset? DisabledAt { get; set; }
}

internal sealed class ItemVersion
{
    public Guid ItemId { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReplacedAt { get; set; }
    public int Format { get; set; } = 1;
    public Guid SlotId { get; set; }
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public byte[] Tag { get; set; } = [];
    public byte[] WrapNonce { get; set; } = [];
    public byte[] WrappedKey { get; set; } = [];
    public byte[] WrapTag { get; set; } = [];
}

internal sealed class NoteLink
{
    public Guid FileNodeId { get; set; }
    public Guid ItemId { get; set; }
}

internal sealed class VaultAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; }
    public required string Action { get; set; }
    public string Actor { get; set; } = "web";
    public string Result { get; set; } = "ok";
    public Guid? ItemId { get; set; }
    public int? Version { get; set; }
    public Guid? NoteId { get; set; }
    public Guid RequestId { get; set; } = Guid.NewGuid();
    public long Count { get; set; } = 1;
}

internal sealed class VaultReceipt
{
    public Guid SessionId { get; set; }
    public Guid Key { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public required string Action { get; set; }
    public Guid ItemId { get; set; }
    public Guid? NoteId { get; set; }
    public int? TargetVersion { get; set; }
    public int Version { get; set; }
    public int Revision { get; set; }
    public required string State { get; set; }
}

// Owner-issued, time-limited permission for one paired cairn-cli device to manage items without reading values.
internal sealed class VaultCliGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string AuthorizationId { get; set; }
    public Guid GrantedBy { get; set; }
    public long AuthVersion { get; set; }
    public long SessionEpoch { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

internal static class VaultModel
{
    internal static void Configure(ModelBuilder model)
    {
        var grant = model.Entity<ConsumerGrant>();
        grant.ToTable("vault_consumer_grants", t => t.HasCheckConstraint("ck_consumer_scope",
            "num_nonnulls(\"WorkspaceId\", \"SiteId\") = 1 AND \"Remaining\" BETWEEN 0 AND 500"));
        grant.HasIndex(x => x.Generation).IsUnique();
        grant.HasIndex(x => x.SessionId);
        model.Entity<ConsumerWork>().ToTable("vault_consumer_work").HasKey(x => x.ResourceId);
        var binding = model.Entity<ConsumerBinding>();
        binding.ToTable("vault_consumer_bindings", t => t.HasCheckConstraint("ck_consumer_single",
            "\"Id\" = 1 AND \"Source\" IN ('Legacy','Disabled','VaultManaged')"));
        binding.Property(x => x.Id).ValueGeneratedNever();
        binding.HasData(new ConsumerBinding());
        var state = model.Entity<VaultState>();
        state.ToTable("vault_state", t => t.HasCheckConstraint("ck_vault_single", "\"Id\" = 1"));
        state.Property(x => x.Id).ValueGeneratedNever();
        state.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        var intents = model.Entity<SetupIntent>().ToTable("vault_setup_intents");
        intents.HasIndex(x => x.SessionId).IsUnique();
        intents.HasOne<WebSession>().WithMany().HasForeignKey(x => x.SessionId);
        var items = model.Entity<VaultItem>().ToTable("vault_items", t =>
            t.HasCheckConstraint("ck_vault_status", "\"State\" IN ('active','trashed','purged')"));
        items.Property(x => x.Revision).IsConcurrencyToken();
        var versions = model.Entity<ItemVersion>().ToTable("vault_item_versions");
        versions.HasKey(x => new { x.ItemId, x.Version });
        versions.HasOne<VaultItem>().WithMany().HasForeignKey(x => x.ItemId);
        var links = model.Entity<NoteLink>().ToTable("vault_note_links");
        links.HasKey(x => new { x.FileNodeId, x.ItemId });
        links.HasOne<FileNode>().WithMany().HasForeignKey(x => x.FileNodeId);
        links.HasOne<VaultItem>().WithMany().HasForeignKey(x => x.ItemId);
        var audit = model.Entity<VaultAudit>().ToTable("vault_audit_events");
        audit.HasIndex(x => x.CreatedAt);
        var receipts = model.Entity<VaultReceipt>().ToTable("vault_operation_receipts");
        receipts.HasKey(x => new { x.SessionId, x.Key });
        receipts.HasIndex(x => x.CreatedAt);
        var cli = model.Entity<VaultCliGrant>().ToTable("vault_cli_grants");
        cli.Property(x => x.AuthorizationId).HasMaxLength(100);
        cli.HasIndex(x => x.AuthorizationId);
    }
}
