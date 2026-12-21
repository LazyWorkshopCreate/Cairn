using Cairn.Server.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Audit;

public sealed class SameOriginReadOnlyJsonFilter(CanonicalUrlBuilder canonicalUrls, CanonicalOriginResolver origins) : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type)
            || !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            context.Result = new UnsupportedMediaTypeResult();
            return;
        }
        if (McpAuthConstants.HasDeviceAuthMethod(http.User))
            return;

        var headers = http.Request.Headers;
        var origin = origins.ForRequest(http.Request) ?? canonicalUrls.Origin;
        if (headers.Origin.Count != 1 || !string.Equals(headers.Origin[0], origin, StringComparison.Ordinal)
            || (headers.TryGetValue("Sec-Fetch-Site", out var site)
                && (site.Count != 1 || !string.Equals(site[0], "same-origin", StringComparison.Ordinal))))
        {
            context.Result = new ObjectResult(new { error = "invalid_origin" })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
        }
    }
}
