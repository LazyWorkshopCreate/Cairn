namespace Cairn.Server.Indexing;

public sealed class DeepSeekRateDeferredException(TimeSpan retryAfter)
    : Exception($"DeepSeek call deferred by rate gate for {retryAfter.TotalSeconds:F1}s.")
{
    public TimeSpan RetryAfter { get; } = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(1);
}

/// <summary>
/// Process-wide token-bucket rate limiter and HTTP 429 global cooldown circuit breaker for DeepSeek Slow Lane calls.
/// </summary>
public sealed class DeepSeekRateGate
{
    public const int DefaultRequestsPerMinute = 60;
    public const int DefaultBurstCapacity = 10;
    private const double MaxRetryAfterSeconds = 300;

    internal static readonly TimeSpan[] CooldownSchedule =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120)
    ];

    private readonly object sync = new();
    private readonly TimeProvider clock;
    private readonly double tokensPerSecond;
    private readonly double burstCapacity;
    private double tokens;
    private DateTimeOffset lastRefillAt;
    private DateTimeOffset? cooldownUntil;
    private int consecutiveRateLimits;

    [ActivatorUtilitiesConstructor]
    public DeepSeekRateGate(IConfiguration configuration, TimeProvider clock)
        : this(
            ResolveRequestsPerMinute(configuration),
            ResolveBurstCapacity(configuration),
            clock)
    {
    }

    internal DeepSeekRateGate(int requestsPerMinute, int burstCapacity, TimeProvider clock)
    {
        this.clock = clock;
        var rpm = Math.Clamp(requestsPerMinute, 1, 600);
        tokensPerSecond = rpm / 60.0;
        this.burstCapacity = Math.Clamp(burstCapacity, 1, rpm);
        tokens = this.burstCapacity;
        lastRefillAt = clock.GetUtcNow();
    }

    internal static int ResolveRequestsPerMinute(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("Indexing:DeepSeek:RequestsPerMinute", DefaultRequestsPerMinute), 1, 600);

    internal static int ResolveBurstCapacity(IConfiguration configuration)
    {
        var rpm = ResolveRequestsPerMinute(configuration);
        var defaultBurst = Math.Min(DefaultBurstCapacity, rpm);
        return Math.Clamp(configuration.GetValue("Indexing:DeepSeek:BurstCapacity", defaultBurst), 1, rpm);
    }

    public int ConsecutiveRateLimits
    {
        get { lock (sync) return consecutiveRateLimits; }
    }

    public DateTimeOffset? CooldownUntil
    {
        get
        {
            var now = clock.GetUtcNow();
            lock (sync)
                return cooldownUntil is { } until && until > now ? until : null;
        }
    }

    public TimeSpan? GetCooldownRemaining()
    {
        var now = clock.GetUtcNow();
        lock (sync)
        {
            if (cooldownUntil is { } until && until > now)
                return until - now;
            return null;
        }
    }

    public bool TryAcquire(out TimeSpan delay)
    {
        var now = clock.GetUtcNow();
        lock (sync)
        {
            if (cooldownUntil is { } until && until > now)
            {
                delay = until - now;
                return false;
            }

            RefillLocked(now);
            if (tokens >= 1.0)
            {
                tokens -= 1.0;
                delay = TimeSpan.Zero;
                return true;
            }

            var deficit = 1.0 - tokens;
            var waitSeconds = Math.Max(0.01, deficit / tokensPerSecond);
            delay = TimeSpan.FromSeconds(waitSeconds);
            return false;
        }
    }

    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquire(out var delay))
                return;
            await Task.Delay(delay, clock, cancellationToken);
        }
    }

    public TimeSpan RecordRateLimited(TimeSpan? retryAfter = null)
    {
        var now = clock.GetUtcNow();
        lock (sync)
        {
            consecutiveRateLimits++;
            var stepIndex = Math.Min(consecutiveRateLimits - 1, CooldownSchedule.Length - 1);
            var cooldown = CooldownSchedule[stepIndex];
            if (retryAfter is { } hint && hint > cooldown)
                cooldown = TimeSpan.FromSeconds(Math.Min(hint.TotalSeconds, MaxRetryAfterSeconds));

            var target = now.Add(cooldown);
            if (cooldownUntil is null || target > cooldownUntil.Value)
                cooldownUntil = target;

            tokens = 0;
            lastRefillAt = now;
            return cooldownUntil.Value - now;
        }
    }

    public void RecordSuccess()
    {
        lock (sync)
        {
            consecutiveRateLimits = 0;
            if (cooldownUntil is { } until && until <= clock.GetUtcNow())
                cooldownUntil = null;
        }
    }

    private void RefillLocked(DateTimeOffset now)
    {
        if (now <= lastRefillAt)
            return;

        var elapsedSeconds = (now - lastRefillAt).TotalSeconds;
        tokens = Math.Min(burstCapacity, tokens + elapsedSeconds * tokensPerSecond);
        lastRefillAt = now;
    }
}
