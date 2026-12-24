namespace AiGateway.Configuration;

internal enum SafeguardsMode { Disabled, Gateway, Passthrough }

internal sealed record SafeguardsOptions
{
    public bool Enabled { get; init; }
    public string Backend { get; init; } = "";
    public string Model { get; init; } = "";
    public string? ProxyServer { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
    public bool AllowByok { get; init; }

    internal void Validate(BackendOptions backends, ProxyServerOptions proxies)
    {
        if (!Enabled || !backends.Values.Any(backend => backend.SafeguardsMode == SafeguardsMode.Gateway))
            return;

        if (string.IsNullOrWhiteSpace(Model)
            || !backends.TryGetValue(Backend, out var backend)
            || backend.GetBaseUrl(UpstreamApi.OpenAI) is not { } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Safeguards requires a model and a configured OpenAI backend endpoint.");

        if (ProxyServer is not null && !proxies.ContainsKey(ProxyServer))
            throw new InvalidOperationException("Safeguards references an undefined proxy server.");
        if (TimeoutSeconds is < 1 or > 30)
            throw new InvalidOperationException("Safeguards:TimeoutSeconds must be between 1 and 30.");
    }
}
