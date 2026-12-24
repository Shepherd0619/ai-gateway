using System.Text.Json;

namespace AiGateway.Proxy;

internal sealed record SafeguardRequest(JsonElement Messages, JsonElement Context)
{
    internal const string Type = "dangerous_tool_use";

    internal static SafeguardRequest? Parse(JsonElement root, Configuration.SafeguardsMode mode)
    {
        if (!root.TryGetProperty("safeguards", out var safeguards))
            return null;
        if (safeguards.ValueKind != JsonValueKind.Array || safeguards.GetArrayLength() == 0)
            throw new JsonException("safeguards must be a nonempty array.");

        JsonElement context = default;
        var hasToolCheck = false;
        foreach (var item in safeguards.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(AnthropicTranslator.Text(item, "type")))
                throw new JsonException("Each safeguard requires a type.");
            if (AnthropicTranslator.Text(item, "type") != Type)
            {
                if (mode == Configuration.SafeguardsMode.Gateway)
                    throw new JsonException("This route only supports dangerous_tool_use safeguards.");
                continue;
            }
            if (hasToolCheck || (item.TryGetProperty("classifier_context", out context) && context.ValueKind != JsonValueKind.Object))
                throw new JsonException("dangerous_tool_use requires at most one classifier_context object.");
            hasToolCheck = true;
        }
        if (mode == Configuration.SafeguardsMode.Passthrough)
            return null;
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            throw new JsonException("A safeguard request requires messages.");
        return new(messages.Clone(), context.ValueKind == JsonValueKind.Undefined ? default : context.Clone());
    }
}

internal sealed record SafeguardToolUse(string Id, string Name, JsonElement? Input);
