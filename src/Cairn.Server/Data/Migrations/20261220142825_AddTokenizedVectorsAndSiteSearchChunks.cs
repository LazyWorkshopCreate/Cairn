using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTokenizedVectorsAndSiteSearchChunks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "TokenizedVector",
                table: "file_search_chunks",
                type: "tsvector",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "site_search_chunks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    PagePath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ChunkIndex = table.Column<int>(type: "integer", nullable: false),
                    HeadingPath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, defaultValue: ""),
                    ContentText = table.Column<string>(type: "text", nullable: false),
                    ContentSha256 = table.Column<string>(type: "char(64)", fixedLength: true, nullable: false),
                    ByteLength = table.Column<int>(type: "integer", nullable: false),
                    SearchVector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_search_chunks", x => x.Id);
                    table.CheckConstraint("ck_site_search_chunks_chunk_index", " \"ChunkIndex\" >= 0 AND \"ByteLength\" >= 0 ");
                    table.ForeignKey(
                        name: "FK_site_search_chunks_site_releases_ReleaseId",
                        column: x => x.ReleaseId,
                        principalTable: "site_releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_site_search_chunks_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_file_search_chunks_tokenized_gin",
                table: "file_search_chunks",
                column: "TokenizedVector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_site_search_chunks_ReleaseId",
                table: "site_search_chunks",
                column: "ReleaseId");

            migrationBuilder.CreateIndex(
                name: "ix_site_search_chunks_site_release",
                table: "site_search_chunks",
                columns: new[] { "SiteId", "ReleaseId" });

            migrationBuilder.CreateIndex(
                name: "ix_site_search_chunks_vector_gin",
                table: "site_search_chunks",
                column: "SearchVector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ux_site_search_chunks_page_idx",
                table: "site_search_chunks",
                columns: new[] { "SiteId", "ReleaseId", "PagePath", "ChunkIndex" },
                unique: true);

            // Mark already-Complete current-policy projections for idempotent bounded backfill:
            // sites receive page-level site_search_chunks, and files receive TokenizedVector values.
            migrationBuilder.Sql("""
                UPDATE site_search_projections SET "NeedsBackfill" = true
                WHERE "LexicalState" = 2 AND "SecurityScannedAt" IS NOT NULL AND "SecurityRiskLevel" = 'none';
                UPDATE file_search_projections SET "NeedsBackfill" = true
                WHERE "LexicalState" = 2 AND "SecurityScannedAt" IS NOT NULL AND "SecurityRiskLevel" = 'none';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "site_search_chunks");

            migrationBuilder.DropIndex(
                name: "ix_file_search_chunks_tokenized_gin",
                table: "file_search_chunks");

            migrationBuilder.DropColumn(
                name: "TokenizedVector",
                table: "file_search_chunks");
        }
    }
}
