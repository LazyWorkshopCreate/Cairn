using Cairn.Server.Indexing;

namespace Cairn.Server.Tests;

public sealed class CjkBigramSearchTokenizerTests
{
    private readonly CjkBigramSearchTokenizer tokenizer = CjkBigramSearchTokenizer.Default;

    [Fact]
    public void TokenizesChineseSingleTwoThreeFourLongPhrasesAndTrailingUnigram()
    {
        Assert.Equal("锁", tokenizer.BuildIndexTokens("锁"));
        Assert.Equal(["权限", "限"], tokenizer.BuildIndexTokens("权限").Split(' '));
        Assert.Equal(["死锁", "锁"], tokenizer.BuildIndexTokens("死锁").Split(' '));

        var three = tokenizer.BuildIndexTokens("数据库").Split(' ');
        Assert.Equal(["数据", "据库", "数据库", "库"], three);

        var four = tokenizer.BuildIndexTokens("权限控制").Split(' ');
        Assert.Equal(["权限", "限控", "控制", "权限控制", "制"], four);

        var longPhrase = tokenizer.BuildIndexTokens("分布式事务一致性校验").Split(' ');
        Assert.Contains("分布", longPhrase);
        Assert.Contains("布式", longPhrase);
        Assert.Contains("校验", longPhrase);
        Assert.Equal("验", longPhrase[^1]);
        Assert.DoesNotContain("分布式事务一致性校验", longPhrase);

        // MINOR 1: repeated bigrams stay in the primary sequential stream for exact phrase adjacency.
        var repeatedBigram = tokenizer.BuildIndexTokens("测试测试").Split(' ');
        Assert.Equal(["测试", "试测", "测试", "测试测试", "试"], repeatedBigram);
    }

    [Fact]
    public void PreservesPrimarySequentialOrderBeforeDeferredSupplementaryTokens()
    {
        var mixed = tokenizer.BuildIndexTokens("PROJ-123 status").Split(' ');
        Assert.Equal(["proj-123", "status", "proj", "123"], mixed);

        var cjkPhrase = tokenizer.BuildIndexTokens("锁定 系统").Split(' ');
        Assert.Equal(["锁定", "系统", "定", "统"], cjkPhrase);

        var tokens = tokenizer.BuildIndexTokens("需求 PROJ-123 v0.1.0-rc.1 HTTP_429 PostgreSQL18 站点/docs/guide").Split(' ');
        Assert.Contains("需求", tokens);
        Assert.Contains("proj-123", tokens);
        Assert.Contains("proj", tokens);
        Assert.Contains("123", tokens);
        Assert.Contains("v0.1.0-rc.1", tokens);
        Assert.Contains("v0.1.0", tokens);
        Assert.Contains("rc.1", tokens);
        Assert.Contains("http_429", tokens);
        Assert.Contains("http", tokens);
        Assert.Contains("429", tokens);
        Assert.Contains("postgresql18", tokens);
        Assert.Contains("站点", tokens);
        Assert.Contains("docs/guide", tokens);
        Assert.Contains("docs", tokens);
        Assert.Contains("guide", tokens);
    }

    [Fact]
    public void NormalizesNfkcFullwidthAndStripsZeroWidthAndControlChars()
    {
        var input = "ＰＲＯＪ－１２３\u200B\u200C\uFEFF\u0007\t需求\u0000管理";
        var tokens = tokenizer.BuildIndexTokens(input).Split(' ');
        Assert.Contains("proj-123", tokens);
        Assert.Contains("proj", tokens);
        Assert.Contains("123", tokens);
        Assert.Contains("需求", tokens);
        Assert.Contains("管理", tokens);
        Assert.DoesNotContain(tokens, t => t.Contains('\u200B') || t.Contains('\u200C') || t.Contains('\uFEFF') || t.Contains('\0'));
    }

    [Fact]
    public void BuildTsQueryHandlesSinglePrefixMultiMixedAndExactPhrase()
    {
        Assert.Equal("'锁':*", tokenizer.BuildTsQuery("锁"));
        Assert.Equal("'站点' & '权限'", tokenizer.BuildTsQuery("站点 权限"));
        Assert.Equal("'数据' & '据库'", tokenizer.BuildTsQuery("数据库"));
        Assert.Equal("'proj-123' & 'v0.1.0-rc.1'", tokenizer.BuildTsQuery("PROJ-123 v0.1.0-rc.1"));
        Assert.Equal("'权限' & '限控' & '控制'", tokenizer.BuildTsQuery("权限控制"));
        Assert.Equal("'站点' <-> '权限'", tokenizer.BuildTsQuery("站点 权限", exactPhrase: true));
        Assert.Equal("'proj-123' <-> 'status'", tokenizer.BuildTsQuery("PROJ-123 status", exactPhrase: true));
        Assert.Equal("'测试' <-> '试测' <-> '测试'", tokenizer.BuildTsQuery("测试测试", exactPhrase: true));
        Assert.Equal("'数据' <-> '据库' <-> '数据' <-> '据库' <-> '库锁'", tokenizer.BuildTsQuery("数据库 数据库锁", exactPhrase: true));
    }

    [Fact]
    public void BuildTsQueryEscapesAllMetacharactersAndRejectsInjection()
    {
        Assert.Null(tokenizer.BuildTsQuery(null));
        Assert.Null(tokenizer.BuildTsQuery("   "));
        Assert.Null(tokenizer.BuildTsQuery("' & | ! ( ) : * < > \\"));

        var injected = tokenizer.BuildTsQuery("alpha' & beta | !gamma (delta):* <1> \\epsilon");
        Assert.Equal("'alpha' & 'beta' & 'gamma' & 'delta' & '1' & 'epsilon'", injected);

        var parsed = CjkBigramSearchTokenizer.ParseTsQuery(tokenizer, "foo'bar' | !baz():* <2> \\qux");
        Assert.NotNull(parsed);
        Assert.Equal("'foo' & 'bar' & 'baz' & '2' & 'qux'", parsed.ToString());

        var singlePrefix = CjkBigramSearchTokenizer.ParseTsQuery(tokenizer, "锁");
        Assert.NotNull(singlePrefix);
        Assert.Equal("'锁':*", singlePrefix.ToString());
    }

    [Fact]
    public void EnforcesMaxTokensMaxLexemeLengthAndPerTokenFrequencyCap()
    {
        var repeated = string.Join(' ', Enumerable.Repeat("alpha", 25));
        var capped = tokenizer.BuildIndexTokens(repeated).Split(' ');
        Assert.Equal(CjkBigramSearchTokenizer.MaxTokenFrequency, capped.Count(t => t == "alpha"));

        var manyDistinct = string.Join(' ', Enumerable.Range(0, 50).Select(i => $"tok{i}"));
        var limited = tokenizer.BuildIndexTokens(manyDistinct, maxTokens: 12).Split(' ');
        Assert.Equal(12, limited.Length);

        var hugeWord = new string('a', CjkBigramSearchTokenizer.MaxLexemeLength + 80);
        var hugeToken = tokenizer.BuildIndexTokens(hugeWord);
        Assert.Equal(CjkBigramSearchTokenizer.MaxLexemeLength, hugeToken.Length);

        var longCjk = string.Join(' ', Enumerable.Repeat("配置", 20));
        var cjkCapped = tokenizer.BuildIndexTokens(longCjk).Split(' ');
        Assert.Equal(CjkBigramSearchTokenizer.MaxTokenFrequency, cjkCapped.Count(t => t == "配置"));
        Assert.Equal(1, cjkCapped.Count(t => t == "置"));

        var repeatedRun = string.Join(' ', Enumerable.Repeat("测试测试", 10));
        var repeatedRunCapped = tokenizer.BuildIndexTokens(repeatedRun).Split(' ');
        Assert.Equal(CjkBigramSearchTokenizer.MaxTokenFrequency, repeatedRunCapped.Count(t => t == "测试"));
    }

    [Fact]
    public void ExtractHighlightTermsDeduplicatesAndNormalizes()
    {
        Assert.Empty(tokenizer.ExtractHighlightTerms(null));
        Assert.Empty(tokenizer.ExtractHighlightTerms("  !()&|  "));

        var terms = tokenizer.ExtractHighlightTerms("ＰＲＯＪ－１２３\u200B 站点 权限 proj-123 站点 v0.1.0-rc.1");
        Assert.Equal(["proj-123", "站点", "权限", "v0.1.0-rc.1"], terms);
    }

    [Fact]
    public void BuildWeightedTsVectorAssignsWeightsAndLeavesCrossFieldGap()
    {
        var vector = CjkBigramSearchTokenizer.BuildWeightedTsVector(
            tokenizer,
            ('B', "站点权限", 64),
            ('D', "PROJ-123 status 正文内容", 128));
        var text = vector.ToString();

        Assert.Contains("'站点':1B", text);
        Assert.Contains("'点权':2B", text);
        Assert.Contains("'权限':3B", text);
        // Primary sequential tokens keep adjacency across ASCII/IDs in content field.
        Assert.Contains("'proj-123':7", text);
        Assert.Contains("'status':8", text);
        Assert.DoesNotContain("'proj-123':1B", text);
        Assert.True(vector.Count >= 10);
    }
}
