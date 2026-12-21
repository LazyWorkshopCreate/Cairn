using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDualLaneIndexingStates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EnrichmentAttempts",
                table: "site_search_projections",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "EnrichmentErrorCode",
                table: "site_search_projections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EnrichmentLeaseId",
                table: "site_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EnrichmentLeaseUntil",
                table: "site_search_projections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EnrichmentNextAttemptAt",
                table: "site_search_projections",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<short>(
                name: "EnrichmentState",
                table: "site_search_projections",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<string>(
                name: "FullContentHash",
                table: "site_search_projections",
                type: "char(64)",
                fixedLength: true,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LexicalAttempts",
                table: "site_search_projections",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LexicalErrorCode",
                table: "site_search_projections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LexicalLeaseId",
                table: "site_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LexicalLeaseUntil",
                table: "site_search_projections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LexicalNextAttemptAt",
                table: "site_search_projections",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "LexicalPolicyVersion",
                table: "site_search_projections",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LexicalReleaseId",
                table: "site_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "LexicalState",
                table: "site_search_projections",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<int>(
                name: "EnrichmentAttempts",
                table: "file_search_projections",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "EnrichmentErrorCode",
                table: "file_search_projections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EnrichmentLeaseId",
                table: "file_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EnrichmentLeaseUntil",
                table: "file_search_projections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EnrichmentNextAttemptAt",
                table: "file_search_projections",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<short>(
                name: "EnrichmentState",
                table: "file_search_projections",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<string>(
                name: "FullContentHash",
                table: "file_search_projections",
                type: "char(64)",
                fixedLength: true,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LexicalAttempts",
                table: "file_search_projections",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LexicalErrorCode",
                table: "file_search_projections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LexicalLeaseId",
                table: "file_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LexicalLeaseUntil",
                table: "file_search_projections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LexicalNextAttemptAt",
                table: "file_search_projections",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "LexicalPolicyVersion",
                table: "file_search_projections",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LexicalRevisionId",
                table: "file_search_projections",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "LexicalState",
                table: "file_search_projections",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.Sql("""
                UPDATE file_search_projections
                SET "LexicalNextAttemptAt" = "NextAttemptAt",
                    "EnrichmentNextAttemptAt" = "NextAttemptAt",
                    "LexicalState" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL THEN 2
                        ELSE 0
                    END,
                    "LexicalRevisionId" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL THEN "IndexedRevisionId"
                        ELSE NULL
                    END,
                    "LexicalPolicyVersion" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL AND char_length("PolicyVersion") <= 64 THEN "PolicyVersion"
                        ELSE NULL
                    END,
                    "LexicalErrorCode" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND "LastErrorCode" IN ('empty_text', 'no_chunks', 'stale_file')
                            THEN "LastErrorCode"
                        ELSE NULL
                    END,
                    "EnrichmentState" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND "GeneratedRevisionId" IS NOT NULL AND "GeneratedRevisionId" = "TargetRevisionId"
                            THEN 2
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND ("LastErrorCode" IN ('model_not_configured', 'empty_text', 'no_chunks', 'stale_file')
                                OR "SecurityRiskLevel" = 'high')
                            THEN 3
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            THEN 2
                        ELSE 0
                    END;

                UPDATE site_search_projections
                SET "LexicalNextAttemptAt" = "NextAttemptAt",
                    "EnrichmentNextAttemptAt" = "NextAttemptAt",
                    "LexicalState" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL THEN 2
                        ELSE 0
                    END,
                    "LexicalReleaseId" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL THEN "IndexedReleaseId"
                        ELSE NULL
                    END,
                    "LexicalPolicyVersion" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL AND char_length("PolicyVersion") <= 64 THEN "PolicyVersion"
                        ELSE NULL
                    END,
                    "LexicalErrorCode" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND "LastErrorCode" IN ('empty_text', 'no_chunks', 'stale_site')
                            THEN "LastErrorCode"
                        ELSE NULL
                    END,
                    "EnrichmentState" = CASE
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND "GeneratedReleaseId" IS NOT NULL AND "GeneratedReleaseId" = "TargetReleaseId"
                            THEN 2
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            AND ("LastErrorCode" IN ('model_not_configured', 'empty_text', 'no_chunks', 'stale_site')
                                OR "SecurityRiskLevel" = 'high')
                            THEN 3
                        WHEN "State" = 2 AND "SecurityScannedAt" IS NOT NULL
                            THEN 2
                        ELSE 0
                    END;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_enrichment_pending",
                table: "site_search_projections",
                columns: new[] { "EnrichmentNextAttemptAt", "UpdatedAt" },
                filter: "\"EnrichmentState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_lexical_pending",
                table: "site_search_projections",
                columns: new[] { "LexicalNextAttemptAt", "UpdatedAt" },
                filter: "\"LexicalState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_site_proj_lexical_policy_outdated",
                table: "site_search_projections",
                columns: new[] { "LexicalPolicyVersion", "NextAttemptAt" },
                filter: "\"LexicalState\" = 2 AND \"LexicalErrorCode\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_enrichment_pending",
                table: "file_search_projections",
                columns: new[] { "EnrichmentNextAttemptAt", "UpdatedAt" },
                filter: "\"EnrichmentState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_lexical_pending",
                table: "file_search_projections",
                columns: new[] { "LexicalNextAttemptAt", "UpdatedAt" },
                filter: "\"LexicalState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "ix_file_proj_lexical_policy_outdated",
                table: "file_search_projections",
                columns: new[] { "LexicalPolicyVersion", "NextAttemptAt" },
                filter: "\"LexicalState\" = 2 AND \"LexicalErrorCode\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_site_proj_enrichment_pending",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_site_proj_lexical_pending",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_site_proj_lexical_policy_outdated",
                table: "site_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_enrichment_pending",
                table: "file_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_lexical_pending",
                table: "file_search_projections");

            migrationBuilder.DropIndex(
                name: "ix_file_proj_lexical_policy_outdated",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentAttempts",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentErrorCode",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentLeaseId",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentLeaseUntil",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentNextAttemptAt",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentState",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "FullContentHash",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalAttempts",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalErrorCode",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalLeaseId",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalLeaseUntil",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalNextAttemptAt",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalPolicyVersion",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalReleaseId",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalState",
                table: "site_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentAttempts",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentErrorCode",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentLeaseId",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentLeaseUntil",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentNextAttemptAt",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "EnrichmentState",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "FullContentHash",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalAttempts",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalErrorCode",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalLeaseId",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalLeaseUntil",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalNextAttemptAt",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalPolicyVersion",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalRevisionId",
                table: "file_search_projections");

            migrationBuilder.DropColumn(
                name: "LexicalState",
                table: "file_search_projections");
        }
    }
}
