using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Cairn.Server.Mcp;

public sealed class McpToolException(
    int httpStatusCode,
    string errorCode,
    string message,
    string? hint = null,
    Guid? currentRevisionId = null,
    long? currentVersion = null,
    string? requiredScope = null,
    object? details = null,
    string? field = null) : Exception(message)
{
    public int HttpStatusCode { get; } = httpStatusCode;
    public string ErrorCode { get; } = errorCode;
    public string? Hint { get; } = hint;
    public Guid? CurrentRevisionId { get; } = currentRevisionId;
    public long? CurrentVersion { get; } = currentVersion;
    public string? RequiredScope { get; } = requiredScope;
    public object? Details { get; } = details;
    public string? Field { get; } = field;

    public string ToJson()
    {
        var payload = new McpErrorPayload(
            ErrorCode,
            Message,
            Hint,
            CurrentRevisionId?.ToString("D"),
            CurrentVersion,
            RequiredScope,
            Details,
            Field);
        return JsonSerializer.Serialize(payload, McpJsonUtilities.DefaultOptions);
    }

    public CallToolResult ToCallToolResult() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = ToJson() }]
    };

    public static McpToolException Validation(string message, string? hint = null, string errorCode = "validation_error") =>
        new(StatusCodes.Status422UnprocessableEntity, errorCode, message, hint);

    public static McpToolException BadRequest(string errorCode, string message, string? hint = null) =>
        new(StatusCodes.Status400BadRequest, errorCode, message, hint);

    public static McpToolException NotFound(string message = "Requested resource was not found or is not accessible.", string? hint = null) =>
        new(StatusCodes.Status404NotFound, "not_found", message, hint);

    public static McpToolException Forbidden(string message = "You do not have permission for this operation.", string? hint = null, string errorCode = "forbidden") =>
        new(StatusCodes.Status403Forbidden, errorCode, message, hint);

    public static McpToolException InsufficientScope(string requiredScope) =>
        new(
            StatusCodes.Status403Forbidden,
            "insufficient_scope",
            $"Operation requires '{requiredScope}' MCP permission scope.",
            $"Re-authorize with '{requiredScope}' scope or issue a 'read_write' personal MCP token.",
            requiredScope: requiredScope);

    public static McpToolException PreconditionRequired(
        string message,
        Guid? currentRevisionId = null,
        long? currentVersion = null,
        string? hint = null) =>
        new(
            StatusCodes.Status428PreconditionRequired,
            "precondition_required",
            message,
            hint ?? "Fetch the latest state first and supply 'ifMatch'.",
            currentRevisionId: currentRevisionId,
            currentVersion: currentVersion);

    public static McpToolException RevisionConflict(
        string message,
        Guid? currentRevisionId = null,
        long? currentVersion = null,
        string errorCode = "revision_conflict",
        string? hint = null) =>
        new(
            StatusCodes.Status412PreconditionFailed,
            errorCode,
            message,
            hint ?? "Re-read the latest resource state before retrying.",
            currentRevisionId: currentRevisionId,
            currentVersion: currentVersion);

    public static McpToolException Conflict(string errorCode, string message, string? hint = null, Guid? currentRevisionId = null, object? details = null) =>
        new(StatusCodes.Status409Conflict, errorCode, message, hint, currentRevisionId: currentRevisionId, details: details);

    public static McpToolException PayloadTooLarge(string message, string? hint = null) =>
        new(StatusCodes.Status413PayloadTooLarge, "payload_too_large", message, hint);

    public static McpToolException UnsupportedFormat(string errorCode, string message, string? hint = null) =>
        new(StatusCodes.Status422UnprocessableEntity, errorCode, message, hint);

    public static McpToolException TooManyRequests(string errorCode, string message, string? hint = null) =>
        new(StatusCodes.Status429TooManyRequests, errorCode, message, hint);

    public static McpToolException ServiceUnavailable(string message, string errorCode = "service_unavailable") =>
        new(StatusCodes.Status503ServiceUnavailable, errorCode, message);

    private sealed record McpErrorPayload(
        [property: JsonPropertyName("error")] string Error,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("hint")] string? Hint,
        [property: JsonPropertyName("currentRevisionId")] string? CurrentRevisionId,
        [property: JsonPropertyName("currentVersion")] long? CurrentVersion,
        [property: JsonPropertyName("requiredScope")] string? RequiredScope,
        [property: JsonPropertyName("details")] object? Details,
        [property: JsonPropertyName("field"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field);
}
