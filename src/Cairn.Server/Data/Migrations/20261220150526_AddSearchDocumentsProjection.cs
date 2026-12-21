using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSearchDocumentsProjection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "search_documents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContainerId = table.Column<Guid>(type: "uuid", nullable: false),
                    CanonicalPath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    SnippetSource = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false, defaultValue: ""),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    LexicalRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SearchVector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_search_documents", x => x.Id);
                    table.CheckConstraint("ck_search_docs_resource_type", " \"ResourceType\" IN ('workspace', 'project', 'requirement', 'task', 'document', 'asset', 'site') ");
                    table.CheckConstraint("ck_search_docs_security_risk", " \"SecurityRiskLevel\" IN ('none', 'high') ");
                });

            migrationBuilder.CreateIndex(
                name: "ix_search_docs_container_type_updated",
                table: "search_documents",
                columns: new[] { "ResourceType", "ContainerId", "UpdatedAt" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_search_docs_tags_gin",
                table: "search_documents",
                column: "Tags")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_search_docs_vector_gin",
                table: "search_documents",
                column: "SearchVector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ux_search_docs_resource",
                table: "search_documents",
                columns: new[] { "ResourceType", "ResourceId" },
                unique: true);

            migrationBuilder.Sql("""
                CREATE INDEX ix_search_docs_title_trgm
                ON search_documents USING gin (lower("Title") gin_trgm_ops);

                CREATE FUNCTION search_docs_delete_workspace_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE ("ResourceType" = 'workspace' AND "ResourceId" = OLD."Id")
                       OR ("ResourceType" IN ('document', 'asset') AND "ContainerId" = OLD."Id");
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_workspaces_after_delete
                AFTER DELETE ON workspaces
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_workspace_after();

                CREATE FUNCTION search_docs_delete_file_node_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE "ResourceType" IN ('document', 'asset') AND "ResourceId" = OLD."Id";
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_file_nodes_after_delete
                AFTER DELETE ON file_nodes
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_file_node_after();

                CREATE FUNCTION search_docs_delete_site_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE "ResourceType" = 'site' AND "ResourceId" = OLD."Id";
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_sites_after_delete
                AFTER DELETE ON sites
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_site_after();

                CREATE FUNCTION search_docs_delete_project_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE "ResourceType" IN ('project', 'requirement', 'task') AND "ContainerId" = OLD."Id";
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_projects_after_delete
                AFTER DELETE ON projects
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_project_after();

                CREATE FUNCTION search_docs_delete_requirement_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE "ResourceType" = 'requirement' AND "ResourceId" = OLD."Id";
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_requirements_after_delete
                AFTER DELETE ON project_requirements
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_requirement_after();

                CREATE FUNCTION search_docs_delete_task_after()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    DELETE FROM search_documents
                    WHERE "ResourceType" = 'task' AND "ResourceId" = OLD."Id";
                    RETURN NULL;
                END;
                $$;

                CREATE TRIGGER trg_search_docs_tasks_after_delete
                AFTER DELETE ON project_tasks
                FOR EACH ROW EXECUTE FUNCTION search_docs_delete_task_after();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_search_docs_tasks_after_delete ON project_tasks;
                DROP FUNCTION IF EXISTS search_docs_delete_task_after();
                DROP TRIGGER IF EXISTS trg_search_docs_requirements_after_delete ON project_requirements;
                DROP FUNCTION IF EXISTS search_docs_delete_requirement_after();
                DROP TRIGGER IF EXISTS trg_search_docs_projects_after_delete ON projects;
                DROP FUNCTION IF EXISTS search_docs_delete_project_after();
                DROP TRIGGER IF EXISTS trg_search_docs_sites_after_delete ON sites;
                DROP FUNCTION IF EXISTS search_docs_delete_site_after();
                DROP TRIGGER IF EXISTS trg_search_docs_file_nodes_after_delete ON file_nodes;
                DROP FUNCTION IF EXISTS search_docs_delete_file_node_after();
                DROP TRIGGER IF EXISTS trg_search_docs_workspaces_after_delete ON workspaces;
                DROP FUNCTION IF EXISTS search_docs_delete_workspace_after();
                DROP INDEX IF EXISTS ix_search_docs_title_trgm;
                """);

            migrationBuilder.DropTable(
                name: "search_documents");
        }
    }
}
