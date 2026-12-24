using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiGateway.Proxy;

internal sealed record SafeguardResponse(
    Configuration.SafeguardsMode Mode,
    Func<IReadOnlyList<SafeguardToolUse>, CancellationToken, Task<JsonElement>>? Evaluate)
{
    internal async Task<byte[]> AddToJsonAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        var root = JsonNode.Parse(bytes) as JsonObject;
        if (root is null || !IsMessage(root) || Evaluate is null)
            throw new JsonException("Upstream did not return a valid Anthropic message.");
        var tools = new List<SafeguardToolUse>();
        var content = (JsonArray)root["content"]!;
        for (var index = 0; index < content.Count; index++)
        {
            if (content[index] is not JsonObject block || Text(block, "type") != "tool_use")
                continue;
            var id = Text(block, "id");
            if (string.IsNullOrEmpty(id))
                throw new JsonException("Upstream omitted a tool call ID.");
            var name = Text(block, "name") ?? "";
            var input = block["input"] is JsonObject value && name.Length > 0
                && !(index == content.Count - 1 && Text(root, "stop_reason") == "max_tokens")
                ? JsonSerializer.SerializeToElement(value)
                : (JsonElement?)null;
            tools.Add(new(id, name, input));
        }

        root["safeguard_results"] = JsonNode.Parse((await Evaluate(tools, cancellationToken)).GetRawText());
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    internal static string? Text(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static JsonElement? ParseInput(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsMessage(JsonObject root) =>
        Text(root, "type") == "message" && root["content"] is JsonArray;
}
