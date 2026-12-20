using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cairn.Server.Mcp;

internal static class TrackingToolJson
{
    private static readonly JsonSerializerOptions CommandOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static JsonElement Command(object input) => JsonSerializer.SerializeToElement(input, CommandOptions);

    public static JsonElement Command(object input, string? explicitNullField)
    {
        if (explicitNullField is null) return Command(input);
        var body = JsonSerializer.SerializeToNode(input, CommandOptions)!.AsObject();
        body[explicitNullField] = null;
        return JsonSerializer.SerializeToElement(body);
    }

    public static JsonObject WithMatch(object value, string? etag = null, string? webUrl = null)
    {
        var body = JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web)!.AsObject();
        body["ifMatch"] = etag ?? body["etag"]!.GetValue<string>();
        if (webUrl != null) body["webUrl"] = webUrl;
        return body;
    }
}
