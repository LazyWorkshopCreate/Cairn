using System.Reflection;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;

namespace Cairn.Server.Tests.Infrastructure;

public sealed class TestArchitectureGuardTests
{
    [Fact]
    public void BackendAndTestsContainOnlyCairnIdentitiesAndModels()
    {
        var forbidden = new[]
        {
            "vista" + "china", "vista" + "-knowledge", "knowledge" + "-asset://", ":" + "8080",
            "DNT" + "Captcha", "Skia" + "Sharp", "Knowledge" + ".Converter",
            "We" + "com", "Support" + "Portal", "Assis" + "tants", "Agent" + "WriteProof",
            "Cin" + "ema", "Customer" + "Account", "Workspace" + "Member", "Workspace" + "GroupGrant",
            "Workspace" + "Invitation", "Site" + "Member", "Site" + "GroupGrant"
        };

        foreach (var folder in new[] { "src", "tests" })
        {
            var root = Path.Combine(LiveCairn.RepositoryRoot, folder);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                if (relative.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj")
                    || Path.GetExtension(file) is not (".cs" or ".csproj" or ".md" or ".json")) continue;
                var contents = File.ReadAllText(file);
                foreach (var identity in forbidden)
                    Assert.False(contents.Contains(identity, StringComparison.OrdinalIgnoreCase),
                        $"{folder}/{relative} contains the retired identifier {identity}.");
            }
        }
    }

    [Fact]
    public void EmbeddedPolicyAndTemplatesLoadFromTheBackendAssembly()
    {
        var assembly = typeof(CairnDbContext).Assembly;
        Assert.Equal("cairn-server", assembly.GetName().Name);
        Assert.Contains("BuiltInAgentRuleTemplates.md", assembly.GetManifestResourceNames());
        using var policy = assembly.GetManifestResourceStream("CairnAccessPolicy.md");
        Assert.NotNull(policy);
        using var reader = new StreamReader(policy);
        Assert.Contains("cairn.read", reader.ReadToEnd());

        var templates = BuiltInAgentRuleTemplates.All.Values;
        Assert.Equal(9, templates.Count(template => template.ResourceKind == "workspace"));
        Assert.Equal(7, templates.Count(template => template.ResourceKind == "project"));
        Assert.Equal(5, templates.Count(template => template.ResourceKind == "site"));
        Assert.All(templates, template => Assert.StartsWith("#", template.Content));

        var controllers = assembly.GetExportedTypes().Where(type => type.Name.EndsWith("Controller", StringComparison.Ordinal));
        Assert.All(controllers.SelectMany(type => type.GetMethods().Cast<MemberInfo>().Append(type)),
            member => Assert.Null(member.GetCustomAttribute<AllowAnonymousAttribute>()));
    }

    [Fact]
    public void FrozenSchemaContainsItsPostgresOnlyInvariants()
    {
        var folder = Path.Combine(LiveCairn.RepositoryRoot, "src", "Cairn.Server", "Data", "Migrations");
        var path = Assert.Single(Directory.GetFiles(folder, "*_InitialPersonalSchema.cs"));
        Assert.Single(Directory.GetFiles(folder, "*_InitialPersonalSchema.Designer.cs"));
        Assert.Equal(3, Directory.GetFiles(folder, "*.cs").Length);
        var migration = File.ReadAllText(path);
        Assert.Contains("CREATE EXTENSION IF NOT EXISTS pg_trgm", migration);
        Assert.Contains("gin_trgm_ops", migration);
        Assert.Contains("fk_task_references_release_result", migration);
        Assert.Contains("ux_analytics_dashboard_cards_position", migration);
        Assert.Contains("DEFERRABLE INITIALLY DEFERRED", migration);
        Assert.Contains("task_date_trunc_shanghai", migration);
        Assert.Contains("task_date_trunc_date", migration);
        Assert.Contains("device_pairing_codes", migration);
        Assert.Contains("DefaultWorkspaceId", migration);
    }
}
