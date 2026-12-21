using Cairn.Server.Hosting;

namespace Cairn.Server.Indexing;

/// <summary>
/// Shared bounded-concurrency execution loop for Fast/Slow Lane indexing workers.
/// Every claim and execution slot is guarded by <see cref="WriteFreeze.TryEnter"/> so backup/restore
/// write freezes experience zero background write contention.
/// </summary>
internal static class ConcurrentWorkerLoop
{
    internal static readonly TimeSpan DefaultFallbackPollDelay = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync<TWork>(
        string workerName,
        IndexWakeupLane wakeupLane,
        int configuredMaxConcurrency,
        int minConcurrency,
        int maxAllowedConcurrency,
        TimeSpan fallbackPollDelay,
        IServiceScopeFactory scopes,
        LocalIndexWakeupBus wakeupBus,
        WriteFreeze freeze,
        ILogger logger,
        TimeProvider clock,
        Func<IServiceProvider, CancellationToken, Task<TWork?>> tryClaimAsync,
        Func<IServiceProvider, TWork, CancellationToken, Task> executeClaimedAsync,
        Func<TimeSpan?>? getCooldownDelay,
        CancellationToken stoppingToken)
        where TWork : class
    {
        await Task.Yield();
        var effectiveMax = Math.Clamp(configuredMaxConcurrency, minConcurrency, maxAllowedConcurrency);
        var inFlight = new List<Task>(effectiveMax);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                inFlight.RemoveAll(static task => task.IsCompleted);

                if (inFlight.Count >= effectiveMax)
                {
                    try
                    {
                        await WaitForAnyInFlightAsync(inFlight, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    continue;
                }

                if (getCooldownDelay?.Invoke() is { } cooldown && cooldown > TimeSpan.Zero)
                {
                    var wait = cooldown < fallbackPollDelay ? cooldown : fallbackPollDelay;
                    try
                    {
                        await Task.Delay(wait, clock, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    continue;
                }

                TWork? work = null;
                AsyncServiceScope? claimedScope = null;
                using (var claimLease = freeze.TryEnter())
                {
                    if (claimLease is null)
                    {
                        try
                        {
                            await WaitForSignalAsync(wakeupBus, wakeupLane, fallbackPollDelay,
                                inFlight, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            break;
                        }
                        continue;
                    }

                    try
                    {
                        claimedScope = scopes.CreateAsyncScope();
                        work = await tryClaimAsync(claimedScope.Value.ServiceProvider, stoppingToken);
                        if (work is not null)
                        {
                            var ownedScope = claimedScope.Value;
                            claimedScope = null;
                            inFlight.Add(RunClaimedAsync(workerName, ownedScope, work, freeze,
                                executeClaimedAsync, logger, stoppingToken));
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(exception, "{WorkerName} claim cycle failed", workerName);
                    }
                    finally
                    {
                        if (claimedScope is { } unused)
                        {
                            try
                            {
                                await unused.DisposeAsync();
                            }
                            catch (Exception disposeException)
                            {
                                logger.LogError(disposeException, "{WorkerName} scope disposal failed after claim", workerName);
                            }
                        }
                    }
                }

                try
                {
                    await WaitForSignalAsync(wakeupBus, wakeupLane, fallbackPollDelay,
                        inFlight, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            if (inFlight.Count > 0)
                await Task.WhenAll(inFlight);
        }
    }

    internal static async Task<bool> RunOnceAsync<TWork>(
        IServiceScopeFactory scopes,
        WriteFreeze freeze,
        Func<IServiceProvider, CancellationToken, Task<TWork?>> tryClaimAsync,
        Func<IServiceProvider, TWork, CancellationToken, Task> executeClaimedAsync,
        CancellationToken cancellationToken)
        where TWork : class
    {
        TWork? work;
        await using (var claimScope = scopes.CreateAsyncScope())
        {
            using (var claimLease = freeze.TryEnter())
            {
                if (claimLease is null)
                    return false;
                work = await tryClaimAsync(claimScope.ServiceProvider, cancellationToken);
                if (work is null)
                    return false;
            }

            using (var execLease = freeze.TryEnter())
            {
                if (execLease is null)
                    return false;
                await executeClaimedAsync(claimScope.ServiceProvider, work, cancellationToken);
                return true;
            }
        }
    }

    private static async Task RunClaimedAsync<TWork>(
        string workerName,
        AsyncServiceScope ownedScope,
        TWork work,
        WriteFreeze freeze,
        Func<IServiceProvider, TWork, CancellationToken, Task> executeClaimedAsync,
        ILogger logger,
        CancellationToken stoppingToken)
        where TWork : class
    {
        try
        {
            using var execLease = freeze.TryEnter();
            if (execLease is null)
                return;
            await executeClaimedAsync(ownedScope.ServiceProvider, work, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "{WorkerName} work item failed", workerName);
        }
        finally
        {
            try
            {
                await ownedScope.DisposeAsync();
            }
            catch (Exception disposeException)
            {
                logger.LogError(disposeException, "{WorkerName} scope disposal failed", workerName);
            }
        }
    }

    private static async Task WaitForAnyInFlightAsync(List<Task> inFlight, CancellationToken stoppingToken)
    {
        var completed = await Task.WhenAny(inFlight).WaitAsync(stoppingToken);
        inFlight.RemoveAll(static task => task.IsCompleted);
        _ = completed;
    }

    private static async Task WaitForSignalAsync(
        LocalIndexWakeupBus wakeupBus,
        IndexWakeupLane wakeupLane,
        TimeSpan fallbackPollDelay,
        List<Task> inFlight,
        CancellationToken stoppingToken)
    {
        if (inFlight.Count == 0)
        {
            await wakeupBus.WaitAsync(wakeupLane, fallbackPollDelay, stoppingToken);
            return;
        }

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var wakeTask = wakeupBus.WaitAsync(wakeupLane, fallbackPollDelay, waitCts.Token);
        var waiters = new List<Task>(inFlight.Count + 1) { wakeTask };
        waiters.AddRange(inFlight);

        await Task.WhenAny(waiters);
        await waitCts.CancelAsync();
        try { await wakeTask; } catch (OperationCanceledException) { }
        inFlight.RemoveAll(static task => task.IsCompleted);
        stoppingToken.ThrowIfCancellationRequested();
    }
}
