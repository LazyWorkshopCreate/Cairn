namespace Cairn.Server.Indexing;

public static class IndexChangePolicy
{
    public static TimeSpan QuietPeriod(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Indexing:QuietPeriodSeconds", 10), 0, 300));

    internal static bool CanReuseGeneratedMetadata(string? previous, string current) =>
        CanReuseGeneratedMetadata(previous, previousFullContentHash: null, current, currentFullContentHash: null);

    internal static bool CanReuseGeneratedMetadata(
        string? previousExcerpt,
        string? previousFullContentHash,
        string currentFullText,
        string? currentFullContentHash)
    {
        _ = previousExcerpt;
        _ = currentFullText;
        var prevHash = previousFullContentHash?.Trim();
        var currHash = currentFullContentHash?.Trim();
        if (string.IsNullOrEmpty(prevHash) || string.IsNullOrEmpty(currHash))
            return false;

        return string.Equals(prevHash, currHash, StringComparison.OrdinalIgnoreCase);
    }
}
