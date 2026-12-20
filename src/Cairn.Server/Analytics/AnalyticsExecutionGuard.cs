using System.Threading.RateLimiting;

namespace Cairn.Server.Analytics;

public sealed class AnalyticsExecutionException(int statusCode, string error) : Exception(error)
{
    public int StatusCode { get; } = statusCode;
    public string Error { get; } = error;
}

public sealed class AnalyticsExecutionGuard(TimeProvider clock) : IDisposable
{
    public static readonly TimeSpan ReportBudget = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DashboardBudget = TimeSpan.FromSeconds(12);

    private readonly PartitionedRateLimiter<Guid> _users = PartitionedRateLimiter.Create<Guid, Guid>(userId =>
        RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    private readonly SemaphoreSlim _slots = new(16, 16);

    public async Task<T> ExecuteAsync<T>(Guid userId, TimeSpan budget,
        Func<CancellationToken, Task<T>> execute, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = _users.AttemptAcquire(userId);
        if (!lease.IsAcquired)
            throw new AnalyticsExecutionException(StatusCodes.Status429TooManyRequests, "rate_limited");
        if (!_slots.Wait(0))
            throw new AnalyticsExecutionException(StatusCodes.Status503ServiceUnavailable, "analytics_busy");

        try
        {
            using var timeout = new CancellationTokenSource(budget, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                var result = await execute(linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new AnalyticsExecutionException(StatusCodes.Status503ServiceUnavailable, "analytics_timeout");
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose()
    {
        _users.Dispose();
        _slots.Dispose();
    }
}
