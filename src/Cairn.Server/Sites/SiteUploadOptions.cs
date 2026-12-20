using Cairn.Server.Files;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Sites;

public sealed class SiteUploadOptions
{
    public const string Section = "Sites:Upload";

    public long MaxInputBytes { get; set; } = 134_217_728;
    public long MaxEntryExpandedBytes { get; set; } = 104_857_600;
    public long MaxTotalExpandedBytes { get; set; } = 314_572_800;
    public int MaxFiles { get; set; } = 200;
    public int MaxConcurrentUploads { get; set; } = 4;
    public long MaxConcurrentStagingBytes { get; set; } = 536_870_912;
    public long MinFreeDiskBytes { get; set; } = 1_073_741_824;

    public SiteUploadOptions Normalized() => new()
    {
        MaxInputBytes = Math.Max(1, MaxInputBytes),
        MaxEntryExpandedBytes = Math.Max(1, MaxEntryExpandedBytes),
        MaxTotalExpandedBytes = Math.Max(Math.Max(1, MaxEntryExpandedBytes), MaxTotalExpandedBytes),
        MaxFiles = Math.Clamp(MaxFiles, 1, 10_000),
        MaxConcurrentUploads = Math.Clamp(MaxConcurrentUploads, 1, 32),
        MaxConcurrentStagingBytes = Math.Max(1, MaxConcurrentStagingBytes),
        MinFreeDiskBytes = Math.Max(0, MinFreeDiskBytes)
    };

    public SitePackageLimits ToPackageLimits()
    {
        var n = Normalized();
        return new SitePackageLimits(n.MaxInputBytes, n.MaxEntryExpandedBytes, n.MaxTotalExpandedBytes, n.MaxFiles);
    }
}

public sealed record SitePackageLimits(
    long MaxInputBytes,
    long MaxEntryExpandedBytes,
    long MaxTotalExpandedBytes,
    int MaxFiles)
{
    public static SitePackageLimits Default { get; } = new SiteUploadOptions().ToPackageLimits();
}

public sealed class SiteUploadBudget(IOptions<SiteUploadOptions> options)
{
    private readonly UploadStagingBudget _inner = CreateInner(options.Value.Normalized());

    private static UploadStagingBudget CreateInner(SiteUploadOptions normalized) =>
        new(normalized.MaxConcurrentUploads, normalized.MaxConcurrentStagingBytes);

    public long MaxBytes => _inner.MaxBytes;
    public long ReservedBytes => _inner.ReservedBytes;
    public int AvailableSlots => _inner.AvailableSlots;

    public Task<bool> TryAcquireAsync(long reserveBytes, CancellationToken cancellationToken) =>
        _inner.TryAcquireAsync(reserveBytes, cancellationToken);

    public void Release(long reserveBytes) => _inner.Release(reserveBytes);
}

public interface IStagingDiskSpaceProbe
{
    long? GetAvailableFreeSpace(string path);
}

public sealed class DriveStagingDiskSpaceProbe : IStagingDiskSpaceProbe
{
    public long? GetAvailableFreeSpace(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
