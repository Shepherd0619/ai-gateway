using AiGateway.Configuration;

namespace AiGateway.Proxy;

internal sealed record BackendRoute(string Url, string HttpClientName)
{
    internal static BackendRoute Create(
        MapResult mapResult,
        BackendOptions backends,
        string path) =>
        Create(mapResult, backends, path, InferApi(path), mapResult.ProxyServers.FirstOrDefault());

    internal static BackendRoute Create(
        MapResult mapResult,
        BackendOptions backends,
        string path,
        string? proxyServer)
        => Create(mapResult, backends, path, InferApi(path), proxyServer);

    internal static BackendRoute Create(
        MapResult mapResult,
        BackendOptions backends,
        string path,
        UpstreamApi api,
        string? proxyServer)
    {
        var backendName = string.IsNullOrEmpty(mapResult.Backend)
            ? BackendOptions.DefaultBackendName
            : mapResult.Backend;
        var backend = backends[backendName];
        var baseUrl = backend.GetBaseUrl(api)
            ?? throw new InvalidOperationException($"Backend '{backendName}' has no {api} endpoint configured.");
        var clientName = string.IsNullOrEmpty(proxyServer)
            ? $"backend-{backendName}"
            : $"backend-{backendName}-proxy-{proxyServer}";

        return new BackendRoute(baseUrl.TrimEnd('/') + path, clientName);
    }

    private static UpstreamApi InferApi(string path) =>
        path.Equals("/v1/messages", StringComparison.Ordinal)
            || path.StartsWith("/v1/messages/", StringComparison.Ordinal)
            ? UpstreamApi.Anthropic
            : UpstreamApi.OpenAI;
}
