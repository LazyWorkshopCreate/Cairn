using System.Text;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Microsoft.AspNetCore.WebUtilities;

namespace Cairn.Server.Tests;

public sealed class UnifiedSearchUnitTests
{
    [Fact]
    public void CursorEncodeDecodeRoundTripPreservesAllFiveParts()
    {
        var updatedAt = new DateTimeOffset(2026, 12, 20, 10, 30, 45, 123, TimeSpan.Zero);
        var snapshotNow = new DateTimeOffset(2026, 12, 20, 12, 0, 0, 456, TimeSpan.Zero);
        var id = Guid.NewGuid();
        var rawScore = 12.3456789123;

        var token = UnifiedSearchService.EncodeCursor(rawScore, updatedAt, id, snapshotNow);
        Assert.True(UnifiedSearchService.TryDecodeCursor(token, out var decoded));
        Assert.Equal(12.345679, decoded.Score);
        Assert.Equal(updatedAt.ToUniversalTime(), decoded.UpdatedAt);
        Assert.Equal(id, decoded.Id);
        Assert.Equal(snapshotNow.ToUniversalTime(), decoded.SnapshotNow);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!!!")]
    public void CursorRejectsNullBlankOrInvalidBase64(string? bad)
    {
        Assert.False(UnifiedSearchService.TryDecodeCursor(bad, out _));
    }

    [Fact]
    public void CursorRejectsMalformedPayloadsIncludingFourPartLegacy()
    {
        var id = Guid.NewGuid().ToString("N");
        var ticks = DateTimeOffset.UtcNow.Ticks;
        string[] invalidPayloads =
        [
            $"v1|1.5|{ticks}|{id}", // 4-part rejected (strictly 5-part required)
            $"v2|1.5|{ticks}|{id}|{ticks}", // wrong version
            $"v1|1.5|{ticks}|{id}|{ticks}|extra", // too many parts
            $"v1|NaN|{ticks}|{id}|{ticks}",
            $"v1|Infinity|{ticks}|{id}|{ticks}",
            $"v1|-Infinity|{ticks}|{id}|{ticks}",
            $"v1|1.5|-1|{id}|{ticks}", // negative ticks
            $"v1|1.5|{ticks}|not-a-guid|{ticks}",
            $"v1|1.5|{ticks}|{Guid.NewGuid():D}|{ticks}", // must be N format
            $"v1|1.5|{ticks}|{id}|-1", // invalid snapshotNow ticks
            $"v1|1.5|{ticks}|{id}|abc"
        ];

        foreach (var payload in invalidPayloads)
        {
            var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
            Assert.False(UnifiedSearchService.TryDecodeCursor(encoded, out _), $"Expected rejection for: {payload}");
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("workspace", true)]
    [InlineData("WORKSPACE", true)]
    [InlineData("project", true)]
    [InlineData("Project", true)]
    [InlineData("requirement", true)]
    [InlineData("task", true)]
    [InlineData("document", true)]
    [InlineData("DOCUMENT", true)]
    [InlineData("markdown", true)]
    [InlineData("html", true)]
    [InlineData("image", true)]
    [InlineData("asset", true)]
    [InlineData("site", true)]
    [InlineData("folder", false)]
    [InlineData("unknown", false)]
    [InlineData("user", false)]
    public void TypeFilterValidationHandlesCaseInsensitivityAndRejectsUnknowns(string? input, bool expected)
    {
        Assert.Equal(expected, UnifiedSearchService.IsValidTypeFilter(input));
    }

    [Fact]
    public void TypeResolutionMapsDocumentAndFileKindsCorrectly()
    {
        Assert.Equal(SearchDocumentTypes.All, UnifiedSearchService.ResolveResourceTypes(null));
        Assert.Equal([SearchDocumentTypes.Document], UnifiedSearchService.ResolveResourceTypes("document"));
        Assert.Null(UnifiedSearchService.ResolveFileKindFilter("document"));

        Assert.Equal([SearchDocumentTypes.Document], UnifiedSearchService.ResolveResourceTypes("markdown"));
        Assert.Equal(FileNodeKind.Markdown, UnifiedSearchService.ResolveFileKindFilter("markdown"));

        Assert.Equal([SearchDocumentTypes.Document], UnifiedSearchService.ResolveResourceTypes("html"));
        Assert.Equal(FileNodeKind.Html, UnifiedSearchService.ResolveFileKindFilter("html"));

        Assert.Equal([SearchDocumentTypes.Asset], UnifiedSearchService.ResolveResourceTypes("image"));
        Assert.Equal(FileNodeKind.Image, UnifiedSearchService.ResolveFileKindFilter("image"));

        Assert.Equal([SearchDocumentTypes.Asset], UnifiedSearchService.ResolveResourceTypes("asset"));
        Assert.Equal(FileNodeKind.Asset, UnifiedSearchService.ResolveFileKindFilter("asset"));

        Assert.Equal([SearchDocumentTypes.Project], UnifiedSearchService.ResolveResourceTypes("project"));
        Assert.Equal([SearchDocumentTypes.Requirement], UnifiedSearchService.ResolveResourceTypes("requirement"));
        Assert.Equal([SearchDocumentTypes.Task], UnifiedSearchService.ResolveResourceTypes("task"));
        Assert.Equal([SearchDocumentTypes.Site], UnifiedSearchService.ResolveResourceTypes("site"));
    }

    [Fact]
    public void RoundScoreUsesSixDecimalPlacesAwayFromZero()
    {
        Assert.Equal(1.234568, UnifiedSearchService.RoundScore(1.2345675));
        Assert.Equal(1.234567, UnifiedSearchService.RoundScore(1.2345674));
        Assert.Equal(0.0, UnifiedSearchService.RoundScore(0.0));
    }

    [Fact]
    public void BuildSnippetCentersAroundMatchedTermAndIsPlainText()
    {
        Assert.Null(UnifiedSearchService.BuildSnippet(null, ["alpha"]));
        Assert.Null(UnifiedSearchService.BuildSnippet("   \n\t  ", ["alpha"]));

        var shortText = "Hello   world\nfrom Cairn <script>alert(1)</script>";
        var shortSnippet = UnifiedSearchService.BuildSnippet(shortText, ["cairn"], 100);
        Assert.Equal("Hello world from Cairn <script>alert(1)</script>", shortSnippet);

        var longPrefix = new string('a', 180) + " ";
        var longSuffix = " " + new string('b', 180);
        var longText = longPrefix + "关键锁定策略" + longSuffix;
        var snippet = UnifiedSearchService.BuildSnippet(longText, ["锁定"], 80);
        Assert.NotNull(snippet);
        Assert.Contains("锁定", snippet);
        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.True(snippet.Length <= 82);

        var noMatchSnippet = UnifiedSearchService.BuildSnippet(new string('x', 300), ["missing"], 50);
        Assert.NotNull(noMatchSnippet);
        Assert.EndsWith("…", noMatchSnippet);
        Assert.Equal(51, noMatchSnippet.Length);
    }

    [Fact]
    public void ExtractHighlightTermsDeduplicatesAndNormalizesMixedQueries()
    {
        var terms = CjkBigramSearchTokenizer.Default.ExtractHighlightTerms("站点 权限 PROJ-123 proj-123 锁");
        Assert.Equal(["站点", "权限", "proj-123", "锁"], terms);
    }
}
