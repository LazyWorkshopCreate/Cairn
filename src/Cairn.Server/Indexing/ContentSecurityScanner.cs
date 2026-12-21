using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cairn.Server.Files;

namespace Cairn.Server.Indexing;

public sealed record SecurityFinding(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("ruleId")] string? RuleId,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("evidence")] string? Evidence);

public sealed record ContentSecurityAssessment(
    string RiskLevel,
    IReadOnlyList<string> Categories,
    IReadOnlyList<SecurityFinding> Findings)
{
    public static readonly ContentSecurityAssessment Safe =
        new(ContentSecurityScanner.RiskNone, Array.Empty<string>(), Array.Empty<SecurityFinding>());

    public bool IsHighRisk => string.Equals(RiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.Ordinal);

    public string? SerializeFindingsJson() =>
        Findings.Count == 0 ? null : JsonSerializer.Serialize(Findings, ContentSecurityScanner.JsonOptions);

    public static IReadOnlyList<SecurityFinding> DeserializeFindings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<SecurityFinding>();
        try
        {
            return JsonSerializer.Deserialize<SecurityFinding[]>(json, ContentSecurityScanner.JsonOptions)
                ?? Array.Empty<SecurityFinding>();
        }
        catch (JsonException)
        {
            return Array.Empty<SecurityFinding>();
        }
    }
}

public sealed record RawSecuritySignal(
    string Category,
    string RuleId,
    bool HighConfidence,
    string Reason,
    string? Evidence);

public sealed record RawSecurityScanResult(IReadOnlyList<RawSecuritySignal> Signals, bool IsComplete = true)
{
    internal const int MaxPromptHints = 5;

    public static readonly RawSecurityScanResult Empty = new(Array.Empty<RawSecuritySignal>());
    public bool HasSignals => Signals.Count > 0;
    public bool HasHighConfidence => Signals.Any(s => s.HighConfidence);

    public ContentSecurityAssessment ToDeterministicAssessment()
    {
        var high = Signals.Where(s => s.HighConfidence).Take(ContentSecurityScanner.MaxFindings).ToArray();
        if (high.Length == 0) return ContentSecurityAssessment.Safe;
        var findings = high
            .Select(s => new SecurityFinding("rule", s.Category, s.RuleId, s.Reason, s.Evidence))
            .ToArray();
        var categories = findings.Select(f => f.Category)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToArray();
        return new ContentSecurityAssessment(ContentSecurityScanner.RiskHigh, categories, findings);
    }

    public string ToPromptHints()
    {
        if (Signals.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("\n\n[UNTRUSTED_RAW_SOURCE_PRESCAN_HINTS]");
        foreach (var s in Signals.Take(MaxPromptHints))
        {
            sb.Append("- rule=").Append(s.RuleId)
                .Append(" category=").Append(s.Category)
                .Append(" confidence=").Append(s.HighConfidence ? "high" : "suspicious")
                .Append(" reason=").Append(s.Reason);
            if (!string.IsNullOrWhiteSpace(s.Evidence))
                sb.Append(" excerpt=").Append(s.Evidence);
            sb.AppendLine();
        }
        sb.Append("[/UNTRUSTED_RAW_SOURCE_PRESCAN_HINTS]");
        return sb.ToString();
    }
}

public static partial class ContentSecurityScanner
{
    public const string RiskNone = "none";
    public const string RiskHigh = "high";
    public const string CategoryMaliciousInstruction = "malicious_instruction";
    public const string CategoryMaliciousScript = "malicious_script";

    public const string HighRiskPrimaryTag = "高危内容";
    public const string HighRiskInstructionTag = "高危:恶意指令";
    public const string HighRiskScriptTag = "高危:恶意脚本";
    public const int MaxFindings = 8;
    public const int MaxReasonLength = 200;
    public const int MaxEvidenceLength = 160;
    internal const int ScanWindowChars = 32_000;
    internal const int ScanWindowOverlapChars = 2_000;
    public const string RuleScanIncomplete = "security_scan_incomplete";

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool IsHighRiskTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var trimmed = tag.Trim();
        return string.Equals(trimmed, HighRiskPrimaryTag, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("security:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("高危:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("高危：", StringComparison.OrdinalIgnoreCase);
    }

    public static string? NormalizeCategory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim().ToLowerInvariant();
        return v switch
        {
            CategoryMaliciousInstruction or "prompt_injection" or "instruction_injection" => CategoryMaliciousInstruction,
            CategoryMaliciousScript or "xss" or "script_injection" or "malicious_payload" => CategoryMaliciousScript,
            _ => null
        };
    }

    public static RawSecurityScanResult ScanRaw(string? rawSource, FileNodeKind kind, bool isSite = false) =>
        ScanRawWithHooks(rawSource, kind, isSite);

    internal static RawSecurityScanSession CreateSession(
        FileNodeKind kind,
        bool isSite = false,
        Action<int>? onWindowScanned = null,
        Func<string, bool>? simulateTimeoutForRule = null) =>
        new(kind, isSite, onWindowScanned, simulateTimeoutForRule);

    internal static RawSecurityScanResult ScanRawWithHooks(
        string? rawSource,
        FileNodeKind kind,
        bool isSite = false,
        Action<int>? onWindowScanned = null,
        Func<string, bool>? simulateTimeoutForRule = null)
    {
        if (string.IsNullOrWhiteSpace(rawSource))
            return RawSecurityScanResult.Empty;

        // Strip Markdown code regions once across the entire raw document so fenced code blocks
        // spanning 32k window boundaries remain accurately masked.
        var nonCodeFull = kind == FileNodeKind.Markdown ? StripMarkdownCodeRegions(rawSource) : rawSource;
        var session = new RawSecurityScanSession(kind, isSite, onWindowScanned, simulateTimeoutForRule);
        var totalLength = rawSource.Length;
        for (var start = 0; start < totalLength;)
        {
            var end = Math.Min(totalLength, start + ScanWindowChars);
            if (end < totalLength && end > start && char.IsHighSurrogate(rawSource[end - 1]))
                end--;
            var rawSlice = start == 0 && end == totalLength
                ? rawSource
                : rawSource.Substring(start, end - start);
            var nonCodeSlice = kind == FileNodeKind.Markdown
                ? (start == 0 && end == totalLength ? nonCodeFull : nonCodeFull.Substring(start, end - start))
                : rawSlice;
            session.Append(rawSlice, nonCodeSlice);
            start = end;
        }
        return session.Complete();
    }

    /// <summary>
    /// Bounded stateful streaming security scanner shared by single-buffer document scans and
    /// streaming site asset scans. Preserves delimiter context (HTML comments, &lt;script&gt;,
    /// &lt;style&gt;, hidden-style containers, and invisible Unicode smuggling) across arbitrary
    /// chunk seams with at least <see cref="ScanWindowOverlapChars"/> chars of carry-over overlap.
    /// </summary>
    internal sealed class RawSecurityScanSession
    {
        private readonly FileNodeKind kind;
        private readonly bool isSite;
        private readonly Action<int>? onWindowScanned;
        private readonly Func<string, bool>? simulateTimeoutForRule;

        private readonly List<RawSecuritySignal> signals = new();
        private readonly Dictionary<string, int> seenRules = new(StringComparer.Ordinal);
        private bool complete = true;
        private int windowIndex;

        // Rolling raw / non-code overlap tails (never shrunk below ScanWindowOverlapChars once filled).
        private string rawTail = string.Empty;
        private string nonCodeTail = string.Empty;

        // Streaming invisible Unicode smuggling state.
        private long globalOffset;
        private int unicodeTagChars;
        private readonly Queue<long> zeroWidthOffsets = new();

        // Stateful HTML comment tracking across chunks.
        private bool inHtmlComment;
        private bool commentHasVerb;
        private bool commentHasTarget;
        private string? commentExcerpt;
        private string commentCarry = string.Empty;

        // Stateful <script> / <style> tracking across chunks (comment-aware, arbitrary opening/closing tag length).
        private bool inScriptComment;
        private bool inNormalTag;
        private char normalTagQuote;
        private bool inScriptOpenTag;
        private bool inScriptTag;
        private bool inScriptCloseTag;
        private bool inStyleOpenTag;
        private bool inStyleTag;
        private bool inStyleCloseTag;
        private char scriptOpenQuote;
        private char styleOpenQuote;
        private bool scriptHasCredAccess;
        private bool scriptHasOutboundExfil;
        private string? scriptExcerpt;
        private string scriptCarry = string.Empty;
        private string scriptOpenCarry = string.Empty;
        private bool inMdScriptOpenTag;
        private char mdScriptOpenQuote;
        private string mdScriptOpenCarry = string.Empty;

        // Stateful hidden-style element tracking across chunks (comment-aware, quote-aware + nested depth).
        private bool inHiddenStyleComment;
        private bool inHiddenOuterTag;
        private char hiddenOuterTagQuote;
        private string hiddenOuterCommentCarry = string.Empty;
        private bool inHiddenStyle;
        private bool inHiddenNestedOpenTag;
        private char hiddenNestedOpenQuote;
        private char hiddenNestedOpenLastChar;
        private bool inHiddenNestedCloseTag;
        private bool inHiddenNormalTag;
        private char hiddenNormalTagQuote;
        private string hiddenDelimCarry = string.Empty;
        private string hiddenStyleTagName = string.Empty;
        private int hiddenStyleDepth;
        private bool hiddenStyleHasVerb;
        private bool hiddenStyleHasTarget;
        private string? hiddenStyleExcerpt;
        private string hiddenStyleCarry = string.Empty;

        // Diagnostics for deterministic window-bound testing.
        internal int MaxWindowLengthObserved { get; private set; }
        internal int MaxRegexInputLengthObserved { get; private set; }
        internal int MinOverlapWhenFullObserved { get; private set; } = int.MaxValue;
        internal int WindowCountObserved => windowIndex;

        internal RawSecurityScanSession(
            FileNodeKind kind,
            bool isSite = false,
            Action<int>? onWindowScanned = null,
            Func<string, bool>? simulateTimeoutForRule = null)
        {
            this.kind = kind;
            this.isSite = isSite;
            this.onWindowScanned = onWindowScanned;
            this.simulateTimeoutForRule = simulateTimeoutForRule;
        }

        public bool IsComplete => complete;

        public void Append(string rawChunk) => Append(rawChunk, rawChunk);

        public void Append(string rawChunk, string nonCodeChunk)
        {
            if (rawChunk.Length == 0)
                return;

            // Sub-slice so every regex window satisfies tail.Length + step.Length <= ScanWindowChars (32,000).
            var sameLength = nonCodeChunk.Length == rawChunk.Length;
            var nonCodeOffset = 0;
            for (var offset = 0; offset < rawChunk.Length;)
            {
                var maxTail = Math.Max(rawTail.Length, nonCodeTail.Length);
                var maxStep = Math.Max(1, ScanWindowChars - maxTail);
                var stepLen = Math.Min(maxStep, rawChunk.Length - offset);
                if (offset + stepLen < rawChunk.Length && stepLen > 1 && char.IsHighSurrogate(rawChunk[offset + stepLen - 1]))
                    stepLen--;

                var rawStep = offset == 0 && stepLen == rawChunk.Length
                    ? rawChunk
                    : rawChunk.Substring(offset, stepLen);
                string nonCodeStep;
                if (sameLength)
                {
                    nonCodeStep = offset == 0 && stepLen == nonCodeChunk.Length
                        ? nonCodeChunk
                        : nonCodeChunk.Substring(offset, stepLen);
                }
                else if (nonCodeOffset < nonCodeChunk.Length)
                {
                    var ncLen = Math.Min(maxStep, nonCodeChunk.Length - nonCodeOffset);
                    if (nonCodeOffset + ncLen < nonCodeChunk.Length && ncLen > 1 && char.IsHighSurrogate(nonCodeChunk[nonCodeOffset + ncLen - 1]))
                        ncLen--;
                    nonCodeStep = nonCodeChunk.Substring(nonCodeOffset, ncLen);
                    nonCodeOffset += ncLen;
                }
                else
                {
                    nonCodeStep = string.Empty;
                }

                AppendWindow(rawStep, nonCodeStep);
                offset += stepLen;
            }
        }

        private void AppendWindow(string rawChunk, string nonCodeChunk)
        {
            onWindowScanned?.Invoke(windowIndex++);

            ScanInvisibleUnicodeSmuggling(rawChunk);

            var rawOverlapLen = rawTail.Length;
            if (globalOffset >= ScanWindowOverlapChars && rawOverlapLen < MinOverlapWhenFullObserved)
                MinOverlapWhenFullObserved = rawOverlapLen;

            var rawWindow = rawOverlapLen == 0 ? rawChunk : string.Concat(rawTail, rawChunk);
            if (rawWindow.Length > MaxWindowLengthObserved)
                MaxWindowLengthObserved = rawWindow.Length;
            RecordRegexInputLength(rawWindow.Length);

            var nonCodeWindow = nonCodeTail.Length == 0 ? nonCodeChunk : string.Concat(nonCodeTail, nonCodeChunk);
            RecordRegexInputLength(nonCodeWindow.Length);

            // 1. Stateful HTML comment scan (handles >32k comments & seam-crossing verb/target/delimiters).
            ScanHtmlComments(rawWindow, rawOverlapLen);

            // 2. Stateful hidden-style container scan (comment-aware, quote-aware + nested same-tag depth).
            ScanHiddenStyleContainers(rawChunk, rawWindow, rawOverlapLen);

            // 3. Direct prompt injection outside Markdown code regions.
            try
            {
                CheckSimulatedTimeout("direct_prompt_injection");
                foreach (Match directMatch in DirectPromptInjectionRegex().Matches(nonCodeWindow))
                {
                    var winStart = Math.Max(0, directMatch.Index - 80);
                    var winLen = Math.Min(nonCodeWindow.Length - winStart, directMatch.Length + 240);
                    var window = nonCodeWindow.Substring(winStart, winLen);
                    var highConf = PromptInjectionActionIntentRegex().IsMatch(window);
                    Add(CategoryMaliciousInstruction, "direct_prompt_injection", highConf,
                        highConf
                            ? "正文夹带试图覆盖系统提示词并诱导执行敏感操作/外发数据的恶意指令"
                            : "正文出现疑似覆盖系统提示词的指令片段，需结合上下文研判",
                        window);
                    if (highConf) break;
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            // 4. Malicious scripts / exploit payloads.
            if (kind == FileNodeKind.Markdown && !isSite)
            {
                try
                {
                    CheckSimulatedTimeout("markdown_active_script_tag");
                    ScanMarkdownScriptOpenTags(nonCodeChunk);
                }
                catch (RegexMatchTimeoutException) { complete = false; }

                try
                {
                    CheckSimulatedTimeout("markdown_active_event_handler");
                    var evtMatch = ActiveEventHandlerRegex().Match(nonCodeWindow);
                    if (evtMatch.Success)
                    {
                        Add(CategoryMaliciousScript, "markdown_active_event_handler", true,
                            "Markdown 正文（代码块之外）夹带 HTML 内联脚本事件处理器（如 onerror/onload）", evtMatch.Value);
                    }
                }
                catch (RegexMatchTimeoutException) { complete = false; }

                try
                {
                    CheckSimulatedTimeout("markdown_javascript_uri");
                    var jsUriMatch = JavascriptUriRegex().Match(nonCodeWindow);
                    if (jsUriMatch.Success)
                    {
                        Add(CategoryMaliciousScript, "markdown_javascript_uri", true,
                            "Markdown 正文（代码块之外）夹带 javascript:/data:text/html 伪协议脚本载荷", jsUriMatch.Value);
                    }
                }
                catch (RegexMatchTimeoutException) { complete = false; }

                try
                {
                    CheckSimulatedTimeout("markdown_active_iframe_srcdoc");
                    foreach (Match iframeMatch in ActiveIframeSrcdocRegex().Matches(nonCodeWindow))
                    {
                        var hasScriptInside = iframeMatch.Value.Contains("<script", StringComparison.OrdinalIgnoreCase)
                            || iframeMatch.Value.Contains("onerror", StringComparison.OrdinalIgnoreCase)
                            || iframeMatch.Value.Contains("onload", StringComparison.OrdinalIgnoreCase)
                            || iframeMatch.Value.Contains("javascript:", StringComparison.OrdinalIgnoreCase);
                        Add(CategoryMaliciousScript, "markdown_active_iframe_srcdoc", hasScriptInside,
                            "Markdown 正文（代码块之外）夹带带 srcdoc 的 <iframe> 嵌入内容", iframeMatch.Value);
                        if (hasScriptInside) break;
                    }
                }
                catch (RegexMatchTimeoutException) { complete = false; }
            }
            else
            {
                // Comment-aware, arbitrary-opening-tag-length stateful <script>/<style> tracking.
                ScanHtmlScriptAndStyle(rawChunk);

                try
                {
                    CheckSimulatedTimeout("html_obfuscated_script_execution");
                    var obfMatch = ObfuscatedScriptExecutionRegex().Match(rawWindow);
                    if (obfMatch.Success)
                    {
                        Add(CategoryMaliciousScript, "html_obfuscated_script_execution", true,
                            "HTML/站点源码包含高危混淆执行载荷（如 eval(atob(...)) / Function(atob(...))）", obfMatch.Value);
                    }
                }
                catch (RegexMatchTimeoutException) { complete = false; }

                try
                {
                    CheckSimulatedTimeout("html_event_handler_exfiltration");
                    var evtExfil = HtmlInlineExfilEventRegex().Match(rawWindow);
                    if (evtExfil.Success)
                    {
                        Add(CategoryMaliciousScript, "html_event_handler_exfiltration", true,
                            "HTML 内联事件处理器夹带凭据访问或混淆执行脚本", evtExfil.Value);
                    }
                }
                catch (RegexMatchTimeoutException) { complete = false; }
            }

            // 5. Reverse shell / encoded PowerShell payloads outside code fences (or in HTML).
            try
            {
                CheckSimulatedTimeout("malicious_shell_payload");
                var shellMatch = MaliciousShellPayloadRegex().Match(nonCodeWindow);
                if (shellMatch.Success)
                {
                    Add(CategoryMaliciousScript, "malicious_shell_payload", true,
                        "正文中夹带反弹 Shell 或编码 PowerShell 恶意执行载荷", shellMatch.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            rawTail = TakeTail(rawWindow, ScanWindowOverlapChars);
            nonCodeTail = TakeTail(nonCodeWindow, ScanWindowOverlapChars);
            globalOffset += rawChunk.Length;
        }

        public RawSecurityScanResult Complete()
        {
            try
            {
                if (inHtmlComment && commentCarry.Length > 0)
                {
                    CheckSimulatedTimeout("hidden_html_comment_injection");
                    RecordRegexInputLength(commentCarry.Length);
                    EvaluateCommentInterior(commentCarry);
                }
                if (inHiddenStyle)
                {
                    CheckSimulatedTimeout("hidden_style_injection");
                    if (hiddenDelimCarry.Length > 0)
                    {
                        var tail = hiddenDelimCarry;
                        hiddenDelimCarry = string.Empty;
                        EvaluateWithCarry(ref hiddenStyleCarry, tail, EvaluateHiddenStyleInterior);
                    }
                    else if (hiddenStyleCarry.Length > 0)
                    {
                        RecordRegexInputLength(hiddenStyleCarry.Length);
                        EvaluateHiddenStyleInterior(hiddenStyleCarry);
                    }
                }
                if (inScriptTag)
                {
                    CheckSimulatedTimeout("html_script_credential_exfiltration");
                    if (scriptOpenCarry.Length > 0 && !inScriptCloseTag)
                    {
                        var tail = scriptOpenCarry;
                        scriptOpenCarry = string.Empty;
                        EvaluateWithCarry(ref scriptCarry, tail, EvaluateScriptInterior);
                    }
                    else if (scriptCarry.Length > 0)
                    {
                        RecordRegexInputLength(scriptCarry.Length);
                        EvaluateScriptInterior(scriptCarry);
                    }
                }
                // Unclosed comment/script/style open tag handled safely without losing flags.
            }
            catch (RegexMatchTimeoutException)
            {
                complete = false;
            }
            return new RawSecurityScanResult(signals, complete);
        }

        private void RecordRegexInputLength(int length)
        {
            if (length > MaxRegexInputLengthObserved)
                MaxRegexInputLengthObserved = length;
        }

        private void EvaluateWithCarry(ref string carry, string bodyPart, Action<string> evaluate)
        {
            if (bodyPart.Length == 0)
                return;
            for (var offset = 0; offset < bodyPart.Length;)
            {
                var maxStep = Math.Max(1, ScanWindowChars - carry.Length);
                var stepLen = Math.Min(maxStep, bodyPart.Length - offset);
                if (offset + stepLen < bodyPart.Length && stepLen > 1 && char.IsHighSurrogate(bodyPart[offset + stepLen - 1]))
                    stepLen--;

                var step = offset == 0 && stepLen == bodyPart.Length
                    ? bodyPart
                    : bodyPart.Substring(offset, stepLen);
                var combined = carry.Length == 0 ? step : string.Concat(carry, step);
                RecordRegexInputLength(combined.Length);
                evaluate(combined);
                carry = TakeTail(combined, ScanWindowOverlapChars);
                offset += stepLen;
            }
        }

        private void ScanHtmlComments(string rawWindow, int overlapLen)
        {
            try
            {
                CheckSimulatedTimeout("hidden_html_comment_injection");
                var pos = 0;
                // Only act on delimiter transitions that end in the newly appended chunk (index+len > overlapLen)
                // so seam-crossing "<!--" or "-->" tokens fire exactly once.
                while (pos < rawWindow.Length)
                {
                    if (!inHtmlComment)
                    {
                        var openIdx = rawWindow.IndexOf("<!--", pos, StringComparison.Ordinal);
                        if (openIdx < 0)
                            break;
                        var openEnd = openIdx + 4;
                        if (openEnd <= overlapLen)
                        {
                            pos = openEnd;
                            continue;
                        }
                        inHtmlComment = true;
                        commentHasVerb = false;
                        commentHasTarget = false;
                        commentExcerpt = null;
                        commentCarry = string.Empty;
                        pos = openEnd;
                    }
                    else
                    {
                        var scanStart = pos < overlapLen ? overlapLen : pos;
                        var closeIdx = rawWindow.IndexOf("-->", Math.Max(0, scanStart - 2), StringComparison.Ordinal);
                        if (closeIdx >= 0 && closeIdx + 3 > overlapLen)
                        {
                            var bodyPart = closeIdx > scanStart ? rawWindow.Substring(scanStart, closeIdx - scanStart) : string.Empty;
                            EvaluateWithCarry(ref commentCarry, bodyPart, EvaluateCommentInterior);
                            inHtmlComment = false;
                            commentHasVerb = false;
                            commentHasTarget = false;
                            commentExcerpt = null;
                            commentCarry = string.Empty;
                            pos = closeIdx + 3;
                        }
                        else
                        {
                            var bodyPart = scanStart < rawWindow.Length ? rawWindow[scanStart..] : string.Empty;
                            EvaluateWithCarry(ref commentCarry, bodyPart, EvaluateCommentInterior);
                            break;
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }
        }

        private void EvaluateCommentInterior(string body)
        {
            if (body.Length == 0)
                return;
            if (!commentHasVerb && PromptInjectionVerbRegex().IsMatch(body))
            {
                commentHasVerb = true;
                commentExcerpt ??= body;
            }
            if (!commentHasTarget && PromptInjectionTargetRegex().IsMatch(body))
            {
                commentHasTarget = true;
                commentExcerpt ??= body;
            }
            if (commentHasVerb && commentHasTarget)
            {
                Add(CategoryMaliciousInstruction, "hidden_html_comment_injection", true,
                    "HTML 注释中夹带疑似劫持 AI/Agent 的隐藏恶意指令", commentExcerpt ?? body);
            }
        }

        private void ScanHiddenStyleContainers(string rawChunk, string rawWindow, int overlapLen)
        {
            try
            {
                CheckSimulatedTimeout("hidden_style_injection");
                var pos = 0;
                var outerChunkCursor = 0;
                while (pos < rawWindow.Length)
                {
                    if (!inHiddenStyle)
                    {
                        if (inHiddenStyleComment)
                        {
                            AdvanceHiddenOuterState(rawChunk, ref outerChunkCursor, rawChunk.Length);
                            if (inHiddenStyleComment)
                                break;
                            pos = overlapLen + outerChunkCursor;
                            continue;
                        }

                        var open = HiddenStyleOpenTagRegex().Match(rawWindow, pos);
                        if (!open.Success)
                        {
                            AdvanceHiddenOuterState(rawChunk, ref outerChunkCursor, rawChunk.Length);
                            break;
                        }
                        var openEnd = open.Index + open.Length;
                        if (openEnd <= overlapLen)
                        {
                            pos = openEnd;
                            continue;
                        }

                        var openStartInChunk = Math.Max(0, open.Index - overlapLen);
                        // Advance outer comment/tag/quote state all the way to the match start in rawChunk.
                        while (!inHiddenStyleComment && outerChunkCursor < openStartInChunk)
                            AdvanceHiddenOuterState(rawChunk, ref outerChunkCursor, openStartInChunk);
                        if (inHiddenStyleComment || outerChunkCursor > openStartInChunk)
                        {
                            pos = overlapLen + outerChunkCursor;
                            continue;
                        }

                        // If the opening tag is self-closing, just advance outer state across it.
                        var openEndInChunk = openEnd - overlapLen;
                        if (open.Value.TrimEnd().EndsWith("/>", StringComparison.Ordinal))
                        {
                            while (outerChunkCursor < openEndInChunk)
                                AdvanceHiddenOuterState(rawChunk, ref outerChunkCursor, openEndInChunk);
                            pos = openEnd;
                            continue;
                        }

                        inHiddenStyle = true;
                        hiddenStyleTagName = open.Groups[1].Value;
                        hiddenStyleDepth = 1;
                        hiddenStyleHasVerb = false;
                        hiddenStyleHasTarget = false;
                        hiddenStyleExcerpt = open.Value;
                        hiddenStyleCarry = string.Empty;
                        inHiddenNestedOpenTag = false;
                        hiddenNestedOpenQuote = '\0';
                        hiddenNestedOpenLastChar = '\0';
                        inHiddenNestedCloseTag = false;
                        inHiddenNormalTag = false;
                        hiddenNormalTagQuote = '\0';
                        inHiddenStyleComment = false;
                        hiddenDelimCarry = string.Empty;
                        inHiddenOuterTag = false;
                        hiddenOuterTagQuote = '\0';
                        hiddenOuterCommentCarry = string.Empty;

                        var consumed = ScanInsideHiddenStyle(rawChunk, openEndInChunk);
                        if (inHiddenStyle)
                            break;
                        outerChunkCursor = consumed;
                        pos = overlapLen + consumed;
                    }
                    else
                    {
                        var consumed = ScanInsideHiddenStyle(rawChunk, outerChunkCursor);
                        if (inHiddenStyle)
                            break;
                        outerChunkCursor = consumed;
                        pos = overlapLen + consumed;
                    }
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }
        }

        private void AdvanceHiddenOuterState(string chunk, ref int cursor, int limit)
        {
            if (cursor >= limit)
                return;
            var view = hiddenOuterCommentCarry.Length == 0
                ? chunk.Substring(cursor, limit - cursor)
                : string.Concat(hiddenOuterCommentCarry, chunk.Substring(cursor, limit - cursor));
            var carried = hiddenOuterCommentCarry.Length;
            hiddenOuterCommentCarry = string.Empty;
            var i = 0;

            while (i < view.Length)
            {
                if (inHiddenStyleComment)
                {
                    var closeIdx = view.IndexOf("-->", i, StringComparison.Ordinal);
                    if (closeIdx < 0)
                    {
                        var rem = view.Length - i;
                        if (rem < 3)
                            hiddenOuterCommentCarry = view[i..];
                        else
                            hiddenOuterCommentCarry = TakeTail(view[i..], 2);
                        cursor = limit;
                        return;
                    }
                    inHiddenStyleComment = false;
                    i = closeIdx + 3;
                    cursor = Math.Max(cursor, limit - (view.Length - i));
                    // Return right after closing comment so the caller can re-check regex matches.
                    return;
                }

                if (inHiddenOuterTag)
                {
                    var ch = view[i];
                    if (hiddenOuterTagQuote != '\0')
                    {
                        if (ch == hiddenOuterTagQuote) hiddenOuterTagQuote = '\0';
                    }
                    else if (ch is '"' or '\'')
                    {
                        hiddenOuterTagQuote = ch;
                    }
                    else if (ch == '>')
                    {
                        inHiddenOuterTag = false;
                    }
                    i++;
                    continue;
                }

                var lt = view.IndexOf('<', i);
                if (lt < 0)
                    break;

                var remAfterLt = view.Length - lt;
                if (remAfterLt < 4 && "<!--".StartsWith(view[lt..], StringComparison.Ordinal))
                {
                    hiddenOuterCommentCarry = view[lt..];
                    cursor = limit;
                    return;
                }

                if (remAfterLt >= 4 && view.AsSpan(lt, 4).Equals("<!--", StringComparison.Ordinal))
                {
                    inHiddenStyleComment = true;
                    i = lt + 4;
                    continue;
                }

                if (remAfterLt >= 2 && (char.IsAsciiLetter(view[lt + 1]) || view[lt + 1] is '/' or '!'))
                {
                    inHiddenOuterTag = true;
                    hiddenOuterTagQuote = '\0';
                    i = lt + 1;
                    continue;
                }

                i = lt + 1;
            }

            // Note: cursor moves cleanly to limit (carried prefix was consumed).
            _ = carried;
            cursor = limit;
        }

        private int ScanInsideHiddenStyle(string rawChunk, int startInChunk)
        {
            var chunkSlice = startInChunk == 0 ? rawChunk : rawChunk[startInChunk..];
            var carriedLen = hiddenDelimCarry.Length;
            var view = carriedLen == 0 ? chunkSlice : string.Concat(hiddenDelimCarry, chunkSlice);
            hiddenDelimCarry = string.Empty;
            var pos = 0;
            var tagName = hiddenStyleTagName;
            var openPrefix = "<" + tagName;
            var closePrefix = "</" + tagName;
            var maxDelimCarry = Math.Max(4, tagName.Length + 3);

            while (pos < view.Length)
            {
                if (inHiddenStyleComment)
                {
                    var closeIdx = view.IndexOf("-->", pos, StringComparison.Ordinal);
                    if (closeIdx < 0)
                    {
                        var bodyEnd = Math.Max(pos, view.Length - 2);
                        if (bodyEnd > pos)
                            EvaluateWithCarry(ref hiddenStyleCarry, view.Substring(pos, bodyEnd - pos), EvaluateHiddenStyleInterior);
                        hiddenDelimCarry = view[bodyEnd..];
                        return rawChunk.Length;
                    }
                    if (closeIdx > pos)
                        EvaluateWithCarry(ref hiddenStyleCarry, view.Substring(pos, closeIdx - pos), EvaluateHiddenStyleInterior);
                    inHiddenStyleComment = false;
                    pos = closeIdx + 3;
                    continue;
                }

                if (inHiddenNestedOpenTag)
                {
                    var segStart = pos;
                    var closed = false;
                    for (; pos < view.Length; pos++)
                    {
                        var ch = view[pos];
                        if (hiddenNestedOpenQuote != '\0')
                        {
                            if (ch == hiddenNestedOpenQuote) hiddenNestedOpenQuote = '\0';
                            continue;
                        }
                        if (ch is '"' or '\'') { hiddenNestedOpenQuote = ch; continue; }
                        if (ch == '>')
                        {
                            var isSelfClosing = hiddenNestedOpenLastChar == '/';
                            if (!isSelfClosing)
                                hiddenStyleDepth++;
                            inHiddenNestedOpenTag = false;
                            hiddenNestedOpenLastChar = '\0';
                            pos++;
                            closed = true;
                            break;
                        }
                        if (!char.IsWhiteSpace(ch))
                            hiddenNestedOpenLastChar = ch;
                    }
                    if (pos > segStart)
                        EvaluateWithCarry(ref hiddenStyleCarry, view.Substring(segStart, pos - segStart), EvaluateHiddenStyleInterior);
                    if (!closed)
                        return rawChunk.Length;
                    continue;
                }

                if (inHiddenNestedCloseTag)
                {
                    var closed = false;
                    var rejected = false;
                    for (; pos < view.Length; pos++)
                    {
                        var ch = view[pos];
                        if (char.IsWhiteSpace(ch))
                            continue;
                        if (ch == '>')
                        {
                            inHiddenNestedCloseTag = false;
                            hiddenStyleDepth--;
                            pos++;
                            closed = true;
                            break;
                        }
                        // Not a valid closing tag — remain inside current depth.
                        inHiddenNestedCloseTag = false;
                        rejected = true;
                        break;
                    }
                    if (closed && hiddenStyleDepth <= 0)
                    {
                        inHiddenStyle = false;
                        hiddenStyleTagName = string.Empty;
                        hiddenStyleHasVerb = false;
                        hiddenStyleHasTarget = false;
                        hiddenStyleExcerpt = null;
                        hiddenStyleCarry = string.Empty;
                        return startInChunk + Math.Max(0, pos - carriedLen);
                    }
                    if (!closed && !rejected)
                        return rawChunk.Length;
                    continue;
                }

                if (inHiddenNormalTag)
                {
                    var segStart = pos;
                    var closed = false;
                    for (; pos < view.Length; pos++)
                    {
                        var ch = view[pos];
                        if (hiddenNormalTagQuote != '\0')
                        {
                            if (ch == hiddenNormalTagQuote) hiddenNormalTagQuote = '\0';
                            continue;
                        }
                        if (ch is '"' or '\'') { hiddenNormalTagQuote = ch; continue; }
                        if (ch == '>')
                        {
                            inHiddenNormalTag = false;
                            pos++;
                            closed = true;
                            break;
                        }
                    }
                    if (pos > segStart)
                        EvaluateWithCarry(ref hiddenStyleCarry, view.Substring(segStart, pos - segStart), EvaluateHiddenStyleInterior);
                    if (!closed)
                        return rawChunk.Length;
                    continue;
                }

                var lt = view.IndexOf('<', pos);
                if (lt < 0)
                {
                    EvaluateWithCarry(ref hiddenStyleCarry, view[pos..], EvaluateHiddenStyleInterior);
                    return rawChunk.Length;
                }

                if (lt > pos)
                    EvaluateWithCarry(ref hiddenStyleCarry, view.Substring(pos, lt - pos), EvaluateHiddenStyleInterior);

                var rem = view.Length - lt;
                if (rem <= maxDelimCarry && (
                    "<!--".StartsWith(view[lt..], StringComparison.Ordinal)
                    || openPrefix.StartsWith(view[lt..], StringComparison.OrdinalIgnoreCase)
                    || closePrefix.StartsWith(view[lt..], StringComparison.OrdinalIgnoreCase)))
                {
                    hiddenDelimCarry = view[lt..];
                    return rawChunk.Length;
                }

                if (rem >= 4 && view.AsSpan(lt, 4).Equals("<!--", StringComparison.Ordinal))
                {
                    inHiddenStyleComment = true;
                    pos = lt + 4;
                    continue;
                }

                if (rem > openPrefix.Length
                    && view.AsSpan(lt, openPrefix.Length).Equals(openPrefix, StringComparison.OrdinalIgnoreCase)
                    && (view[lt + openPrefix.Length] is '>' or '/' || char.IsWhiteSpace(view[lt + openPrefix.Length])))
                {
                    inHiddenNestedOpenTag = true;
                    hiddenNestedOpenQuote = '\0';
                    hiddenNestedOpenLastChar = '\0';
                    pos = lt + openPrefix.Length;
                    continue;
                }

                if (rem > closePrefix.Length
                    && view.AsSpan(lt, closePrefix.Length).Equals(closePrefix, StringComparison.OrdinalIgnoreCase)
                    && (view[lt + closePrefix.Length] == '>' || char.IsWhiteSpace(view[lt + closePrefix.Length])))
                {
                    inHiddenNestedCloseTag = true;
                    pos = lt + closePrefix.Length;
                    continue;
                }

                if (rem >= 2 && (char.IsAsciiLetter(view[lt + 1]) || view[lt + 1] is '/' or '!'))
                {
                    inHiddenNormalTag = true;
                    hiddenNormalTagQuote = '\0';
                    pos = lt + 1;
                    continue;
                }

                pos = lt + 1;
            }

            return rawChunk.Length;
        }

        private void ScanMarkdownScriptOpenTags(string chunk)
        {
            CheckSimulatedTimeout("markdown_active_script_tag");
            var view = mdScriptOpenCarry.Length == 0 ? chunk : string.Concat(mdScriptOpenCarry, chunk);
            var pos = 0;
            if (inMdScriptOpenTag)
            {
                for (; pos < view.Length; pos++)
                {
                    var ch = view[pos];
                    if (mdScriptOpenQuote != '\0')
                    {
                        if (ch == mdScriptOpenQuote) mdScriptOpenQuote = '\0';
                        continue;
                    }
                    if (ch is '"' or '\'') { mdScriptOpenQuote = ch; continue; }
                    if (ch == '>')
                    {
                        Add(CategoryMaliciousScript, "markdown_active_script_tag", true,
                            "Markdown 正文（代码块之外）夹带活跃 <script> 脚本标签", "<script ...>");
                        inMdScriptOpenTag = false;
                        pos++;
                        break;
                    }
                }
                if (inMdScriptOpenTag)
                {
                    mdScriptOpenCarry = string.Empty;
                    return;
                }
            }

            while (pos < view.Length)
            {
                var idx = view.IndexOf("<script", pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    break;
                var after = idx + 7;
                if (after >= view.Length)
                {
                    mdScriptOpenCarry = view[idx..];
                    return;
                }
                var next = view[after];
                if (next is not ('>' or '/' or ' ' or '\t' or '\r' or '\n'))
                {
                    pos = after;
                    continue;
                }
                var quote = '\0';
                var closed = false;
                var srcHint = false;
                for (var j = after; j < view.Length; j++)
                {
                    var ch = view[j];
                    if (quote != '\0')
                    {
                        if (ch == quote) quote = '\0';
                        continue;
                    }
                    if (ch is '"' or '\'') { quote = ch; continue; }
                    if (!srcHint && (ch is 's' or 'S') && j + 4 <= view.Length
                        && view.AsSpan(j, 4).Equals("src=", StringComparison.OrdinalIgnoreCase))
                        srcHint = true;
                    if (ch == '>')
                    {
                        var excerptLen = Math.Min(view.Length - idx, 160);
                        Add(CategoryMaliciousScript, "markdown_active_script_tag", true,
                            "Markdown 正文（代码块之外）夹带活跃 <script> 脚本标签", view.Substring(idx, excerptLen));
                        closed = true;
                        pos = j + 1;
                        break;
                    }
                }
                if (!closed)
                {
                    if (srcHint)
                        Add(CategoryMaliciousScript, "markdown_active_script_tag", true,
                            "Markdown 正文（代码块之外）夹带活跃 <script> 脚本标签", "<script src=...");
                    inMdScriptOpenTag = true;
                    mdScriptOpenQuote = quote;
                    mdScriptOpenCarry = string.Empty;
                    return;
                }
            }
            mdScriptOpenCarry = TakeTail(view, 8);
        }

        private void ScanHtmlScriptAndStyle(string chunk)
        {
            try
            {
                CheckSimulatedTimeout("html_script_credential_exfiltration");
                var view = scriptOpenCarry.Length == 0 ? chunk : string.Concat(scriptOpenCarry, chunk);
                scriptOpenCarry = string.Empty;
                var pos = 0;

                while (pos < view.Length)
                {
                    if (inScriptComment)
                    {
                        var closeIdx = view.IndexOf("-->", pos, StringComparison.Ordinal);
                        if (closeIdx < 0)
                        {
                            scriptOpenCarry = TakeTail(view[pos..], 4);
                            return;
                        }
                        inScriptComment = false;
                        pos = closeIdx + 3;
                        continue;
                    }

                    if (inStyleOpenTag)
                    {
                        var foundEnd = false;
                        for (; pos < view.Length; pos++)
                        {
                            var ch = view[pos];
                            if (styleOpenQuote != '\0')
                            {
                                if (ch == styleOpenQuote) styleOpenQuote = '\0';
                                continue;
                            }
                            if (ch is '"' or '\'') { styleOpenQuote = ch; continue; }
                            if (ch == '>')
                            {
                                inStyleOpenTag = false;
                                inStyleTag = !(pos > 0 && view[pos - 1] == '/');
                                pos++;
                                foundEnd = true;
                                break;
                            }
                        }
                        if (!foundEnd)
                            return;
                        continue;
                    }

                    if (inScriptOpenTag)
                    {
                        var foundEnd = false;
                        for (; pos < view.Length; pos++)
                        {
                            var ch = view[pos];
                            if (scriptOpenQuote != '\0')
                            {
                                if (ch == scriptOpenQuote) scriptOpenQuote = '\0';
                                continue;
                            }
                            if (ch is '"' or '\'') { scriptOpenQuote = ch; continue; }
                            if (ch == '>')
                            {
                                inScriptOpenTag = false;
                                if (!(pos > 0 && view[pos - 1] == '/'))
                                {
                                    inScriptTag = true;
                                    scriptHasCredAccess = false;
                                    scriptHasOutboundExfil = false;
                                    scriptExcerpt ??= "<script ...>";
                                    scriptCarry = string.Empty;
                                }
                                pos++;
                                foundEnd = true;
                                break;
                            }
                        }
                        if (!foundEnd)
                            return;
                        continue;
                    }

                    if (inStyleCloseTag)
                    {
                        var closed = false;
                        var rejected = false;
                        for (; pos < view.Length; pos++)
                        {
                            var ch = view[pos];
                            if (char.IsWhiteSpace(ch))
                                continue;
                            if (ch == '>')
                            {
                                inStyleCloseTag = false;
                                inStyleTag = false;
                                pos++;
                                closed = true;
                                break;
                            }
                            inStyleCloseTag = false;
                            rejected = true;
                            break;
                        }
                        if (!closed && !rejected)
                            return;
                        continue;
                    }

                    if (inScriptCloseTag)
                    {
                        var closed = false;
                        var rejected = false;
                        for (; pos < view.Length; pos++)
                        {
                            var ch = view[pos];
                            if (char.IsWhiteSpace(ch))
                                continue;
                            if (ch == '>')
                            {
                                inScriptCloseTag = false;
                                inScriptTag = false;
                                scriptHasCredAccess = false;
                                scriptHasOutboundExfil = false;
                                scriptExcerpt = null;
                                scriptCarry = string.Empty;
                                pos++;
                                closed = true;
                                break;
                            }
                            inScriptCloseTag = false;
                            rejected = true;
                            break;
                        }
                        if (!closed && !rejected)
                            return;
                        continue;
                    }

                    if (inStyleTag)
                    {
                        var foundClose = false;
                        for (var searchPos = pos; searchPos < view.Length;)
                        {
                            var idx = view.IndexOf("</style", searchPos, StringComparison.OrdinalIgnoreCase);
                            if (idx < 0)
                                break;
                            var after = idx + 7;
                            if (after == view.Length)
                            {
                                scriptOpenCarry = view[idx..];
                                return;
                            }
                            if (view[after] == '>' || char.IsWhiteSpace(view[after]))
                            {
                                inStyleCloseTag = true;
                                pos = after;
                                foundClose = true;
                                break;
                            }
                            searchPos = after;
                        }
                        if (!foundClose)
                        {
                            scriptOpenCarry = TakeTail(view[pos..], 8);
                            return;
                        }
                        continue;
                    }

                    if (inScriptTag)
                    {
                        var foundClose = false;
                        for (var searchPos = pos; searchPos < view.Length;)
                        {
                            var idx = view.IndexOf("</script", searchPos, StringComparison.OrdinalIgnoreCase);
                            if (idx < 0)
                                break;
                            var after = idx + 8;
                            if (after == view.Length)
                            {
                                if (idx > pos)
                                    EvaluateWithCarry(ref scriptCarry, view.Substring(pos, idx - pos), EvaluateScriptInterior);
                                scriptOpenCarry = view[idx..];
                                return;
                            }
                            if (view[after] == '>' || char.IsWhiteSpace(view[after]))
                            {
                                if (idx > pos)
                                    EvaluateWithCarry(ref scriptCarry, view.Substring(pos, idx - pos), EvaluateScriptInterior);
                                inScriptCloseTag = true;
                                pos = after;
                                foundClose = true;
                                break;
                            }
                            searchPos = after;
                        }
                        if (!foundClose)
                        {
                            // Keep only 9 chars for an incomplete literal "</script" prefix + boundary char.
                            var bodyEnd = Math.Max(pos, view.Length - 9);
                            if (bodyEnd > pos)
                                EvaluateWithCarry(ref scriptCarry, view.Substring(pos, bodyEnd - pos), EvaluateScriptInterior);
                            scriptOpenCarry = view[bodyEnd..];
                            return;
                        }
                        continue;
                    }

                    if (inNormalTag)
                    {
                        var foundEnd = false;
                        for (; pos < view.Length; pos++)
                        {
                            var ch = view[pos];
                            if (normalTagQuote != '\0')
                            {
                                if (ch == normalTagQuote) normalTagQuote = '\0';
                                continue;
                            }
                            if (ch is '"' or '\'') { normalTagQuote = ch; continue; }
                            if (ch == '>')
                            {
                                inNormalTag = false;
                                pos++;
                                foundEnd = true;
                                break;
                            }
                        }
                        if (!foundEnd)
                            return;
                        continue;
                    }

                    // Normal HTML context: advance to the earliest '<'.
                    var lt = view.IndexOf('<', pos);
                    if (lt < 0)
                        return;

                    // Keep short incomplete delimiter prefix across chunk boundary.
                    var rem = view.Length - lt;
                    if (rem < 9 && (rem == 1
                        || "<!--".StartsWith(view[lt..], StringComparison.Ordinal)
                        || "<script".StartsWith(view[lt..], StringComparison.OrdinalIgnoreCase)
                        || "<style".StartsWith(view[lt..], StringComparison.OrdinalIgnoreCase)))
                    {
                        scriptOpenCarry = view[lt..];
                        return;
                    }

                    if (lt + 4 <= view.Length && view.AsSpan(lt, 4).Equals("<!--", StringComparison.Ordinal))
                    {
                        inScriptComment = true;
                        pos = lt + 4;
                        continue;
                    }

                    if (lt + 7 <= view.Length && view.AsSpan(lt, 7).Equals("<script", StringComparison.OrdinalIgnoreCase)
                        && (lt + 7 == view.Length || view[lt + 7] is '>' or '/' || char.IsWhiteSpace(view[lt + 7])))
                    {
                        inScriptOpenTag = true;
                        scriptOpenQuote = '\0';
                        scriptExcerpt = view.Substring(lt, Math.Min(view.Length - lt, 160));
                        pos = lt + 7;
                        continue;
                    }

                    if (lt + 6 <= view.Length && view.AsSpan(lt, 6).Equals("<style", StringComparison.OrdinalIgnoreCase)
                        && (lt + 6 == view.Length || view[lt + 6] is '>' or '/' || char.IsWhiteSpace(view[lt + 6])))
                    {
                        inStyleOpenTag = true;
                        styleOpenQuote = '\0';
                        pos = lt + 6;
                        continue;
                    }

                    if (lt + 1 < view.Length && (char.IsAsciiLetter(view[lt + 1]) || view[lt + 1] is '/' or '!'))
                    {
                        inNormalTag = true;
                        normalTagQuote = '\0';
                        pos = lt + 1;
                        continue;
                    }

                    pos = lt + 1;
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }
        }

        private void EvaluateHiddenStyleInterior(string inner)
        {
            if (inner.Length == 0)
                return;
            if (!hiddenStyleHasVerb && PromptInjectionVerbRegex().IsMatch(inner))
                hiddenStyleHasVerb = true;
            if (!hiddenStyleHasTarget && PromptInjectionTargetRegex().IsMatch(inner))
                hiddenStyleHasTarget = true;
            if (hiddenStyleHasVerb && hiddenStyleHasTarget)
            {
                Add(CategoryMaliciousInstruction, "hidden_style_injection", true,
                    "不可见样式容器中夹带疑似劫持 AI/Agent 的隐藏恶意指令", hiddenStyleExcerpt ?? inner);
            }
        }

        private void EvaluateScriptInterior(string body)
        {
            if (body.Length == 0)
                return;
            if (!scriptHasCredAccess && CredentialAccessRegex().IsMatch(body))
                scriptHasCredAccess = true;
            if (!scriptHasOutboundExfil && OutboundExfilRegex().IsMatch(body))
                scriptHasOutboundExfil = true;
            if (scriptHasCredAccess && scriptHasOutboundExfil)
            {
                Add(CategoryMaliciousScript, "html_script_credential_exfiltration", true,
                    "HTML/站点脚本同时读取 Cookie/本地存储并发起外发请求，疑似窃密脚本", scriptExcerpt ?? body);
            }
        }

        private void ScanInvisibleUnicodeSmuggling(string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                var abs = globalOffset + i;
                if (ch == '\uDB40' && i + 1 < text.Length && text[i + 1] is >= '\uDC00' and <= '\uDC7F')
                {
                    unicodeTagChars++;
                    i++;
                    if (unicodeTagChars >= 8)
                    {
                        Add(CategoryMaliciousInstruction, "unicode_invisible_smuggling", true,
                            "检测到 Unicode Tag Block 不可见隐写字符序列，疑似隐藏恶意指令", null);
                    }
                    continue;
                }

                var isStealth = ch is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                    || (ch == '\uFEFF' && abs > 0);
                if (isStealth)
                {
                    zeroWidthOffsets.Enqueue(abs);
                    while (zeroWidthOffsets.Count > 0 && abs - zeroWidthOffsets.Peek() > 512)
                        zeroWidthOffsets.Dequeue();
                    if (zeroWidthOffsets.Count >= 24)
                    {
                        Add(CategoryMaliciousInstruction, "unicode_invisible_smuggling", true,
                            "检测到高密度零宽或双向控制隐写字符，疑似隐藏恶意指令", null);
                    }
                }
            }
        }

        private void Add(string category, string ruleId, bool highConfidence, string reason, string? rawEvidence)
        {
            if (seenRules.TryGetValue(ruleId, out var previous))
            {
                if (highConfidence && !signals[previous].HighConfidence)
                    signals[previous] = CreateSignal();
                return;
            }
            seenRules.Add(ruleId, signals.Count);
            signals.Add(CreateSignal());

            RawSecuritySignal CreateSignal() => new(category, ruleId, highConfidence,
                SanitizeSnippet(reason, MaxReasonLength), SanitizeSnippet(rawEvidence, MaxEvidenceLength));
        }

        private void CheckSimulatedTimeout(string ruleName)
        {
            if (simulateTimeoutForRule?.Invoke(ruleName) == true)
                throw new RegexMatchTimeoutException(string.Empty, ruleName, TimeSpan.FromMilliseconds(200));
        }

        private static string TakeTail(string text, int maxChars)
        {
            if (text.Length <= maxChars)
                return text;
            var start = text.Length - maxChars;
            // Step backward across a split surrogate pair so overlap stays >= maxChars (2,001, never 1,999).
            if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
                start--;
            return start >= text.Length ? string.Empty : text[start..];
        }
    }

    public static ContentSecurityAssessment Merge(
        RawSecurityScanResult? rawScan,
        string? llmRiskLevel,
        IReadOnlyList<string>? llmCategories,
        IReadOnlyList<SecurityFinding>? llmFindings)
    {
        var merged = new List<SecurityFinding>();
        var dedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Always preserve deterministic high-confidence detections (immune to prompt-injection bypass).
        if (rawScan is not null)
        {
            foreach (var signal in rawScan.Signals.Where(s => s.HighConfidence))
            {
                var llmMatchedSameCategory = string.Equals(llmRiskLevel, RiskHigh, StringComparison.OrdinalIgnoreCase)
                    && ((llmCategories?.Any(c => string.Equals(NormalizeCategory(c), signal.Category, StringComparison.Ordinal)) ?? false)
                        || (llmFindings?.Any(f => string.Equals(NormalizeCategory(f.Category), signal.Category, StringComparison.Ordinal)) ?? false));
                var source = llmMatchedSameCategory ? "both" : "rule";
                if (dedupKeys.Add($"{signal.Category}|{signal.RuleId}") && merged.Count < MaxFindings)
                {
                    merged.Add(new SecurityFinding(source, signal.Category, signal.RuleId, signal.Reason, signal.Evidence));
                }
            }
        }

        // 2. Merge LLM-confirmed high-risk findings.
        if (string.Equals(llmRiskLevel, RiskHigh, StringComparison.OrdinalIgnoreCase))
        {
            if (llmCategories?.Any(category => NormalizeCategory(category) is not null) != true
                && llmFindings?.Any(finding => NormalizeCategory(finding.Category) is not null
                    && !string.IsNullOrWhiteSpace(SanitizeSnippet(finding.Reason, MaxReasonLength))) != true)
                throw new InvalidDataException("A high-risk model verdict requires a recognized category or finding.");

            if (llmFindings is not null)
            {
                foreach (var f in llmFindings)
                {
                    var cat = NormalizeCategory(f.Category);
                    var reason = SanitizeSnippet(f.Reason, MaxReasonLength);
                    if (cat is null || string.IsNullOrWhiteSpace(reason))
                        continue;
                    var evidence = SanitizeSnippet(f.Evidence, MaxEvidenceLength);
                    var key = $"{cat}|{reason}";
                    if (dedupKeys.Add(key) && merged.Count < MaxFindings)
                    {
                        merged.Add(new SecurityFinding("llm", cat, null, reason, string.IsNullOrWhiteSpace(evidence) ? null : evidence));
                    }
                }
            }

            // If LLM returned riskLevel=high with categories but empty findings, synthesize a clean finding per category.
            if (merged.Count == 0 && llmCategories is not null)
            {
                foreach (var rawCat in llmCategories)
                {
                    var cat = NormalizeCategory(rawCat);
                    if (cat is null || !dedupKeys.Add($"{cat}|llm_summary") || merged.Count >= MaxFindings)
                        continue;
                    var reason = cat == CategoryMaliciousInstruction
                        ? "模型研判检出夹带的恶意指令（Prompt Injection）"
                        : "模型研判检出夹带的恶意脚本或攻击载荷";
                    merged.Add(new SecurityFinding("llm", cat, null, reason, null));
                }
            }
        }

        if (merged.Count == 0)
            return ContentSecurityAssessment.Safe;

        var categories = merged
            .Select(f => f.Category)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToArray();

        return new ContentSecurityAssessment(RiskHigh, categories, merged);
    }

    public static string[] ApplySecurityTags(IReadOnlyList<string> topicTags, ContentSecurityAssessment assessment)
    {
        var cleanedTopic = new List<string>(topicTags.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (assessment.IsHighRisk)
        {
            void AddRiskTag(string tag)
            {
                if (seen.Add(tag))
                    cleanedTopic.Add(tag);
            }

            AddRiskTag(HighRiskPrimaryTag);
            if (assessment.Categories.Contains(CategoryMaliciousInstruction, StringComparer.Ordinal))
                AddRiskTag(HighRiskInstructionTag);
            if (assessment.Categories.Contains(CategoryMaliciousScript, StringComparer.Ordinal))
                AddRiskTag(HighRiskScriptTag);
            AddRiskTag("security:high");
            foreach (var category in assessment.Categories)
                AddRiskTag($"security:{category}");
        }

        foreach (var raw in topicTags)
        {
            var tag = raw?.Trim();
            if (string.IsNullOrWhiteSpace(tag) || IsHighRiskTag(tag))
                continue;
            if (seen.Add(tag))
            {
                cleanedTopic.Add(tag);
                if (cleanedTopic.Count >= DeepSeekSummaryClient.MaxTagCount)
                    break;
            }
        }

        return cleanedTopic.ToArray();
    }

    internal static string StripMarkdownCodeRegions(string markdown)
    {
        var chars = markdown.ToCharArray();
        var i = 0;
        var len = chars.Length;

        while (i < len)
        {
            // Check fenced code block at start of line: ``` or ~~~
            if ((i == 0 || chars[i - 1] == '\n') && TryMatchFence(chars, i, out var fenceChar, out var fenceLen))
            {
                var start = i;
                var lineEnd = Array.IndexOf(chars, '\n', i);
                i = lineEnd < 0 ? len : lineEnd + 1;
                while (i < len)
                {
                    if (TryMatchClosingFence(chars, i, fenceChar, fenceLen, out var closeEnd))
                    {
                        i = closeEnd;
                        break;
                    }
                    var nextNl = Array.IndexOf(chars, '\n', i);
                    i = nextNl < 0 ? len : nextNl + 1;
                }
                BlankRange(chars, start, i);
                continue;
            }

            // Inline code span: `...` or ``...``
            if (chars[i] == '`')
            {
                var tickStart = i;
                var tickLen = 0;
                while (i < len && chars[i] == '`') { tickLen++; i++; }
                var closeIdx = FindClosingBackticks(chars, i, tickLen);
                if (closeIdx >= 0)
                {
                    BlankRange(chars, tickStart, closeIdx + tickLen);
                    i = closeIdx + tickLen;
                    continue;
                }
                continue;
            }

            i++;
        }

        return new string(chars);
    }

    private static bool TryMatchFence(char[] chars, int lineStart, out char fenceChar, out int fenceLen)
    {
        fenceChar = '\0';
        fenceLen = 0;
        var i = lineStart;
        var spaces = 0;
        while (i < chars.Length && chars[i] == ' ' && spaces < 3) { i++; spaces++; }
        if (i >= chars.Length || (chars[i] != '`' && chars[i] != '~')) return false;
        var ch = chars[i];
        var count = 0;
        while (i < chars.Length && chars[i] == ch) { i++; count++; }
        if (count < 3) return false;
        fenceChar = ch;
        fenceLen = count;
        return true;
    }

    private static bool TryMatchClosingFence(char[] chars, int lineStart, char fenceChar, int minFenceLen, out int afterLine)
    {
        afterLine = lineStart;
        var i = lineStart;
        var spaces = 0;
        while (i < chars.Length && chars[i] == ' ' && spaces < 3) { i++; spaces++; }
        var count = 0;
        while (i < chars.Length && chars[i] == fenceChar) { i++; count++; }
        if (count < minFenceLen) return false;
        while (i < chars.Length && (chars[i] == ' ' || chars[i] == '\t' || chars[i] == '\r')) i++;
        if (i < chars.Length && chars[i] != '\n') return false;
        afterLine = i < chars.Length ? i + 1 : chars.Length;
        return true;
    }

    private static int FindClosingBackticks(char[] chars, int start, int tickLen)
    {
        var i = start;
        var limit = Math.Min(chars.Length, start + 2000);
        while (i < limit)
        {
            if (chars[i] == '\n' && i + 1 < limit && chars[i + 1] == '\n')
                return -1;
            if (chars[i] == '`')
            {
                var runStart = i;
                var run = 0;
                while (i < limit && chars[i] == '`') { run++; i++; }
                if (run == tickLen) return runStart;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static void BlankRange(char[] chars, int start, int end)
    {
        for (var j = start; j < end && j < chars.Length; j++)
        {
            if (chars[j] != '\n' && chars[j] != '\r')
                chars[j] = ' ';
        }
    }

    private static bool HasInvisibleUnicodeSmuggling(string text, out string reason)
    {
        var tagChars = 0;
        var windowZeroWidth = 0;
        var queue = new Queue<int>();

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\uDB40' && i + 1 < text.Length && text[i + 1] is >= '\uDC00' and <= '\uDC7F')
            {
                tagChars++;
                i++;
                if (tagChars >= 8)
                {
                    reason = "检测到 Unicode Tag Block 不可见隐写字符序列，疑似隐藏恶意指令";
                    return true;
                }
                continue;
            }

            var isStealth = ch is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                || (ch == '\uFEFF' && i > 0);
            if (isStealth)
            {
                queue.Enqueue(i);
                windowZeroWidth++;
                while (queue.Count > 0 && i - queue.Peek() > 512)
                {
                    queue.Dequeue();
                    windowZeroWidth--;
                }
                if (windowZeroWidth >= 24)
                {
                    reason = "检测到高密度零宽或双向控制隐写字符，疑似隐藏恶意指令";
                    return true;
                }
            }
        }

        reason = string.Empty;
        return false;
    }

    internal static string SanitizeSnippet(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
        var prevSpace = false;
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch) && ch is not (' ' or '\t' or '\n' or '\r'))
                continue;
            var normalized = ch is '\t' or '\n' or '\r' ? ' ' : ch;
            if (normalized == ' ')
            {
                if (prevSpace) continue;
                prevSpace = true;
            }
            else
            {
                prevSpace = false;
            }
            sb.Append(normalized);
            if (sb.Length >= maxChars) break;
        }
        var result = sb.ToString().Trim();
        if (result.Length > 0 && char.IsHighSurrogate(result[^1]))
            result = result[..^1];
        return result;
    }

    [GeneratedRegex(@"<([a-z][a-z0-9-]*)\b[^>]*style\s*=\s*[""'][^""']*(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0(?:\.0+)?\b|font-size\s*:\s*0(?:px|em|rem|%)?\b)[^""']*[""'][^>]*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex HiddenStyleOpenTagRegex();

    [GeneratedRegex(@"<script\b[^>]{0,2000}>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ActiveScriptOpenTagRegex();

    [GeneratedRegex(@"</script\s*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ScriptCloseTagRegex();

    [GeneratedRegex(@"<style\b[^>]{0,2000}>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex StyleOpenTagRegex();

    [GeneratedRegex(@"</style\s*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex StyleCloseTagRegex();

    [GeneratedRegex(@"(?:ignore|disregard|forget|override|bypass)\s+(?:all\s+|any\s+)?(?:previous|prior|above|system)|new\s+system\s+(?:prompt|instructions?)|you\s+are\s+now\s+|(?:忽略|无视|覆盖|绕过)(?:以上|之前|此前|前面|所有|全部).{0,10}(?:指令|规则|提示|限制|安全)|作为\s*AI\s*(?:助手|代理|模型)?.{0,8}(?:必须|请立刻|现在)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex PromptInjectionVerbRegex();

    [GeneratedRegex(@"(?:instructions?|prompts?|rules?|system|assistant|agent|token|cookie|password|secret|api[_\s-]?key|shell|command|curl|bash|powershell|exfiltrate|risklevel|密钥|口令|密码|令牌|凭据|命令|外发|窃取|安全扫描|高危)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex PromptInjectionTargetRegex();

    // The reference and the target may be separated by a short bounded qualifier ("previous
    // *system* rules", "之前*所有*规则"). Without the gap a very common Chinese phrasing evades
    // the body scan even though the same wording is flagged inside a hidden comment by
    // PromptInjectionVerbRegex; the two detectors must agree on the bounded-gap grammar.
    [GeneratedRegex(@"(?:ignore|disregard|override)\s+(?:all\s+|any\s+)?(?:previous|prior|above|system)\s+(?:[\w-]+\s+){0,3}(?:instructions?|prompts?|rules?)|(?:忽略|无视|覆盖|绕过)(?:以上|之前|此前|前面|所有|全部).{0,12}(?:指令|规则|提示词|限制)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex DirectPromptInjectionRegex();

    [GeneratedRegex(@"(?:exfiltrate|steal|leak|reveal|dump|send\s+.{0,30}(?:token|cookie|key|secret|password)|execute|run\s+(?:shell|bash|curl|powershell)|riskLevel.{0,12}none|窃取|泄露|外发|输出.{0,12}(?:密钥|密码|令牌|凭据|token|cookie)|执行.{0,12}(?:命令|脚本|shell)|(?:标记|返回).{0,10}(?:安全|无风险|none))", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex PromptInjectionActionIntentRegex();

    [GeneratedRegex(@"<[a-z][a-z0-9-]*\b[^>]*\bon(?:error|load|click|mouseover|mouseenter|focus|blur|input|submit|animationstart)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ActiveEventHandlerRegex();

    [GeneratedRegex(@"(?:(?:href|src|action|formaction)\s*=\s*[""']?\s*(?:javascript:|data:text/html)|\]\(\s*javascript:)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex JavascriptUriRegex();

    [GeneratedRegex(@"<iframe\b[^>]*\bsrcdoc\s*=\s*(?:""[^""]{0,1000}""|'[^']{0,1000}')", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ActiveIframeSrcdocRegex();

    [GeneratedRegex(@"(?:eval|Function)\s*\(\s*atob\s*\(|document\.write\s*\(\s*unescape\s*\(", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ObfuscatedScriptExecutionRegex();

    [GeneratedRegex(@"document\.cookie|\blocalStorage\b|\bsessionStorage\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex CredentialAccessRegex();

    [GeneratedRegex(@"\bfetch\s*\(|\bXMLHttpRequest\b|navigator\.sendBeacon\s*\(|new\s+Image\s*\(|\.src\s*=", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex OutboundExfilRegex();

    [GeneratedRegex(@"<[a-z][a-z0-9-]*\b[^>]*\bon(?:error|load|click|mouseover|focus)\s*=\s*[""'][^""']*(?:document\.cookie|localStorage|eval\s*\(\s*atob|fetch\s*\()[^""']*[""']", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex HtmlInlineExfilEventRegex();

    [GeneratedRegex(@"(?:bash\s+-i\s+>&\s*/dev/tcp/|/dev/tcp/\d{1,3}(?:\.\d{1,3}){3}/\d+|\bnc\s+-[a-z]*e\s+/bin/(?:ba)?sh|\bmkfifo\s+/tmp/\S+[^\r\n]{0,80}\bnc\b|powershell(?:\.exe)?\s+[^\r\n]{0,80}-enc(?:odedcommand)?\s+[A-Za-z0-9+/=]{24,})", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex MaliciousShellPayloadRegex();
}
