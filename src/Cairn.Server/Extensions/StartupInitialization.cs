using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Data.Migrations;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Extensions;

internal static class StartupInitialization
{
    internal static async Task InitializeAsync(IServiceProvider services, CancellationToken ct)
    {
        var database = services.GetRequiredService<CairnDbContext>().Database;
        await database.MigrateAsync(ct);
        await database.ExecuteSqlRawAsync(InitialPersonalSchema.EnsureTaskConstraints, ct);
        await database.ExecuteSqlRawAsync("""
            INSERT INTO owner_external_identities ("Id", "OwnerId", "ProviderId", "OriginKind", "ProviderKind", "Issuer", "Subject", "BoundAt")
            SELECT '7d7d96f0-9b34-4a5d-9b56-000000000001', "Id", NULL, 'host_managed',
                   CASE WHEN "OidcIssuer" = 'https://accounts.google.com' THEN 'google' ELSE 'oidc' END,
                   "OidcIssuer", "OidcSubject", NOW()
            FROM local_owner
            WHERE "OidcIssuer" IS NOT NULL AND "OidcSubject" IS NOT NULL
            ON CONFLICT ("Issuer") DO NOTHING;
            """, ct);
        await services.GetRequiredService<PersonalWorkspaceService>().SeedAsync(ct);
        await DeviceClientRegistration.EnsureAsync(services, ct);
        await services.GetRequiredService<AgentRuleTemplateSeeder>().SeedAsync(ct);
    }
}
