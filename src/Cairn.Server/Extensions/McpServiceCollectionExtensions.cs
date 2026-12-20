using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using OpenIddict.Abstractions;

namespace Cairn.Server.Extensions;

internal static class McpServiceCollectionExtensions
{
    internal static void AddCairnMcp(this IServiceCollection services)
    {
        services.AddScoped<McpRequestContext>();
        services.AddScoped<IdentityAndSearchTools>();
        services.AddScoped<WorkspaceTools>();
        services.AddScoped<TreeTools>();
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "Cairn", Version = "1.0" };
                options.ServerInstructions = CairnAccessPolicy.Rules;
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithToolsFromAssembly(typeof(McpToolCatalog).Assembly)
            .WithResourcesFromAssembly(typeof(McpToolCatalog).Assembly)
            .WithPromptsFromAssembly(typeof(McpToolCatalog).Assembly)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, ct) =>
            {
                var name = context.Params?.Name;
                if (McpToolCatalog.IsWriteTool(name) && !context.User!.HasScope(McpAuthConstants.WriteScope))
                    return McpToolException.InsufficientScope(McpAuthConstants.WriteScope).ToCallToolResult();
                try { return await next(context, ct); }
                catch (McpToolException error) { return error.ToCallToolResult(); }
            }));
    }
}
