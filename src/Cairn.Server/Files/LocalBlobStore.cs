using System.Text.RegularExpressions;

namespace Cairn.Server.Files;

public sealed class LocalBlobStore(IConfiguration configuration) : IImmutableBlobStore
{
    private const string KeyPattern = @"\A(file|site|task)/[0-9a-f]{32}/[0-9a-f]{32}/[0-9a-f]{32}";

    private readonly string _rootPath = configuration["Blob:RootPath"] is { Length: > 0 } path
        ? Path.GetFullPath(path)
        : throw new InvalidOperationException("Blob:RootPath is required.");

    public async Task PutAsync(string key, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsWindows()) Cairn.Server.Hosting.DataDirectory.CreatePrivate(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = Cairn.Server.Hosting.DataDirectory.CreateFile(temporary))
            {
                await file.WriteAsync(bytes, cancellationToken);
                await file.FlushAsync(cancellationToken);
            }
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task PutAsync(string key, Stream source, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsWindows()) Cairn.Server.Hosting.DataDirectory.CreatePrivate(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = Cairn.Server.Hosting.DataDirectory.CreateFile(temporary))
            {
                await source.CopyToAsync(file, cancellationToken);
                await file.FlushAsync(cancellationToken);
            }
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public Task<byte[]> ReadAsync(string key, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(Resolve(key), cancellationToken);

    public Stream OpenRead(string key) =>
        new FileStream(Resolve(key), FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        File.Delete(Resolve(key));
        return Task.CompletedTask;
    }


    internal IEnumerable<string> FindOldBlobs(string scope, DateTimeOffset cutoff)
    {
        if (scope is not ("file" or "site" or "task"))
            throw new ArgumentOutOfRangeException(nameof(scope));
        var staging = Path.Combine(_rootPath, scope);
        if (!Directory.Exists(staging) || File.GetAttributes(staging).HasFlag(FileAttributes.ReparsePoint)) yield break;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(staging, "*", options))
        {
            if (File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime) continue;
            var key = Path.GetRelativePath(_rootPath, path).Replace(Path.DirectorySeparatorChar, '/');
            if (Regex.IsMatch(key, KeyPattern + @"\z", RegexOptions.CultureInvariant))
                yield return key;
            else if (Regex.IsMatch(key, KeyPattern + @"\.[0-9a-f]{32}\.tmp\z", RegexOptions.CultureInvariant))
                File.Delete(path);
        }
    }

    private string Resolve(string key)
    {
        if (!Regex.IsMatch(key, KeyPattern + @"\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("Invalid blob key.");
        }
        return Path.Combine(_rootPath, key.Replace('/', Path.DirectorySeparatorChar));
    }
}
