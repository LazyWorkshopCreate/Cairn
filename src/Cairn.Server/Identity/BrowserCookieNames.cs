namespace Cairn.Server.Identity;

internal static class BrowserCookieNames
{
    internal const string Session = "cairn_session";
    internal const string Refresh = "cairn_refresh";
    internal const string Antiforgery = "cairn_csrf";

    internal static bool IsOwnerCookie(string cookie)
    {
        var separator = cookie.IndexOf('=');
        return separator >= 0 && cookie[..separator] is Session or Refresh or Antiforgery;
    }
}
