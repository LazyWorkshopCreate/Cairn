using System.Text;

namespace Cairn.Server.Files;

public static class FilePath
{
    private static readonly char[] InvalidNameCharacters = ['<', '>', ':', '"', '|', '?', '*', '\\', '/'];

    public static string[]? Parse(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 2048 || path.StartsWith('/') || path.Contains('\\')
            || HasPercentEncoding(path))
        {
            return null;
        }
        return ParseSegments(path.Split('/'));
    }

    public static string[]? ParseSegments(IReadOnlyList<string> segments)
    {
        if (segments.Count is < 1 or >= FileTreeService.MaximumAncestorNodes)
            return null;
        var length = 0;
        var result = new string[segments.Count];
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (!ValidName(segment)) return null;
            length += segment.Length + (i > 0 ? 1 : 0);
            if (length > 2048) return null;
            result[i] = segment;
        }
        return result;
    }

    private static bool HasPercentEncoding(string value)
    {
        for (var i = 0; i < value.Length - 2; i++)
        {
            if (value[i] == '%' && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
                return true;
        }
        return false;
    }

    public static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= 200 && name is not ("." or "..")
        && name == name.Trim() && !name.EndsWith('.')
        && name.IndexOfAny(InvalidNameCharacters) < 0
        && !name.Any(char.IsControl);

    public static string Normalize(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    internal static bool ValidNameForKind(string name, FileNodeKind kind) => kind switch
    {
        FileNodeKind.Folder => true,
        FileNodeKind.Markdown => name.EndsWith(".md", StringComparison.OrdinalIgnoreCase),
        FileNodeKind.Html => name.EndsWith(".html", StringComparison.OrdinalIgnoreCase),
        FileNodeKind.Image => Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp",
        FileNodeKind.Asset => FileContentValidator.IsAssetName(name) && !FileContentValidator.HasUnsafeName(name),
        _ => false
    };
}
