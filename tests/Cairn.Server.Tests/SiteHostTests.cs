using System.IO.Compression;
using System.Net;
using System.Text;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tests;

public sealed class SiteHostTests(SharedPostgresFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSitesOriginKeepsAllGatewayPathsOnTheWorkbenchOrigin(bool wildcard)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-site-fallback-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, wildcard: wildcard);
            await live.BootstrapAsync();
            var site = await CreateSiteAsync(live);
            var route = $"/v1/sites/{site}";
            await PublishAsync(live, site, "Fallback content", null);
            using var visitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = live.Client.BaseAddress
            };
            using var anonymous = await visitor.GetAsync($"/s/{site}/", ct);
            Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);
            var visit = await live.JsonAsync(HttpMethod.Post, $"{route}/visit", HttpStatusCode.OK);
            using var redeemed = await visitor.GetAsync(visit.GetProperty("url").GetString(), ct);
            Assert.Equal(HttpStatusCode.SeeOther, redeemed.StatusCode);
            Assert.Equal($"/s/{site}/", redeemed.Headers.Location!.OriginalString);
            var siteCookieHeader = redeemed.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("samesite=none", siteCookieHeader, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", siteCookieHeader, StringComparison.OrdinalIgnoreCase);
            using (var siteReq = new HttpRequestMessage(HttpMethod.Get, redeemed.Headers.Location))
            {
                siteReq.Headers.Add("Cookie", siteCookieHeader.Split(';', 2)[0]);
                using var siteResp = await visitor.SendAsync(siteReq, ct);
                Assert.Equal(HttpStatusCode.OK, siteResp.StatusCode);
                Assert.Contains("Fallback content", await siteResp.Content.ReadAsStringAsync(ct));
            }

            await live.JsonAsync(HttpMethod.Put, $"{route}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
            using var direct = await live.Client.GetAsync($"/s/{site}/", ct);
            Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
            Assert.Null(direct.Headers.Location);
            Assert.Contains("sandbox allow-scripts", direct.Headers.GetValues("Content-Security-Policy").Single());

            var link = await live.JsonAsync(HttpMethod.Put, $"{route}/sharing", HttpStatusCode.OK, new { enabled = true });
            using var shortLink = await live.Client.GetAsync(link.GetProperty("url").GetString(), ct);
            Assert.Equal(HttpStatusCode.SeeOther, shortLink.StatusCode);
            Assert.Equal($"/s/{site}/", shortLink.Headers.Location!.OriginalString);
            var publicCookieHeader = shortLink.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("samesite=none", publicCookieHeader, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", publicCookieHeader, StringComparison.OrdinalIgnoreCase);
            using (var shortReq = new HttpRequestMessage(HttpMethod.Get, shortLink.Headers.Location))
            {
                shortReq.Headers.Add("Cookie", publicCookieHeader.Split(';', 2)[0]);
                using var shortResp = await live.Client.SendAsync(shortReq, ct);
                Assert.Equal(HttpStatusCode.OK, shortResp.StatusCode);
                Assert.Contains("Fallback content", await shortResp.Content.ReadAsStringAsync(ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SitePreviewPinsTheSelectedReleaseAndItsAssetsAcrossPublishes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-site-preview-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            var site = await CreateSiteAsync(live);
            var first = await PublishAsync(live, site, "First", null);
            var second = await PublishAsync(live, site, "Second", first);
            await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
            var route = $"/v1/sites/{site}/releases/{first}/preview";
            var other = await CreateSiteAsync(live);
            await live.JsonAsync(HttpMethod.Post, $"/v1/sites/{other}/releases/{first}/preview", HttpStatusCode.NotFound);

            using var issue = live.Request(HttpMethod.Post, route);
            using var issued = await live.Client.SendAsync(issue, ct);
            var payload = await LiveCairn.ReadJsonAsync(issued, HttpStatusCode.OK);
            Assert.Equal(first, payload.GetProperty("releaseId").GetGuid());
            var path = payload.GetProperty("url").GetString()!;
            var cookie = issued.Headers.GetValues("Set-Cookie").Single().Split(';', StringSplitOptions.TrimEntries);
            Assert.Contains($"path={path}", cookie.Skip(1));
            Assert.Contains("httponly", cookie.Skip(1));
            Assert.Contains("secure", cookie.Skip(1));
            Assert.Contains("samesite=none", cookie.Skip(1));

            using var visitor = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = live.Client.BaseAddress
            };
            using var unauthorizedIssue = await visitor.PostAsync(route, null, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedIssue.StatusCode);
            var token = await live.MintMcpTokenAsync();
            using var withoutPreviewCookie = await ReadAsync(path, withCookie: false);
            Assert.Equal(HttpStatusCode.NotFound, withoutPreviewCookie.StatusCode);
            using var forgedRelease = await ReadAsync(path.Replace(first.ToString(), second.ToString(), StringComparison.Ordinal));
            Assert.Equal(HttpStatusCode.NotFound, forgedRelease.StatusCode);

            using var page = await ReadAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("First", await page.Content.ReadAsStringAsync(ct));
            var policy = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("sandbox allow-scripts", policy);
            Assert.DoesNotContain("allow-same-origin", policy);
            Assert.Contains($"frame-ancestors {live.Client.BaseAddress!.GetLeftPart(UriPartial.Authority)}", policy);
            Assert.Contains($"script-src 'unsafe-inline' {new Uri(live.Client.BaseAddress, path)}", policy);
            Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
            Assert.True(page.Headers.CacheControl?.NoStore);
            Assert.Contains("Second", await live.Client.GetStringAsync($"/s/{site}/", ct));

            var third = await PublishAsync(live, site, "Third", second);
            using var script = await ReadAsync(path + "assets/view.js");
            Assert.Equal(HttpStatusCode.OK, script.StatusCode);
            Assert.Equal("text/javascript", script.Content.Headers.ContentType!.MediaType);
            Assert.Contains("First", await script.Content.ReadAsStringAsync(ct));
            using var css = await ReadAsync(path + "assets/view.css");
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Contains("/* First */", await css.Content.ReadAsStringAsync(ct));
            using var nestedRedirect = await ReadAsync(path + "nested");
            Assert.Equal(HttpStatusCode.Redirect, nestedRedirect.StatusCode);
            using var nested = await ReadAsync(nestedRedirect.Headers.Location!.OriginalString);
            Assert.Contains("Nested First", await nested.Content.ReadAsStringAsync(ct));
            Assert.Contains("Third", await live.Client.GetStringAsync($"/s/{site}/", ct));
            var fallback = await live.JsonAsync(HttpMethod.Post, $"/v1/sites/{site}/preview", HttpStatusCode.OK);
            Assert.Equal(third, fallback.GetProperty("releaseId").GetGuid());
            await using var db = database.CreateContext();
            Assert.Equal(third, (await db.Sites.SingleAsync(row => row.Id == site, ct)).CurrentReleaseId);

            async Task<HttpResponseMessage> ReadAsync(string url, bool withCookie = true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new("Bearer", token);
                if (withCookie) request.Headers.TryAddWithoutValidation("Cookie", cookie[0]);
                return await visitor.SendAsync(request, ct);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<Guid> CreateSiteAsync(LiveCairn live) =>
        (await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Journal" }))
            .GetProperty("id").GetGuid();

    private static async Task<Guid> PublishAsync(LiveCairn live, Guid site, string title, Guid? previous)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("index.html", $"<title>{title}</title><link rel=stylesheet href=assets/view.css><p>{title}</p><script src=assets/view.js></script>");
            Add("assets/view.js", $"document.body.dataset.release = '{title}';");
            Add("assets/view.css", $"/* {title} */ p {{ color: green; }}");
            Add("nested/index.html", $"<p>Nested {title}</p>");

            void Add(string path, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        using var request = live.Request(HttpMethod.Post, $"/v1/sites/{site}/releases",
            previous is null ? null : $"\"{previous:N}\"");
        if (previous is null) request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        request.Content = new ByteArrayContent(bytes.ToArray());
        request.Content.Headers.ContentType = new("application/zip");
        using var response = await live.Client.SendAsync(request);
        return (await LiveCairn.ReadJsonAsync(response, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task PublishedSubdomainServesCspAndIsolatesTheWorkbench()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-site-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                sitesOrigin: "https://sites.example.test", wildcard: true);
            await live.BootstrapAsync();
            var created = await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Journal" });
            var siteId = created.GetProperty("id").GetGuid();
            var site = $"/v1/sites/{siteId}";
            var token = await live.MintMcpTokenAsync();
            var publish = await live.RpcAsync(token, "tools/call", new
            {
                name = "site_publish", arguments = new { siteId, htmlContent = "<html><body>Journal release</body></html>", createFirstRelease = true }
            });
            Assert.False(publish.TryGetProperty("isError", out var failed) && failed.GetBoolean(), publish.GetRawText());
            await live.JsonAsync(HttpMethod.Put, $"{site}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
            var metadata = await live.JsonAsync(HttpMethod.Get, site, HttpStatusCode.OK);
            var domain = await live.JsonAsync(HttpMethod.Put, $"{site}/custom-subdomain", HttpStatusCode.OK,
                new { subdomain = "journal" }, Version(metadata));
            Assert.Equal("https://journal.sites.example.test/", domain.GetProperty("siteUrl").GetString());
            var policy = await live.JsonAsync(HttpMethod.Put, $"{site}/csp-policy", HttpStatusCode.OK,
                new { allowWasm = true, allowWorkers = false, allowSelfFrames = false }, Version(domain));
            var rulePath = $"{site}/agent-instructions";
            var rule = await live.JsonAsync(HttpMethod.Get, rulePath, HttpStatusCode.OK);
            await live.JsonAsync(HttpMethod.Put, rulePath, HttpStatusCode.OK,
                new { content = "# Journal publisher" }, rule.GetProperty("etag").GetString());
            var updatedRules = await live.JsonAsync(HttpMethod.Get, rulePath, HttpStatusCode.OK);
            Assert.Equal("# Journal publisher", updatedRules.GetProperty("content").GetString());

            using var pageRequest = IsolatedRequest("/");
            using var page = await live.Client.SendAsync(pageRequest, ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("Journal release", await page.Content.ReadAsStringAsync(ct));
            Assert.Contains("'wasm-unsafe-eval'", page.Headers.GetValues("Content-Security-Policy").Single());
            foreach (var path in new[] { "/v1/workspaces", "/mcp", "/pair-web", "/welcome", "/login", "/connect/token" })
            {
                using var request = IsolatedRequest(path);
                request.Headers.Authorization = new("Bearer", token);
                using var response = await live.Client.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
            foreach (var path in new[] { "/welcome", "/login" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Host = "sites.example.test";
                using var response = await live.Client.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            await live.JsonAsync(HttpMethod.Put, $"{site}/custom-subdomain", HttpStatusCode.OK, new { subdomain = (string?)null }, Version(policy));
            await using var db = database.CreateContext();
            var reservation = await db.SiteSubdomainReservations.SingleAsync(ct);
            Assert.Equal("journal", reservation.Subdomain);
            Assert.Equal(TimeSpan.FromDays(30), reservation.CooldownUntil - reservation.ReleasedAt);

            var another = await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Another site" });
            var anotherPath = $"/v1/sites/{another.GetProperty("id").GetGuid()}";
            await live.JsonAsync(HttpMethod.Put, $"{anotherPath}/visibility", HttpStatusCode.NoContent, new { isPublic = true });
            var anotherMetadata = await live.JsonAsync(HttpMethod.Get, anotherPath, HttpStatusCode.OK);
            var rejected = await live.JsonAsync(HttpMethod.Put, $"{anotherPath}/custom-subdomain", HttpStatusCode.Conflict,
                new { subdomain = "journal" }, Version(anotherMetadata));
            Assert.Equal("subdomain_in_cooldown", rejected.GetProperty("error").GetString());
        }
        finally { directory.Delete(recursive: true); }

        static string Version(System.Text.Json.JsonElement site) => $"\"m{site.GetProperty("metadataVersion").GetInt64()}\"";

        static HttpRequestMessage IsolatedRequest(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "journal.sites.example.test";
            return request;
        }
    }
}
