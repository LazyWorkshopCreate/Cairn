using System.Net;
using System.Text.Json;
using Cairn.Server.Tests.Infrastructure;

namespace Cairn.Server.Tests;

public sealed class DemoStudioFlagLiveTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task DemoStudioRouteAndConfigDefaultToDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var dataDir = Directory.CreateTempSubdirectory("cairn-demo-off-data-");
        var webDir = Directory.CreateTempSubdirectory("cairn-demo-off-web-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(webDir.FullName, "index.html"),
                "<!doctype html><html><body>cairn-shell</body></html>", ct);
            await using var live = await LiveCairn.StartAsync(
                database.ConnectionString,
                dataDir.FullName,
                configure: start =>
                {
                    start.Environment["WebDistPath"] = webDir.FullName;
                    start.Environment.Remove("CAIRN_DEMO_STUDIO_ENABLED");
                });

            var configJson = await live.Client.GetStringAsync("/v1/auth/config", ct);
            using var configDoc = JsonDocument.Parse(configJson);
            Assert.False(configDoc.RootElement.GetProperty("demoStudioEnabled").GetBoolean());

            using var welcome = await live.Client.GetAsync("/welcome", ct);
            Assert.Equal(HttpStatusCode.OK, welcome.StatusCode);

            using var studio = await live.Client.GetAsync("/demo/studio", ct);
            Assert.Equal(HttpStatusCode.NotFound, studio.StatusCode);
        }
        finally
        {
            dataDir.Delete(recursive: true);
            webDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DemoStudioRouteAndConfigOpenWhenFlagEnabled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var dataDir = Directory.CreateTempSubdirectory("cairn-demo-on-data-");
        var webDir = Directory.CreateTempSubdirectory("cairn-demo-on-web-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(webDir.FullName, "index.html"),
                "<!doctype html><html><body>cairn-shell</body></html>", ct);
            await using var live = await LiveCairn.StartAsync(
                database.ConnectionString,
                dataDir.FullName,
                configure: start =>
                {
                    start.Environment["WebDistPath"] = webDir.FullName;
                    start.Environment["CAIRN_DEMO_STUDIO_ENABLED"] = "true";
                });

            var configJson = await live.Client.GetStringAsync("/v1/auth/config", ct);
            using var configDoc = JsonDocument.Parse(configJson);
            Assert.True(configDoc.RootElement.GetProperty("demoStudioEnabled").GetBoolean());

            using var studio = await live.Client.GetAsync("/demo/studio", ct);
            Assert.Equal(HttpStatusCode.OK, studio.StatusCode);
            Assert.Equal("no-store", studio.Headers.CacheControl?.ToString());
            Assert.Contains("nosniff", studio.Headers.GetValues("X-Content-Type-Options"));
            Assert.Contains("no-referrer", studio.Headers.GetValues("Referrer-Policy"));
            Assert.Contains("cairn-shell", await studio.Content.ReadAsStringAsync(ct));
        }
        finally
        {
            dataDir.Delete(recursive: true);
            webDir.Delete(recursive: true);
        }
    }
}
