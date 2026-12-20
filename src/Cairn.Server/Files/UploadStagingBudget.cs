using Microsoft.Extensions.DependencyInjection;

namespace Cairn.Server.Files;

/// <summary>
/// 上传暂存门禁：限制并发暂存请求数与累计暂存字节，避免多个大附件/站点包同时
/// 把内存 / 临时盘打满（codex review R6 + D-01）。
/// </summary>
public sealed class UploadStagingBudget
{
    private readonly SemaphoreSlim _slots;
    private readonly int _concurrency;
    private readonly long _maxBytes;
    private long _reserved;

    [ActivatorUtilitiesConstructor]
    public UploadStagingBudget(IConfiguration configuration)
        : this(
            configuration.GetValue("Upload:StagingConcurrency", 4),
            configuration.GetValue("Upload:StagingMaxBytes", 512L * 1024 * 1024),
            FileContentValidator.AttachmentLimit)
    {
    }

    public UploadStagingBudget(int concurrency, long maxBytes, long minFloorBytes = 1)
    {
        _concurrency = Math.Clamp(concurrency, 1, 32);
        _maxBytes = Math.Max(minFloorBytes, maxBytes);
        _slots = new SemaphoreSlim(_concurrency, _concurrency);
    }

    public long MaxBytes => _maxBytes;
    public int MaxConcurrency => _concurrency;
    public long ReservedBytes => Interlocked.Read(ref _reserved);
    public int AvailableSlots => _slots.CurrentCount;

    public async Task<bool> TryAcquireAsync(long reserveBytes, CancellationToken cancellationToken)
    {
        if (reserveBytes <= 0) reserveBytes = 1;
        if (!await _slots.WaitAsync(0, cancellationToken)) return false;
        while (true)
        {
            var current = Interlocked.Read(ref _reserved);
            if (current + reserveBytes > _maxBytes)
            {
                _slots.Release();
                return false;
            }
            if (Interlocked.CompareExchange(ref _reserved, current + reserveBytes, current) == current)
                return true;
        }
    }

    public void Release(long reserveBytes)
    {
        if (reserveBytes <= 0) reserveBytes = 1;
        Interlocked.Add(ref _reserved, -reserveBytes);
        _slots.Release();
    }
}
