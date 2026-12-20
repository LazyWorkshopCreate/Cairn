using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Tests.Infrastructure;

namespace Cairn.Server.Tests;

public sealed class S3SkillDownloadsTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task LinuxSkillPackageIsListedAndDownloadedAnonymously()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s3-downloads-");
        const string fileName = "cairn-skill-linux-x64.zip";
        try
        {
            var downloads = directory.CreateSubdirectory("downloads").FullName;
            var zipPath = Path.Combine(downloads, fileName);
            InstallPackage(zipPath);
            var bytes = await File.ReadAllBytesAsync(zipPath, ct);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var archive = ZipFile.OpenRead(zipPath);
            using var manifestStream = archive.GetEntry("cairn/manifest.json")!.Open();
            using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: ct);
            Assert.Equal("cairn", manifest.RootElement.GetProperty("name").GetString());
            Assert.Equal("linux-x64", manifest.RootElement.GetProperty("platform").GetString());
            Assert.NotNull(archive.GetEntry("cairn/assets/cairn"));

            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                configure: start => start.Environment["Downloads__RootPath"] = downloads);
            using var catalog = await live.Client.GetAsync("/downloads", ct);
            var items = await LiveCairn.ReadJsonAsync(catalog, HttpStatusCode.OK);
            Assert.Equal(4, items.GetArrayLength());
            var linux = Assert.Single(items.EnumerateArray(), item => item.GetProperty("id").GetString() == "skill-linux-x64");
            Assert.True(linux.GetProperty("available").GetBoolean());
            Assert.Equal(fileName, linux.GetProperty("fileName").GetString());
            Assert.Equal(bytes.LongLength, linux.GetProperty("sizeBytes").GetInt64());
            Assert.Equal(sha256, linux.GetProperty("sha256").GetString());
            foreach (var property in new[] { "version", "commit" })
                Assert.Equal(manifest.RootElement.GetProperty(property).GetString(), linux.GetProperty(property).GetString());

            const string url = "/downloads/skill-linux-x64";
            Assert.Equal(url, linux.GetProperty("downloadPath").GetString());
            using var download = await live.Client.GetAsync(url, ct);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/zip", download.Content.Headers.ContentType?.MediaType);
            Assert.Equal(fileName, download.Content.Headers.ContentDisposition?.FileNameStar);
            Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(ct));

            using var desktop = await live.Client.GetAsync("/downloads/desktop-linux-x64", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, desktop.StatusCode);
            using var unpairedStatus = await live.Client.GetAsync("/v1/auth/me", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unpairedStatus.StatusCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void InstallPackage(string destination)
    {
        // Cross-layer verification supplies package_skill.py's actual product.
        // The standalone backend suite uses the same file contract without a Rust build dependency.
        if (Environment.GetEnvironmentVariable("CAIRN_TEST_LINUX_SKILL_PACKAGE") is { Length: > 0 } package)
        {
            File.Copy(package, destination);
            File.Copy(package + ".sha256", destination + ".sha256");
            return;
        }

        using (var archive = ZipFile.Open(destination, ZipArchiveMode.Create))
        {
            using (var manifest = archive.CreateEntry("cairn/manifest.json").Open())
                JsonSerializer.Serialize(manifest, new
                {
                    name = "cairn", platform = "linux-x64", version = "0.1.0", commit = new string('a', 40)
                });
            using var binary = archive.CreateEntry("cairn/assets/cairn").Open();
            binary.Write("fixture"u8);
        }
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(destination)));
        File.WriteAllText(destination + ".sha256", $"{sha256}  {Path.GetFileName(destination)}\n");
    }
}
