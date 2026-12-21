using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Downloads;

public sealed record DownloadItem(
    string Id,
    string Label,
    string FileName,
    bool Available,
    long? SizeBytes,
    string? Version = null,
    string? MinSupportedVersion = null,
    string? Commit = null,
    string? Sha256 = null,
    string? Notes = null,
    DateTimeOffset? PublishedAt = null,
    string? DownloadPath = null)
{
    public bool CanDownload => DownloadPath is not null;
}

[ApiController]

public sealed class DownloadsController(IConfiguration configuration, CairnDbContext db) : ControllerBase
{
    private const int MaxManifestBytes = 16 * 1024;
    private const long MaxReleasesBytes = 1024 * 1024;
    private const long MaxSha256SidecarBytes = 4 * 1024;
    private const int MaxCacheEntries = 512;

    private static readonly (string Id, string Label, string FileName, string ContentType)[] Items =
    [
        ("desktop-windows-x64", "Windows 10/11 · x64", "cairn-desktop-windows-x64.exe", "application/octet-stream"),
        ("desktop-macos-arm64", "macOS · Apple Silicon", "cairn-desktop-macos-arm64.dmg", "application/x-apple-diskimage"),
        ("desktop-macos-x64", "macOS · Intel", "cairn-desktop-macos-x64.dmg", "application/x-apple-diskimage"),
        ("desktop-linux-x64", "Ubuntu / Debian · x64 (.deb)", "cairn-desktop-linux-x64.deb", "application/vnd.debian.binary-package"),
        ("desktop-linux-arm64", "Ubuntu / Debian · arm64 (.deb)", "cairn-desktop-linux-arm64.deb", "application/vnd.debian.binary-package"),
        ("skill-windows-x64", "cairn · Windows x64", "cairn-skill-windows-x64.zip", "application/zip"),
        ("skill-macos-arm64", "cairn · macOS Apple Silicon", "cairn-skill-macos-arm64.zip", "application/zip"),
        ("skill-macos-x64", "cairn · macOS Intel", "cairn-skill-macos-x64.zip", "application/zip"),
        ("skill-linux-x64", "cairn · Linux x64", "cairn-skill-linux-x64.zip", "application/zip")
    ];

    private static readonly ConcurrentDictionary<string, CachedEntry<IReadOnlyDictionary<string, ReleaseMetadata>>> ReleasesCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CachedEntry<SkillManifestMetadata>> SkillManifestCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CachedEntry<string?>> Sha256Cache = new(StringComparer.Ordinal);

    private sealed record CachedEntry<T>(long LastWriteTimeUtcTicks, long Length, T Value);

    private sealed record ReleaseMetadata(
        string? Version,
        string? MinSupportedVersion,
        string? Commit,
        string? Sha256,
        string? Notes,
        DateTimeOffset? PublishedAt);

    private sealed record SkillManifestMetadata(string? Version, string? Commit)
    {
        public static readonly SkillManifestMetadata Empty = new(null, null);
    }

    [HttpGet("downloads"), Cairn.Server.Hosting.PublicSurface]
    public IActionResult ListSkills() => ListItems(skillOnly: true, allowDesktop: false);

    [HttpGet("v1/public/downloads")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        ListItems(skillOnly: false, allowDesktop: await CanDownloadDesktopAsync(ct));

    private IActionResult ListItems(bool skillOnly, bool allowDesktop)
    {
        Response.Headers.CacheControl = "private, no-store";
        var root = DownloadRoot;
        var releases = LoadReleases(root);
        var desktopFallbackVersion = NormalizeText(configuration["Downloads:DesktopVersion"]);
        var cliFallbackVersion = NormalizeText(configuration["Downloads:CliVersion"]);

        return Ok(Items.Where(item => !skillOnly || item.Id.StartsWith("skill-", StringComparison.Ordinal)).Select(item =>
        {
            var file = FileFor(root, item.FileName);
            if (file is not { Exists: true })
            {
                return new DownloadItem(item.Id, item.Label, item.FileName, false, null);
            }

            releases.TryGetValue(item.Id, out var release);
            var version = release?.Version;
            var minSupportedVersion = release?.MinSupportedVersion;
            var commit = release?.Commit;
            var sha256 = release?.Sha256;
            var notes = release?.Notes;
            var publishedAt = release?.PublishedAt;

            if (item.Id.StartsWith("skill-", StringComparison.Ordinal) && (version is null || commit is null))
            {
                var manifest = LoadSkillManifest(file);
                version ??= manifest.Version;
                commit ??= manifest.Commit;
            }

            if (sha256 is null)
            {
                sha256 = LoadSidecarSha256(FileFor(root, item.FileName + ".sha256"));
            }

            if (version is null)
            {
                if (item.Id.StartsWith("desktop-", StringComparison.Ordinal))
                {
                    version = desktopFallbackVersion;
                }
                else if (item.Id.StartsWith("skill-", StringComparison.Ordinal))
                {
                    version = cliFallbackVersion;
                }
            }

            return new DownloadItem(
                item.Id,
                item.Label,
                item.FileName,
                true,
                file.Length,
                version,
                minSupportedVersion,
                commit,
                sha256,
                notes,
                publishedAt,
                allowDesktop || !item.Id.StartsWith("desktop-", StringComparison.Ordinal) ? $"/downloads/{item.Id}" : null);
        }));
    }

    [HttpGet("downloads/{id}"), Cairn.Server.Hosting.PublicSurface]
    public async Task<IActionResult> Download(string id, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var item = Items.FirstOrDefault(entry => entry.Id == id
            || (entry.Id.StartsWith("skill-", StringComparison.Ordinal)
                && (entry.FileName == id || entry.FileName + ".sha256" == id)));
        if (item.Id is null) return NotFound();
        if (item.Id.StartsWith("desktop-", StringComparison.Ordinal) && !await CanDownloadDesktopAsync(ct))
        {
            if (User.Identity?.IsAuthenticated == true) return Forbid();
            return Unauthorized();
        }
        var checksum = id.EndsWith(".sha256", StringComparison.Ordinal);
        var name = checksum ? item.FileName + ".sha256" : item.FileName;
        var file = FileFor(DownloadRoot, name);
        if (file is not { Exists: true }) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(file.FullName, checksum ? "text/plain" : item.ContentType, name, enableRangeProcessing: true);
    }

    private string DownloadRoot => configuration["Downloads:RootPath"] ?? Path.Combine(AppContext.BaseDirectory, "downloads");

    private async Task<bool> CanDownloadDesktopAsync(CancellationToken ct) =>
        User.Identity?.IsAuthenticated == true
        && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
        && await db.Owners.AnyAsync(user => user.Id == userId, ct);

    private static FileInfo? FileFor(string? root, string fileName) =>
        string.IsNullOrWhiteSpace(root) ? null : new FileInfo(Path.Combine(root, fileName));

    private static T ReadCached<T>(
        ConcurrentDictionary<string, CachedEntry<T>> cache,
        FileInfo? file,
        T fallback,
        Func<FileInfo, T> reader)
    {
        if (file is null) return fallback;
        try
        {
            if (!file.Exists) return fallback;
            var key = file.FullName;
            var ticks = file.LastWriteTimeUtc.Ticks;
            var length = file.Length;
            if (cache.TryGetValue(key, out var cached)
                && cached.LastWriteTimeUtcTicks == ticks
                && cached.Length == length)
            {
                return cached.Value;
            }

            var value = reader(file);
            if (cache.Count >= MaxCacheEntries)
            {
                cache.Clear();
            }

            cache[key] = new CachedEntry<T>(ticks, length, value);
            return value;
        }
        catch
        {
            return fallback;
        }
    }

    private static IReadOnlyDictionary<string, ReleaseMetadata> LoadReleases(string? root)
    {
        var file = FileFor(root, "releases.json");
        return ReadCached(
            ReleasesCache,
            file,
            (IReadOnlyDictionary<string, ReleaseMetadata>)new Dictionary<string, ReleaseMetadata>(StringComparer.Ordinal),
            ParseReleasesFile);
    }

    private static IReadOnlyDictionary<string, ReleaseMetadata> ParseReleasesFile(FileInfo file)
    {
        if (file.Length <= 0 || file.Length > MaxReleasesBytes)
        {
            return new Dictionary<string, ReleaseMetadata>(StringComparer.Ordinal);
        }

        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, ReleaseMetadata>(StringComparer.Ordinal);
            }

            var result = new Dictionary<string, ReleaseMetadata>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var entry = property.Value;
                var version = TryReadString(entry, "version");
                var minSupportedVersion = TryReadString(entry, "minSupportedVersion");
                var commit = TryReadString(entry, "commit");
                var sha256 = NormalizeSha256(TryReadString(entry, "sha256"));
                var notes = TryReadString(entry, "notes");
                var publishedAt = TryReadDateTimeOffset(entry, "publishedAt");

                result[property.Name] = new ReleaseMetadata(
                    version,
                    minSupportedVersion,
                    commit,
                    sha256,
                    notes,
                    publishedAt);
            }

            return result;
        }
        catch
        {
            return new Dictionary<string, ReleaseMetadata>(StringComparer.Ordinal);
        }
    }

    private static SkillManifestMetadata LoadSkillManifest(FileInfo file) =>
        ReadCached(SkillManifestCache, file, SkillManifestMetadata.Empty, ParseSkillManifest);

    private static SkillManifestMetadata ParseSkillManifest(FileInfo file)
    {
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.GetEntry("cairn/manifest.json");
            if (entry is null || entry.Length < 0 || entry.Length > MaxManifestBytes)
            {
                return SkillManifestMetadata.Empty;
            }

            using var entryStream = entry.Open();
            var buffer = new byte[MaxManifestBytes + 1];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = entryStream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0) break;
                totalRead += read;
            }

            if (totalRead == 0 || totalRead > MaxManifestBytes)
            {
                return SkillManifestMetadata.Empty;
            }

            using var document = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, totalRead));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return SkillManifestMetadata.Empty;
            }

            return new SkillManifestMetadata(
                TryReadString(document.RootElement, "version"),
                TryReadString(document.RootElement, "commit"));
        }
        catch
        {
            return SkillManifestMetadata.Empty;
        }
    }

    private static string? LoadSidecarSha256(FileInfo? file) =>
        ReadCached(Sha256Cache, file, null, ParseSidecarSha256);

    private static string? ParseSidecarSha256(FileInfo file)
    {
        if (file.Length <= 0 || file.Length > MaxSha256SidecarBytes)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var firstToken = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
                return NormalizeSha256(firstToken);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadString(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind != JsonValueKind.String) return null;
            return NormalizeText(prop.Value.GetString());
        }

        return null;
    }

    private static DateTimeOffset? TryReadDateTimeOffset(JsonElement obj, string propertyName)
    {
        var raw = TryReadString(obj, propertyName);
        if (raw is null) return null;
        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string? NormalizeText(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? NormalizeSha256(string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed is null || trimmed.Length != 64) return null;
        foreach (var ch in trimmed)
        {
            var isHex = (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
            if (!isHex) return null;
        }

        return trimmed.ToLowerInvariant();
    }
}
