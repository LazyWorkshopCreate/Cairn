using System.Threading.Channels;

namespace Cairn.Server.Indexing;

public enum IndexWakeupLane
{
    FileFast,
    FileSlow,
    SiteFast,
    SiteSlow
}

/// <summary>
/// In-process bounded wakeup bus for Fast/Slow Lane indexing workers (zero Redis dependency).
/// </summary>
public sealed class LocalIndexWakeupBus
{
    private readonly Channel<bool>[] lanes;

    public LocalIndexWakeupBus()
    {
        var count = Enum.GetValues<IndexWakeupLane>().Length;
        lanes = new Channel<bool>[count];
        for (var i = 0; i < count; i++)
        {
            lanes[i] = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = false,
                SingleWriter = false
            });
        }
    }

    public void Wake(IndexWakeupLane lane) =>
        lanes[(int)lane].Writer.TryWrite(true);

    public void WakeIfImmediate(IndexWakeupLane lane, TimeSpan quietPeriod)
    {
        if (quietPeriod <= TimeSpan.Zero)
            Wake(lane);
    }

    public async Task<bool> WaitAsync(IndexWakeupLane lane, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reader = lanes[(int)lane].Reader;
        if (reader.TryRead(out _))
            return true;

        if (timeout <= TimeSpan.Zero)
            return false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (await reader.WaitToReadAsync(timeoutCts.Token))
            {
                if (reader.TryRead(out _))
                    return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
