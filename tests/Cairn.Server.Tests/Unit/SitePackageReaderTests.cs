using System.IO.Compression;
using System.Text;
using Cairn.Server.Sites;

namespace Cairn.Server.Tests;

[Trait("Category", "Integration")]
public sealed class SitePackageReaderTests
{
    [Fact]
    public async Task AcceptsSingleHtmlAndStaticZip()
    {
        var (single, singleError) = await ReadAsync("text/html", "<h1>Hello</h1>"u8.ToArray());
        Assert.Null(singleError);
        Assert.Equal("index.html", Assert.Single(single!).Path);

        var zip = Archive(("index.html", "<script src=\"app.js\"></script>"),
            ("app.js", "document.body.append('ready')"), ("style.css", "body{color:teal}"));
        var (assets, error) = await ReadAsync("application/zip", zip);
        Assert.Null(error);
        Assert.Equal(3, assets!.Count);
    }

    [Theory]
    [InlineData("../index.html", "invalid_path")]
    [InlineData("/index.html", "invalid_path")]
    [InlineData("assets%2fsecret.js", "invalid_path")]
    [InlineData("vector.svg", "unsupported_or_invalid_file")]
    public async Task RejectsUnsafeEntries(string path, string expectedError)
    {
        var zip = Archive(("index.html", "<h1>Hello</h1>"), (path, "payload"));
        var (_, error) = await ReadAsync("application/zip", zip);
        Assert.Equal(expectedError, error);
    }

    [Fact]
    public async Task RejectsMissingIndexAndDuplicatePaths()
    {
        var (_, missing) = await ReadAsync("application/zip", Archive(("app.js", "ok")));
        Assert.Equal("missing_index", missing);
        var (_, duplicate) = await ReadAsync("application/zip",
            Archive(("index.html", "one"), ("INDEX.HTML", "two")));
        Assert.Equal("duplicate_path", duplicate);
    }

    [Fact]
    public async Task AcceptsZipWithFileLargerThanPreviousUploadAndExpandedLimits()
    {
        using var temp = new PackageDirectory();
        await using (var file = new FileStream(temp.UploadPath, FileMode.Create, FileAccess.Write))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
            await using (var index = archive.CreateEntry("index.html").Open())
                await index.WriteAsync("<h1>Large site</h1>"u8.ToArray(), TestContext.Current.CancellationToken);
            await using var large = archive.CreateEntry("app.js", CompressionLevel.NoCompression).Open();
            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)'a');
            for (var i = 0; i < 51; i++)
                await large.WriteAsync(chunk, TestContext.Current.CancellationToken);
        }
        var (assets, error) = await SitePackageReader.ReadAsync("application/zip",
            temp.UploadPath, temp.Path, TestContext.Current.CancellationToken);
        Assert.Null(error);
        Assert.Equal(2, assets!.Count);
        Assert.Equal(51L * 1024 * 1024, assets.Single(asset => asset.Path == "app.js").Length);
        Assert.True(new FileInfo(temp.UploadPath).Length > 20L * 1024 * 1024);
    }

    [Fact]
    public async Task EnforcesEntryAndCumulativeExpandedLimitsAndRejectsForgedZeroLength()
    {
        var payloadA = DeterministicAscii(12_000, seed: 1);
        var payloadB = DeterministicAscii(12_000, seed: 2);
        var payloadC = DeterministicAscii(12_000, seed: 3);
        var validMultiZip = Archive(
            ("index.html", "<h1>ok</h1>"),
            ("a.js", payloadA),
            ("b.js", payloadB),
            ("c.js", payloadC));
        var forgedZeroZip = ForgeZipUncompressedLengthsToZero(validMultiZip);

        // 1. 伪造 entry.Length=0 但存在非空压缩载荷的条目，直接按 invalid_zip 拦截，不轻信声明值。
        using var temp = new PackageDirectory();
        await File.WriteAllBytesAsync(temp.UploadPath, forgedZeroZip, TestContext.Current.CancellationToken);
        var wideLimits = new SitePackageLimits(
            MaxInputBytes: 1024 * 1024,
            MaxEntryExpandedBytes: 100_000,
            MaxTotalExpandedBytes: 1_000_000,
            MaxFiles: 50);
        var (_, zeroError) = await SitePackageReader.ReadAsync("application/zip",
            temp.UploadPath, temp.Path, wideLimits, TestContext.Current.CancellationToken);
        Assert.Equal("invalid_zip", zeroError);

        // 2. 单条目 20 KiB，总展开 30 KiB：3 个 12 KB 合法条目在总展开预算下被累计拦截。
        await File.WriteAllBytesAsync(temp.UploadPath, validMultiZip, TestContext.Current.CancellationToken);
        var cumulativeLimits = new SitePackageLimits(
            MaxInputBytes: 1024 * 1024,
            MaxEntryExpandedBytes: 20_000,
            MaxTotalExpandedBytes: 30_000,
            MaxFiles: 50);
        var (_, cumulativeError) = await SitePackageReader.ReadAsync("application/zip",
            temp.UploadPath, temp.Path, cumulativeLimits, TestContext.Current.CancellationToken);
        Assert.Equal("expanded_total_too_large", cumulativeError);

        // 3. 单条目 8 KiB：单个 12 KB 条目触发单条目展开超限。
        var entryLimits = new SitePackageLimits(
            MaxInputBytes: 1024 * 1024,
            MaxEntryExpandedBytes: 8_000,
            MaxTotalExpandedBytes: 100_000,
            MaxFiles: 50);
        var (_, entryError) = await SitePackageReader.ReadAsync("application/zip",
            temp.UploadPath, temp.Path, entryLimits, TestContext.Current.CancellationToken);
        Assert.Equal("expanded_entry_too_large", entryError);
    }

    internal static string DeterministicAscii(int length, int seed)
    {
        var rng = new Random(seed);
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = (char)('a' + rng.Next(26));
        return new string(chars);
    }

    internal static byte[] ForgeZipUncompressedLengthsToZero(byte[] zipBytes)
    {
        var copy = (byte[])zipBytes.Clone();
        // 覆盖 Local File Header (PK\x03\x04, +22 uncompressed size) 与 Central Directory (PK\x01\x02, +24 uncompressed size)。
        for (var i = 0; i <= copy.Length - 30; i++)
        {
            if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x03 && copy[i + 3] == 0x04)
                Array.Clear(copy, i + 22, 4);
            else if (i <= copy.Length - 46 && copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x01 && copy[i + 3] == 0x02)
                Array.Clear(copy, i + 24, 4);
        }
        return copy;
    }

    private static async Task<(IReadOnlyList<SitePackageAsset>? Assets, string? Error)> ReadAsync(
        string contentType, byte[] upload)
    {
        using var temp = new PackageDirectory();
        await File.WriteAllBytesAsync(temp.UploadPath, upload, TestContext.Current.CancellationToken);
        return await SitePackageReader.ReadAsync(contentType, temp.UploadPath, temp.Path,
            TestContext.Current.CancellationToken);
    }

    private static byte[] Archive(params (string Path, string Body)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                using var output = archive.CreateEntry(entry.Path).Open();
                output.Write(Encoding.UTF8.GetBytes(entry.Body));
            }
        }
        return stream.ToArray();
    }

    private sealed class PackageDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "knowledge-site-test-" + Guid.NewGuid().ToString("N"));
        public string UploadPath => System.IO.Path.Combine(Path, "upload");
        public PackageDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
