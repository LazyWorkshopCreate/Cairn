using System.Globalization;
using System.Text.RegularExpressions;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.AgentInstructions;

internal static partial class BuiltInAgentRuleTemplates
{
    internal sealed record Baseline(string Key, string ResourceKind, string Category, string Name,
        string Description, string Content, int SortOrder, int Version);

    public static IReadOnlyDictionary<string, Baseline> All { get; } = Load();

    private static Dictionary<string, Baseline> Load()
    {
        using var stream = typeof(BuiltInAgentRuleTemplates).Assembly.GetManifestResourceStream("BuiltInAgentRuleTemplates.md")
            ?? throw new InvalidOperationException("Built-in rule template catalog is missing.");
        using var reader = new StreamReader(stream);
        var blocks = TemplateBlocks().Matches(reader.ReadToEnd().ReplaceLineEndings("\n"));
        var catalog = blocks.Select(match => new Baseline(
            match.Groups["key"].Value,
            match.Groups["kind"].Value,
            match.Groups["category"].Value,
            match.Groups["name"].Value,
            match.Groups["description"].Value,
            AgentInstructionTextValidator.Validate(match.Groups["content"].Value, allowEmpty: false),
            int.Parse(match.Groups["order"].Value, CultureInfo.InvariantCulture),
            Version: BaselineVersionFor(match.Groups["key"].Value))).ToDictionary(item => item.Key, StringComparer.Ordinal);
        if (catalog.Count == 0) throw new InvalidOperationException("Built-in rule template catalog has no template entries.");
        return catalog;
    }

    private static int BaselineVersionFor(string key) => key switch
    {
        "proj-service-delivery" => 3,
        _ => 2
    };

    [GeneratedRegex("""
        ^\#\#\#\ \d+\.\d+\ `(?<key>[a-z0-9-]+)`｜(?<name>[^\n]+)\n\n
        -\ \*\*资源类型\*\*：`(?<kind>workspace|project|site)`\ ·\ \*\*分类\*\*：`(?<category>[^`]+)`\ ·\ \*\*默认排序\*\*：`(?<order>\d+)`\n
        -\ \*\*简介\*\*：(?<description>[^\n]+)\n\n
        ````markdown\n(?<content>[\s\S]*?)\n^````$
        """, RegexOptions.Multiline | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex TemplateBlocks();
}

internal sealed class AgentRuleTemplateSeeder(CairnDbContext db, TimeProvider clock, ILogger<AgentRuleTemplateSeeder> logger)
{
    public async Task SeedAfterExternalMigrationAsync(CancellationToken ct)
    {
        var tableExists = await db.Database.SqlQuery<bool>(
            $"""SELECT to_regclass('agent_rule_templates') IS NOT NULL AS "Value" """).SingleAsync(ct);
        if (tableExists) await SeedAsync(ct);
        else logger.LogWarning("Apply the AgentRuleTemplates migration before seeding built-in rule templates");
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        foreach (var baseline in BuiltInAgentRuleTemplates.All.Values)
        {
            var now = clock.GetUtcNow();
            for (var attempt = 0; ; attempt++)
            {
                // A retained TemplateKey identifies a baseline even after soft deletion.
                if (await db.AgentRuleTemplates.AnyAsync(row => row.TemplateKey == baseline.Key, ct)) break;

                var name = attempt switch
                {
                    0 => baseline.Name,
                    1 => baseline.Name + "（系统内置）",
                    _ => baseline.Name + FormattableString.Invariant($"（系统内置 #{attempt}）")
                };
                var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO agent_rule_templates (
                        "Id", "TemplateKey", "IsBuiltIn", "BaselineVersion", "IsCustomized", "ResourceKind",
                        "Category", "Name", "NormalizedName", "Description", "Content", "SortOrder", "IsEnabled",
                        "Version", "CreatedAt", "UpdatedAt")
                    VALUES ({Guid.NewGuid()}, {baseline.Key}, TRUE, {baseline.Version}, FALSE, {baseline.ResourceKind},
                        {baseline.Category}, {name}, {name.ToUpperInvariant()}, {baseline.Description}, {baseline.Content},
                        {baseline.SortOrder}, TRUE, 1, {now}, {now})
                    ON CONFLICT DO NOTHING;
                    """, ct);
                if (inserted == 0) continue;
                if (attempt > 0)
                    logger.LogWarning("Built-in rule template {TemplateKey} was inserted with a disambiguated name", baseline.Key);
                break;
            }
        }
    }
}
