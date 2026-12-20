using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Extensions;

internal static class StartupInitialization
{
    internal static async Task InitializeAsync(IServiceProvider services, CancellationToken ct)
    {
        await services.GetRequiredService<CairnDbContext>().Database.MigrateAsync(ct);
        await services.GetRequiredService<PersonalWorkspaceService>().SeedAsync(ct);
        await DeviceClientRegistration.EnsureAsync(services, ct);
        await services.GetRequiredService<AgentRuleTemplateSeeder>().SeedAsync(ct);
    }
}
