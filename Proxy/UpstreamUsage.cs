using System.Text;
using System.Text.Json;

namespace AiGateway.Proxy;

internal enum UpstreamUsageProtocol
{
    ChatCompletions,
    Responses,
    AnthropicMessages
}

internal readonly record struct UsageSnapshot(long? InputTokens, long? OutputTokens);

internal sealed class UpstreamUsage(UpstreamUsageProtocol protocol)
{
    private const int MaxSseEventBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly StringBuilder _sseData = new();
    private long? _inputTokens;
    private long? _outputTokens;
    private long? _anthropicInput;
    private long? _anthropicCacheRead;
    private long? _anthropicCacheCreation;
    private int _sseBytes;
    private bool _sseOverflowed;
    private bool _sseErrorEvent;
    private bool _streamFailed;
    private bool _streamCompleted;

    internal bool StreamSucceeded => _streamCompleted && !_streamFailed;

    internal void ObserveJson(ReadOnlyMemory<byte> json, bool isSse = false)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return;

            lock (_gate)
            {
                var root = document.RootElement;
                if (isSse)
                    ObserveStreamOutcome(root);
                switch (protocol)
                {
                    case UpstreamUsageProtocol.ChatCompletions:
                        if (TryObject(root, "usage", out var chatUsage))
                            MergeOpenAi(chatUsage, "prompt_tokens", "completion_tokens");
                        break;
                    case UpstreamUsageProtocol.Responses:
                        var responsesRoot = TryObject(root, "response", out var response) ? response : root;
                        if (TryObject(responsesRoot, "usage", out var responsesUsage))
                            MergeOpenAi(responsesUsage, "input_tokens", "output_tokens");
                        break;
                    case UpstreamUsageProtocol.AnthropicMessages:
                        var anthropicRoot = TryObject(root, "message", out var message) ? message : root;
                        if (TryObject(anthropicRoot, "usage", out var anthropicUsage))
                            MergeAnthropic(anthropicUsage);
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Upstream usage is best-effort; malformed data must not affect forwarding.
        }
    }

    internal void ObserveSseLine(string line)
    {
        if (line.Length == 0)
        {
            string? data = null;
            lock (_gate)
            {
                if (!_sseOverflowed && _sseData.Length > 0)
                    data = _sseData.ToString();
                _sseData.Clear();
                _sseBytes = 0;
                _sseOverflowed = false;
                _streamFailed |= _sseErrorEvent;
                _sseErrorEvent = false;
            }
            if (data == "[DONE]")
                _streamCompleted |= protocol == UpstreamUsageProtocol.ChatCompletions;
            else if (data is not null)
                ObserveJson(Encoding.UTF8.GetBytes(data), isSse: true);
            return;
        }

        if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            _sseErrorEvent = line is "event: error" or "event:error";
            return;
        }

        if (!line.StartsWith("data:", StringComparison.Ordinal))
            return;

        var value = line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5);
        var lineBytes = Encoding.UTF8.GetByteCount(value);
        lock (_gate)
        {
            if (_sseOverflowed)
                return;

            var separatorBytes = _sseData.Length == 0 ? 0 : 1;
            if (_sseBytes + separatorBytes + lineBytes > MaxSseEventBytes)
            {
                _sseData.Clear();
                _sseBytes = 0;
                _sseOverflowed = true;
                return;
            }

            if (separatorBytes > 0)
                _sseData.Append('\n');
            _sseData.Append(value);
            _sseBytes += separatorBytes + lineBytes;
        }
    }

    internal UsageSnapshot Snapshot()
    {
        lock (_gate)
            return new(_inputTokens, _outputTokens);
    }

    private void ObserveStreamOutcome(JsonElement root)
    {
        var type = AnthropicTranslator.Text(root, "type");
        if (type is "error" || (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
            _streamFailed = true;

        switch (protocol)
        {
            case UpstreamUsageProtocol.ChatCompletions:
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        var finish = AnthropicTranslator.Text(choice, "finish_reason");
                        _streamFailed |= finish == "error";
                        _streamCompleted |= !string.IsNullOrEmpty(finish);
                    }
                }
                break;
            case UpstreamUsageProtocol.Responses:
                _streamFailed |= type is "response.failed" or "response.cancelled";
                _streamCompleted |= type == "response.completed";
                if (type == "response.incomplete")
                {
                    var expectedStop = TryObject(root, "response", out var response) &&
                        TryObject(response, "incomplete_details", out var details) &&
                        AnthropicTranslator.Text(details, "reason") is "max_output_tokens" or "content_filter";
                    _streamCompleted |= expectedStop;
                    _streamFailed |= !expectedStop;
                }
                break;
            case UpstreamUsageProtocol.AnthropicMessages:
                _streamCompleted |= type == "message_stop";
                break;
        }
    }

    private void MergeOpenAi(JsonElement usage, string inputName, string outputName)
    {
        if (TryNonNegativeInt64(usage, inputName, out var input))
            _inputTokens = input;
        if (TryNonNegativeInt64(usage, outputName, out var output))
            _outputTokens = output;
    }

    private void MergeAnthropic(JsonElement usage)
    {
        if (TryNonNegativeInt64(usage, "input_tokens", out var input))
            _anthropicInput = input;
        if (TryNonNegativeInt64(usage, "cache_read_input_tokens", out var cacheRead))
            _anthropicCacheRead = cacheRead;
        if (TryNonNegativeInt64(usage, "cache_creation_input_tokens", out var cacheCreation))
            _anthropicCacheCreation = cacheCreation;
        if (TryNonNegativeInt64(usage, "output_tokens", out var output))
            _outputTokens = output;

        if (_anthropicInput is { } baseInput)
        {
            try
            {
                _inputTokens = checked(baseInput + (_anthropicCacheRead ?? 0) + (_anthropicCacheCreation ?? 0));
            }
            catch (OverflowException)
            {
                // Ignore an unrepresentable combined count and retain the last valid input total.
            }
        }
    }

    private static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object)
            return true;
        value = default;
        return false;
    }

    private static bool TryNonNegativeInt64(JsonElement parent, string name, out long value)
    {
        if (parent.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out value) && value >= 0)
            return true;
        value = default;
        return false;
    }
}
