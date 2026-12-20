using System.Runtime.InteropServices;

namespace Cairn.Server.Hosting;

internal sealed class ServerStopSignal : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly PosixSignalRegistration? sigterm;
    private readonly PosixSignalRegistration? sigint;

    internal ServerStopSignal(bool stopOnStandardInput)
    {
        if (OperatingSystem.IsWindows()) Console.CancelKeyPress += Cancel;
        else
        {
            sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, CancelPosix);
            sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, CancelPosix);
        }
        if (stopOnStandardInput) _ = WatchStandardInputAsync();
    }

    internal CancellationToken Token => stopping.Token;

    private async Task WatchStandardInputAsync()
    {
        try
        {
            // The Windows launcher owns a private redirected stdin pipe.
            await Task.Run(Console.ReadLine, stopping.Token);
            await stopping.CancelAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void CancelPosix(PosixSignalContext signal)
    {
        signal.Cancel = true;
        stopping.Cancel();
    }

    private void Cancel(object? sender, ConsoleCancelEventArgs signal)
    {
        signal.Cancel = true;
        stopping.Cancel();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= Cancel;
        sigterm?.Dispose();
        sigint?.Dispose();
        stopping.Dispose();
    }
}
