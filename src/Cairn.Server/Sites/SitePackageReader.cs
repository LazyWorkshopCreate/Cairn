using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Files;

namespace Cairn.Server.Sites;

public static class SitePackageReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static Task<(IReadOnlyList<SitePackageAsset>? Assets, string? Error)> ReadAsync(
        string? contentType, string uploadPath, string stagingDirectory, CancellationToken cancellationToken) =>
        ReadAsync(contentType, uploadPath, stagingDirectory, SitePackageLimits.Default, cancellationToken);

    public static async Task<(IReadOnlyList<SitePackageAsset>? Assets, string? Error)> ReadAsync(
        string? contentType, string uploadPath, string stagingDirectory,
        SitePackageLimits limits, CancellationToken cancellationToken)
    {
        var uploadLength = new FileInfo(uploadPath).Length;
        if (uploadLength == 0) return (null, "upload_size");
        if (uploadLength > limits.MaxInputBytes) return (null, "upload_too_large");

        var mediaType = contentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (mediaType == "text/html")
        {
            if (uploadLength > limits.MaxEntryExpandedBytes) return (null, "expanded_entry_too_large");
            var asset = await ValidateAsync("index.html", uploadPath, cancellationToken);
            return asset is null ? (null, "invalid_html") : ([asset], null);
        }
        if (mediaType is not ("application/zip" or "application/x-zip-compressed"))
            return (null, "unsupported_package");
        try
        {
            await using var file = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var assets = new List<SitePackageAsset>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalDeclaredExpanded = 0;
            long totalActualExpanded = 0;
            var hasDeclaredLengthMismatch = false;
            var buffer = new byte[81920];

            foreach (var entry in archive.Entries)
            {
                if (!ValidPath(entry.FullName.TrimEnd('/'))) return (null, "invalid_path");
                if (entry.FullName.EndsWith('/')) continue;
                var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode is not (0 or 0x8000)) return (null, "unsupported_entry");
                var normalized = entry.FullName.Normalize(NormalizationForm.FormC);
                if (!paths.Add(normalized)) return (null, "duplicate_path");
                if (assets.Count >= limits.MaxFiles) return (null, "too_many_files");
                if (entry.Length < 0 || entry.CompressedLength < 0) return (null, "invalid_zip");
                if (entry.Length == 0 && entry.CompressedLength > 2) return (null, "invalid_zip");
                if (entry.Length > limits.MaxEntryExpandedBytes) return (null, "expanded_entry_too_large");
                if (entry.Length > limits.MaxTotalExpandedBytes - totalDeclaredExpanded)
                    return (null, "expanded_total_too_large");
                totalDeclaredExpanded += entry.Length;
                if (entry.Length > Math.Max(1024d, entry.CompressedLength * 1000d))
                    return (null, "compression_ratio");

                var stagedPath = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N"));
                long entryActual = 0;
                var maxRatioBytes = Math.Max(1024d, entry.CompressedLength * 1000d);
                await using (var input = entry.Open())
                await using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        entryActual += read;
                        totalActualExpanded += read;
                        if (entryActual > limits.MaxEntryExpandedBytes)
                            return (null, "expanded_entry_too_large");
                        if (totalActualExpanded > limits.MaxTotalExpandedBytes)
                            return (null, "expanded_total_too_large");
                        if (entryActual > maxRatioBytes)
                            return (null, "compression_ratio");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    await output.FlushAsync(cancellationToken);
                }

                if (entryActual != entry.Length)
                    hasDeclaredLengthMismatch = true;

                var asset = await ValidateAsync(normalized, stagedPath, cancellationToken);
                if (asset is null) return (null, "unsupported_or_invalid_file");
                assets.Add(asset);
            }
            if (hasDeclaredLengthMismatch) return (null, "invalid_zip");
            if (!paths.Contains("index.html")) return (null, "missing_index");
            return (assets, null);
        }
        catch (InvalidDataException) { return (null, "invalid_zip"); }
        catch (IOException) { return (null, "invalid_zip"); }
    }

    private static bool ValidPath(string path)
    {
        if (path.Length is < 1 or > 500 || path.StartsWith('/') || path.Contains('\\') || path.Contains('%')
            || path.Contains(':') || path.Any(char.IsControl)) return false;
        var segments = path.Split('/');
        return segments.Length <= 12 && segments.All(segment => FilePath.ValidName(segment)
            && segment is not ("." or ".."));
    }

    private static async Task<SitePackageAsset?> ValidateAsync(string path, string stagedPath,
        CancellationToken cancellationToken)
    {
        if (!ValidPath(path)) return null;
        await using var file = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length == 0) return null;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var contentType = extension switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => null
        };
        if (contentType is null) return null;
        if (extension is ".html" or ".css" or ".js")
        {
            try
            {
                using var reader = new StreamReader(file, StrictUtf8, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 81920, leaveOpen: true);
                var chars = new char[8192];
                while (await reader.ReadAsync(chars, cancellationToken) != 0) { }
            }
            catch (DecoderFallbackException) { return null; }
        }
        else
        {
            var signature = new byte[12];
            var length = (int)Math.Min(file.Length, signature.Length);
            await file.ReadExactlyAsync(signature.AsMemory(0, length), cancellationToken);
            var valid = extension switch
            {
                ".png" => length >= 8 && signature.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                ".jpg" or ".jpeg" => length >= 5 && signature.AsSpan().StartsWith(new byte[] { 255, 216, 255 }),
                ".gif" => length >= 6 && (signature.AsSpan().StartsWith("GIF87a"u8)
                    || signature.AsSpan().StartsWith("GIF89a"u8)),
                ".webp" => length >= 12 && signature.AsSpan().StartsWith("RIFF"u8)
                    && signature.AsSpan(8).StartsWith("WEBP"u8),
                _ => false
            };
            if (valid && extension is ".jpg" or ".jpeg")
            {
                file.Position = file.Length - 2;
                var tail = new byte[2];
                await file.ReadExactlyAsync(tail, cancellationToken);
                valid = tail is [255, 217];
            }
            if (!valid) return null;
        }
        file.Position = 0;
        return new SitePackageAsset(path, contentType, stagedPath, file.Length,
            Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken)));
    }
}

public sealed record SitePackageAsset(string Path, string ContentType, string StagedPath, long Length, string Sha256);
