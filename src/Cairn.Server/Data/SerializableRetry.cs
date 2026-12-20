using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Cairn.Server.Data;

/// <summary>
/// PostgreSQL <see cref="IsolationLevel.Serializable"/> transactions can fail with SQLSTATE 40001
/// (<c>serialization_failure</c>) under concurrent contention; retry cleanly after clearing EF tracking.
/// </summary>
public static class SerializableRetry
{
    private static readonly ConditionalWeakTable<IDbContextTransaction, List<Func<CancellationToken, Task>>> CommitChecks = new();
    private static readonly ConditionalWeakTable<IDbContextTransaction, List<Action>> CommitNotifications = new();
    private static readonly ConditionalWeakTable<IDbContextTransaction, List<Func<CancellationToken, Task>>> RollbackActions = new();
    public const int DefaultMaxAttempts = 4;

    internal static void BeforeCommit(CairnDbContext db, Func<CancellationToken, Task> check)
    {
        var transaction = db.Database.CurrentTransaction ?? throw new InvalidOperationException("A guarded write requires a transaction.");
        CommitChecks.GetOrCreateValue(transaction).Add(check);
    }

    internal static async Task CommitAsync(IDbContextTransaction transaction, CancellationToken ct)
    {
        if (CommitChecks.TryGetValue(transaction, out var checks))
            foreach (var check in checks)
                await check(ct);
        await transaction.CommitAsync(ct);
        if (CommitNotifications.TryGetValue(transaction, out var notifications))
            foreach (var notify in notifications)
                notify();
    }

    internal static void AfterCommit(CairnDbContext db, Action notify)
    {
        var transaction = db.Database.CurrentTransaction ?? throw new InvalidOperationException("A guarded write requires a transaction.");
        CommitNotifications.GetOrCreateValue(transaction).Add(notify);
    }

    internal static void OnRollback(CairnDbContext db, Func<CancellationToken, Task> cleanup)
    {
        var transaction = db.Database.CurrentTransaction ?? throw new InvalidOperationException("A guarded write requires a transaction.");
        RollbackActions.GetOrCreateValue(transaction).Add(cleanup);
    }

    private static async Task RunRollbacksAsync(IDbContextTransaction transaction)
    {
        if (!RollbackActions.TryGetValue(transaction, out var actions)) return;
        RollbackActions.Remove(transaction);
        foreach (var action in actions)
        {
            try { await action(CancellationToken.None); }
            catch (Exception) { }
        }
    }

    public static bool IsSerializationFailure(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }
        or Cairn.Server.AgentInstructions.AgentRuleLockSnapshotStaleException
        || exception.InnerException is not null && IsSerializationFailure(exception.InnerException);

    public static async Task ExecuteAsync(
        CairnDbContext db,
        Func<IDbContextTransaction, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultMaxAttempts)
    {
        await ExecuteAsync<object?>(db, async (transaction, ct) =>
        {
            await action(transaction, ct);
            return null;
        }, cancellationToken, maxAttempts);
    }

    public static async Task<T> ExecuteAsync<T>(
        CairnDbContext db,
        Func<IDbContextTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultMaxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        for (var attempt = 1; ; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
            try
            {
                return await action(transaction, cancellationToken);
            }
            catch (Exception exception)
            {
                await RunRollbacksAsync(transaction);
                if (!IsSerializationFailure(exception) || attempt >= maxAttempts) throw;
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch
                {
                    // PostgreSQL may have already aborted the transaction on SQLSTATE 40001.
                }
                db.ChangeTracker.Clear();
                // Keep spreading retries after exponential backoff reaches its cap.
                var backoffMs = 10 << Math.Min(attempt - 1, 4);
                var delayMs = backoffMs < 100
                    ? backoffMs + Random.Shared.Next(1, 15)
                    : Random.Shared.Next(101, 151);
                await Task.Delay(delayMs, cancellationToken);
            }
        }
    }
}
