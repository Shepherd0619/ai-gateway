namespace AiGateway.Configuration;

internal static class BackendConfiguration
{
    internal static BackendOptions Normalize(BackendOptions configured, string? legacyBaseUrl)
    {
        var normalized = new BackendOptions();
        foreach (var (name, config) in configured)
            normalized[name] = config;

        if (!normalized.ContainsKey(BackendOptions.DefaultBackendName))
        {
            if (string.IsNullOrWhiteSpace(legacyBaseUrl))
                throw new InvalidOperationException("No openrouter backend is configured and Upstream:BaseUrl is empty.");

            normalized[BackendOptions.DefaultBackendName] = new BackendConfig { BaseUrl = legacyBaseUrl };
        }

        foreach (var (name, config) in normalized)
        {
            if (!string.IsNullOrWhiteSpace(config.ApiKey))
                AiGateway.Authentication.BackendCredentialStore.ValidateKey(config.ApiKey);
            if (config.OpenAI is not null && string.IsNullOrWhiteSpace(config.OpenAI.BaseUrl))
                throw new InvalidOperationException($"Backend '{name}' has an empty OpenAI:BaseUrl.");
            if (config.Anthropic is not null && string.IsNullOrWhiteSpace(config.Anthropic.BaseUrl))
                throw new InvalidOperationException($"Backend '{name}' has an empty Anthropic:BaseUrl.");
            if (string.IsNullOrWhiteSpace(config.BaseUrl)
                && config.OpenAI is null
                && config.Anthropic is null)
                throw new InvalidOperationException($"Backend '{name}' must configure BaseUrl, OpenAI:BaseUrl, or Anthropic:BaseUrl.");
            if (!Enum.IsDefined(config.ReasoningFormat))
                throw new InvalidOperationException($"Backend '{name}' has an unsupported ReasoningFormat.");
            if (!Enum.IsDefined(config.SafeguardsMode))
                throw new InvalidOperationException($"Backend '{name}' has an unsupported SafeguardsMode.");
            if (!Enum.IsDefined(config.OpenAIProtocol))
                throw new InvalidOperationException($"Backend '{name}' has an unsupported OpenAIProtocol.");
        }

        return normalized;
    }

    internal static void ValidateRules(
        IEnumerable<MappingRule> rules,
        BackendOptions backends)
    {
        foreach (var rule in rules)
        {
            var backendName = string.IsNullOrEmpty(rule.Backend)
                ? BackendOptions.DefaultBackendName
                : rule.Backend;

            if (!backends.ContainsKey(backendName))
            {
                throw new InvalidOperationException(
                    $"Backend '{backendName}' referenced by rule '{rule.Prefix}' is not defined in Backends section.");
            }
        }
    }
}
