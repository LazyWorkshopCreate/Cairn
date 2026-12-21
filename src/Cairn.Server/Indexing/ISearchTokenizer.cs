namespace Cairn.Server.Indexing;

/// <summary>
/// Pluggable lexical tokenizer for full-text indexing, safe tsquery generation, and highlight term extraction.
/// </summary>
public interface ISearchTokenizer
{
    /// <summary>
    /// Converts raw text into space-delimited normalized index tokens suitable for PostgreSQL tsvector construction.
    /// </summary>
    string BuildIndexTokens(string? text, int maxTokens = 4096);

    /// <summary>
    /// Converts a raw user search query into a sanitized PostgreSQL tsquery expression, or null when no searchable tokens exist.
    /// </summary>
    string? BuildTsQuery(string? rawQuery, bool exactPhrase = false);

    /// <summary>
    /// Extracts normalized deduplicated display/highlight terms from a raw user search query.
    /// </summary>
    string[] ExtractHighlightTerms(string? rawQuery);
}
