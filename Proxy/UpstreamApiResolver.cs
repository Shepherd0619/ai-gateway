using AiGateway.Configuration;

namespace AiGateway.Proxy;

internal static class UpstreamApiResolver
{
    internal static UpstreamApi Resolve(string path, bool translatedToOpenAI, bool hasAnthropicVersionHeader)
    {
        if (translatedToOpenAI)
            return UpstreamApi.OpenAI;

        // These are Anthropic-specific routes supported by the gateway's proxy contract.
        if (path.Equals("/v1/messages", StringComparison.Ordinal)
            || path.StartsWith("/v1/messages/", StringComparison.Ordinal)
            || path.Equals("/v1/complete", StringComparison.Ordinal))
            return UpstreamApi.Anthropic;

        // /v1/models is shared by both APIs, so the client's protocol header disambiguates it.
        if (path.Equals("/v1/models", StringComparison.Ordinal) && hasAnthropicVersionHeader)
            return UpstreamApi.Anthropic;

        // All remaining routes default to OpenAI-compatible passthrough.
        return UpstreamApi.OpenAI;
    }
}
