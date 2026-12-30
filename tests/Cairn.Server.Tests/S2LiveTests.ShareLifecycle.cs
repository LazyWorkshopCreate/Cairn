using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Cairn.Server.Diagnostics;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tests;

public sealed partial class S2LiveTests
{
    [Fact]
    public async Task ShareLinksSupportLabelExpiryAndAccessCodeLifecycleWithValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-share-lifecycle-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            var workspace = (await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK))
                .GetProperty("defaultWorkspaceId").GetGuid();
            var files = $"/v1/workspaces/{workspace}/files";
            var note = (await UploadAsync(live, $"{files}/Note.md", "# Share lifecycle", "text/markdown"))
                .GetProperty("id").GetGuid();
            var other = (await UploadAsync(live, $"{files}/Other.md", "# Other", "text/markdown"))
                .GetProperty("id").GetGuid();

            var created = await live.JsonAsync(HttpMethod.Post, $"{files}/nodes/{note}/shares", HttpStatusCode.Created,
                new { label = "  Team note  ", durationHours = 1, accessCode = "secret1", includeSubpages = false });
            var linkId = created.GetProperty("id").GetGuid();
            Assert.Equal("Team note", created.GetProperty("label").GetString());
            Assert.Equal(1, created.GetProperty("codeVersion").GetInt32());
            Assert.Equal(JsonValueKind.Null, created.GetProperty("updatedAt").ValueKind);
            Assert.Equal("Note.md", created.GetProperty("nodeName").GetString());
            Assert.True(created.GetProperty("requiresCode").GetBoolean());
            var originalExpiry = created.GetProperty("expiresAt").GetDateTimeOffset();

            var rootShare = await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{workspace}/shares",
                HttpStatusCode.Created, new { });
            Assert.Equal("", rootShare.GetProperty("nodeName").GetString());
            Assert.Equal("workspace", rootShare.GetProperty("scope").GetString());
            Assert.Equal("", rootShare.GetProperty("label").GetString());
            Assert.Equal(1, rootShare.GetProperty("codeVersion").GetInt32());

            var all = await live.JsonAsync(HttpMethod.Get, "/v1/shares", HttpStatusCode.OK);
            var listed = all.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == linkId);
            Assert.Equal("Note.md", listed.GetProperty("nodeName").GetString());
            Assert.Equal("Team note", listed.GetProperty("label").GetString());
            var listedRoot = all.EnumerateArray().Single(item => item.GetProperty("id").GetGuid()
                == rootShare.GetProperty("id").GetGuid());
            Assert.Equal("", listedRoot.GetProperty("nodeName").GetString());

            // Global PATCH keeps expiration and access code while updating the label.
            var kept = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { label = "  Updated label  ", expiryMode = "keep", accessCodeMode = "keep" });
            Assert.Equal("Updated label", kept.GetProperty("label").GetString());
            Assert.Equal(1, kept.GetProperty("codeVersion").GetInt32());
            Assert.True(Math.Abs((originalExpiry - kept.GetProperty("expiresAt").GetDateTimeOffset()).TotalMilliseconds) < 1);
            Assert.NotEqual(JsonValueKind.Null, kept.GetProperty("updatedAt").ValueKind);
            Assert.True(kept.GetProperty("requiresCode").GetBoolean());

            // Scoped PATCH accepts scoped path, preserves label when null and clears expiry.
            var scopedPath = $"/v1/workspaces/{workspace}/files/nodes/{note}/shares/{linkId}";
            var never = await live.JsonAsync(HttpMethod.Patch, scopedPath, HttpStatusCode.OK,
                new { label = (string?)null, expiryMode = "never", accessCodeMode = "keep" });
            Assert.Equal("Updated label", never.GetProperty("label").GetString());
            Assert.Equal(JsonValueKind.Null, never.GetProperty("expiresAt").ValueKind);
            Assert.Equal(1, never.GetProperty("codeVersion").GetInt32());

            // Invalid label on create.
            await live.JsonAsync(HttpMethod.Post, $"{files}/nodes/{note}/shares", HttpStatusCode.BadRequest,
                new { label = new string('x', 81) });
            await live.JsonAsync(HttpMethod.Post, $"{files}/nodes/{note}/shares", HttpStatusCode.BadRequest,
                new { label = "bad\u0001label" });

            // Validation errors on PATCH.
            async Task AssertPatchError(string path, object body, string expectedError)
            {
                var error = await live.JsonAsync(HttpMethod.Patch, path, HttpStatusCode.BadRequest, body);
                Assert.Equal(expectedError, error.GetProperty("error").GetString());
            }
            await AssertPatchError($"/v1/shares/{linkId}", new { label = new string('y', 81) }, "invalid_label");
            await AssertPatchError($"/v1/shares/{linkId}", new { label = "bad\nlabel" }, "invalid_label");
            await AssertPatchError($"/v1/shares/{linkId}", new { expiryMode = "bogus" }, "invalid_expiry_mode");
            await AssertPatchError($"/v1/shares/{linkId}", new { expiryMode = "keep", durationHours = 5 }, "invalid_duration");
            await AssertPatchError($"/v1/shares/{linkId}", new { expiryMode = "never", durationHours = 5 }, "invalid_duration");
            await AssertPatchError($"/v1/shares/{linkId}", new { expiryMode = "set_duration", durationHours = 0 }, "invalid_duration");
            await AssertPatchError($"/v1/shares/{linkId}", new { expiryMode = "set_duration", durationHours = 721 }, "invalid_duration");
            await AssertPatchError($"/v1/shares/{linkId}", new { accessCodeMode = "bogus" }, "invalid_access_code_mode");
            await AssertPatchError($"/v1/shares/{linkId}", new { accessCodeMode = "keep", accessCode = "x" }, "invalid_access_code");
            await AssertPatchError($"/v1/shares/{linkId}", new { accessCodeMode = "set", accessCode = "12345" }, "invalid_access_code");
            await AssertPatchError($"/v1/shares/{linkId}", new { accessCodeMode = "set", accessCode = new string('a', 65) }, "invalid_access_code");
            await AssertPatchError($"/v1/shares/{linkId}", new { accessCodeMode = "clear", accessCode = "x" }, "invalid_access_code");

            // Missing link or mismatched scope path.
            await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{Guid.NewGuid()}", HttpStatusCode.NotFound,
                new { label = "missing" });
            await live.JsonAsync(HttpMethod.Patch,
                $"/v1/workspaces/{workspace}/files/nodes/{other}/shares/{linkId}", HttpStatusCode.NotFound,
                new { label = "wrong scope" });

            // Missing browser antiforgery token is forbidden.
            using (var noCsrf = new HttpRequestMessage(HttpMethod.Patch, $"/v1/shares/{linkId}")
            {
                Content = JsonContent.Create(new { label = "no csrf" })
            })
            {
                noCsrf.Headers.Add("Sec-Fetch-Site", "same-origin");
                noCsrf.Headers.Add("Origin", live.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
                using var response = await live.Client.SendAsync(noCsrf, ct);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }

            // An expired but not disabled link can be renewed.
            await using (var db = database.CreateContext())
            {
                var row = await db.FileShareLinks.SingleAsync(item => item.Id == linkId, ct);
                row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
                await db.SaveChangesAsync(ct);
            }
            var renewed = await live.JsonAsync(HttpMethod.Patch, scopedPath, HttpStatusCode.OK,
                new { expiryMode = "set_duration", durationHours = 24 });
            Assert.True(renewed.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            Assert.Equal(1, renewed.GetProperty("codeVersion").GetInt32());

            // Rotating and clearing access codes increment CodeVersion.
            var rotated = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { accessCodeMode = "set", accessCode = "new-secret2" });
            Assert.Equal(2, rotated.GetProperty("codeVersion").GetInt32());
            Assert.True(rotated.GetProperty("requiresCode").GetBoolean());
            var cleared = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { accessCodeMode = "clear" });
            Assert.Equal(3, cleared.GetProperty("codeVersion").GetInt32());
            Assert.False(cleared.GetProperty("requiresCode").GetBoolean());

            // A permanently disabled link returns 409 disabled_link.
            var paused = await live.JsonAsync(HttpMethod.Put, $"/v1/shares/{linkId}/state", HttpStatusCode.OK,
                new { state = "paused" });
            Assert.Equal("Note.md", paused.GetProperty("nodeName").GetString());
            Assert.Equal("page", paused.GetProperty("scope").GetString());
            Assert.False(string.IsNullOrWhiteSpace(paused.GetProperty("workspaceName").GetString()));
            var reactivated = await live.JsonAsync(HttpMethod.Put, $"/v1/shares/{linkId}/state", HttpStatusCode.OK,
                new { state = "active" });
            Assert.Equal("Note.md", reactivated.GetProperty("nodeName").GetString());
            Assert.Equal("page", reactivated.GetProperty("scope").GetString());
            Assert.False(string.IsNullOrWhiteSpace(reactivated.GetProperty("workspaceName").GetString()));

            var disabledState = await live.JsonAsync(HttpMethod.Put, $"/v1/shares/{linkId}/state", HttpStatusCode.OK,
                new { state = "disabled" });
            Assert.Equal("Note.md", disabledState.GetProperty("nodeName").GetString());
            Assert.Equal("page", disabledState.GetProperty("scope").GetString());
            var disabled = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.Conflict,
                new { label = "after disable" });
            Assert.Equal("disabled_link", disabled.GetProperty("error").GetString());
            var disabledScoped = await live.JsonAsync(HttpMethod.Patch, scopedPath, HttpStatusCode.Conflict,
                new { label = "after disable" });
            Assert.Equal("disabled_link", disabledScoped.GetProperty("error").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharePasswordRotationAndClearImmediatelyInvalidateVisitorCookiesOnPagesAndAssets()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-share-epoch-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            await live.BootstrapAsync();
            var workspace = (await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK))
                .GetProperty("defaultWorkspaceId").GetGuid();
            var files = $"/v1/workspaces/{workspace}/files";
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a51sAAAAASUVORK5CYII=");
            using (var upload = live.Request(HttpMethod.Put, $"{files}/pixel.png"))
            {
                upload.Headers.TryAddWithoutValidation("If-None-Match", "*");
                upload.Content = new ByteArrayContent(png);
                upload.Content.Headers.ContentType = new("image/png");
                await AssertStatus(HttpStatusCode.Created, live.Client.SendAsync(upload, ct));
            }
            var documentId = (await UploadAsync(live, $"{files}/Doc.md", "# Secret document\n\n![Pixel](pixel.png)",
                "text/markdown")).GetProperty("id").GetGuid();
            const string oldPassword = "old-pass-1";
            const string newPassword = "new-pass-2";
            var created = await live.JsonAsync(HttpMethod.Post, $"{files}/nodes/{documentId}/shares",
                HttpStatusCode.Created, new { accessCode = oldPassword, includeSubpages = false });
            var linkId = created.GetProperty("id").GetGuid();
            var shareUrl = created.GetProperty("url").GetString()!;

            using var visitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = live.Client.BaseAddress
            };
            using (var unlocked = await visitor.PostAsync(shareUrl, Form(("code", oldPassword)), ct))
                Assert.Equal(HttpStatusCode.SeeOther, unlocked.StatusCode);
            var page = await visitor.GetStringAsync(shareUrl, ct);
            Assert.Contains("Secret document", page);
            var assetUrl = await ExtractAssetUrlAsync(page);
            using (var image = await visitor.GetAsync(assetUrl, ct))
            {
                Assert.Equal(HttpStatusCode.OK, image.StatusCode);
                Assert.Equal(png, await image.Content.ReadAsByteArrayAsync(ct));
            }

            // Rotating the password changes the epoch; the old visitor cookie fails on pages and assets.
            var rotated = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { accessCodeMode = "set", accessCode = newPassword });
            Assert.Equal(2, rotated.GetProperty("codeVersion").GetInt32());
            var lockedPage = await visitor.GetStringAsync(shareUrl, ct);
            var parser = new HtmlParser();
            var lockedDocument = await parser.ParseDocumentAsync(lockedPage, ct);
            Assert.NotNull(lockedDocument.QuerySelector("form input[type=password]"));
            Assert.DoesNotContain("Secret document", lockedPage);
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(assetUrl, ct));
            await AssertStatus(HttpStatusCode.NotFound,
                visitor.GetAsync(assetUrl.Replace("/assets/", "/images/", StringComparison.Ordinal), ct));
            using (var oldAttempt = await visitor.PostAsync(shareUrl, Form(("code", oldPassword)), ct))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, oldAttempt.StatusCode);
                Assert.False(oldAttempt.Headers.Contains("Set-Cookie"));
            }
            using (var newUnlock = await visitor.PostAsync(shareUrl, Form(("code", newPassword)), ct))
            {
                Assert.Equal(HttpStatusCode.SeeOther, newUnlock.StatusCode);
                Assert.Contains(newUnlock.Headers.GetValues("Set-Cookie"),
                    cookie => cookie.StartsWith("cairn_share=", StringComparison.Ordinal));
            }
            var newPage = await visitor.GetStringAsync(shareUrl, ct);
            Assert.Contains("Secret document", newPage);
            using (var image = await visitor.GetAsync(await ExtractAssetUrlAsync(newPage), ct))
            {
                Assert.Equal(HttpStatusCode.OK, image.StatusCode);
                Assert.Equal(png, await image.Content.ReadAsByteArrayAsync(ct));
            }

            // Clearing the password also bumps the epoch; setting a password again rejects the old cookie.
            var cleared = await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { accessCodeMode = "clear" });
            Assert.Equal(3, cleared.GetProperty("codeVersion").GetInt32());
            Assert.False(cleared.GetProperty("requiresCode").GetBoolean());
            Assert.Contains("Secret document", await visitor.GetStringAsync(shareUrl, ct));
            await live.JsonAsync(HttpMethod.Patch, $"/v1/shares/{linkId}", HttpStatusCode.OK,
                new { accessCodeMode = "set", accessCode = "third-pass-3" });
            var relocked = await visitor.GetStringAsync(shareUrl, ct);
            Assert.NotNull((await parser.ParseDocumentAsync(relocked, ct)).QuerySelector("form input[type=password]"));
            await AssertStatus(HttpStatusCode.NotFound, visitor.GetAsync(assetUrl, ct));

            // MCP file_share_manage supports create label and update metadata/expiry/passcode rotation.
            var token = await live.MintMcpTokenAsync();
            var mcpCreatedResult = await live.RpcAsync(token, "tools/call", new
            {
                name = "file_share_manage",
                arguments = new
                {
                    workspaceId = workspace,
                    nodeId = documentId,
                    action = "create",
                    label = "  MCP initial  ",
                    accessCode = "mcp-pass-1",
                    durationHours = 2,
                    includeSubpages = false
                }
            });
            Assert.DoesNotContain("\"isError\":true", mcpCreatedResult.GetRawText());
            using var mcpCreatedDoc = JsonDocument.Parse(mcpCreatedResult.GetProperty("content")[0].GetProperty("text").GetString()!);
            var mcpShareId = mcpCreatedDoc.RootElement.GetProperty("shareId").GetGuid();
            var mcpUrl = $"/share/{mcpCreatedDoc.RootElement.GetProperty("slug").GetString()}";
            Assert.Equal("MCP initial", mcpCreatedDoc.RootElement.GetProperty("label").GetString());
            Assert.Equal(1, mcpCreatedDoc.RootElement.GetProperty("codeVersion").GetInt32());
            Assert.False(mcpCreatedDoc.RootElement.TryGetProperty("updatedAt", out var mcpCreatedUpdatedAt)
                && mcpCreatedUpdatedAt.ValueKind != JsonValueKind.Null);

            using var mcpVisitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = live.Client.BaseAddress
            };
            using (var mcpUnlock = await mcpVisitor.PostAsync(mcpUrl, Form(("code", "mcp-pass-1")), ct))
                Assert.Equal(HttpStatusCode.SeeOther, mcpUnlock.StatusCode);
            Assert.Contains("Secret document", await mcpVisitor.GetStringAsync(mcpUrl, ct));

            var mcpUpdatedResult = await live.RpcAsync(token, "tools/call", new
            {
                name = "file_share_manage",
                arguments = new
                {
                    workspaceId = workspace,
                    nodeId = documentId,
                    action = "update",
                    shareId = mcpShareId,
                    label = "  MCP rotated  ",
                    expiryMode = "set_duration",
                    durationHours = 12,
                    accessCodeMode = "set",
                    accessCode = "mcp-pass-2"
                }
            });
            Assert.DoesNotContain("\"isError\":true", mcpUpdatedResult.GetRawText());
            using var mcpUpdatedDoc = JsonDocument.Parse(mcpUpdatedResult.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert.Equal("MCP rotated", mcpUpdatedDoc.RootElement.GetProperty("label").GetString());
            Assert.Equal(2, mcpUpdatedDoc.RootElement.GetProperty("codeVersion").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, mcpUpdatedDoc.RootElement.GetProperty("updatedAt").ValueKind);
            var mcpRelocked = await mcpVisitor.GetStringAsync(mcpUrl, ct);
            Assert.NotNull((await parser.ParseDocumentAsync(mcpRelocked, ct)).QuerySelector("form input[type=password]"));
            Assert.DoesNotContain("Secret document", mcpRelocked);

            static async Task<string> ExtractAssetUrlAsync(string html)
            {
                var parser = new HtmlParser();
                var document = await parser.ParseDocumentAsync(html);
                var frame = Assert.Single(document.QuerySelectorAll("iframe"));
                var content = await parser.ParseDocumentAsync(Assert.IsType<string>(frame.GetAttribute("srcdoc")));
                var source = Assert.IsType<string>(Assert.Single(content.QuerySelectorAll("img")).GetAttribute("src"));
                Assert.Contains("/assets/", source);
                Assert.Contains("?token=", source);
                return source;
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}

public sealed class ShareDiagnosticsTests
{
    [Fact]
    public void ShareCreateAndEditRoutesSuppressRequestDetailsAndRedactAccessCodes()
    {
        foreach (var (method, path) in new[]
        {
            ("POST", "/v1/workspaces/11111111-1111-1111-1111-111111111111/shares"),
            ("POST", "/v1/workspaces/11111111-1111-1111-1111-111111111111/files/nodes/22222222-2222-2222-2222-222222222222/shares"),
            ("PATCH", "/v1/shares/33333333-3333-3333-3333-333333333333"),
            ("PATCH", "/v1/workspaces/11111111-1111-1111-1111-111111111111/shares/33333333-3333-3333-3333-333333333333"),
        })
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = path;
            Assert.True(DiagnosticSanitizer.SuppressRequestDetails(context.Request), $"{method} {path}");
        }

        var listing = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        listing.Request.Method = "GET";
        listing.Request.Path = "/v1/shares";
        Assert.False(DiagnosticSanitizer.SuppressRequestDetails(listing.Request));

        var body = DiagnosticSanitizer.SanitizeBody(
            """{"accessCode":"plain-secret-123","label":"note"}""", "application/json", 4096);
        Assert.NotNull(body);
        Assert.DoesNotContain("plain-secret-123", body);
        Assert.Contains("[REDACTED]", body);
        Assert.True(DiagnosticSanitizer.IsSensitiveKey("accessCode"));

        var malformed = DiagnosticSanitizer.SanitizePlainText(
            """broken {"accessCode": "secret-pass", "code_hash": "hash-val", "other":""", 4096);
        Assert.NotNull(malformed);
        Assert.DoesNotContain("secret-pass", malformed);
        Assert.DoesNotContain("hash-val", malformed);
        Assert.Contains("\"accessCode\": \"[REDACTED]\"", malformed);
        Assert.Contains("\"code_hash\": \"[REDACTED]\"", malformed);
    }
}
