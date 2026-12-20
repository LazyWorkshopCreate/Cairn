namespace Cairn.Server.Files;

internal static class PreviewResponsePolicy
{
    internal const string Download = "sandbox; default-src 'none'";
    internal const string Media = "sandbox; default-src 'none'; img-src 'self'; media-src 'self'";
}
