using AiGateway.Configuration;
using AiGateway.Proxy;
using Xunit;

namespace AiGateway.Tests;

public sealed class ProxyBackendRoutingTests
{
    [Theory]
    [InlineData("/v1/messages", false, false, "Anthropic")]
    [InlineData("/v1/messages/count_tokens", false, false, "Anthropic")]
    [InlineData("/v1/messages", true, false, "OpenAI")]
    [InlineData("/v1/chat/completions", false, false, "OpenAI")]
    [InlineData("/v1/chat/completions", false, true, "OpenAI")]
    [InlineData("/v1/complete", false, false, "Anthropic")]
    [InlineData("/v1/models", false, true, "Anthropic")]
    [InlineData("/v1/models", false, false, "OpenAI")]
    [InlineData("/v1/future-route", false, true, "OpenAI")]
    [InlineData("/v1/audio/speech", false, true, "OpenAI")]
    public void UpstreamApiResolver_UsesFinalProtocol(
        string path,
        bool translatedToOpenAI,
        bool hasAnthropicVersionHeader,
        string expected)
    {
        Assert.Equal(Enum.Parse<UpstreamApi>(expected), UpstreamApiResolver.Resolve(path, translatedToOpenAI, hasAnthropicVersionHeader));
    }

    [Fact]
    public void BackendRoute_UsesBackendBaseUrlAndOriginalPath()
    {
        var route = BackendRoute.Create(
            new MapResult("local-model", "lmstudio", null),
            new BackendOptions
            {
                ["lmstudio"] = new BackendConfig { BaseUrl = "http://127.0.0.1:1234" },
            },
            "/v1/messages");

        Assert.Equal("backend-lmstudio", route.HttpClientName);
        Assert.Equal("http://127.0.0.1:1234/v1/messages", route.Url);
    }

    [Fact]
    public void BackendRoute_UsesBackendSpecificProxyClient()
    {
        var route = BackendRoute.Create(
            new MapResult("remote-model", "openrouter", "us-exit"),
            new BackendOptions
            {
                ["openrouter"] = new BackendConfig { BaseUrl = "https://openrouter.ai/api/" },
            },
            "/v1/messages");

        Assert.Equal("backend-openrouter-proxy-us-exit", route.HttpClientName);
        Assert.Equal("https://openrouter.ai/api/v1/messages", route.Url);
    }

    [Fact]
    public void BackendRoute_SelectsProtocolSpecificEndpoint()
    {
        var route = BackendRoute.Create(
            new MapResult("qwen-plus", "aliyun", null),
            new BackendOptions
            {
                ["aliyun"] = new BackendConfig
                {
                    OpenAI = new BackendEndpointConfig { BaseUrl = "https://dashscope.example/compatible-mode" },
                    Anthropic = new BackendEndpointConfig { BaseUrl = "https://dashscope.example/apps/anthropic" },
                },
            },
            "/v1/chat/completions?stream=true",
            UpstreamApi.OpenAI,
            null);

        Assert.Equal("backend-aliyun", route.HttpClientName);
        Assert.Equal("https://dashscope.example/compatible-mode/v1/chat/completions?stream=true", route.Url);
    }

    [Fact]
    public void BackendRoute_UsesLegacyBaseUrlWhenProtocolEndpointIsMissing()
    {
        var route = BackendRoute.Create(
            new MapResult("qwen-plus", "aliyun", null),
            new BackendOptions
            {
                ["aliyun"] = new BackendConfig
                {
                    BaseUrl = "https://legacy.example/api",
                    OpenAI = new BackendEndpointConfig { BaseUrl = "https://openai.example/api" },
                },
            },
            "/v1/messages",
            UpstreamApi.Anthropic,
            null);

        Assert.Equal("https://legacy.example/api/v1/messages", route.Url);
    }

    [Fact]
    public void BackendRoute_RejectsProtocolWithoutEndpointOrLegacyFallback()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => BackendRoute.Create(
            new MapResult("qwen-plus", "aliyun", null),
            new BackendOptions
            {
                ["aliyun"] = new BackendConfig
                {
                    OpenAI = new BackendEndpointConfig { BaseUrl = "https://openai.example/api" },
                },
            },
            "/v1/messages",
            UpstreamApi.Anthropic,
            null));

        Assert.Contains("Anthropic", exception.Message);
    }
}
