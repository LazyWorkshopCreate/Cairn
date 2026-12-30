using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;

namespace Cairn.Server.Tests;

public sealed partial class S2LiveTests
{
    [Theory]
    [InlineData("workspace")]
    [InlineData("subtree")]
    [InlineData("single")]
    public async Task PasswordProtectedKnowledgeSharesServeScopedNavigationAndAssetsUntilDisabled(string scope)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-share-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            var workspaces = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
            var workspace = workspaces.GetProperty("defaultWorkspaceId").GetGuid();
            var files = $"/v1/workspaces/{workspace}/files";
            var parent = (await UploadAsync(live, $"{files}/Parent.md", "# Parent", "text/markdown")).GetProperty("id").GetGuid();
            var child = (await UploadAsync(live, $"{files}/Parent.md/Child.md", "# Child", "text/markdown")).GetProperty("id").GetGuid();
            var outside = (await UploadAsync(live, $"{files}/Outside.md", "# Outside", "text/markdown")).GetProperty("id").GetGuid();
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a51sAAAAASUVORK5CYII=");
            using (var upload = live.Request(HttpMethod.Put, $"{files}/Parent.md/Child.md/pixel.png"))
            {
                upload.Headers.TryAddWithoutValidation("If-None-Match", "*");
                upload.Content = new ByteArrayContent(png);
                upload.Content.Headers.ContentType = new("image/png");
                await AssertStatus(HttpStatusCode.Created, live.Client.SendAsync(upload, ct));
            }
            var documentId = (await UploadAsync(live, $"{files}/Parent.md/Child.md/Grandchild.md",
                "# Shared document\n\n![Shared pixel](pixel.png)", "text/markdown")).GetProperty("id").GetGuid();

            const string password = "temporary share password";
            var endpoint = scope switch
            {
                "workspace" => $"/v1/workspaces/{workspace}/shares",
                "subtree" => $"{files}/nodes/{parent}/shares",
                _ => $"{files}/nodes/{documentId}/shares"
            };
            var share = await live.JsonAsync(HttpMethod.Post, endpoint, HttpStatusCode.Created,
                new { accessCode = password, includeSubpages = scope != "single" });
            var central = Assert.Single((await live.JsonAsync(HttpMethod.Get, "/v1/shares", HttpStatusCode.OK))
                .EnumerateArray());
            Assert.Equal(scope == "single" ? "page" : scope, central.GetProperty("scope").GetString());
            var workspaceInfo = workspaces.GetProperty("workspaces").EnumerateArray()
                .Single(item => item.GetProperty("id").GetGuid() == workspace);
            Assert.Equal(workspaceInfo.GetProperty("name").GetString(), central.GetProperty("workspaceName").GetString());
            var url = share.GetProperty("url").GetString()!;
            var stateUrl = $"/v1/shares/{share.GetProperty("id").GetGuid()}/state";
            using var visitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = live.Client.BaseAddress };
            var parser = new HtmlParser();
            var locked = await parser.ParseDocumentAsync(await visitor.GetStringAsync(url, ct), ct);
            Assert.NotNull(locked.QuerySelector("form input[type=password]"));
            Assert.Null(locked.QuerySelector("iframe, script, nav, .share-head"));
            Assert.DoesNotContain("Parent.md", locked.Body!.TextContent);
            using (var wrong = await UnlockAsync("wrong password"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
                Assert.False(wrong.Headers.Contains("Set-Cookie"));
            }
            using (var unlocked = await UnlockAsync(password))
            {
                Assert.Equal(HttpStatusCode.SeeOther, unlocked.StatusCode);
                var cookie = Assert.Single(unlocked.Headers.GetValues("Set-Cookie"));
                Assert.StartsWith("cairn_share=", cookie);
                Assert.Contains($"path={url}", cookie);
                Assert.Contains("httponly", cookie);
            }

            string Node(Guid id) => $"{url}/nodes/{id:D}";
            if (scope == "workspace")
            {
                var tree = await parser.ParseDocumentAsync(await visitor.GetStringAsync(url, ct), ct);
                Assert.Contains("整个知识空间", tree.QuerySelector("header")!.TextContent);
                Assert.Contains(tree.QuerySelectorAll("nav li ul li ul li a"), item => item.GetAttribute("href") == Node(documentId));
                Assert.Contains(tree.QuerySelectorAll("nav a"), item => item.GetAttribute("href") == Node(outside));
                await AssertNavLink(Node(parent), child);
            }
            else if (scope == "subtree")
            {
                await AssertNavLink(url, child);
                await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(Node(outside), ct));
            }
            else
            {
                await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(Node(child), ct));
            }
            if (scope != "single") await AssertNavLink(Node(child), documentId);

            var pageUrl = scope == "single" ? url : Node(documentId);
            var page = await parser.ParseDocumentAsync(await visitor.GetStringAsync(pageUrl, ct), ct);
            Assert.Equal("只读", page.QuerySelector("header strong")!.TextContent);
            Assert.NotNull(page.QuerySelector("link[rel=icon][href='/favicon.svg']"));
            Assert.NotNull(page.QuerySelector(".share-brand svg[aria-label='Cairn']"));
            Assert.Null(page.QuerySelector(".share-brand img[src='/favicon.svg']"));
            Assert.Contains(scope switch
            {
                "workspace" => "整个知识空间",
                "subtree" => "当前页面和子页面",
                _ => "仅当前页面"
            }, page.QuerySelector("header")!.TextContent);
            Assert.Null(page.QuerySelector("header a, #module-navigation, .workbench"));
            Assert.All(page.QuerySelectorAll("a"), a => Assert.StartsWith(url, a.GetAttribute("href")));
            var expectedBreadcrumbs = scope switch
            {
                "workspace" => new[] { url, Node(parent), Node(child), Node(documentId) },
                "subtree" => new[] { url, Node(child), Node(documentId) },
                _ => new[] { url }
            };
            Assert.Equal(expectedBreadcrumbs, page.QuerySelectorAll("nav > a").Select(link => link.GetAttribute("href")));
            Assert.Equal(pageUrl, Assert.Single(page.QuerySelectorAll("nav [aria-current=page]")).GetAttribute("href"));
            var frame = Assert.Single(page.QuerySelectorAll("iframe"));
            Assert.NotNull(frame.GetAttribute("sandbox"));
            Assert.DoesNotContain("allow-scripts", frame.GetAttribute("sandbox")!);
            var content = await parser.ParseDocumentAsync(Assert.IsType<string>(frame.GetAttribute("srcdoc")), ct);
            Assert.Contains("Shared document", content.Body!.TextContent);
            Assert.Null(content.QuerySelector("script"));
            var asset = Assert.IsType<string>(Assert.Single(content.QuerySelectorAll("img")).GetAttribute("src"));
            Assert.StartsWith(url + "/assets/", asset);
            Assert.Contains("?token=", asset);
            using (var image = await visitor.GetAsync(asset, ct))
            {
                Assert.Equal(HttpStatusCode.OK, image.StatusCode);
                Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
                Assert.Equal(png, await image.Content.ReadAsByteArrayAsync(ct));
            }
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(asset.Split('?')[0], ct));

            // Bootstrap and the two unlock POSTs above consumed three of the twenty auth permits.
            for (var attempt = 0; attempt < 17; attempt++)
                await AssertStatus(HttpStatusCode.Unauthorized, UnlockAsync("wrong password"));
            await AssertStatus(HttpStatusCode.TooManyRequests, UnlockAsync(password));

            await SetState("paused", HttpStatusCode.OK);
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(pageUrl, ct));
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(asset, ct));
            await SetState("active", HttpStatusCode.OK);
            await AssertStatus(HttpStatusCode.OK, visitor.GetAsync(pageUrl, ct));
            await AssertStatus(HttpStatusCode.OK, visitor.GetAsync(asset, ct));
            await SetState("disabled", HttpStatusCode.OK);
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(pageUrl, ct));
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(asset, ct));
            await SetState("active", HttpStatusCode.Conflict);

            Task<HttpResponseMessage> UnlockAsync(string code) => visitor.PostAsync(url, Form(("code", code)), ct);
            Task<JsonElement> SetState(string state, HttpStatusCode expected) => live.JsonAsync(HttpMethod.Put, stateUrl, expected, new { state });

            async Task AssertNavLink(string from, Guid to)
            {
                var tree = await parser.ParseDocumentAsync(await visitor.GetStringAsync(from, ct), ct);
                Assert.Contains(tree.QuerySelectorAll("nav li a"), item => item.GetAttribute("href") == Node(to));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("work.example.test", "example.test", false)]
    [InlineData("work.example.test", "example.test", true)]
    [InlineData("example.test", "work.example.test", false)]
    [InlineData("example.test", "work.example.test", true)]
    [InlineData("cairn.example.test", "sites.example.test", false)]
    [InlineData("cairn.example.test", "sites.example.test", true)]
    public async Task ManagementAndSitesHostsUseTheSameStartupAndRoutingRules(string management, string sites, bool wildcard)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("cairn-s2-hosts-");
        try
        {
            if (wildcard && management == "work.example.test" && sites == "example.test")
            {
                var unused = Path.Combine(directory.FullName, "unused");
                var start = LiveCairn.CreateStart("Host=127.0.0.1;Port=1", unused, SharedPostgresFixture.FreePort(),
                    "PersonalLocal", "https://" + sites, wildcard);
                start.Environment["CAIRN_PUBLIC_BASE_URL"] = "https://" + management;
                using var process = Process.Start(start)!;
                var error = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                Assert.NotEqual(0, process.ExitCode);
                Assert.Contains("management hostname overlaps a wildcard Sites hostname", await error);
                Assert.False(Directory.Exists(unused));
                return;
            }

            await using var database = await postgres.RentEmptyDatabaseAsync(ct);
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                "https://" + sites, wildcard, configure: start =>
                {
                    start.Environment["CAIRN_PUBLIC_BASE_URL"] = "https://" + management;
                    start.Environment["CAIRN_KNOWN_PROXIES"] = "127.0.0.1";
                });
            await Request(management, "/", HttpStatusCode.OK);
            await Request(management, "/v1/auth/config", HttpStatusCode.OK);
            await Request(management, "/v1/workspaces", HttpStatusCode.Unauthorized);
            foreach (var isolated in new[] { sites, "example-site." + sites })
            {
                await Request(isolated, "/robots.txt", HttpStatusCode.OK);
                await Request(isolated, "/v1/auth/config", HttpStatusCode.NotFound);
                await Request(isolated, "/v1/vault/status", HttpStatusCode.NotFound);
                await Request(isolated, "/pair-web", HttpStatusCode.NotFound);
            }

            async Task Request(string hostname, string path, HttpStatusCode expected)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Host = hostname;
                request.Headers.Add("X-Forwarded-Proto", "https");
                await AssertStatus(expected, live.Client.SendAsync(request, ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoopbackBootstrapAndLanPairingUseTheConfiguredHttpCookiePolicy(bool allowLanHttp)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-lan-");
        try
        {
            var lan = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses).Select(entry => entry.Address)
                .FirstOrDefault(address => RequestTransport.IsPrivate(address) && !IPAddress.IsLoopback(address));
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName, allowLanHttp: allowLanHttp,
                configure: start => start.Environment["CAIRN_BIND_HOST"] = "0.0.0.0");
            var loopback = live.Client.BaseAddress!;
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = loopback })
            using (var bootstrap = BrowserRequest(HttpMethod.Get, new Uri(loopback, "/v1/auth/bootstrap")))
            using (var response = await client.SendAsync(bootstrap, ct))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                AssertCookieSecurity(response, false, "cairn_session", "cairn_csrf");
                using var csrfRequest = BrowserRequest(HttpMethod.Get, new Uri(loopback, "/v1/auth/csrf"));
                await AssertStatus(HttpStatusCode.OK, client.SendAsync(csrfRequest, ct));
            }

            await live.BootstrapAsync();
            var workspace = (await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK))
                .GetProperty("defaultWorkspaceId").GetGuid();
            var files = $"/v1/workspaces/{workspace}/files";
            var note = (await UploadAsync(live, $"{files}/Cookies.md", "# Cookie round trip", "text/markdown"))
                .GetProperty("id").GetGuid();
            const string accessCode = "temporary access code";
            var share = await live.JsonAsync(HttpMethod.Post, $"{files}/nodes/{note}/shares", HttpStatusCode.Created,
                new { accessCode });
            var sharePath = share.GetProperty("url").GetString()!;
            using (var visitor = NewVisitor(loopback))
                await AssertShareCookiesAsync(visitor);
            await AssertSiteCookiesAsync(live, () => NewVisitor(loopback), expectSecureOpaque: true);

            if (lan is null)
            {
                // A host without a private interface can still exercise the live startup gate for a configured LAN origin.
                var start = LiveCairn.CreateStart(database.ConnectionString, directory.FullName, loopback.Port, "PersonalLocal");
                start.Environment["CAIRN_PUBLIC_BASE_URL"] = "http://192.168.64.1";
                if (allowLanHttp) start.Environment["CAIRN_ALLOW_LAN_HTTP"] = "true";
                using var process = Process.Start(start)!;
                var error = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                Assert.Contains(allowLanHttp ? "lock the data directory" : "requires HTTPS", await error);
                return;
            }

            var lanOrigin = new UriBuilder("http", lan.ToString(), loopback.Port).Uri;
            var jar = new CookieContainer();
            using var lanClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, CookieContainer = jar });
            using (var bootstrap = BrowserRequest(HttpMethod.Get, new Uri(lanOrigin, "/v1/auth/bootstrap")))
            using (var response = await lanClient.SendAsync(bootstrap, ct))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.False(response.Headers.Contains("Set-Cookie"));
            }
            var pairUrl = new Uri(lanOrigin, "/pair-web");
            using var pairPage = await lanClient.GetAsync(pairUrl, ct);
            Assert.Equal(allowLanHttp ? HttpStatusCode.OK : HttpStatusCode.NotFound, pairPage.StatusCode);
            if (!allowLanHttp)
            {
                Assert.False(pairPage.Headers.Contains("Set-Cookie"));
                return;
            }
            AssertCookieSecurity(pairPage, false, "cairn_csrf");
            var csrf = Assert.IsType<Cookie>(jar.GetCookies(lanOrigin)["cairn_csrf"]).Value;
            var code = (await CommandAsync(database.ConnectionString, directory.FullName, "pair", "web"))
                .GetProperty("code").GetString();
            using var redeem = LanMutation("/v1/auth/pairing-codes/redeem-web");
            redeem.Content = JsonContent.Create(new { code });
            using var paired = await lanClient.SendAsync(redeem, ct);
            Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
            AssertCookieSecurity(paired, false, "cairn_session", "cairn_refresh");
            using var refresh = LanMutation("/v1/auth/refresh");
            using var refreshed = await lanClient.SendAsync(refresh, ct);
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
            AssertCookieSecurity(refreshed, false, "cairn_session", "cairn_refresh");
            using var vault = BrowserRequest(HttpMethod.Get, new Uri(lanOrigin, "/v1/vault/status"));
            await AssertStatus(HttpStatusCode.Forbidden, lanClient.SendAsync(vault, ct));
            using var getCsrf = BrowserRequest(HttpMethod.Get, new Uri(lanOrigin, "/v1/auth/csrf"));
            await AssertStatus(HttpStatusCode.OK, lanClient.SendAsync(getCsrf, ct));

            using (var visitor = NewVisitor(lanOrigin))
                await AssertShareCookiesAsync(visitor);
            await AssertSiteCookiesAsync(live, () => NewVisitor(lanOrigin));

            HttpRequestMessage LanMutation(string path)
            {
                var request = BrowserRequest(HttpMethod.Post, new Uri(lanOrigin, path));
                request.Headers.Add("Origin", lanOrigin.GetLeftPart(UriPartial.Authority));
                request.Headers.Add("X-CSRF-TOKEN", csrf);
                return request;
            }

            async Task AssertShareCookiesAsync(HttpClient visitor)
            {
                using var unlocked = await visitor.PostAsync(sharePath, Form(("code", accessCode)), ct);
                Assert.Equal(HttpStatusCode.SeeOther, unlocked.StatusCode);
                AssertCookieSecurity(unlocked, false, "cairn_share");
                Assert.Contains("Cookie round trip", await visitor.GetStringAsync(sharePath, ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedLoopbackSitesUseHttpCookiesByDefault(bool wildcard)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-local-sites-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                wildcard: wildcard, allowLanHttp: false, configure: start =>
                    start.Environment["CAIRN_SITES_BASE_URL"] = $"http://sites.localhost:{start.Environment["CAIRN_PORT"]}");
            await live.BootstrapAsync();
            var siteOrigin = new UriBuilder("http", "sites.localhost", live.Client.BaseAddress!.Port).Uri;
            await AssertSiteCookiesAsync(live, () => NewVisitor(siteOrigin, resolveLoopback: true), wildcard, expectSecureOpaque: !wildcard);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PublicManagementUsesSecureCookiesWithoutHstsOnDirectLoopbackHttp()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-s2-local-hsts-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName,
                allowLanHttp: false, configure: start => start.Environment["CAIRN_PUBLIC_BASE_URL"] = "https://cairn.example.test");
            using var request = BrowserRequest(HttpMethod.Get, new Uri(live.Client.BaseAddress!, "/v1/auth/bootstrap"));
            using var response = await live.Client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertCookieSecurity(response, true, "cairn_session", "cairn_csrf");
            Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static HttpRequestMessage BrowserRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return request;
    }

    private static HttpClient NewVisitor(Uri origin, bool resolveLoopback = false)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (resolveLoopback)
            handler.ConnectCallback = async (context, ct) =>
            {
                // Keep the Sites hostname in the URI and cookie jar without relying on local DNS.
                var stream = new System.Net.Sockets.TcpClient();
                try
                {
                    await stream.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                    return stream.GetStream();
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            };
        return new HttpClient(handler) { BaseAddress = origin };
    }

    private static void AssertCookieSecurity(HttpResponseMessage response, bool secure, params string[] expectedNames)
    {
        var cookies = response.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Equal(expectedNames.Order(), cookies.Select(cookie => cookie.Split('=', 2)[0]).Order());
        foreach (var cookie in cookies)
            Assert.Equal(secure, cookie.Split(';', StringSplitOptions.TrimEntries).Contains("secure", StringComparer.OrdinalIgnoreCase));
    }

    private static async Task AssertSiteCookiesAsync(LiveCairn live, Func<HttpClient> visitorFactory,
        bool wildcard = false, bool expectSecureOpaque = false)
    {
        var ct = TestContext.Current.CancellationToken;
        const string html = "<html><body>Site cookie round trip</body></html>";
        var created = await live.JsonAsync(HttpMethod.Post, "/v1/sites", HttpStatusCode.Created, new { title = "Cookie test site" });
        var site = created.GetProperty("id").GetGuid();
        using (var publish = live.Request(HttpMethod.Post, $"/v1/sites/{site}/releases"))
        {
            publish.Headers.TryAddWithoutValidation("If-None-Match", "*");
            publish.Content = new StringContent(html, Encoding.UTF8, "text/html");
            await AssertStatus(HttpStatusCode.Created, live.Client.SendAsync(publish, ct));
        }

        var ticket = await live.JsonAsync(HttpMethod.Post, $"/v1/sites/{site}/visit", HttpStatusCode.OK);
        using (var visitor = visitorFactory())
        using (var unlocked = await visitor.GetAsync(ticket.GetProperty("url").GetString(), ct))
            await AssertSiteAssetAsync(visitor, unlocked, $"cairn_site_{site:N}");

        const string accessCode = "temporary site code";
        var link = await live.JsonAsync(HttpMethod.Put, $"/v1/sites/{site}/sharing", HttpStatusCode.OK,
            new { enabled = true, accessCode });
        using var guest = visitorFactory();
        using var unlockedLink = await guest.PostAsync(link.GetProperty("url").GetString(), Form(("code", accessCode)), ct);
        if (wildcard)
        {
            Assert.Equal(HttpStatusCode.SeeOther, unlockedLink.StatusCode);
            using var redeemed = await guest.GetAsync(unlockedLink.Headers.Location, ct);
            await AssertSiteAssetAsync(guest, redeemed, $"cairn_public_{site:N}");
        }
        else
        {
            await AssertSiteAssetAsync(guest, unlockedLink, $"cairn_public_{site:N}");
        }

        async Task AssertSiteAssetAsync(HttpClient visitor, HttpResponseMessage unlocked, string cookieName)
        {
            Assert.Equal(HttpStatusCode.SeeOther, unlocked.StatusCode);
            AssertCookieSecurity(unlocked, expectSecureOpaque, cookieName);
            var assetUrl = new Uri(unlocked.RequestMessage!.RequestUri!, unlocked.Headers.Location!);
            if (expectSecureOpaque)
            {
                var rawCookie = unlocked.Headers.GetValues("Set-Cookie").Single();
                Assert.Contains("samesite=none", rawCookie, StringComparison.OrdinalIgnoreCase);
                using var req = new HttpRequestMessage(HttpMethod.Get, assetUrl);
                req.Headers.Add("Cookie", rawCookie.Split(';', 2)[0]);
                using var resp = await visitor.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                Assert.Contains("Site cookie round trip", await resp.Content.ReadAsStringAsync(ct));
            }
            else
            {
                Assert.Contains("Site cookie round trip", await visitor.GetStringAsync(assetUrl, ct));
            }
        }
    }
}
