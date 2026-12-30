using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tests;

public sealed class FileLinkAuditLiveTests(SharedPostgresFixture postgres)
{
    [Fact]
    public async Task LinkAuditEnforcesContractScopesAndFailureModesAgainstPostgres()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.RentEmptyDatabaseAsync(ct);
        var directory = Directory.CreateTempSubdirectory("cairn-link-audit-");
        try
        {
            await using var live = await LiveCairn.StartAsync(database.ConnectionString, directory.FullName);
            var unknownWorkspace = Guid.NewGuid();
            using (var anonymous = await live.Client.GetAsync(
                       $"/v1/workspaces/{unknownWorkspace}/files/link-audit", ct))
                Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            await live.BootstrapAsync();
            var workspaces = await live.JsonAsync(HttpMethod.Get, "/v1/workspaces", HttpStatusCode.OK);
            var workspaceId = workspaces.GetProperty("defaultWorkspaceId").GetGuid();
            var created = await live.JsonAsync(HttpMethod.Post, "/v1/workspaces", HttpStatusCode.Created,
                new { name = "Cross workspace" });
            var otherWorkspaceId = created.GetProperty("id").GetGuid();

            Guid docsFolder, guideNode, noteNode, logoNode, htmlNode, deletedNode, hiddenNode, corruptNode;
            Guid nfcNode, otherDeleted, otherActive, workspaceRootId;
            var blobRoot = Path.Combine(directory.FullName, "blobs");
            await using (var db = database.CreateContext())
            {
                var root = await db.FileNodes.SingleAsync(
                    item => item.WorkspaceId == workspaceId && item.ParentId == null, ct);
                workspaceRootId = root.Id;
                var otherRoot = await db.FileNodes.SingleAsync(
                    item => item.WorkspaceId == otherWorkspaceId && item.ParentId == null, ct);

                docsFolder = await AddNodeAsync(db, blobRoot, workspaceId, root.Id, "Docs", FileNodeKind.Folder);
                var assetsFolder = await AddNodeAsync(db, blobRoot, workspaceId, root.Id, "Assets", FileNodeKind.Folder);
                noteNode = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "note.md",
                    FileNodeKind.Markdown, "[Back to guide](guide.md)\n");
                logoNode = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "logo.png",
                    FileNodeKind.Image, "PNG-BYTES");
                deletedNode = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "deleted.md",
                    FileNodeKind.Markdown, "# gone\n", deleted: true);
                var trash = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "trash",
                    FileNodeKind.Folder, deleted: true);
                hiddenNode = await AddNodeAsync(db, blobRoot, workspaceId, trash, "hidden.md",
                    FileNodeKind.Markdown, "# hidden\n");
                nfcNode = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "Café.md",
                    FileNodeKind.Markdown, "# cafe\n");
                corruptNode = await AddNodeAsync(db, blobRoot, workspaceId, root.Id, "corrupt.md",
                    FileNodeKind.Markdown, "# unreadable\n", writeBlob: false);
                otherActive = await AddNodeAsync(db, blobRoot, otherWorkspaceId, otherRoot.Id,
                    "shared.md", FileNodeKind.Markdown, "# shared\n");
                otherDeleted = await AddNodeAsync(db, blobRoot, otherWorkspaceId, otherRoot.Id,
                    "old.md", FileNodeKind.Markdown, "# old\n", deleted: true);

                var guide = new StringBuilder()
                    .AppendLine("# Guide")
                    .AppendLine("[Note](note.md) ![Logo](./logo.png)")
                    .AppendLine("[Missing](../missing.md#intro)")
                    .AppendLine("[Deleted](deleted.md)")
                    .AppendLine("[Hidden](trash/hidden.md)")
                    .AppendLine("![Folder](/Assets)")
                    .AppendLine("[Escape](../../outside.md)")
                    .AppendLine("[Bad escape](bad%ZZ.md)")
                    .AppendLine("[NFC](cafe%CC%81.md)")
                    .AppendLine($"[Deep valid](/knowledge/{workspaceId:D}/file/{noteNode:D})")
                    .AppendLine($"[Deep deleted](/knowledge/{workspaceId:D}/file/{deletedNode:D})")
                    .AppendLine($"[Deep missing](/knowledge/{workspaceId:D}/file/{Guid.NewGuid():D})")
                    .AppendLine($"[Deep root](/knowledge/{workspaceId:D}/file/{workspaceRootId:D})")
                    .AppendLine($"[Deep cross valid](/KNOWLEDGE/{otherWorkspaceId:D}/FILE/{otherActive:D}?mode=1#top)")
                    .AppendLine($"[Deep cross deleted](/knowledge/{otherWorkspaceId:D}/file/{otherDeleted:D})")
                    .AppendLine($"[Deep cross missing](/knowledge/{otherWorkspaceId:D}/file/{Guid.NewGuid():D})")
                    .AppendLine("[Ignored external](https://example.test/a.md)")
                    .AppendLine("[Ignored mail](mailto:owner@example.test)")
                    .AppendLine("[Ignored anchor](#top)")
                    .AppendLine("```markdown")
                    .AppendLine("[Fenced](fenced.md)")
                    .AppendLine("```")
                    .AppendLine("`[Inline](inline.md)`")
                    .ToString();
                guideNode = await AddNodeAsync(db, blobRoot, workspaceId, docsFolder, "guide.md",
                    FileNodeKind.Markdown, guide);

                htmlNode = await AddNodeAsync(db, blobRoot, workspaceId, root.Id, "page.html",
                    FileNodeKind.Html, """
                        <a href="/docs/note.md">Note</a>
                        <img src="/docs/logo.png">
                        <video src="missing.mp4"></video>
                        <script>var x = "<a href='script.md'>no</a>";</script>
                        <style>a { background: url(style.png); }</style>
                        <template><img src="template.png"></template>
                        <noscript><a href="noscript.md">no</a></noscript>
                        <a href="https://example.test">external</a>
                        """);
                await db.SaveChangesAsync(ct);
            }

            var basePath = $"/v1/workspaces/{workspaceId}/files/link-audit";
            using (var missingWorkspace = await live.Client.GetAsync(
                       $"/v1/workspaces/{unknownWorkspace}/files/link-audit?limit=abc&rootNodeId=not-a-guid", ct))
                Assert.Equal(HttpStatusCode.NotFound, missingWorkspace.StatusCode);

            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_scope",
                $"rootNodeId={Guid.Empty}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_scope",
                "rootNodeId=not-a-guid");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_scope",
                $"nodeId={Guid.Empty}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_scope",
                $"rootNodeId={docsFolder}&nodeId={noteNode}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_limit", "limit=0");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_limit", "limit=abc");
            await AssertErrorAsync(live, basePath, HttpStatusCode.BadRequest, "invalid_limit", "limit=1001");
            await AssertErrorAsync(live, basePath, HttpStatusCode.NotFound, null,
                $"rootNodeId={Guid.NewGuid()}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.NotFound, null,
                $"rootNodeId={deletedNode}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.NotFound, null,
                $"rootNodeId={hiddenNode}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.NotFound, null,
                $"nodeId={Guid.NewGuid()}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.NotFound, null,
                $"nodeId={deletedNode}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.UnprocessableEntity, "unsupported_node_kind",
                $"nodeId={docsFolder}");
            await AssertErrorAsync(live, basePath, HttpStatusCode.UnprocessableEntity, "unsupported_node_kind",
                $"nodeId={logoNode}");

            var audit = await live.JsonAsync(HttpMethod.Get, basePath, HttpStatusCode.OK);
            using (var headersResponse = await live.Client.GetAsync(basePath, ct))
            {
                Assert.Equal(HttpStatusCode.OK, headersResponse.StatusCode);
                Assert.Contains("no-store", headersResponse.Headers.CacheControl!.ToString());
                Assert.Equal("nosniff", Assert.Single(headersResponse.Headers.GetValues("X-Content-Type-Options")));
            }
            Assert.Equal(workspaceId, audit.GetProperty("workspaceId").GetGuid());
            Assert.Equal("workspace", audit.GetProperty("scope").GetString());
            Assert.Equal(JsonValueKind.Null, audit.GetProperty("rootNodeId").ValueKind);
            Assert.Equal(5, audit.GetProperty("scannedDocuments").GetInt32());
            Assert.Equal(20, audit.GetProperty("totalLinksChecked").GetInt32());
            Assert.Equal(8, audit.GetProperty("validLinkCount").GetInt32());
            Assert.Equal(12, audit.GetProperty("brokenLinkCount").GetInt32());
            Assert.False(audit.GetProperty("truncated").GetBoolean());
            Assert.Empty(audit.GetProperty("validLinks").EnumerateArray());
            Assert.Empty(audit.GetProperty("backlinks").EnumerateArray());
            var unreadable = Assert.Single(audit.GetProperty("unreadableNodes").EnumerateArray());
            Assert.Equal(corruptNode, unreadable.GetProperty("nodeId").GetGuid());
            Assert.Equal("corrupt.md", unreadable.GetProperty("path").GetString());
            Assert.Equal("blob_missing", unreadable.GetProperty("reason").GetString());

            var broken = audit.GetProperty("brokenLinks").EnumerateArray().ToArray();
            Assert.Equal(12, broken.Length);
            var keys = broken.Select(item => (
                item.GetProperty("sourcePath").GetString()!,
                item.GetProperty("rawTarget").GetString()!,
                item.GetProperty("linkKind").GetString()!)).ToArray();
            Assert.Equal(keys.OrderBy(item => item.Item1, StringComparer.Ordinal)
                .ThenBy(item => item.Item2, StringComparer.Ordinal)
                .ThenBy(item => item.Item3, StringComparer.Ordinal), keys);
            var byTarget = broken.ToDictionary(item => item.GetProperty("rawTarget").GetString()!);
            Assert.Equal("missing.md", byTarget["../missing.md#intro"].GetProperty("resolvedPath").GetString());
            Assert.Equal("target_not_found", byTarget["../missing.md#intro"].GetProperty("reason").GetString());
            Assert.Equal("target_deleted", byTarget["deleted.md"].GetProperty("reason").GetString());
            Assert.Equal("target_deleted", byTarget["trash/hidden.md"].GetProperty("reason").GetString());
            Assert.Equal("kind_mismatch", byTarget["/Assets"].GetProperty("reason").GetString());
            Assert.Equal("Assets", byTarget["/Assets"].GetProperty("resolvedPath").GetString());
            Assert.Equal("path_escapes_root", byTarget["../../outside.md"].GetProperty("reason").GetString());
            Assert.Equal("invalid_path", byTarget["bad%ZZ.md"].GetProperty("reason").GetString());
            Assert.Equal("target_deleted",
                byTarget[$"/knowledge/{workspaceId:D}/file/{deletedNode:D}"].GetProperty("reason").GetString());
            Assert.Equal("target_not_found",
                byTarget[$"/knowledge/{workspaceId:D}/file/{workspaceRootId:D}"].GetProperty("reason").GetString());
            Assert.Equal(2, broken.Count(item =>
                item.GetProperty("rawTarget").GetString()!.StartsWith(
                    $"/knowledge/{workspaceId:D}/file/", StringComparison.Ordinal)
                && item.GetProperty("reason").GetString() == "target_not_found"));
            Assert.Equal("target_deleted",
                byTarget[$"/knowledge/{otherWorkspaceId:D}/file/{otherDeleted:D}"].GetProperty("reason").GetString());
            Assert.Equal(1, broken.Count(item =>
                item.GetProperty("rawTarget").GetString()!.StartsWith(
                    $"/knowledge/{otherWorkspaceId:D}/file/", StringComparison.Ordinal)
                && item.GetProperty("reason").GetString() == "target_not_found"));
            Assert.Equal("target_not_found", byTarget["missing.mp4"].GetProperty("reason").GetString());
            Assert.Equal("missing.mp4", byTarget["missing.mp4"].GetProperty("resolvedPath").GetString());
            Assert.DoesNotContain(broken, item => item.GetProperty("rawTarget").GetString()!
                .StartsWith("https://", StringComparison.OrdinalIgnoreCase));

            var detailed = await live.JsonAsync(HttpMethod.Get, basePath + "?includeValid=true&limit=2",
                HttpStatusCode.OK);
            Assert.Equal(2, detailed.GetProperty("brokenLinks").GetArrayLength());
            Assert.Equal(2, detailed.GetProperty("validLinks").GetArrayLength());
            Assert.True(detailed.GetProperty("truncated").GetBoolean());
            Assert.Equal(8, detailed.GetProperty("validLinkCount").GetInt32());
            Assert.Equal(12, detailed.GetProperty("brokenLinkCount").GetInt32());
            var backlinks = detailed.GetProperty("backlinks").EnumerateArray().ToArray();
            Assert.NotEmpty(backlinks);
            Assert.Equal(backlinks.OrderByDescending(item => item.GetProperty("incomingCount").GetInt32())
                .ThenBy(item => item.GetProperty("targetPath").GetString(), StringComparer.Ordinal)
                .Select(item => item.GetProperty("targetPath").GetString()),
                backlinks.Select(item => item.GetProperty("targetPath").GetString()));
            Assert.Equal("Docs/note.md", backlinks[0].GetProperty("targetPath").GetString());
            Assert.Equal(3, backlinks[0].GetProperty("incomingCount").GetInt32());
            var logoBacklink = Assert.Single(backlinks,
                item => item.GetProperty("targetPath").GetString() == "Docs/logo.png");
            Assert.Equal(2, logoBacklink.GetProperty("incomingCount").GetInt32());
            var logoSources = logoBacklink.GetProperty("sources").EnumerateArray()
                .Select(item => item.GetProperty("sourcePath").GetString()).ToArray();
            Assert.Equal(["Docs/guide.md", "page.html"], logoSources);

            var unlimited = await live.JsonAsync(HttpMethod.Get, basePath + "?includeValid=true&limit=1000",
                HttpStatusCode.OK);
            Assert.False(unlimited.GetProperty("truncated").GetBoolean());
            Assert.Equal(12, unlimited.GetProperty("brokenLinks").GetArrayLength());
            Assert.Equal(8, unlimited.GetProperty("validLinks").GetArrayLength());
            var validLinks = unlimited.GetProperty("validLinks").EnumerateArray().ToArray();
            Assert.Equal(validLinks.Select(item => (
                    item.GetProperty("sourcePath").GetString()!,
                    item.GetProperty("rawTarget").GetString()!,
                    item.GetProperty("targetPath").GetString()!)),
                validLinks.OrderBy(item => item.GetProperty("sourcePath").GetString(), StringComparer.Ordinal)
                    .ThenBy(item => item.GetProperty("rawTarget").GetString(), StringComparer.Ordinal)
                    .ThenBy(item => item.GetProperty("targetPath").GetString(), StringComparer.Ordinal)
                    .Select(item => (
                        item.GetProperty("sourcePath").GetString()!,
                        item.GetProperty("rawTarget").GetString()!,
                        item.GetProperty("targetPath").GetString()!)));
            var validByTarget = validLinks.ToDictionary(item => item.GetProperty("rawTarget").GetString()!);
            Assert.Equal("Docs/Café.md", validByTarget["cafe%CC%81.md"].GetProperty("targetPath").GetString());
            Assert.Equal(nfcNode, validByTarget["cafe%CC%81.md"].GetProperty("targetNodeId").GetGuid());
            var crossValid = validByTarget[$"/KNOWLEDGE/{otherWorkspaceId:D}/FILE/{otherActive:D}?mode=1#top"];
            Assert.False(crossValid.GetProperty("targetNodeId").GetGuid() == Guid.Empty);
            Assert.Equal("shared.md", crossValid.GetProperty("targetPath").GetString());
            Assert.Equal(otherWorkspaceId, crossValid.GetProperty("targetWorkspaceId").GetGuid());

            var subtree = await live.JsonAsync(HttpMethod.Get,
                $"{basePath}?rootNodeId={docsFolder}&includeValid=true", HttpStatusCode.OK);
            Assert.Equal("subtree", subtree.GetProperty("scope").GetString());
            Assert.Equal(docsFolder, subtree.GetProperty("rootNodeId").GetGuid());
            Assert.Equal(3, subtree.GetProperty("scannedDocuments").GetInt32());

            var singleSubtree = await live.JsonAsync(HttpMethod.Get,
                $"{basePath}?rootNodeId={noteNode}&includeValid=true", HttpStatusCode.OK);
            Assert.Equal("subtree", singleSubtree.GetProperty("scope").GetString());
            Assert.Equal(1, singleSubtree.GetProperty("scannedDocuments").GetInt32());
            Assert.Equal(1, singleSubtree.GetProperty("validLinkCount").GetInt32());

            var node = await live.JsonAsync(HttpMethod.Get,
                $"{basePath}?nodeId={htmlNode}&includeValid=true", HttpStatusCode.OK);
            Assert.Equal("node", node.GetProperty("scope").GetString());
            Assert.Equal(htmlNode, node.GetProperty("rootNodeId").GetGuid());
            Assert.Equal(1, node.GetProperty("scannedDocuments").GetInt32());
            Assert.Equal(2, node.GetProperty("validLinkCount").GetInt32());
            Assert.Equal(1, node.GetProperty("brokenLinkCount").GetInt32());
            Assert.Equal("missing.mp4", Assert.Single(node.GetProperty("brokenLinks").EnumerateArray())
                .GetProperty("rawTarget").GetString());

            // Archiving the other workspace removes its readability for cross-space deep links.
            await live.JsonAsync(HttpMethod.Post, $"/v1/workspaces/{otherWorkspaceId}/archive",
                HttpStatusCode.NoContent);
            var afterArchive = await live.JsonAsync(HttpMethod.Get,
                $"{basePath}?nodeId={guideNode}", HttpStatusCode.OK);
            Assert.Contains(afterArchive.GetProperty("brokenLinks").EnumerateArray(),
                item => item.GetProperty("rawTarget").GetString()!.StartsWith(
                    $"/KNOWLEDGE/{otherWorkspaceId:D}/FILE/", StringComparison.Ordinal)
                    && item.GetProperty("reason").GetString() == "target_not_found");

            await using (var db = database.CreateContext())
            {
                const string auditPath = "/v1/workspaces/{workspaceId:guid}/files/link-audit";
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!wait.IsCancellationRequested)
                {
                    var recorded = await db.AuditEvents.FirstOrDefaultAsync(
                        item => item.Path == auditPath
                            && item.StatusCode == 200 && item.ResultCount == 20, wait.Token);
                    if (recorded is not null)
                    {
                        Assert.Equal("workspace", recorded.ResourceType);
                        Assert.Equal(workspaceId, recorded.WorkspaceId);
                        break;
                    }
                    await Task.Delay(50, wait.Token);
                }
                Assert.True(await db.AuditEvents.AnyAsync(
                    item => item.Path == auditPath
                        && item.StatusCode == 200 && item.ResultCount == 20, ct));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task AssertErrorAsync(LiveCairn live, string path, HttpStatusCode status,
        string? error, string query)
    {
        using var response = await live.Client.GetAsync($"{path}?{query}");
        var payload = await LiveCairn.ReadJsonAsync(response, status);
        if (error is not null) Assert.Equal(error, payload.GetProperty("error").GetString());
    }

    private static async Task<Guid> AddNodeAsync(
        CairnDbContext db, string blobRoot, Guid workspaceId, Guid? parentId, string name,
        FileNodeKind kind, string? content = null, bool writeBlob = true, bool deleted = false)
    {
        var nodeId = Guid.NewGuid();
        var node = new FileNode
        {
            Id = nodeId,
            WorkspaceId = workspaceId,
            ParentId = parentId,
            Name = name,
            NormalizedName = FilePath.Normalize(name),
            Kind = kind,
            CreatedAt = DateTimeOffset.UtcNow,
            DeletedAt = deleted ? DateTimeOffset.UtcNow : null
        };
        if (content is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var blobKey = $"file/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
            var revision = new FileRevision
            {
                Id = Guid.NewGuid(),
                FileNodeId = nodeId,
                AuthorUserId = LocalOwner.OwnerId,
                RevisionNumber = 1,
                SourceKind = "api",
                ContentType = kind switch
                {
                    FileNodeKind.Html => "text/html",
                    FileNodeKind.Image => "image/png",
                    _ => "text/markdown"
                },
                BlobKey = blobKey,
                Length = bytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                CreatedAt = DateTimeOffset.UtcNow
            };
            node.CurrentRevisionId = revision.Id;
            db.FileRevisions.Add(revision);
            if (writeBlob)
            {
                var fullPath = Path.Combine(blobRoot, blobKey.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllBytesAsync(fullPath, bytes);
            }
            else
            {
                var fullPath = Path.Combine(blobRoot, blobKey.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            }
        }
        db.FileNodes.Add(node);
        return nodeId;
    }
}
