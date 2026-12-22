using System.Globalization;

namespace Cairn.Server.Identity;

internal sealed class ExternalAuthDeleteOptions
{
    private const string ProvidersPrefix = "/v1/auth/external-settings/providers/";
    private const string BindingsPrefix = "/v1/auth/external-settings/bindings/";

    internal bool HasDeleteBinding { get; private init; }
    internal bool DeleteBinding { get; private init; }
    internal bool InvalidDeleteBinding { get; private init; }

    internal bool HasVersion { get; private init; }
    internal int Version { get; private init; }
    internal bool InvalidVersion { get; private init; }

    internal bool HasRevokeSessions { get; private init; }
    internal bool RevokeSessions { get; private init; }
    internal bool InvalidRevokeSessions { get; private init; }

    internal static void Capture(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsDelete(request.Method))
            return;

        var path = request.Path.Value?.TrimEnd('/');
        if (string.IsNullOrEmpty(path))
            return;

        if (IsSingleGuidChild(path, ProvidersPrefix))
        {
            var (hasDelete, deleteBinding, invalidDelete) = ReadOptionalBool(request.Query, "deleteBinding");
            var (hasVersion, version, invalidVersion) = ReadOptionalPositiveInt(request.Query, "version");
            context.Features.Set(new ExternalAuthDeleteOptions
            {
                HasDeleteBinding = hasDelete,
                DeleteBinding = deleteBinding,
                InvalidDeleteBinding = invalidDelete,
                HasVersion = hasVersion,
                Version = version,
                InvalidVersion = invalidVersion
            });
        }
        else if (IsSingleGuidChild(path, BindingsPrefix))
        {
            var (hasRevoke, revokeSessions, invalidRevoke) = ReadOptionalBool(request.Query, "revokeSessions");
            context.Features.Set(new ExternalAuthDeleteOptions
            {
                HasRevokeSessions = hasRevoke,
                RevokeSessions = revokeSessions,
                InvalidRevokeSessions = invalidRevoke
            });
        }
    }

    private static bool IsSingleGuidChild(string path, string prefix)
    {
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = path[prefix.Length..];
        return rest.Length > 0 && !rest.Contains('/') && Guid.TryParse(rest, out _);
    }

    private static (bool HasValue, bool Value, bool Invalid) ReadOptionalBool(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var values))
            return (false, false, false);
        if (values.Count != 1 || values[0] is not { Length: > 0 } raw)
            return (true, false, true);
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return (true, true, false);
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return (true, false, false);
        return (true, false, true);
    }

    private static (bool HasValue, int Value, bool Invalid) ReadOptionalPositiveInt(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var values))
            return (false, 0, false);
        if (values.Count != 1 || values[0] is not { Length: > 0 } raw)
            return (true, 0, true);
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1)
            return (true, parsed, false);
        return (true, 0, true);
    }
}
