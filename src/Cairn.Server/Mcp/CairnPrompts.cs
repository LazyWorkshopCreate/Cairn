using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerPromptType]
public static class CairnPrompts
{
    [McpServerPrompt(Name = "kb_read_and_summarize")]
    [Description("Read a specific document and relevant unresolved discussions, then produce a structured summary." + CairnAccessPolicy.ReadHint)]
    public static GetPromptResult ReadAndSummarize(
        [Description("Target workspace GUID.")] string workspaceId,
        [Description("Target document node GUID.")] string nodeId) => new()
        {
            Description = "Summarize a Cairn document and its active discussion threads.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock
                    {
                        Text = CairnAccessPolicy.Heading + CairnAccessPolicy.Rules + "\n\n" + $"""
                            Please inspect document `nodeId={nodeId}` in workspace `workspaceId={workspaceId}`:
                            1. Call `file_get(workspaceId="{workspaceId}", nodeId="{nodeId}")`. Use `nextOffsetChars` if more text is needed for the requested summary.
                            2. If relevant and `discussion_list` is available, fetch open discussions at the returned `revisionId`.
                            3. Provide a concise executive summary, key takeaways, open questions, and current `revisionId` / `treeVersion`.
                            """
                    }
                }
            ]
        };

    [McpServerPrompt(Name = "kb_safe_edit_document")]
    [Description("Safely read, minimally revise, and commit a document using optimistic concurrency (ifMatch CAS).")]
    public static GetPromptResult SafeEditDocument(
        [Description("Target workspace GUID.")] string workspaceId,
        [Description("Target document node GUID.")] string nodeId,
        [Description("Edit goal or change request.")] string goal) => new()
        {
            Description = "Safely edit an existing document with revisionId CAS protection.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock
                    {
                        Text = CairnAccessPolicy.Heading + CairnAccessPolicy.Rules + "\n\n" + $"""
                            Update document `nodeId={nodeId}` in workspace `workspaceId={workspaceId}` for the following goal:
                            > {goal}

                            Follow this strict workflow:
                            1. Read the workspace's rules with `resource_agent_instructions_get(resourceKind="workspace", resourceId="{workspaceId}")`. Apply them after platform security, explicit user instructions and required destructive-action confirmation.
                            2. Call `file_get(workspaceId="{workspaceId}", nodeId="{nodeId}")` to obtain the full current content and `revisionId`.
                            3. Draft targeted edits preserving existing style and unrelated sections.
                            4. Call `file_put_text(workspaceId="{workspaceId}", nodeId="{nodeId}", content=..., ifMatch=<revisionId>, note="<concise summary>")`.
                            5. If `revision_conflict` occurs, re-read the new revision via `file_get`, re-apply your changes cleanly, and retry.
                            """
                    }
                }
            ]
        };

    [McpServerPrompt(Name = "kb_review_with_discussions")]
    [Description("Review a Markdown/HTML document and attach precise kb-nt-v1 code-point anchored discussions.")]
    public static GetPromptResult ReviewWithDiscussions(
        [Description("Target workspace GUID.")] string workspaceId,
        [Description("Target document node GUID.")] string nodeId) => new()
        {
            Description = "Review a document and create anchored discussion threads.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock
                    {
                        Text = CairnAccessPolicy.Heading + CairnAccessPolicy.Rules + "\n\n" + $"""
                            Review document `nodeId={nodeId}` in workspace `workspaceId={workspaceId}`:
                            1. Read the document and `revisionId` with `file_get` (and inspect existing threads via `discussion_list` if available).
                            2. For document-wide feedback, call `discussion_create` without `start`, `end`, or `exact`.
                            3. For passage feedback, count normalized preview characters in Unicode code points (NOT UTF-16 `.length`) matching `kb-nt-v1`, supply `[start, end)` plus `exact`, and provide constructive actionable feedback.
                            """
                    }
                }
            ]
        };

    [McpServerPrompt(Name = "kb_publish_single_page_site")]
    [Description("Build and publish a self-contained static HTML page to a Cairn site without touching local disk.")]
    public static GetPromptResult PublishSinglePageSite(
        [Description("Topic or content brief for the static site.")] string topic,
        [Description("Existing site GUID (optional; omit or leave empty to instruct creating a new site first).")] string? siteId = null) => new()
        {
            Description = "Generate and publish a self-contained single-page site.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock
                    {
                        Text = CairnAccessPolicy.Heading + CairnAccessPolicy.Rules + "\n\n" + $"""
                            Publish a clean, responsive, self-contained HTML5 site covering:
                            > {topic}

                            Target siteId: {(string.IsNullOrWhiteSpace(siteId) ? "(create a new site via `site_create` first)" : siteId)}
                            1. Read the target site's rules with `resource_agent_instructions_get(resourceKind="site", resourceId=<siteId>)`. Apply them after platform security, explicit user instructions and required destructive-action confirmation.
                            2. Inspect existing site state via `site_get` (`currentReleaseId` or confirm first release). Ensure all CSS/JS is self-contained and compatible with the sandbox CSP.
                            3. Call `site_publish` using `htmlContent` (or `files` / `zipBase64`), `createFirstRelease=true` (for new sites) or `ifMatch=<currentReleaseId>`, and verify the published site metadata.
                            """
                    }
                }
            ]
        };
}
