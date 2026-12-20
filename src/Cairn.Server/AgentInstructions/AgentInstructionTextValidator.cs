using System.Buffers;
using System.Text;
using System.Text.Json;
using Cairn.Server.Projects;

namespace Cairn.Server.AgentInstructions;

public static class AgentInstructionTextValidator
{
    public const int MaxRunes = 20_000;

    internal static string? ReadJsonContent(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    public static string Validate(string? raw, bool allowEmpty)
    {
        if (raw is null) throw Invalid("Content is required.");

        var content = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var remaining = content.AsSpan();
        var count = 0;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
                throw Invalid("Content contains invalid Unicode.");
            if (++count > MaxRunes)
                throw Invalid($"Content exceeds {MaxRunes} Unicode code points.");
            if (Prohibited(rune.Value))
                throw Invalid("Content contains a prohibited Unicode character.");
            remaining = remaining[consumed..];
        }
        if (!string.IsNullOrWhiteSpace(content)) return content;
        if (allowEmpty) return string.Empty;
        throw Invalid("Content must contain text.");
    }

    private static bool Prohibited(int value) => value is
        (<= 0x1F and not (0x09 or 0x0A)) or (>= 0x7F and <= 0x9F)
        or (>= 0xE0000 and <= 0xE007F) or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069)
        or 0x061C or 0x200B or 0x200E or 0x200F or 0x2028 or 0x2029 or 0x2060 or 0xFEFF;

    internal static TrackingException Invalid(string message) => new(422, "validation_error", "content", message);
}
