namespace Cairn.Server.Files;

public interface IImmutableBlobStore
{
    Task PutAsync(string key, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
    Task PutAsync(string key, Stream source, CancellationToken cancellationToken);
    Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken);
    Stream OpenRead(string key);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}
