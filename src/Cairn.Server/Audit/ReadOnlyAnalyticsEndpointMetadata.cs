using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Audit;

[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadOnlyAnalyticsEndpointMetadata() : TypeFilterAttribute(typeof(SameOriginReadOnlyJsonFilter))
{
    internal static void KeepActionForUnsupportedMediaTypes(EndpointBuilder endpoint)
    {
        if (!endpoint.Metadata.OfType<ReadOnlyAnalyticsEndpointMetadata>().Any())
            return;
        // Keep a non-JSON request on this action so MVC returns 415 and the audit middleware
        // still sees the read-only metadata. Otherwise the SPA fallback wins route selection.
        foreach (var accepts in endpoint.Metadata.OfType<IAcceptsMetadata>().ToArray())
            endpoint.Metadata.Remove(accepts);
    }
}
