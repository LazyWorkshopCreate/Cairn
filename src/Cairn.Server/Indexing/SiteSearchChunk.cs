using NpgsqlTypes;

namespace Cairn.Server.Indexing;

public sealed class SiteSearchChunk
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public Guid ReleaseId { get; set; }
    public string PagePath { get; set; } = "";
    public int ChunkIndex { get; set; }
    public string HeadingPath { get; set; } = "";
    public string ContentText { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public int ByteLength { get; set; }
    public NpgsqlTsVector SearchVector { get; set; } = null!;
    public DateTimeOffset UpdatedAt { get; set; }
}
