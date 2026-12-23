using System.Text.Json;
using AiGateway.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AiGateway.Tests;

public sealed class BackendConfigurationTests
{
    [Fact]
    public void MappingRule_DeserializesOptionalBackend()
    {
        var rule = JsonSerializer.Deserialize<MappingRule>(
            "{\"Prefix\":\"claude-local\",\"Target\":\"local-model\",\"Backend\":\"lmstudio\"}")!;

        Assert.Equal("lmstudio", rule.Backend);
    }

    [Fact]
    public void MappingRule_AllowsBackendToBeOmitted()
    {
        var rule = JsonSerializer.Deserialize<MappingRule>(
            "{\"Prefix\":\"claude\",\"Target\":\"remote-model\"}")!;

        Assert.Null(rule.Backend);
    }

    [Fact]
    public void LegacyUpstreamConfigurationCreatesOpenRouterBackend()
    {
        var backends = BackendConfiguration.Normalize(
            new BackendOptions(),
            "https://legacy.example/api");

        Assert.Equal("https://legacy.example/api", backends[BackendOptions.DefaultBackendName].BaseUrl);
    }

    [Fact]
    public void ExplicitBackendsTakePrecedenceOverLegacyUpstream()
    {
        var configured = new BackendOptions
        {
            [BackendOptions.DefaultBackendName] = new BackendConfig { BaseUrl = "https://configured.example/api" },
            ["lmstudio"] = new BackendConfig { BaseUrl = "http://127.0.0.1:1234" },
        };

        var backends = BackendConfiguration.Normalize(configured, "https://legacy.example/api");

        Assert.Equal("https://configured.example/api", backends[BackendOptions.DefaultBackendName].BaseUrl);
        Assert.Equal("http://127.0.0.1:1234", backends["lmstudio"].BaseUrl);
    }

    [Fact]
    public void ExplicitNonDefaultBackendStillAddsLegacyOpenRouter()
    {
        var backends = BackendConfiguration.Normalize(
            new BackendOptions
            {
                ["lmstudio"] = new BackendConfig { BaseUrl = "http://127.0.0.1:1234" },
            },
            "https://legacy.example/api");

        Assert.Equal("https://legacy.example/api", backends[BackendOptions.DefaultBackendName].BaseUrl);
        Assert.Equal("http://127.0.0.1:1234", backends["lmstudio"].BaseUrl);
    }

    [Fact]
    public void ProtocolSpecificEndpointsBindAndLegacyBaseUrlFallsBackPerProtocol()
    {
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backends:openrouter:BaseUrl"] = "https://legacy.example/api",
            ["Backends:openrouter:OpenAI:BaseUrl"] = "https://dashscope.example/compatible-mode",
            ["Backends:openrouter:Anthropic:BaseUrl"] = "https://dashscope.example/apps/anthropic",
        }).Build().GetSection("Backends").Get<BackendOptions>()!;

        var backends = BackendConfiguration.Normalize(configured, null);
        var provider = backends["openrouter"];

        Assert.Equal("https://dashscope.example/compatible-mode", provider.GetBaseUrl(UpstreamApi.OpenAI));
        Assert.Equal("https://dashscope.example/apps/anthropic", provider.GetBaseUrl(UpstreamApi.Anthropic));
    }

    [Fact]
    public void BackendWithOneProtocolEndpointIsValid()
    {
        var backends = BackendConfiguration.Normalize(new BackendOptions
        {
            ["openrouter"] = new BackendConfig
            {
                OpenAI = new BackendEndpointConfig { BaseUrl = "https://openai.example/api" },
            },
        }, null);

        Assert.Equal("https://openai.example/api", backends["openrouter"].GetBaseUrl(UpstreamApi.OpenAI));
        Assert.Null(backends["openrouter"].GetBaseUrl(UpstreamApi.Anthropic));
    }

    [Fact]
    public void BackendWithoutAnyEndpointIsRejected()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => BackendConfiguration.Normalize(
            new BackendOptions
            {
                ["openrouter"] = new BackendConfig(),
            }, null));

        Assert.Contains("must configure", exception.Message);
    }

    [Fact]
    public void ValidateRulesRejectsUnknownBackend()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            BackendConfiguration.ValidateRules(
                [new MappingRule { Prefix = "claude", Backend = "missing" }],
                new BackendOptions
                {
                    [BackendOptions.DefaultBackendName] = new BackendConfig { BaseUrl = "https://example/api" },
                }));

        Assert.Contains("missing", exception.Message);
    }

    [Fact]
    public void ValidateRulesAllowsLegacyRuleWithoutBackend()
    {
        BackendConfiguration.ValidateRules(
            [new MappingRule { Prefix = "claude", Target = "remote-model" }],
            new BackendOptions
            {
                [BackendOptions.DefaultBackendName] = new BackendConfig { BaseUrl = "https://example/api" },
            });
    }
}
