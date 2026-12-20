using System.Text;

namespace Cairn.Server.Files;

public static class FilePath
{
    private static readonly char[] InvalidNameCharacters = ['<', '>', ':', '"', '|', '?', '*', '\\', '/'];

    public static string[]? Parse(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 2048 || path.StartsWith('/') || path.Contains('\\')
            || path.Contains('%'))
        {
            return null;
        }
        var segments = path.Split('/');
        if (segments.Length > 32 || segments.Any(segment => !ValidName(segment)))
        {
            return null;
        }
        return segments;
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
