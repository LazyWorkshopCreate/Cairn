using System.Text;
using Cairn.Server.Files;

namespace Cairn.Server.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class FileLinkAuditTests
{
    private static readonly Guid Workspace = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherWorkspace = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void MarkdownExtractionSkipsFencedIndentedAndInlineCodeAndRawHtml()
    {
        const string markdown = """
            # Guide

            [Guide](guide.md) and ![Logo](./logo.png)

            `code [not-a-link.md](x.md)`

            ```markdown
            [fenced](fenced.md)
            ![fenced-image](fenced.png)
            ```

                [indented](indented.md)

            <a href="raw.html">raw</a>
            """;
        var links = FileLinkAuditService.ExtractLinks(markdown, FileNodeKind.Markdown);
        Assert.Equal(
            [("guide.md", "link"), ("./logo.png", "media")],
            links.Select(item => (item.RawTarget, item.LinkKind)).ToArray());
    }

    [Fact]
    public void HtmlExtractionIgnoresNonContentContainersAndCollectsLinksAndMedia()
    {
        const string html = """
            <html><body>
            <a href="guide.md">Guide</a>
            <img src="./logo.png">
            <video src="clip.mp4"></video>
            <audio src="tone.mp3"></audio>
            <source src="stream.m4a">
            <script>var x = "<a href='script.md'>no</a>";</script>
            <style>a { background: url(style.png); }</style>
            <template><a href="template.md">no</a></template>
            <noscript><img src="noscript.png"></noscript>
            </body></html>
            """;
        var links = FileLinkAuditService.ExtractLinks(html, FileNodeKind.Html);
        Assert.Equal(
            [("guide.md", "link"), ("./logo.png", "media"), ("clip.mp4", "media"),
                ("tone.mp3", "media"), ("stream.m4a", "media")],
            links.Select(item => (item.RawTarget, item.LinkKind)).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#intro")]
    [InlineData("#section?x=1")]
    [InlineData("mailto:owner@example.com")]
    [InlineData("MAILTO:owner@example.com")]
    [InlineData("tel:+8613800000000")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("javascript:alert(1)")]
    [InlineData("blob:https://example.test/uuid")]
    [InlineData("http://example.com/a.md")]
    [InlineData("https://example.com/a.md")]
    [InlineData("HTTPS://EXAMPLE.COM/a.md")]
    public void IgnoredTargetsAreExcludedBeforeCounting(string rawTarget) =>
        Assert.True(FileLinkAuditService.IsIgnoredTarget(rawTarget));

    [Theory]
    [InlineData("/knowledge/11111111-1111-1111-1111-111111111111/file/33333333-3333-3333-3333-333333333333", true)]
    [InlineData("/KNOWLEDGE/11111111-1111-1111-1111-111111111111/FILE/33333333-3333-3333-3333-333333333333?mode=preview#top", true)]
    [InlineData("/knowledge/11111111-1111-1111-1111-111111111111/file/33333333-3333-3333-3333-333333333333#top", true)]
    [InlineData("/knowledge/11111111-1111-1111-1111-111111111111/file/not-a-guid", false)]
    [InlineData("/knowledge/11111111-1111-1111-1111-111111111111/file/33333333-3333-3333-3333-333333333333/extra", false)]
    [InlineData("knowledge/11111111-1111-1111-1111-111111111111/file/33333333-3333-3333-3333-333333333333", false)]
    [InlineData("/other/11111111-1111-1111-1111-111111111111/file/33333333-3333-3333-3333-333333333333", false)]
    public void DeepLinkParsingRecognizesOnlyCanonicalInternalLinks(string rawTarget, bool expected)
    {
        var parsed = FileLinkAuditService.TryParseDeepLink(rawTarget, out var targetWorkspace, out var targetNode);
        Assert.Equal(expected, parsed);
        if (expected)
        {
            Assert.Equal(Workspace, targetWorkspace);
            Assert.Equal(Guid.Parse("33333333-3333-3333-3333-333333333333"), targetNode);
        }
    }

    [Fact]
    public void RelativePathDecodingHandlesFragmentsQueriesAndEscapes()
    {
        var source = new[] { "docs", "guide.md" };
        var decoded = FileLinkAuditService.ResolveRelativePath(source, "../%E4%B8%AD%E6%96%87%20intro.md?mode=1#intro");
        Assert.Equal(FileLinkAuditRelativeStatus.Resolved, decoded.Status);
        Assert.Equal("中文 intro.md", decoded.ResolvedPath);
        Assert.Equal(["中文 intro.md"], decoded.Segments!);

        var rootRelative = FileLinkAuditService.ResolveRelativePath(source, "/docs/logo.png#top");
        Assert.Equal("docs/logo.png", rootRelative.ResolvedPath);

        var dotSegments = FileLinkAuditService.ResolveRelativePath(source, "./images/../logo.png#top");
        Assert.Equal("docs/logo.png", dotSegments.ResolvedPath);

        Assert.Equal(FileLinkAuditRelativeStatus.PathEscapesRoot,
            FileLinkAuditService.ResolveRelativePath(["guide.md"], "../../secret.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.PathEscapesRoot,
            FileLinkAuditService.ResolveRelativePath(source, "/../secret.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.InvalidPath,
            FileLinkAuditService.ResolveRelativePath(source, "bad%ZZ.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.InvalidPath,
            FileLinkAuditService.ResolveRelativePath(source, "a%2Fb.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.InvalidPath,
            FileLinkAuditService.ResolveRelativePath(source, "a%5Cb.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.InvalidPath,
            FileLinkAuditService.ResolveRelativePath(source, "./").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.InvalidPath,
            FileLinkAuditService.ResolveRelativePath(source, "C:/secret.md").Status);
        Assert.Equal(FileLinkAuditRelativeStatus.Ignored,
            FileLinkAuditService.ResolveRelativePath(source, "https://example.test/a.md").Status);
    }

    [Fact]
    public void TreeMatchingUsesNfcCaseInsensitiveNamesAndDetectsDeletedAndKindMismatch()
    {
        var root = new FileLinkAuditNode(Guid.NewGuid(), null, "", FileNodeKind.Folder, null, false);
        var docs = new FileLinkAuditNode(Guid.NewGuid(), root.Id, "Docs", FileNodeKind.Folder, null, false);
        var folder = new FileLinkAuditNode(Guid.NewGuid(), docs.Id, "Assets", FileNodeKind.Folder, null, false);
        var composed = "Café.md";
        var decomposed = "Cafe\u0301.md";
        var note = new FileLinkAuditNode(Guid.NewGuid(), docs.Id, composed, FileNodeKind.Markdown,
            Guid.NewGuid(), false);
        var deleted = new FileLinkAuditNode(Guid.NewGuid(), docs.Id, "gone.md", FileNodeKind.Markdown,
            Guid.NewGuid(), true);
        var deletedParent = new FileLinkAuditNode(Guid.NewGuid(), docs.Id, "trash", FileNodeKind.Folder, null, true);
        var descendantOfDeleted = new FileLinkAuditNode(Guid.NewGuid(), deletedParent.Id, "hidden.md",
            FileNodeKind.Markdown, Guid.NewGuid(), false);

        var tree = FileLinkAuditTree.Build([root, docs, folder, note, deleted, deletedParent, descendantOfDeleted]);

        var nfcMatch = tree.MatchPath(["docs", decomposed], FileLinkAuditService.LinkKind);
        Assert.Null(nfcMatch.Reason);
        Assert.Equal(note.Id, nfcMatch.TargetNodeId);
        Assert.Equal("Docs/Café.md", nfcMatch.TargetPath);
        Assert.Equal("DOCS/CAFÉ.MD", FileLinkAuditService.NormalizePath(["docs", decomposed]));

        var kindMismatch = tree.MatchPath(["docs", "assets"], FileLinkAuditService.MediaKind);
        Assert.Equal(FileLinkAuditService.ReasonKindMismatch, kindMismatch.Reason);
        Assert.Equal("Docs/Assets", kindMismatch.ResolvedPath);
        Assert.Null(tree.MatchPath(["docs", "assets"], FileLinkAuditService.LinkKind).Reason);

        Assert.Equal(FileLinkAuditService.ReasonTargetDeleted,
            tree.MatchPath(["docs", "GONE.MD"], FileLinkAuditService.LinkKind).Reason);
        Assert.Equal(FileLinkAuditService.ReasonTargetDeleted,
            tree.MatchPath(["docs", "trash", "hidden.md"], FileLinkAuditService.LinkKind).Reason);
        Assert.Equal(FileLinkAuditService.ReasonTargetNotFound,
            tree.MatchPath(["docs", "missing.md"], FileLinkAuditService.LinkKind).Reason);
    }

    [Fact]
    public void DeepLinkResolutionValidatesSameAndCrossWorkspaceAccessAndActiveChains()
    {
        var root = new FileLinkAuditNode(Guid.NewGuid(), null, "", FileNodeKind.Folder, null, false);
        var targetId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        var currentTree = FileLinkAuditTree.Build([
            root,
            new FileLinkAuditNode(targetId, root.Id, "target.md", FileNodeKind.Markdown, Guid.NewGuid(), false),
            new FileLinkAuditNode(deletedId, root.Id, "old.md", FileNodeKind.Markdown, Guid.NewGuid(), true)
        ]);
        var otherRoot = new FileLinkAuditNode(Guid.NewGuid(), null, "", FileNodeKind.Folder, null, false);
        var otherActive = Guid.NewGuid();
        var otherDeletedParent = new FileLinkAuditNode(Guid.NewGuid(), otherRoot.Id, "archive",
            FileNodeKind.Folder, null, true);
        var otherHidden = Guid.NewGuid();
        var otherTree = FileLinkAuditTree.Build([
            otherRoot,
            new FileLinkAuditNode(otherActive, otherRoot.Id, "shared.md", FileNodeKind.Markdown, Guid.NewGuid(), false),
            otherDeletedParent,
            new FileLinkAuditNode(otherHidden, otherDeletedParent.Id, "hidden.md", FileNodeKind.Markdown, Guid.NewGuid(), false)
        ]);
        var readable = new Dictionary<Guid, FileLinkAuditTree> { [OtherWorkspace] = otherTree };
        var empty = new Dictionary<Guid, FileLinkAuditTree>();

        var sameValid = FileLinkAuditTree.MatchDeepLink(Workspace, targetId, Workspace, currentTree, empty);
        Assert.Null(sameValid.Reason);
        Assert.Equal("target.md", sameValid.TargetPath);
        Assert.Equal(FileLinkAuditService.ReasonTargetDeleted,
            FileLinkAuditTree.MatchDeepLink(Workspace, deletedId, Workspace, currentTree, empty).Reason);
        Assert.Equal(FileLinkAuditService.ReasonTargetNotFound,
            FileLinkAuditTree.MatchDeepLink(Workspace, Guid.NewGuid(), Workspace, currentTree, empty).Reason);

        var crossValid = FileLinkAuditTree.MatchDeepLink(OtherWorkspace, otherActive, Workspace, currentTree, readable);
        Assert.Null(crossValid.Reason);
        Assert.Equal(otherActive, crossValid.TargetNodeId);
        Assert.Equal("shared.md", crossValid.TargetPath);
        Assert.Equal(FileLinkAuditService.ReasonTargetDeleted,
            FileLinkAuditTree.MatchDeepLink(OtherWorkspace, otherHidden, Workspace, currentTree, readable).Reason);
        Assert.Equal(FileLinkAuditService.ReasonTargetNotFound,
            FileLinkAuditTree.MatchDeepLink(OtherWorkspace, otherActive, Workspace, currentTree, empty).Reason);
    }

    [Fact]
    public void TreeBuildRejectsBrokenAncestorChainsAndCycles()
    {
        var id = Guid.NewGuid();
        var orphan = new FileLinkAuditNode(id, Guid.NewGuid(), "orphan.md", FileNodeKind.Markdown,
            Guid.NewGuid(), false);
        var cyclic = new FileLinkAuditNode(Guid.NewGuid(), id, "cycle.md", FileNodeKind.Markdown,
            Guid.NewGuid(), false);
        // Build a real cycle by making the orphan point to the cyclic node via With.
        var loop = orphan with { ParentId = cyclic.Id };
        var tree = FileLinkAuditTree.Build([loop, cyclic]);
        Assert.False(tree.Nodes[id].IsActive);
        Assert.Empty(tree.ActiveByPath);
        Assert.Empty(tree.InactivePaths);
    }

    [Fact]
    public void NormalizePathUsesUnicodeNfcAndInvariantUppercase()
    {
        var decomposed = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes("cafe\u0301.md"));
        Assert.Equal("CAFÉ.MD", FileLinkAuditService.NormalizePath([decomposed]));
    }
}
