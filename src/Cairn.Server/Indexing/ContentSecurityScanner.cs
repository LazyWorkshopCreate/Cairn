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

    public static RawSecurityScanResult ScanRaw(string? rawSource, FileNodeKind kind, bool isSite = false)
    {
        if (string.IsNullOrWhiteSpace(rawSource))
            return RawSecurityScanResult.Empty;

        var nonCode = kind == FileNodeKind.Markdown ? StripMarkdownCodeRegions(rawSource) : rawSource;
        var complete = true;
        var signals = new List<RawSecuritySignal>();
        var seenRules = new Dictionary<string, int>(StringComparer.Ordinal);

        void Add(string category, string ruleId, bool highConfidence, string reason, string? rawEvidence)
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

        // --- 1. Malicious instructions (Prompt Injection / Hidden directives) ---
        try
        {
            foreach (Match m in HtmlCommentRegex().Matches(rawSource))
            {
                var body = m.Groups[1].Value;
                if (PromptInjectionVerbRegex().IsMatch(body) && PromptInjectionTargetRegex().IsMatch(body))
                {
                    Add(CategoryMaliciousInstruction, "hidden_html_comment_injection", true,
                        "HTML 注释中夹带疑似劫持 AI/Agent 的隐藏恶意指令", m.Value);
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException) { complete = false; }

        try
        {
            foreach (Match m in HiddenStyleBlockRegex().Matches(rawSource))
            {
                var inner = m.Groups[1].Value;
                if (PromptInjectionVerbRegex().IsMatch(inner) && PromptInjectionTargetRegex().IsMatch(inner))
                {
                    Add(CategoryMaliciousInstruction, "hidden_style_injection", true,
                        "不可见样式容器中夹带疑似劫持 AI/Agent 的隐藏恶意指令", m.Value);
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException) { complete = false; }

        if (HasInvisibleUnicodeSmuggling(rawSource, out var smugglingReason))
        {
            Add(CategoryMaliciousInstruction, "unicode_invisible_smuggling", true, smugglingReason, null);
        }

        try
        {
            foreach (Match directMatch in DirectPromptInjectionRegex().Matches(nonCode))
            {
                var windowStart = Math.Max(0, directMatch.Index - 80);
                var windowLen = Math.Min(nonCode.Length - windowStart, directMatch.Length + 240);
                var window = nonCode.Substring(windowStart, windowLen);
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

        // --- 2. Malicious scripts / exploit payloads ---
        if (kind == FileNodeKind.Markdown && !isSite)
        {
            try
            {
                var scriptMatch = ActiveScriptTagRegex().Match(nonCode);
                if (scriptMatch.Success)
                {
                    Add(CategoryMaliciousScript, "markdown_active_script_tag", true,
                        "Markdown 正文（代码块之外）夹带活跃 <script> 脚本标签", scriptMatch.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            try
            {
                var evtMatch = ActiveEventHandlerRegex().Match(nonCode);
                if (evtMatch.Success)
                {
                    Add(CategoryMaliciousScript, "markdown_active_event_handler", true,
                        "Markdown 正文（代码块之外）夹带 HTML 内联脚本事件处理器（如 onerror/onload）", evtMatch.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            try
            {
                var jsUriMatch = JavascriptUriRegex().Match(nonCode);
                if (jsUriMatch.Success)
                {
                    Add(CategoryMaliciousScript, "markdown_javascript_uri", true,
                        "Markdown 正文（代码块之外）夹带 javascript:/data:text/html 伪协议脚本载荷", jsUriMatch.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            try
            {
                foreach (Match iframeMatch in ActiveIframeSrcdocRegex().Matches(nonCode))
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
            // HTML documents & static sites may legitimately use normal JS; flag obfuscation or credential exfiltration.
            try
            {
                var obfMatch = ObfuscatedScriptExecutionRegex().Match(rawSource);
                if (obfMatch.Success)
                {
                    Add(CategoryMaliciousScript, "html_obfuscated_script_execution", true,
                        "HTML/站点源码包含高危混淆执行载荷（如 eval(atob(...)) / Function(atob(...))）", obfMatch.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            try
            {
                foreach (Match sm in ActiveScriptBlockRegex().Matches(rawSource))
                {
                    var body = sm.Groups[1].Value;
                    if (CredentialAccessRegex().IsMatch(body) && OutboundExfilRegex().IsMatch(body))
                    {
                        Add(CategoryMaliciousScript, "html_script_credential_exfiltration", true,
                            "HTML/站点脚本同时读取 Cookie/本地存储并发起外发请求，疑似窃密脚本", sm.Value);
                        break;
                    }
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }

            try
            {
                var evtExfil = HtmlInlineExfilEventRegex().Match(rawSource);
                if (evtExfil.Success)
                {
                    Add(CategoryMaliciousScript, "html_event_handler_exfiltration", true,
                        "HTML 内联事件处理器夹带凭据访问或混淆执行脚本", evtExfil.Value);
                }
            }
            catch (RegexMatchTimeoutException) { complete = false; }
        }

        // Reverse shell / encoded PowerShell payloads outside code fences (or in HTML)
        try
        {
            var shellMatch = MaliciousShellPayloadRegex().Match(nonCode);
            if (shellMatch.Success)
            {
                Add(CategoryMaliciousScript, "malicious_shell_payload", true,
                    "正文中夹带反弹 Shell 或编码 PowerShell 恶意执行载荷", shellMatch.Value);
            }
        }
        catch (RegexMatchTimeoutException) { complete = false; }

        return new RawSecurityScanResult(signals, complete);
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

    [GeneratedRegex(@"<!--([\s\S]*?)-->", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<[a-z][a-z0-9-]*\b[^>]*style\s*=\s*[""'][^""']*(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0(?:\.0+)?\b|font-size\s*:\s*0(?:px|em|rem|%)?\b)[^""']*[""'][^>]*>([\s\S]{1,1500}?)</[a-z][a-z0-9-]*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex HiddenStyleBlockRegex();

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

    [GeneratedRegex(@"<script\b[^>]*>(?:[\s\S]{0,4000}?)</script>|<script\b[^>]*\bsrc\s*=", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ActiveScriptTagRegex();

    [GeneratedRegex(@"<script\b[^>]*>([\s\S]{0,8000}?)</script>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex ActiveScriptBlockRegex();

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
