namespace Cairn.Server.Files;

public static class HumanMetadata
{
    public static (string Description, string[] Tags)? Validate(string? description, string[]? tags)
    {
        var normalizedDescription = description?.Trim() ?? string.Empty;
        if (normalizedDescription.Length > 1000 || tags is null || tags.Length > 20) return null;
        var normalizedTags = tags.Select(tag => tag?.Trim()).ToArray();
        if (normalizedTags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Length > 40)) return null;
        return (normalizedDescription, normalizedTags.Select(tag => tag!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }
}
