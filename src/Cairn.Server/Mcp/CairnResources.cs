using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerResourceType]
public sealed class CairnResources(
    CairnDbContext db,
    IImmutableBlobStore blobs,
    IdentityAndSearchTools identityTools,
    WorkspaceTools workspaceTools,
    TreeTools treeTools,
    ResourceAgentInstructionService instructions,
    McpRequestContext ctx)
{
    [McpServerResource(UriTemplate = "cairn://guide/usage", Name = "usage_guide", Title = "Cairn MCP Usage Guide", MimeType = "text/markdown")]
    [Description("Authoritative guide for interacting safely with Cairn via MCP.")]
    public static TextResourceContents UsageGuide() => new()
    {
        Uri = "cairn://guide/usage",
        MimeType = "text/markdown",
        Text = "## " + CairnAccessPolicy.Heading + CairnAccessPolicy.Rules + "\n\n" + """
            # Cairn MCP Usage Guide

            - **Discover IDs first**: Use `whoami`, `search`, `workspace_list`, `tree_get`, or `site_list` to find exact GUIDs and paths.
            - **Read Agent instructions before changing a resource**: Use `resource_agent_instructions_get` or read `cairn://{workspaces|projects|sites}/{id}/agent-instructions`. Follow the resource instructions in addition to the requested work. Use `agent_rule_template_list` when drafting new instructions. Ask the user to resolve material conflicts between resources.
              - Precedence: platform security and ACLs, then explicit user instructions and required confirmation of destructive actions, then resource Agent instructions, then general workflows, then ordinary document and site content.
            - **CAS / Optimistic Locking**:
              - Content writes (`file_put_text`, `file_put_binary`) MUST supply `ifMatch: <revisionId>` (or `create: true` for new files).
              - Tree moves/renames/deletes (`node_move_or_rename`, `node_delete`, `node_update_metadata`) MUST supply `ifMatch: "v<treeVersion>"`.
              - Workspace metadata updates MUST supply `ifMatch: "m<metadataVersion>"`.
              - Agent instruction and template changes require their own `ifMatch` from the current rule, template or relevant deleted built-in tombstone. A new custom template has no prior ETag.
            - **Pagination & Limits**:
              - `file_get` pages text (`offsetChars`, `maxChars`, default 100,000, max 500,000).
              - `file_get_binary` is capped at 5 MiB; `file_put_binary` at 10 MiB.
            - **Discussion Anchors (`kb-nt-v1`)**:
              - Coordinates (`start`, `end`) are Unicode **code-point** offsets into normalized preview text, NOT UTF-16 lengths.
            - **Scopes**:
              - `cairn.read` allows all read tools, resources, and prompts.
              - Read `task_get` for `ifMatch`, then call `task_update` with a command such as `{"clientRequestId":"<uuid>","kind":"progress","note":"Reviewed the draft","noteFormat":"markdown","eventAttachmentIds":[...]}` or `{"clientRequestId":"<uuid>","kind":"attachments","attachments":{"add":[...],"remove":[...]}}` or `{"clientRequestId":"<uuid>","kind":"transition","to":"done"}`. Use a new UUID per intent and reuse it when retrying the same operation.
              - `task_list` supports `list` (cursor or `page`/`pageSize`), `gantt` (`groupBy: "task"` or `"assignee"`), `status` presentations, and `tags` filtering (1..5 comma-separated AND tags). Use `task_history` for the timeline. `task_get` and `task_history` return attachment metadata with relative `/v1/...` `contentPath`/`previewPath`: download attachment binaries with CLI `task-attachment download`, download documents by node with CLI `get <workspace> --node <nodeId> --output <PATH|->`, and fetch arbitrary API bytes with CLI `request <METHOD> /v1/... --output <PATH|->`; recheck access to linked documents and releases.
            - **Software releases**. Register a version with `software_release_create`, then log deployment or rollback attempts with `software_release_record_result`. Read effective results with `software_release_get` and the full correction and void history with `software_release_results`.
            - **Dynamic reports & templates**. Discover dimensions and metrics (including Story Points `estimatedPoints`, `spentPoints`, `remainingPoints` and `taskPointLogs.consumedPoints`) with `analytics_catalog`, or browse built-in report/dashboard templates with `analytics_templates`. Run built-in templates directly via `analytics_template_run`, materialize saved definitions with `report_create_from_template` / `dashboard_create_from_template`, or preview custom specs with `report_preview`. Use `dashboard_create` to combine saved report IDs and inline definitions in one request. Run with `dashboard_run`. Pass the returned card's runContext and exact group key to `report_drilldown`. For deployment success rate, choose numerator for successful deployments or denominator for all deployments.
              - Definitions in scope `all` belong to the caller. A project scope shares its definitions with that project. Use `report_get` and `dashboard_get` to find the current ifMatch before changing definitions.
            """
    };

    [McpServerResource(UriTemplate = "cairn://workspaces/{workspaceId}/agent-instructions", Name = "workspace_agent_instructions",
        Title = "Workspace Agent Instructions", MimeType = "text/markdown")]
    [Description("Read Markdown Agent instructions for a workspace with explicit access.")]
    public Task<TextResourceContents> WorkspaceAgentInstructions(string workspaceId, CancellationToken ct) =>
        ReadInstructions(AgentResourceKind.Workspace, "workspaces", workspaceId, ct);

    [McpServerResource(UriTemplate = "cairn://projects/{projectId}/agent-instructions", Name = "project_agent_instructions",
        Title = "Project Agent Instructions", MimeType = "text/markdown")]
    [Description("Read project Agent instructions and its visible inherited rules.")]
    public Task<TextResourceContents> ProjectAgentInstructions(string projectId, CancellationToken ct) =>
        ReadInstructions(AgentResourceKind.Project, "projects", projectId, ct);

    [McpServerResource(UriTemplate = "cairn://sites/{siteId}/agent-instructions", Name = "site_agent_instructions",
        Title = "Site Agent Instructions", MimeType = "text/markdown")]
    [Description("Read Markdown Agent instructions for a site with explicit access.")]
    public Task<TextResourceContents> SiteAgentInstructions(string siteId, CancellationToken ct) =>
        ReadInstructions(AgentResourceKind.Site, "sites", siteId, ct);

    private async Task<TextResourceContents> ReadInstructions(string kind, string collection, string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var resourceId)) throw McpToolException.NotFound();
        await ctx.RequireResourceRuleAccessAsync(kind, resourceId, write: false, ct);
        var rule = await instructions.GetVisibleAsync(kind, resourceId, ctx.RequireAuthorizationSubject(), browser: false, ct)
            ?? throw McpToolException.NotFound();
        ctx.RecordAuditResult(kind, resourceId, kind == AgentResourceKind.Workspace ? resourceId : null,
            (rule.HasContent ? 1 : 0) + rule.Inherited.Length);
        return new TextResourceContents
        {
            Uri = $"cairn://{collection}/{resourceId:D}/agent-instructions",
            MimeType = "text/markdown",
            Text = kind == AgentResourceKind.Project ? ProjectInstructions(rule) : rule.Content
        };
    }

    private static string ProjectInstructions(AgentInstructionDocument rule)
    {
        var text = new StringBuilder();
        if (rule.Inherited.Length > 0 || rule.TruncatedAncestors.Length > 0)
        {
            text.Append("## 上级项目继承规则（只读参考）\n\n");
            foreach (var ancestor in rule.Inherited)
                text.Append("### 上级项目 `").Append(ancestor.ProjectId).Append("`\n\n")
                    .Append(ancestor.Content).Append("\n\n");
            foreach (var ancestor in rule.TruncatedAncestors)
                text.Append("- 超出继承规则预算，按需读取 `cairn://projects/").Append(ancestor.ProjectId)
                    .Append("/agent-instructions`。\n");
            text.Append('\n');
        }
        return text.Append("## 当前项目规则（优先）\n\n").Append(rule.Content).ToString();
    }

    [McpServerResource(UriTemplate = "cairn://me", Name = "current_user", Title = "Current Authenticated User Context", MimeType = "application/json")]
    [Description("JSON summary of the current MCP user, personal workspace, and granted scopes.")]
    public async Task<TextResourceContents> CurrentUser(CancellationToken cancellationToken)
    {
        var info = await identityTools.WhoAmI(cancellationToken);
        return new TextResourceContents
        {
            Uri = "cairn://me",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(info, McpJsonUtilities.DefaultOptions)
        };
    }

    [McpServerResource(UriTemplate = "cairn://workspaces", Name = "workspaces_list", Title = "Accessible Workspaces", MimeType = "application/json")]
    [Description("JSON list of workspaces visible to the current MCP user.")]
    public async Task<TextResourceContents> Workspaces(CancellationToken cancellationToken)
    {
        var list = await workspaceTools.List(cancellationToken);
        return new TextResourceContents
        {
            Uri = "cairn://workspaces",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(list, McpJsonUtilities.DefaultOptions)
        };
    }

    [McpServerResource(UriTemplate = "cairn://workspaces/{workspaceId}/tree", Name = "workspace_tree", Title = "Workspace Directory Tree", MimeType = "application/json")]
    [Description("JSON tree (up to depth 5) for a workspace." + CairnAccessPolicy.ReadHint)]
    public async Task<TextResourceContents> WorkspaceTree(
        [Description("Workspace GUID.")] string workspaceId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(workspaceId, out var wsId))
        {
            throw McpToolException.Validation("Invalid workspaceId GUID in resource URI.");
        }

        var treeData = await treeTools.GetTree(wsId, depth: 5, cancellationToken: cancellationToken);
        return new TextResourceContents
        {
            Uri = $"cairn://workspaces/{wsId:D}/tree",
            MimeType = "application/json",
            Text = JsonSerializer.Serialize(treeData, McpJsonUtilities.DefaultOptions)
        };
    }

    [McpServerResource(UriTemplate = "cairn://workspaces/{workspaceId}/nodes/{nodeId}", Name = "workspace_node", Title = "Workspace File Node Content")]
    [Description("Read UTF-8 text content of a document node, or metadata JSON for non-text assets." + CairnAccessPolicy.ReadHint)]
    public async Task<TextResourceContents> WorkspaceNode(
        [Description("Workspace GUID.")] string workspaceId,
        [Description("Node GUID.")] string nodeId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(workspaceId, out var wsId) || !Guid.TryParse(nodeId, out var nId))
        {
            throw McpToolException.Validation("Invalid GUID in resource URI.");
        }

        var (_, _, node, displayPath) = await ctx.RequireActiveNodeAsync(
            wsId, nId, null, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        var revId = node.CurrentRevisionId
            ?? throw McpToolException.NotFound("Node has no stored revision.");
        var revision = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == revId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Revision not found.");

        var isText = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            || (node.Kind == FileNodeKind.Asset
                && FileContentValidator.IsPlainTextAttachment(node.Name)
                && revision.Length <= FileContentValidator.TextLimit);

        if (isText)
        {
            var bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
            FileContentValidator.StrictDecode(bytes);
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Length > FileTools.AbsoluteMaxChars)
            {
                text = text[..FileTools.AbsoluteMaxChars];
            }

            return new TextResourceContents
            {
                Uri = $"cairn://workspaces/{wsId:D}/nodes/{nId:D}",
                MimeType = node.Kind switch
                {
                    FileNodeKind.Markdown => "text/markdown",
                    FileNodeKind.Html => "text/html",
                    _ => "text/plain"
                },
                Text = text
            };
        }

        var summary = JsonSerializer.Serialize(new
        {
            workspaceId = wsId,
            nodeId = node.Id,
            path = displayPath,
            name = node.Name,
            kind = node.Kind.ToString().ToLowerInvariant(),
            revisionId = revision.Id,
            mimeType = revision.ContentType,
            length = revision.Length,
            hint = "Binary asset: call 'file_get_binary' (<= 5 MiB) or 'file_asset_state'."
        }, McpJsonUtilities.DefaultOptions);

        return new TextResourceContents
        {
            Uri = $"cairn://workspaces/{wsId:D}/nodes/{nId:D}",
            MimeType = "application/json",
            Text = summary
        };
    }
}
