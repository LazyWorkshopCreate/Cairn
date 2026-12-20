namespace Cairn.Server.Indexing;

public static class IndexChangePolicy
{
    public static TimeSpan QuietPeriod(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Indexing:QuietPeriodSeconds", 10), 0, 300));

    internal static bool CanReuseGeneratedMetadata(string? previous, string current)
    {
        if (previous is null) return false;
        if (previous == current) return true;
        var prefix = 0;
        while (prefix < previous.Length && prefix < current.Length && previous[prefix] == current[prefix]) prefix++;
        var oldEnd = previous.Length;
        var newEnd = current.Length;
        while (oldEnd > prefix && newEnd > prefix && previous[oldEnd - 1] == current[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        var changed = Math.Max(oldEnd - prefix, newEnd - prefix);
        return changed <= 100 && changed * 100 <= Math.Max(previous.Length, current.Length) * 5;
    }
}
