using OpenIddict.Abstractions;

namespace Cairn.Server.Identity;

internal sealed class OwnerRequestGuard(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, BrowserCsrf csrf)
    {
        var request = context.Request;
        var user = context.User;
        var device = McpAuthConstants.HasDeviceAuthMethod(user);
        var mcp = McpAuthConstants.HasMcpAuthMethod(user);
        var isMutation = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && !HttpMethods.IsOptions(request.Method);
        var revokingCurrent = HttpMethods.IsDelete(request.Method) && request.Path.Equals("/v1/auth/devices/current");
        var checkingCurrent = HttpMethods.IsGet(request.Method) && request.Path.Equals("/v1/auth/me");
        if (mcp && !request.Path.StartsWithSegments("/mcp")
            || device && !revokingCurrent && (request.Path.StartsWithSegments("/v1/auth") && !checkingCurrent
                || !user.HasScope(isMutation ? McpAuthConstants.WriteScope : McpAuthConstants.ReadScope))
            || isMutation && !device && !mcp
                && context.GetEndpoint()?.Metadata.GetMetadata<BrowserCsrfExemptAttribute>() is null && !csrf.IsValid(request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(context);
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class BrowserCsrfExemptAttribute : Attribute;
