using System.Diagnostics;
using System.Text.Json;

namespace Cairn.Server.Diagnostics;

public sealed class ModelCallAttempt
{
    public Guid Id { get; set; }
    public Guid LogicalCallId { get; set; }
    public int AttemptNo { get; set; } = 1;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? DurationMs { get; set; }
    public string Outcome { get; set; } = "running";
    public string CallPurpose { get; set; } = "";
    public string? Channel { get; set; }
    public Guid? SourceAppUserId { get; set; }
    public string? SourceAppNameSnapshot { get; set; }
    public Guid? AgentUserId { get; set; }
    public string? AgentNameSnapshot { get; set; }
    public string? OnBehalfOfKind { get; set; }
    public Guid? OnBehalfOfId { get; set; }
    public string? OnBehalfOfNameSnapshot { get; set; }
    public Guid? InvocationId { get; set; }
    public Guid? IndexRunId { get; set; }
    public Guid? ParentToolOperationId { get; set; }
    public short? ToolRound { get; set; }
    public string Provider { get; set; } = "";
    public string? RequestedModel { get; set; }
    public string? ResponseModel { get; set; }
    public int? PromptTokens { get; set; }
    public int? PromptCacheHitTokens { get; set; }
    public int? PromptCacheMissTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public string UsageSource { get; set; } = "not_reported";
    public int? InputBytes { get; set; }
    public int? AudioDurationMs { get; set; }
    public string[]? SelectedTools { get; set; }
    public string? FinishReason { get; set; }
    public short? UpstreamStatusCode { get; set; }
    public string? ErrorCode { get; set; }
    public string? TraceId { get; set; }
}

internal sealed record ModelCallContext(string CallPurpose, string? Channel = null, Guid? InvocationId = null)
{
    public Guid LogicalCallId { get; init; } = Guid.CreateVersion7();
    public Guid? SourceAppUserId { get; init; }
    public string? SourceAppName { get; init; }
    public Guid? AgentUserId { get; init; }
    public string? AgentName { get; init; }
    public string? OnBehalfOfKind { get; init; }
    public Guid? OnBehalfOfId { get; init; }
    public string? OnBehalfOfName { get; init; }
    public Guid? IndexRunId { get; init; }
    public Guid? ParentToolOperationId { get; init; }
    public short? ToolRound { get; init; }
    public string? TraceId { get; init; } = Activity.Current?.TraceId.ToString();

    public ModelCallContext NextCall(string purpose) => this with
    {
        CallPurpose = purpose, LogicalCallId = Guid.CreateVersion7()
    };

    internal static ModelCallContext ForIndexRun(Guid runId) => new("index_summary_scan", "worker")
    {
        IndexRunId = runId, OnBehalfOfKind = "system_index", TraceId = runId.ToString("N")
    };
}

internal sealed class ModelCallResponse(string? providerKey)
{
    public string? Model { get; private set; }
    public int? PromptTokens { get; private set; }
    public int? PromptCacheHitTokens { get; private set; }
    public int? PromptCacheMissTokens { get; private set; }
    public int? CompletionTokens { get; private set; }
    public int? TotalTokens { get; private set; }
    public string? FinishReason { get; set; }
    public string[]? SelectedTools { get; set; }
    public bool Succeeded { get; set; }
    public bool HasUsage => PromptTokens is not null || PromptCacheHitTokens is not null
        || PromptCacheMissTokens is not null || CompletionTokens is not null || TotalTokens is not null;

    public void Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        Model = root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
            ? SafeModel(model.GetString(), providerKey) : null;
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
        PromptTokens = Token(usage, "prompt_tokens");
        CompletionTokens = Token(usage, "completion_tokens");
        TotalTokens = Token(usage, "total_tokens");
        PromptCacheHitTokens = Token(usage, "prompt_cache_hit_tokens");
        if (PromptCacheHitTokens is null && usage.TryGetProperty("prompt_tokens_details", out var details)
            && details.ValueKind == JsonValueKind.Object)
            PromptCacheHitTokens = Token(details, "cached_tokens");
        PromptCacheMissTokens = Token(usage, "prompt_cache_miss_tokens");
    }

    internal static string? SafeModel(string? value, string? providerKey) => value is { Length: > 0 and <= 120 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':')
        && (string.IsNullOrEmpty(providerKey) || !value.Contains(providerKey, StringComparison.Ordinal))
        ? value : null;

    private static int? Token(JsonElement usage, string property) =>
        usage.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number) && number >= 0 ? number : null;
}

internal static class ModelCallLogView
{
    internal static object From(ModelCallAttempt row) => new
    {
        row.Id, row.LogicalCallId, row.AttemptNo, row.StartedAt, row.FinishedAt, row.DurationMs, row.Outcome,
        row.CallPurpose, row.Channel, row.SourceAppUserId, row.SourceAppNameSnapshot, row.AgentUserId, row.AgentNameSnapshot,
        row.OnBehalfOfKind, row.OnBehalfOfId, row.OnBehalfOfNameSnapshot, row.InvocationId, row.IndexRunId,
        row.ParentToolOperationId, row.ToolRound, row.Provider, row.RequestedModel, row.ResponseModel, row.PromptTokens,
        row.PromptCacheHitTokens, row.PromptCacheMissTokens, row.CompletionTokens, row.TotalTokens, row.UsageSource,
        row.InputBytes, row.AudioDurationMs, row.SelectedTools, row.FinishReason, row.UpstreamStatusCode, row.ErrorCode, row.TraceId
    };
}
