using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class VaultRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vault_consumer_bindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    RecoveryIsolated = table.Column<bool>(type: "boolean", nullable: false),
                    RequirePairing = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_consumer_bindings", x => x.Id);
                    table.CheckConstraint("ck_consumer_single", "\"Id\" = 1 AND \"Source\" IN ('Legacy','Disabled','VaultManaged')");
                });

            migrationBuilder.InsertData(
                table: "vault_consumer_bindings",
                columns: new[] { "Id", "Generation", "RecoveryIsolated", "RequirePairing", "Source" },
                values: new object[] { 1, 0L, false, false, "Legacy" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vault_consumer_bindings");
        }
    }
}
