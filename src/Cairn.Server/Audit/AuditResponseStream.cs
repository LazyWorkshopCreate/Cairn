namespace Cairn.Server.Audit;

internal sealed class AuditResponseStream(Stream response, bool trackEventBoundary = false,
    Func<CancellationToken, Task>? checkAccess = null) : Stream
{
    public long BytesWritten { get; private set; }
    public bool EndsWithEventBoundary { get; private set; }
    private byte _lastByte;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => response.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
        checkAccess?.Invoke(CancellationToken.None).GetAwaiter().GetResult();
        response.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (checkAccess is not null) await checkAccess(cancellationToken);
        await response.FlushAsync(cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        checkAccess?.Invoke(CancellationToken.None).GetAwaiter().GetResult();
        response.Write(buffer);
        RecordWrite(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (checkAccess is not null) await checkAccess(cancellationToken);
        await response.WriteAsync(buffer, cancellationToken);
        RecordWrite(buffer.Span);
    }

    private void RecordWrite(ReadOnlySpan<byte> buffer)
    {
        if (trackEventBoundary && !buffer.IsEmpty)
        {
            var previous = buffer.Length > 1 ? buffer[^2] : _lastByte;
            _lastByte = buffer[^1];
            EndsWithEventBoundary = previous == (byte)'\n' && _lastByte == (byte)'\n';
        }
        BytesWritten += buffer.Length;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
