using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class PersonalVault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vault_audit_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Result = table.Column<string>(type: "text", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: true),
                    NoteId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Count = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "vault_items",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_items", x => x.Id);
                    table.CheckConstraint("ck_vault_status", "\"State\" IN ('active','trashed','purged')");
                });

            migrationBuilder.CreateTable(
                name: "vault_operation_receipts",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    NoteId = table.Column<Guid>(type: "uuid", nullable: true),
                    TargetVersion = table.Column<int>(type: "integer", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_operation_receipts", x => new { x.SessionId, x.Key });
                });

            migrationBuilder.CreateTable(
                name: "vault_setup_intents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    Origin = table.Column<string>(type: "text", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CodeHash = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_setup_intents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_vault_setup_intents_web_sessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "web_sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "vault_state",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    VaultId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    SlotId = table.Column<Guid>(type: "uuid", nullable: true),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    KeyCheck = table.Column<byte[]>(type: "bytea", nullable: true),
                    SessionEpoch = table.Column<long>(type: "bigint", nullable: false),
                    ConsumerEpoch = table.Column<long>(type: "bigint", nullable: false),
                    Salt = table.Column<byte[]>(type: "bytea", nullable: true),
                    Verifier = table.Column<byte[]>(type: "bytea", nullable: true),
                    Iterations = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_state", x => x.Id);
                    table.CheckConstraint("ck_vault_single", "\"Id\" = 1");
                    table.ForeignKey(
                        name: "FK_vault_state_local_owner_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "vault_item_versions",
                columns: table => new
                {
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReplacedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Format = table.Column<int>(type: "integer", nullable: false),
                    SlotId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    WrapNonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    WrappedKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    WrapTag = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_item_versions", x => new { x.ItemId, x.Version });
                    table.ForeignKey(
                        name: "FK_vault_item_versions_vault_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "vault_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "vault_note_links",
                columns: table => new
                {
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_note_links", x => new { x.FileNodeId, x.ItemId });
                    table.ForeignKey(
                        name: "FK_vault_note_links_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_vault_note_links_vault_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "vault_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_vault_audit_events_CreatedAt",
                table: "vault_audit_events",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_vault_note_links_ItemId",
                table: "vault_note_links",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_vault_operation_receipts_CreatedAt",
                table: "vault_operation_receipts",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_vault_setup_intents_SessionId",
                table: "vault_setup_intents",
                column: "SessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_vault_state_OwnerId",
                table: "vault_state",
                column: "OwnerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vault_audit_events");

            migrationBuilder.DropTable(
                name: "vault_item_versions");

            migrationBuilder.DropTable(
                name: "vault_note_links");

            migrationBuilder.DropTable(
                name: "vault_operation_receipts");

            migrationBuilder.DropTable(
                name: "vault_setup_intents");

            migrationBuilder.DropTable(
                name: "vault_state");

            migrationBuilder.DropTable(
                name: "vault_items");
        }
    }
}
