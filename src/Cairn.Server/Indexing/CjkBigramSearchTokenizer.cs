using System.Globalization;
using System.Text;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

/// <summary>
/// Zero-dependency pure C# search tokenizer:
/// Unicode NFKC + invariant lowercase, strips control and zero-width format chars,
/// emits primary sequential tokens first to preserve exact phrase adjacency, then appends
/// supplementary sub-tokens, short CJK words, and trailing single CJK chars.
/// </summary>
public sealed class CjkBigramSearchTokenizer : ISearchTokenizer
{
    public const int DefaultMaxTokens = 4096;
    public const int MaxQueryTokens = 32;
    public const int MaxHighlightTerms = 16;
    public const int MaxLexemeLength = 128;
    public const int MaxTokenFrequency = 8;

    private const int MaxTsVectorPosition = 16383;
    private const int MaxPositionsPerLexeme = 256;

    private static readonly char[] SubTokenDelimiters = ['-', '_', '/'];

    public static readonly CjkBigramSearchTokenizer Default = new();

    public string BuildIndexTokens(string? text, int maxTokens = DefaultMaxTokens)
    {
        if (string.IsNullOrWhiteSpace(text) || maxTokens <= 0)
            return string.Empty;

        var normalized = Normalize(text);
        if (normalized.Length == 0)
            return string.Empty;

        var tokens = new List<string>(Math.Min(maxTokens, 256));
        var supplementary = new List<string>(64);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        bool TryEmit(string token)
        {
            if (tokens.Count >= maxTokens || token.Length == 0)
                return false;
            if (token.Length > MaxLexemeLength)
                token = TrimSurrogateSafe(token, MaxLexemeLength);
            if (token.Length == 0)
                return false;
            if (counts.TryGetValue(token, out var existing) && existing >= MaxTokenFrequency)
                return true;
            counts[token] = existing + 1;
            tokens.Add(token);
            return tokens.Count < maxTokens;
        }

        // Pass 1: emit primary sequential tokens in exact document order so exactPhrase (<->)
        // adjacency holds for ASCII/IDs (e.g. "PROJ-123 status") and CJK phrases.
        var i = 0;
        while (i < normalized.Length && tokens.Count < maxTokens)
        {
            var ch = normalized[i];
            if (IsCjk(ch))
            {
                var start = i;
                while (i < normalized.Length && IsCjk(normalized[i]))
                    i++;
                var len = i - start;
                if (len == 1)
                {
                    if (!TryEmit(normalized.Substring(start, 1)))
                        break;
                }
                else
                {
                    for (var k = 0; k < len - 1 && tokens.Count < maxTokens; k++)
                    {
                        if (!TryEmit(normalized.Substring(start + k, 2)))
                            break;
                    }
                    if (len is >= 3 and <= 4)
                        supplementary.Add(normalized.Substring(start, len));
                    // Emit trailing single CJK char in pass 2 so single-char :* prefix queries match
                    // both leading/interior chars (prefixes of bigrams) and final chars (e.g. 锁 in 死锁).
                    supplementary.Add(normalized.Substring(start + len - 1, 1));
                }
                continue;
            }

            if (IsWordStart(ch))
            {
                var start = i;
                i++;
                while (i < normalized.Length && IsWordContinue(normalized[i]))
                    i++;
                var end = TrimTrailingDelimiters(normalized, start, i);
                if (end > start)
                {
                    var word = normalized[start..end];
                    if (!TryEmit(word))
                        break;
                    if (word.IndexOfAny(SubTokenDelimiters) >= 0)
                    {
                        foreach (var sub in word.Split(SubTokenDelimiters, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var cleaned = sub.Trim('.');
                            if (cleaned.Length > 0 && !string.Equals(cleaned, word, StringComparison.Ordinal))
                                supplementary.Add(cleaned);
                        }
                    }
                }
                continue;
            }

            i++;
        }

        // Pass 2: append deferred supplementary tokens (sub-tokens, short CJK words, trailing CJK unigrams).
        var seenSupplementary = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extra in supplementary)
        {
            if (seenSupplementary.Add(extra) && !TryEmit(extra))
                break;
        }

        return tokens.Count == 0 ? string.Empty : string.Join(' ', tokens);
    }

    public string? BuildTsQuery(string? rawQuery, bool exactPhrase = false)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return null;

        var normalized = Normalize(rawQuery);
        if (normalized.Length == 0)
            return null;

        var terms = new List<string>(16);
        var seen = exactPhrase ? null : new HashSet<string>(StringComparer.Ordinal);

        void AddTerm(string token, bool prefix = false)
        {
            if (terms.Count >= MaxQueryTokens || token.Length == 0)
                return;
            if (token.Length > MaxLexemeLength)
                token = TrimSurrogateSafe(token, MaxLexemeLength);
            if (token.Length == 0)
                return;
            var key = prefix ? token + ":*" : token;
            if (seen is null || seen.Add(key))
            {
                var quoted = QuoteTsLexeme(token);
                terms.Add(prefix ? quoted + ":*" : quoted);
            }
        }

        var i = 0;
        while (i < normalized.Length && terms.Count < MaxQueryTokens)
        {
            var ch = normalized[i];
            if (IsCjk(ch))
            {
                var start = i;
                while (i < normalized.Length && IsCjk(normalized[i]))
                    i++;
                var len = i - start;
                if (len == 1)
                {
                    AddTerm(normalized.Substring(start, 1), prefix: true);
                }
                else
                {
                    for (var k = 0; k < len - 1 && terms.Count < MaxQueryTokens; k++)
                        AddTerm(normalized.Substring(start + k, 2));
                }
                continue;
            }

            if (IsWordStart(ch))
            {
                var start = i;
                i++;
                while (i < normalized.Length && IsWordContinue(normalized[i]))
                    i++;
                var end = TrimTrailingDelimiters(normalized, start, i);
                if (end > start)
                    AddTerm(normalized[start..end]);
                continue;
            }

            i++;
        }

        if (terms.Count == 0)
            return null;

        var op = exactPhrase ? " <-> " : " & ";
        return string.Join(op, terms);
    }

    public string[] ExtractHighlightTerms(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return [];

        var normalized = Normalize(rawQuery);
        if (normalized.Length == 0)
            return [];

        var terms = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string value)
        {
            if (terms.Count >= MaxHighlightTerms || value.Length == 0)
                return;
            if (value.Length > MaxLexemeLength)
                value = TrimSurrogateSafe(value, MaxLexemeLength);
            if (value.Length > 0 && seen.Add(value))
                terms.Add(value);
        }

        var i = 0;
        while (i < normalized.Length && terms.Count < MaxHighlightTerms)
        {
            var ch = normalized[i];
            if (IsCjk(ch))
            {
                var start = i;
                while (i < normalized.Length && IsCjk(normalized[i]))
                    i++;
                Add(normalized[start..i]);
                continue;
            }

            if (IsWordStart(ch))
            {
                var start = i;
                i++;
                while (i < normalized.Length && IsWordContinue(normalized[i]))
                    i++;
                var end = TrimTrailingDelimiters(normalized, start, i);
                if (end > start)
                    Add(normalized[start..end]);
                continue;
            }

            i++;
        }

        return terms.ToArray();
    }

    /// <summary>
    /// Builds a PostgreSQL weighted tsvector directly from pre-tokenized fields, equivalent to
    /// concatenating setweight(to_tsvector('simple', tokens), weight) while preserving exact code/identifier lexemes.
    /// </summary>
    public static NpgsqlTsVector BuildWeightedTsVector(
        ISearchTokenizer tokenizer,
        params (char Weight, string? Text, int MaxTokens)[] fields)
    {
        var lexemes = new Dictionary<string, List<(int Pos, char Weight)>>(StringComparer.Ordinal);
        var position = 1;

        foreach (var (rawWeight, text, maxTokens) in fields)
        {
            if (position > MaxTsVectorPosition)
                break;
            var tokenized = tokenizer.BuildIndexTokens(text, maxTokens);
            if (tokenized.Length == 0)
                continue;

            var weight = rawWeight is 'A' or 'B' or 'C' or 'D' ? rawWeight : 'D';
            var startPos = position;
            foreach (var token in tokenized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (position > MaxTsVectorPosition)
                    break;
                var sanitized = SanitizeLexeme(token);
                if (sanitized.Length == 0)
                    continue;
                if (!lexemes.TryGetValue(sanitized, out var entries))
                {
                    entries = new List<(int Pos, char Weight)>(4);
                    lexemes[sanitized] = entries;
                }
                if (entries.Count < MaxPositionsPerLexeme)
                    entries.Add((position, weight));
                position++;
            }

            // Leave a 1-position gap between distinct fields so phrase queries do not accidentally span fields.
            if (position > startPos && position < MaxTsVectorPosition)
                position++;
        }

#pragma warning disable CS0618 // Controlled canonical tsvector/tsquery serialization produced exclusively by ISearchTokenizer.
        if (lexemes.Count == 0)
            return NpgsqlTsVector.Parse(string.Empty);

        var sb = new StringBuilder(lexemes.Count * 16);
        var firstLexeme = true;
        foreach (var (lexeme, entries) in lexemes)
        {
            if (!firstLexeme)
                sb.Append(' ');
            firstLexeme = false;
            AppendQuotedLexeme(sb, lexeme);
            sb.Append(':');
            for (var idx = 0; idx < entries.Count; idx++)
            {
                if (idx > 0)
                    sb.Append(',');
                var (pos, weight) = entries[idx];
                sb.Append(pos.ToString(CultureInfo.InvariantCulture));
                if (weight != 'D')
                    sb.Append(weight);
            }
        }

        return NpgsqlTsVector.Parse(sb.ToString());
#pragma warning restore CS0618
    }

    /// <summary>
    /// Safely parses a sanitized tsquery string produced by <see cref="ISearchTokenizer.BuildTsQuery"/>.
    /// </summary>
    public static NpgsqlTsQuery? ParseTsQuery(ISearchTokenizer tokenizer, string? rawQuery, bool exactPhrase = false)
    {
        var expression = tokenizer.BuildTsQuery(rawQuery, exactPhrase);
#pragma warning disable CS0618
        return string.IsNullOrEmpty(expression) ? null : NpgsqlTsQuery.Parse(expression);
#pragma warning restore CS0618
    }

    internal static string Normalize(string text)
    {
        var formKc = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(formKc.Length);
        foreach (var ch in formKc)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.Format)
                continue;
            if (char.IsControl(ch))
            {
                if (char.IsWhiteSpace(ch))
                    sb.Append(' ');
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    internal static bool IsCjk(char ch) =>
        ch is (>= '\u3400' and <= '\u4DBF')
            or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uF900' and <= '\uFAFF');

    private static bool IsWordStart(char ch) =>
        char.IsLetterOrDigit(ch) && !IsCjk(ch);

    private static bool IsWordContinue(char ch) =>
        IsWordStart(ch) || ch is '.' or '_' or '/' or '-';

    private static int TrimTrailingDelimiters(string text, int start, int end)
    {
        while (end > start && text[end - 1] is '.' or '_' or '/' or '-')
            end--;
        return end;
    }

    private static string SanitizeLexeme(string token)
    {
        if (token.Length > MaxLexemeLength)
            token = TrimSurrogateSafe(token, MaxLexemeLength);
        var sb = new StringBuilder(token.Length);
        foreach (var ch in token)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string QuoteTsLexeme(string token)
    {
        var sb = new StringBuilder(token.Length + 4);
        AppendQuotedLexeme(sb, SanitizeLexeme(token));
        return sb.ToString();
    }

    private static void AppendQuotedLexeme(StringBuilder sb, string lexeme)
    {
        sb.Append('\'');
        foreach (var ch in lexeme)
        {
            if (ch == '\'')
                sb.Append("''");
            else if (ch == '\\')
                sb.Append("\\\\");
            else
                sb.Append(ch);
        }
        sb.Append('\'');
    }

    private static string TrimSurrogateSafe(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return cut <= 0 ? string.Empty : value[..cut];
    }
}
