
namespace Cairn.Server.Files;

public enum FileNodeKind
{
    Folder,
    Markdown,
    Html,
    Image,
    Asset = 4
}

public sealed class FileNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public FileNodeKind Kind { get; set; }
    public Guid? CurrentRevisionId { get; set; }
    public long TreeVersion { get; set; }
    public long SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
