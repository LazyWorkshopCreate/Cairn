using Cairn.Server.Tasks;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext
{
    public DbSet<ProjectWorkflow> ProjectWorkflows => Set<ProjectWorkflow>();
    public DbSet<AutomationCommandReceipt> AutomationCommandReceipts => Set<AutomationCommandReceipt>();

    private static void ConfigureWorkflows(ModelBuilder model)
    {
        var workflow = model.Entity<ProjectWorkflow>();
        workflow.ToTable("project_workflows", t =>
        {
            t.HasCheckConstraint("ck_project_workflows_mode", "\"Mode\" IN ('inherit', 'custom')");
            t.HasCheckConstraint("ck_project_workflows_mode_def",
                "(\"Mode\" = 'inherit' AND \"DefinitionJson\" IS NULL) OR (\"Mode\" = 'custom' AND \"DefinitionJson\" IS NOT NULL)");
        });
        workflow.HasKey(x => x.ProjectId);
        workflow.Property(x => x.Mode).HasMaxLength(16).IsRequired();
        workflow.Property(x => x.PresetKey).HasMaxLength(32);
        workflow.Property(x => x.DefinitionJson).HasColumnType("jsonb");
        workflow.Property(x => x.Version).IsConcurrencyToken();
        workflow.HasOne<Project>().WithOne().HasForeignKey<ProjectWorkflow>(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        workflow.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.Restrict);

        var receipt = model.Entity<AutomationCommandReceipt>();
        receipt.ToTable("automation_command_receipts");
        receipt.HasKey(x => new { x.ActorId, x.ClientRequestId });
        receipt.Property(x => x.Operation).HasMaxLength(48).IsRequired();
        receipt.Property(x => x.IntentHash).HasColumnType("char(64)").IsRequired();
        receipt.Property(x => x.ResponseSnapshotJson).HasColumnType("jsonb").IsRequired();
        receipt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        receipt.HasIndex(x => x.CreatedAt, "ix_automation_command_receipts_created");
    }
}
