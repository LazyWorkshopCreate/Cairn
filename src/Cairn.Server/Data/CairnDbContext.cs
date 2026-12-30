using Cairn.Server.Identity;
using Cairn.Server.Discussions;
using Cairn.Server.Audit;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;
using Cairn.Server.Sites;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext(DbContextOptions<CairnDbContext> options)
    : DbContext(options)
{
    internal Task<bool> IsOwnerAsync(Guid actor, CancellationToken ct) =>
        Owners.AnyAsync(owner => owner.Id == actor, ct);

    public DbSet<LocalOwner> Owners => Set<LocalOwner>();
    public DbSet<DevicePairingCode> DevicePairingCodes => Set<DevicePairingCode>();
    public DbSet<WebSession> WebSessions => Set<WebSession>();
    public DbSet<AuthPolicySetting> AuthPolicySettings => Set<AuthPolicySetting>();
    public DbSet<ExternalAuthSetting> ExternalAuthSettings => Set<ExternalAuthSetting>();
    public DbSet<ExternalAuthProvider> ExternalAuthProviders => Set<ExternalAuthProvider>();
    public DbSet<OwnerExternalIdentity> OwnerExternalIdentities => Set<OwnerExternalIdentity>();
    public DbSet<PendingExternalBind> PendingExternalBinds => Set<PendingExternalBind>();
    public DbSet<DeviceLoginRequest> DeviceLoginRequests => Set<DeviceLoginRequest>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<FileNode> FileNodes => Set<FileNode>();
    public DbSet<FileRevision> FileRevisions => Set<FileRevision>();
    public DbSet<FileShareLink> FileShareLinks => Set<FileShareLink>();
    public DbSet<FileSearchProjection> FileSearchProjections => Set<FileSearchProjection>();
    public DbSet<FileSearchChunk> FileSearchChunks => Set<FileSearchChunk>();
    public DbSet<SiteSearchChunk> SiteSearchChunks => Set<SiteSearchChunk>();
    public DbSet<SiteSearchProjection> SiteSearchProjections => Set<SiteSearchProjection>();
    public DbSet<SearchDocument> SearchDocuments => Set<SearchDocument>();
    public DbSet<IndexRun> IndexRuns => Set<IndexRun>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<SiteRelease> SiteReleases => Set<SiteRelease>();
    public DbSet<SiteAsset> SiteAssets => Set<SiteAsset>();
    public DbSet<SiteAccessTicket> SiteAccessTickets => Set<SiteAccessTicket>();
    public DbSet<SiteBrowserSession> SiteBrowserSessions => Set<SiteBrowserSession>();
    public DbSet<SitePublicLink> SitePublicLinks => Set<SitePublicLink>();
    public DbSet<SitePublicSession> SitePublicSessions => Set<SitePublicSession>();
    public DbSet<SiteSubdomainReservation> SiteSubdomainReservations => Set<SiteSubdomainReservation>();
    public DbSet<SitePublicTicket> SitePublicTickets => Set<SitePublicTicket>();
    public DbSet<HtmlPreviewTicket> HtmlPreviewTickets => Set<HtmlPreviewTicket>();
    public DbSet<DiscussionThread> DiscussionThreads => Set<DiscussionThread>();
    public DbSet<DiscussionComment> DiscussionComments => Set<DiscussionComment>();
    public DbSet<DiscussionTextProjection> DiscussionTextProjections => Set<DiscussionTextProjection>();
    public DbSet<OAuthAuthorizationRequest> OAuthAuthorizationRequests => Set<OAuthAuthorizationRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasPostgresExtension("pg_trgm");
        ConfigureTaskTracking(modelBuilder);
        ConfigureWorkflows(modelBuilder);
        ConfigureDiagnosticsAndArchiving(modelBuilder);
        ConfigureAgentInstructions(modelBuilder);
        ConfigureAgentRuleTemplates(modelBuilder);
        Vault.VaultModel.Configure(modelBuilder);

        modelBuilder.Entity<LocalOwner>(entity =>
        {
            entity.ToTable("local_owner", table =>
                table.HasCheckConstraint("ck_local_owner_singleton", $""" "Id" = '{LocalOwner.OwnerId:D}' """));
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.OidcIssuer).HasMaxLength(512);
            entity.Property(x => x.OidcSubject).HasMaxLength(255);
            entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.DefaultWorkspaceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<DevicePairingCode>(entity =>
        {
            entity.ToTable("device_pairing_codes", table => table.HasCheckConstraint(
                "ck_device_pairing_codes_target", "target_kind IN ('web', 'desktop', 'cli')"));
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.CodeHash).HasColumnName("code_hash").HasMaxLength(64);
            entity.Property(x => x.TargetKind).HasColumnName("target_kind").HasMaxLength(16);
            entity.Property(x => x.ClientId).HasColumnName("client_id").HasMaxLength(64);
            entity.Property(x => x.SuggestedDeviceName).HasColumnName("suggested_device_name").HasMaxLength(80);
            entity.Property(x => x.AuthVersion).HasColumnName("auth_version");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.ConsumedAt).HasColumnName("consumed_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.HasIndex(x => x.CodeHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<WebSession>(entity =>
        {
            entity.ToTable("web_sessions");
            entity.HasKey(x => x.Id);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.RefreshTokenHash).HasMaxLength(128).IsRequired();
            entity.Property(x => x.PreviousRefreshTokenHash).HasMaxLength(128);
            entity.Property(x => x.LoginMethod).HasMaxLength(32).IsRequired();
            entity.Property(x => x.UserAgent).HasMaxLength(256);
            entity.Property(x => x.AuthIssuer).HasMaxLength(512);
            entity.Property(x => x.AuthProviderSlug).HasMaxLength(64);
            entity.Property(x => x.AuthProviderDisplayName).HasMaxLength(80);
            entity.HasOne<OwnerExternalIdentity>().WithMany().HasForeignKey(x => x.ExternalIdentityId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => new { x.UserId, x.ExpiresAt });
            entity.HasIndex(x => new { x.UserId, x.RefreshExpiresAt });
            entity.HasIndex(x => x.CreatedAt);
        });
        modelBuilder.Entity<ExternalAuthSetting>(entity =>
        {
            entity.ToTable("external_auth_settings", table =>
                table.HasCheckConstraint("ck_external_auth_settings_singleton", """ "Id" = 1 """));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.AllowLocalLoopbackWithoutLogin).HasDefaultValue(false);
        });
        modelBuilder.Entity<ExternalAuthProvider>(entity =>
        {
            entity.ToTable("external_auth_providers", table =>
            {
                table.HasCheckConstraint("ck_external_auth_providers_slug_format",
                    """ "Slug" COLLATE "C" ~ '^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$' """);
                table.HasCheckConstraint("ck_external_auth_providers_kind",
                    """ "Kind" IN ('google', 'github', 'oidc') """);
                table.HasCheckConstraint("ck_external_auth_providers_github_app_type",
                    """ ("Kind" = 'github' AND "GitHubAppType" IS NOT NULL AND "GitHubAppType" IN ('classic_oauth_app', 'github_app')) OR ("Kind" <> 'github' AND "GitHubAppType" IS NULL) """);
                table.HasCheckConstraint("ck_external_auth_providers_authority_nonempty",
                    """ char_length("Authority") > 0 """);
                table.HasCheckConstraint("ck_external_auth_providers_normalized_issuer_nonempty",
                    """ char_length("NormalizedIssuer") > 0 """);
                table.HasCheckConstraint("ck_external_auth_providers_google_slug",
                    """ "Kind" <> 'google' OR ("Slug" = 'google' AND "Authority" = 'https://accounts.google.com') """);
                table.HasCheckConstraint("ck_external_auth_providers_github_slug",
                    """ "Kind" <> 'github' OR ("Slug" = 'github' AND "Authority" = 'https://github.com') """);
                table.HasCheckConstraint("ck_external_auth_providers_version",
                    """ "Version" >= 1 """);
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Slug).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            entity.Property(x => x.GitHubAppType).HasMaxLength(32);
            entity.Property(x => x.DisplayName).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Enabled).HasDefaultValue(false);
            entity.Property(x => x.Authority).HasMaxLength(512).IsRequired();
            entity.Property(x => x.NormalizedIssuer).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ClientId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ClientSecretProtected).HasColumnType("text");
            entity.Property(x => x.Scopes).HasMaxLength(512).IsRequired().HasDefaultValue("");
            entity.Property(x => x.AllowedOwnerSubject).HasMaxLength(255);
            entity.Property(x => x.AllowedOwnerEmail).HasMaxLength(320);
            entity.Property(x => x.AllowedGoogleHostedDomain).HasMaxLength(255);
            entity.Property(x => x.GoogleSelectAccount).HasDefaultValue(true);
            entity.Property(x => x.GitHubSelectAccount).HasDefaultValue(false);
            entity.Property(x => x.DisplayOrder).HasDefaultValue(100).HasSentinel(int.MinValue);
            entity.Property(x => x.Version).HasDefaultValue(1).IsConcurrencyToken();
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasIndex(x => x.NormalizedIssuer).IsUnique();
        });
        modelBuilder.Entity<OwnerExternalIdentity>(entity =>
        {
            entity.ToTable("owner_external_identities", table =>
            {
                table.HasCheckConstraint("ck_owner_external_identities_owner",
                    $""" "OwnerId" = '{LocalOwner.OwnerId:D}' """);
                table.HasCheckConstraint("ck_owner_external_identities_origin",
                    """ "OriginKind" IN ('host_managed', 'database') """);
                table.HasCheckConstraint("ck_owner_external_identities_kind",
                    """ "ProviderKind" IN ('google', 'github', 'oidc') """);
            });
            entity.HasKey(x => x.Id);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ExternalAuthProvider>().WithMany().HasForeignKey(x => x.ProviderId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.Property(x => x.OriginKind).HasMaxLength(16).IsRequired();
            entity.Property(x => x.ProviderKind).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Issuer).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Subject).HasMaxLength(255).IsRequired();
            entity.Property(x => x.ExternalEmail).HasMaxLength(320);
            entity.Property(x => x.ExternalLogin).HasMaxLength(128);
            entity.Property(x => x.DisplayName).HasMaxLength(200);
            entity.HasIndex(x => x.Issuer).IsUnique();
        });
        modelBuilder.Entity<PendingExternalBind>(entity =>
        {
            entity.ToTable("pending_external_binds", table =>
            {
                table.HasCheckConstraint("ck_pending_external_binds_kind",
                    """ "ProviderKind" IN ('google', 'github', 'oidc') """);
            });
            entity.HasKey(x => x.Id);
            entity.HasOne<ExternalAuthProvider>().WithMany().HasForeignKey(x => x.ProviderId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ProviderKind).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Issuer).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Subject).HasMaxLength(255).IsRequired();
            entity.Property(x => x.ExternalEmail).HasMaxLength(320);
            entity.Property(x => x.ExternalLogin).HasMaxLength(128);
            entity.Property(x => x.DisplayName).HasMaxLength(200);
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt).HasDatabaseName("IX_pending_external_binds_ExpiresAt");
        });
        modelBuilder.Entity<DeviceLoginRequest>(entity =>
        {
            entity.ToTable("device_login_requests", table =>
            {
                table.HasCheckConstraint("ck_device_login_requests_client",
                    """ "ClientId" IN ('cairn-desktop', 'cairn-cli') """);
                table.HasCheckConstraint("ck_device_login_requests_code_challenge",
                    """ "CodeChallenge" COLLATE "C" ~ '^[A-Za-z0-9_-]{43}$' """);
                table.HasCheckConstraint("ck_device_login_requests_client_state",
                    """ "ClientState" COLLATE "C" ~ '^[A-Za-z0-9_-]{22,64}$' """);
                table.HasCheckConstraint("ck_device_login_requests_redirect_mode",
                    """ "RedirectMode" IN ('loopback', 'manual_code') """);
                table.HasCheckConstraint("ck_device_login_requests_loopback_port",
                    """ ("RedirectMode" = 'loopback' AND "LoopbackPort" IS NOT NULL AND "LoopbackPort" BETWEEN 1024 AND 65535) OR ("RedirectMode" = 'manual_code' AND "LoopbackPort" IS NULL) """);
                table.HasCheckConstraint("ck_device_login_requests_status",
                    """ "Status" IN ('pending', 'verified', 'approved', 'consumed', 'denied', 'expired') """);
                table.HasCheckConstraint("ck_device_login_requests_version",
                    """ "Version" >= 1 """);
                table.HasCheckConstraint("ck_device_login_requests_status_invariant",
                    """ ("Status" = 'pending' AND "ExchangeCodeHash" IS NULL AND "CodeExpiresAt" IS NULL AND "ConsumedAt" IS NULL AND "ApprovedAuthVersion" IS NULL AND "DeniedAt" IS NULL) OR ("Status" = 'verified' AND "VerifiedProviderSlug" IS NOT NULL AND "VerifiedIdentitySummary" IS NOT NULL AND "VerifiedBrowserTokenHash" IS NOT NULL AND "VerifiedExternalIdentityId" IS NOT NULL AND "VerifiedIssuer" IS NOT NULL AND "ExchangeCodeHash" IS NULL AND "CodeExpiresAt" IS NULL AND "ConsumedAt" IS NULL AND "ApprovedAuthVersion" IS NULL AND "DeniedAt" IS NULL) OR ("Status" = 'approved' AND "VerifiedProviderSlug" IS NOT NULL AND "VerifiedIdentitySummary" IS NOT NULL AND "VerifiedBrowserTokenHash" IS NOT NULL AND "VerifiedExternalIdentityId" IS NOT NULL AND "VerifiedIssuer" IS NOT NULL AND "ApprovedAuthVersion" IS NOT NULL AND "ExchangeCodeHash" IS NOT NULL AND "CodeExpiresAt" IS NOT NULL AND "CodeExpiresAt" <= "ExpiresAt" AND "ConsumedAt" IS NULL AND "DeniedAt" IS NULL) OR ("Status" = 'consumed' AND "ConsumedAt" IS NOT NULL AND "ExchangeCodeHash" IS NULL AND "CodeExpiresAt" IS NULL AND "ApprovedAuthVersion" IS NOT NULL AND "VerifiedExternalIdentityId" IS NOT NULL AND "VerifiedIssuer" IS NOT NULL AND "DeniedAt" IS NULL) OR ("Status" = 'denied' AND "DeniedAt" IS NOT NULL AND "ExchangeCodeHash" IS NULL AND "CodeExpiresAt" IS NULL AND "ConsumedAt" IS NULL) OR ("Status" = 'expired' AND "ExchangeCodeHash" IS NULL AND "CodeExpiresAt" IS NULL AND "ConsumedAt" IS NULL AND "DeniedAt" IS NULL) """);
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.HandleHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ClientId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DeviceName).HasMaxLength(80).IsRequired().HasDefaultValue("");
            entity.Property(x => x.ProviderSlug).HasMaxLength(64);
            entity.Property(x => x.CodeChallenge).HasMaxLength(43).IsRequired();
            entity.Property(x => x.ClientState).HasMaxLength(64).IsRequired();
            entity.Property(x => x.RedirectMode).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Version).HasDefaultValue(1).IsConcurrencyToken();
            entity.Property(x => x.PageTokenHash).HasMaxLength(64);
            entity.Property(x => x.VerifiedIssuer).HasMaxLength(512);
            entity.Property(x => x.VerifiedProviderSlug).HasMaxLength(64);
            entity.Property(x => x.VerifiedProviderDisplayName).HasMaxLength(80);
            entity.Property(x => x.VerifiedIdentitySummary).HasMaxLength(200);
            entity.Property(x => x.VerifiedBrowserTokenHash).HasMaxLength(64);
            entity.Property(x => x.ExchangeCodeHash).HasMaxLength(64);
            entity.HasIndex(x => x.HandleHash).IsUnique();
            entity.HasIndex(x => x.ExchangeCodeHash).IsUnique()
                .HasFilter("\"ExchangeCodeHash\" IS NOT NULL");
            entity.HasIndex(x => x.ExpiresAt).HasDatabaseName("IX_device_login_requests_ExpiresAt");
        });
        modelBuilder.Entity<AuthPolicySetting>(entity =>
        {
            entity.ToTable("auth_policy_settings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<Workspace>(entity =>
        {
            entity.ToTable("workspaces");
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.MetadataVersion).IsConcurrencyToken();
        });
        modelBuilder.Entity<FileNode>(entity =>
        {
            entity.ToTable("file_nodes", table =>
            {
                table.HasCheckConstraint("ck_file_root_folder", "\"ParentId\" IS NOT NULL OR \"Kind\" = 0");
            });
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.Name).HasMethod("gin").HasOperators("gin_trgm_ops");
            entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileNode>().WithMany().HasForeignKey(x => x.ParentId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.NormalizedName).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            entity.HasIndex(x => x.WorkspaceId).IsUnique().HasFilter("\"ParentId\" IS NULL");
            entity.HasIndex(x => new { x.WorkspaceId, x.ParentId, x.NormalizedName }).IsUnique()
                .HasFilter("\"DeletedAt\" IS NULL AND \"ParentId\" IS NOT NULL");
        });
        modelBuilder.Entity<FileRevision>(entity =>
        {
            entity.ToTable("file_revisions");
            entity.HasKey(x => x.Id);
            entity.HasOne<FileNode>().WithMany().HasForeignKey(x => x.FileNodeId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.RevisionNumber).IsRequired();
            entity.Property(x => x.SourceKind).HasMaxLength(24).IsRequired().HasDefaultValue("unknown");
            entity.Property(x => x.SourceClientId).HasMaxLength(256);
            entity.Property(x => x.Note).HasMaxLength(200);
            entity.Property(x => x.BlobKey).HasMaxLength(200).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16).HasDefaultValue("none").IsRequired();
            entity.Property(x => x.SecurityCategories).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.SecurityFindingsJson).HasColumnType("jsonb");
            entity.Property(x => x.SecurityPolicyVersion).HasMaxLength(100);
            entity.HasIndex(x => x.FileNodeId);
            entity.HasIndex(x => new { x.FileNodeId, x.RevisionNumber })
                .IsUnique()
                .HasDatabaseName("IX_file_revisions_FileNodeId_RevisionNumber");
            entity.HasIndex(x => new { x.FileNodeId, x.CreatedAt, x.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("IX_file_revisions_FileNodeId_CreatedAt_Id");
        });
        modelBuilder.Entity<FileShareLink>(entity =>
        {
            entity.ToTable("file_share_links");
            entity.HasKey(x => x.Id);
            entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileNode>().WithMany().HasForeignKey(x => x.FileNodeId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Slug).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CodeHash).HasMaxLength(128);
            entity.Property(x => x.Label).HasMaxLength(80).IsRequired().HasDefaultValue("");
            entity.Property(x => x.CodeVersion).IsRequired().HasDefaultValue(1);
            entity.Property(x => x.AllowedAssetNodeIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]");
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasIndex(x => new { x.WorkspaceId, x.FileNodeId, x.CreatedAt });
        });
        modelBuilder.Entity<FileSearchProjection>(entity =>
        {
            entity.ToTable("file_search_projections");
            entity.HasKey(x => x.FileNodeId);
            entity.HasOne<FileNode>().WithOne().HasForeignKey<FileSearchProjection>(x => x.FileNodeId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.ExtractedText).HasMaxLength(20000);
            entity.Property(x => x.FullContentHash).HasColumnType("char(64)").IsFixedLength();
            entity.Property(x => x.Summary).HasMaxLength(500);
            entity.Property(x => x.Model).HasMaxLength(100);
            entity.Property(x => x.SystemFingerprint).HasMaxLength(200);
            entity.Property(x => x.PolicyVersion).HasMaxLength(100);
            entity.Property(x => x.LastErrorCode).HasMaxLength(100);
            entity.Property(x => x.LexicalState).HasColumnType("smallint").HasDefaultValue(LexicalIndexState.Pending);
            entity.Property(x => x.LexicalPolicyVersion).HasMaxLength(64);
            entity.Property(x => x.LexicalAttempts).HasDefaultValue(0);
            entity.Property(x => x.LexicalErrorCode).HasMaxLength(100);
            entity.Property(x => x.EnrichmentState).HasColumnType("smallint").HasDefaultValue(EnrichmentState.Pending);
            entity.Property(x => x.EnrichmentAttempts).HasDefaultValue(0);
            entity.Property(x => x.EnrichmentErrorCode).HasMaxLength(100);
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16).HasDefaultValue("none").IsRequired();
            entity.Property(x => x.SecurityCategories).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.SecurityFindingsJson).HasColumnType("jsonb");
            entity.Property(x => x.NeedsBackfill).HasDefaultValue(false);
            entity.HasIndex(x => new { x.State, x.NextAttemptAt });
            entity.HasIndex(x => x.SecurityRiskLevel);
            entity.HasIndex(x => new { x.NextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_file_proj_pending_lease")
                .HasFilter("\"State\" IN (0, 1)");
            entity.HasIndex(x => new { x.PolicyVersion, x.NextAttemptAt })
                .HasDatabaseName("ix_file_proj_policy_outdated")
                .HasFilter("\"State\" = 2");
            entity.HasIndex(x => x.UpdatedAt)
                .HasDatabaseName("ix_file_proj_backfill_queue")
                .HasFilter("\"NeedsBackfill\" = true");
            entity.HasIndex(x => new { x.LexicalNextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_file_proj_lexical_pending")
                .HasFilter("\"LexicalState\" IN (0, 1)");
            entity.HasIndex(x => new { x.LexicalPolicyVersion, x.NextAttemptAt })
                .HasDatabaseName("ix_file_proj_lexical_policy_outdated")
                .HasFilter("\"LexicalState\" = 2 AND \"LexicalErrorCode\" IS NULL");
            entity.HasIndex(x => new { x.EnrichmentNextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_file_proj_enrichment_pending")
                .HasFilter("\"EnrichmentState\" IN (0, 1)");
            entity.HasIndex(x => x.ExtractedText).HasMethod("gin").HasOperators("gin_trgm_ops");
            entity.HasIndex(x => x.Summary).HasMethod("gin").HasOperators("gin_trgm_ops");
        });
        modelBuilder.Entity<FileSearchChunk>(entity =>
        {
            entity.ToTable("file_search_chunks", table =>
            {
                table.HasCheckConstraint("ck_file_search_chunks_chunk_index",
                    """ "ChunkIndex" >= 0 AND "ByteLength" >= 0 """);
            });
            entity.HasKey(x => x.Id);
            entity.HasOne<FileNode>().WithMany().HasForeignKey(x => x.FileNodeId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileRevision>().WithMany().HasForeignKey(x => x.RevisionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.HeadingPath).HasMaxLength(512).IsRequired().HasDefaultValue("");
            entity.Property(x => x.ContentText).HasColumnType("text").IsRequired();
            entity.Property(x => x.ContentSha256).HasColumnType("char(64)").IsFixedLength().IsRequired();
            entity.Property(x => x.SearchVector)
                .HasColumnType("tsvector")
                .HasComputedColumnSql(
                    """to_tsvector('simple', coalesce("HeadingPath", '') || ' ' || coalesce("ContentText", ''))""",
                    stored: true);
            entity.Property(x => x.TokenizedVector)
                .HasColumnType("tsvector");
            entity.HasIndex(x => new { x.FileNodeId, x.RevisionId, x.ChunkIndex }).IsUnique();
            entity.HasIndex(x => new { x.WorkspaceId, x.FileNodeId, x.RevisionId });
            entity.HasIndex(x => x.SearchVector).HasMethod("gin");
            entity.HasIndex(x => x.TokenizedVector)
                .HasDatabaseName("ix_file_search_chunks_tokenized_gin")
                .HasMethod("gin");
            entity.HasIndex(x => x.ContentText).HasMethod("gin").HasOperators("gin_trgm_ops");
            entity.HasIndex(x => x.HeadingPath).HasMethod("gin").HasOperators("gin_trgm_ops");
        });
        modelBuilder.Entity<SiteSearchChunk>(entity =>
        {
            entity.ToTable("site_search_chunks", table =>
            {
                table.HasCheckConstraint("ck_site_search_chunks_chunk_index",
                    """ "ChunkIndex" >= 0 AND "ByteLength" >= 0 """);
            });
            entity.HasKey(x => x.Id);
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<SiteRelease>().WithMany().HasForeignKey(x => x.ReleaseId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.PagePath).HasMaxLength(500).IsRequired();
            entity.Property(x => x.HeadingPath).HasMaxLength(512).IsRequired().HasDefaultValue("");
            entity.Property(x => x.ContentText).HasColumnType("text").IsRequired();
            entity.Property(x => x.ContentSha256).HasColumnType("char(64)").IsFixedLength().IsRequired();
            entity.Property(x => x.SearchVector).HasColumnType("tsvector").IsRequired();
            entity.HasIndex(x => new { x.SiteId, x.ReleaseId, x.PagePath, x.ChunkIndex })
                .HasDatabaseName("ux_site_search_chunks_page_idx")
                .IsUnique();
            entity.HasIndex(x => new { x.SiteId, x.ReleaseId })
                .HasDatabaseName("ix_site_search_chunks_site_release");
            entity.HasIndex(x => x.SearchVector)
                .HasDatabaseName("ix_site_search_chunks_vector_gin")
                .HasMethod("gin");
        });
        modelBuilder.Entity<SiteSearchProjection>(entity =>
        {
            entity.ToTable("site_search_projections");
            entity.HasKey(x => x.SiteId);
            entity.HasOne<Site>().WithOne().HasForeignKey<SiteSearchProjection>(x => x.SiteId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.ExtractedText).HasMaxLength(20000);
            entity.Property(x => x.FullContentHash).HasColumnType("char(64)").IsFixedLength();
            entity.Property(x => x.Summary).HasMaxLength(500);
            entity.Property(x => x.Model).HasMaxLength(100);
            entity.Property(x => x.SystemFingerprint).HasMaxLength(200);
            entity.Property(x => x.PolicyVersion).HasMaxLength(100);
            entity.Property(x => x.LastErrorCode).HasMaxLength(100);
            entity.Property(x => x.LexicalState).HasColumnType("smallint").HasDefaultValue(LexicalIndexState.Pending);
            entity.Property(x => x.LexicalPolicyVersion).HasMaxLength(64);
            entity.Property(x => x.LexicalAttempts).HasDefaultValue(0);
            entity.Property(x => x.LexicalErrorCode).HasMaxLength(100);
            entity.Property(x => x.EnrichmentState).HasColumnType("smallint").HasDefaultValue(EnrichmentState.Pending);
            entity.Property(x => x.EnrichmentAttempts).HasDefaultValue(0);
            entity.Property(x => x.EnrichmentErrorCode).HasMaxLength(100);
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16).HasDefaultValue("none").IsRequired();
            entity.Property(x => x.SecurityCategories).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.SecurityFindingsJson).HasColumnType("jsonb");
            entity.Property(x => x.NeedsBackfill).HasDefaultValue(false);
            entity.HasIndex(x => new { x.State, x.NextAttemptAt });
            entity.HasIndex(x => x.SecurityRiskLevel);
            entity.HasIndex(x => new { x.NextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_site_proj_pending_lease")
                .HasFilter("\"State\" IN (0, 1)");
            entity.HasIndex(x => new { x.PolicyVersion, x.NextAttemptAt })
                .HasDatabaseName("ix_site_proj_policy_outdated")
                .HasFilter("\"State\" = 2");
            entity.HasIndex(x => x.UpdatedAt)
                .HasDatabaseName("ix_site_proj_backfill_queue")
                .HasFilter("\"NeedsBackfill\" = true");
            entity.HasIndex(x => new { x.LexicalNextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_site_proj_lexical_pending")
                .HasFilter("\"LexicalState\" IN (0, 1)");
            entity.HasIndex(x => new { x.LexicalPolicyVersion, x.NextAttemptAt })
                .HasDatabaseName("ix_site_proj_lexical_policy_outdated")
                .HasFilter("\"LexicalState\" = 2 AND \"LexicalErrorCode\" IS NULL");
            entity.HasIndex(x => new { x.EnrichmentNextAttemptAt, x.UpdatedAt })
                .HasDatabaseName("ix_site_proj_enrichment_pending")
                .HasFilter("\"EnrichmentState\" IN (0, 1)");
            entity.HasIndex(x => x.ExtractedText).HasMethod("gin").HasOperators("gin_trgm_ops");
            entity.HasIndex(x => x.Summary).HasMethod("gin").HasOperators("gin_trgm_ops");
        });
        modelBuilder.Entity<SearchDocument>(entity =>
        {
            entity.ToTable("search_documents", table =>
            {
                table.HasCheckConstraint(
                    "ck_search_docs_resource_type",
                    """ "ResourceType" IN ('workspace', 'project', 'requirement', 'task', 'document', 'asset', 'site') """);
                table.HasCheckConstraint(
                    "ck_search_docs_security_risk",
                    """ "SecurityRiskLevel" IN ('none', 'high') """);
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ResourceType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.CanonicalPath).HasMaxLength(1024);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.SnippetSource).HasMaxLength(2000).IsRequired().HasDefaultValue("");
            entity.Property(x => x.Tags).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.Status).HasMaxLength(32);
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16).HasDefaultValue("none").IsRequired();
            entity.Property(x => x.SearchVector).HasColumnType("tsvector").IsRequired();
            entity.HasIndex(x => new { x.ResourceType, x.ResourceId })
                .HasDatabaseName("ux_search_docs_resource")
                .IsUnique();
            entity.HasIndex(x => x.SearchVector)
                .HasDatabaseName("ix_search_docs_vector_gin")
                .HasMethod("gin");
            entity.HasIndex(x => x.Tags)
                .HasDatabaseName("ix_search_docs_tags_gin")
                .HasMethod("gin");
            entity.HasIndex(x => new { x.ResourceType, x.ContainerId, x.UpdatedAt })
                .HasDatabaseName("ix_search_docs_container_type_updated")
                .IsDescending(false, false, true);
        });
        modelBuilder.Entity<IndexRun>(entity =>
        {
            entity.ToTable("index_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ResourceType).HasMaxLength(10).IsRequired();
            entity.Property(x => x.ResourceName).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Model).HasMaxLength(100);
            entity.Property(x => x.ErrorCode).HasMaxLength(100);
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16);
            entity.Property(x => x.SecurityCategories).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.SecurityFindingsJson).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.StartedAt, x.Id });
            entity.HasIndex(x => new { x.ResourceType, x.ResourceId, x.Outcome });
            entity.HasIndex(x => new { x.SecurityRiskLevel, x.StartedAt });
            entity.HasIndex(x => new { x.ResourceType, x.StartedAt })
                .HasDatabaseName("ix_index_runs_running_started")
                .HasFilter("\"Outcome\" = 0");
        });
        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AuthMethod).HasMaxLength(16).IsRequired();
            entity.Property(x => x.ClientId).HasMaxLength(256);
            entity.Property(x => x.Method).HasMaxLength(8).IsRequired();
            entity.Property(x => x.Path).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.TraceId).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(16);
            entity.Property(x => x.ResourceType).HasMaxLength(64);
            entity.Property(x => x.Outcome).HasMaxLength(24);
            entity.Property(x => x.ReasonCode).HasMaxLength(64);
            entity.Property(x => x.ChangeDetailsJson).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.OccurredAt, x.Id });
            entity.HasIndex(x => new { x.ActorUserId, x.OccurredAt });
        });
        modelBuilder.Entity<Site>(entity =>
        {
            entity.ToTable("sites", table =>
            {
                table.HasCheckConstraint("ck_site_custom_subdomain",
                    "\"CustomSubdomain\" IS NULL OR \"CustomSubdomain\" ~ '^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$'");
            });
            entity.HasKey(x => x.Id);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.CustomSubdomain).HasMaxLength(63);
            entity.Property(x => x.CspPolicyJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.OwnerUserId);
            entity.HasIndex(x => x.CustomSubdomain)
                .HasDatabaseName("ix_sites_custom_subdomain")
                .IsUnique()
                .HasFilter("\"CustomSubdomain\" IS NOT NULL");
        });
        modelBuilder.Entity<SiteRelease>(entity =>
        {
            entity.ToTable("site_releases");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SecurityRiskLevel).HasMaxLength(16).HasDefaultValue("none").IsRequired();
            entity.Property(x => x.SecurityCategories).HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.Property(x => x.SecurityFindingsJson).HasColumnType("jsonb");
            entity.Property(x => x.SecurityTags).HasDefaultValueSql("'{}'::text[]").IsRequired();
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.SiteId, x.CreatedAt });
        });
        modelBuilder.Entity<SiteAsset>(entity =>
        {
            entity.ToTable("site_assets");
            entity.HasKey(x => x.Id);
            entity.HasOne<SiteRelease>().WithMany().HasForeignKey(x => x.SiteReleaseId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Path).HasMaxLength(500).IsRequired();
            entity.Property(x => x.NormalizedPath).HasMaxLength(500).IsRequired();
            entity.Property(x => x.BlobKey).HasMaxLength(200).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.SiteReleaseId, x.NormalizedPath }).IsUnique();
        });
        modelBuilder.Entity<SiteAccessTicket>(entity =>
        {
            entity.ToTable("site_access_tickets");
            entity.HasKey(x => x.Id);
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SecurityStamp).HasMaxLength(200).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<HtmlPreviewTicket>(entity =>
        {
            entity.ToTable("html_preview_tickets");
            entity.HasKey(x => x.Id);
            entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileNode>().WithMany().HasForeignKey(x => x.FileNodeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.BridgeNonce).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Theme).HasMaxLength(16).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<SiteBrowserSession>(entity =>
        {
            entity.ToTable("site_browser_sessions");
            entity.HasKey(x => x.Id);
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SecurityStamp).HasMaxLength(200).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.ExpiresAt });
        });
        modelBuilder.Entity<SitePublicLink>(entity =>
        {
            entity.ToTable("site_public_links");
            entity.HasKey(x => x.Id);
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Slug).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CodeHash).HasMaxLength(150);
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasIndex(x => new { x.SiteId, x.CreatedAt });
        });
        modelBuilder.Entity<SitePublicSession>(entity =>
        {
            entity.ToTable("site_public_sessions");
            entity.HasKey(x => x.Id);
            entity.HasOne<SitePublicLink>().WithMany().HasForeignKey(x => x.LinkId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<SiteSubdomainReservation>(entity =>
        {
            entity.ToTable("site_subdomain_reservations");
            entity.HasKey(x => x.Subdomain);
            entity.Property(x => x.Subdomain).HasMaxLength(63).IsRequired();
            entity.HasIndex(x => x.CooldownUntil);
        });
        modelBuilder.Entity<SitePublicTicket>(entity =>
        {
            entity.ToTable("site_public_tickets");
            entity.HasKey(x => x.Id);
            entity.HasOne<SitePublicLink>().WithMany().HasForeignKey(x => x.LinkId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => x.ExpiresAt);
        });
        modelBuilder.Entity<DiscussionThread>(entity =>
        {
            entity.ToTable("discussion_threads", table =>
            {
                table.HasCheckConstraint("ck_discussion_anchor_kind", "\"AnchorKind\" IN (0,1)");
                table.HasCheckConstraint("ck_discussion_anchor_state", "\"AnchorState\" IN (0,1,2,3)");
                table.HasCheckConstraint("ck_discussion_thread_state", "\"State\" IN (0,1,2)");
                table.HasCheckConstraint("ck_discussion_anchor_bounds",
                    "\"AnchorStart\" IS NULL OR (\"AnchorStart\" >= 0 AND \"AnchorEnd\" > \"AnchorStart\")");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.NormalizationProfile).HasMaxLength(32).IsRequired();
            entity.Property(x => x.NormalizedTextSha256).HasMaxLength(64);
            entity.Property(x => x.BlockKey).HasMaxLength(64);
            entity.Property(x => x.BlockTextSha256).HasMaxLength(64);
            entity.Property(x => x.AnchorExact).HasColumnType("text");
            entity.Property(x => x.AnchorPrefix).HasColumnType("text");
            entity.Property(x => x.AnchorSuffix).HasColumnType("text");
            entity.Property(x => x.ResolvedBlockKey).HasMaxLength(64);
            entity.Property(x => x.AnchorCheckedProfile).HasMaxLength(32);
            entity.HasIndex(x => new { x.WorkspaceId, x.FileNodeId, x.DeletedAt, x.LastActivityAt, x.Id })
                .IsDescending(false, false, false, true, true)
                .HasDatabaseName("ix_discussion_threads_node_activity");
            entity.HasIndex(x => new { x.FileNodeId, x.ClientThreadId }).IsUnique()
                .HasFilter("\"ClientThreadId\" IS NOT NULL AND \"DeletedAt\" IS NULL");
            entity.HasIndex(x => new { x.FileNodeId, x.AnchorCheckedRevisionId })
                .HasDatabaseName("ix_discussion_threads_anchor_check")
                .HasFilter("\"DeletedAt\" IS NULL");
        });
        modelBuilder.Entity<DiscussionComment>(entity =>
        {
            entity.ToTable("discussion_comments", table => table.HasCheckConstraint(
                "ck_discussion_deletion_kind", "\"DeletionKind\" IS NULL OR \"DeletionKind\" IN (1,2)"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<DiscussionThread>().WithMany().HasForeignKey(x => x.ThreadId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.DeletedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.AuthorDisplayName).HasMaxLength(200).IsRequired();
            entity.Property(x => x.BodyText).HasColumnType("text").IsRequired();
            entity.HasIndex(x => new { x.ThreadId, x.ClientCommentId }).IsUnique()
                .HasFilter("\"ClientCommentId\" IS NOT NULL");
            entity.HasIndex(x => new { x.ThreadId, x.CreatedAt, x.Id });
            entity.HasIndex(x => new { x.AuthorUserId, x.CreatedAt });
        });
        modelBuilder.Entity<DiscussionTextProjection>(entity =>
        {
            entity.ToTable("discussion_text_projections");
            entity.HasKey(x => new { x.RevisionId, x.Profile });
            entity.HasOne<FileRevision>().WithMany().HasForeignKey(x => x.RevisionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Profile).HasMaxLength(32);
            entity.Property(x => x.NormalizedText).HasColumnType("text").IsRequired();
            entity.Property(x => x.BlocksJson).HasColumnType("text").IsRequired();
            entity.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
        });
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreApplication>(entity =>
        {
            entity.Property(x => x.ClientId).HasMaxLength(512);
        });
        modelBuilder.Entity<OAuthAuthorizationRequest>(entity =>
        {
            entity.ToTable("oauth_authorization_requests");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RequestHandle).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ClientId).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ClientName).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ClientKind).HasMaxLength(16).IsRequired();
            entity.Property(x => x.RedirectUri).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.Resource).HasMaxLength(512);
            entity.Property(x => x.ScopesJson).HasColumnType("text").IsRequired();
            entity.Property(x => x.RawParametersJson).HasColumnType("text").IsRequired();
            entity.Property(x => x.Decision).HasMaxLength(16);
            entity.Property(x => x.GrantedScopesJson).HasColumnType("text");
            entity.Property(x => x.ClientLabel).HasMaxLength(100);
            entity.Property(x => x.ConsentTokenHash).HasMaxLength(64);
            entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ApprovedByUserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => x.RequestHandle).IsUnique();
            entity.HasIndex(x => x.ConsentTokenHash).IsUnique()
                .HasFilter("\"ConsentTokenHash\" IS NOT NULL");
            entity.HasIndex(x => x.ExpiresAt);
        });
    }
}
