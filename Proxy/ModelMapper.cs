using AiGateway.Configuration;

namespace AiGateway.Proxy;

internal record MapResult(string TargetModel, string Backend, string? ProxyServer)
{
    private IReadOnlyList<string>? _proxyServers;

    public IReadOnlyList<string> ProxyServers
    {
        get => _proxyServers ?? (ProxyServer is null ? [] : [ProxyServer]);
        init => _proxyServers = value;
    }
}

internal sealed class ModelMapper
{
    private readonly RuntimeMappingStore _store;

    public ModelMapper(RuntimeMappingStore store) => _store = store;

    public MapResult Map(string model)
    {
        var current = model;
        var backend = BackendOptions.DefaultBackendName;
        var backendSelected = false;
        var proxySelected = false;
        IReadOnlyList<string> proxyServers = [];
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (visited.Add(current))
        {
            var rule = _store.Rules.FirstOrDefault(r =>
                Matches(current, r.Prefix));
            if (rule is null)
                break;

            if (!backendSelected && !string.IsNullOrEmpty(rule.Backend))
            {
                backend = rule.Backend;
                backendSelected = true;
            }

            if (!proxySelected && rule.ProxyServers is not null)
            {
                proxyServers = rule.ProxyServers;
                proxySelected = true;
            }

            if (string.IsNullOrEmpty(rule.Target))
                break;

            current = rule.Target;
        }

        return new MapResult(current, backend, proxyServers.FirstOrDefault())
        {
            ProxyServers = proxyServers
        };
    }

    private static bool Matches(ReadOnlySpan<char> model, ReadOnlySpan<char> pattern)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var firstStar = pattern.IndexOf('*');
        if (firstStar < 0)
            return model.StartsWith(pattern, comparison);

        if (!model.StartsWith(pattern[..firstStar], comparison))
            return false;

        var lastStar = pattern.LastIndexOf('*');
        var suffix = pattern[(lastStar + 1)..];
        model = model[firstStar..];
        if (!model.EndsWith(suffix, comparison))
            return false;

        // Reserve the anchored suffix so a middle segment cannot reuse its characters.
        model = model[..(model.Length - suffix.Length)];
        while (firstStar < lastStar)
        {
            var remainingPattern = pattern[(firstStar + 1)..];
            var nextStar = remainingPattern.IndexOf('*');
            var segment = remainingPattern[..nextStar];
            var matchIndex = model.IndexOf(segment, comparison);
            if (matchIndex < 0)
                return false;

            model = model[(matchIndex + segment.Length)..];
            firstStar += nextStar + 1;
        }

        return true;
    }
}
