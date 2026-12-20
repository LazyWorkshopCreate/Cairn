using Cairn.Server.AgentInstructions;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext
{
    public DbSet<ResourceAgentInstruction> ResourceAgentInstructions => Set<ResourceAgentInstruction>();

    private static void ConfigureAgentInstructions(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<ResourceAgentInstruction>();
        entity.ToTable("resource_agent_instructions", table =>
        {
            table.HasCheckConstraint("ck_resource_agent_instructions_kind",
                """ "ResourceKind" IN ('workspace', 'project', 'site') """);
            table.HasCheckConstraint("ck_resource_agent_instructions_version", """ "Version" >= 1 """);
            table.HasCheckConstraint("ck_resource_agent_instructions_target", """
                CASE "ResourceKind"
                    WHEN 'workspace' THEN "WorkspaceId" IS NOT NULL AND "ProjectId" IS NULL AND "SiteId" IS NULL
                    WHEN 'project' THEN "WorkspaceId" IS NULL AND "ProjectId" IS NOT NULL AND "SiteId" IS NULL
                    WHEN 'site' THEN "WorkspaceId" IS NULL AND "ProjectId" IS NULL AND "SiteId" IS NOT NULL
                    ELSE FALSE
                END
                """);
        });
        entity.HasKey(row => row.Id);
        entity.Property(row => row.ResourceKind).HasMaxLength(16);
        entity.Property(row => row.Content).HasDefaultValue(string.Empty);
        entity.Property(row => row.ContentSha256).HasColumnType("character(64)");
        entity.Property(row => row.Version).HasDefaultValue(1L).IsConcurrencyToken();
        entity.HasOne<Workspace>().WithMany().HasForeignKey(row => row.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Project>().WithMany().HasForeignKey(row => row.ProjectId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Site>().WithMany().HasForeignKey(row => row.SiteId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<LocalOwner>().WithMany().HasForeignKey(row => row.UpdatedByUserId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(row => row.WorkspaceId, "ux_resource_agent_instructions_workspace")
            .IsUnique().HasFilter(""" "WorkspaceId" IS NOT NULL """);
        entity.HasIndex(row => row.ProjectId, "ux_resource_agent_instructions_project")
            .IsUnique().HasFilter(""" "ProjectId" IS NOT NULL """);
        entity.HasIndex(row => row.SiteId, "ux_resource_agent_instructions_site")
            .IsUnique().HasFilter(""" "SiteId" IS NOT NULL """);
        entity.HasIndex(row => row.UpdatedByUserId).HasDatabaseName("ix_resource_agent_instructions_updated_by");
    }
}
