using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

public static class McpToolCatalog
{
    private static readonly Lazy<FrozenDictionary<string, ToolPolicy>> Tools = new(BuildToolKinds);

    private sealed record ToolPolicy(bool Write, bool Destructive);

    public static bool IsWriteTool(string? toolName) =>
        toolName is not null && Tools.Value.TryGetValue(toolName, out var tool) && tool.Write;

    internal static bool IsDestructive(string toolName) =>
        Tools.Value.TryGetValue(toolName, out var tool) && tool.Destructive;

    public static bool IsKnownTool(string? toolName) => toolName is not null && Tools.Value.ContainsKey(toolName);

    private static FrozenDictionary<string, ToolPolicy> BuildToolKinds()
    {
        var names = new Dictionary<string, ToolPolicy>(StringComparer.Ordinal);
        var assembly = typeof(McpToolCatalog).Assembly;

        foreach (var type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null)
            {
                continue;
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null)
                {
                    continue;
                }

                var name = !string.IsNullOrWhiteSpace(attr.Name)
                    ? attr.Name
                    : JsonNamingPolicy.SnakeCaseLower.ConvertName(method.Name);
                names.Add(name, new(!attr.ReadOnly, attr.Destructive));
            }
        }

        return names.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
