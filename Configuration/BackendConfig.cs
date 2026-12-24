namespace AiGateway.Configuration;

internal sealed record BackendConfig
{
    public string BaseUrl { get; init; } = "";

    public BackendEndpointConfig? OpenAI { get; init; }

    public BackendEndpointConfig? Anthropic { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKey { get; init; }

    public SafeguardsMode SafeguardsMode { get; init; }

    public bool TranslateAnthropicToOpenAI { get; init; }

    public ReasoningFormat ReasoningFormat { get; init; } = ReasoningFormat.OpenAI;

    public OpenAIProtocol OpenAIProtocol { get; init; } = OpenAIProtocol.ChatCompletions;

    public string? GetBaseUrl(UpstreamApi api)
    {
        var endpointUrl = api switch
        {
            UpstreamApi.OpenAI => OpenAI?.BaseUrl,
            UpstreamApi.Anthropic => Anthropic?.BaseUrl,
            _ => throw new ArgumentOutOfRangeException(nameof(api), api, null),
        };

        return !string.IsNullOrWhiteSpace(endpointUrl)
            ? endpointUrl
            : !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl : null;
    }

    public string GetDefaultBaseUrl() =>
        GetBaseUrl(UpstreamApi.OpenAI) ?? GetBaseUrl(UpstreamApi.Anthropic)
        ?? throw new InvalidOperationException("Backend has no configured endpoint.");

    public IReadOnlyList<BackendHealthEndpoint> GetHealthEndpoints()
    {
        var openAiUrl = GetBaseUrl(UpstreamApi.OpenAI);
        var anthropicUrl = GetBaseUrl(UpstreamApi.Anthropic);
        if (openAiUrl is not null && anthropicUrl is not null
            && string.Equals(openAiUrl.TrimEnd('/'), anthropicUrl.TrimEnd('/'), StringComparison.Ordinal))
        {
            return [new BackendHealthEndpoint(null, openAiUrl)];
        }

        var endpoints = new List<BackendHealthEndpoint>(2);
        if (openAiUrl is not null)
            endpoints.Add(new BackendHealthEndpoint("OpenAI", openAiUrl));
        if (anthropicUrl is not null)
            endpoints.Add(new BackendHealthEndpoint("Anthropic", anthropicUrl));
        return endpoints;
    }

    public override string ToString() =>
        $"BackendConfig {{ BaseUrl = {BaseUrl}, OpenAI = {OpenAI?.BaseUrl}, Anthropic = {Anthropic?.BaseUrl} }}";
}

internal sealed record BackendEndpointConfig
{
    public string BaseUrl { get; init; } = "";
}

internal sealed record BackendHealthEndpoint(string? Protocol, string BaseUrl);

internal enum UpstreamApi { OpenAI, Anthropic }

internal enum ReasoningFormat { OpenAI, OpenRouter }
internal enum OpenAIProtocol { ChatCompletions, Responses }
