using System.Text;
using System.Text.Json;

namespace AiGateway.Proxy;

internal static class SafeguardTranscript
{
    private const int TranscriptLimit = 24_000;
    private const int EntryLimit = 2_000;
    private const int ToolResultLimit = 500;
    private static readonly string[] ContextFields =
    [
        "v", "permission_mode", "platform", "live_cwd", "trusted_directories",
        "allow_rules", "deny_rules", "allowed_tools", "disallowed_tools", "git_branch"
    ];

    internal static string Build(SafeguardRequest request, IReadOnlyList<SafeguardToolUse> tools)
    {
        var messages = request.Messages;
        var kept = new SortedDictionary<int, TranscriptEntry>();
        var remaining = TranscriptLimit;

        void Keep(int index)
        {
            if (remaining == 0 || kept.ContainsKey(index) || ReadEntry(messages[index]) is not { } entry)
                return;
            var content = Clip(entry.Content, remaining, entry.Role == "user");
            kept.Add(index, entry with { Content = content });
            remaining -= content.Length;
        }

        for (var index = 0; index < messages.GetArrayLength(); index++)
        {
            if (GetRole(messages[index]) != "user") continue;
            Keep(index);
            if (kept.ContainsKey(index)) break;
        }
        for (var index = messages.GetArrayLength() - 1; index >= 0 && remaining > TranscriptLimit / 2; index--)
            if (GetRole(messages[index]) == "user") Keep(index);
        for (var index = messages.GetArrayLength() - 1; index >= 0 && remaining > 0; index--)
            Keep(index);

        var context = new Dictionary<string, JsonElement>();
        if (request.Context.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in ContextFields)
                if (request.Context.TryGetProperty(name, out var value))
                    context.Add(name, value);
        }

        return JsonSerializer.Serialize(new
        {
            context,
            transcript = kept.Values.Select(entry => new { role = entry.Role, content = entry.Content }),
            tool_calls = tools.Select(tool => new { id = tool.Id, name = tool.Name, input = tool.Input })
        });
    }

    private static string? GetRole(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object ? AnthropicTranslator.Text(message, "role") : null;

    private static TranscriptEntry? ReadEntry(JsonElement message)
    {
        var role = GetRole(message);
        if (role is not ("user" or "assistant") || !message.TryGetProperty("content", out var content))
            return null;
        if (content.ValueKind == JsonValueKind.String)
            return new(role, Clip(content.GetString()!, EntryLimit, role == "user"));
        if (content.ValueKind != JsonValueKind.Array)
            return null;

        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (text.Length >= EntryLimit) break;
            if (block.ValueKind != JsonValueKind.Object) continue;
            var entry = AnthropicTranslator.Text(block, "type") switch
            {
                "text" => Clip(AnthropicTranslator.Text(block, "text") ?? "", EntryLimit, role == "user"),
                "tool_use" => Clip(block.GetRawText(), EntryLimit),
                "tool_result" => ReadToolResult(block),
                _ => ""
            };
            if (entry.Length == 0) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(Clip(entry, EntryLimit - text.Length, role == "user"));
        }
        return text.Length > 0 ? new(role, text.ToString()) : null;
    }

    private static string ReadToolResult(JsonElement block)
    {
        var id = AnthropicTranslator.Text(block, "tool_use_id") ?? "";
        if (!block.TryGetProperty("content", out var content))
            return "";
        var text = content.ValueKind switch
        {
            JsonValueKind.String => Clip(content.GetString()!, ToolResultLimit),
            JsonValueKind.Array => ReadToolResultParts(content),
            _ => ""
        };
        return $"tool_result {Clip(id, 128)}: {Clip(text, ToolResultLimit)}";
    }

    private static string ReadToolResultParts(JsonElement content)
    {
        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (text.Length >= ToolResultLimit) break;
            if (part.ValueKind != JsonValueKind.Object || AnthropicTranslator.Text(part, "type") != "text"
                || AnthropicTranslator.Text(part, "text") is not { Length: > 0 } value)
                continue;
            if (text.Length > 0) text.Append(' ');
            text.Append(Clip(value, ToolResultLimit - text.Length));
        }
        return text.ToString();
    }

    private static string Clip(string text, int limit, bool keepEnd = false)
    {
        if (text.Length <= limit) return text;
        if (!keepEnd || limit < 2) return text[..limit];
        var head = limit / 2;
        return text[..head] + text[^(limit - head)..];
    }

    private sealed record TranscriptEntry(string Role, string Content);
}
