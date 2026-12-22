using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cairn.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExternalAuthProvidersAndBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AuthIssuer",
                table: "web_sessions",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AuthProviderDisplayName",
                table: "web_sessions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AuthProviderSlug",
                table: "web_sessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ExternalIdentityId",
                table: "web_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "device_login_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HandleHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false, defaultValue: ""),
                    ProviderSlug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CodeChallenge = table.Column<string>(type: "character varying(43)", maxLength: 43, nullable: false),
                    ClientState = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RedirectMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LoopbackPort = table.Column<int>(type: "integer", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    PageTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    VerifiedProviderId = table.Column<Guid>(type: "uuid", nullable: true),
                    VerifiedProviderVersion = table.Column<int>(type: "integer", nullable: true),
                    VerifiedExternalIdentityId = table.Column<Guid>(type: "uuid", nullable: true),
                    VerifiedIssuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    VerifiedProviderSlug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    VerifiedProviderDisplayName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    VerifiedIdentitySummary = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    VerifiedBrowserTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ApprovedAuthVersion = table.Column<long>(type: "bigint", nullable: true),
                    ExchangeCodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CodeExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeniedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_login_requests", x => x.Id);
                    table.CheckConstraint("ck_device_login_requests_client", " \"ClientId\" IN ('cairn-desktop', 'cairn-cli') ");
                    table.CheckConstraint("ck_device_login_requests_client_state", " \"ClientState\" COLLATE \"C\" ~ '^[A-Za-z0-9_-]{22,64}$' ");
                    table.CheckConstraint("ck_device_login_requests_code_challenge", " \"CodeChallenge\" COLLATE \"C\" ~ '^[A-Za-z0-9_-]{43}$' ");
                    table.CheckConstraint("ck_device_login_requests_loopback_port", " (\"RedirectMode\" = 'loopback' AND \"LoopbackPort\" IS NOT NULL AND \"LoopbackPort\" BETWEEN 1024 AND 65535) OR (\"RedirectMode\" = 'manual_code' AND \"LoopbackPort\" IS NULL) ");
                    table.CheckConstraint("ck_device_login_requests_redirect_mode", " \"RedirectMode\" IN ('loopback', 'manual_code') ");
                    table.CheckConstraint("ck_device_login_requests_status", " \"Status\" IN ('pending', 'verified', 'approved', 'consumed', 'denied', 'expired') ");
                    table.CheckConstraint("ck_device_login_requests_status_invariant", " (\"Status\" = 'pending' AND \"ExchangeCodeHash\" IS NULL AND \"CodeExpiresAt\" IS NULL AND \"ConsumedAt\" IS NULL AND \"ApprovedAuthVersion\" IS NULL AND \"DeniedAt\" IS NULL) OR (\"Status\" = 'verified' AND \"VerifiedProviderSlug\" IS NOT NULL AND \"VerifiedIdentitySummary\" IS NOT NULL AND \"VerifiedBrowserTokenHash\" IS NOT NULL AND \"VerifiedExternalIdentityId\" IS NOT NULL AND \"VerifiedIssuer\" IS NOT NULL AND \"ExchangeCodeHash\" IS NULL AND \"CodeExpiresAt\" IS NULL AND \"ConsumedAt\" IS NULL AND \"ApprovedAuthVersion\" IS NULL AND \"DeniedAt\" IS NULL) OR (\"Status\" = 'approved' AND \"VerifiedProviderSlug\" IS NOT NULL AND \"VerifiedIdentitySummary\" IS NOT NULL AND \"VerifiedBrowserTokenHash\" IS NOT NULL AND \"VerifiedExternalIdentityId\" IS NOT NULL AND \"VerifiedIssuer\" IS NOT NULL AND \"ApprovedAuthVersion\" IS NOT NULL AND \"ExchangeCodeHash\" IS NOT NULL AND \"CodeExpiresAt\" IS NOT NULL AND \"CodeExpiresAt\" <= \"ExpiresAt\" AND \"ConsumedAt\" IS NULL AND \"DeniedAt\" IS NULL) OR (\"Status\" = 'consumed' AND \"ConsumedAt\" IS NOT NULL AND \"ExchangeCodeHash\" IS NULL AND \"CodeExpiresAt\" IS NULL AND \"ApprovedAuthVersion\" IS NOT NULL AND \"VerifiedExternalIdentityId\" IS NOT NULL AND \"VerifiedIssuer\" IS NOT NULL AND \"DeniedAt\" IS NULL) OR (\"Status\" = 'denied' AND \"DeniedAt\" IS NOT NULL AND \"ExchangeCodeHash\" IS NULL AND \"CodeExpiresAt\" IS NULL AND \"ConsumedAt\" IS NULL) OR (\"Status\" = 'expired' AND \"ExchangeCodeHash\" IS NULL AND \"CodeExpiresAt\" IS NULL AND \"ConsumedAt\" IS NULL AND \"DeniedAt\" IS NULL) ");
                    table.CheckConstraint("ck_device_login_requests_version", " \"Version\" >= 1 ");
                });

            migrationBuilder.CreateTable(
                name: "external_auth_providers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    GitHubAppType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DisplayName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Authority = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    NormalizedIssuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ClientSecretProtected = table.Column<string>(type: "text", nullable: true),
                    Scopes = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, defaultValue: ""),
                    AllowedOwnerSubject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    AllowedOwnerEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    AllowedGoogleHostedDomain = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    GoogleSelectAccount = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    GitHubSelectAccount = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false, defaultValue: 100),
                    Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_external_auth_providers", x => x.Id);
                    table.CheckConstraint("ck_external_auth_providers_authority_nonempty", " char_length(\"Authority\") > 0 ");
                    table.CheckConstraint("ck_external_auth_providers_github_app_type", " (\"Kind\" = 'github' AND \"GitHubAppType\" IS NOT NULL AND \"GitHubAppType\" IN ('classic_oauth_app', 'github_app')) OR (\"Kind\" <> 'github' AND \"GitHubAppType\" IS NULL) ");
                    table.CheckConstraint("ck_external_auth_providers_github_slug", " \"Kind\" <> 'github' OR (\"Slug\" = 'github' AND \"Authority\" = 'https://github.com') ");
                    table.CheckConstraint("ck_external_auth_providers_google_slug", " \"Kind\" <> 'google' OR (\"Slug\" = 'google' AND \"Authority\" = 'https://accounts.google.com') ");
                    table.CheckConstraint("ck_external_auth_providers_kind", " \"Kind\" IN ('google', 'github', 'oidc') ");
                    table.CheckConstraint("ck_external_auth_providers_normalized_issuer_nonempty", " char_length(\"NormalizedIssuer\") > 0 ");
                    table.CheckConstraint("ck_external_auth_providers_slug_format", " \"Slug\" COLLATE \"C\" ~ '^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$' ");
                    table.CheckConstraint("ck_external_auth_providers_version", " \"Version\" >= 1 ");
                });

            migrationBuilder.CreateTable(
                name: "external_auth_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    AllowLocalLoopbackWithoutLogin = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_external_auth_settings", x => x.Id);
                    table.CheckConstraint("ck_external_auth_settings_singleton", " \"Id\" = 1 ");
                });

            migrationBuilder.CreateTable(
                name: "owner_external_identities",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderId = table.Column<Guid>(type: "uuid", nullable: true),
                    OriginKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ProviderKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ExternalEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    ExternalLogin = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BoundAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastLoginAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_owner_external_identities", x => x.Id);
                    table.CheckConstraint("ck_owner_external_identities_kind", " \"ProviderKind\" IN ('google', 'github', 'oidc') ");
                    table.CheckConstraint("ck_owner_external_identities_origin", " \"OriginKind\" IN ('host_managed', 'database') ");
                    table.CheckConstraint("ck_owner_external_identities_owner", " \"OwnerId\" = '40f9a214-8de7-4e2c-8d88-1c89094ecdd5' ");
                    table.ForeignKey(
                        name: "FK_owner_external_identities_external_auth_providers_ProviderId",
                        column: x => x.ProviderId,
                        principalTable: "external_auth_providers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_owner_external_identities_local_owner_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "local_owner",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pending_external_binds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BindSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    BindAuthVersion = table.Column<long>(type: "bigint", nullable: false),
                    ProviderId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderVersion = table.Column<int>(type: "integer", nullable: false),
                    ProviderKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ExternalEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    ExternalLogin = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pending_external_binds", x => x.Id);
                    table.CheckConstraint("ck_pending_external_binds_kind", " \"ProviderKind\" IN ('google', 'github', 'oidc') ");
                    table.ForeignKey(
                        name: "FK_pending_external_binds_external_auth_providers_ProviderId",
                        column: x => x.ProviderId,
                        principalTable: "external_auth_providers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_web_sessions_ExternalIdentityId",
                table: "web_sessions",
                column: "ExternalIdentityId");

            migrationBuilder.CreateIndex(
                name: "IX_device_login_requests_ExchangeCodeHash",
                table: "device_login_requests",
                column: "ExchangeCodeHash",
                unique: true,
                filter: "\"ExchangeCodeHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_device_login_requests_ExpiresAt",
                table: "device_login_requests",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_device_login_requests_HandleHash",
                table: "device_login_requests",
                column: "HandleHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_auth_providers_NormalizedIssuer",
                table: "external_auth_providers",
                column: "NormalizedIssuer",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_auth_providers_Slug",
                table: "external_auth_providers",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_owner_external_identities_Issuer",
                table: "owner_external_identities",
                column: "Issuer",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_owner_external_identities_OwnerId",
                table: "owner_external_identities",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_owner_external_identities_ProviderId",
                table: "owner_external_identities",
                column: "ProviderId");

            migrationBuilder.CreateIndex(
                name: "IX_pending_external_binds_ExpiresAt",
                table: "pending_external_binds",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_pending_external_binds_ProviderId",
                table: "pending_external_binds",
                column: "ProviderId");

            migrationBuilder.CreateIndex(
                name: "IX_pending_external_binds_TokenHash",
                table: "pending_external_binds",
                column: "TokenHash",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_web_sessions_owner_external_identities_ExternalIdentityId",
                table: "web_sessions",
                column: "ExternalIdentityId",
                principalTable: "owner_external_identities",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.Sql("""
                INSERT INTO owner_external_identities ("Id", "OwnerId", "ProviderId", "OriginKind", "ProviderKind", "Issuer", "Subject", "BoundAt")
                SELECT '7d7d96f0-9b34-4a5d-9b56-000000000001', "Id", NULL, 'host_managed',
                       CASE WHEN "OidcIssuer" = 'https://accounts.google.com' THEN 'google' ELSE 'oidc' END,
                       "OidcIssuer", "OidcSubject", NOW()
                FROM local_owner
                WHERE "OidcIssuer" IS NOT NULL AND "OidcSubject" IS NOT NULL
                ON CONFLICT ("Issuer") DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_web_sessions_owner_external_identities_ExternalIdentityId",
                table: "web_sessions");

            migrationBuilder.DropTable(
                name: "device_login_requests");

            migrationBuilder.DropTable(
                name: "external_auth_settings");

            migrationBuilder.DropTable(
                name: "owner_external_identities");

            migrationBuilder.DropTable(
                name: "pending_external_binds");

            migrationBuilder.DropTable(
                name: "external_auth_providers");

            migrationBuilder.DropIndex(
                name: "IX_web_sessions_ExternalIdentityId",
                table: "web_sessions");

            migrationBuilder.DropColumn(
                name: "AuthIssuer",
                table: "web_sessions");

            migrationBuilder.DropColumn(
                name: "AuthProviderDisplayName",
                table: "web_sessions");

            migrationBuilder.DropColumn(
                name: "AuthProviderSlug",
                table: "web_sessions");

            migrationBuilder.DropColumn(
                name: "ExternalIdentityId",
                table: "web_sessions");
        }
    }
}
