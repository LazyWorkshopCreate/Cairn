using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Discussions;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class FileTools(
    CairnDbContext db,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    FileRevisionWriter revisionWriter,
    TimeProvider clock,
    McpRequestContext ctx)
{
    public const int DefaultMaxChars = 100_000;
    public const int AbsoluteMaxChars = 500_000;
    public const long MaxBinaryDownloadBytes = 5L * 1024 * 1024;
    public const long MaxBinaryUploadBytes = 10L * 1024 * 1024;

    [McpServerTool(Name = "file_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read metadata, a revision ID, and paginated UTF-8 text for Markdown/HTML/plain-text files, or index and preview metadata for binary assets." + CairnAccessPolicy.ReadHint)]
    public async Task<FileGetDto> GetFile(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("File node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (specify 'nodeId' or 'path').")] string? path = null,
        [Description("Optional historical revision GUID (defaults to current revision).")] Guid? revisionId = null,
        [Description("Character offset into UTF-8 decoded text for pagination (default 0).")] int offsetChars = 0,
        [Description("Maximum characters to return per page (1-500000, default 100000).")] int maxChars = DefaultMaxChars,
        CancellationToken cancellationToken = default)
    {
        if (offsetChars < 0)
        {
            throw McpToolException.Validation("'offsetChars' must be >= 0.");
        }
        if (maxChars is < 1 or > AbsoluteMaxChars)
        {
            throw McpToolException.Validation($"'maxChars' must be between 1 and {AbsoluteMaxChars}.");
        }

        var (_, _, node, displayPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        var targetRevisionId = revisionId ?? node.CurrentRevisionId
            ?? throw McpToolException.NotFound("File has no stored revision.");

        var revision = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Requested file revision was not found.");

        var isTextDocument = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            || (node.Kind == FileNodeKind.Asset
                && FileContentValidator.IsPlainTextAttachment(node.Name)
                && revision.Length <= FileContentValidator.TextLimit);

        if (isTextDocument)
        {
            byte[] bytes;
            try
            {
                bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                throw McpToolException.ServiceUnavailable("Stored file content is temporarily unavailable.");
            }

            string text;
            try
            {
                FileContentValidator.StrictDecode(bytes);
                text = Encoding.UTF8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw McpToolException.UnsupportedFormat("invalid_utf8", "File is not valid UTF-8 text.");
            }

            var totalChars = text.Length;
            var totalCodePoints = NormalizedTextService.CodePointLength(text);
            var start = Math.Min(offsetChars, totalChars);
            var take = Math.Min(maxChars, totalChars - start);
            var slice = take > 0 ? text.Substring(start, take) : string.Empty;
            var hasMore = start + take < totalChars;

            int? normalizedCodePoints = null;
            if (node.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
            {
                var cachedNormalized = await db.DiscussionTextProjections.AsNoTracking()
                    .Where(item => item.RevisionId == revision.Id
                        && item.Profile == NormalizedTextService.Profile)
                    .Select(item => item.NormalizedText)
                    .SingleOrDefaultAsync(cancellationToken);
                if (cachedNormalized is not null)
                {
                    normalizedCodePoints = NormalizedTextService.CodePointLength(cachedNormalized);
                }
            }

            return new FileGetDto(
                workspaceId,
                node.Id,
                displayPath,
                node.Name,
                node.Kind.ToString().ToLowerInvariant(),
                node.TreeVersion,
                $"v{node.TreeVersion}",
                revision.Id,
                revision.Id,
                revision.RevisionNumber,
                revision.Id == node.CurrentRevisionId,
                revision.ContentType,
                revision.Length,
                revision.Sha256,
                revision.SourceKind,
                revision.SourceClientId,
                revision.Note,
                revision.CreatedAt,
                IsText: true,
                slice,
                start,
                totalChars,
                totalCodePoints,
                normalizedCodePoints,
                hasMore,
                hasMore ? start + take : null,
                AssetState: null,
                ExtractedTextExcerpt: null,
                Hint: null);
        }

        var projection = await db.FileSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(item => item.FileNodeId == node.Id, cancellationToken);
        string? extracted = null;
        if (projection is not null && projection.IndexedRevisionId == revision.Id && !string.IsNullOrEmpty(projection.ExtractedText))
        {
            var rawText = projection.ExtractedText;
            var start = Math.Min(offsetChars, rawText.Length);
            var take = Math.Min(Math.Min(maxChars, 20_000), rawText.Length - start);
            extracted = rawText.Substring(start, take);
        }

        return new FileGetDto(
            workspaceId,
            node.Id,
            displayPath,
            node.Name,
            node.Kind.ToString().ToLowerInvariant(),
            node.TreeVersion,
            $"v{node.TreeVersion}",
            revision.Id,
            revision.Id,
            revision.RevisionNumber,
            revision.Id == node.CurrentRevisionId,
            revision.ContentType,
            revision.Length,
            revision.Sha256,
            revision.SourceKind,
            revision.SourceClientId,
            revision.Note,
            revision.CreatedAt,
            IsText: false,
            Content: null,
            OffsetChars: 0,
            TotalChars: null,
            TotalCodePoints: null,
            NormalizedCodePoints: null,
            HasMore: false,
            NextOffsetChars: null,
            AssetState: (node.Kind == FileNodeKind.Image ? "image" : "stored"),
            ExtractedTextExcerpt: extracted,
            Hint: revision.Length <= MaxBinaryDownloadBytes
                ? "Binary/asset file. Call 'file_get_binary' to retrieve Base64 content (or rendered image)."
                : $"File exceeds {MaxBinaryDownloadBytes / (1024 * 1024)} MiB MCP binary limit; inspect index excerpt or download via Web URL /v1/workspaces/{workspaceId}/files/{displayPath}.");
    }

    [McpServerTool(Name = "file_get_binary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read binary file content up to 5 MiB. Returns an image and metadata for images, or Base64 JSON for other files." + CairnAccessPolicy.ReadHint)]
    public async Task<CallToolResult> GetBinary(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("File node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (specify 'nodeId' or 'path').")] string? path = null,
        [Description("Optional historical revision GUID (defaults to current).")] Guid? revisionId = null,
        CancellationToken cancellationToken = default)
    {
        var (_, _, node, displayPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        var targetRevisionId = revisionId ?? node.CurrentRevisionId
            ?? throw McpToolException.NotFound("File has no stored revision.");

        var revision = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Requested file revision was not found.");

        if (revision.Length > MaxBinaryDownloadBytes)
        {
            throw McpToolException.PayloadTooLarge(
                $"File size ({revision.Length} bytes) exceeds the {MaxBinaryDownloadBytes} byte MCP binary read limit.",
                hint: $"Download directly via Web URL: /v1/workspaces/{workspaceId}/files/{displayPath}");
        }

        byte[] bytes;
        try
        {
            bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            throw McpToolException.ServiceUnavailable("Stored file content is temporarily unavailable.");
        }

        if (bytes.Length > MaxBinaryDownloadBytes)
        {
            throw McpToolException.PayloadTooLarge(
                $"File size ({bytes.Length} bytes) exceeds the {MaxBinaryDownloadBytes} byte MCP binary read limit.");
        }

        if (node.Kind == FileNodeKind.Image)
        {
            var metaJson = JsonSerializer.Serialize(new
            {
                workspaceId,
                nodeId = node.Id,
                path = displayPath,
                name = node.Name,
                revisionId = revision.Id,
                revisionNumber = revision.RevisionNumber,
                mimeType = revision.ContentType,
                length = revision.Length,
                sha256 = revision.Sha256
            }, McpJsonUtilities.DefaultOptions);

            return new CallToolResult
            {
                Content =
                [
                    ImageContentBlock.FromBytes(bytes, revision.ContentType),
                    new TextContentBlock { Text = metaJson }
                ]
            };
        }

        var payloadJson = JsonSerializer.Serialize(new
        {
            workspaceId,
            nodeId = node.Id,
            path = displayPath,
            name = node.Name,
            revisionId = revision.Id,
            revisionNumber = revision.RevisionNumber,
            mimeType = revision.ContentType,
            length = revision.Length,
            sha256 = revision.Sha256,
            encoding = "base64",
            base64Content = Convert.ToBase64String(bytes)
        }, McpJsonUtilities.DefaultOptions);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = payloadJson }]
        };
    }

    [McpServerTool(Name = "file_get_preview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Render sanitized safe preview HTML for Markdown or HTML documents via PreviewHtmlBuilder.")]
    public async Task<FilePreviewDto> GetPreview(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Document node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (specify 'nodeId' or 'path').")] string? path = null,
        [Description("Optional historical revision GUID.")] Guid? revisionId = null,
        [Description("Preview theme: light, dark, or system (default light).")] string theme = "light",
        [Description("Column count: 1, 2, or 3 (default 1).")] int columns = 1,
        [Description("Wide layout flag.")] bool wide = false,
        CancellationToken cancellationToken = default)
    {
        if (theme is not ("light" or "dark" or "system") || columns is < 1 or > 3)
        {
            throw McpToolException.Validation("Invalid preview options: 'theme' must be light/dark/system and 'columns' 1-3.");
        }

        var (_, _, node, displayPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
        {
            throw McpToolException.UnsupportedFormat("preview_unsupported", "HTML preview is only supported for Markdown and HTML documents.");
        }

        var targetRevisionId = revisionId ?? node.CurrentRevisionId
            ?? throw McpToolException.NotFound("Document has no stored revision.");
        var revision = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Requested document revision was not found.");

        byte[] bytes;
        try
        {
            bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            throw McpToolException.ServiceUnavailable("Stored file content is temporarily unavailable.");
        }

        var segments = FilePath.Parse(displayPath) ?? [node.Name];
        var html = await PreviewHtmlBuilder.RenderAsync(
            Encoding.UTF8.GetString(bytes),
            node.Kind,
            segments,
            workspaceId,
            async assetPath =>
            {
                var asset = await tree.ResolveAsync(workspaceId, assetPath, cancellationToken);
                return asset is { Kind: FileNodeKind.Image or FileNodeKind.Asset, CurrentRevisionId: not null }
                    && asset.DeletedAt is null;
            },
            theme,
            columns,
            wide);

        return new FilePreviewDto(workspaceId, node.Id, displayPath, revision.Id, "text/html", true, html);
    }

    [McpServerTool(Name = "file_asset_state", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Inspect search indexing status and PDF asset metadata for a node.")]
    public async Task<FileAssetStateDto> GetAssetState(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Asset node GUID.")] Guid nodeId,
        [Description("Optional historical revision GUID for PDF assets.")] Guid? revisionId = null,
        CancellationToken cancellationToken = default)
    {
        var (_, _, node, displayPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, null, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);
        var currentRevisionId = node.CurrentRevisionId
            ?? throw McpToolException.NotFound("Asset has no current revision.");

        var projection = await db.FileSearchProjections.AsNoTracking()
            .SingleOrDefaultAsync(item => item.FileNodeId == node.Id, cancellationToken);

        var extension = Path.GetExtension(node.Name).ToLowerInvariant();
        string kind;
        string state;
        int? pageCount = null;
        Guid? previewRevisionId = null;
        int attempts = 0;
        string? reason = null;

        if (node.Kind != FileNodeKind.Asset)
        {
            kind = node.Kind.ToString().ToLowerInvariant();
            state = "not_asset";
        }
        else if (FileContentValidator.IsAttachmentName(node.Name))
        {
            kind = "attachment";
            state = "attachment_only";
        }
        else if (extension == ".pdf")
        {
            if (revisionId is Guid requested && requested != currentRevisionId)
            {
                var hist = await db.FileRevisions.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == requested && item.FileNodeId == node.Id, cancellationToken)
                    ?? throw McpToolException.NotFound("Requested PDF revision was not found.");
                kind = "pdf";
                state = hist.Length > 64L * 1024 * 1024 ? "too_large" : "ready";
            }
            else
            {
                kind = "pdf";
                state = "ready";
            }
        }
        else
        {
            kind = extension.TrimStart('.');
            state = "preview_unsupported";
        }

        var indexed = projection is not null && projection.TargetRevisionId == currentRevisionId
            && projection.IndexedRevisionId == currentRevisionId && projection.PolicyVersion == DeepSeekSummaryClient.PolicyVersion
            && projection.SecurityScannedAt is not null;
        return new FileAssetStateDto(
            workspaceId,
            node.Id,
            displayPath,
            node.Name,
            kind,
            state,
            currentRevisionId,
            previewRevisionId,
            pageCount,
            attempts,
            reason,
            indexed,
            indexed ? projection!.ExtractedText?.Length : null,
            projection.HasSafeMetadata(currentRevisionId) ? projection!.Summary : null);
    }

    [McpServerTool(Name = "file_put_text", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create or overwrite a Markdown (.md), HTML (.html), or plain-text file (.txt/.csv/.json/.yaml/etc.) with mandatory 'create=true' or 'ifMatch' CAS revisionId check.")]
    public async Task<FilePutResultDto> PutText(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Full UTF-8 text content to write.")] string content,
        [Description("Workspace-relative file path (required when creating or resolving by path).")] string? path = null,
        [Description("Existing file node GUID (alternative to path when updating).")] Guid? nodeId = null,
        [Description("Set true ONLY when creating a new file.")] bool create = false,
        [Description("Current 'revisionId' from 'file_get' (required when overwriting an existing file).")] string? ifMatch = null,
        [Description("Optional revision note (max 200 chars).")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, cancellationToken);
        return await ApplyTextAsync(workspaceId, content, path, nodeId, create, ifMatch, note,
            null, null, cancellationToken);
    }

    private async Task<FilePutResultDto> ApplyTextAsync(Guid workspaceId, string content, string? path, Guid? nodeId,
        bool create, string? ifMatch, string? note, Func<CancellationToken, Task>? guard,
        Func<FilePutResultDto, CancellationToken, Task>? record, CancellationToken cancellationToken)
    {
        var cleanNote = FileRevisionWriter.NormalizeNote(note, out var noteTooLong);
        if (noteTooLong)
        {
            throw McpToolException.Validation($"Revision 'note' cannot exceed {FileRevisionWriter.MaxNoteLength} characters.");
        }

        FileNode? existingNode = null;
        FileNode? parentNode = null;
        string fileName;
        string displayPath;

        if (nodeId is Guid requestedId && string.IsNullOrWhiteSpace(path))
        {
            var (_, _, found, foundPath) = await ctx.RequireActiveNodeAsync(
                workspaceId, requestedId, null, WorkspaceRole.ReadWrite, allowFolder: false, cancellationToken);
            existingNode = found;
            fileName = found.Name;
            displayPath = foundPath;
        }
        else
        {
            var cleanPath = McpRequestContext.NormalizeOptionalPath(path);
            var segments = FilePath.Parse(cleanPath)
                ?? throw McpToolException.Validation("Invalid or missing relative file 'path'.");
            fileName = segments[^1];
            displayPath = string.Join('/', segments);
            existingNode = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
            if (existingNode is not null)
            {
                if (existingNode.Kind == FileNodeKind.Folder)
                {
                    throw McpToolException.Conflict("path_conflict", $"'{displayPath}' is a folder, not a file.");
                }
                if (nodeId is Guid expectedId && existingNode.Id != expectedId)
                {
                    throw McpToolException.Validation("Supplied 'nodeId' does not match resolved node at 'path'.");
                }
            }
            else
            {
                if (!create)
                {
                    throw McpToolException.PreconditionRequired(
                        $"File '{displayPath}' does not exist.",
                        hint: "Pass 'create: true' to create a new file at this path.");
                }
                parentNode = await tree.ResolveAsync(workspaceId, segments[..^1], cancellationToken);
                if (parentNode is null || parentNode.Kind is not (FileNodeKind.Folder or FileNodeKind.Markdown or FileNodeKind.Html) || parentNode.DeletedAt is not null)
                {
                    throw McpToolException.NotFound("Parent folder or document does not exist.", hint: "Create ancestor folders with 'folder_create' or create the parent page first.");
                }
            }
        }

        var declaredMime = InferTextDeclaredMime(fileName);
        var bytes = new UTF8Encoding(false, true).GetBytes(content);
        if (bytes.Length > FileContentValidator.TextLimit)
        {
            throw McpToolException.PayloadTooLarge($"UTF-8 content ({bytes.Length} bytes) exceeds {FileContentValidator.TextLimit} byte text limit.");
        }
        if (FileContentValidator.IsPlainTextAttachment(fileName) && !FileContentValidator.IsStrictUtf8WithoutNull(bytes))
        {
            throw McpToolException.UnsupportedFormat("unsupported_format", "Plain-text files cannot contain NUL bytes.");
        }

        var validated = FileContentValidator.Validate(fileName, declaredMime, bytes)
            ?? throw McpToolException.UnsupportedFormat("unsupported_format", $"Unsupported text file format '{Path.GetExtension(fileName)}'.");

        return await CommitFileWriteAsync(
            workspaceId, existingNode, parentNode, fileName, displayPath,
            validated, bytes, create, ifMatch, cleanNote, guard, record, cancellationToken);
    }

    [McpServerTool(Name = "file_put_binary", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create or overwrite an image, PDF, or allowed binary attachment via Base64 (<= 10 MiB decoded) with FileContentValidator checks (PPTX is stored as download-only attachment).")]
    public async Task<FilePutResultDto> PutBinary(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Workspace-relative file path (e.g. 'assets/diagram.png').")] string path,
        [Description("Base64-encoded file bytes (decoded size <= 10 MiB).")] string base64Content,
        [Description("Set true ONLY when creating a new file.")] bool create = false,
        [Description("Current 'revisionId' from 'file_get' (required when overwriting).")] string? ifMatch = null,
        [Description("Optional revision note (max 200 chars).")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, cancellationToken);
        return await ApplyBinaryAsync(workspaceId, path, base64Content, create, ifMatch, note,
            null, null, cancellationToken);
    }

    private async Task<FilePutResultDto> ApplyBinaryAsync(Guid workspaceId, string path, string base64Content,
        bool create, string? ifMatch, string? note, Func<CancellationToken, Task>? guard,
        Func<FilePutResultDto, CancellationToken, Task>? record, CancellationToken cancellationToken)
    {
        var cleanNote = FileRevisionWriter.NormalizeNote(note, out var noteTooLong);
        if (noteTooLong)
        {
            throw McpToolException.Validation($"Revision 'note' cannot exceed {FileRevisionWriter.MaxNoteLength} characters.");
        }

        var cleanPath = McpRequestContext.NormalizeOptionalPath(path);
        var segments = FilePath.Parse(cleanPath)
            ?? throw McpToolException.Validation("Invalid relative file 'path'.");
        var fileName = segments[^1];
        var displayPath = string.Join('/', segments);

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64Content);
        }
        catch (FormatException)
        {
            throw McpToolException.Validation("'base64Content' is not valid Base64.");
        }

        if (bytes.Length > MaxBinaryUploadBytes)
        {
            throw McpToolException.PayloadTooLarge($"Decoded payload ({bytes.Length} bytes) exceeds the {MaxBinaryUploadBytes} byte MCP binary write limit.");
        }

        var declaredMime = InferBinaryDeclaredMime(fileName);
        var validated = FileContentValidator.Validate(fileName, declaredMime, bytes)
            ?? throw McpToolException.UnsupportedFormat("unsupported_format", $"Rejected file type or invalid magic signature for '{fileName}'.");
        if (bytes.Length > validated.MaxBytes)
        {
            throw McpToolException.PayloadTooLarge($"File size exceeds limit ({validated.MaxBytes} bytes) for '{fileName}'.");
        }

        if (string.Equals(validated.Extension, ".pptx", StringComparison.OrdinalIgnoreCase))
        {
            await using var ms = new MemoryStream(bytes, writable: false);
            if (!FileContentValidator.ValidatePptxContainer(ms))
            {
                throw McpToolException.UnsupportedFormat("invalid_pptx_package", "PPTX package failed OPC container, DTD, macro, or external link security checks.");
            }
        }

        var existingNode = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
        FileNode? parentNode = null;
        if (existingNode is not null)
        {
            if (existingNode.Kind == FileNodeKind.Folder)
            {
                throw McpToolException.Conflict("path_conflict", $"'{displayPath}' is a folder, not a file.");
            }
        }
        else
        {
            if (!create)
            {
                throw McpToolException.PreconditionRequired(
                    $"File '{displayPath}' does not exist.",
                    hint: "Pass 'create: true' to create a new file at this path.");
            }
            parentNode = await tree.ResolveAsync(workspaceId, segments[..^1], cancellationToken);
            if (parentNode is null || parentNode.Kind is not (FileNodeKind.Folder or FileNodeKind.Markdown or FileNodeKind.Html) || parentNode.DeletedAt is not null)
            {
                throw McpToolException.NotFound("Parent folder or document does not exist.", hint: "Create ancestor folders with 'folder_create' or create the parent page first.");
            }
        }

        return await CommitFileWriteAsync(
            workspaceId, existingNode, parentNode, fileName, displayPath,
            validated, bytes, create, ifMatch, cleanNote, guard, record, cancellationToken);
    }

    [McpServerTool(Name = "file_share_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List share links configured for a file, folder, or workspace root (omit nodeId or pass root node ID for whole-workspace shares).")]
    public async Task<IReadOnlyList<FileShareDto>> ListShares(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Optional node GUID; omit to target the workspace root share links.")] Guid? nodeId = null,
        CancellationToken cancellationToken = default)
    {
        var (_, node) = await ResolveShareTargetAsync(workspaceId, nodeId, cancellationToken);
        var links = await db.FileShareLinks.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.FileNodeId == node.Id)
            .OrderByDescending(item => item.CreatedAt)
            .ToListAsync(cancellationToken);

        return links.Select(ToShareDto).ToArray();
    }

    [McpServerTool(Name = "file_share_manage", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create, update, pause, activate, or disable a share link on a file, folder, or workspace root (omit nodeId for whole-workspace shares).")]
    public async Task<FileShareDto> ManageShare(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Optional node GUID; omit to target the workspace root share links.")] Guid? nodeId = null,
        [Description("Action: create | update | pause | activate | disable.")] string action = "",
        [Description("Existing share link GUID (required for update/pause/activate/disable).")] Guid? shareId = null,
        [Description("Optional access passcode (6-64 chars) when action='create' or action='update' with accessCodeMode='set'.")] string? accessCode = null,
        [Description("Optional duration in hours (1-720) when action='create' or action='update' with expiryMode='set_duration'.")] int? durationHours = null,
        [Description("Include child/referenced pages (default false; forced true for workspace root) when action='create'.")] bool includeSubpages = false,
        [Description("Optional metadata label (max 80 chars, no control characters) for action='create' or action='update'.")] string? label = null,
        [Description("Expiry policy for action='update': keep | set_duration | never.")] string? expiryMode = null,
        [Description("Access code policy for action='update': keep | set | clear.")] string? accessCodeMode = null,
        CancellationToken cancellationToken = default)
    {
        var (_, node) = await ResolveShareTargetAsync(workspaceId, nodeId, cancellationToken);
        var targetNodeId = node.Id;
        var effectiveIncludeSubpages = node.ParentId is null || includeSubpages;

        var normalizedAction = action.Trim().ToLowerInvariant();
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ShareAssetScope.OrderWithPrivateWritesAsync(db, workspaceId, ctx.RequireAuthorizationSubject(), cancellationToken);

        if (normalizedAction == "create")
        {
            if (accessCode is { Length: > 0 and < 6 or > 64 } || durationHours is < 1 or > 720)
            {
                throw McpToolException.Validation("Access code must be 6-64 chars (or omitted) and durationHours 1-720.");
            }
            var normalizedLabel = NormalizeShareLabel(label);

            Guid[] allowedAssets = [];
            if (!effectiveIncludeSubpages && node.CurrentRevisionId is { } revId && node.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
            {
                var blobKey = await db.FileRevisions.AsNoTracking()
                    .Where(item => item.Id == revId)
                    .Select(item => item.BlobKey)
                    .SingleOrDefaultAsync(cancellationToken);
                if (blobKey is not null)
                {
                    allowedAssets = await ShareAssetScope.ExtractAllowedAssetIdsAsync(db, tree, blobs, node, blobKey, cancellationToken);
                }
            }

            var link = new FileShareLink
            {
                WorkspaceId = workspaceId,
                FileNodeId = targetNodeId,
                Slug = SitePublicLinkAccess.NewSlug(),
                CodeHash = SitePublicLinkAccess.HashCode(accessCode),
                Label = normalizedLabel,
                CodeVersion = 1,
                UpdatedAt = null,
                IncludeSubpages = effectiveIncludeSubpages,
                AllowedAssetNodeIds = allowedAssets,
                CreatedAt = now,
                ExpiresAt = durationHours is { } hours ? now.AddHours(hours) : null
            };
            db.FileShareLinks.Add(link);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToShareDto(link);
        }

        var targetShareId = shareId ?? throw McpToolException.Validation("'shareId' is required for update/pause/activate/disable.");
        var existing = await db.FileShareLinks
            .SingleOrDefaultAsync(item => item.Id == targetShareId && item.WorkspaceId == workspaceId && item.FileNodeId == targetNodeId, cancellationToken)
            ?? throw McpToolException.NotFound("Share link not found for this node.");

        if (existing.DisabledAt is not null)
        {
            throw McpToolException.Conflict("disabled_link", "Share link is permanently disabled.");
        }

        switch (normalizedAction)
        {
            case "update":
                if (label is not null)
                {
                    existing.Label = NormalizeShareLabel(label);
                }
                var effectiveExpiryMode = string.IsNullOrWhiteSpace(expiryMode)
                    ? "keep"
                    : expiryMode.Trim().ToLowerInvariant();
                switch (effectiveExpiryMode)
                {
                    case "keep":
                        if (durationHours is not null)
                            throw McpToolException.Validation("'durationHours' must be omitted when expiryMode='keep'.");
                        break;
                    case "never":
                        if (durationHours is not null)
                            throw McpToolException.Validation("'durationHours' must be omitted when expiryMode='never'.");
                        existing.ExpiresAt = null;
                        break;
                    case "set_duration":
                        if (durationHours is null or < 1 or > 720)
                            throw McpToolException.Validation("'durationHours' must be between 1 and 720 when expiryMode='set_duration'.");
                        existing.ExpiresAt = now.AddHours(durationHours.Value);
                        break;
                    default:
                        throw McpToolException.Validation($"Unsupported expiryMode '{expiryMode}'. Expected keep, set_duration, or never.");
                }
                var effectiveCodeMode = string.IsNullOrWhiteSpace(accessCodeMode)
                    ? "keep"
                    : accessCodeMode.Trim().ToLowerInvariant();
                switch (effectiveCodeMode)
                {
                    case "keep":
                        if (!string.IsNullOrEmpty(accessCode))
                            throw McpToolException.Validation("'accessCode' must be omitted when accessCodeMode='keep'.");
                        break;
                    case "clear":
                        if (!string.IsNullOrEmpty(accessCode))
                            throw McpToolException.Validation("'accessCode' must be omitted when accessCodeMode='clear'.");
                        existing.CodeHash = null;
                        existing.CodeVersion += 1;
                        break;
                    case "set":
                        if (string.IsNullOrEmpty(accessCode) || accessCode.Length is < 6 or > 64)
                            throw McpToolException.Validation("'accessCode' must be 6-64 chars when accessCodeMode='set'.");
                        existing.CodeHash = SitePublicLinkAccess.HashCode(accessCode);
                        existing.CodeVersion += 1;
                        break;
                    default:
                        throw McpToolException.Validation($"Unsupported accessCodeMode '{accessCodeMode}'. Expected keep, set, or clear.");
                }
                existing.UpdatedAt = now;
                break;
            case "pause":
                existing.PausedAt = now;
                break;
            case "activate" or "enable":
                if (existing.ExpiresAt is { } exp && exp <= now)
                {
                    throw McpToolException.Conflict("expired_link", "Share link has already expired.");
                }
                existing.PausedAt = null;
                break;
            case "disable":
                existing.DisabledAt = now;
                break;
            default:
                throw McpToolException.Validation($"Unsupported share action '{action}'. Expected create, update, pause, activate, or disable.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToShareDto(existing);
    }

    private async Task<FilePutResultDto> CommitFileWriteAsync(
        Guid workspaceId,
        FileNode? existingNode,
        FileNode? parentNode,
        string fileName,
        string displayPath,
        ValidatedFile validated,
        byte[] bytes,
        bool create,
        string? ifMatch,
        string? note,
        Func<CancellationToken, Task>? guard,
        Func<FilePutResultDto, CancellationToken, Task>? record,
        CancellationToken cancellationToken)
    {
        async Task GuardTargetAsync(CancellationToken ct)
        {
            if (guard is not null)
            {
                await guard(ct);
                await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, ct);
            }
            var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(row => row.WorkspaceId == workspaceId
                && row.Id == (existingNode ?? parentNode)!.Id && row.DeletedAt == null, ct);
            if (node is null) throw McpToolException.NotFound("Requested file or folder not found.");
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        FilePutResultDto Describe(Guid id, FileRevision revision, bool created, bool unchanged = false) =>
            new(workspaceId, id, displayPath, revision.Id, revision.RevisionNumber, revision.Sha256,
                revision.Length, revision.SourceKind, created, unchanged);
        if (existingNode is not null)
        {
            if (create && string.IsNullOrWhiteSpace(ifMatch))
            {
                throw McpToolException.RevisionConflict(
                    $"File '{displayPath}' already exists.",
                    currentRevisionId: existingNode.CurrentRevisionId,
                    errorCode: "path_conflict",
                    hint: "Pass the current 'revisionId' as 'ifMatch' to update an existing file.");
            }
            if (existingNode.Kind != validated.Kind || existingNode.CurrentRevisionId is null
                || !string.Equals(Path.GetExtension(existingNode.Name), validated.Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw McpToolException.Conflict("type_conflict", $"Existing node '{existingNode.Name}' has incompatible kind or extension.");
            }

            var expectedRev = McpRequestContext.ParseRevisionMatch(ifMatch, existingNode.CurrentRevisionId);
            var currentRev = await db.FileRevisions.AsNoTracking()
                .SingleAsync(item => item.Id == existingNode.CurrentRevisionId, cancellationToken);
            if (currentRev.Sha256 == hash && currentRev.ContentType == validated.ContentType)
            {
                var unchanged = Describe(existingNode.Id, currentRev, false, true);
                if (record is null) return unchanged;
                return await TrackingWrite.ExecuteAsync(db, async ct =>
                {
                    await GuardTargetAsync(ct);
                    if (!await db.FileNodes.AnyAsync(row => row.Id == existingNode.Id && row.CurrentRevisionId == currentRev.Id, ct))
                        throw McpToolException.RevisionConflict("Document changed concurrently.");
                    return unchanged;
                }, cancellationToken, record);
            }

            var outcome = await revisionWriter.AdvanceExistingAsync(
                workspaceId,
                existingNode,
                expectedRev,
                validated.ContentType,

                bytes.Length,
                hash,
                ctx.RequireAuthorizationSubject(),
                ctx.User,
                async (blobKey, ct) =>
                {
                    await using var ms = new MemoryStream(bytes, writable: false);
                    await blobs.PutAsync(blobKey, ms, ct);
                },
                cancellationToken,
                note: note, requireExecutionAuthority: GuardTargetAsync,
                recordResult: record is null ? null : (outcome, ct) => record(Describe(existingNode.Id, outcome.Revision!, false), ct));

            return outcome.Status switch
            {
                AdvanceRevisionStatus.NodeNotFound => throw McpToolException.NotFound("Node was deleted or moved."),
                AdvanceRevisionStatus.Conflict => throw McpToolException.RevisionConflict(
                    "Document changed concurrently.",
                    currentRevisionId: outcome.CurrentRevisionId),
                AdvanceRevisionStatus.TreeConflict => throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry."),
                AdvanceRevisionStatus.Updated => Describe(existingNode.Id, outcome.Revision!, false),
                _ => throw new InvalidOperationException($"Unexpected advance outcome: {outcome.Status}")
            };
        }

        var createOutcome = await revisionWriter.CreateNewNodeAsync(
            workspaceId,
            null,
            parentNode!.Id,
            fileName,
            validated.Kind,
            validated.ContentType,

            bytes.Length,
            hash,
            ctx.RequireAuthorizationSubject(),
            ctx.User,
            async (blobKey, ct) =>
            {
                await using var ms = new MemoryStream(bytes, writable: false);
                await blobs.PutAsync(blobKey, ms, ct);
            },
            cancellationToken,
            note: note, requireExecutionAuthority: GuardTargetAsync,
            recordResult: record is null ? null : (outcome, ct) => record(Describe(outcome.Node!.Id, outcome.Revision!, true), ct));

        return createOutcome.Status switch
        {
            CreateNodeStatus.ParentNotFound => throw McpToolException.NotFound("Parent folder no longer exists."),
            CreateNodeStatus.PathConflict => throw McpToolException.Conflict("path_conflict", $"Another node already exists at '{displayPath}'."),
            CreateNodeStatus.TreeConflict => throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry."),
            CreateNodeStatus.Created => Describe(createOutcome.Node!.Id, createOutcome.Revision!, true),
            _ => throw new InvalidOperationException($"Unexpected create outcome: {createOutcome.Status}")
        };
    }

    private static string InferTextDeclaredMime(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".md") return "text/markdown";
        if (ext == ".html") return "text/html";
        if (FileContentValidator.IsPlainTextAttachment(fileName)) return "application/octet-stream";
        throw McpToolException.UnsupportedFormat(
            "unsupported_format",
            $"'{fileName}' is not a Markdown, HTML, or plain-text document.",
            hint: "Use 'file_put_binary' for images, PDF, or binary attachments.");
    }

    private static string InferBinaryDeclaredMime(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".md" or ".html" => throw McpToolException.UnsupportedFormat(
                "unsupported_format",
                "Use 'file_put_text' for Markdown (.md) and HTML (.html) files."),
            _ => "application/octet-stream"
        };

    private static string NormalizeShareLabel(string? raw)
    {
        if (raw is null) return string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.Length > 80 || trimmed.Any(char.IsControl))
            throw McpToolException.Validation("Share label must be at most 80 characters and contain no control characters.");
        return trimmed;
    }

    private static FileShareDto ToShareDto(FileShareLink link) => new(
        link.Id,
        link.Slug,
        $"/share/{link.Slug}",
        link.IncludeSubpages,
        link.CodeHash is not null,
        link.CreatedAt,
        link.ExpiresAt,
        link.PausedAt,
        link.DisabledAt,
        link.Label,
        link.CodeVersion,
        link.UpdatedAt);

    public sealed record FileGetDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        string Name,
        string Kind,
        long TreeVersion,
        string TreeVersionTag,
        Guid RevisionId,
        Guid ETagRevisionId,
        int RevisionNumber,
        bool IsCurrent,
        string MimeType,
        long Length,
        string Sha256,
        string SourceKind,
        string? SourceClientId,
        string? Note,
        DateTimeOffset CreatedAt,
        bool IsText,
        string? Content,
        int OffsetChars,
        int? TotalChars,
        int? TotalCodePoints,
        int? NormalizedCodePoints,
        bool HasMore,
        int? NextOffsetChars,
        string? AssetState,
        string? ExtractedTextExcerpt,
        string? Hint);

    public sealed record FilePreviewDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid RevisionId,
        string MimeType,
        bool SandboxCspApplied,
        string Html);

    public sealed record FileAssetStateDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        string Name,
        string Kind,
        string State,
        Guid SourceRevisionId,
        Guid? PreviewRevisionId,
        int? PageCount,
        int Attempts,
        string? Reason,
        bool SearchIndexed,
        int? SearchExtractedTextLength,
        string? SearchGeneratedSummary);

    private async Task<(WorkspaceRole Role, FileNode Node)> ResolveShareTargetAsync(
        Guid workspaceId, Guid? nodeId, CancellationToken cancellationToken)
    {
        if (nodeId is null)
        {
            var (_, rootRole) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.Admin, cancellationToken);
            var root = await tree.EnsureRootAsync(workspaceId, cancellationToken);
            ctx.RecordAuditResult("workspace", workspaceId, workspaceId, 1);
            return (rootRole, root);
        }
        var maybeRoot = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId.Value && item.WorkspaceId == workspaceId
                && item.ParentId == null && item.DeletedAt == null, cancellationToken);
        if (maybeRoot is not null)
        {
            var (_, rootRole) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.Admin, cancellationToken);
            ctx.RecordAuditResult("workspace", workspaceId, workspaceId, 1);
            return (rootRole, maybeRoot);
        }
        var (_, role, node, _) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, null, WorkspaceRole.ReadOnly, allowFolder: true, cancellationToken);
        if (role < WorkspaceRole.Admin)
            throw McpToolException.Forbidden("Only the workspace owner can manage share links.");
        return (role, node);
    }

    public sealed record FilePutResultDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid RevisionId,
        int RevisionNumber,
        string Sha256,
        long Length,
        string SourceKind,
        bool Created,
        bool Unchanged);

    public sealed record FileShareDto(
        Guid ShareId,
        string Slug,
        string Url,
        bool IncludeSubpages,
        bool RequiresCode,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? PausedAt,
        DateTimeOffset? DisabledAt,
        string Label,
        int CodeVersion,
        DateTimeOffset? UpdatedAt);
}
