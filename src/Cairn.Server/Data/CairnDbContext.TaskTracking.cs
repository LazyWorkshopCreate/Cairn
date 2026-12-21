using Cairn.Server.Analytics;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Releases;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectClosure> ProjectClosures => Set<ProjectClosure>();
    public DbSet<ProjectWorkspace> ProjectWorkspaces => Set<ProjectWorkspace>();
    public DbSet<ProjectSite> ProjectSites => Set<ProjectSite>();
    public DbSet<ProjectCommandReceipt> ProjectCommandReceipts => Set<ProjectCommandReceipt>();
    public DbSet<ProjectRequirement> ProjectRequirements => Set<ProjectRequirement>();
    public DbSet<RequirementOwner> RequirementOwners => Set<RequirementOwner>();
    public DbSet<RequirementReference> RequirementReferences => Set<RequirementReference>();
    public DbSet<RequirementCommandReceipt> RequirementCommandReceipts => Set<RequirementCommandReceipt>();
    public DbSet<ProjectTask> ProjectTasks => Set<ProjectTask>();
    public DbSet<ProjectTaskEvent> ProjectTaskEvents => Set<ProjectTaskEvent>();
    public DbSet<TaskReference> TaskReferences => Set<TaskReference>();
    public DbSet<TaskTag> TaskTags => Set<TaskTag>();
    public DbSet<TaskAttachment> TaskAttachments => Set<TaskAttachment>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<SoftwareRelease> SoftwareReleases => Set<SoftwareRelease>();
    public DbSet<SoftwareReleaseEntry> SoftwareReleaseEntries => Set<SoftwareReleaseEntry>();
    public DbSet<SoftwareReleaseCommandReceipt> SoftwareReleaseCommandReceipts => Set<SoftwareReleaseCommandReceipt>();
    public DbSet<AnalyticsReport> AnalyticsReports => Set<AnalyticsReport>();
    public DbSet<AnalyticsDashboard> AnalyticsDashboards => Set<AnalyticsDashboard>();
    public DbSet<AnalyticsDashboardCard> AnalyticsDashboardCards => Set<AnalyticsDashboardCard>();
    public DbSet<AnalyticsCommand> AnalyticsCommands => Set<AnalyticsCommand>();

    public static DateOnly DateTruncShanghai(string grain, DateTimeOffset value) =>
        throw new NotSupportedException("Use this function in a database query.");

    public static DateOnly DateTruncDate(string grain, DateOnly? value) =>
        throw new NotSupportedException("Use this function in a database query.");

    private static void ConfigureTaskTracking(ModelBuilder model)
    {
        model.HasDbFunction(typeof(CairnDbContext).GetMethod(nameof(DateTruncShanghai))!)
            .HasName("task_date_trunc_shanghai").HasSchema("public");
        model.HasDbFunction(typeof(CairnDbContext).GetMethod(nameof(DateTruncDate))!)
            .HasName("task_date_trunc_date").HasSchema("public");
        ConfigureProjects(model);
        ConfigureRequirements(model);
        ConfigureTasks(model);
        ConfigureReleases(model);
        ConfigureAnalytics(model);
    }

    private static void ConfigureRequirements(ModelBuilder model)
    {
        var req = model.Entity<ProjectRequirement>();
        req.ToTable("project_requirements", table =>
        {
            table.HasCheckConstraint("ck_project_requirements_status",
                "\"Status\" IN ('draft', 'active', 'completed', 'canceled')");
            table.HasCheckConstraint("ck_project_requirements_priority",
                "\"Priority\" IN ('low', 'medium', 'high', 'urgent')");
            table.HasCheckConstraint("ck_project_requirements_description_format",
                "\"DescriptionFormat\" IN ('markdown', 'html')");
        });
        req.HasKey(x => x.Id);
        req.HasAlternateKey(x => new { x.ProjectId, x.Id });
        req.Property(x => x.Title).HasMaxLength(160);
        req.Property(x => x.Description).HasColumnType("text");
        req.Property(x => x.DescriptionFormat).HasMaxLength(16).HasDefaultValue("markdown");
        req.Property(x => x.Status).HasMaxLength(24).HasDefaultValue("draft");
        req.Property(x => x.Priority).HasMaxLength(16).HasDefaultValue("medium");
        req.Property(x => x.TagsJson).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
        req.Property(x => x.Version).IsConcurrencyToken();
        req.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        req.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        req.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ClosedBy).OnDelete(DeleteBehavior.Restrict);
        req.HasIndex(x => new { x.ProjectId, x.Status, x.UpdatedAt, x.Id }, "ix_requirements_project_status_updated")
            .IsDescending(false, false, true, false);
        req.HasIndex(x => new { x.UpdatedAt, x.Id }, "ix_requirements_updated_id")
            .IsDescending(true, false);

        var owner = model.Entity<RequirementOwner>();
        owner.ToTable("requirement_owners");
        owner.HasKey(x => new { x.RequirementId, x.UserId });
        owner.HasOne<ProjectRequirement>().WithMany().HasForeignKey(x => x.RequirementId).OnDelete(DeleteBehavior.Cascade);
        owner.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        owner.HasIndex(x => new { x.UserId, x.RequirementId });

        var rref = model.Entity<RequirementReference>();
        rref.ToTable("requirement_references");
        rref.HasKey(x => x.Id);
        rref.HasOne<ProjectRequirement>().WithMany().HasForeignKey(x => new { x.ProjectId, x.RequirementId })
            .HasPrincipalKey(x => new { x.ProjectId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        rref.HasIndex(x => new { x.RequirementId, x.WorkspaceId, x.NodeId }).IsUnique();

        var receipt = model.Entity<RequirementCommandReceipt>();
        receipt.ToTable("requirement_command_receipts");
        receipt.HasKey(x => new { x.ActorId, x.ClientRequestId });
        receipt.Property(x => x.IntentHash).HasColumnType("char(64)");
        receipt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        receipt.HasIndex(x => x.CreatedAt);
    }

    private static void ConfigureProjects(ModelBuilder model)
    {
        var project = model.Entity<Project>();
        project.ToTable("projects");
        project.HasKey(x => x.Id);
        project.Property(x => x.Name).HasMaxLength(120);
        project.Property(x => x.Description).HasMaxLength(1000);
        project.Property(x => x.MetadataVersion).IsConcurrencyToken();
        project.HasOne<Project>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        project.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        project.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        project.HasIndex(x => x.NormalizedName).IsUnique().HasFilter("\"ParentId\" IS NULL AND \"ArchivedAt\" IS NULL");
        project.HasIndex(x => new { x.ParentId, x.NormalizedName }).IsUnique()
            .HasFilter("\"ParentId\" IS NOT NULL AND \"ArchivedAt\" IS NULL");
        project.HasIndex(x => x.OwnerUserId);

        var closure = model.Entity<ProjectClosure>();
        closure.ToTable("project_closures", t => t.HasCheckConstraint("ck_project_closures_depth", "\"Depth\" >= 0"));
        closure.HasKey(x => new { x.AncestorId, x.DescendantId });
        closure.HasIndex(x => new { x.DescendantId, x.AncestorId });
        closure.HasOne<Project>().WithMany().HasForeignKey(x => x.AncestorId).OnDelete(DeleteBehavior.Restrict);
        closure.HasOne<Project>().WithMany().HasForeignKey(x => x.DescendantId).OnDelete(DeleteBehavior.Restrict);

        var workspace = model.Entity<ProjectWorkspace>();
        workspace.ToTable("project_workspaces");
        workspace.HasKey(x => new { x.ProjectId, x.WorkspaceId });
        workspace.HasIndex(x => x.WorkspaceId);
        workspace.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        workspace.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        var site = model.Entity<ProjectSite>();
        site.ToTable("project_sites");
        site.HasKey(x => new { x.ProjectId, x.SiteId });
        site.HasIndex(x => x.SiteId);
        site.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        site.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);

        var receipt = model.Entity<ProjectCommandReceipt>();
        receipt.ToTable("project_command_receipts");
        receipt.HasKey(x => new { x.ActorId, x.ClientRequestId });
        receipt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        receipt.Property(x => x.IntentHash).HasColumnType("char(64)");
    }

    private static void ConfigureTasks(ModelBuilder model)
    {
        const string open = "\"StatusCategory\" IN ('todo', 'in_progress')";
        var task = model.Entity<ProjectTask>();
        task.ToTable("project_tasks", table =>
        {
            table.HasCheckConstraint("ck_project_tasks_dates", "\"PlannedStartDate\" IS NULL OR \"DueDate\" IS NULL OR \"PlannedStartDate\" <= \"DueDate\"");
            table.HasCheckConstraint("ck_project_tasks_status_key", "\"Status\" ~ '^[a-z][a-z0-9_]{1,31}$'");
            table.HasCheckConstraint("ck_project_tasks_status_category", "\"StatusCategory\" IN ('todo', 'in_progress', 'done', 'canceled')");
            table.HasCheckConstraint("ck_project_tasks_description_format", "\"DescriptionFormat\" IN ('markdown', 'html')");
            table.HasCheckConstraint("ck_project_tasks_cancel_reason_format", "\"CancelReasonFormat\" IS NULL OR \"CancelReasonFormat\" IN ('markdown', 'html')");
            table.HasCheckConstraint("ck_project_tasks_estimated_points", "\"EstimatedPoints\" IS NULL OR (\"EstimatedPoints\" >= 0 AND \"EstimatedPoints\" <= 10000)");
            table.HasCheckConstraint("ck_project_tasks_spent_points", "\"SpentPoints\" >= 0");
        });
        task.HasKey(x => x.Id);
        task.HasAlternateKey(x => new { x.ProjectId, x.Id });
        task.Property(x => x.Title).HasMaxLength(120);
        task.Property(x => x.Description).HasColumnType("text");
        task.Property(x => x.DescriptionFormat).HasMaxLength(16).HasDefaultValue("markdown");
        task.Property(x => x.Status).HasMaxLength(32).HasDefaultValue("todo");
        task.Property(x => x.StatusCategory).HasMaxLength(16).HasDefaultValue("todo");
        task.Property(x => x.CancelReason).HasColumnType("text");
        task.Property(x => x.CancelReasonFormat).HasMaxLength(16);
        task.Property(x => x.EstimatedPoints).HasColumnType("numeric(8,1)");
        task.Property(x => x.SpentPoints).HasColumnType("numeric(10,1)").HasDefaultValue(0m);
        task.Property(x => x.ScheduleStart)
            .HasComputedColumnSql("""COALESCE("PlannedStartDate", "DueDate")""", stored: true);
        task.Property(x => x.ScheduleEnd)
            .HasComputedColumnSql("""COALESCE("DueDate", "PlannedStartDate")""", stored: true);
        task.Property(x => x.Version).IsConcurrencyToken();
        task.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        task.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.AssigneeId).OnDelete(DeleteBehavior.Restrict);
        task.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        task.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ClosedBy).OnDelete(DeleteBehavior.Restrict);
        task.HasIndex(x => new { x.ProjectId, x.DueDate, x.Id }, "ix_tasks_project_open")
            .IncludeProperties(x => new { x.PlannedStartDate, x.Status, x.StatusCategory, x.AssigneeId }).HasFilter(open);
        task.HasIndex(x => new { x.AssigneeId, x.DueDate, x.Id }, "ix_tasks_assignee_open")
            .IncludeProperties(x => new { x.PlannedStartDate, x.Status, x.StatusCategory, x.ProjectId }).HasFilter(open);
        task.HasIndex(x => new { x.ProjectId, x.DueDate, x.Id }, "ix_tasks_project_gantt")
            .IncludeProperties(x => new { x.PlannedStartDate, x.Status });
        task.HasIndex(x => new { x.AssigneeId, x.DueDate, x.Id }, "ix_tasks_assignee_gantt")
            .IncludeProperties(x => new { x.PlannedStartDate, x.Status });
        task.HasIndex(x => new { x.ProjectId, x.Status, x.DueDate, x.Id });
        task.HasIndex(x => new { x.AssigneeId, x.Status, x.DueDate, x.Id });
        task.HasIndex(x => new { x.DueDate, x.Id })
            .IncludeProperties(x => new { x.ProjectId, x.PlannedStartDate, x.Status, x.StatusCategory, x.AssigneeId }).HasFilter(open);
        task.HasIndex(x => new { x.Status, x.DueDate, x.Id }).IncludeProperties(x => x.ProjectId);
        task.HasIndex(x => new { x.ProjectId, x.Status, x.UpdatedAt }, "ix_tasks_project_open_updated").HasFilter(open);
        task.HasIndex(x => new { x.ProjectId, x.RequirementId, x.StatusCategory, x.DueDate, x.Id }, "ix_tasks_project_requirement")
            .HasFilter("\"RequirementId\" IS NOT NULL");
        task.HasIndex(x => x.RequirementId, "ix_tasks_requirement")
            .HasFilter("\"RequirementId\" IS NOT NULL");
        task.HasIndex(x => new { x.ProjectId, x.UpdatedAt, x.Id }, "ix_tasks_project_updated")
            .IsDescending(false, true, false);
        task.HasIndex(x => new { x.UpdatedAt, x.Id }, "ix_tasks_updated_id")
            .IsDescending(true, false);
        task.HasIndex(x => new { x.ProjectId, x.StatusCategory, x.DueDate, x.Id }, "ix_tasks_project_status_cat_due");
        task.HasIndex(x => new { x.ProjectId, x.StatusCategory, x.DueDate, x.Id }, "ix_tasks_project_ungrouped")
            .HasFilter("\"RequirementId\" IS NULL");
        task.HasIndex(x => new { x.ProjectId, x.ScheduleEnd, x.ScheduleStart, x.Id }, "ix_tasks_schedule_span")
            .HasFilter(open);

        var history = model.Entity<ProjectTaskEvent>();
        history.ToTable("project_task_events", table =>
        {
            table.HasCheckConstraint("ck_project_task_events_note_format", "\"NoteFormat\" IN ('markdown', 'html')");
            table.HasCheckConstraint("ck_project_task_events_points_delta",
                "\"PointsDelta\" IS NULL OR (\"Kind\" IN ('progress', 'transitioned', 'workflow_migrated') AND \"PointsDelta\" <> 0 AND \"PointsDelta\" >= -10000 AND \"PointsDelta\" <= 10000)");
        });
        history.HasKey(x => new { x.TaskId, x.Version });
        history.Property(x => x.Note).HasColumnType("text");
        history.Property(x => x.NoteFormat).HasMaxLength(16).HasDefaultValue("markdown");
        history.Property(x => x.NotePlainSummary).HasMaxLength(100);
        history.Property(x => x.PointsDelta).HasColumnType("numeric(8,1)");
        history.Property(x => x.Changes).HasColumnType("jsonb");
        history.Property(x => x.IntentHash).HasColumnType("char(64)");
        history.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.ProjectId, x.TaskId })
            .HasPrincipalKey(x => new { x.ProjectId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        history.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        history.HasIndex(x => new { x.ProjectId, x.ActorId, x.ClientRequestId }).IsUnique();
        history.HasIndex(x => new { x.TaskId, x.Version }).IsDescending(false, true)
            .HasFilter("\"Note\" IS NOT NULL AND \"Kind\" IN ('progress', 'transitioned')");
        history.HasIndex(x => new { x.ProjectId, x.At }, "ix_task_events_points_project_at")
            .HasFilter("\"PointsDelta\" IS NOT NULL");

        var reference = model.Entity<TaskReference>();
        reference.ToTable("task_references", t => t.HasCheckConstraint("ck_task_references_kind", """
            CASE "Kind"
                WHEN 'document' THEN "WorkspaceId" IS NOT NULL AND "NodeId" IS NOT NULL
                    AND num_nonnulls("RepositoryUrl", "CommitSha", "RepoPath", "LineStart", "LineEnd", "Permalink", "ReleaseId", "ResultId") = 0
                WHEN 'git' THEN "RepositoryUrl" IS NOT NULL AND "CommitSha" IS NOT NULL
                    AND num_nonnulls("WorkspaceId", "NodeId", "ReleaseId", "ResultId") = 0
                    AND (("LineStart" IS NULL AND "LineEnd" IS NULL)
                         OR ("RepoPath" IS NOT NULL AND "LineStart" IS NOT NULL AND "LineStart" >= 1
                             AND ("LineEnd" IS NULL OR "LineEnd" >= "LineStart")))
                WHEN 'release' THEN "ReleaseId" IS NOT NULL
                    AND num_nonnulls("WorkspaceId", "NodeId", "RepositoryUrl", "CommitSha", "RepoPath", "LineStart", "LineEnd", "Permalink") = 0
                ELSE FALSE
            END
            """));
        reference.HasKey(x => x.Id);
        reference.Property(x => x.IdentityKey).HasColumnType("char(64)");
        reference.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.ProjectId, x.TaskId })
            .HasPrincipalKey(x => new { x.ProjectId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        reference.HasOne<SoftwareRelease>().WithMany().HasForeignKey(x => x.ReleaseId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_task_references_release");
        reference.HasOne<SoftwareReleaseEntry>().WithMany().HasForeignKey(x => new { x.ReleaseId, x.ResultId })
            .HasPrincipalKey(x => new { x.ReleaseId, x.Id }).OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("fk_task_references_release_result");
        reference.HasIndex(x => new { x.TaskId, x.Kind, x.IdentityKey }).IsUnique().HasFilter("\"RemovedVersion\" IS NULL");
        reference.HasIndex(x => new { x.ReleaseId, x.TaskId, x.ProjectId, x.ResultId })
            .HasFilter("\"RemovedVersion\" IS NULL AND \"Kind\" = 'release'");

        var tag = model.Entity<TaskTag>();
        tag.ToTable("task_tags", t => t.HasCheckConstraint("ck_task_tags_len",
            "char_length(\"Tag\") BETWEEN 1 AND 32 AND char_length(\"TagKey\") BETWEEN 1 AND 32 AND \"SortOrder\" >= 0"));
        tag.HasKey(x => new { x.TaskId, x.TagKey });
        tag.Property(x => x.TagKey).HasMaxLength(32);
        tag.Property(x => x.Tag).HasMaxLength(32);
        tag.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.ProjectId, x.TaskId })
            .HasPrincipalKey(x => new { x.ProjectId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        tag.HasIndex(x => new { x.ProjectId, x.TagKey, x.TaskId }, "ix_task_tags_project_key");
        tag.HasIndex(x => new { x.TagKey, x.TaskId }, "ix_task_tags_key");

        var attachment = model.Entity<TaskAttachment>();
        attachment.ToTable("task_attachments", t =>
        {
            t.HasCheckConstraint("ck_task_attachments_size", "\"SizeBytes\" > 0");
            t.HasCheckConstraint("ck_task_attachments_preview_kind", "\"PreviewKind\" IN ('image', 'html_sandbox', 'text', 'media', 'none')");
            t.HasCheckConstraint("ck_task_attachments_scope", """
                CASE "ScopeKind"
                    WHEN 'staged' THEN "RequirementId" IS NULL AND "TaskId" IS NULL AND "EventVersion" IS NULL
                        AND "AddedVersion" IS NULL AND "RemovedVersion" IS NULL AND "ExpiresAt" IS NOT NULL
                    WHEN 'task' THEN "RequirementId" IS NULL AND "TaskId" IS NOT NULL AND "EventVersion" IS NULL
                        AND "AddedVersion" IS NOT NULL
                        AND ("RemovedVersion" IS NULL OR "RemovedVersion" > "AddedVersion") AND "ExpiresAt" IS NULL
                    WHEN 'event' THEN "RequirementId" IS NULL AND "TaskId" IS NOT NULL AND "EventVersion" IS NOT NULL
                        AND "AddedVersion" = "EventVersion" AND "RemovedVersion" IS NULL AND "ExpiresAt" IS NULL
                    WHEN 'requirement' THEN "RequirementId" IS NOT NULL AND "TaskId" IS NULL AND "EventVersion" IS NULL
                        AND "AddedVersion" IS NOT NULL
                        AND ("RemovedVersion" IS NULL OR "RemovedVersion" > "AddedVersion") AND "ExpiresAt" IS NULL
                    ELSE FALSE
                END
                """);
        });
        attachment.HasKey(x => x.Id);
        attachment.Property(x => x.ScopeKind).HasMaxLength(16);
        attachment.Property(x => x.FileName).HasMaxLength(200);
        attachment.Property(x => x.ContentType).HasMaxLength(128);
        attachment.Property(x => x.PreviewKind).HasMaxLength(16).HasDefaultValue("none");
        attachment.Property(x => x.Sha256).HasColumnType("char(64)");
        attachment.Property(x => x.BlobKey).HasMaxLength(160);
        attachment.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        attachment.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UploadedBy).OnDelete(DeleteBehavior.Restrict);
        // Mixed-nullability composite FK ("ProjectId", "TaskId") is added in migration SQL as MATCH SIMPLE
        // rather than EF Fluent API so EF Core does not treat nullable TaskId as required on staged rows.
        attachment.HasOne<ProjectTaskEvent>().WithMany().HasForeignKey(x => new { x.TaskId, x.EventVersion })
            .HasPrincipalKey(x => new { x.TaskId, x.Version }).OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("fk_task_attachments_event");
        attachment.HasIndex(x => new { x.TaskId, x.AddedVersion, x.Id }, "ix_task_attachments_task_active")
            .HasFilter("\"ScopeKind\" = 'task' AND \"RemovedVersion\" IS NULL");
        attachment.HasIndex(x => new { x.TaskId, x.EventVersion, x.Id }, "ix_task_attachments_event")
            .HasFilter("\"ScopeKind\" = 'event'");
        attachment.HasIndex(x => new { x.RequirementId, x.AddedVersion, x.Id }, "ix_task_attachments_requirement_active")
            .HasFilter("\"ScopeKind\" = 'requirement' AND \"RemovedVersion\" IS NULL");
        attachment.HasIndex(x => x.ExpiresAt, "ix_task_attachments_staged_expires")
            .HasFilter("\"ScopeKind\" = 'staged'");
        attachment.HasIndex(x => new { x.ProjectId, x.UploadedBy, x.UploadedAt }, "ix_task_attachments_staged_uploader")
            .HasFilter("\"ScopeKind\" = 'staged'");

        var preference = model.Entity<UserPreference>();
        preference.ToTable("user_preferences");
        preference.HasKey(x => new { x.UserId, x.PreferenceKey });
        preference.Property(x => x.PreferenceKey).HasMaxLength(64);
        preference.Property(x => x.ValueJson).HasColumnType("jsonb");
        preference.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }

    private static void ConfigureReleases(ModelBuilder model)
    {
        var release = model.Entity<SoftwareRelease>();
        release.ToTable("software_releases");
        release.HasKey(x => x.Id);
        release.HasAlternateKey(x => new { x.ProjectId, x.Id });
        release.Property(x => x.Component).HasMaxLength(128);
        release.Property(x => x.VersionLabel).HasMaxLength(128);
        release.Property(x => x.VoidReason).HasMaxLength(1000);
        release.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        release.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.RegisteredBy).OnDelete(DeleteBehavior.Restrict);
        release.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.VoidedBy).OnDelete(DeleteBehavior.Restrict);
        release.HasIndex(x => new { x.ProjectId, x.ComponentKey, x.VersionKey }).IsUnique().HasFilter("\"VoidedAt\" IS NULL");
        release.HasIndex(x => new { x.ProjectId, x.RegisteredAt, x.Id }).IsDescending(false, true, true);
        release.HasIndex(x => new { x.RegisteredAt, x.Id }).IsDescending(true, true)
            .IncludeProperties(x => x.ProjectId).HasFilter("\"VoidedAt\" IS NULL");

        var entry = model.Entity<SoftwareReleaseEntry>();
        entry.ToTable("software_release_entries");
        entry.HasKey(x => x.Id);
        entry.HasAlternateKey(x => new { x.ReleaseId, x.Id });
        entry.HasIndex(x => new { x.ReleaseId, x.Seq }).IsUnique();
        entry.HasOne<SoftwareRelease>().WithMany().HasForeignKey(x => new { x.ProjectId, x.ReleaseId })
            .HasPrincipalKey(x => new { x.ProjectId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        entry.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        entry.HasOne<SoftwareRelease>().WithMany().HasForeignKey(x => x.RollbackToReleaseId).OnDelete(DeleteBehavior.Restrict);
        entry.Property(x => x.Environment).HasMaxLength(64);
        entry.Property(x => x.AttemptKey).HasMaxLength(256);
        entry.Property(x => x.Note).HasMaxLength(1000);
        entry.Property(x => x.CorrectionReason).HasMaxLength(1000);
        entry.HasIndex(x => new { x.ReleaseId, x.SupersedesId }).IsUnique().HasFilter("\"SupersedesId\" IS NOT NULL");
        entry.HasIndex(x => new { x.ReleaseId, x.ReplacesVoidId }).IsUnique().HasFilter("\"ReplacesVoidId\" IS NOT NULL");
        entry.HasIndex(x => new { x.ReleaseId, x.EnvironmentKey, x.OccurredAt, x.RootSeq })
            .IsDescending(false, false, true, true);
        entry.HasIndex(x => new { x.ReleaseId, x.EnvironmentKey, x.Seq }).IsDescending(false, false, true);
        entry.HasIndex(x => new { x.ProjectId, x.OccurredAt }).HasFilter("\"Kind\" = 'result'");
        entry.HasIndex(x => new { x.ReleaseId, x.RootSeq, x.Kind }, "ix_release_entries_root_seq");

        var receipt = model.Entity<SoftwareReleaseCommandReceipt>();
        receipt.ToTable("software_release_command_receipts");
        receipt.HasKey(x => new { x.ProjectId, x.ActorId, x.ClientRequestId });
        receipt.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        receipt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        receipt.Property(x => x.IntentHash).HasColumnType("char(64)");
    }

    private static void ConfigureAnalytics(ModelBuilder model)
    {
        var report = model.Entity<AnalyticsReport>();
        ConfigureAnalyticsDefinition(report, "analytics_reports");
        report.Property(x => x.SpecJson).HasColumnType("jsonb");
        ConfigureAnalyticsDefinition(model.Entity<AnalyticsDashboard>(), "analytics_dashboards");

        var card = model.Entity<AnalyticsDashboardCard>();
        card.ToTable("analytics_dashboard_cards");
        card.HasKey(x => x.CardId);
        card.Property(x => x.ScopeKey).HasMaxLength(40);
        card.Property(x => x.Title).HasMaxLength(120);
        card.HasOne<AnalyticsDashboard>().WithMany().HasForeignKey(x => new { x.ScopeKey, x.DashboardId })
            .HasPrincipalKey(x => new { x.ScopeKey, x.Id }).OnDelete(DeleteBehavior.Cascade);
        card.HasOne<AnalyticsReport>().WithMany().HasForeignKey(x => new { x.ScopeKey, x.ReportId })
            .HasPrincipalKey(x => new { x.ScopeKey, x.Id }).OnDelete(DeleteBehavior.Restrict);
        // The migration creates a deferred unique constraint on (DashboardId, Position) for card swaps.

        var command = model.Entity<AnalyticsCommand>();
        command.ToTable("analytics_commands");
        command.HasKey(x => new { x.ScopeKey, x.ActorId, x.ClientRequestId });
        command.Property(x => x.ScopeKey).HasMaxLength(40);
        command.Property(x => x.IntentHash).HasColumnType("char(64)");
        command.Property(x => x.InlineReportsJson).HasColumnType("jsonb");
        command.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureAnalyticsDefinition<T>(EntityTypeBuilder<T> entity, string tableName)
        where T : AnalyticsDefinition
    {
        entity.ToTable(tableName, table => table.HasCheckConstraint($"ck_{tableName}_scope", """
            ("ScopeKind" = 'project' AND "ProjectId" IS NOT NULL AND "OwnerUserId" IS NULL AND "ScopeKey" = 'p:' || "ProjectId"::text)
            OR ("ScopeKind" = 'personal_root' AND "ProjectId" IS NULL AND "OwnerUserId" IS NOT NULL AND "ScopeKey" = 'u:' || "OwnerUserId"::text)
            """));
        entity.HasKey(x => x.Id);
        entity.HasAlternateKey(x => new { x.ScopeKey, x.Id });
        entity.Property(x => x.ScopeKind).HasMaxLength(16);
        entity.Property(x => x.ScopeKey).HasMaxLength(40);
        entity.Property(x => x.Name).HasMaxLength(120);
        entity.Property(x => x.Version).IsConcurrencyToken();
        entity.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(x => new { x.ScopeKey, x.UpdatedAt, x.Id }).IsDescending(false, true, true);
    }
}
