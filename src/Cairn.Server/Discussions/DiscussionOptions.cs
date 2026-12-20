namespace Cairn.Server.Discussions;

/// <summary>
/// 讨论域的有界配置。全部是保守初值，不是容量验收结论；真实上限须由试运行语料与压测定值
/// （产品需求 §4）。
/// </summary>
public sealed class DiscussionOptions
{
    public const string Section = "Discussion";

    public int BodyMaxLength { get; set; } = 2000;
    public int AnchorExactMaxLength { get; set; } = 512;
    public int ContextLength { get; set; } = 32;
    public int QuoteExcerptLength { get; set; } = 160;
    public int ThreadsPerDocument { get; set; } = 500;
    public int CommentsPerThread { get; set; } = 100;
    public int ListPageSize { get; set; } = 50;
    public int ListPageSizeMax { get; set; } = 200;
    public int AnchorBatch { get; set; } = 200;
    public int ReanchorProximity { get; set; } = 200;

    public void Validate()
    {
        if (BodyMaxLength < 1 || AnchorExactMaxLength < 1 || ContextLength < 1
            || QuoteExcerptLength < 1 || ThreadsPerDocument < 1 || CommentsPerThread < 1
            || ListPageSize < 1 || ListPageSizeMax < ListPageSize || AnchorBatch < 1
            || ReanchorProximity < 0)
            throw new InvalidOperationException("Discussion configuration contains invalid limits.");
    }
}
