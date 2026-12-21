using Cairn.Server.Diagnostics;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Data;

public sealed partial class CairnDbContext
{
    public DbSet<DiagnosticLog> DiagnosticLogs => Set<DiagnosticLog>();
    public DbSet<ModelCallAttempt> ModelCallAttempts => Set<ModelCallAttempt>();
    public DbSet<LogRetentionPolicy> LogRetentionPolicies => Set<LogRetentionPolicy>();
    public DbSet<LogArchiveBatch> LogArchiveBatches => Set<LogArchiveBatch>();
    public DbSet<LogArchiveRunState> LogArchiveRunStates => Set<LogArchiveRunState>();

    private static void ConfigureDiagnosticsAndArchiving(ModelBuilder model)
    {
        ConfigureModelCallAttempts(model);
        var diag = model.Entity<DiagnosticLog>();
        diag.ToTable("diagnostic_logs", t =>
        {
            t.HasCheckConstraint("ck_diagnostic_logs_severity", "\"Severity\" IN ('warning', 'error')");
            t.HasCheckConstraint("ck_diagnostic_logs_channel", "\"SourceChannel\" IN ('cli', 'mcp', 'desktop', 'web', 'worker', 'anonymous')");
        });
        diag.HasKey(x => x.Id);
        diag.Property(x => x.Severity).HasMaxLength(16).IsRequired();
        diag.Property(x => x.SourceChannel).HasMaxLength(24).IsRequired();
        diag.Property(x => x.ClientCommand).HasMaxLength(160);
        diag.Property(x => x.ClientVersion).HasMaxLength(64);
        diag.Property(x => x.AuthMethod).HasMaxLength(16).IsRequired();
        diag.Property(x => x.ClientId).HasMaxLength(256);
        diag.Property(x => x.RemoteIp).HasMaxLength(64);
        diag.Property(x => x.TraceId).HasMaxLength(100).IsRequired();
        diag.Property(x => x.ClientRequestId).HasMaxLength(100);
        diag.Property(x => x.HttpMethod).HasMaxLength(12).IsRequired();
        diag.Property(x => x.Path).HasMaxLength(1000).IsRequired();
        diag.Property(x => x.QueryString).HasMaxLength(1000);
        diag.Property(x => x.ErrorCode).HasMaxLength(100);
        diag.Property(x => x.ErrorMessage).HasMaxLength(1000);
        diag.Property(x => x.RequestHeadersJson).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        diag.Property(x => x.RequestBodyExcerpt).HasColumnType("text");
        diag.Property(x => x.ResponseBodyExcerpt).HasColumnType("text");
        diag.Property(x => x.ExceptionType).HasMaxLength(200);
        diag.Property(x => x.ExceptionStackExcerpt).HasColumnType("text");
        diag.HasIndex(x => new { x.OccurredAt, x.Id }, "ix_diagnostic_logs_occurred_id");
        diag.HasIndex(x => new { x.SourceChannel, x.OccurredAt }, "ix_diagnostic_logs_channel_occurred");
        diag.HasIndex(x => new { x.StatusCode, x.OccurredAt }, "ix_diagnostic_logs_status_occurred");
        diag.HasIndex(x => new { x.ErrorCode, x.OccurredAt }, "ix_diagnostic_logs_error_occurred")
            .HasFilter("\"ErrorCode\" IS NOT NULL");
        diag.HasIndex(x => x.TraceId, "ix_diagnostic_logs_trace_id");

        var policy = model.Entity<LogRetentionPolicy>();
        policy.ToTable("log_retention_policies", t =>
        {
            t.HasCheckConstraint("ck_log_retention_stream", "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
            t.HasCheckConstraint("ck_log_retention_hot_days", "\"HotRetentionDays\" BETWEEN 1 AND 3650");
            t.HasCheckConstraint("ck_log_retention_archive_days", "\"ArchiveRetentionDays\" BETWEEN 7 AND 3650");
            t.HasCheckConstraint("ck_log_retention_hour", "\"ScheduleHourShanghai\" BETWEEN 0 AND 23");
            t.HasCheckConstraint("ck_log_retention_file_mb", "\"MaxActiveLogFileMb\" BETWEEN 1 AND 512");
        });
        policy.HasKey(x => x.Stream);
        policy.Property(x => x.Stream).HasMaxLength(32).IsRequired();
        policy.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.SetNull);

        var batch = model.Entity<LogArchiveBatch>();
        batch.ToTable("log_archive_batches", t =>
        {
            t.HasCheckConstraint("ck_log_archive_stream", "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
            t.HasCheckConstraint("ck_log_archive_trigger", "\"TriggerKind\" IN ('scheduled', 'manual')");
            t.HasCheckConstraint("ck_log_archive_status", "\"Status\" IN ('archived', 'expired', 'failed')");
        });
        batch.HasKey(x => x.Id);
        batch.Property(x => x.Stream).HasMaxLength(32).IsRequired();
        batch.Property(x => x.TriggerKind).HasMaxLength(16).IsRequired();
        batch.Property(x => x.Status).HasMaxLength(16).IsRequired();
        batch.Property(x => x.Sha256).HasColumnType("char(64)");
        batch.Property(x => x.RelativePath).HasMaxLength(400);
        batch.Property(x => x.ErrorMessage).HasMaxLength(1000);
        batch.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.TriggeredByUserId).OnDelete(DeleteBehavior.SetNull);
        batch.HasIndex(x => new { x.Stream, x.StartedAt, x.Id }, "ix_log_archive_batches_stream_started")
            .IsDescending(false, true, true);
        batch.HasIndex(x => new { x.Status, x.CompletedAt }, "ix_log_archive_batches_status_completed");

        var runState = model.Entity<LogArchiveRunState>();
        runState.ToTable("log_archive_run_states", t =>
        {
            t.HasCheckConstraint("ck_log_archive_run_state_stream",
                "\"Stream\" IN ('audit_events', 'index_runs', 'diagnostic_logs', 'model_call_attempts')");
            t.HasCheckConstraint("ck_log_archive_run_state_state",
                "\"State\" IN ('running', 'completed', 'partial', 'failed')");
        });
        runState.HasKey(x => new { x.Stream, x.ScheduledDate });
        runState.Property(x => x.Stream).HasMaxLength(32).IsRequired();
        runState.Property(x => x.State).HasMaxLength(16).IsRequired();
        runState.Property(x => x.LastError).HasMaxLength(1000);
    }

    private static void ConfigureModelCallAttempts(ModelBuilder model)
    {
        var attempt = model.Entity<ModelCallAttempt>();
        attempt.ToTable("model_call_attempts", table =>
        {
            table.HasCheckConstraint("ck_model_call_attempts_attempt", """ "AttemptNo" > 0 """);
            table.HasCheckConstraint("ck_model_call_attempts_finished", """
                ("Outcome" = 'running' AND "FinishedAt" IS NULL) OR ("Outcome" <> 'running' AND "FinishedAt" IS NOT NULL)
                """);
            table.HasCheckConstraint("ck_model_call_attempts_outcome", """
                "Outcome" IN ('running','succeeded','failed','limited','timeout','canceled','unknown','skipped_before_send')
                """);
            table.HasCheckConstraint("ck_model_call_attempts_purpose", """
                "CallPurpose" IN ('index_summary_scan')
                """);
            table.HasCheckConstraint("ck_model_call_attempts_channel", """
                "Channel" IN ('worker')
                """);
            table.HasCheckConstraint("ck_model_call_attempts_usage_source", """
                "UsageSource" IN ('provider_reported','not_reported','audio_bytes_only','not_applicable')
                """);
            table.HasCheckConstraint("ck_model_call_attempts_nonnegative", """
                "DurationMs" >= 0 AND "PromptTokens" >= 0 AND "PromptCacheHitTokens" >= 0 AND "PromptCacheMissTokens" >= 0
                AND "CompletionTokens" >= 0 AND "TotalTokens" >= 0 AND "InputBytes" >= 0 AND "AudioDurationMs" >= 0
                """);
        });
        attempt.HasKey(x => x.Id);
        attempt.Property(x => x.AttemptNo).HasDefaultValue(1);
        attempt.Property(x => x.Outcome).HasMaxLength(24);
        attempt.Property(x => x.CallPurpose).HasMaxLength(32);
        attempt.Property(x => x.Channel).HasMaxLength(32);
        attempt.Property(x => x.SourceAppNameSnapshot).HasMaxLength(200);
        attempt.Property(x => x.AgentNameSnapshot).HasMaxLength(200);
        attempt.Property(x => x.OnBehalfOfKind).HasMaxLength(32);
        attempt.Property(x => x.OnBehalfOfNameSnapshot).HasMaxLength(200);
        attempt.Property(x => x.Provider).HasMaxLength(40);
        attempt.Property(x => x.RequestedModel).HasMaxLength(120);
        attempt.Property(x => x.ResponseModel).HasMaxLength(120);
        attempt.Property(x => x.UsageSource).HasMaxLength(24);
        attempt.Property(x => x.FinishReason).HasMaxLength(32);
        attempt.Property(x => x.ErrorCode).HasMaxLength(80);
        attempt.Property(x => x.TraceId).HasMaxLength(100);
        attempt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.SourceAppUserId).OnDelete(DeleteBehavior.SetNull);
        attempt.HasOne<LocalOwner>().WithMany().HasForeignKey(x => x.AgentUserId).OnDelete(DeleteBehavior.SetNull);
        attempt.HasOne<IndexRun>().WithMany().HasForeignKey(x => x.IndexRunId).OnDelete(DeleteBehavior.SetNull);
        attempt.HasIndex(x => new { x.LogicalCallId, x.AttemptNo }).IsUnique()
            .HasDatabaseName("ux_model_call_attempts_logical_attempt");
        attempt.HasIndex(x => new { x.StartedAt, x.Id }).IsDescending()
            .HasDatabaseName("ix_model_call_attempts_started_id");
        attempt.HasIndex(x => new { x.CallPurpose, x.Outcome, x.StartedAt }).IsDescending(false, false, true)
            .HasDatabaseName("ix_model_call_attempts_purpose_outcome_started");
        attempt.HasIndex(x => new { x.AgentUserId, x.StartedAt }).IsDescending(false, true)
            .HasDatabaseName("ix_model_call_attempts_agent_started");
        attempt.HasIndex(x => new { x.SourceAppUserId, x.StartedAt }).IsDescending(false, true)
            .HasDatabaseName("ix_model_call_attempts_source_started");
        attempt.HasIndex(x => x.InvocationId).HasDatabaseName("ix_model_call_attempts_invocation");
        attempt.HasIndex(x => x.IndexRunId).HasDatabaseName("ix_model_call_attempts_index_run");
        attempt.HasIndex(x => x.TraceId).HasDatabaseName("ix_model_call_attempts_trace");
    }
}
