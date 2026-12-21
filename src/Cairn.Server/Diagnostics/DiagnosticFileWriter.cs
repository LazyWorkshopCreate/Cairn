using System.Text;
using System.Text.Json;
using Cairn.Server.Tasks;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Diagnostics;

public sealed class DiagnosticFileWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ShanghaiBusinessClock _clock;
    private readonly long _defaultMaxFileBytes;
    private long _maxActiveFileBytes;

    public string LogDirectory { get; }

    public DiagnosticFileWriter(
        IConfiguration configuration,
        IOptions<DiagnosticsOptions> options,
        ShanghaiBusinessClock clock)
    {
        _clock = clock;
        LogDirectory = DiagnosticsOptions.ResolveLogDirectory(configuration, options.Value);
        _defaultMaxFileBytes = Math.Max(1024 * 1024, options.Value.MaxActiveFileBytes);
        _maxActiveFileBytes = _defaultMaxFileBytes;
    }

    public void UpdateMaxActiveFileMb(int maxMb)
    {
        var clamped = Math.Clamp(maxMb, 1, 512);
        Interlocked.Exchange(ref _maxActiveFileBytes, clamped * 1024L * 1024L);
    }

    public long CurrentMaxActiveFileBytes => Interlocked.Read(ref _maxActiveFileBytes);

    public async Task AppendAsync(DiagnosticLog entry, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(entry, JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        var dateTag = _clock.Today.ToString("yyyy-MM-dd");
        var activePath = Path.Combine(LogDirectory, $"diagnostics-{dateTag}.jsonl");

        await _gate.WaitAsync(ct);
        try
        {
            Cairn.Server.Hosting.DataDirectory.CreatePrivate(LogDirectory);
            var limit = CurrentMaxActiveFileBytes;
            if (File.Exists(activePath))
            {
                var info = new FileInfo(activePath);
                if (info.Length > 0 && info.Length + bytes.Length > limit)
                {
                    RollActiveFileLocked(activePath, dateTag);
                }
            }
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read,
                BufferSize = 16384, Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) streamOptions.UnixCreateMode = Cairn.Server.Hosting.DataDirectory.FileMode;
            await using var stream = new FileStream(activePath, streamOptions);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(activePath, Cairn.Server.Hosting.DataDirectory.FileMode);
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public (int ActiveFiles, int CompressedFiles, long TotalBytes) InspectStorage()
    {
        if (!Directory.Exists(LogDirectory))
            return (0, 0, 0);
        var active = 0;
        var compressed = 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(LogDirectory, "diagnostics-*"))
        {
            var fi = new FileInfo(file);
            if (!fi.Exists) continue;
            total += fi.Length;
            if (file.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase)) compressed++;
            else if (file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) active++;
        }
        return (active, compressed, total);
    }

    public async Task<T> RunExclusiveAsync<T>(Func<string, Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(LogDirectory);
            return await action(LogDirectory);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RollActiveFileLocked(string activePath, string dateTag)
    {
        for (var seq = 1; seq <= 999; seq++)
        {
            var candidate = Path.Combine(LogDirectory, $"diagnostics-{dateTag}.{seq:D3}.jsonl");
            var candidateGz = candidate + ".gz";
            if (!File.Exists(candidate) && !File.Exists(candidateGz))
            {
                File.Move(activePath, candidate);
                return;
            }
        }
        var fallback = Path.Combine(LogDirectory, $"diagnostics-{dateTag}.{Guid.NewGuid():N}.jsonl");
        File.Move(activePath, fallback);
    }
}
