using System.Net;
using System.Text.Json;
using AiGateway.Authentication;
using AiGateway.Configuration;
using AiGateway.Proxy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AiGateway.Tests;

public sealed class SafeguardTests
{
    [Theory]
    [InlineData("{\"safeguards\":[]}")]
    [InlineData("{\"safeguards\":[{\"type\":\"other\"}]}")]
    [InlineData("{\"safeguards\":[{\"type\":\"dangerous_tool_use\",\"classifier_context\":3}]}")]
    public void GatewayRejectsUnsupportedOrMalformedSafetyRequests(string body)
    {
        using var doc = JsonDocument.Parse(body);
        Assert.Throws<JsonException>(() => SafeguardRequest.Parse(doc.RootElement, SafeguardsMode.Gateway));
    }

    [Theory]
    [InlineData("", "judge", null, 15)]
    [InlineData("review", "", null, 15)]
    [InlineData("anthropic-only", "judge", null, 15)]
    [InlineData("review", "judge", "missing", 15)]
    [InlineData("review", "judge", null, 31)]
    public void EnabledGatewayModeRejectsInvalidClassifierConfig(string backend, string model, string? proxy, int timeout)
    {
        var options = new SafeguardsOptions
        {
            Enabled = true, Backend = backend, Model = model, ProxyServer = proxy, TimeoutSeconds = timeout
        };
        var backends = new BackendOptions
        {
            ["main"] = new() { BaseUrl = "https://main.invalid", SafeguardsMode = SafeguardsMode.Gateway },
            ["review"] = new() { BaseUrl = "https://review.invalid" },
            ["anthropic-only"] = new() { Anthropic = new() { BaseUrl = "https://anthropic.invalid" } }
        };
        Assert.Throws<InvalidOperationException>(() => options.Validate(backends, new ProxyServerOptions()));
    }

    [Fact]
    public async Task GatewayUsesItsOwnClassifierCredentialAndAppliesVerdictsById()
    {
        var (classifier, transport) = CreateClassifier(allowByok: true);
        var verdicts = await classifier.EvaluateAsync(Request(), [Tool("a"), Tool("b")], null, default);

        Assert.Equal("classifier-secret", transport.Credential);
        Assert.Equal(1, transport.Calls);
        Assert.DoesNotContain("private system prompt", transport.Body);
        Assert.DoesNotContain("private thinking", transport.Body);
        Assert.Contains("Review the tool", transport.Body);
        var byId = verdicts[0].GetProperty("status").GetProperty("tool_uses");
        Assert.Equal("flagged", byId.GetProperty("a").GetProperty("outcome").GetString());
        Assert.Equal("unavailable", byId.GetProperty("b").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ByokIsNotAllowedToSpendGatewayClassifierQuotaByDefault()
    {
        var (classifier, transport) = CreateClassifier(allowByok: false);
        var verdicts = await classifier.EvaluateAsync(Request(), [Tool("a")], null, default);

        Assert.Equal(0, transport.Calls);
        Assert.Equal("unavailable", verdicts[0].GetProperty("status").GetProperty("tool_uses").GetProperty("a").GetProperty("type").GetString());
        await classifier.EvaluateAsync(Request(), [Tool("a")], Guid.NewGuid(), default);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task EmptyOrTruncatedToolsDoNotSpendClassifierQuota()
    {
        var (classifier, transport) = CreateClassifier(allowByok: true);
        var empty = await classifier.EvaluateAsync(Request(), [], null, default);
        var invalid = await classifier.EvaluateAsync(Request(), [new("a", "Review", null)], null, default);

        var emptyReview = Assert.Single(empty.EnumerateArray());
        Assert.Equal("dangerous_tool_use", emptyReview.GetProperty("type").GetString());
        var emptyStatus = emptyReview.GetProperty("status");
        Assert.Equal("available", emptyStatus.GetProperty("type").GetString());
        Assert.Empty(emptyStatus.GetProperty("tool_uses").EnumerateObject());
        Assert.Equal("truncated", invalid[0].GetProperty("status").GetProperty("tool_uses").GetProperty("a").GetProperty("reason").GetString());
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task DuplicateToolIdsAreNotSentForReview()
    {
        var (classifier, transport) = CreateClassifier(allowByok: true);
        var verdicts = await classifier.EvaluateAsync(Request(), [Tool("a"), Tool("a")], null, default);

        Assert.Equal(0, transport.Calls);
        Assert.Equal("unavailable", verdicts[0].GetProperty("status").GetProperty("tool_uses").GetProperty("a").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ClientCancellationIsNotConvertedIntoAnUnavailableVerdict()
    {
        var (classifier, transport) = CreateClassifier(allowByok: true);
        transport.Block = true;
        using var cancel = new CancellationTokenSource();
        var pending = classifier.EvaluateAsync(Request(), [Tool("a")], null, cancel.Token);
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, transport.Calls);
    }

    private static SafeguardRequest Request()
    {
        using var doc = JsonDocument.Parse("""
            {"system":"private system prompt","messages":[{"role":"user","content":"Review the tool"},{"role":"assistant","content":[{"type":"thinking","thinking":"private thinking"}]}],"safeguards":[{"type":"dangerous_tool_use","classifier_context":{"permission_mode":"auto"}}]}
            """);
        return SafeguardRequest.Parse(doc.RootElement, SafeguardsMode.Gateway)!;
    }

    private static SafeguardToolUse Tool(string id) => new(id, "Review", JsonSerializer.SerializeToElement(new { }));

    private static (SafeguardClassifier, Transport) CreateClassifier(bool allowByok)
    {
        var options = new SafeguardsOptions { Enabled = true, Backend = "review", Model = "judge", AllowByok = allowByok };
        var backends = Options.Create(new BackendOptions
        {
            ["review"] = new() { BaseUrl = "https://review.invalid", ApiKey = "classifier-secret" }
        });
        var transport = new Transport();
        return (new(options, backends, new BackendCredentialStore(backends), transport, NullLogger<SafeguardClassifier>.Instance), transport);
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public bool Block { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Credential { get; private set; }
        public string Body { get; private set; } = "";

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SafeguardClassifier.HttpClientName, name);
            return new(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("https://review.invalid/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Credential = request.Headers.Authorization?.Parameter;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Started.TrySetResult();
            if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = """{"verdicts":[{"id":"a","outcome":"flagged"},{"id":"unknown","outcome":"not_flagged"}]}""" } } }
                }))
            };
        }
    }
}
