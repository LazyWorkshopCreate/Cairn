using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialPersonalSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_trgm;");
            migrationBuilder.Sql("""
                CREATE FUNCTION public.task_date_trunc_shanghai(text, timestamptz)
                RETURNS date LANGUAGE SQL STABLE PARALLEL SAFE STRICT
                AS $$ SELECT date_trunc($1, $2 AT TIME ZONE 'Asia/Shanghai')::date $$;
                CREATE FUNCTION public.task_date_trunc_date(text, date)
                RETURNS date LANGUAGE SQL IMMUTABLE PARALLEL SAFE STRICT
                AS $$ SELECT date_trunc($1, $2::timestamp without time zone)::date $$;
                """);

            migrationBuilder.CreateTable(
                name: "audit_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthMethod = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Method = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    StatusCode = table.Column<int>(type: "integer", nullable: false),
                    TraceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Channel = table.Column<string>(type: "text", nullable: true),
                    Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ResourceType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: true),
                    AccessLinkId = table.Column<Guid>(type: "uuid", nullable: true),
                    DesktopSyncPhase = table.Column<string>(type: "text", nullable: true),
                    IfNoneMatchPresent = table.Column<bool>(type: "boolean", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ChangeDetailsJson = table.Column<string>(type: "jsonb", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeliveredBytes = table.Column<long>(type: "bigint", nullable: true),
                    ResultCount = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "auth_policy_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    SessionLifetimeHours = table.Column<int>(type: "integer", nullable: false),
                    RefreshTokenLifetimeDays = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_policy_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "device_pairing_codes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    target_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    client_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    suggested_device_name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    auth_version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_pairing_codes", x => x.id);
                    table.CheckConstraint("ck_device_pairing_codes_target", "target_kind IN ('web', 'desktop', 'cli')");
                });

            migrationBuilder.CreateTable(
                name: "diagnostic_logs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SourceChannel = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    ClientCommand = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    ClientVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthMethod = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RemoteIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TraceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ClientRequestId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    HttpMethod = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    QueryString = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    StatusCode = table.Column<int>(type: "integer", nullable: false),
                    DurationMs = table.Column<int>(type: "integer", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RequestHeadersJson = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    RequestBodyExcerpt = table.Column<string>(type: "text", nullable: true),
                    ResponseBodyExcerpt = table.Column<string>(type: "text", nullable: true),
                    ExceptionType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ExceptionStackExcerpt = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_diagnostic_logs", x => x.Id);
                    table.CheckConstraint("ck_diagnostic_logs_channel", "\"SourceChannel\" IN ('cli', 'mcp', 'desktop', 'web', 'worker', 'anonymous')");
                    table.CheckConstraint("ck_diagnostic_logs_severity", "\"Severity\" IN ('warning', 'error')");
                });

            migrationBuilder.CreateTable(
                name: "discussion_threads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientThreadId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AnchorKind = table.Column<int>(type: "integer", nullable: false),
                    AnchorExact = table.Column<string>(type: "text", nullable: true),
                    AnchorPrefix = table.Column<string>(type: "text", nullable: true),
                    AnchorSuffix = table.Column<string>(type: "text", nullable: true),
                    AnchorStart = table.Column<int>(type: "integer", nullable: true),
                    AnchorEnd = table.Column<int>(type: "integer", nullable: true),
                    BlockKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BlockTextSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NormalizationProfile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NormalizedTextSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AnchorState = table.Column<int>(type: "integer", nullable: false),
                    ResolvedStart = table.Column<int>(type: "integer", nullable: true),
                    ResolvedEnd = table.Column<int>(type: "integer", nullable: true),
                    ResolvedBlockKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AnchorCheckedRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    AnchorCheckedProfile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResolvedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ResolvedRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReanchoredRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReanchoredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReanchoredByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastActivityAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discussion_threads", x => x.Id);
                    table.CheckConstraint("ck_discussion_anchor_bounds", "\"AnchorStart\" IS NULL OR (\"AnchorStart\" >= 0 AND \"AnchorEnd\" > \"AnchorStart\")");
                    table.CheckConstraint("ck_discussion_anchor_kind", "\"AnchorKind\" IN (0,1)");
                    table.CheckConstraint("ck_discussion_anchor_state", "\"AnchorState\" IN (0,1,2,3)");
                    table.CheckConstraint("ck_discussion_thread_state", "\"State\" IN (0,1,2)");
                });

            migrationBuilder.CreateTable(
                name: "index_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceType = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TargetVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DurationMs = table.Column<int>(type: "integer", nullable: true),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PromptTokens = table.Column<int>(type: "integer", nullable: true),
                    PromptCacheHitTokens = table.Column<int>(type: "integer", nullable: true),
                    PromptCacheMissTokens = table.Column<int>(type: "integer", nullable: true),
                    CompletionTokens = table.Column<int>(type: "integer", nullable: true),
                    TotalTokens = table.Column<int>(type: "integer", nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    SecurityCategories = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    SecurityFindingsJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_index_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "log_archive_run_states",
                columns: table => new
                {
                    Stream = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ScheduledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_log_archive_run_states", x => new { x.Stream, x.ScheduledDate });
                    table.CheckConstraint("ck_log_archive_run_state_state", "\"State\" IN ('running', 'completed', 'failed')");
                    table.CheckConstraint("ck_log_archive_run_state_stream", "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
                });

            migrationBuilder.CreateTable(
                name: "OpenIddictApplications",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    ApplicationType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ClientSecret = table.Column<string>(type: "text", nullable: true),
                    ClientType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    ConsentType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    DisplayName = table.Column<string>(type: "text", nullable: true),
                    DisplayNames = table.Column<string>(type: "text", nullable: true),
                    JsonWebKeySet = table.Column<string>(type: "text", nullable: true),
                    Permissions = table.Column<string>(type: "text", nullable: true),
                    PostLogoutRedirectUris = table.Column<string>(type: "text", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    RedirectUris = table.Column<string>(type: "text", nullable: true),
                    Requirements = table.Column<string>(type: "text", nullable: true),
                    Settings = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenIddictApplications", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OpenIddictScopes",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Description = table.Column<string>(type: "text", nullable: true),
                    Descriptions = table.Column<string>(type: "text", nullable: true),
                    DisplayName = table.Column<string>(type: "text", nullable: true),
                    DisplayNames = table.Column<string>(type: "text", nullable: true),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    Resources = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenIddictScopes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "site_subdomain_reservations",
                columns: table => new
                {
                    Subdomain = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CooldownUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_subdomain_reservations", x => x.Subdomain);
                });

            migrationBuilder.CreateTable(
                name: "OpenIddictAuthorizations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    Scopes = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenIddictAuthorizations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OpenIddictAuthorizations_OpenIddictApplications_Application~",
                        column: x => x.ApplicationId,
                        principalTable: "OpenIddictApplications",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "OpenIddictTokens",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: true),
                    AuthorizationId = table.Column<string>(type: "text", nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpirationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Payload = table.Column<string>(type: "text", nullable: true),
                    Properties = table.Column<string>(type: "text", nullable: true),
                    RedemptionDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReferenceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Type = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenIddictTokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OpenIddictTokens_OpenIddictApplications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "OpenIddictApplications",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_OpenIddictTokens_OpenIddictAuthorizations_AuthorizationId",
                        column: x => x.AuthorizationId,
                        principalTable: "OpenIddictAuthorizations",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "agent_rule_templates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TemplateKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IsBuiltIn = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    BaselineVersion = table.Column<int>(type: "integer", nullable: true),
                    IsCustomized = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    ResourceKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false, defaultValue: ""),
                    Content = table.Column<string>(type: "text", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false, defaultValue: 100),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    Version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_rule_templates", x => x.Id);
                    table.CheckConstraint("ck_agent_rule_templates_baseline", " \"BaselineVersion\" >= 1 ");
                    table.CheckConstraint("ck_agent_rule_templates_builtin", "CASE WHEN \"IsBuiltIn\" THEN \"TemplateKey\" IS NOT NULL AND \"BaselineVersion\" IS NOT NULL\n     ELSE \"TemplateKey\" IS NULL AND \"BaselineVersion\" IS NULL END");
                    table.CheckConstraint("ck_agent_rule_templates_category", " length(btrim(\"Category\")) BETWEEN 1 AND 60 ");
                    table.CheckConstraint("ck_agent_rule_templates_content", " length(\"Content\") BETWEEN 1 AND 20000 AND \"Content\" ~ '[^[:space:]]' ");
                    table.CheckConstraint("ck_agent_rule_templates_kind", " \"ResourceKind\" IN ('workspace', 'project', 'site') ");
                    table.CheckConstraint("ck_agent_rule_templates_name", " length(btrim(\"Name\")) BETWEEN 1 AND 120 ");
                    table.CheckConstraint("ck_agent_rule_templates_version", " \"Version\" >= 1 ");
                });

            migrationBuilder.CreateTable(
                name: "analytics_commands",
                columns: table => new
                {
                    ScopeKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "text", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false),
                    AppliedVersion = table.Column<long>(type: "bigint", nullable: true),
                    InlineReportsJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_analytics_commands", x => new { x.ScopeKey, x.ActorId, x.ClientRequestId });
                });

            migrationBuilder.CreateTable(
                name: "analytics_dashboard_cards",
                columns: table => new
                {
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    ScopeKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DashboardId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReportId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_analytics_dashboard_cards", x => x.CardId);
                });

            migrationBuilder.CreateTable(
                name: "analytics_dashboards",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ScopeKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ScopeKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedChannel = table.Column<string>(type: "text", nullable: false),
                    UpdatedChannel = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_analytics_dashboards", x => x.Id);
                    table.UniqueConstraint("AK_analytics_dashboards_ScopeKey_Id", x => new { x.ScopeKey, x.Id });
                    table.CheckConstraint("ck_analytics_dashboards_scope", "(\"ScopeKind\" = 'project' AND \"ProjectId\" IS NOT NULL AND \"OwnerUserId\" IS NULL AND \"ScopeKey\" = 'p:' || \"ProjectId\"::text)\nOR (\"ScopeKind\" = 'personal_root' AND \"ProjectId\" IS NULL AND \"OwnerUserId\" IS NOT NULL AND \"ScopeKey\" = 'u:' || \"OwnerUserId\"::text)");
                });

            migrationBuilder.CreateTable(
                name: "analytics_reports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    SpecJson = table.Column<string>(type: "jsonb", nullable: false),
                    ScopeKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ScopeKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedChannel = table.Column<string>(type: "text", nullable: false),
                    UpdatedChannel = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_analytics_reports", x => x.Id);
                    table.UniqueConstraint("AK_analytics_reports_ScopeKey_Id", x => new { x.ScopeKey, x.Id });
                    table.CheckConstraint("ck_analytics_reports_scope", "(\"ScopeKind\" = 'project' AND \"ProjectId\" IS NOT NULL AND \"OwnerUserId\" IS NULL AND \"ScopeKey\" = 'p:' || \"ProjectId\"::text)\nOR (\"ScopeKind\" = 'personal_root' AND \"ProjectId\" IS NULL AND \"OwnerUserId\" IS NOT NULL AND \"ScopeKey\" = 'u:' || \"OwnerUserId\"::text)");
                });

            migrationBuilder.CreateTable(
                name: "automation_command_receipts",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false),
                    ResponseSnapshotJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_automation_command_receipts", x => new { x.ActorId, x.ClientRequestId });
                });

            migrationBuilder.CreateTable(
                name: "discussion_comments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientCommentId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BodyText = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EditedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeletedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeletionKind = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discussion_comments", x => x.Id);
                    table.CheckConstraint("ck_discussion_deletion_kind", "\"DeletionKind\" IS NULL OR \"DeletionKind\" IN (1,2)");
                    table.ForeignKey(
                        name: "FK_discussion_comments_discussion_threads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "discussion_threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "discussion_text_projections",
                columns: table => new
                {
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Profile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NormalizedText = table.Column<string>(type: "text", nullable: false),
                    BlocksJson = table.Column<string>(type: "text", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discussion_text_projections", x => new { x.RevisionId, x.Profile });
                });

            migrationBuilder.CreateTable(
                name: "file_nodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    CurrentRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    TreeVersion = table.Column<long>(type: "bigint", nullable: false),
                    SortOrder = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_nodes", x => x.Id);
                    table.CheckConstraint("ck_file_root_folder", "\"ParentId\" IS NOT NULL OR \"Kind\" = 0");
                    table.ForeignKey(
                        name: "FK_file_nodes_file_nodes_ParentId",
                        column: x => x.ParentId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "file_search_projections",
                columns: table => new
                {
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    IndexedRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExtractedText = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    GeneratedRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Summary = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SystemFingerprint = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PolicyVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    SecurityCategories = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    SecurityFindingsJson = table.Column<string>(type: "jsonb", nullable: true),
                    SecurityScannedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_search_projections", x => x.FileNodeId);
                    table.ForeignKey(
                        name: "FK_file_search_projections_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "file_revisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    SourceKind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false, defaultValue: "unknown"),
                    SourceClientId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ParentRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RestoredFromRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Note = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BlobKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Length = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    SecurityCategories = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    SecurityFindingsJson = table.Column<string>(type: "jsonb", nullable: true),
                    SecurityScannedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SecurityPolicyVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_revisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_file_revisions_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "file_search_chunks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChunkIndex = table.Column<int>(type: "integer", nullable: false),
                    HeadingPath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, defaultValue: ""),
                    ContentText = table.Column<string>(type: "text", nullable: false),
                    ContentSha256 = table.Column<string>(type: "char(64)", fixedLength: true, nullable: false),
                    ByteLength = table.Column<int>(type: "integer", nullable: false),
                    SearchVector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: false, computedColumnSql: "to_tsvector('simple', coalesce(\"HeadingPath\", '') || ' ' || coalesce(\"ContentText\", ''))", stored: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_search_chunks", x => x.Id);
                    table.CheckConstraint("ck_file_search_chunks_chunk_index", " \"ChunkIndex\" >= 0 AND \"ByteLength\" >= 0 ");
                    table.ForeignKey(
                        name: "FK_file_search_chunks_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_file_search_chunks_file_revisions_RevisionId",
                        column: x => x.RevisionId,
                        principalTable: "file_revisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "file_share_links",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Slug = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    IncludeSubpages = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PausedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DisabledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AllowedAssetNodeIds = table.Column<Guid[]>(type: "uuid[]", nullable: false, defaultValueSql: "'{}'::uuid[]")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_share_links", x => x.Id);
                    table.ForeignKey(
                        name: "FK_file_share_links_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "html_preview_tickets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    BridgeNonce = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Theme = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_html_preview_tickets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_html_preview_tickets_file_nodes_FileNodeId",
                        column: x => x.FileNodeId,
                        principalTable: "file_nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_html_preview_tickets_file_revisions_RevisionId",
                        column: x => x.RevisionId,
                        principalTable: "file_revisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "local_owner",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DefaultWorkspaceId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    OidcIssuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    OidcSubject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_local_owner", x => x.Id);
                    table.CheckConstraint("ck_local_owner_singleton", " \"Id\" = '40f9a214-8de7-4e2c-8d88-1c89094ecdd5' ");
                });

            migrationBuilder.CreateTable(
                name: "log_archive_batches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Stream = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TriggerKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TriggeredByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CutoffAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MinTimestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MaxTimestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RecordCount = table.Column<long>(type: "bigint", nullable: false),
                    RawBytes = table.Column<long>(type: "bigint", nullable: false),
                    CompressedBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "char(64)", nullable: true),
                    RelativePath = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_log_archive_batches", x => x.Id);
                    table.CheckConstraint("ck_log_archive_status", "\"Status\" IN ('archived', 'expired', 'failed')");
                    table.CheckConstraint("ck_log_archive_stream", "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
                    table.CheckConstraint("ck_log_archive_trigger", "\"TriggerKind\" IN ('scheduled', 'manual')");
                    table.ForeignKey(
                        name: "FK_log_archive_batches_local_owner_TriggeredByUserId",
                        column: x => x.TriggeredByUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "log_retention_policies",
                columns: table => new
                {
                    Stream = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    HotRetentionDays = table.Column<int>(type: "integer", nullable: false),
                    ArchiveRetentionDays = table.Column<int>(type: "integer", nullable: false),
                    ScheduleHourShanghai = table.Column<int>(type: "integer", nullable: false),
                    MaxActiveLogFileMb = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_log_retention_policies", x => x.Stream);
                    table.CheckConstraint("ck_log_retention_archive_days", "\"ArchiveRetentionDays\" BETWEEN 7 AND 3650");
                    table.CheckConstraint("ck_log_retention_file_mb", "\"MaxActiveLogFileMb\" BETWEEN 1 AND 512");
                    table.CheckConstraint("ck_log_retention_hot_days", "\"HotRetentionDays\" BETWEEN 1 AND 3650");
                    table.CheckConstraint("ck_log_retention_hour", "\"ScheduleHourShanghai\" BETWEEN 0 AND 23");
                    table.CheckConstraint("ck_log_retention_stream", "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
                    table.ForeignKey(
                        name: "FK_log_retention_policies_local_owner_UpdatedBy",
                        column: x => x.UpdatedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "model_call_attempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LogicalCallId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNo = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DurationMs = table.Column<int>(type: "integer", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    CallPurpose = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Channel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SourceAppUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceAppNameSnapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AgentUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AgentNameSnapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OnBehalfOfKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    OnBehalfOfId = table.Column<Guid>(type: "uuid", nullable: true),
                    OnBehalfOfNameSnapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    InvocationId = table.Column<Guid>(type: "uuid", nullable: true),
                    IndexRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    ParentToolOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToolRound = table.Column<short>(type: "smallint", nullable: true),
                    Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    RequestedModel = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ResponseModel = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    PromptTokens = table.Column<int>(type: "integer", nullable: true),
                    PromptCacheHitTokens = table.Column<int>(type: "integer", nullable: true),
                    PromptCacheMissTokens = table.Column<int>(type: "integer", nullable: true),
                    CompletionTokens = table.Column<int>(type: "integer", nullable: true),
                    TotalTokens = table.Column<int>(type: "integer", nullable: true),
                    UsageSource = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    InputBytes = table.Column<int>(type: "integer", nullable: true),
                    AudioDurationMs = table.Column<int>(type: "integer", nullable: true),
                    SelectedTools = table.Column<string[]>(type: "text[]", nullable: true),
                    FinishReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    UpstreamStatusCode = table.Column<short>(type: "smallint", nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    TraceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_call_attempts", x => x.Id);
                    table.CheckConstraint("ck_model_call_attempts_attempt", " \"AttemptNo\" > 0 ");
                    table.CheckConstraint("ck_model_call_attempts_channel", "\"Channel\" IN ('worker')");
                    table.CheckConstraint("ck_model_call_attempts_finished", "(\"Outcome\" = 'running' AND \"FinishedAt\" IS NULL) OR (\"Outcome\" <> 'running' AND \"FinishedAt\" IS NOT NULL)");
                    table.CheckConstraint("ck_model_call_attempts_nonnegative", "\"DurationMs\" >= 0 AND \"PromptTokens\" >= 0 AND \"PromptCacheHitTokens\" >= 0 AND \"PromptCacheMissTokens\" >= 0\nAND \"CompletionTokens\" >= 0 AND \"TotalTokens\" >= 0 AND \"InputBytes\" >= 0 AND \"AudioDurationMs\" >= 0");
                    table.CheckConstraint("ck_model_call_attempts_outcome", "\"Outcome\" IN ('running','succeeded','failed','limited','timeout','canceled','unknown','skipped_before_send')");
                    table.CheckConstraint("ck_model_call_attempts_purpose", "\"CallPurpose\" IN ('index_summary_scan')");
                    table.CheckConstraint("ck_model_call_attempts_usage_source", "\"UsageSource\" IN ('provider_reported','not_reported','audio_bytes_only','not_applicable')");
                    table.ForeignKey(
                        name: "FK_model_call_attempts_index_runs_IndexRunId",
                        column: x => x.IndexRunId,
                        principalTable: "index_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_model_call_attempts_local_owner_AgentUserId",
                        column: x => x.AgentUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_model_call_attempts_local_owner_SourceAppUserId",
                        column: x => x.SourceAppUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "oauth_authorization_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestHandle = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ClientName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ClientKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RedirectUri = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Resource = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ScopesJson = table.Column<string>(type: "text", nullable: false),
                    RawParametersJson = table.Column<string>(type: "text", nullable: false),
                    ApprovedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovalAuthVersion = table.Column<long>(type: "bigint", nullable: true),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    GrantedScopesJson = table.Column<string>(type: "text", nullable: true),
                    ClientLabel = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ConsentTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oauth_authorization_requests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_oauth_authorization_requests_local_owner_ApprovedByUserId",
                        column: x => x.ApprovedByUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "project_command_receipts",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "text", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false),
                    AppliedMetadataVersion = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_command_receipts", x => new { x.ActorId, x.ClientRequestId });
                    table.ForeignKey(
                        name: "FK_project_command_receipts_local_owner_ActorId",
                        column: x => x.ActorId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "projects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    NormalizedName = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MetadataVersion = table.Column<long>(type: "bigint", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_projects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_projects_local_owner_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_projects_local_owner_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_projects_projects_ParentId",
                        column: x => x.ParentId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "requirement_command_receipts",
                columns: table => new
                {
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequirementId = table.Column<Guid>(type: "uuid", nullable: false),
                    AppliedVersion = table.Column<long>(type: "bigint", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_requirement_command_receipts", x => new { x.ActorId, x.ClientRequestId });
                    table.ForeignKey(
                        name: "FK_requirement_command_receipts_local_owner_ActorId",
                        column: x => x.ActorId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sites",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    IsPublic = table.Column<bool>(type: "boolean", nullable: false),
                    PublicLinksOnly = table.Column<bool>(type: "boolean", nullable: false),
                    SharingGeneration = table.Column<int>(type: "integer", nullable: false),
                    CustomSubdomain = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    CspPolicyJson = table.Column<string>(type: "jsonb", nullable: true),
                    MetadataVersion = table.Column<long>(type: "bigint", nullable: false),
                    CurrentReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sites", x => x.Id);
                    table.CheckConstraint("ck_site_custom_subdomain", "\"CustomSubdomain\" IS NULL OR \"CustomSubdomain\" ~ '^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$'");
                    table.ForeignKey(
                        name: "FK_sites_local_owner_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_preferences",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreferenceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ValueJson = table.Column<string>(type: "jsonb", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_preferences", x => new { x.UserId, x.PreferenceKey });
                    table.ForeignKey(
                        name: "FK_user_preferences_local_owner_UserId",
                        column: x => x.UserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "web_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RefreshExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastExtendedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RefreshTokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PreviousRefreshTokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PreviousRefreshGraceUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LoginMethod = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UserAgent = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_web_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_web_sessions_local_owner_UserId",
                        column: x => x.UserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workspaces",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    MetadataVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workspaces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_workspaces_local_owner_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_closures",
                columns: table => new
                {
                    AncestorId = table.Column<Guid>(type: "uuid", nullable: false),
                    DescendantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Depth = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_closures", x => new { x.AncestorId, x.DescendantId });
                    table.CheckConstraint("ck_project_closures_depth", "\"Depth\" >= 0");
                    table.ForeignKey(
                        name: "FK_project_closures_projects_AncestorId",
                        column: x => x.AncestorId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_closures_projects_DescendantId",
                        column: x => x.DescendantId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_requirements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    DescriptionFormat = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "markdown"),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false, defaultValue: "draft"),
                    Priority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "medium"),
                    TargetDate = table.Column<DateOnly>(type: "date", nullable: true),
                    TagsJson = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClosedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_requirements", x => x.Id);
                    table.UniqueConstraint("AK_project_requirements_ProjectId_Id", x => new { x.ProjectId, x.Id });
                    table.CheckConstraint("ck_project_requirements_description_format", "\"DescriptionFormat\" IN ('markdown', 'html')");
                    table.CheckConstraint("ck_project_requirements_priority", "\"Priority\" IN ('low', 'medium', 'high', 'urgent')");
                    table.CheckConstraint("ck_project_requirements_status", "\"Status\" IN ('draft', 'active', 'completed', 'canceled')");
                    table.ForeignKey(
                        name: "FK_project_requirements_local_owner_ClosedBy",
                        column: x => x.ClosedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_requirements_local_owner_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_requirements_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_tasks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequirementId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    DescriptionFormat = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "markdown"),
                    AssigneeId = table.Column<Guid>(type: "uuid", nullable: true),
                    PlannedStartDate = table.Column<DateOnly>(type: "date", nullable: true),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "todo"),
                    StatusCategory = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "todo"),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClosedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ClosedChannel = table.Column<string>(type: "text", nullable: true),
                    CancelReason = table.Column<string>(type: "text", nullable: true),
                    CancelReasonFormat = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReopenedVersion = table.Column<long>(type: "bigint", nullable: false),
                    EstimatedPoints = table.Column<decimal>(type: "numeric(8,1)", nullable: true),
                    SpentPoints = table.Column<decimal>(type: "numeric(10,1)", nullable: false, defaultValue: 0m)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_tasks", x => x.Id);
                    table.UniqueConstraint("AK_project_tasks_ProjectId_Id", x => new { x.ProjectId, x.Id });
                    table.CheckConstraint("ck_project_tasks_cancel_reason_format", "\"CancelReasonFormat\" IS NULL OR \"CancelReasonFormat\" IN ('markdown', 'html')");
                    table.CheckConstraint("ck_project_tasks_dates", "\"PlannedStartDate\" IS NULL OR \"DueDate\" IS NULL OR \"PlannedStartDate\" <= \"DueDate\"");
                    table.CheckConstraint("ck_project_tasks_description_format", "\"DescriptionFormat\" IN ('markdown', 'html')");
                    table.CheckConstraint("ck_project_tasks_estimated_points", "\"EstimatedPoints\" IS NULL OR (\"EstimatedPoints\" >= 0 AND \"EstimatedPoints\" <= 10000)");
                    table.CheckConstraint("ck_project_tasks_spent_points", "\"SpentPoints\" >= 0");
                    table.CheckConstraint("ck_project_tasks_status_category", "\"StatusCategory\" IN ('todo', 'in_progress', 'done', 'canceled')");
                    table.CheckConstraint("ck_project_tasks_status_key", "\"Status\" ~ '^[a-z][a-z0-9_]{1,31}$'");
                    table.ForeignKey(
                        name: "FK_project_tasks_local_owner_AssigneeId",
                        column: x => x.AssigneeId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_tasks_local_owner_ClosedBy",
                        column: x => x.ClosedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_tasks_local_owner_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_tasks_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_workflows",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PresetKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DefinitionJson = table.Column<string>(type: "jsonb", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_workflows", x => x.ProjectId);
                    table.CheckConstraint("ck_project_workflows_mode", "\"Mode\" IN ('inherit', 'custom')");
                    table.CheckConstraint("ck_project_workflows_mode_def", "(\"Mode\" = 'inherit' AND \"DefinitionJson\" IS NULL) OR (\"Mode\" = 'custom' AND \"DefinitionJson\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_project_workflows_local_owner_UpdatedBy",
                        column: x => x.UpdatedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_workflows_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "software_release_command_receipts",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "text", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false),
                    ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultId = table.Column<Guid>(type: "uuid", nullable: true),
                    VoidId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_release_command_receipts", x => new { x.ProjectId, x.ActorId, x.ClientRequestId });
                    table.ForeignKey(
                        name: "FK_software_release_command_receipts_local_owner_ActorId",
                        column: x => x.ActorId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_software_release_command_receipts_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "software_releases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: true),
                    Component = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ComponentKey = table.Column<string>(type: "text", nullable: false),
                    VersionLabel = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    VersionKey = table.Column<string>(type: "text", nullable: false),
                    LastEntrySeq = table.Column<long>(type: "bigint", nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RegisteredBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: true),
                    VoidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    VoidedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VoidReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_releases", x => x.Id);
                    table.UniqueConstraint("AK_software_releases_ProjectId_Id", x => new { x.ProjectId, x.Id });
                    table.ForeignKey(
                        name: "FK_software_releases_local_owner_RegisteredBy",
                        column: x => x.RegisteredBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_software_releases_local_owner_VoidedBy",
                        column: x => x.VoidedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_software_releases_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "project_sites",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_sites", x => new { x.ProjectId, x.SiteId });
                    table.ForeignKey(
                        name: "FK_project_sites_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_sites_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_access_tickets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    WebSessionAuthorized = table.Column<bool>(type: "boolean", nullable: false),
                    SecurityStamp = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_access_tickets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_access_tickets_local_owner_UserId",
                        column: x => x.UserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_site_access_tickets_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_browser_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WebSessionAuthorized = table.Column<bool>(type: "boolean", nullable: false),
                    SecurityStamp = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_browser_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_browser_sessions_local_owner_UserId",
                        column: x => x.UserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_site_browser_sessions_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_public_links",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    Slug = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PausedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_public_links", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_public_links_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_releases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    SecurityCategories = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    SecurityFindingsJson = table.Column<string>(type: "jsonb", nullable: true),
                    SecurityTags = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_releases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_releases_local_owner_AuthorUserId",
                        column: x => x.AuthorUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_site_releases_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_search_projections",
                columns: table => new
                {
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    IndexedReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExtractedText = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    GeneratedReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    Summary = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SystemFingerprint = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PolicyVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SecurityRiskLevel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    SecurityCategories = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    SecurityFindingsJson = table.Column<string>(type: "jsonb", nullable: true),
                    SecurityScannedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_search_projections", x => x.SiteId);
                    table.ForeignKey(
                        name: "FK_site_search_projections_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "project_workspaces",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_workspaces", x => new { x.ProjectId, x.WorkspaceId });
                    table.ForeignKey(
                        name: "FK_project_workspaces_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_workspaces_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "resource_agent_instructions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: true),
                    Content = table.Column<string>(type: "text", nullable: false, defaultValue: ""),
                    ContentSha256 = table.Column<string>(type: "character(64)", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resource_agent_instructions", x => x.Id);
                    table.CheckConstraint("ck_resource_agent_instructions_kind", " \"ResourceKind\" IN ('workspace', 'project', 'site') ");
                    table.CheckConstraint("ck_resource_agent_instructions_target", "CASE \"ResourceKind\"\n    WHEN 'workspace' THEN \"WorkspaceId\" IS NOT NULL AND \"ProjectId\" IS NULL AND \"SiteId\" IS NULL\n    WHEN 'project' THEN \"WorkspaceId\" IS NULL AND \"ProjectId\" IS NOT NULL AND \"SiteId\" IS NULL\n    WHEN 'site' THEN \"WorkspaceId\" IS NULL AND \"ProjectId\" IS NULL AND \"SiteId\" IS NOT NULL\n    ELSE FALSE\nEND");
                    table.CheckConstraint("ck_resource_agent_instructions_version", " \"Version\" >= 1 ");
                    table.ForeignKey(
                        name: "FK_resource_agent_instructions_local_owner_UpdatedByUserId",
                        column: x => x.UpdatedByUserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_agent_instructions_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_agent_instructions_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_resource_agent_instructions_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "requirement_owners",
                columns: table => new
                {
                    RequirementId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_requirement_owners", x => new { x.RequirementId, x.UserId });
                    table.ForeignKey(
                        name: "FK_requirement_owners_local_owner_UserId",
                        column: x => x.UserId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_requirement_owners_project_requirements_RequirementId",
                        column: x => x.RequirementId,
                        principalTable: "project_requirements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "requirement_references",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequirementId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AddedBy = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_requirement_references", x => x.Id);
                    table.ForeignKey(
                        name: "FK_requirement_references_project_requirements_ProjectId_Requi~",
                        columns: x => new { x.ProjectId, x.RequirementId },
                        principalTable: "project_requirements",
                        principalColumns: new[] { "ProjectId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "project_task_events",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: true),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Note = table.Column<string>(type: "text", nullable: true),
                    NoteFormat = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "markdown"),
                    NotePlainSummary = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PointsDelta = table.Column<decimal>(type: "numeric(8,1)", nullable: true),
                    Changes = table.Column<string>(type: "jsonb", nullable: false),
                    ClientRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    IntentHash = table.Column<string>(type: "char(64)", nullable: false),
                    FirstStatusCode = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_task_events", x => new { x.TaskId, x.Version });
                    table.CheckConstraint("ck_project_task_events_note_format", "\"NoteFormat\" IN ('markdown', 'html')");
                    table.CheckConstraint("ck_project_task_events_points_delta", "\"PointsDelta\" IS NULL OR (\"Kind\" IN ('progress', 'transitioned', 'workflow_migrated') AND \"PointsDelta\" <> 0 AND \"PointsDelta\" >= -10000 AND \"PointsDelta\" <= 10000)");
                    table.ForeignKey(
                        name: "FK_project_task_events_local_owner_ActorId",
                        column: x => x.ActorId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_task_events_project_tasks_ProjectId_TaskId",
                        columns: x => new { x.ProjectId, x.TaskId },
                        principalTable: "project_tasks",
                        principalColumns: new[] { "ProjectId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "task_tags",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    TagKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Tag = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SortOrder = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_tags", x => new { x.TaskId, x.TagKey });
                    table.CheckConstraint("ck_task_tags_len", "char_length(\"Tag\") BETWEEN 1 AND 32 AND char_length(\"TagKey\") BETWEEN 1 AND 32 AND \"SortOrder\" >= 0");
                    table.ForeignKey(
                        name: "FK_task_tags_project_tasks_ProjectId_TaskId",
                        columns: x => new { x.ProjectId, x.TaskId },
                        principalTable: "project_tasks",
                        principalColumns: new[] { "ProjectId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "software_release_entries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: true),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Environment = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EnvironmentKey = table.Column<string>(type: "text", nullable: true),
                    Action = table.Column<string>(type: "text", nullable: true),
                    Outcome = table.Column<string>(type: "text", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CiUrl = table.Column<string>(type: "text", nullable: true),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RollbackToReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    AttemptKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SupersedesId = table.Column<Guid>(type: "uuid", nullable: true),
                    CorrectionReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReplacesVoidId = table.Column<Guid>(type: "uuid", nullable: true),
                    RootSeq = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_release_entries", x => x.Id);
                    table.UniqueConstraint("AK_software_release_entries_ReleaseId_Id", x => new { x.ReleaseId, x.Id });
                    table.ForeignKey(
                        name: "FK_software_release_entries_local_owner_ActorId",
                        column: x => x.ActorId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_software_release_entries_software_releases_ProjectId_Releas~",
                        columns: x => new { x.ProjectId, x.ReleaseId },
                        principalTable: "software_releases",
                        principalColumns: new[] { "ProjectId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_software_release_entries_software_releases_RollbackToReleas~",
                        column: x => x.RollbackToReleaseId,
                        principalTable: "software_releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "site_public_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_public_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_public_sessions_site_public_links_LinkId",
                        column: x => x.LinkId,
                        principalTable: "site_public_links",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_public_tickets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    LinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_public_tickets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_public_tickets_site_public_links_LinkId",
                        column: x => x.LinkId,
                        principalTable: "site_public_links",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_site_public_tickets_sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "site_assets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SiteReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    NormalizedPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BlobKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Length = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_site_assets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_site_assets_site_releases_SiteReleaseId",
                        column: x => x.SiteReleaseId,
                        principalTable: "site_releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "task_attachments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequirementId = table.Column<Guid>(type: "uuid", nullable: true),
                    EventVersion = table.Column<long>(type: "bigint", nullable: true),
                    ScopeKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    FileName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PreviewKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "none"),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "char(64)", nullable: false),
                    BlobKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    UploadedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UploadedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AddedVersion = table.Column<long>(type: "bigint", nullable: true),
                    RemovedVersion = table.Column<long>(type: "bigint", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_attachments", x => x.Id);
                    table.CheckConstraint("ck_task_attachments_preview_kind", "\"PreviewKind\" IN ('image', 'html_sandbox', 'text', 'media', 'none')");
                    table.CheckConstraint("ck_task_attachments_scope", "CASE \"ScopeKind\"\n    WHEN 'staged' THEN \"RequirementId\" IS NULL AND \"TaskId\" IS NULL AND \"EventVersion\" IS NULL\n        AND \"AddedVersion\" IS NULL AND \"RemovedVersion\" IS NULL AND \"ExpiresAt\" IS NOT NULL\n    WHEN 'task' THEN \"RequirementId\" IS NULL AND \"TaskId\" IS NOT NULL AND \"EventVersion\" IS NULL\n        AND \"AddedVersion\" IS NOT NULL\n        AND (\"RemovedVersion\" IS NULL OR \"RemovedVersion\" > \"AddedVersion\") AND \"ExpiresAt\" IS NULL\n    WHEN 'event' THEN \"RequirementId\" IS NULL AND \"TaskId\" IS NOT NULL AND \"EventVersion\" IS NOT NULL\n        AND \"AddedVersion\" = \"EventVersion\" AND \"RemovedVersion\" IS NULL AND \"ExpiresAt\" IS NULL\n    WHEN 'requirement' THEN \"RequirementId\" IS NOT NULL AND \"TaskId\" IS NULL AND \"EventVersion\" IS NULL\n        AND \"AddedVersion\" IS NOT NULL\n        AND (\"RemovedVersion\" IS NULL OR \"RemovedVersion\" > \"AddedVersion\") AND \"ExpiresAt\" IS NULL\n    ELSE FALSE\nEND");
                    table.CheckConstraint("ck_task_attachments_size", "\"SizeBytes\" > 0");
                    table.ForeignKey(
                        name: "FK_task_attachments_local_owner_UploadedBy",
                        column: x => x.UploadedBy,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_attachments_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_task_attachments_event",
                        columns: x => new { x.TaskId, x.EventVersion },
                        principalTable: "project_task_events",
                        principalColumns: new[] { "TaskId", "Version" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "task_references",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    IdentityKey = table.Column<string>(type: "char(64)", nullable: false),
                    AddedVersion = table.Column<long>(type: "bigint", nullable: false),
                    RemovedVersion = table.Column<long>(type: "bigint", nullable: true),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: true),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    RepositoryUrl = table.Column<string>(type: "text", nullable: true),
                    CommitSha = table.Column<string>(type: "text", nullable: true),
                    RepoPath = table.Column<string>(type: "text", nullable: true),
                    LineStart = table.Column<int>(type: "integer", nullable: true),
                    LineEnd = table.Column<int>(type: "integer", nullable: true),
                    Permalink = table.Column<string>(type: "text", nullable: true),
                    ReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResultId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_references", x => x.Id);
                    table.CheckConstraint("ck_task_references_kind", "CASE \"Kind\"\n    WHEN 'document' THEN \"WorkspaceId\" IS NOT NULL AND \"NodeId\" IS NOT NULL\n        AND num_nonnulls(\"RepositoryUrl\", \"CommitSha\", \"RepoPath\", \"LineStart\", \"LineEnd\", \"Permalink\", \"ReleaseId\", \"ResultId\") = 0\n    WHEN 'git' THEN \"RepositoryUrl\" IS NOT NULL AND \"CommitSha\" IS NOT NULL\n        AND num_nonnulls(\"WorkspaceId\", \"NodeId\", \"ReleaseId\", \"ResultId\") = 0\n        AND ((\"LineStart\" IS NULL AND \"LineEnd\" IS NULL)\n             OR (\"RepoPath\" IS NOT NULL AND \"LineStart\" IS NOT NULL AND \"LineStart\" >= 1\n                 AND (\"LineEnd\" IS NULL OR \"LineEnd\" >= \"LineStart\")))\n    WHEN 'release' THEN \"ReleaseId\" IS NOT NULL\n        AND num_nonnulls(\"WorkspaceId\", \"NodeId\", \"RepositoryUrl\", \"CommitSha\", \"RepoPath\", \"LineStart\", \"LineEnd\", \"Permalink\") = 0\n    ELSE FALSE\nEND");
                    table.ForeignKey(
                        name: "FK_task_references_project_tasks_ProjectId_TaskId",
                        columns: x => new { x.ProjectId, x.TaskId },
                        principalTable: "project_tasks",
                        principalColumns: new[] { "ProjectId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_task_references_release",
                        column: x => x.ReleaseId,
                        principalTable: "software_releases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_task_references_release_result",
                        columns: x => new { x.ReleaseId, x.ResultId },
                        principalTable: "software_release_entries",
                        principalColumns: new[] { "ReleaseId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_agent_rule_templates_CreatedByUserId",
                table: "agent_rule_templates",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "ix_agent_rule_templates_kind_enabled_sort",
                table: "agent_rule_templates",
                columns: new[] { "ResourceKind", "IsEnabled", "SortOrder", "Name" },
                filter: " \"DeletedAt\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_agent_rule_templates_UpdatedByUserId",
                table: "agent_rule_templates",
                column: "UpdatedByUserId");

            migrationBuilder.CreateIndex(
                name: "ux_agent_rule_templates_key",
                table: "agent_rule_templates",
                column: "TemplateKey",
                unique: true,
                filter: " \"TemplateKey\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "ux_agent_rule_templates_kind_name",
                table: "agent_rule_templates",
                columns: new[] { "ResourceKind", "NormalizedName" },
                unique: true,
                filter: " \"DeletedAt\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_commands_ActorId",
                table: "analytics_commands",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboard_cards_ScopeKey_DashboardId",
                table: "analytics_dashboard_cards",
                columns: new[] { "ScopeKey", "DashboardId" });

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboard_cards_ScopeKey_ReportId",
                table: "analytics_dashboard_cards",
                columns: new[] { "ScopeKey", "ReportId" });

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboards_CreatedBy",
                table: "analytics_dashboards",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboards_OwnerUserId",
                table: "analytics_dashboards",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboards_ProjectId",
                table: "analytics_dashboards",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboards_ScopeKey_UpdatedAt_Id",
                table: "analytics_dashboards",
                columns: new[] { "ScopeKey", "UpdatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_analytics_dashboards_UpdatedBy",
                table: "analytics_dashboards",
                column: "UpdatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_reports_CreatedBy",
                table: "analytics_reports",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_reports_OwnerUserId",
                table: "analytics_reports",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_reports_ProjectId",
                table: "analytics_reports",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_analytics_reports_ScopeKey_UpdatedAt_Id",
                table: "analytics_reports",
                columns: new[] { "ScopeKey", "UpdatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_analytics_reports_UpdatedBy",
                table: "analytics_reports",
                column: "UpdatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_ActorUserId_OccurredAt",
                table: "audit_events",
                columns: new[] { "ActorUserId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_OccurredAt_Id",
                table: "audit_events",
                columns: new[] { "OccurredAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "ix_automation_command_receipts_created",
                table: "automation_command_receipts",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_device_pairing_codes_code_hash",
                table: "device_pairing_codes",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_pairing_codes_expires_at",
                table: "device_pairing_codes",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_logs_channel_occurred",
                table: "diagnostic_logs",
                columns: new[] { "SourceChannel", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_logs_error_occurred",
                table: "diagnostic_logs",
                columns: new[] { "ErrorCode", "OccurredAt" },
                filter: "\"ErrorCode\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_logs_occurred_id",
                table: "diagnostic_logs",
                columns: new[] { "OccurredAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_logs_status_occurred",
                table: "diagnostic_logs",
                columns: new[] { "StatusCode", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_logs_trace_id",
                table: "diagnostic_logs",
                column: "TraceId");

            migrationBuilder.CreateIndex(
                name: "IX_discussion_comments_AuthorUserId_CreatedAt",
                table: "discussion_comments",
                columns: new[] { "AuthorUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_discussion_comments_DeletedByUserId",
                table: "discussion_comments",
                column: "DeletedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_discussion_comments_ThreadId_ClientCommentId",
                table: "discussion_comments",
                columns: new[] { "ThreadId", "ClientCommentId" },
                unique: true,
                filter: "\"ClientCommentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_discussion_comments_ThreadId_CreatedAt_Id",
                table: "discussion_comments",
                columns: new[] { "ThreadId", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_discussion_threads_FileNodeId_ClientThreadId",
                table: "discussion_threads",
                columns: new[] { "FileNodeId", "ClientThreadId" },
                unique: true,
                filter: "\"ClientThreadId\" IS NOT NULL AND \"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_discussion_threads_node_activity",
                table: "discussion_threads",
                columns: new[] { "WorkspaceId", "FileNodeId", "DeletedAt", "LastActivityAt", "Id" },
                descending: new[] { false, false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_file_nodes_Name",
                table: "file_nodes",
                column: "Name")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_file_nodes_ParentId",
                table: "file_nodes",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_file_nodes_WorkspaceId",
                table: "file_nodes",
                column: "WorkspaceId",
                unique: true,
                filter: "\"ParentId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_file_nodes_WorkspaceId_ParentId_NormalizedName",
                table: "file_nodes",
                columns: new[] { "WorkspaceId", "ParentId", "NormalizedName" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL AND \"ParentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_file_revisions_AuthorUserId",
                table: "file_revisions",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_file_revisions_FileNodeId",
                table: "file_revisions",
                column: "FileNodeId");

            migrationBuilder.CreateIndex(
                name: "IX_file_revisions_FileNodeId_CreatedAt_Id",
                table: "file_revisions",
                columns: new[] { "FileNodeId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_file_revisions_FileNodeId_RevisionNumber",
                table: "file_revisions",
                columns: new[] { "FileNodeId", "RevisionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_ContentText",
                table: "file_search_chunks",
                column: "ContentText")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_FileNodeId_RevisionId_ChunkIndex",
                table: "file_search_chunks",
                columns: new[] { "FileNodeId", "RevisionId", "ChunkIndex" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_HeadingPath",
                table: "file_search_chunks",
                column: "HeadingPath")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_RevisionId",
                table: "file_search_chunks",
                column: "RevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_SearchVector",
                table: "file_search_chunks",
                column: "SearchVector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_file_search_chunks_WorkspaceId_FileNodeId_RevisionId",
                table: "file_search_chunks",
                columns: new[] { "WorkspaceId", "FileNodeId", "RevisionId" });

            migrationBuilder.CreateIndex(
                name: "IX_file_search_projections_ExtractedText",
                table: "file_search_projections",
                column: "ExtractedText")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_file_search_projections_SecurityRiskLevel",
                table: "file_search_projections",
                column: "SecurityRiskLevel");

            migrationBuilder.CreateIndex(
                name: "IX_file_search_projections_State_NextAttemptAt",
                table: "file_search_projections",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_file_search_projections_Summary",
                table: "file_search_projections",
                column: "Summary")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_file_share_links_FileNodeId",
                table: "file_share_links",
                column: "FileNodeId");

            migrationBuilder.CreateIndex(
                name: "IX_file_share_links_Slug",
                table: "file_share_links",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_file_share_links_WorkspaceId_FileNodeId_CreatedAt",
                table: "file_share_links",
                columns: new[] { "WorkspaceId", "FileNodeId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_ExpiresAt",
                table: "html_preview_tickets",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_FileNodeId",
                table: "html_preview_tickets",
                column: "FileNodeId");

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_RevisionId",
                table: "html_preview_tickets",
                column: "RevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_TokenHash",
                table: "html_preview_tickets",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_UserId",
                table: "html_preview_tickets",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_html_preview_tickets_WorkspaceId",
                table: "html_preview_tickets",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_index_runs_ResourceType_ResourceId_Outcome",
                table: "index_runs",
                columns: new[] { "ResourceType", "ResourceId", "Outcome" });

            migrationBuilder.CreateIndex(
                name: "IX_index_runs_SecurityRiskLevel_StartedAt",
                table: "index_runs",
                columns: new[] { "SecurityRiskLevel", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_index_runs_StartedAt_Id",
                table: "index_runs",
                columns: new[] { "StartedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_local_owner_DefaultWorkspaceId",
                table: "local_owner",
                column: "DefaultWorkspaceId");

            migrationBuilder.CreateIndex(
                name: "ix_log_archive_batches_status_completed",
                table: "log_archive_batches",
                columns: new[] { "Status", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "ix_log_archive_batches_stream_started",
                table: "log_archive_batches",
                columns: new[] { "Stream", "StartedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_log_archive_batches_TriggeredByUserId",
                table: "log_archive_batches",
                column: "TriggeredByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_log_retention_policies_UpdatedBy",
                table: "log_retention_policies",
                column: "UpdatedBy");

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_agent_started",
                table: "model_call_attempts",
                columns: new[] { "AgentUserId", "StartedAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_index_run",
                table: "model_call_attempts",
                column: "IndexRunId");

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_invocation",
                table: "model_call_attempts",
                column: "InvocationId");

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_purpose_outcome_started",
                table: "model_call_attempts",
                columns: new[] { "CallPurpose", "Outcome", "StartedAt" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_source_started",
                table: "model_call_attempts",
                columns: new[] { "SourceAppUserId", "StartedAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_started_id",
                table: "model_call_attempts",
                columns: new[] { "StartedAt", "Id" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_model_call_attempts_trace",
                table: "model_call_attempts",
                column: "TraceId");

            migrationBuilder.CreateIndex(
                name: "ux_model_call_attempts_logical_attempt",
                table: "model_call_attempts",
                columns: new[] { "LogicalCallId", "AttemptNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_oauth_authorization_requests_ApprovedByUserId",
                table: "oauth_authorization_requests",
                column: "ApprovedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_oauth_authorization_requests_ConsentTokenHash",
                table: "oauth_authorization_requests",
                column: "ConsentTokenHash",
                unique: true,
                filter: "\"ConsentTokenHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_oauth_authorization_requests_ExpiresAt",
                table: "oauth_authorization_requests",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_oauth_authorization_requests_RequestHandle",
                table: "oauth_authorization_requests",
                column: "RequestHandle",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictApplications_ClientId",
                table: "OpenIddictApplications",
                column: "ClientId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictAuthorizations_ApplicationId_Status_Subject_Type",
                table: "OpenIddictAuthorizations",
                columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictScopes_Name",
                table: "OpenIddictScopes",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictTokens_ApplicationId_Status_Subject_Type",
                table: "OpenIddictTokens",
                columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictTokens_AuthorizationId",
                table: "OpenIddictTokens",
                column: "AuthorizationId");

            migrationBuilder.CreateIndex(
                name: "IX_OpenIddictTokens_ReferenceId",
                table: "OpenIddictTokens",
                column: "ReferenceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_closures_DescendantId_AncestorId",
                table: "project_closures",
                columns: new[] { "DescendantId", "AncestorId" });

            migrationBuilder.CreateIndex(
                name: "IX_project_requirements_ClosedBy",
                table: "project_requirements",
                column: "ClosedBy");

            migrationBuilder.CreateIndex(
                name: "IX_project_requirements_CreatedBy",
                table: "project_requirements",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "ix_requirements_project_status_updated",
                table: "project_requirements",
                columns: new[] { "ProjectId", "Status", "UpdatedAt", "Id" },
                descending: new[] { false, false, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_project_sites_SiteId",
                table: "project_sites",
                column: "SiteId");

            migrationBuilder.CreateIndex(
                name: "IX_project_task_events_ActorId",
                table: "project_task_events",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_project_task_events_ProjectId_ActorId_ClientRequestId",
                table: "project_task_events",
                columns: new[] { "ProjectId", "ActorId", "ClientRequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_task_events_ProjectId_TaskId",
                table: "project_task_events",
                columns: new[] { "ProjectId", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_project_task_events_TaskId_Version",
                table: "project_task_events",
                columns: new[] { "TaskId", "Version" },
                descending: new[] { false, true },
                filter: "\"Note\" IS NOT NULL AND \"Kind\" IN ('progress', 'transitioned')");

            migrationBuilder.CreateIndex(
                name: "ix_task_events_points_project_at",
                table: "project_task_events",
                columns: new[] { "ProjectId", "At" },
                filter: "\"PointsDelta\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_AssigneeId_Status_DueDate_Id",
                table: "project_tasks",
                columns: new[] { "AssigneeId", "Status", "DueDate", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_ClosedBy",
                table: "project_tasks",
                column: "ClosedBy");

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_CreatedBy",
                table: "project_tasks",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_DueDate_Id",
                table: "project_tasks",
                columns: new[] { "DueDate", "Id" },
                filter: "\"StatusCategory\" IN ('todo', 'in_progress')")
                .Annotation("Npgsql:IndexInclude", new[] { "ProjectId", "PlannedStartDate", "Status", "StatusCategory", "AssigneeId" });

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_ProjectId_Status_DueDate_Id",
                table: "project_tasks",
                columns: new[] { "ProjectId", "Status", "DueDate", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_project_tasks_Status_DueDate_Id",
                table: "project_tasks",
                columns: new[] { "Status", "DueDate", "Id" })
                .Annotation("Npgsql:IndexInclude", new[] { "ProjectId" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_assignee_gantt",
                table: "project_tasks",
                columns: new[] { "AssigneeId", "DueDate", "Id" })
                .Annotation("Npgsql:IndexInclude", new[] { "PlannedStartDate", "Status" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_assignee_open",
                table: "project_tasks",
                columns: new[] { "AssigneeId", "DueDate", "Id" },
                filter: "\"StatusCategory\" IN ('todo', 'in_progress')")
                .Annotation("Npgsql:IndexInclude", new[] { "PlannedStartDate", "Status", "StatusCategory", "ProjectId" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_gantt",
                table: "project_tasks",
                columns: new[] { "ProjectId", "DueDate", "Id" })
                .Annotation("Npgsql:IndexInclude", new[] { "PlannedStartDate", "Status" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_open",
                table: "project_tasks",
                columns: new[] { "ProjectId", "DueDate", "Id" },
                filter: "\"StatusCategory\" IN ('todo', 'in_progress')")
                .Annotation("Npgsql:IndexInclude", new[] { "PlannedStartDate", "Status", "StatusCategory", "AssigneeId" });

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_open_updated",
                table: "project_tasks",
                columns: new[] { "ProjectId", "Status", "UpdatedAt" },
                filter: "\"StatusCategory\" IN ('todo', 'in_progress')");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_project_requirement",
                table: "project_tasks",
                columns: new[] { "ProjectId", "RequirementId", "StatusCategory", "DueDate", "Id" },
                filter: "\"RequirementId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_tasks_requirement",
                table: "project_tasks",
                column: "RequirementId",
                filter: "\"RequirementId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_project_workflows_UpdatedBy",
                table: "project_workflows",
                column: "UpdatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_project_workspaces_WorkspaceId",
                table: "project_workspaces",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_projects_CreatedBy",
                table: "projects",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_projects_NormalizedName",
                table: "projects",
                column: "NormalizedName",
                unique: true,
                filter: "\"ParentId\" IS NULL AND \"ArchivedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_projects_OwnerUserId",
                table: "projects",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_projects_ParentId_NormalizedName",
                table: "projects",
                columns: new[] { "ParentId", "NormalizedName" },
                unique: true,
                filter: "\"ParentId\" IS NOT NULL AND \"ArchivedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_requirement_command_receipts_CreatedAt",
                table: "requirement_command_receipts",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_requirement_owners_UserId_RequirementId",
                table: "requirement_owners",
                columns: new[] { "UserId", "RequirementId" });

            migrationBuilder.CreateIndex(
                name: "IX_requirement_references_ProjectId_RequirementId",
                table: "requirement_references",
                columns: new[] { "ProjectId", "RequirementId" });

            migrationBuilder.CreateIndex(
                name: "IX_requirement_references_RequirementId_WorkspaceId_NodeId",
                table: "requirement_references",
                columns: new[] { "RequirementId", "WorkspaceId", "NodeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_resource_agent_instructions_updated_by",
                table: "resource_agent_instructions",
                column: "UpdatedByUserId");

            migrationBuilder.CreateIndex(
                name: "ux_resource_agent_instructions_project",
                table: "resource_agent_instructions",
                column: "ProjectId",
                unique: true,
                filter: " \"ProjectId\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "ux_resource_agent_instructions_site",
                table: "resource_agent_instructions",
                column: "SiteId",
                unique: true,
                filter: " \"SiteId\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "ux_resource_agent_instructions_workspace",
                table: "resource_agent_instructions",
                column: "WorkspaceId",
                unique: true,
                filter: " \"WorkspaceId\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_site_access_tickets_ExpiresAt",
                table: "site_access_tickets",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_site_access_tickets_SiteId",
                table: "site_access_tickets",
                column: "SiteId");

            migrationBuilder.CreateIndex(
                name: "IX_site_access_tickets_TokenHash",
                table: "site_access_tickets",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_access_tickets_UserId",
                table: "site_access_tickets",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_site_assets_SiteReleaseId_NormalizedPath",
                table: "site_assets",
                columns: new[] { "SiteReleaseId", "NormalizedPath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_browser_sessions_SiteId",
                table: "site_browser_sessions",
                column: "SiteId");

            migrationBuilder.CreateIndex(
                name: "IX_site_browser_sessions_TokenHash",
                table: "site_browser_sessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_browser_sessions_UserId_ExpiresAt",
                table: "site_browser_sessions",
                columns: new[] { "UserId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_site_public_links_SiteId_CreatedAt",
                table: "site_public_links",
                columns: new[] { "SiteId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_site_public_links_Slug",
                table: "site_public_links",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_public_sessions_ExpiresAt",
                table: "site_public_sessions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_site_public_sessions_LinkId",
                table: "site_public_sessions",
                column: "LinkId");

            migrationBuilder.CreateIndex(
                name: "IX_site_public_sessions_TokenHash",
                table: "site_public_sessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_public_tickets_ExpiresAt",
                table: "site_public_tickets",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_site_public_tickets_LinkId",
                table: "site_public_tickets",
                column: "LinkId");

            migrationBuilder.CreateIndex(
                name: "IX_site_public_tickets_SiteId",
                table: "site_public_tickets",
                column: "SiteId");

            migrationBuilder.CreateIndex(
                name: "IX_site_public_tickets_TokenHash",
                table: "site_public_tickets",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_releases_AuthorUserId",
                table: "site_releases",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_site_releases_SiteId_CreatedAt",
                table: "site_releases",
                columns: new[] { "SiteId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_site_search_projections_ExtractedText",
                table: "site_search_projections",
                column: "ExtractedText")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_site_search_projections_SecurityRiskLevel",
                table: "site_search_projections",
                column: "SecurityRiskLevel");

            migrationBuilder.CreateIndex(
                name: "IX_site_search_projections_State_NextAttemptAt",
                table: "site_search_projections",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_site_search_projections_Summary",
                table: "site_search_projections",
                column: "Summary")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_site_subdomain_reservations_CooldownUntil",
                table: "site_subdomain_reservations",
                column: "CooldownUntil");

            migrationBuilder.CreateIndex(
                name: "ix_sites_custom_subdomain",
                table: "sites",
                column: "CustomSubdomain",
                unique: true,
                filter: "\"CustomSubdomain\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_sites_OwnerUserId",
                table: "sites",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_command_receipts_ActorId",
                table: "software_release_command_receipts",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ActorId",
                table: "software_release_entries",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ProjectId_OccurredAt",
                table: "software_release_entries",
                columns: new[] { "ProjectId", "OccurredAt" },
                filter: "\"Kind\" = 'result'");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ProjectId_ReleaseId",
                table: "software_release_entries",
                columns: new[] { "ProjectId", "ReleaseId" });

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ReleaseId_EnvironmentKey_OccurredA~",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "EnvironmentKey", "OccurredAt", "RootSeq" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ReleaseId_EnvironmentKey_Seq",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "EnvironmentKey", "Seq" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ReleaseId_ReplacesVoidId",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "ReplacesVoidId" },
                unique: true,
                filter: "\"ReplacesVoidId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ReleaseId_Seq",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_ReleaseId_SupersedesId",
                table: "software_release_entries",
                columns: new[] { "ReleaseId", "SupersedesId" },
                unique: true,
                filter: "\"SupersedesId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_software_release_entries_RollbackToReleaseId",
                table: "software_release_entries",
                column: "RollbackToReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_software_releases_ProjectId_ComponentKey_VersionKey",
                table: "software_releases",
                columns: new[] { "ProjectId", "ComponentKey", "VersionKey" },
                unique: true,
                filter: "\"VoidedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_software_releases_ProjectId_RegisteredAt_Id",
                table: "software_releases",
                columns: new[] { "ProjectId", "RegisteredAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_software_releases_RegisteredAt_Id",
                table: "software_releases",
                columns: new[] { "RegisteredAt", "Id" },
                descending: new bool[0],
                filter: "\"VoidedAt\" IS NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "ProjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_software_releases_RegisteredBy",
                table: "software_releases",
                column: "RegisteredBy");

            migrationBuilder.CreateIndex(
                name: "IX_software_releases_VoidedBy",
                table: "software_releases",
                column: "VoidedBy");

            migrationBuilder.CreateIndex(
                name: "ix_task_attachments_event",
                table: "task_attachments",
                columns: new[] { "TaskId", "EventVersion", "Id" },
                filter: "\"ScopeKind\" = 'event'");

            migrationBuilder.CreateIndex(
                name: "ix_task_attachments_requirement_active",
                table: "task_attachments",
                columns: new[] { "RequirementId", "AddedVersion", "Id" },
                filter: "\"ScopeKind\" = 'requirement' AND \"RemovedVersion\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_task_attachments_staged_expires",
                table: "task_attachments",
                column: "ExpiresAt",
                filter: "\"ScopeKind\" = 'staged'");

            migrationBuilder.CreateIndex(
                name: "ix_task_attachments_staged_uploader",
                table: "task_attachments",
                columns: new[] { "ProjectId", "UploadedBy", "UploadedAt" },
                filter: "\"ScopeKind\" = 'staged'");

            migrationBuilder.CreateIndex(
                name: "ix_task_attachments_task_active",
                table: "task_attachments",
                columns: new[] { "TaskId", "AddedVersion", "Id" },
                filter: "\"ScopeKind\" = 'task' AND \"RemovedVersion\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_task_attachments_UploadedBy",
                table: "task_attachments",
                column: "UploadedBy");

            migrationBuilder.CreateIndex(
                name: "IX_task_references_ProjectId_TaskId",
                table: "task_references",
                columns: new[] { "ProjectId", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_task_references_ReleaseId_ResultId",
                table: "task_references",
                columns: new[] { "ReleaseId", "ResultId" });

            migrationBuilder.CreateIndex(
                name: "IX_task_references_ReleaseId_TaskId_ProjectId_ResultId",
                table: "task_references",
                columns: new[] { "ReleaseId", "TaskId", "ProjectId", "ResultId" },
                filter: "\"RemovedVersion\" IS NULL AND \"Kind\" = 'release'");

            migrationBuilder.CreateIndex(
                name: "IX_task_references_TaskId_Kind_IdentityKey",
                table: "task_references",
                columns: new[] { "TaskId", "Kind", "IdentityKey" },
                unique: true,
                filter: "\"RemovedVersion\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_task_tags_key",
                table: "task_tags",
                columns: new[] { "TagKey", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "ix_task_tags_project_key",
                table: "task_tags",
                columns: new[] { "ProjectId", "TagKey", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_task_tags_ProjectId_TaskId",
                table: "task_tags",
                columns: new[] { "ProjectId", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_web_sessions_CreatedAt",
                table: "web_sessions",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_web_sessions_UserId_ExpiresAt",
                table: "web_sessions",
                columns: new[] { "UserId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_web_sessions_UserId_RefreshExpiresAt",
                table: "web_sessions",
                columns: new[] { "UserId", "RefreshExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_workspaces_OwnerUserId",
                table: "workspaces",
                column: "OwnerUserId");

            migrationBuilder.AddForeignKey(
                name: "FK_agent_rule_templates_local_owner_CreatedByUserId",
                table: "agent_rule_templates",
                column: "CreatedByUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_agent_rule_templates_local_owner_UpdatedByUserId",
                table: "agent_rule_templates",
                column: "UpdatedByUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_commands_local_owner_ActorId",
                table: "analytics_commands",
                column: "ActorId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboard_cards_analytics_dashboards_ScopeKey_Das~",
                table: "analytics_dashboard_cards",
                columns: new[] { "ScopeKey", "DashboardId" },
                principalTable: "analytics_dashboards",
                principalColumns: new[] { "ScopeKey", "Id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboard_cards_analytics_reports_ScopeKey_Report~",
                table: "analytics_dashboard_cards",
                columns: new[] { "ScopeKey", "ReportId" },
                principalTable: "analytics_reports",
                principalColumns: new[] { "ScopeKey", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboards_local_owner_CreatedBy",
                table: "analytics_dashboards",
                column: "CreatedBy",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboards_local_owner_OwnerUserId",
                table: "analytics_dashboards",
                column: "OwnerUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboards_local_owner_UpdatedBy",
                table: "analytics_dashboards",
                column: "UpdatedBy",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_dashboards_projects_ProjectId",
                table: "analytics_dashboards",
                column: "ProjectId",
                principalTable: "projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_reports_local_owner_CreatedBy",
                table: "analytics_reports",
                column: "CreatedBy",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_reports_local_owner_OwnerUserId",
                table: "analytics_reports",
                column: "OwnerUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_reports_local_owner_UpdatedBy",
                table: "analytics_reports",
                column: "UpdatedBy",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_analytics_reports_projects_ProjectId",
                table: "analytics_reports",
                column: "ProjectId",
                principalTable: "projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_automation_command_receipts_local_owner_ActorId",
                table: "automation_command_receipts",
                column: "ActorId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_discussion_comments_local_owner_AuthorUserId",
                table: "discussion_comments",
                column: "AuthorUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_discussion_comments_local_owner_DeletedByUserId",
                table: "discussion_comments",
                column: "DeletedByUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_discussion_text_projections_file_revisions_RevisionId",
                table: "discussion_text_projections",
                column: "RevisionId",
                principalTable: "file_revisions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_file_nodes_workspaces_WorkspaceId",
                table: "file_nodes",
                column: "WorkspaceId",
                principalTable: "workspaces",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_file_revisions_local_owner_AuthorUserId",
                table: "file_revisions",
                column: "AuthorUserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_file_share_links_workspaces_WorkspaceId",
                table: "file_share_links",
                column: "WorkspaceId",
                principalTable: "workspaces",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_html_preview_tickets_local_owner_UserId",
                table: "html_preview_tickets",
                column: "UserId",
                principalTable: "local_owner",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_html_preview_tickets_workspaces_WorkspaceId",
                table: "html_preview_tickets",
                column: "WorkspaceId",
                principalTable: "workspaces",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_local_owner_workspaces_DefaultWorkspaceId",
                table: "local_owner",
                column: "DefaultWorkspaceId",
                principalTable: "workspaces",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.Sql("""
                ALTER TABLE analytics_dashboard_cards ADD CONSTRAINT ux_analytics_dashboard_cards_position
                UNIQUE ("DashboardId", "Position") DEFERRABLE INITIALLY DEFERRED;
                """);
            migrationBuilder.Sql(EnsureTaskConstraints);
        }

        // RC1 recorded this migration before the three project-scoped constraints were added.
        // Reuse the same transactional SQL on upgrade, without rewriting user data.
        internal const string EnsureTaskConstraints = """
            DO $upgrade$
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended('cairn:rc1:task-constraints', 0));
                IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'project_tasks'::regclass
                               AND conname = 'fk_project_tasks_requirement' AND contype = 'f' AND convalidated) THEN
                    ALTER TABLE project_tasks ADD CONSTRAINT fk_project_tasks_requirement
                        FOREIGN KEY ("ProjectId", "RequirementId") REFERENCES project_requirements ("ProjectId", "Id") MATCH SIMPLE ON DELETE RESTRICT;
                END IF;
                IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'task_attachments'::regclass
                               AND conname = 'fk_task_attachments_task' AND contype = 'f' AND convalidated) THEN
                    ALTER TABLE task_attachments ADD CONSTRAINT fk_task_attachments_task
                        FOREIGN KEY ("ProjectId", "TaskId") REFERENCES project_tasks ("ProjectId", "Id") MATCH SIMPLE ON DELETE RESTRICT;
                END IF;
                IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'task_attachments'::regclass
                               AND conname = 'fk_task_attachments_requirement' AND contype = 'f' AND convalidated) THEN
                    ALTER TABLE task_attachments ADD CONSTRAINT fk_task_attachments_requirement
                        FOREIGN KEY ("ProjectId", "RequirementId") REFERENCES project_requirements ("ProjectId", "Id") MATCH SIMPLE ON DELETE RESTRICT;
                END IF;
            END
            $upgrade$;
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE task_attachments DROP CONSTRAINT IF EXISTS fk_task_attachments_requirement;
                ALTER TABLE task_attachments DROP CONSTRAINT IF EXISTS fk_task_attachments_task;
                ALTER TABLE project_tasks DROP CONSTRAINT IF EXISTS fk_project_tasks_requirement;
                DROP FUNCTION public.task_date_trunc_shanghai(text, timestamptz);
                DROP FUNCTION public.task_date_trunc_date(text, date);
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_workspaces_local_owner_OwnerUserId",
                table: "workspaces");

            migrationBuilder.DropTable(
                name: "agent_rule_templates");

            migrationBuilder.DropTable(
                name: "analytics_commands");

            migrationBuilder.DropTable(
                name: "analytics_dashboard_cards");

            migrationBuilder.DropTable(
                name: "audit_events");

            migrationBuilder.DropTable(
                name: "auth_policy_settings");

            migrationBuilder.DropTable(
                name: "automation_command_receipts");

            migrationBuilder.DropTable(
                name: "device_pairing_codes");

            migrationBuilder.DropTable(
                name: "diagnostic_logs");

            migrationBuilder.DropTable(
                name: "discussion_comments");

            migrationBuilder.DropTable(
                name: "discussion_text_projections");

            migrationBuilder.DropTable(
                name: "file_search_chunks");

            migrationBuilder.DropTable(
                name: "file_search_projections");

            migrationBuilder.DropTable(
                name: "file_share_links");

            migrationBuilder.DropTable(
                name: "html_preview_tickets");

            migrationBuilder.DropTable(
                name: "log_archive_batches");

            migrationBuilder.DropTable(
                name: "log_archive_run_states");

            migrationBuilder.DropTable(
                name: "log_retention_policies");

            migrationBuilder.DropTable(
                name: "model_call_attempts");

            migrationBuilder.DropTable(
                name: "oauth_authorization_requests");

            migrationBuilder.DropTable(
                name: "OpenIddictScopes");

            migrationBuilder.DropTable(
                name: "OpenIddictTokens");

            migrationBuilder.DropTable(
                name: "project_closures");

            migrationBuilder.DropTable(
                name: "project_command_receipts");

            migrationBuilder.DropTable(
                name: "project_sites");

            migrationBuilder.DropTable(
                name: "project_workflows");

            migrationBuilder.DropTable(
                name: "project_workspaces");

            migrationBuilder.DropTable(
                name: "requirement_command_receipts");

            migrationBuilder.DropTable(
                name: "requirement_owners");

            migrationBuilder.DropTable(
                name: "requirement_references");

            migrationBuilder.DropTable(
                name: "resource_agent_instructions");

            migrationBuilder.DropTable(
                name: "site_access_tickets");

            migrationBuilder.DropTable(
                name: "site_assets");

            migrationBuilder.DropTable(
                name: "site_browser_sessions");

            migrationBuilder.DropTable(
                name: "site_public_sessions");

            migrationBuilder.DropTable(
                name: "site_public_tickets");

            migrationBuilder.DropTable(
                name: "site_search_projections");

            migrationBuilder.DropTable(
                name: "site_subdomain_reservations");

            migrationBuilder.DropTable(
                name: "software_release_command_receipts");

            migrationBuilder.DropTable(
                name: "task_attachments");

            migrationBuilder.DropTable(
                name: "task_references");

            migrationBuilder.DropTable(
                name: "task_tags");

            migrationBuilder.DropTable(
                name: "user_preferences");

            migrationBuilder.DropTable(
                name: "web_sessions");

            migrationBuilder.DropTable(
                name: "analytics_dashboards");

            migrationBuilder.DropTable(
                name: "analytics_reports");

            migrationBuilder.DropTable(
                name: "discussion_threads");

            migrationBuilder.DropTable(
                name: "file_revisions");

            migrationBuilder.DropTable(
                name: "index_runs");

            migrationBuilder.DropTable(
                name: "OpenIddictAuthorizations");

            migrationBuilder.DropTable(
                name: "project_requirements");

            migrationBuilder.DropTable(
                name: "site_releases");

            migrationBuilder.DropTable(
                name: "site_public_links");

            migrationBuilder.DropTable(
                name: "project_task_events");

            migrationBuilder.DropTable(
                name: "software_release_entries");

            migrationBuilder.DropTable(
                name: "file_nodes");

            migrationBuilder.DropTable(
                name: "OpenIddictApplications");

            migrationBuilder.DropTable(
                name: "sites");

            migrationBuilder.DropTable(
                name: "project_tasks");

            migrationBuilder.DropTable(
                name: "software_releases");

            migrationBuilder.DropTable(
                name: "projects");

            migrationBuilder.DropTable(
                name: "local_owner");

            migrationBuilder.DropTable(
                name: "workspaces");
        }
    }
}
