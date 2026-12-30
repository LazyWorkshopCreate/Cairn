using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class VaultSummaryGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vault_consumer_grants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: true),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Remaining = table.Column<int>(type: "integer", nullable: false),
                    Revoked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_consumer_grants", x => x.Id);
                    table.CheckConstraint("ck_consumer_scope", "num_nonnulls(\"WorkspaceId\", \"SiteId\") = 1 AND \"Remaining\" BETWEEN 0 AND 500");
                });

            migrationBuilder.CreateTable(
                name: "vault_consumer_work",
                columns: table => new
                {
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    GrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Admission = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_consumer_work", x => x.ResourceId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_vault_consumer_grants_Generation",
                table: "vault_consumer_grants",
                column: "Generation",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_vault_consumer_grants_SessionId",
                table: "vault_consumer_grants",
                column: "SessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vault_consumer_grants");

            migrationBuilder.DropTable(
                name: "vault_consumer_work");
        }
    }
}
