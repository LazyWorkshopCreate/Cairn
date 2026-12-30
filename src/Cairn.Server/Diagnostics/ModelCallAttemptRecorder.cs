using System.Data.Common;
using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Diagnostics;

internal sealed class ModelCallStorageException() : InvalidOperationException("Model call logging is temporarily unavailable.");

public sealed class ModelCallAttemptRecorder(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration configuration,
    ILogger<ModelCallAttemptRecorder> logger, IServiceProvider? services = null)
{
    internal async Task<TResult> SendAsync<TResult>(ModelCallContext context, string provider, string? model,
        HttpClient client, HttpRequestMessage request, Func<HttpResponseMessage, ModelCallResponse, Task<TResult>> read,
        CancellationToken callerToken, CancellationToken sendToken, int? inputBytes = null, int? audioDurationMs = null,
        int attemptNo = 1, Vault.SummaryAdmission? admission = null)
    {
        var attempt = NewAttempt(context, provider, model, inputBytes, audioDurationMs, attemptNo);
        await InsertAsync(attempt, sendToken);

        var started = clock.GetTimestamp();
        var metadata = new ModelCallResponse(request.Headers.Authorization?.Parameter);
        string outcome = "failed";
        string? error = "model_invalid_output";
        short? upstreamStatus = null;
        try
        {
            using var response = admission == null
                ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendToken)
                : await admission.SendAsync(client, request, sendToken);
            if (admission?.Managed == true) metadata = new ModelCallResponse(request.Headers.Authorization?.Parameter);
            upstreamStatus = (short)response.StatusCode;
            if ((int)response.StatusCode == 429)
            {
                outcome = "limited";
                error = "upstream_rate_limited";
            }
            else if (!response.IsSuccessStatusCode)
                error = "model_request_rejected";

            var result = await read(response, metadata);
            if (response.IsSuccessStatusCode && metadata.Succeeded)
            {
                outcome = "succeeded";
                error = null;
            }
            return result;
        }
        catch (Vault.SummaryDenied denied) when (!denied.Late)
        {
            outcome = "skipped_before_send";
            error = "model_not_configured";
            attempt.UsageSource = "not_applicable";
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = callerToken.IsCancellationRequested ? "canceled" : "timeout";
            error = outcome == "canceled" ? "model_canceled" : "model_timeout";
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            if (upstreamStatus is null)
            {
                upstreamStatus = ex is HttpRequestException { StatusCode: { } status } ? (short)status : null;
                if (upstreamStatus == 429) outcome = "limited";
                error = outcome == "limited" ? "upstream_rate_limited" : "model_transport_error";
            }
            throw;
        }
        finally
        {
            await FinishAsync(attempt, outcome, error, upstreamStatus, metadata,
                (int)Math.Clamp(clock.GetElapsedTime(started).TotalMilliseconds, 0, int.MaxValue));
        }
    }

    internal async Task SkipAsync(ModelCallContext context, string provider, string? model, string reason,
        CancellationToken ct, int? inputBytes = null, int? audioDurationMs = null)
    {
        var attempt = PolicySkip(context, provider, model, reason, inputBytes, audioDurationMs);
        try
        {
            await InsertAsync(attempt, ct);
        }
        catch (ModelCallStorageException)
        {
            // The policy already prevents a send. Keep its existing fallback behavior.
        }
    }

    internal async Task StageQuotaSkipAsync(CairnDbContext db, ModelCallContext context, string provider,
        string model, CancellationToken ct)
    {
        // The delivery claim holds the source row lock until the policy decision and its log commit together.
        var exists = await db.ModelCallAttempts.AnyAsync(row => row.LogicalCallId == context.LogicalCallId && row.AttemptNo == 1, ct);
        if (!exists) db.ModelCallAttempts.Add(PolicySkip(context, provider, model, "quota_exceeded", null, null));
    }

    private ModelCallAttempt PolicySkip(ModelCallContext context, string provider, string? model, string reason,
        int? inputBytes, int? audioDurationMs)
    {
        if (reason is not ("quota_exceeded" or "circuit_open" or "payload_too_large" or "model_not_configured"))
            throw new ArgumentOutOfRangeException(nameof(reason));
        var attempt = NewAttempt(context, provider, model, inputBytes, audioDurationMs, 1);
        attempt.Outcome = "skipped_before_send";
        attempt.ErrorCode = reason;
        attempt.FinishedAt = attempt.StartedAt;
        attempt.UsageSource = "not_applicable";
        return attempt;
    }

    private ModelCallAttempt NewAttempt(ModelCallContext context, string provider, string? model, int? inputBytes,
        int? audioDurationMs, int attemptNo)
    {
        var now = clock.GetUtcNow();
        return new ModelCallAttempt
        {
            Id = Guid.CreateVersion7(now), LogicalCallId = context.LogicalCallId, AttemptNo = attemptNo,
            StartedAt = now, CallPurpose = context.CallPurpose, Channel = context.Channel, InvocationId = context.InvocationId,
            SourceAppUserId = context.SourceAppUserId, SourceAppNameSnapshot = SafeName(context.SourceAppName),
            AgentUserId = context.AgentUserId, AgentNameSnapshot = SafeName(context.AgentName),
            OnBehalfOfKind = context.OnBehalfOfKind, OnBehalfOfId = context.OnBehalfOfId,
            OnBehalfOfNameSnapshot = SafeName(context.OnBehalfOfName),
            IndexRunId = context.IndexRunId, ParentToolOperationId = context.ParentToolOperationId, ToolRound = context.ToolRound,
            Provider = provider, RequestedModel = ModelCallResponse.SafeModel(model, LegacyKey),
            InputBytes = inputBytes,
            AudioDurationMs = audioDurationMs, TraceId = SafeTrace(context.TraceId),
            UsageSource = "not_reported"
        };
    }

    private async Task InsertAsync(ModelCallAttempt attempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            db.ModelCallAttempts.Add(attempt);
            await db.SaveChangesAsync(deadline.Token);
        }
        catch (DbUpdateException ex) when (attempt.Outcome == "skipped_before_send" && ex.InnerException is
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_model_call_attempts_logical_attempt" })
        {
            // Stable call identity makes the pre-send policy decision idempotent.
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Model call metadata could not be saved before dispatch for {LogicalCallId}.", attempt.LogicalCallId);
            throw new ModelCallStorageException();
        }
    }

    private async Task FinishAsync(ModelCallAttempt attempt, string outcome, string? error, short? upstreamStatus,
        ModelCallResponse metadata, int duration)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var finishedAt = clock.GetUtcNow();
        var finishReason = metadata.FinishReason is "stop" or "length" or "tool_calls" or "content_filter"
            or "function_call" or "insufficient_system_resource" ? metadata.FinishReason : null;
        var hasUsage = metadata.HasUsage;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
            await db.ModelCallAttempts.Where(row => row.Id == attempt.Id && row.Outcome == "running")
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Outcome, outcome)
                    .SetProperty(row => row.FinishedAt, finishedAt)
                    .SetProperty(row => row.DurationMs, duration)
                    .SetProperty(row => row.ErrorCode, error)
                    .SetProperty(row => row.UpstreamStatusCode, upstreamStatus)
                    .SetProperty(row => row.ResponseModel, metadata.Model)
                    .SetProperty(row => row.FinishReason, finishReason)
                    .SetProperty(row => row.SelectedTools, metadata.SelectedTools)
                    .SetProperty(row => row.UsageSource, hasUsage ? "provider_reported" : attempt.UsageSource)
                    .SetProperty(row => row.PromptTokens, hasUsage ? metadata.PromptTokens : null)
                    .SetProperty(row => row.PromptCacheHitTokens, hasUsage ? metadata.PromptCacheHitTokens : null)
                    .SetProperty(row => row.PromptCacheMissTokens, hasUsage ? metadata.PromptCacheMissTokens : null)
                    .SetProperty(row => row.CompletionTokens, hasUsage ? metadata.CompletionTokens : null)
                    .SetProperty(row => row.TotalTokens, hasUsage ? metadata.TotalTokens : null), deadline.Token);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Model call metadata could not be finalized for {AttemptId}.", attempt.Id);
        }
    }

    internal static Task<int> ReapAsync(CairnDbContext db, DateTimeOffset now, CancellationToken ct) =>
        db.ModelCallAttempts.Where(row => row.Outcome == "running" && row.StartedAt < now.AddMinutes(-5))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Outcome, "unknown")
                .SetProperty(row => row.FinishedAt, now)
                .SetProperty(row => row.ErrorCode, "worker_crash_or_lost")
                .SetProperty(row => row.PromptTokens, (int?)null)
                .SetProperty(row => row.PromptCacheHitTokens, (int?)null)
                .SetProperty(row => row.PromptCacheMissTokens, (int?)null)
                .SetProperty(row => row.CompletionTokens, (int?)null)
                .SetProperty(row => row.TotalTokens, (int?)null), ct);

    private string? LegacyKey => services?.GetService<Vault.VaultPolicy>()?.Current.Source is "Disabled" or "VaultManaged"
        ? null : configuration["DeepSeek:ApiKey"]?.Trim();

    private string? SafeName(string? name)
    {
        var providerKey = LegacyKey;
        if (string.IsNullOrWhiteSpace(name) || name.Contains(".invalid", StringComparison.OrdinalIgnoreCase)
            || name.Contains("://", StringComparison.Ordinal) || name.Contains('?') && name.Contains('=')
            || name.Any(char.IsControl) || !string.IsNullOrEmpty(providerKey) && name.Contains(providerKey, StringComparison.Ordinal))
            return null;
        return DiagnosticSanitizer.TruncateChars(DiagnosticSanitizer.SanitizePlainText(name, 800), 200);
    }

    private static string? SafeTrace(string? trace) => trace is { Length: > 0 and <= 100 }
        && trace.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or ':' or '.')
        ? trace : null;
}

internal sealed class ModelCallAttemptReaper(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<ModelCallAttemptReaper> logger, Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var writer = freeze.TryEnter();
            if (writer is null) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
                await ModelCallAttemptRecorder.ReapAsync(db, clock.GetUtcNow(), stoppingToken);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && stoppingToken.IsCancellationRequested))
            {
                logger.LogWarning("Model call recovery will retry on the next interval.");
            }
        }
    }
}
