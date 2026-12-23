using AiGateway.Configuration;

namespace AiGateway.Proxy;

internal static class UpstreamApiResolver
{
    internal static UpstreamApi Resolve(string path, bool translatedToOpenAI, bool hasAnthropicVersionHeader)
    {
        if (translatedToOpenAI)
            return UpstreamApi.OpenAI;

        if (path.Equals("/v1/messages", StringComparison.Ordinal)
            || path.StartsWith("/v1/messages/", StringComparison.Ordinal)
            || path.Equals("/v1/complete", StringComparison.Ordinal))
            return UpstreamApi.Anthropic;

        if (IsOpenAiRoute(path))
            return UpstreamApi.OpenAI;

        if (hasAnthropicVersionHeader)
            return UpstreamApi.Anthropic;

        return UpstreamApi.OpenAI;
    }

    private static bool IsOpenAiRoute(string path) =>
        IsRoute(path, "/v1/chat/completions")
        || IsRoute(path, "/v1/responses")
        || IsRoute(path, "/v1/completions")
        || IsRoute(path, "/v1/embeddings")
        || IsRoute(path, "/v1/audio")
        || IsRoute(path, "/v1/images")
        || IsRoute(path, "/v1/moderations")
        || IsRoute(path, "/v1/fine_tuning")
        || IsRoute(path, "/v1/fine-tuning")
        || IsRoute(path, "/v1/batches")
        || IsRoute(path, "/v1/vector_stores")
        || IsRoute(path, "/v1/assistants")
        || IsRoute(path, "/v1/threads")
        || IsRoute(path, "/v1/evals");

    private static bool IsRoute(string path, string route) =>
        path.Equals(route, StringComparison.Ordinal)
        || path.StartsWith(route + "/", StringComparison.Ordinal);
}
