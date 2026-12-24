using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiGateway.Configuration;
using AiGateway.Http;

namespace AiGateway.Proxy;

internal sealed class AnthropicSafeguardSse(
    HttpResponse response,
    SafeguardResponse safeguards,
    string? restoredModel,
    CancellationToken cancellationToken)
{
    private const int MaxFrameChars = 1024 * 1024;
    private readonly Dictionary<int, ToolBlock> _tools = [];
    private Frame? _finalDelta;
    private bool _stopped;
    private bool _failed;
    private int _toolInputChars;
    private int _lastBlockIndex = -1;
    private bool _toolInputsTooLarge;

    internal async Task<bool> RunAsync(Stream upstream, Action<string>? observeRawLine)
    {
        using var reader = new StreamReader(upstream, Encoding.UTF8);
        var frame = new Frame();
        try
        {
            while (!_stopped && await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                observeRawLine?.Invoke(line);
                if (line.Length == 0)
                {
                    await ProcessAsync(frame);
                    frame = new Frame();
                }
                else
                    frame.Add(line);
            }
            if (!_stopped && frame.HasLines)
            {
                observeRawLine?.Invoke("");
                await ProcessAsync(frame);
            }
            if (!_stopped && !_failed && safeguards.Mode == SafeguardsMode.Gateway)
                throw new JsonException("Upstream closed the stream before message_stop.");
            return _stopped && !_failed;
        }
        catch (Exception ex) when ((ex is JsonException or ArgumentException or InvalidOperationException or IOException)
            && !cancellationToken.IsCancellationRequested)
        {
            var error = ApiErrorResponse.CreateAnthropic(502, "Upstream returned an invalid Anthropic event stream.");
            await response.WriteAsync("event: error\ndata: " + Encoding.UTF8.GetString(error) + "\n\n", cancellationToken);
            await response.Body.FlushAsync(cancellationToken);
            return false;
        }
    }

    private async Task ProcessAsync(Frame frame)
    {
        var data = frame.Data;
        if (data.Length == 0)
        {
            await WriteAsync(frame);
            return;
        }

        var passthrough = safeguards.Mode == SafeguardsMode.Passthrough;
        if (passthrough && restoredModel is null && frame.Event is not null)
        {
            _stopped = frame.Event == "message_stop";
            _failed |= frame.Event == "error";
            await WriteAsync(frame);
            return;
        }

        var root = JsonNode.Parse(data) as JsonObject ?? throw new JsonException("Invalid Anthropic event.");
        var type = SafeguardResponse.Text(root, "type");
        if (type is not null && frame.Event is not null && type != frame.Event && !passthrough)
            throw new JsonException("Anthropic event type does not match its payload.");
        type ??= frame.Event;
        if (type == "error") _failed = true;

        var changed = false;
        if (type == "message_start" && restoredModel is not null && root["message"] is JsonObject message
            && message.ContainsKey("model"))
        {
            message["model"] = restoredModel;
            changed = true;
        }
        if (!passthrough)
        {
            // A native third-party model cannot supply its own verdict on a gateway-reviewed route.
            changed |= root.Remove("safeguard_results");
            if (root["message"] is JsonObject nestedMessage)
                changed |= nestedMessage.Remove("safeguard_results");
            if (root["delta"] is JsonObject delta)
                changed |= delta.Remove("safeguard_results");

            if (type is "content_block_start" or "content_block_delta" or "content_block_stop")
            {
                if (_finalDelta is not null)
                    throw new JsonException("Upstream sent content after the final Anthropic delta.");
                ObserveTool(type, root);
            }

            if (type == "message_delta" && root["delta"] is JsonObject end
                && SafeguardResponse.Text(end, "stop_reason") is not null)
            {
                if (_finalDelta is not null)
                    throw new JsonException("Duplicate final Anthropic delta.");
                _finalDelta = frame;
                frame.ReplaceData(root);
                return;
            }
        }

        if (type == "message_stop")
        {
            if (!passthrough && !_failed)
                await WriteVerdictAsync();
            _stopped = true;
        }

        if (changed) frame.ReplaceData(root);
        await WriteAsync(frame);
    }

    private void ObserveTool(string type, JsonObject root)
    {
        if (root["index"] is not JsonValue indexNode || !indexNode.TryGetValue<int>(out var index))
            throw new JsonException("Anthropic content block has no index.");

        if (type == "content_block_start")
            _lastBlockIndex = Math.Max(_lastBlockIndex, index);

        if (type == "content_block_start" && root["content_block"] is JsonObject block
            && SafeguardResponse.Text(block, "type") == "tool_use")
        {
            var id = SafeguardResponse.Text(block, "id");
            if (string.IsNullOrEmpty(id) || _tools.ContainsKey(index) || _tools.Count >= 1024)
                throw new JsonException("Invalid Anthropic tool call identity.");
            var tool = new ToolBlock(id, SafeguardResponse.Text(block, "name") ?? "");
            if (block["input"] is JsonObject input)
            {
                var text = input.ToJsonString();
                if (ReserveInput(text.Length))
                    tool.InitialInput = text;
            }
            _tools.Add(index, tool);
        }
        else if (_tools.TryGetValue(index, out var tool))
        {
            if (type == "content_block_stop")
                tool.Closed = true;
            else if (type == "content_block_delta" && root["delta"] is JsonObject delta
                && SafeguardResponse.Text(delta, "type") == "input_json_delta")
            {
                var part = SafeguardResponse.Text(delta, "partial_json");
                if (tool.Closed || part is null)
                    tool.Invalid = true;
                else if (ReserveInput(part.Length))
                    tool.Fragments.Append(part);
            }
        }
    }

    private bool ReserveInput(int length)
    {
        if (_toolInputsTooLarge) return false;
        if (length > SafeguardClassifier.MaxPayloadBytes - _toolInputChars)
        {
            _toolInputsTooLarge = true;
            return false;
        }
        _toolInputChars += length;
        return true;
    }

    private async Task WriteVerdictAsync()
    {
        if (_finalDelta is null)
            throw new JsonException("Anthropic stream ended without a final delta.");

        var root = (JsonObject)JsonNode.Parse(_finalDelta.Data)!;
        var delta = (JsonObject)root["delta"]!;
        var truncated = SafeguardResponse.Text(delta, "stop_reason") == "max_tokens";
        var tools = new List<SafeguardToolUse>(_tools.Count);
        foreach (var (index, tool) in _tools)
        {
            var input = !_toolInputsTooLarge && tool.Closed && !tool.Invalid && tool.Name.Length > 0
                && !(truncated && index == _lastBlockIndex)
                ? SafeguardResponse.ParseInput(tool.Fragments.Length > 0 ? tool.Fragments.ToString() : tool.InitialInput ?? "")
                : null;
            tools.Add(new(tool.Id, tool.Name, input));
        }
        var results = await safeguards.Evaluate!(tools, cancellationToken);
        delta["safeguard_results"] = JsonNode.Parse(results.GetRawText());
        _finalDelta.ReplaceData(root);
        await WriteAsync(_finalDelta);
    }

    private async Task WriteAsync(Frame frame)
    {
        await response.WriteAsync(frame.Render(), cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private sealed class ToolBlock(string id, string name)
    {
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal string? InitialInput;
        internal StringBuilder Fragments { get; } = new();
        internal bool Closed;
        internal bool Invalid;
    }

    private sealed class Frame
    {
        private readonly List<string> _lines = [];
        private readonly StringBuilder _data = new();
        private int _chars;
        private string? _replacement;
        internal bool HasLines => _lines.Count > 0;
        internal string? Event { get; private set; }
        internal string Data => _replacement ?? _data.ToString();

        internal void Add(string line)
        {
            if (line.Length >= MaxFrameChars - _chars)
                throw new JsonException("Anthropic event exceeds the supported frame size.");
            _chars += line.Length + 1;
            _lines.Add(line);
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (_data.Length > 0) _data.Append('\n');
                _data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                Event = line[6..].TrimStart(' ');
        }

        internal void ReplaceData(JsonObject value) => _replacement = value.ToJsonString();

        internal string Render()
        {
            var output = new StringBuilder();
            var wroteData = false;
            foreach (var line in _lines)
            {
                if (_replacement is not null && line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (!wroteData) output.Append("data: ").Append(_replacement).Append('\n');
                    wroteData = true;
                }
                else output.Append(line).Append('\n');
            }
            return output.Append('\n').ToString();
        }
    }
}
