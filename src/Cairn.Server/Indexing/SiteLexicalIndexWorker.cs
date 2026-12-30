using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Fast Lane worker for static sites: reads bounded HTML pages using ArrayPool&lt;char&gt;.Shared,
/// performs full segmented security scanning (including bytes beyond the extraction cap),
/// computes full-site content hash, builds page-level SiteSearchChunk records, checks metadata reuse,
/// and wakes Slow Lane enrichment.
/// </summary>
public sealed class SiteLexicalIndexWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    IConfiguration configuration,
    ILogger<SiteLexicalIndexWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze,
    ISearchTokenizer? tokenizer = null) : BackgroundService
{
    public const int DefaultMaxConcurrency = 1;
    public const int MinConcurrency = 1;
    public const int MaxAllowedConcurrency = 4;
    public const int DefaultMaxPages = 200;
    public const int MinPages = 1;
    public const int MaxAllowedPages = 1_000;
    public const int DefaultMaxChunks = 1_000;
    public const int MinChunks = 1;
    public const int MaxAllowedChunks = 5_000;
    public const int DefaultMaxPageBytes = 262_144;
    public const int MinPageBytes = 4_096;
    public const int MaxAllowedPageBytes = 2_097_152;
    public const int ExtractedTextMaxChars = 20_000;

    internal Func<string, bool>? SimulateScanTimeoutForTests { get; set; }

    internal readonly record struct SiteChunkingLimits(int MaxPages, int MaxChunks, int MaxPageBytes)
    {
        public static readonly SiteChunkingLimits Default = new(
            DefaultMaxPages,
            DefaultMaxChunks,
            DefaultMaxPageBytes);

        public static SiteChunkingLimits Resolve(IConfiguration configuration) => new(
            Math.Clamp(configuration.GetValue("Indexing:Site:MaxPages", DefaultMaxPages), MinPages, MaxAllowedPages),
            Math.Clamp(configuration.GetValue("Indexing:Site:MaxChunks", DefaultMaxChunks), MinChunks, MaxAllowedChunks),
            ResolveMaxPageBytes(configuration));
    }

    internal sealed record SiteHtmlAsset(string Path, string BlobKey);

    internal static int ResolveMaxConcurrency(IConfiguration configuration) =>
        Math.Clamp(
            configuration.GetValue("Indexing:SiteLexicalConcurrency", DefaultMaxConcurrency),
            MinConcurrency,
            MaxAllowedConcurrency);

    internal static int ResolveMaxPageBytes(IConfiguration configuration) =>
        Math.Clamp(
            configuration.GetValue("Indexing:Site:MaxPageBytes", DefaultMaxPageBytes),
            MinPageBytes,
            MaxAllowedPageBytes);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ConcurrentWorkerLoop.RunAsync(
            nameof(SiteLexicalIndexWorker),
            IndexWakeupLane.SiteFast,
            ResolveMaxConcurrency(configuration),
            MinConcurrency,
            MaxAllowedConcurrency,
            ConcurrentWorkerLoop.DefaultFallbackPollDelay,
            scopes,
            wakeupBus,
            freeze,
            logger,
            clock,
            TryClaimAsync,
            ExecuteClaimedAsync,
            getCooldownDelay: null,
            stoppingToken);

    public Task<bool> ProcessOnceAsync(CancellationToken cancellationToken) =>
        ConcurrentWorkerLoop.RunOnceAsync(
            scopes,
            freeze,
            TryClaimAsync,
            ExecuteClaimedAsync,
            cancellationToken);

    private sealed record ClaimedSiteLexicalJob(
        SiteSearchProjection Job,
        Guid LeaseId,
        int NextAttempt,
        DateTimeOffset StartedAt,
        bool IsBackfill = false);

    internal sealed record SiteContentSnapshot(
        string ExtractedText,
        string FullTextForCompare,
        string? FullContentHash,
        RawSecurityScanResult RawScan,
        int SuspiciousSignalCount,
        IReadOnlyList<SiteSearchChunkMaintenance.SitePageChunk> Chunks);

    internal static Task<SiteContentSnapshot> ScanAndExtractSiteAsync(
        IImmutableBlobStore blobs,
        IReadOnlyList<string> htmlBlobKeys,
        int maxPageBytes,
        CancellationToken cancellationToken) =>
        ScanAndExtractSiteAsync(blobs, htmlBlobKeys, maxPageBytes, simulateTimeoutForRule: null, cancellationToken);

    internal static Task<SiteContentSnapshot> ScanAndExtractSiteAsync(
        IImmutableBlobStore blobs,
        IReadOnlyList<string> htmlBlobKeys,
        int maxPageBytes,
        Func<string, bool>? simulateTimeoutForRule,
        CancellationToken cancellationToken)
    {
        var assets = htmlBlobKeys.Select((key, index) => new SiteHtmlAsset($"page-{index}.html", key)).ToArray();
        var limits = new SiteChunkingLimits(DefaultMaxPages, DefaultMaxChunks, Math.Clamp(maxPageBytes, MinPageBytes, MaxAllowedPageBytes));
        return ScanAndExtractSiteCoreAsync(blobs, assets, limits, collectChunks: false, simulateTimeoutForRule, cancellationToken);
    }

    internal static Task<SiteContentSnapshot> ScanAndExtractSiteAsync(
        IImmutableBlobStore blobs,
        IReadOnlyList<SiteHtmlAsset> htmlAssets,
        SiteChunkingLimits limits,
        Func<string, bool>? simulateTimeoutForRule,
        CancellationToken cancellationToken) =>
        ScanAndExtractSiteCoreAsync(blobs, htmlAssets, limits, collectChunks: true, simulateTimeoutForRule, cancellationToken);

    private static async Task<SiteContentSnapshot> ScanAndExtractSiteCoreAsync(
        IImmutableBlobStore blobs,
        IReadOnlyList<SiteHtmlAsset> htmlAssets,
        SiteChunkingLimits limits,
        bool collectChunks,
        Func<string, bool>? simulateTimeoutForRule,
        CancellationToken cancellationToken)
    {
        var maxBytes = Math.Clamp(limits.MaxPageBytes, MinPageBytes, MaxAllowedPageBytes);
        var maxPages = Math.Clamp(limits.MaxPages, MinPages, MaxAllowedPages);
        var maxChunks = Math.Clamp(limits.MaxChunks, MinChunks, MaxAllowedChunks);
        var extractedParts = new List<string>();
        var extractedLength = 0;
        var totalFullTextLength = 0;
        var hashAmbiguous = false;
        var confirmedSignals = new Dictionary<string, RawSecuritySignal>(StringComparer.Ordinal);
        var suspiciousSignals = new List<RawSecuritySignal>();
        var pageChunks = collectChunks ? new List<SiteSearchChunkMaintenance.SitePageChunk>() : null;
        var chunkedPages = 0;
        var scanComplete = true;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var bufferBytes = Math.Min(maxBytes, ContentSecurityScanner.ScanWindowChars);
        var byteBuffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
        var charBuffer = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bufferBytes));
        try
        {
            var isFirstAsset = true;
            var spaceByte = new[] { (byte)' ' };

            foreach (var asset in htmlAssets)
            {
                await using var stream = blobs.OpenRead(asset.BlobKey);
                var decoder = Encoding.UTF8.GetDecoder();
                var scanSession = ContentSecurityScanner.CreateSession(
                    FileNodeKind.Html, isSite: true, simulateTimeoutForRule: simulateTimeoutForRule);
                var sampleBuilder = new StringBuilder(Math.Min(maxBytes, 16_384));
                var sampleUtf8Bytes = 0;
                var sampleFull = false;
                var hashNormalizer = new StreamingHtmlTextHasher(hasher, isFirstAsset ? null : spaceByte);
                var sawAnyChar = false;

                while (true)
                {
                    var bytesRead = await stream.ReadAsync(byteBuffer.AsMemory(0, bufferBytes), cancellationToken);
                    var flush = bytesRead == 0;
                    var charCount = decoder.GetChars(byteBuffer, 0, bytesRead, charBuffer, 0, flush);
                    if (charCount > 0)
                    {
                        sawAnyChar = true;
                        var chunk = new string(charBuffer, 0, charCount);
                        scanSession.Append(chunk);
                        hashNormalizer.Append(chunk);

                        if (!sampleFull && sampleUtf8Bytes < maxBytes)
                        {
                            var slice = TakeUtf8Prefix(chunk, maxBytes - sampleUtf8Bytes, out var consumedBytes, out var stoppedEarly);
                            if (slice.Length > 0)
                            {
                                sampleBuilder.Append(slice);
                                sampleUtf8Bytes += consumedBytes;
                            }
                            if (stoppedEarly || sampleUtf8Bytes >= maxBytes)
                                sampleFull = true;
                        }
                    }
                    if (flush)
                        break;
                }

                if (!sawAnyChar)
                    continue;

                var pageScan = scanSession.Complete();
                scanComplete &= pageScan.IsComplete;
                CollectSignals(pageScan, confirmedSignals, suspiciousSignals);

                var (wroteText, assetAmbiguous) = hashNormalizer.Complete();
                if (assetAmbiguous)
                    hashAmbiguous = true;
                if (wroteText)
                    isFirstAsset = false;

                var shouldChunk = pageChunks is not null
                    && chunkedPages < maxPages
                    && pageChunks.Count < maxChunks;
                var sampleHtml = sampleBuilder.ToString();
                string pageText;
                if (shouldChunk)
                {
                    var parsed = MarkdownHtmlParser.Parse(sampleHtml, FileNodeKind.Html);
                    pageText = parsed.FullText;
                    if (parsed.Chunks.Count > 0)
                    {
                        var pagePath = MarkdownHtmlParser.TruncateSurrogateSafe(
                            asset.Path.Trim(), SiteSearchChunkMaintenance.MaxPagePathChars);
                        var addedFromPage = 0;
                        foreach (var chunk in parsed.Chunks)
                        {
                            if (pageChunks!.Count >= maxChunks)
                                break;
                            pageChunks.Add(new SiteSearchChunkMaintenance.SitePageChunk(
                                pagePath,
                                chunk.Index,
                                chunk.HeadingPath,
                                chunk.ContentText,
                                SiteSearchChunkMaintenance.Hash(pagePath, chunk.HeadingPath, chunk.ContentText),
                                chunk.ByteLength));
                            addedFromPage++;
                        }
                        if (addedFromPage > 0)
                            chunkedPages++;
                    }
                }
                else
                {
                    pageText = MarkdownHtmlParser.ExtractFullText(sampleHtml, FileNodeKind.Html);
                }

                if (pageText.Length > 0)
                {
                    totalFullTextLength += pageText.Length;
                    if (extractedLength < ExtractedTextMaxChars)
                    {
                        extractedParts.Add(pageText);
                        extractedLength += pageText.Length + 1;
                    }
                }
                else if (wroteText)
                {
                    totalFullTextLength += hashNormalizer.TextCharsWritten;
                }
                if (sampleUtf8Bytes >= maxBytes && hashNormalizer.TextCharsWritten > totalFullTextLength)
                    totalFullTextLength = hashNormalizer.TextCharsWritten;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuffer);
            ArrayPool<char>.Shared.Return(charBuffer);
        }

        string? fullHash = hashAmbiguous
            ? null
            : Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (hashAmbiguous)
            hasher.GetHashAndReset();
        var joined = string.Join(' ', extractedParts);
        var extracted = MarkdownHtmlParser.TruncateSurrogateSafe(joined, ExtractedTextMaxChars);
        var fullCompare = totalFullTextLength >= ExtractedTextMaxChars ? extracted.PadRight(ExtractedTextMaxChars) : extracted;
        var rawScan = new RawSecurityScanResult([.. confirmedSignals.Values, .. suspiciousSignals], scanComplete);
        return new SiteContentSnapshot(
            extracted,
            fullCompare,
            fullHash,
            rawScan,
            suspiciousSignals.Count,
            pageChunks ?? (IReadOnlyList<SiteSearchChunkMaintenance.SitePageChunk>)[]);
    }

    private static ReadOnlySpan<char> TakeUtf8Prefix(string text, int maxBytes, out int consumedBytes, out bool stoppedEarly)
    {
        consumedBytes = 0;
        stoppedEarly = false;
        if (maxBytes <= 0 || text.Length == 0)
            return ReadOnlySpan<char>.Empty;

        var i = 0;
        while (i < text.Length)
        {
            var runeLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, runeLen));
            if (consumedBytes + charBytes > maxBytes)
            {
                stoppedEarly = true;
                break;
            }
            consumedBytes += charBytes;
            i += runeLen;
        }
        return text.AsSpan(0, i);
    }

    /// <summary>
    /// Bounded streaming HTML text normalizer feeding IncrementalHash across the full asset stream
    /// (including bytes past maxPageBytes) while ignoring HTML comments and HTML5 raw-text excluded bodies
    /// (script/style/noscript/template/svg). Arbitrary '&lt;' inside JS/text never swallows closing tags.
    /// </summary>
    private sealed class StreamingHtmlTextHasher(IncrementalHash hasher, byte[]? leadingSeparator)
    {
        private readonly byte[]? separator = leadingSeparator;
        private bool wroteAny;
        private bool pendingSpace;
        private bool inTag;
        private bool inComment;
        private bool pendingLt;
        private bool hashAmbiguous;
        private string? excludedTag;
        private string lookback = string.Empty;
        private string rawCloseCarry = string.Empty;
        private readonly StringBuilder tagBuffer = new(64);
        private readonly char[] runeBuffer = new char[2];
        private readonly byte[] utf8Buffer = new byte[8];

        public int TextCharsWritten { get; private set; }

        public void Append(string chunk)
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                var ch = chunk[i];

                if (inComment)
                {
                    lookback = AppendLookback(lookback, ch, 3);
                    if (lookback.EndsWith("-->", StringComparison.Ordinal))
                    {
                        inComment = false;
                        lookback = string.Empty;
                    }
                    continue;
                }

                // HTML5 raw-text mode for script/style/noscript/template/svg:
                // only match literal closing </{excludedTag} followed by whitespace or '>'.
                if (excludedTag is not null)
                {
                    rawCloseCarry = AppendLookback(rawCloseCarry, ch, excludedTag.Length + 16);
                    if (ch == '>' && MatchesRawCloseTag(rawCloseCarry, excludedTag))
                    {
                        excludedTag = null;
                        rawCloseCarry = string.Empty;
                    }
                    continue;
                }

                if (pendingLt)
                {
                    pendingLt = false;
                    if (char.IsAsciiLetter(ch) || ch is '/' or '!')
                    {
                        inTag = true;
                        tagBuffer.Clear();
                        tagBuffer.Append(ch);
                        continue;
                    }
                    // Literal '<' (e.g., "a < b" in normal text).
                    EmitLiteralChar('<');
                    // Fall through to process current ch normally.
                }

                if (inTag)
                {
                    if (ch == '>')
                    {
                        inTag = false;
                        var tag = tagBuffer.ToString().Trim();
                        tagBuffer.Clear();
                        HandleTag(tag);
                    }
                    else if (tagBuffer.Length < 1024)
                    {
                        tagBuffer.Append(ch);
                        if (tagBuffer.Length == 3 && tagBuffer[0] == '!' && tagBuffer[1] == '-' && tagBuffer[2] == '-')
                        {
                            inTag = false;
                            inComment = true;
                            tagBuffer.Clear();
                            lookback = string.Empty;
                        }
                    }
                    else
                    {
                        // Tag exceeded safe bound — disable reuse deterministically.
                        hashAmbiguous = true;
                    }
                    continue;
                }

                if (ch == '<')
                {
                    pendingLt = true;
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (wroteAny)
                        pendingSpace = true;
                    continue;
                }

                if (char.IsHighSurrogate(ch) && i + 1 < chunk.Length && char.IsLowSurrogate(chunk[i + 1]))
                {
                    EnsureSeparatorAndSpace();
                    runeBuffer[0] = ch;
                    runeBuffer[1] = chunk[++i];
                    var written = Encoding.UTF8.GetBytes(runeBuffer.AsSpan(0, 2), utf8Buffer);
                    hasher.AppendData(utf8Buffer.AsSpan(0, written));
                    TextCharsWritten += 2;
                    wroteAny = true;
                }
                else
                {
                    EmitLiteralChar(ch);
                }
            }
        }

        public (bool WroteText, bool Ambiguous) Complete()
        {
            if (pendingLt)
            {
                pendingLt = false;
                EmitLiteralChar('<');
            }
            if (excludedTag is not null || inTag || inComment)
                hashAmbiguous = true;
            return (wroteAny, hashAmbiguous);
        }

        private void EmitLiteralChar(char ch)
        {
            EnsureSeparatorAndSpace();
            runeBuffer[0] = ch;
            var written = Encoding.UTF8.GetBytes(runeBuffer.AsSpan(0, 1), utf8Buffer);
            hasher.AppendData(utf8Buffer.AsSpan(0, written));
            TextCharsWritten++;
            wroteAny = true;
        }

        private void EnsureSeparatorAndSpace()
        {
            if (!wroteAny && separator is not null)
                hasher.AppendData(separator);
            if (pendingSpace)
            {
                hasher.AppendData(" "u8);
                TextCharsWritten++;
                pendingSpace = false;
            }
        }

        private void HandleTag(string tag)
        {
            if (tag.Length == 0)
                return;
            var isClosing = tag[0] == '/';
            var start = isClosing ? 1 : 0;
            var end = start;
            while (end < tag.Length && !char.IsWhiteSpace(tag[end]) && tag[end] != '/' && tag[end] != '>')
                end++;
            if (end <= start)
                return;
            var name = tag[start..end].ToLowerInvariant();
            if (!isClosing && name is "script" or "style" or "noscript" or "template" or "svg" && !tag.EndsWith('/'))
            {
                excludedTag = name;
                rawCloseCarry = string.Empty;
            }
            else if (wroteAny)
            {
                pendingSpace = true;
            }
        }

        private static bool MatchesRawCloseTag(string tail, string tagName)
        {
            var needle = "</" + tagName;
            var idx = tail.LastIndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;
            var after = idx + needle.Length;
            if (after >= tail.Length || tail[^1] != '>')
                return false;
            for (var i = after; i < tail.Length - 1; i++)
            {
                if (!char.IsWhiteSpace(tail[i]))
                    return false;
            }
            return true;
        }

        private static string AppendLookback(string current, char ch, int maxLen) =>
            current.Length < maxLen ? current + ch : string.Concat(current.AsSpan(1), ch.ToString());
    }

    private static void CollectSignals(
        RawSecurityScanResult scan,
        Dictionary<string, RawSecuritySignal> confirmed,
        List<RawSecuritySignal> suspicious)
    {
        foreach (var signal in scan.Signals)
        {
            if (signal.HighConfidence)
                confirmed.TryAdd(signal.RuleId, signal);
            else if (suspicious.Count <= RawSecurityScanResult.MaxPromptHints)
                suspicious.Add(signal);
        }
    }

    private async Task<ClaimedSiteLexicalJob?> TryClaimAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var now = clock.GetUtcNow();
        await IndexRunRecorder.ExpireAsync(db, "site", now, cancellationToken);
        var policyVersion = SiteSearchProjection.CurrentPolicyVersion;

        await using (var expireTx = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Atomic CTE: acquire projection row locks in UPDATE ... RETURNING first so a concurrent
            // final-attempt worker that commits Complete never loses its chunks to a pre-commit DELETE.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH expired AS (
                    UPDATE site_search_projections
                    SET "LexicalState" = 2, "LexicalLeaseId" = NULL, "LexicalLeaseUntil" = NULL,
                        "LexicalPolicyVersion" = NULL, "SecurityScannedAt" = NULL,
                        "LexicalErrorCode" = coalesce("LexicalErrorCode", 'index_retry_limit'),
                        "EnrichmentState" = CASE WHEN "EnrichmentState" IN (0, 1) THEN 3 ELSE "EnrichmentState" END,
                        "EnrichmentLeaseId" = NULL, "EnrichmentLeaseUntil" = NULL,
                        "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                        "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'),
                        "NeedsBackfill" = false, "UpdatedAt" = {now}
                    WHERE "LexicalState" IN (0, 1)
                        AND ("LexicalState" = 0 OR "LexicalLeaseUntil" <= {now})
                        AND "LexicalAttempts" >= {maxAttempts}
                    RETURNING "SiteId"
                )
                DELETE FROM site_search_chunks
                WHERE "SiteId" IN (SELECT "SiteId" FROM expired)
                """, cancellationToken);
            await expireTx.CommitAsync(cancellationToken);
        }

        var leaseId = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = (await db.SiteSearchProjections.FromSqlInterpolated($"""
            SELECT * FROM site_search_projections
            WHERE "LexicalState" IN (0, 1)
                AND (("LexicalState" = 0 AND "LexicalNextAttemptAt" <= {now})
                    OR ("LexicalState" = 1 AND "LexicalLeaseUntil" <= {now}))
                AND "LexicalAttempts" < {maxAttempts}
            ORDER BY "LexicalNextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();

        var isOutdatedPolicy = false;
        var isBackfill = false;
        if (job is null)
        {
            // Route outdated LexicalPolicyVersion projections through Fast Lane (regardless of State/EnrichmentState)
            // so pending/expired enrichment rows across a policy change always run a fresh full-stream scan first.
            job = (await db.SiteSearchProjections.FromSqlInterpolated($"""
                SELECT * FROM site_search_projections
                WHERE "LexicalState" = 2
                    AND ("LexicalPolicyVersion" IS NULL OR "LexicalPolicyVersion" < {policyVersion} OR "LexicalPolicyVersion" > {policyVersion})
                    AND "LexicalErrorCode" IS NULL
                    AND "NextAttemptAt" <= {now}
                    AND ("EnrichmentState" <> 1 OR "EnrichmentLeaseUntil" <= {now})
                ORDER BY "NextAttemptAt", "UpdatedAt"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
            isOutdatedPolicy = job is not null;
        }

        if (job is null)
        {
            // Lease NeedsBackfill = true rows through the normal leased pipeline (zero blob I/O during claim)
            // so a missing blob retries with backoff without starving healthy later sites.
            job = (await db.SiteSearchProjections.FromSqlInterpolated($"""
                SELECT * FROM site_search_projections
                WHERE "NeedsBackfill" = true
                    AND "LexicalState" = 2
                    AND ("EnrichmentState" <> 1 OR "EnrichmentLeaseUntil" <= {now})
                ORDER BY "UpdatedAt"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
            isBackfill = job is not null;
        }

        if (job is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var nextAttempt = isOutdatedPolicy || isBackfill ? 1 : job.LexicalAttempts + 1;
        await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.LexicalState, LexicalIndexState.Leased)
                .SetProperty(x => x.LexicalLeaseId, leaseId)
                .SetProperty(x => x.LexicalLeaseUntil, now.AddMinutes(2))
                .SetProperty(x => x.LexicalAttempts, nextAttempt)
                .SetProperty(x => x.EnrichmentState, x => isOutdatedPolicy ? EnrichmentState.Pending : x.EnrichmentState)
                .SetProperty(x => x.EnrichmentLeaseId, x => isOutdatedPolicy || isBackfill ? null : x.EnrichmentLeaseId)
                .SetProperty(x => x.EnrichmentLeaseUntil, x => isOutdatedPolicy || isBackfill ? null : x.EnrichmentLeaseUntil)
                .SetProperty(x => x.State, FileIndexState.Leased)
                .SetProperty(x => x.LeaseId, leaseId)
                .SetProperty(x => x.LeaseUntil, now.AddMinutes(2))
                .SetProperty(x => x.Attempts, nextAttempt)
                .SetProperty(x => x.NeedsBackfill, false)
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ClaimedSiteLexicalJob(job, leaseId, nextAttempt, now, isBackfill);
    }

    private async Task ExecuteClaimedAsync(
        IServiceProvider services,
        ClaimedSiteLexicalJob claimed,
        CancellationToken cancellationToken)
    {
        var job = claimed.Job;
        var leaseId = claimed.LeaseId;
        var nextAttempt = claimed.NextAttempt;
        var startedAt = claimed.StartedAt;

        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var limits = SiteChunkingLimits.Resolve(config);
        var policyVersion = SiteSearchProjection.CurrentPolicyVersion;
        var modelConfigured = await Vault.SummaryAdmission.EligibleAsync(services, job.SiteId,
            job.TargetReleaseId, cancellationToken);

        var run = await IndexRunRecorder.StartAsync(db, "site", job.SiteId,
            job.TargetReleaseId, nextAttempt, startedAt, cancellationToken);
        Task Finish(IndexRunOutcome outcome, string? errorCode = null, ContentSecurityAssessment? security = null) =>
            IndexRunRecorder.FinishAsync(db, run, outcome, clock.GetUtcNow(), model: null, usage: null, errorCode, cancellationToken, security);

        ContentSecurityAssessment? scanWithoutModel = null;
        try
        {
            var site = await (from current in db.Sites.AsNoTracking()
                join release in db.SiteReleases.AsNoTracking() on current.CurrentReleaseId equals (Guid?)release.Id
                where current.Id == job.SiteId && release.Id == job.TargetReleaseId && release.SiteId == current.Id
                select new { current.Id, current.Title, release.SecurityRiskLevel, release.SecurityCategories, release.SecurityFindingsJson })
                .SingleOrDefaultAsync(cancellationToken);
            if (site is null)
            {
                await using var staleTx = await db.Database.BeginTransactionAsync(cancellationToken);
                await LockSiteAsync(db, job.SiteId, cancellationToken);
                var released = await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                        && x.TargetReleaseId == job.TargetReleaseId && x.LexicalLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalPolicyVersion, (string?)null)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, "stale_site")
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_site")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                if (released == 1)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM site_search_chunks AS chunk
                        WHERE chunk."SiteId" = {job.SiteId}
                            AND chunk."ReleaseId" = {job.TargetReleaseId}
                            AND NOT EXISTS (
                                SELECT 1 FROM sites s
                                WHERE s."Id" = {job.SiteId} AND s."CurrentReleaseId" = {job.TargetReleaseId}
                            )
                        """, cancellationToken);
                }
                await staleTx.CommitAsync(cancellationToken);
                await Finish(released == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    released == 1 ? "stale_site" : null);
                return;
            }

            var jobRow = db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                && x.TargetReleaseId == job.TargetReleaseId && x.LexicalLeaseId == leaseId);

            // Fast exit when a backfilled site already has current-release chunks and valid scan state.
            if (claimed.IsBackfill
                && site.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.LexicalReleaseId == job.TargetReleaseId
                && job.LexicalPolicyVersion == policyVersion
                && job.SecurityScannedAt is not null
                && await db.SiteSearchChunks.AnyAsync(c => c.SiteId == job.SiteId && c.ReleaseId == job.TargetReleaseId, cancellationToken))
            {
                var settledAt = clock.GetUtcNow();
                var restoredEnrichment = job.EnrichmentState == EnrichmentState.Leased
                    ? EnrichmentState.Pending
                    : job.EnrichmentState;
                var settled = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                    .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                    .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentState, restoredEnrichment)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.UpdatedAt, settledAt), cancellationToken);
                await Finish(settled == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    settled == 1 ? "chunks_already_present" : null, security: ContentSecurityAssessment.Safe);
                return;
            }

            var htmlAssets = await db.SiteAssets.AsNoTracking()
                .Where(x => x.SiteReleaseId == job.TargetReleaseId && x.ContentType.StartsWith("text/html"))
                .OrderBy(x => x.Path)
                .Select(x => new SiteHtmlAsset(x.Path, x.BlobKey))
                .ToListAsync(cancellationToken);

            var blobs = services.GetRequiredService<IImmutableBlobStore>();
            var snapshot = await ScanAndExtractSiteAsync(blobs, htmlAssets, limits, SimulateScanTimeoutForTests, cancellationToken);
            var rawScan = snapshot.RawScan;
            var text = snapshot.ExtractedText;
            var empty = string.IsNullOrWhiteSpace(text);

            var knownHighRisk = site.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                || job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
            var canReuseSameReleaseBackfill = claimed.IsBackfill
                && !empty && rawScan.IsComplete && !rawScan.HasSignals && !knownHighRisk
                && job.GeneratedReleaseId == job.TargetReleaseId
                && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.PolicyVersion == policyVersion && job.Summary is not null && job.Model is not null;
            var canReusePriorRelease = !empty && rawScan.IsComplete && !rawScan.HasSignals && !knownHighRisk
                && job.IndexedReleaseId != job.TargetReleaseId
                && job.GeneratedReleaseId is not null
                && job.GeneratedReleaseId == job.LexicalReleaseId
                && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.PolicyVersion == policyVersion && job.Summary is not null && job.Model is not null
                && IndexChangePolicy.CanReuseGeneratedMetadata(
                    job.ExtractedText, job.FullContentHash, snapshot.FullTextForCompare, snapshot.FullContentHash);
            if (canReuseSameReleaseBackfill || canReusePriorRelease)
            {
                var indexedAt = clock.GetUtcNow();
                var reused = await ApplySiteCommitAsync(db, job.SiteId, job.TargetReleaseId,
                    ContentSecurityAssessment.Safe, persistReleaseAssessment: false, cancellationToken,
                    () => jobRow.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ExtractedText, text)
                        .SetProperty(x => x.FullContentHash, snapshot.FullContentHash)
                        .SetProperty(x => x.IndexedReleaseId, job.TargetReleaseId)
                        .SetProperty(x => x.LexicalReleaseId, job.TargetReleaseId)
                        .SetProperty(x => x.LexicalPolicyVersion, policyVersion)
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, (string?)null)
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Complete)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, (string?)null)
                        .SetProperty(x => x.SecurityScannedAt, indexedAt)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LastErrorCode, (string?)null)
                        .SetProperty(x => x.UpdatedAt, indexedAt), cancellationToken),
                    () => SiteSearchChunkMaintenance.ReplaceReleaseAsync(
                        db, job.SiteId, job.TargetReleaseId, snapshot.Chunks, indexedAt, cancellationToken, tokenizer),
                    () => searchDocs.RefreshSiteLexicalAsync(
                        job.SiteId, job.TargetReleaseId, text, ContentSecurityScanner.RiskNone,
                        lexicalChunksVerified: snapshot.Chunks.Count > 0, cancellationToken));
                await Finish(reused == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    reused == 1 ? "metadata_reused" : null, security: ContentSecurityAssessment.Safe);
                return;
            }

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            security = IndexWorkerPolicy.RetainKnownHighRisk(security,
                site.SecurityRiskLevel, site.SecurityCategories, site.SecurityFindingsJson);
            scanWithoutModel = security;
            var scannedAt = clock.GetUtcNow();
            var needsReview = !security.IsHighRisk && rawScan.HasSignals;
            var reviewFits = snapshot.SuspiciousSignalCount <= RawSecurityScanResult.MaxPromptHints;
            if (services.GetService<Vault.VaultPolicy>()?.Current.Source == "VaultManaged"
                && (security.IsHighRisk || rawScan.HasSignals)) modelConfigured = false;
            var skipped = !rawScan.IsComplete ? "security_scan_incomplete"
                : needsReview && (empty || !modelConfigured || !reviewFits) ? "security_scan_unresolved"
                : empty ? (security.IsHighRisk ? null : "empty_text")
                : !modelConfigured ? "model_not_configured"
                : null;

            if (deterministic.IsHighRisk)
                await FileIndexWorker.RecordSecurityAlertAsync(services, "site", site.Id, site.Title, run.Id, scannedAt, security);

            if (empty || skipped is not null)
            {
                if (skipped == "model_not_configured")
                {
                    var callContext = ModelCallContext.ForIndexRun(run.Id);
                    await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(callContext, "deepseek",
                        DeepSeekSummaryClient.RequestedModel, skipped, cancellationToken);
                }

                DateTimeOffset? completedScan = skipped is "security_scan_incomplete" or "security_scan_unresolved"
                    ? null : scannedAt;
                var riskTags = security.IsHighRisk
                    ? ContentSecurityScanner.ApplySecurityTags([], security)
                    : Array.Empty<string>();
                var clearMetadata = security.IsHighRisk || skipped is "security_scan_incomplete" or "security_scan_unresolved";

                var storeWithoutModel = !empty && skipped == "model_not_configured"
                    && !needsReview && rawScan.IsComplete && security.RiskLevel == ContentSecurityScanner.RiskNone;
                var finalizedAt = clock.GetUtcNow();
                var finalized = await ApplySiteCommitAsync(db, job.SiteId, job.TargetReleaseId, security,
                    persistReleaseAssessment: security.IsHighRisk, cancellationToken, () => jobRow.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ExtractedText, text)
                        .SetProperty(x => x.FullContentHash, snapshot.FullContentHash)
                        .SetProperty(x => x.IndexedReleaseId, job.TargetReleaseId)
                        .SetProperty(x => x.LexicalReleaseId, job.TargetReleaseId)
                        .SetProperty(x => x.LexicalPolicyVersion, completedScan is null ? null : policyVersion)
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, skipped is "security_scan_incomplete" or "security_scan_unresolved" or "empty_text" ? skipped : null)
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, skipped)
                        .SetProperty(x => x.GeneratedReleaseId, x => clearMetadata ? null : x.GeneratedReleaseId)
                        .SetProperty(x => x.Summary, x => clearMetadata ? null : x.Summary)
                        .SetProperty(x => x.Model, x => clearMetadata ? null : x.Model)
                        .SetProperty(x => x.SystemFingerprint, x => clearMetadata ? null : x.SystemFingerprint)
                        .SetProperty(x => x.Tags, x => clearMetadata ? riskTags : x.Tags)
                        .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                        .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                        .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                        .SetProperty(x => x.SecurityScannedAt, completedScan)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, skipped)
                        .SetProperty(x => x.UpdatedAt, finalizedAt), cancellationToken),
                    storeWithoutModel
                        ? () => SiteSearchChunkMaintenance.ReplaceReleaseAsync(
                            db, job.SiteId, job.TargetReleaseId, snapshot.Chunks, finalizedAt, cancellationToken, tokenizer)
                        : () => SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken),
                    () => searchDocs.RefreshSiteLexicalAsync(
                        job.SiteId, job.TargetReleaseId, storeWithoutModel ? text : null,
                        security.RiskLevel,
                        lexicalChunksVerified: storeWithoutModel && snapshot.Chunks.Count > 0,
                        cancellationToken));
                await Finish(finalized == 0 ? IndexRunOutcome.Superseded
                    : completedScan is null ? IndexRunOutcome.Failed
                    : skipped is null ? IndexRunOutcome.Succeeded : IndexRunOutcome.Skipped,
                    finalized == 1 ? skipped : null,
                    security: completedScan is not null || security.IsHighRisk ? security : null);
                return;
            }

            var storeChunksNow = !needsReview && rawScan.IsComplete && security.RiskLevel == ContentSecurityScanner.RiskNone;
            DateTimeOffset? fastScanAt = needsReview ? null : scannedAt;
            var highRiskTags = security.IsHighRisk ? ContentSecurityScanner.ApplySecurityTags([], security) : Array.Empty<string>();
            var staged = await ApplySiteCommitAsync(db, job.SiteId, job.TargetReleaseId, security,
                persistReleaseAssessment: security.IsHighRisk, cancellationToken, () => jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ExtractedText, text)
                    .SetProperty(x => x.FullContentHash, snapshot.FullContentHash)
                    .SetProperty(x => x.IndexedReleaseId, job.TargetReleaseId)
                    .SetProperty(x => x.LexicalReleaseId, job.TargetReleaseId)
                    .SetProperty(x => x.LexicalPolicyVersion, policyVersion)
                    .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                    .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                    .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LexicalErrorCode, (string?)null)
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Pending)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentAttempts, 0)
                    .SetProperty(x => x.EnrichmentNextAttemptAt, scannedAt)
                    .SetProperty(x => x.EnrichmentErrorCode, (string?)null)
                    .SetProperty(x => x.GeneratedReleaseId, x => security.IsHighRisk ? null : x.GeneratedReleaseId)
                    .SetProperty(x => x.Summary, x => security.IsHighRisk ? null : x.Summary)
                    .SetProperty(x => x.Model, x => security.IsHighRisk ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => security.IsHighRisk ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => security.IsHighRisk ? highRiskTags : x.Tags)
                    .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                    .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                    .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                    .SetProperty(x => x.SecurityScannedAt, fastScanAt)
                    .SetProperty(x => x.PolicyVersion, x => security.IsHighRisk ? null : (x.GeneratedReleaseId == null ? null : x.PolicyVersion))
                    .SetProperty(x => x.State, FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.Attempts, 0)
                    .SetProperty(x => x.NextAttemptAt, scannedAt)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, scannedAt), cancellationToken),
                storeChunksNow
                    ? () => SiteSearchChunkMaintenance.ReplaceReleaseAsync(
                        db, job.SiteId, job.TargetReleaseId, snapshot.Chunks, scannedAt, cancellationToken, tokenizer)
                    : () => SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken),
                () => searchDocs.RefreshSiteLexicalAsync(
                    job.SiteId, job.TargetReleaseId, storeChunksNow ? text : null,
                    security.RiskLevel,
                    lexicalChunksVerified: storeChunksNow && snapshot.Chunks.Count > 0,
                    cancellationToken));

            await Finish(staged == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                security: fastScanAt is not null || security.IsHighRisk ? security : null);
            if (staged == 1)
                wakeupBus.Wake(IndexWakeupLane.SiteSlow);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var errorCode = IndexWorkerPolicy.ClassifyError(exception);
            logger.LogWarning(
                "Site lexical attempt {Attempt}/{MaxAttempts} failed for {SiteId}: {ErrorCode} ({ExceptionType}: {Reason})",
                nextAttempt, maxAttempts, job.SiteId, errorCode, exception.GetType().Name, exception.Message);
            var delaySeconds = IndexWorkerPolicy.RetryDelaySeconds(nextAttempt);
            var failedAt = clock.GetUtcNow();
            var exhausted = nextAttempt >= maxAttempts;
            var clearOnMissing = exhausted && errorCode == "blob_missing";

            await using (var failTx = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await LockSiteAsync(db, job.SiteId, cancellationToken);
                var updated = await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                        && x.TargetReleaseId == job.TargetReleaseId && x.LexicalLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LexicalState, exhausted ? LexicalIndexState.Complete : LexicalIndexState.Pending)
                        .SetProperty(x => x.LexicalPolicyVersion, x => exhausted ? null : x.LexicalPolicyVersion)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalNextAttemptAt, failedAt.AddSeconds(delaySeconds))
                        .SetProperty(x => x.LexicalErrorCode, errorCode)
                        .SetProperty(x => x.EnrichmentState, x => exhausted ? EnrichmentState.Skipped : x.EnrichmentState)
                        .SetProperty(x => x.State, exhausted ? FileIndexState.Complete : FileIndexState.Pending)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.SecurityScannedAt, x => exhausted || clearOnMissing ? null : x.SecurityScannedAt)
                        .SetProperty(x => x.NextAttemptAt, failedAt.AddSeconds(delaySeconds))
                        .SetProperty(x => x.LastErrorCode, errorCode)
                        .SetProperty(x => x.UpdatedAt, failedAt), cancellationToken);
                if (updated == 1 && exhausted)
                {
                    await SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken);
                    await searchDocs.RefreshSiteLexicalAsync(
                        job.SiteId, job.TargetReleaseId, extractedText: null,
                        securityRiskLevel: job.SecurityRiskLevel, lexicalChunksVerified: false, cancellationToken);
                }
                await failTx.CommitAsync(cancellationToken);
            }
            await Finish(IndexRunOutcome.Failed, errorCode, scanWithoutModel);
            await FileIndexWorker.RecordDiagnosticAsync(services, "site_lexical_index_worker", "site", job.SiteId,
                run.Id, nextAttempt, maxAttempts, exhausted, startedAt, failedAt, errorCode, exception);
        }
    }

    internal static async Task<int> ApplySiteAssessmentAsync(
        CairnDbContext db,
        Guid siteId,
        Guid targetReleaseId,
        ContentSecurityAssessment assessment,
        bool persist,
        CancellationToken cancellationToken,
        Func<Task<int>> updateProjection)
    {
        if (!persist) return await updateProjection();
        return await ApplySiteCommitAsync(db, siteId, targetReleaseId, assessment,
            persistReleaseAssessment: true, cancellationToken, updateProjection, syncChunks: null);
    }

    internal static Task LockSiteAsync(CairnDbContext db, Guid siteId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"cairn-site-index:" + siteId.ToString("D")}, 0))", ct);

    internal static async Task<int> ApplySiteCommitAsync(
        CairnDbContext db,
        Guid siteId,
        Guid targetReleaseId,
        ContentSecurityAssessment assessment,
        bool persistReleaseAssessment,
        CancellationToken cancellationToken,
        Func<Task<int>> updateProjection,
        Func<Task>? syncChunks,
        Func<Task>? syncSearchDoc = null,
        Vault.SummaryAdmission? admission = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockSiteAsync(db, siteId, cancellationToken);
        // Match the restore and delete lock order: advisory lock, site, projection, release, chunks, search_documents.
        var active = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM sites
            WHERE "Id" = {siteId} AND "CurrentReleaseId" = {targetReleaseId}
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (active.Count == 0 || await updateProjection() == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return 0;
        }
        if (persistReleaseAssessment)
        {
            await db.SiteReleases.Where(row => row.Id == targetReleaseId && row.SiteId == siteId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.SecurityRiskLevel, assessment.RiskLevel)
                    .SetProperty(row => row.SecurityCategories, assessment.Categories.ToArray())
                    .SetProperty(row => row.SecurityFindingsJson, assessment.IsHighRisk ? assessment.SerializeFindingsJson() : null)
                    .SetProperty(row => row.SecurityTags, ContentSecurityScanner.ApplySecurityTags([], assessment)), cancellationToken);
        }
        if (syncChunks is not null)
            await syncChunks();
        if (syncSearchDoc is not null)
            await syncSearchDoc();
        if (admission != null) await admission.BeforeCommitAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return 1;
    }
}
