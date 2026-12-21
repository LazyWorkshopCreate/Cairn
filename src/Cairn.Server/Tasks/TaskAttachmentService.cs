using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record TaskAttachmentView(
    Guid AttachmentId,
    Guid ProjectId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    bool Previewable,
    string PreviewKind,
    string ContentPath,
    string? PreviewPath,
    DateTimeOffset UploadedAt);

internal sealed record TaskAttachmentPatch(Guid[] Add, Guid[] Remove);

internal sealed record AttachmentChanges(Guid[] Added, Guid[] Removed)
{
    public static readonly AttachmentChanges Empty = new([], []);
}

public sealed record AttachmentContentStream(Stream Stream, string FileName, string ContentType, bool AllowInline);

public sealed record AttachmentPreviewResult(string ContentType, string Body, bool IsHtml);

public sealed class TaskAttachmentService(
    CairnDbContext db,
    ProjectAccessService access,
    IImmutableBlobStore blobs,
    UploadStagingBudget staging,
    TimeProvider clock,
    IConfiguration configuration)
{
    public const int MaxStagedPerUserPerProject = 50;
    public const int MaxAttachmentsPerTask = 20;
    public const int MaxAttachmentsPerEvent = 10;
    public const int MaxAttachmentsPerRequirement = 20;
    public const int MaxPatchAttachmentsTotal = 20;
    public static readonly TimeSpan StagedLifetime = TimeSpan.FromHours(24);

    public static TaskAttachmentView ToView(TaskAttachment row)
    {
        var contentPath = $"/v1/projects/{row.ProjectId:D}/tasks/attachments/{row.Id:D}/content";
        var previewPath = row.PreviewKind is "html_sandbox" or "text"
            ? $"/v1/projects/{row.ProjectId:D}/tasks/attachments/{row.Id:D}/preview"
            : null;
        return new TaskAttachmentView(
            row.Id,
            row.ProjectId,
            row.FileName,
            row.ContentType,
            row.SizeBytes,
            row.Sha256,
            row.PreviewKind != "none",
            row.PreviewKind,
            contentPath,
            previewPath,
            row.UploadedAt);
    }

    public Task<TaskAttachmentView> StageUploadAsync(
        Guid projectId, Guid actorId, string? fileName, string? declaredContentType,
        long? declaredLength, Stream body, CancellationToken ct) =>
        StageUploadAsync(projectId, actorId, fileName, declaredContentType, declaredLength, body, null, null, ct);

    internal async Task<TaskAttachmentView> StageUploadAsync(
        Guid projectId, Guid actorId, string? fileName, string? declaredContentType,
        long? declaredLength, Stream body, Guid? requestId, Func<CancellationToken, Task>? requireExecutionAuthority, CancellationToken ct)
    {
        await RequireWriteAsync(projectId, actorId, ct);

        var name = fileName?.Trim() ?? string.Empty;
        if (FileContentValidator.HasUnsafeName(name))
            throw new TrackingException(422, "validation_error", "fileName");

        if (FileContentValidator.IsBannedName(name))
            throw new TrackingException(400, "unsupported_format", "fileName");
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var limit = FileContentValidator.LimitFor(name);
        if (declaredLength > limit)
            throw new TrackingException(413, "payload_too_large");
        if (declaredLength == 0)
            throw new TrackingException(422, "validation_error", "file");
        if (requestId is Guid recorded && await db.TaskAttachments.AsNoTracking().SingleOrDefaultAsync(item => item.Id == recorded
                && item.ProjectId == projectId && item.UploadedBy == actorId && item.FileName == name, ct) is { } existing)
            return ToView(existing);

        var now = clock.GetUtcNow();
        var stagedCount = await db.TaskAttachments.AsNoTracking()
            .CountAsync(a => a.ProjectId == projectId && a.UploadedBy == actorId
                && a.ScopeKind == "staged" && a.ExpiresAt > now, ct);
        if (stagedCount >= MaxStagedPerUserPerProject)
            throw new TrackingException(429, "too_many_staged_attachments");

        var reserve = declaredLength is long declared and > 0 ? Math.Min(declared, limit) : limit;
        if (!await staging.TryAcquireAsync(reserve, ct))
            throw new TrackingException(429, "upload_staging_busy");

        var stagingRoot = Path.Combine(
            configuration["Blob:RootPath"] is { Length: > 0 } root ? Path.GetFullPath(root) : Path.GetTempPath(),
            ".upload-staging");
        Cairn.Server.Hosting.DataDirectory.CreatePrivate(stagingRoot);
        var temporary = Path.Combine(stagingRoot, "kb-task-att-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            long length = 0;
            var head = new byte[64];
            var headLength = 0;
            var tail = new byte[2];
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 81920, Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Cairn.Server.Hosting.DataDirectory.FileMode;
            await using (var destination = new FileStream(temporary, options))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await body.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    length += read;
                    if (length > limit)
                        throw new TrackingException(413, "payload_too_large");
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(read, head.Length - headLength);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }
                    if (read >= 2) { tail[0] = buffer[read - 2]; tail[1] = buffer[read - 1]; }
                    else if (read == 1) { tail[0] = tail[1]; tail[1] = buffer[0]; }
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await destination.FlushAsync(ct);
            }

            if (length == 0)
                throw new TrackingException(422, "validation_error", "file");

            if (extension is ".md" or ".html")
            {
                try { FileContentValidator.StrictDecode(await File.ReadAllBytesAsync(temporary, ct)); }
                catch (DecoderFallbackException)
                {
                    throw new TrackingException(422, "unsupported_format", "file");
                }
            }

            var candidateContentType = ResolveCandidateContentType(extension, declaredContentType);
            var validated = FileContentValidator.Validate(name, candidateContentType,
                head.AsSpan(0, headLength), tail.AsSpan(0, (int)Math.Min(2, length)), length);
            if (validated is null)
                throw new TrackingException(422, "unsupported_format", "file");
            if (length > validated.Value.MaxBytes)
                throw new TrackingException(413, "payload_too_large");

            if (extension == ".pptx")
            {
                await using var package = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, FileOptions.Asynchronous);
                if (!FileContentValidator.ValidatePptxContainer(package))
                    throw new TrackingException(422, "invalid_pptx_package", "file");
            }

            var previewKind = await ResolvePreviewKindAsync(name, validated.Value, temporary, length, ct);

            string sha256;
            await using (var hashStream = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var sha = SHA256.Create();
                sha256 = Convert.ToHexStringLower(await sha.ComputeHashAsync(hashStream, ct));
            }

            var attachmentId = requestId ?? Guid.NewGuid();
            var storageId = requestId is null ? attachmentId : Guid.NewGuid();
            var blobKey = $"task/{projectId:N}/{storageId:N}/{sha256[..32]}";
            await using (var uploadStream = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await blobs.PutAsync(blobKey, uploadStream, ct);
            }

            var uploadedAt = clock.GetUtcNow();
            var entity = new TaskAttachment
            {
                Id = attachmentId,
                ProjectId = projectId,
                ScopeKind = "staged",
                FileName = name,
                ContentType = validated.Value.ContentType,
                PreviewKind = previewKind,
                SizeBytes = length,
                Sha256 = sha256,
                BlobKey = blobKey,
                UploadedBy = actorId,
                UploadedAt = uploadedAt,
                ExpiresAt = uploadedAt.Add(StagedLifetime)
            };

            try
            {
                if (requireExecutionAuthority is null)
                {
                    db.TaskAttachments.Add(entity);
                    await db.SaveChangesAsync(ct);
                }
                else if (db.Database.CurrentTransaction is not null)
                {
                    SerializableRetry.OnRollback(db, _ => DeleteBlobBestEffortAsync(blobKey));
                    await requireExecutionAuthority(ct);
                    await RequireWriteAsync(projectId, actorId, ct);
                    db.TaskAttachments.Add(entity);
                    await db.SaveChangesAsync(ct);
                }
                else
                {
                    await TrackingWrite.ExecuteAsync(db, async token =>
                    {
                        await requireExecutionAuthority(token);
                        await RequireWriteAsync(projectId, actorId, token);
                        db.TaskAttachments.Add(entity);
                        return true;
                    }, ct);
                }
            }
            catch
            {
                await DeleteBlobBestEffortAsync(blobKey);
                throw;
            }

            return ToView(entity);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            staging.Release(reserve);
        }
    }

    public async Task DeleteStagedAsync(Guid projectId, Guid attachmentId, Guid actorId, CancellationToken ct)
    {
        await RequireWriteAsync(projectId, actorId, ct);
        var blobKey = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.Id == attachmentId && a.ProjectId == projectId
                && a.ScopeKind == "staged" && a.UploadedBy == actorId)
            .Select(a => a.BlobKey)
            .SingleOrDefaultAsync(ct) ?? throw new TrackingException(404, "not_found");

        var deleted = await db.TaskAttachments
            .Where(a => a.Id == attachmentId && a.ProjectId == projectId
                && a.ScopeKind == "staged" && a.UploadedBy == actorId)
            .ExecuteDeleteAsync(ct);
        if (deleted != 1)
            throw new TrackingException(404, "not_found");

        try { await blobs.DeleteAsync(blobKey, ct); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task DeleteBlobBestEffortAsync(string blobKey)
    {
        try { await blobs.DeleteAsync(blobKey, CancellationToken.None); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal async Task<List<TaskAttachment>> ValidateStagedForBindAsync(
        Guid projectId, Guid actorId, Guid[] ids, DateTimeOffset now, string field, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var rows = await db.TaskAttachments.Where(a => ids.Contains(a.Id)).ToListAsync(ct);
        var byId = rows.ToDictionary(a => a.Id);
        var ordered = new List<TaskAttachment>(ids.Length);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var row) || row.ProjectId != projectId || row.UploadedBy != actorId)
                throw new TrackingException(404, "not_found", field);
            if (row.ScopeKind != "staged" || row.ExpiresAt is null || row.ExpiresAt <= now)
                throw new TrackingException(422, "validation_error", field);
            ordered.Add(row);
        }
        return ordered;
    }

    internal static void BindRowsToTask(List<TaskAttachment> rows, Guid taskId, long version)
    {
        foreach (var row in rows)
        {
            row.ScopeKind = "task";
            row.TaskId = taskId;
            row.EventVersion = null;
            row.AddedVersion = version;
            row.RemovedVersion = null;
            row.ExpiresAt = null;
        }
    }

    internal static void BindRowsToEvent(List<TaskAttachment> rows, Guid taskId, long eventVersion)
    {
        foreach (var row in rows)
        {
            row.ScopeKind = "event";
            row.TaskId = taskId;
            row.EventVersion = eventVersion;
            row.AddedVersion = eventVersion;
            row.RemovedVersion = null;
            row.ExpiresAt = null;
        }
    }

    internal static void BindRowsToRequirement(List<TaskAttachment> rows, Guid requirementId, long version)
    {
        foreach (var row in rows)
        {
            row.ScopeKind = "requirement";
            row.RequirementId = requirementId;
            row.TaskId = null;
            row.EventVersion = null;
            row.AddedVersion = version;
            row.RemovedVersion = null;
            row.ExpiresAt = null;
        }
    }

    internal async Task<List<TaskAttachment>> ValidateStagedForRequirementAsync(
        Guid projectId, Guid actorId, Guid[] ids, DateTimeOffset now, string field, CancellationToken ct)
    {
        if (ids.Length > MaxAttachmentsPerRequirement)
            throw new TrackingException(422, "validation_error", field);
        return await ValidateStagedForBindAsync(projectId, actorId, ids, now, field, ct);
    }

    internal async Task<(List<TaskAttachment> ToAdd, List<TaskAttachment> ToRemove)> PrepareRequirementPatchAsync(
        Guid projectId, Guid requirementId, Guid actorId, TaskAttachmentPatch patch, DateTimeOffset now, CancellationToken ct)
    {
        if (patch.Add.Length == 0 && patch.Remove.Length == 0)
            return ([], []);

        var active = await db.TaskAttachments
            .Where(a => a.RequirementId == requirementId && a.ProjectId == projectId
                && a.ScopeKind == "requirement" && a.RemovedVersion == null)
            .ToListAsync(ct);
        var activeById = active.ToDictionary(a => a.Id);

        var toRemove = new List<TaskAttachment>(patch.Remove.Length);
        foreach (var id in patch.Remove)
        {
            if (!activeById.TryGetValue(id, out var existing))
                throw new TrackingException(404, "not_found", "attachments");
            toRemove.Add(existing);
        }

        if (active.Count - toRemove.Count + patch.Add.Length > MaxAttachmentsPerRequirement)
            throw new TrackingException(422, "validation_error", "attachments");
        if (patch.Add.Any(activeById.ContainsKey))
            throw new TrackingException(422, "validation_error", "addAttachmentIds");

        var toAdd = await ValidateStagedForRequirementAsync(projectId, actorId, patch.Add, now, "addAttachmentIds", ct);
        return (toAdd, toRemove);
    }

    internal static AttachmentChanges ApplyPreparedRequirementPatch(
        List<TaskAttachment> toAdd, List<TaskAttachment> toRemove, Guid requirementId, long version)
    {
        foreach (var row in toRemove)
            row.RemovedVersion = version;
        BindRowsToRequirement(toAdd, requirementId, version);
        return new AttachmentChanges(
            toAdd.Select(a => a.Id).ToArray(),
            toRemove.Select(a => a.Id).ToArray());
    }

    public async Task<TaskAttachmentView[]> ListRequirementAttachmentsAsync(
        Guid projectId, Guid requirementId, Guid actorId, CancellationToken ct)
    {
        var role = await access.RoleAsync(projectId, actorId, ct);
        if (role == WorkspaceRole.None) throw new TrackingException(404, "not_found");
        var rows = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.RequirementId == requirementId && a.ProjectId == projectId
                && a.ScopeKind == "requirement" && a.RemovedVersion == null)
            .OrderBy(a => a.AddedVersion).ThenBy(a => a.UploadedAt).ThenBy(a => a.Id)
            .ToListAsync(ct);
        return rows.Select(ToView).ToArray();
    }

    public async Task<Dictionary<Guid, int>> CountActiveByRequirementAsync(
        IReadOnlyCollection<Guid> requirementIds, CancellationToken ct)
    {
        if (requirementIds.Count == 0) return [];
        var ids = requirementIds.Distinct().ToArray();
        var counts = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.RequirementId != null && ids.Contains(a.RequirementId.Value)
                && a.ScopeKind == "requirement" && a.RemovedVersion == null)
            .GroupBy(a => a.RequirementId!.Value)
            .Select(g => new { RequirementId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        return counts.ToDictionary(row => row.RequirementId, row => row.Count);
    }

    /// <summary>
    /// Removes every task_attachments row owned by the requirement (active and previously soft-removed
    /// history included), returning their blob keys. The composite FK is ON DELETE RESTRICT, so this
    /// must run inside the same transaction that deletes the requirement; callers delete the blobs
    /// best-effort after commit.
    /// </summary>
    public async Task<string[]> DeleteRequirementAttachmentsAsync(
        Guid projectId, Guid requirementId, CancellationToken ct)
    {
        var keys = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.RequirementId == requirementId)
            .Select(a => a.BlobKey)
            .Distinct()
            .ToListAsync(ct);
        await db.TaskAttachments
            .Where(a => a.ProjectId == projectId && a.RequirementId == requirementId)
            .ExecuteDeleteAsync(ct);
        return keys.ToArray();
    }

    public async Task DeleteBlobsAsync(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            try { await blobs.DeleteAsync(key, CancellationToken.None); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal async Task<(List<TaskAttachment> ToAdd, List<TaskAttachment> ToRemove)> PrepareTaskPatchAsync(
        Guid projectId, Guid taskId, Guid actorId, TaskAttachmentPatch? patch, DateTimeOffset now, CancellationToken ct)
    {
        if (patch is null || (patch.Add.Length == 0 && patch.Remove.Length == 0))
            return ([], []);

        var active = await db.TaskAttachments
            .Where(a => a.TaskId == taskId && a.ProjectId == projectId
                && a.ScopeKind == "task" && a.RemovedVersion == null)
            .ToListAsync(ct);
        var activeById = active.ToDictionary(a => a.Id);

        var toRemove = new List<TaskAttachment>(patch.Remove.Length);
        foreach (var id in patch.Remove)
        {
            if (!activeById.TryGetValue(id, out var existing))
                throw new TrackingException(404, "not_found", "attachments");
            toRemove.Add(existing);
        }

        if (active.Count - toRemove.Count + patch.Add.Length > MaxAttachmentsPerTask)
            throw new TrackingException(422, "validation_error", "attachments");

        var toAdd = await ValidateStagedForBindAsync(projectId, actorId, patch.Add, now, "attachments", ct);
        return (toAdd, toRemove);
    }

    internal static AttachmentChanges ApplyPreparedTaskPatch(
        List<TaskAttachment> toAdd, List<TaskAttachment> toRemove, Guid taskId, long version)
    {
        foreach (var row in toRemove)
            row.RemovedVersion = version;
        BindRowsToTask(toAdd, taskId, version);
        return new AttachmentChanges(
            toAdd.Select(a => a.Id).ToArray(),
            toRemove.Select(a => a.Id).ToArray());
    }

    public async Task<Dictionary<Guid, TaskAttachmentView>> ProjectAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var unique = ids.Distinct().ToArray();
        var rows = await db.TaskAttachments.AsNoTracking()
            .Where(a => unique.Contains(a.Id))
            .ToListAsync(ct);
        return rows.ToDictionary(a => a.Id, ToView);
    }

    public async Task<TaskAttachmentView> ReadAsync(Guid projectId, Guid attachmentId, Guid actorId, CancellationToken ct)
    {
        var row = await LoadAuthorizedAsync(projectId, attachmentId, actorId, ct);
        if (row.RemovedVersion is not null)
            throw new TrackingException(404, "not_found");
        return ToView(row);
    }

    public async Task<AttachmentContentStream> OpenContentAsync(
        Guid projectId, Guid attachmentId, Guid actorId, bool download, CancellationToken ct)
    {
        var row = await LoadAuthorizedAsync(projectId, attachmentId, actorId, ct);
        var allowInline = !download && row.PreviewKind is "image" or "media";
        var contentType = allowInline ? row.ContentType
            : row.PreviewKind == "html_sandbox" ? "text/plain; charset=utf-8" : "application/octet-stream";
        Stream stream;
        try { stream = blobs.OpenRead(row.BlobKey); }
        catch (FileNotFoundException) { throw new TrackingException(503, "storage_unavailable"); }
        return new AttachmentContentStream(stream, row.FileName, contentType, allowInline);
    }

    public async Task<AttachmentPreviewResult> RenderPreviewAsync(
        Guid projectId, Guid attachmentId, Guid actorId, string? theme, CancellationToken ct, bool wide = false)
    {
        var row = await LoadAuthorizedAsync(projectId, attachmentId, actorId, ct);
        if (row.PreviewKind is not ("html_sandbox" or "text"))
            throw new TrackingException(415, "unsupported_preview");

        byte[] bytes;
        try { bytes = await blobs.ReadAsync(row.BlobKey, ct); }
        catch (FileNotFoundException) { throw new TrackingException(503, "storage_unavailable"); }

        if (row.PreviewKind == "text")
        {
            if (bytes.Length > FileContentValidator.PlainTextAttachmentDiffLimit
                || !FileContentValidator.IsStrictUtf8WithoutNull(bytes))
                throw new TrackingException(415, "unsupported_preview");
            return new AttachmentPreviewResult("text/plain; charset=utf-8", Encoding.UTF8.GetString(bytes), false);
        }

        string source;
        try { source = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new TrackingException(415, "unsupported_preview"); }

        var normalizedTheme = theme is "light" or "dark" or "system" ? theme : "light";
        var kind = Path.GetExtension(row.FileName).Equals(".html", StringComparison.OrdinalIgnoreCase)
            ? FileNodeKind.Html : FileNodeKind.Markdown;
        var html = await PreviewHtmlBuilder.RenderStandaloneAttachmentAsync(source, kind, normalizedTheme, wide);
        return new AttachmentPreviewResult("text/html; charset=utf-8", html, true);
    }

    private async Task<TaskAttachment> LoadAuthorizedAsync(Guid projectId, Guid attachmentId, Guid actorId, CancellationToken ct)
    {
        var row = await db.TaskAttachments.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == attachmentId && a.ProjectId == projectId, ct)
            ?? throw new TrackingException(404, "not_found");
        // Requirement attachments disappear with their binding; task/event history keeps its own
        // read semantics (removed task attachments remain resolvable by direct ID for readers).
        if (row.RemovedVersion is not null && row.ScopeKind == "requirement")
            throw new TrackingException(404, "not_found");

        var role = await access.RoleAsync(projectId, actorId, ct);
        if (row.ScopeKind == "staged")
        {
            if (row.UploadedBy != actorId || role < WorkspaceRole.ReadWrite
                || row.ExpiresAt is null || row.ExpiresAt <= clock.GetUtcNow())
                throw new TrackingException(404, "not_found");
        }
        else if (role < WorkspaceRole.ReadOnly)
        {
            throw new TrackingException(404, "not_found");
        }
        return row;
    }

    private async Task RequireWriteAsync(Guid projectId, Guid actorId, CancellationToken ct)
    {
        var role = await access.RoleAsync(projectId, actorId, ct);
        if (role == WorkspaceRole.None) throw new TrackingException(404, "not_found");
        if (role < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
    }

    private static string? ResolveCandidateContentType(string extension, string? declaredContentType)
    {
        var mediaType = declaredContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(mediaType) && mediaType != "application/octet-stream")
            return declaredContentType;

        return extension switch
        {
            ".md" => "text/markdown",
            ".html" => "text/html",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => declaredContentType
        };
    }

    private static async Task<string> ResolvePreviewKindAsync(
        string fileName, ValidatedFile validated, string temporaryPath, long length, CancellationToken ct)
    {
        if (validated.Kind == FileNodeKind.Image)
            return "image";
        if (validated.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
            return "html_sandbox";
        if (validated.Extension is ".mp4" or ".mp3" or ".m4a")
            return "media";
        if (FileContentValidator.IsPlainTextAttachment(fileName)
            && length <= FileContentValidator.PlainTextAttachmentDiffLimit)
        {
            var bytes = await File.ReadAllBytesAsync(temporaryPath, ct);
            return FileContentValidator.IsStrictUtf8WithoutNull(bytes) ? "text" : "none";
        }
        return "none";
    }
}
