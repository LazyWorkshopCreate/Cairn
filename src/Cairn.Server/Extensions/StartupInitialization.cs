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
        await services.GetRequiredService<PersonalWorkspaceService>().SeedAsync(ct);
        await DeviceClientRegistration.EnsureAsync(services, ct);
        await services.GetRequiredService<AgentRuleTemplateSeeder>().SeedAsync(ct);
    }
}
