using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSearchAndWorkerEfficiencyIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_log_archive_run_state_state",
                table: "log_archive_run_states");

            migrationBuilder.AddColumn<bool>(
                name: "NeedsBackfill",
                table: "site_search_projections",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsBackfill",
                table: "file_search_projections",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE file_search_projections AS projection
                SET "NeedsBackfill" = true
                FROM file_nodes AS node
                WHERE node."Id" = projection."FileNodeId"
                    AND projection."State" = 2
                    AND projection."SecurityScannedAt" IS NOT NULL
                    AND projection."SecurityRiskLevel" = 'none'
                    AND (projection."LastErrorCode" IS NULL OR projection."LastErrorCode" = 'model_not_configured')
                    AND node."DeletedAt" IS NULL
                    AND node."Kind" IN (1, 2)
                    AND node."CurrentRevisionId" IS NOT NULL
                    AND node."CurrentRevisionId" = projection."IndexedRevisionId"
                    AND projection."TargetRevisionId" = node."CurrentRevisionId"
                    AND NOT EXISTS (
                        SELECT 1 FROM file_search_chunks AS chunk
                        WHERE chunk."FileNodeId" = node."Id"
                            AND chunk."RevisionId" = node."CurrentRevisionId"
                    );
                """);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ScheduleEnd",
                table: "project_tasks",
                type: "date",
                nullable: true,
                computedColumnSql: "COALESCE(\"DueDate\", \"PlannedStartDate\")",
                stored: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ScheduleStart",
                table: "project_tasks",
                type: "date",
                nullable: true,
                computedColumnSql: "COALESCE(\"PlannedStartDate\", \"DueDate\")",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_release_entries_root_seq",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "RootSeq", "Kind" });

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_backfill_queue",
                table: "site_search_projections",
                column: "UpdatedAt",
                filter: "\"NeedsBackfill\" = true");

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_pending_lease",
                table: "site_search_projections",
                columns: new[] { "NextAttemptAt", "UpdatedAt" },
                filter: "\"State\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_policy_outdated",
                table: "site_search_projections",
                columns: new[] { "PolicyVersion", "NextAttemptAt" },
                filter: "\"State\" = 2");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_status_cat_due",
                table: "project_tasks",
                columns: new[] { "ProjectId", "StatusCategory", "DueDate", "Id" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_ungrouped",
                table: "project_tasks",
                columns: new[] { "ProjectId", "StatusCategory", "DueDate", "Id" },
                filter: "\"RequirementId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_updated",
                table: "project_tasks",
                columns: new[] { "ProjectId", "UpdatedAt", "Id" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_schedule_span",
                table: "project_tasks",
                columns: new[] { "ProjectId", "ScheduleEnd", "ScheduleStart", "Id" },
                filter: "\"StatusCategory\" IN ('todo', 'in_progress')");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_updated_id",
                table: "project_tasks",
                columns: new[] { "UpdatedAt", "Id" },
                descending: new[] { true, false });

            migrationBuilder.CreateIndex(
                name: "ix_requirements_updated_id",
                table: "project_requirements",
                columns: new[] { "UpdatedAt", "Id" },
                descending: new[] { true, false });

            migrationBuilder.AddCheckConstraint(
                name: "ck_log_archive_run_state_state",
                table: "log_archive_run_states",
                sql: "\"State\" IN ('running', 'completed', 'partial', 'failed')");

            migrationBuilder.CreateIndex(
                name: "ix_index_runs_running_started",
                table: "index_runs",
                columns: new[] { "ResourceType", "StartedAt" },
                filter: "\"Outcome\" = 0");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_backfill_queue",
                table: "file_search_projections",
                column: "UpdatedAt",
                filter: "\"NeedsBackfill\" = true");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_pending_lease",
                table: "file_search_projections",
                columns: new[] { "NextAttemptAt", "UpdatedAt" },
                filter: "\"State\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_policy_outdated",
                table: "file_search_projections",
                columns: new[] { "PolicyVersion", "NextAttemptAt" },
                filter: "\"State\" = 2");

            migrationBuilder.CreateIndex(
                name: "ix_discussion_threads_anchor_check",
                table: "discussion_threads",
                columns: new[] { "FileNodeId", "AnchorCheckedRevisionId" },
                filter: "\"DeletedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_release_entries_root_seq",
                table: "software_release_entries");

            migrationBuilder.DropIndex(
                name: "ix_site_proj_backfill_queue",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_site_proj_pending_lease",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_site_proj_policy_outdated",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_tasks_project_status_cat_due",
                table: "project_tasks");

            migrationBuilder.DropIndex(
                name: "ix_tasks_project_ungrouped",
                table: "project_tasks");

            migrationBuilder.DropIndex(
                name: "ix_tasks_project_updated",
                table: "project_tasks");

            migrationBuilder.DropIndex(
                name: "ix_tasks_schedule_span",
                table: "project_tasks");

            migrationBuilder.DropIndex(
                name: "ix_tasks_updated_id",
                table: "project_tasks");

            migrationBuilder.DropIndex(
                name: "ix_requirements_updated_id",
                table: "project_requirements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_log_archive_run_state_state",
                table: "log_archive_run_states");

            migrationBuilder.DropIndex(
                name: "ix_index_runs_running_started",
                table: "index_runs");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_backfill_queue",
                table: "file_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_pending_lease",
                table: "file_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_policy_outdated",
                table: "file_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_discussion_threads_anchor_check",
                table: "discussion_threads");

            migrationBuilder.DropColumn(
                name: "ScheduleEnd",
                table: "project_tasks");

            migrationBuilder.DropColumn(
                name: "ScheduleStart",
                table: "project_tasks");

            migrationBuilder.DropColumn(
                name: "NeedsBackfill",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "NeedsBackfill",
                table: "file_search_projections");

            migrationBuilder.Sql("""
                UPDATE log_archive_run_states
                SET "State" = 'failed',
                    "LastError" = COALESCE("LastError", 'downgraded_from_partial')
                WHERE "State" = 'partial';
                """);

            migrationBuilder.AddCheckConstraint(
                name: "ck_log_archive_run_state_state",
                table: "log_archive_run_states",
                sql: "\"State\" IN ('running', 'completed', 'failed')");
        }
    }
}
