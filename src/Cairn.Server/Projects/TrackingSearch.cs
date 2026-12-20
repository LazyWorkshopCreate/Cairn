namespace Cairn.Server.Projects;

internal static class TrackingSearch
{
    internal static string ContainsPattern(string text) =>
        "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}
