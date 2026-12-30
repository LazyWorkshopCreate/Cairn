namespace Cairn.Server.Hosting;

public sealed class WriteFreeze
{
    private readonly object sync = new();
    private TaskCompletionSource? drained;
    private TaskCompletionSource? thawed;
    private int writers;

    public IDisposable? TryEnter()
    {
        lock (sync)
        {
            if (drained is not null) return null;
            return EnterWriter();
        }
    }

    internal async Task<IDisposable> EnterAfterThawAsync()
    {
        while (true)
        {
            Task wait;
            lock (sync)
            {
                if (thawed is null) return EnterWriter();
                wait = thawed.Task;
            }
            await wait;
        }
    }

    private IDisposable EnterWriter()
    {
        writers++;
        return new Lease(this, ReleaseWriter);
    }

    internal async Task<IDisposable> FreezeAsync(CancellationToken ct)
    {
        Task wait;
        lock (sync)
        {
            if (drained is not null) throw new InvalidOperationException("A backup is already in progress.");
            drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            thawed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (writers == 0) drained.SetResult();
            wait = drained.Task;
        }
        try
        {
            await wait.WaitAsync(ct);
            return new Lease(this, Thaw);
        }
        catch
        {
            Thaw();
            throw;
        }
    }

    private void ReleaseWriter()
    {
        lock (sync)
        {
            if (--writers == 0) drained?.TrySetResult();
        }
    }

    private void Thaw()
    {
        lock (sync)
        {
            drained = null;
            thawed!.SetResult();
            thawed = null;
        }
    }

    private sealed class Lease(WriteFreeze owner, Action release) : IDisposable
    {
        private WriteFreeze? held = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref held, null) is not null) release();
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiresWriteLeaseAttribute : Attribute;

internal sealed class WriteFreezeMiddleware(RequestDelegate next)
{
    private static readonly object WriterKey = new();

    internal static bool HasWriteLease(HttpContext context) => context.Items.ContainsKey(WriterKey);

    public async Task InvokeAsync(HttpContext context, WriteFreeze freeze)
    {
        var request = context.Request;
        var method = request.Method;
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            && !request.Path.StartsWithSegments("/v1/vault") && !request.Path.StartsWithSegments("/v1/auth") && !request.Path.StartsWithSegments("/p")
            && !request.Path.StartsWithSegments("/s") && !request.Path.StartsWithSegments("/_site-host")
            && !request.Path.StartsWithSegments("/pair-web")
            && context.GetEndpoint()?.Metadata.GetMetadata<RequiresWriteLeaseAttribute>() is null)
        {
            await next(context);
            return;
        }

        using var lease = freeze.TryEnter();
        if (lease is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "5";
            return;
        }
        context.Items[WriterKey] = true;
        await next(context);
    }
}
