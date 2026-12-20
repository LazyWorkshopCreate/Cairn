using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Cairn.Server.Data;

public sealed class CairnDbContextFactory : IDesignTimeDbContextFactory<CairnDbContext>
{
    public CairnDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Main")
            ?? throw new InvalidOperationException("ConnectionStrings__Main is required for EF tools.");
        return new CairnDbContext(new DbContextOptionsBuilder<CairnDbContext>()
            .UseNpgsql(connectionString).UseOpenIddict().Options);
    }
}
