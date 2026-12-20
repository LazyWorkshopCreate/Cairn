using System.Security.Cryptography;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sync;

/// <summary>
/// 离线客户端在断网重试时无法知道上一次创建请求是否已经到达服务端。
/// 允许客户端自带节点 ID：同一用户、同一父节点、同名同类型且创建内容一致才视为
/// 幂等成功（§8.2）；内容不一致必须报冲突，否则客户端会把从未存储的正文当成已同步。
/// </summary>
internal static class ClientNodeId
{
    public const string HeaderName = "X-Client-Node-Id";

    public static bool TryRead(HttpRequest request, out Guid? id, out bool malformed)
    {
        id = null;
        malformed = false;
        var value = request.Headers[HeaderName].ToString();
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Guid.TryParse(value, out var parsed))
        {
            malformed = true;
            return false;
        }
        id = parsed;
        return true;
    }

    // requestSha256 供流式上传路径使用：大附件不持有整份字节，但断网重放时
    // 仍必须做内容一致性判定，不能把未存储的正文当成已同步（§8.2）。
    public static async Task<(bool Handled, IActionResult? Result)> ResolveExistingAsync(
        CairnDbContext db, Guid clientId, Guid workspaceId, Guid parentId, string name,
        FileNodeKind kind, Guid authorUserId, byte[]? requestBytes,
        CancellationToken cancellationToken, string? requestSha256 = null)
    {
        var existing = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == clientId, cancellationToken);
        if (existing is null) return (false, null);
        var revisions = await db.FileRevisions.AsNoTracking()
            .Where(item => item.FileNodeId == clientId)
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        // 文件夹没有 revision，无法用作者判定；其余节点要求首个 revision 属于当前用户。
        var owned = kind == FileNodeKind.Folder
            || revisions.Any(item => item.AuthorUserId == authorUserId);
        if (!owned || existing.WorkspaceId != workspaceId || existing.ParentId != parentId
            || !string.Equals(existing.Name, name, StringComparison.Ordinal)
            || existing.Kind != kind || existing.DeletedAt != null)
            return (true, new ConflictObjectResult(new { error = "client_node_id_conflict" }));

        var modified = false;
        var contentHash = requestSha256 ?? (requestBytes is null ? null
            : Convert.ToHexStringLower(SHA256.HashData(requestBytes)));
        if (kind != FileNodeKind.Folder && contentHash is not null && revisions.Count > 0)
        {
            if (!string.Equals(revisions[0].Sha256, contentHash, StringComparison.OrdinalIgnoreCase))
                return (true, new ConflictObjectResult(new
                {
                    error = "client_node_id_conflict", reason = "content_mismatch"
                }));
            modified = existing.CurrentRevisionId != revisions[0].Id;
        }
        return (true, new OkObjectResult(new
        {
            id = existing.Id, revisionId = existing.CurrentRevisionId,
            existing.ParentId, existing.TreeVersion, existing.SortOrder,
            idempotent = true, modifiedSinceCreation = modified
        }));
    }
}
