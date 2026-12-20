using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Cairn.Server.Identity;

internal sealed class BrowserAntiforgeryFilter(BrowserCsrf csrf) : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (McpAuthConstants.HasDeviceAuthMethod(http.User) || McpAuthConstants.HasMcpAuthMethod(http.User)) return;
        if (!csrf.IsValid(http.Request))
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
    }
}
