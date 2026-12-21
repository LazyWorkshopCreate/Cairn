using NpgsqlTypes;

namespace Cairn.Server.Indexing;

public sealed class FileSearchChunk
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid FileNodeId { get; set; }
    public Guid RevisionId { get; set; }
    public int ChunkIndex { get; set; }
    public string HeadingPath { get; set; } = "";
    public string ContentText { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public int ByteLength { get; set; }
    public NpgsqlTsVector SearchVector { get; set; } = null!;
    public NpgsqlTsVector? TokenizedVector { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
