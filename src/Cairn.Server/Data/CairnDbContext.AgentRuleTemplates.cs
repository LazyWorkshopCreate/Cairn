using Cairn.Server.AgentInstructions;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext
{
    public DbSet<AgentRuleTemplate> AgentRuleTemplates => Set<AgentRuleTemplate>();

    private static void ConfigureAgentRuleTemplates(ModelBuilder modelBuilder)
    {
        var template = modelBuilder.Entity<AgentRuleTemplate>();
        template.ToTable("agent_rule_templates", table =>
        {
            table.HasCheckConstraint("ck_agent_rule_templates_builtin", """
                CASE WHEN "IsBuiltIn" THEN "TemplateKey" IS NOT NULL AND "BaselineVersion" IS NOT NULL
                     ELSE "TemplateKey" IS NULL AND "BaselineVersion" IS NULL END
                """);
            table.HasCheckConstraint("ck_agent_rule_templates_baseline", """ "BaselineVersion" >= 1 """);
            table.HasCheckConstraint("ck_agent_rule_templates_kind", """ "ResourceKind" IN ('workspace', 'project', 'site') """);
            table.HasCheckConstraint("ck_agent_rule_templates_name", """ length(btrim("Name")) BETWEEN 1 AND 120 """);
            table.HasCheckConstraint("ck_agent_rule_templates_category", """ length(btrim("Category")) BETWEEN 1 AND 60 """);
            table.HasCheckConstraint("ck_agent_rule_templates_content",
                """ length("Content") BETWEEN 1 AND 20000 AND "Content" ~ '[^[:space:]]' """);
            table.HasCheckConstraint("ck_agent_rule_templates_version", """ "Version" >= 1 """);
        });
        template.Property(row => row.TemplateKey).HasMaxLength(64);
        template.Property(row => row.ResourceKind).HasMaxLength(16);
        template.Property(row => row.Category).HasMaxLength(64);
        template.Property(row => row.Name).HasMaxLength(120);
        template.Property(row => row.NormalizedName).HasMaxLength(120);
        template.Property(row => row.Description).HasMaxLength(500).HasDefaultValue(string.Empty);
        template.Property(row => row.SortOrder).HasDefaultValue(100).HasSentinel(100);
        template.Property(row => row.IsEnabled).HasDefaultValue(true);
        template.Property(row => row.IsBuiltIn).HasDefaultValue(false);
        template.Property(row => row.IsCustomized).HasDefaultValue(false);
        template.Property(row => row.Version).HasDefaultValue(1L).IsConcurrencyToken();
        template.HasOne<LocalOwner>().WithMany().HasForeignKey(row => row.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        template.HasOne<LocalOwner>().WithMany().HasForeignKey(row => row.UpdatedByUserId).OnDelete(DeleteBehavior.Restrict);
        template.HasIndex(row => row.TemplateKey).HasDatabaseName("ux_agent_rule_templates_key")
            .IsUnique().HasFilter(""" "TemplateKey" IS NOT NULL """);
        template.HasIndex(row => new { row.ResourceKind, row.NormalizedName }).HasDatabaseName("ux_agent_rule_templates_kind_name")
            .IsUnique().HasFilter(""" "DeletedAt" IS NULL """);
        template.HasIndex(row => new { row.ResourceKind, row.IsEnabled, row.SortOrder, row.Name })
            .HasDatabaseName("ix_agent_rule_templates_kind_enabled_sort").HasFilter(""" "DeletedAt" IS NULL """);
    }
}
