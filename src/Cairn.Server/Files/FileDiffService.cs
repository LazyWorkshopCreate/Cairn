using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DiffPlex;
using DiffPlex.Model;
using DiffPlex.Renderer;
using Cairn.Server.Discussions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Files;

public sealed record DiffRevisionSummaryDto(
    Guid Id,
    int RevisionNumber,
    long Length,
    string Sha256,
    string ContentType,
    DateTimeOffset CreatedAt,
    string AuthorDisplayName);

public sealed record CompareSummaryDto(
    int AddedLines,
    int RemovedLines,
    int HunkCount,
    long DeltaBytes,
    bool PatchTruncated);

public sealed record BlockDiffDto(
    string ChangeType,
    string? BaseBlockKey,
    string? TargetBlockKey,
    string Label);

public sealed record CompareResponseDto(
    Guid NodeId,
    FileNodeKind Kind,
    string CompareMode,
    bool Identical,
    DiffRevisionSummaryDto Base,
    DiffRevisionSummaryDto Target,
    CompareSummaryDto Summary,
    string? UnifiedDiff,
    IReadOnlyList<BlockDiffDto> BlockDiffs,
    string? ExceededReason = null,
    bool? ViewerSupported = null);

public enum CompareRequestedMode
{
    Full,
    Summary,
    Patch,
    Blocks
}

/// <summary>
/// 服务端历史版本差异计算引擎：统一路由文本 / Markdown+HTML 块对照 / 图片 / PDF / 二进制资产，
/// 并严格执行字节数、行数、超时与 Patch Hunk 边界截断护栏。
/// </summary>
public sealed class FileDiffService
{
    private const long MaxPdfPreviewBytes = 64L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IImmutableBlobStore _blobs;
    private readonly IOptions<DiffOptions> _options;
    private readonly Func<string, string, CancellationToken, DiffResult> _lineDiffer;
    private readonly ILogger<FileDiffService> _logger;

    public FileDiffService(IImmutableBlobStore blobs, IOptions<DiffOptions> options)
        : this(blobs, options, null, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public FileDiffService(
        IImmutableBlobStore blobs,
        IOptions<DiffOptions> options,
        ILogger<FileDiffService> logger)
        : this(blobs, options, null, logger)
    {
    }

    internal FileDiffService(
        IImmutableBlobStore blobs,
        IOptions<DiffOptions> options,
        Func<string, string, CancellationToken, DiffResult>? lineDiffer,
        ILogger<FileDiffService>? logger = null)
    {
        _blobs = blobs;
        _options = options;
        _lineDiffer = lineDiffer ?? ((oldText, newText, _) =>
            Differ.Instance.CreateLineDiffs(oldText, newText, ignoreWhitespace: false, ignoreCase: false));
        _logger = logger ?? NullLogger<FileDiffService>.Instance;
    }

    private DiffOptions Limits => _options.Value;
    private IImmutableBlobStore blobs => _blobs;

    public async Task<CompareResponseDto> CompareAsync(
        FileNode node,
        FileRevision baseRevision,
        string baseAuthorName,
        FileRevision targetRevision,
        string targetAuthorName,
        CompareRequestedMode requestedMode,
        int contextLines,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var response = await CompareCoreAsync(
            node,
            baseRevision,
            baseAuthorName,
            targetRevision,
            targetAuthorName,
            requestedMode,
            contextLines,
            cancellationToken);
        _logger.LogInformation(
            "File diff completed for workspace {WorkspaceId} node {NodeId} kind {Kind} base v{BaseRev} target v{TargetRev} mode {CompareMode} reason {ExceededReason} added {AddedLines} removed {RemovedLines} in {ElapsedMs} ms",
            node.WorkspaceId,
            node.Id,
            node.Kind,
            baseRevision.RevisionNumber,
            targetRevision.RevisionNumber,
            response.CompareMode,
            response.ExceededReason ?? "none",
            response.Summary.AddedLines,
            response.Summary.RemovedLines,
            sw.ElapsedMilliseconds);
        return response;
    }

    private async Task<CompareResponseDto> CompareCoreAsync(
        FileNode node,
        FileRevision baseRevision,
        string baseAuthorName,
        FileRevision targetRevision,
        string targetAuthorName,
        CompareRequestedMode requestedMode,
        int contextLines,
        CancellationToken cancellationToken)
    {
        var baseSummary = ToSummaryDto(baseRevision, baseAuthorName);
        var targetSummary = ToSummaryDto(targetRevision, targetAuthorName);
        var deltaBytes = targetRevision.Length - baseRevision.Length;

        if (baseRevision.Id == targetRevision.Id
            || (string.Equals(baseRevision.Sha256, targetRevision.Sha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(baseRevision.ContentType, targetRevision.ContentType, StringComparison.Ordinal)))
        {
            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "identical",
                Identical: true,
                Base: baseSummary,
                Target: targetSummary,
                Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                UnifiedDiff: requestedMode is CompareRequestedMode.Full or CompareRequestedMode.Patch ? string.Empty : null,
                BlockDiffs: []);
        }

        if (node.Kind == FileNodeKind.Image)
        {
            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "image_visual",
                Identical: false,
                Base: baseSummary,
                Target: targetSummary,
                Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                UnifiedDiff: null,
                BlockDiffs: []);
        }

        if (node.Kind == FileNodeKind.Asset)
        {
            var ext = Path.GetExtension(node.Name).ToLowerInvariant();
            if (ext == ".pdf")
            {
                var viewerSupported = baseRevision.Length <= MaxPdfPreviewBytes
                    && targetRevision.Length <= MaxPdfPreviewBytes;
                return new CompareResponseDto(
                    node.Id,
                    node.Kind,
                    CompareMode: "pdf_visual",
                    Identical: false,
                    Base: baseSummary,
                    Target: targetSummary,
                    Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                    UnifiedDiff: null,
                    BlockDiffs: [],
                    ViewerSupported: viewerSupported);
            }

            if (FileContentValidator.IsPlainTextAttachment(node.Name))
            {
                var maxPlainBytes = Math.Min(Limits.MaxInputBytes, FileContentValidator.PlainTextAttachmentDiffLimit);
                if (baseRevision.Length > maxPlainBytes || targetRevision.Length > maxPlainBytes)
                {
                    return TooLarge(node, baseSummary, targetSummary, deltaBytes, "size_limit");
                }

                var plainBaseBytes = await blobs.ReadAsync(baseRevision.BlobKey, cancellationToken);
                var plainTargetBytes = await blobs.ReadAsync(targetRevision.BlobKey, cancellationToken);
                if (plainBaseBytes.Length > maxPlainBytes || plainTargetBytes.Length > maxPlainBytes)
                {
                    return TooLarge(node, baseSummary, targetSummary, deltaBytes, "size_limit");
                }

                if (!FileContentValidator.IsStrictUtf8WithoutNull(plainBaseBytes)
                    || !FileContentValidator.IsStrictUtf8WithoutNull(plainTargetBytes))
                {
                    return TooLarge(node, baseSummary, targetSummary, deltaBytes, "binary_detected");
                }

                return await CompareTextBytesAsync(
                    node,
                    baseRevision,
                    baseSummary,
                    plainBaseBytes,
                    targetRevision,
                    targetSummary,
                    plainTargetBytes,
                    requestedMode,
                    contextLines,
                    cancellationToken);
            }

            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "binary_meta",
                Identical: false,
                Base: baseSummary,
                Target: targetSummary,
                Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                UnifiedDiff: null,
                BlockDiffs: []);
        }

        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
        {
            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "binary_meta",
                Identical: false,
                Base: baseSummary,
                Target: targetSummary,
                Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                UnifiedDiff: null,
                BlockDiffs: []);
        }

        if (baseRevision.Length > Limits.MaxInputBytes || targetRevision.Length > Limits.MaxInputBytes)
        {
            return TooLarge(node, baseSummary, targetSummary, deltaBytes, "size_limit");
        }

        var baseBytes = await blobs.ReadAsync(baseRevision.BlobKey, cancellationToken);
        var targetBytes = await blobs.ReadAsync(targetRevision.BlobKey, cancellationToken);
        return await CompareTextBytesAsync(
            node,
            baseRevision,
            baseSummary,
            baseBytes,
            targetRevision,
            targetSummary,
            targetBytes,
            requestedMode,
            contextLines,
            cancellationToken);
    }

    internal async Task<CompareResponseDto> CompareTextBytesAsync(
        FileNode node,
        FileRevision baseRevision,
        DiffRevisionSummaryDto baseSummary,
        byte[] baseBytes,
        FileRevision targetRevision,
        DiffRevisionSummaryDto targetSummary,
        byte[] targetBytes,
        CompareRequestedMode requestedMode,
        int contextLines,
        CancellationToken cancellationToken)
    {
        var deltaBytes = (long)targetBytes.Length - baseBytes.Length;

        if (baseBytes.Length > Limits.MaxInputBytes || targetBytes.Length > Limits.MaxInputBytes)
            return TooLarge(node, baseSummary, targetSummary, deltaBytes, "size_limit");

        if (!TryDecodeText(baseBytes, out var baseText) || !TryDecodeText(targetBytes, out var targetText))
            return TooLarge(node, baseSummary, targetSummary, deltaBytes, "binary_detected");

        var baseNormalizedLinesText = NormalizeLineEndings(baseText);
        var targetNormalizedLinesText = NormalizeLineEndings(targetText);
        if (CountLines(baseNormalizedLinesText) > Limits.MaxLines
            || CountLines(targetNormalizedLinesText) > Limits.MaxLines)
        {
            return TooLarge(node, baseSummary, targetSummary, deltaBytes, "line_limit");
        }

        using var timeoutCts = new CancellationTokenSource(Limits.TimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var computeToken = linkedCts.Token;

        try
        {
            var computed = await ComputeDiffWithBudgetAsync(
                node,
                baseRevision,
                baseNormalizedLinesText,
                targetRevision,
                targetNormalizedLinesText,
                requestedMode,
                contextLines,
                deltaBytes,
                computeToken).WaitAsync(computeToken);

            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "text_diff",
                Identical: false,
                Base: baseSummary,
                Target: targetSummary,
                Summary: computed.Summary,
                UnifiedDiff: computed.UnifiedDiff,
                BlockDiffs: computed.BlockDiffs);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CompareResponseDto(
                node.Id,
                node.Kind,
                CompareMode: "timeout",
                Identical: false,
                Base: baseSummary,
                Target: targetSummary,
                Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
                UnifiedDiff: null,
                BlockDiffs: []);
        }
    }

    private async Task<(CompareSummaryDto Summary, string? UnifiedDiff, IReadOnlyList<BlockDiffDto> BlockDiffs)>
        ComputeDiffWithBudgetAsync(
            FileNode node,
            FileRevision baseRevision,
            string baseText,
            FileRevision targetRevision,
            string targetText,
            CompareRequestedMode requestedMode,
            int contextLines,
            long deltaBytes,
            CancellationToken computeToken)
    {
        var lineResult = await Task.Run(() =>
        {
            computeToken.ThrowIfCancellationRequested();
            var diffResult = _lineDiffer(baseText, targetText, computeToken);
            computeToken.ThrowIfCancellationRequested();

            var addedLines = 0;
            var removedLines = 0;
            foreach (var block in diffResult.DiffBlocks)
            {
                removedLines += block.DeleteCountA;
                addedLines += block.InsertCountB;
            }

            if (diffResult.DiffBlocks.Count == 0)
            {
                var emptyPatch = requestedMode is CompareRequestedMode.Full or CompareRequestedMode.Patch
                    ? string.Empty
                    : null;
                return (AddedLines: 0, RemovedLines: 0, HunkCount: 0, PatchTruncated: false, UnifiedDiff: emptyPatch);
            }

            var rawPatch = new UnidiffRenderer(Differ.Instance, contextLines).Generate(
                diffResult,
                $"v{baseRevision.RevisionNumber}/{node.Name}",
                $"v{targetRevision.RevisionNumber}/{node.Name}");
            computeToken.ThrowIfCancellationRequested();

            var (boundedPatch, hunkCount, truncated) = BoundPatchToCompleteHunks(rawPatch, Limits.MaxPatchBytes);
            var emittedPatch = requestedMode is CompareRequestedMode.Full or CompareRequestedMode.Patch
                ? boundedPatch
                : null;
            return (AddedLines: addedLines, RemovedLines: removedLines, HunkCount: hunkCount,
                PatchTruncated: truncated, UnifiedDiff: emittedPatch);
        }, computeToken);

        IReadOnlyList<BlockDiffDto> blockDiffs = [];
        if (node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            && requestedMode is CompareRequestedMode.Full or CompareRequestedMode.Blocks)
        {
            computeToken.ThrowIfCancellationRequested();
            blockDiffs = await ComputeBlockDiffsAsync(
                node,
                baseText,
                targetText,
                Limits.BlockDiffLimit,
                computeToken);
        }

        return (
            new CompareSummaryDto(
                lineResult.AddedLines,
                lineResult.RemovedLines,
                lineResult.HunkCount,
                deltaBytes,
                lineResult.PatchTruncated),
            lineResult.UnifiedDiff,
            blockDiffs);
    }

    internal static (string Patch, int HunkCount, bool Truncated) BoundPatchToCompleteHunks(
        string rawPatch, int maxPatchBytes)
    {
        if (string.IsNullOrEmpty(rawPatch)) return (string.Empty, 0, false);

        var normalized = rawPatch.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var headerLines = new List<string>();
        var hunks = new List<List<string>>();
        List<string>? currentHunk = null;

        foreach (var line in lines)
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                currentHunk = [line];
                hunks.Add(currentHunk);
            }
            else if (currentHunk is not null)
            {
                currentHunk.Add(line);
            }
            else
            {
                headerLines.Add(line);
            }
        }

        // Split leaves a trailing empty line when the input ends with '\n'; drop redundant trailing empty entry on the last hunk.
        if (hunks.Count > 0 && hunks[^1].Count > 1 && hunks[^1][^1].Length == 0)
            hunks[^1].RemoveAt(hunks[^1].Count - 1);

        var headerText = string.Join('\n', headerLines);
        var headerBytes = Encoding.UTF8.GetByteCount(headerText);
        if (hunks.Count == 0)
            return headerBytes <= maxPatchBytes ? (normalized, 0, false) : (string.Empty, 0, true);

        if (headerBytes > maxPatchBytes)
            return (string.Empty, hunks.Count, true);

        var output = new StringBuilder(headerText);
        var usedBytes = headerBytes;
        var truncated = false;

        foreach (var hunk in hunks)
        {
            var hunkText = string.Join('\n', hunk);
            var segmentBytes = 1 + Encoding.UTF8.GetByteCount(hunkText); // leading '\n'
            if (usedBytes + segmentBytes > maxPatchBytes)
            {
                truncated = true;
                break;
            }
            output.Append('\n').Append(hunkText);
            usedBytes += segmentBytes;
        }

        if (output.Length > 0) output.Append('\n');
        return (output.ToString(), hunks.Count, truncated);
    }

    internal static async Task<IReadOnlyList<BlockDiffDto>> ComputeBlockDiffsAsync(
        FileNode node,
        string baseText,
        string targetText,
        int blockLimit,
        CancellationToken cancellationToken)
    {
        var baseHtml = await PreviewHtmlBuilder.RenderAsync(
            baseText, node.Kind, [node.Name], node.WorkspaceId,
            _ => Task.FromResult(false), "light", 1, false);
        cancellationToken.ThrowIfCancellationRequested();

        var targetHtml = await PreviewHtmlBuilder.RenderAsync(
            targetText, node.Kind, [node.Name], node.WorkspaceId,
            _ => Task.FromResult(false), "light", 1, false);
        cancellationToken.ThrowIfCancellationRequested();

        var baseDoc = NormalizedTextService.Normalize(baseHtml);
        var targetDoc = NormalizedTextService.Normalize(targetHtml);

        var baseCount = baseDoc.Blocks.Count;
        var targetCount = targetDoc.Blocks.Count;
        if (baseCount == 0 && targetCount == 0) return [];
        if (baseCount > blockLimit || targetCount > blockLimit) return [];

        var matches = ComputeLcsMatches(baseDoc.Blocks, targetDoc.Blocks);
        var diffs = new List<BlockDiffDto>();
        var baseIndex = 0;
        var targetIndex = 0;

        foreach (var (matchBase, matchTarget) in matches)
        {
            AppendGapDiffs(baseDoc, targetDoc, baseIndex, matchBase, targetIndex, matchTarget, diffs);
            baseIndex = matchBase + 1;
            targetIndex = matchTarget + 1;
        }
        AppendGapDiffs(baseDoc, targetDoc, baseIndex, baseCount, targetIndex, targetCount, diffs);

        return diffs;
    }

    private static List<(int BaseIndex, int TargetIndex)> ComputeLcsMatches(
        IReadOnlyList<NormalizedBlock> baseBlocks,
        IReadOnlyList<NormalizedBlock> targetBlocks)
    {
        var n = baseBlocks.Count;
        var m = targetBlocks.Count;
        var dp = new int[n + 1, m + 1];

        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                if (BlocksEqual(baseBlocks[i], targetBlocks[j]))
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                else
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var result = new List<(int, int)>();
        int bi = 0, ti = 0;
        while (bi < n && ti < m)
        {
            if (BlocksEqual(baseBlocks[bi], targetBlocks[ti]))
            {
                result.Add((bi, ti));
                bi++;
                ti++;
            }
            else if (dp[bi + 1, ti] >= dp[bi, ti + 1])
            {
                bi++;
            }
            else
            {
                ti++;
            }
        }
        return result;
    }

    private static void AppendGapDiffs(
        NormalizedDocument baseDoc,
        NormalizedDocument targetDoc,
        int baseStart,
        int baseEnd,
        int targetStart,
        int targetEnd,
        List<BlockDiffDto> diffs)
    {
        var deleted = baseEnd - baseStart;
        var inserted = targetEnd - targetStart;
        var modifiedCount = Math.Min(deleted, inserted);

        for (var k = 0; k < modifiedCount; k++)
        {
            var b = baseDoc.Blocks[baseStart + k];
            var t = targetDoc.Blocks[targetStart + k];
            var label = BuildBlockLabel(targetDoc, t);
            if (string.IsNullOrEmpty(label)) label = BuildBlockLabel(baseDoc, b);
            diffs.Add(new BlockDiffDto("modified", b.Key, t.Key, label));
        }

        for (var k = modifiedCount; k < deleted; k++)
        {
            var b = baseDoc.Blocks[baseStart + k];
            diffs.Add(new BlockDiffDto("removed", b.Key, null, BuildBlockLabel(baseDoc, b)));
        }

        for (var k = modifiedCount; k < inserted; k++)
        {
            var t = targetDoc.Blocks[targetStart + k];
            diffs.Add(new BlockDiffDto("added", null, t.Key, BuildBlockLabel(targetDoc, t)));
        }
    }

    private static bool BlocksEqual(NormalizedBlock left, NormalizedBlock right) =>
        string.Equals(left.Kind, right.Kind, StringComparison.Ordinal)
        && string.Equals(left.TextSha256, right.TextSha256, StringComparison.Ordinal);

    private static string BuildBlockLabel(NormalizedDocument doc, NormalizedBlock block)
    {
        var snippet = NormalizedTextService.Slice(doc.Text, block.Start, Math.Min(block.End, block.Start + 40));
        snippet = snippet.Replace('\n', ' ').Trim();
        if (snippet.Length == 0) return $"<{block.Kind}>";
        return block.End - block.Start > 40 ? snippet + "…" : snippet;
    }

    private static CompareResponseDto TooLarge(
        FileNode node,
        DiffRevisionSummaryDto baseSummary,
        DiffRevisionSummaryDto targetSummary,
        long deltaBytes,
        string reason) =>
        new(
            node.Id,
            node.Kind,
            CompareMode: "too_large",
            Identical: false,
            Base: baseSummary,
            Target: targetSummary,
            Summary: new CompareSummaryDto(0, 0, 0, deltaBytes, false),
            UnifiedDiff: null,
            BlockDiffs: [],
            ExceededReason: reason);

    private static DiffRevisionSummaryDto ToSummaryDto(FileRevision revision, string authorName) =>
        new(
            revision.Id,
            revision.RevisionNumber,
            revision.Length,
            revision.Sha256,
            revision.ContentType,
            revision.CreatedAt,
            authorName);

    private static bool TryDecodeText(byte[] bytes, out string decoded)
    {
        if (bytes.AsSpan().IndexOf((byte)0) >= 0)
        {
            decoded = string.Empty;
            return false;
        }
        try
        {
            decoded = StrictUtf8.GetString(bytes);
            if (decoded.Length > 0 && decoded[0] == '\uFEFF')
                decoded = decoded[1..];
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = string.Empty;
            return false;
        }
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static int CountLines(string normalizedText)
    {
        if (normalizedText.Length == 0) return 0;
        var count = 1;
        foreach (var ch in normalizedText)
        {
            if (ch == '\n') count++;
        }
        return count;
    }
}
