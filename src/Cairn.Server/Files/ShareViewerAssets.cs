using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cairn.Server.Files;

public sealed record ShareViewerAssetsResult(IReadOnlyList<string> Stylesheets, string? ScriptPath);

public static class ShareViewerAssets
{
    private const string EntryKey = "src/share/main.ts";

    public static ShareViewerAssetsResult Resolve(string? webRootPath) => ResolveEntry(webRootPath, EntryKey);

    internal static ShareViewerAssetsResult ResolveEntry(string? webRootPath, string entryKey)
    {
        if (string.IsNullOrWhiteSpace(webRootPath))
            return new ShareViewerAssetsResult([], null);

        var manifestPath = Path.Combine(webRootPath, ".vite", "manifest.json");
        if (!File.Exists(manifestPath))
            return new ShareViewerAssetsResult([], null);

        try
        {
            using var stream = File.OpenRead(manifestPath);
            var manifest = JsonSerializer.Deserialize<Dictionary<string, ViteManifestChunk>>(stream);
            if (manifest is null || !manifest.TryGetValue(entryKey, out var entry)
                || !TryNormalizeAssetUrl(entry.File, out var scriptUrl))
            {
                return new ShareViewerAssetsResult([], null);
            }

            var stylesheets = new List<string>();
            var seenStyles = new HashSet<string>(StringComparer.Ordinal);
            var visitedChunks = new HashSet<string>(StringComparer.Ordinal);
            CollectStylesheets(manifest, entryKey, visitedChunks, seenStyles, stylesheets);
            return new ShareViewerAssetsResult(stylesheets, scriptUrl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ShareViewerAssetsResult([], null);
        }
    }

    private static void CollectStylesheets(
        IReadOnlyDictionary<string, ViteManifestChunk> manifest,
        string chunkKey,
        HashSet<string> visitedChunks,
        HashSet<string> seenStyles,
        List<string> stylesheets)
    {
        if (!visitedChunks.Add(chunkKey) || !manifest.TryGetValue(chunkKey, out var chunk))
            return;

        if (chunk.Imports is not null)
        {
            foreach (var importKey in chunk.Imports)
                CollectStylesheets(manifest, importKey, visitedChunks, seenStyles, stylesheets);
        }

        if (chunk.Css is null)
            return;

        foreach (var rawCss in chunk.Css)
        {
            if (TryNormalizeAssetUrl(rawCss, out var cssUrl) && seenStyles.Add(cssUrl))
                stylesheets.Add(cssUrl);
        }
    }

    private static bool TryNormalizeAssetUrl(string? raw, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('/') || trimmed.Contains('\\') || trimmed.Contains("..")
            || trimmed.Contains("//") || trimmed.Contains(':') || trimmed.Contains('?') || trimmed.Contains('#'))
        {
            return false;
        }

        if (!trimmed.StartsWith("assets/", StringComparison.Ordinal))
            return false;

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('/' or '-' or '_' or '.'))
                return false;
        }

        url = "/" + trimmed;
        return true;
    }

    private sealed class ViteManifestChunk
    {
        [JsonPropertyName("file")]
        public string? File { get; init; }

        [JsonPropertyName("imports")]
        public string[]? Imports { get; init; }

        [JsonPropertyName("css")]
        public string[]? Css { get; init; }
    }
}
