using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AiGateway.Authentication;
using AiGateway.Configuration;
using AiGateway.Proxy;
using AiGateway.Usage;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AiGateway.Tests;

public sealed class ProxyUsageTests
{
    [Fact]
    public async Task RawChatJsonRecordsUsageAndLeavesRewrittenClientResponseUnchanged()
    {
        await using var fixture = new Fixture();
        fixture.Upstream.Response = """{"model":"upstream-model","usage":{"prompt_tokens":12,"completion_tokens":3},"choices":[]}""";

        var context = await fixture.Invoke("byok-first", "/v1/chat/completions", """{"model":"client-alias"}""");

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("{\"model\":\"client-alias\",\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3},\"choices\":[]}", Body(context));
        var stored = Assert.Single(fixture.Events);
        Assert.Equal("client-alias", stored.Alias);
        Assert.Equal("upstream-model", stored.Model);
        Assert.Equal("provider-x", stored.Provider);
        Assert.Equal(12, stored.InputTokens);
        Assert.Equal(3, stored.OutputTokens);
        Assert.Null(stored.KeyId);
    }

    [Theory]
    [InlineData("/v1/responses", "{\"id\":\"r\",\"model\":\"upstream-model\",\"usage\":{\"input_tokens\":8,\"output_tokens\":2}}", 8, 2)]
    [InlineData("/v1/messages", "{\"type\":\"message\",\"model\":\"upstream-model\",\"usage\":{\"input_tokens\":8,\"cache_read_input_tokens\":2,\"output_tokens\":2}}", 10, 2)]
    public async Task RawJsonUsesTheProtocolOfTheActualUpstreamPath(string path, string response, long input, long output)
    {
        await using var fixture = new Fixture();
        fixture.Upstream.Response = response;

        var context = await fixture.Invoke("byok", path, """{"model":"client-alias"}""");

        Assert.Equal(200, context.Response.StatusCode);
        var stored = Assert.Single(fixture.Events);
        Assert.Equal(input, stored.InputTokens);
        Assert.Equal(output, stored.OutputTokens);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "data: {\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2}}\n\n", 4, 2)]
    [InlineData("/v1/responses", "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":4,\"output_tokens\":2}}}\n\n", 4, 2)]
    [InlineData("/v1/messages", "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":3,\"cache_read_input_tokens\":1}}}\n\ndata: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":2}}\n\n", 4, 2)]
    public async Task DirectSseObservesRawUsageAndForwardsTheSameSseBody(string path, string sse, long input, long output)
    {
        await using var fixture = new Fixture();
        fixture.Upstream.SetSse(sse);

        var context = await fixture.Invoke("byok", path, """{"model":"client-alias","stream":true}""");

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(sse, Body(context));
        var stored = Assert.Single(fixture.Events);
        Assert.Equal(input, stored.InputTokens);
        Assert.Equal(output, stored.OutputTokens);
    }

    [Theory]
    [InlineData("ChatCompletions", """
        data: {"id":"chat-1","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}

        data: {"id":"chat-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":2}}

        data: [DONE]

        """, 7, 2)]
    [InlineData("Responses", """
        data: {"type":"response.created","response":{"id":"resp-1"}}

        data: {"type":"response.output_text.delta","output_index":0,"delta":"ok"}

        data: {"type":"response.completed","response":{"id":"resp-1","status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":7,"output_tokens":2}}}

        """, 7, 2)]
    public async Task TranslatedSseCapturesUsageFromRawUpstreamProtocol(string protocol, string sse, long input, long output)
    {
        var wireProtocol = Enum.Parse<OpenAIProtocol>(protocol);
        await using var fixture = new Fixture(translate: true, protocol: wireProtocol);
        await using var disabled = new Fixture(translate: true, protocol: wireProtocol, observeUsage: false);
        fixture.Upstream.SetSse(sse);
        disabled.Upstream.SetSse(sse);
        const string request = """{"model":"client-alias","stream":true,"messages":[{"role":"user","content":"hi"}],"max_tokens":8}""";

        var context = await fixture.Invoke("byok", "/v1/messages", request);
        var baseline = await disabled.Invoke("byok", "/v1/messages", request);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(Body(baseline), Body(context));
        Assert.Contains("ok", Body(context));
        Assert.Contains("message_stop", Body(context));
        var stored = Assert.Single(fixture.Events);
        Assert.Equal(input, stored.InputTokens);
        Assert.Equal(output, stored.OutputTokens);
        Assert.Equal("completed", stored.Outcome);
    }

    [Theory]
    [InlineData(false, "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r\"}}\n\n")]
    [InlineData(true, "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r\"}}\n\n")]
    [InlineData(false, "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"message\":\"failed\"},\"usage\":{\"input_tokens\":5}}}\n\n")]
    [InlineData(true, "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"message\":\"failed\"},\"usage\":{\"input_tokens\":5}}}\n\n")]
    public async Task FailedOrTruncatedResponsesStreamIsRecordedAsUpstreamError(bool translate, string sse)
    {
        await using var fixture = new Fixture(translate: translate, protocol: OpenAIProtocol.Responses);
        fixture.Upstream.SetSse(sse);
        var context = await fixture.Invoke("byok", translate ? "/v1/messages" : "/v1/responses", """
            {"model":"client-alias","stream":true,"messages":[{"role":"user","content":"hi"}],"max_tokens":8}
            """);

        if (translate)
            Assert.Contains("event: error", Body(context));
        else
            Assert.Equal(sse, Body(context));

        var stored = Assert.Single(fixture.Events);
        Assert.Equal(200, stored.UpstreamStatus);
        Assert.Equal("upstream_error", stored.Outcome);
        Assert.Equal(sse.Contains("response.failed") ? 5L : (long?)null, stored.InputTokens);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "data: [DONE]\n\n")]
    [InlineData("/v1/responses", "data: {\"type\":\"response.completed\"}\n\n")]
    [InlineData("/v1/messages", "data: {\"type\":\"message_stop\"}\n\n")]
    public async Task PassthroughRecordsSuccessfulTerminalEvents(string path, string sse)
    {
        await using var fixture = new Fixture();
        fixture.Upstream.SetSse(sse);

        var context = await fixture.Invoke("byok", path, """{"model":"client-alias","stream":true}""");

        Assert.Equal(sse, Body(context));
        Assert.Equal("completed", Assert.Single(fixture.Events).Outcome);
    }

    [Fact]
    public async Task ClassifierWithoutClientModelRecordsNoAliasAndTheClassifierTarget()
    {
        await using var fixture = new Fixture();
        fixture.Upstream.Response = """{"model":"classifier-target","usage":{"prompt_tokens":1,"completion_tokens":1},"choices":[]}""";

        var context = await fixture.Invoke("byok", "/v1/chat/completions", """
            {"system":[{"type":"text","text":"x-anthropic-billing-header: test"},{"type":"text","text":"You are a security monitor checking tools"}],"messages":[]}
            """);

        Assert.Equal(200, context.Response.StatusCode);
        var stored = Assert.Single(fixture.Events);
        Assert.Null(stored.Alias);
        Assert.Equal("classifier-target", stored.Model);
    }

    [Fact]
    public async Task RetryThatEventuallySucceedsRecordsExactlyOneEvent()
    {
        await using var fixture = new Fixture(proxyRetries: true);
        fixture.Upstream.FailAttempts = 1;
        fixture.Upstream.Response = """{"model":"upstream-model","usage":{"prompt_tokens":6,"completion_tokens":2},"choices":[]}""";

        var context = await fixture.Invoke("byok", "/v1/chat/completions", """{"model":"client-alias"}""");

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(2, fixture.Upstream.Calls);
        Assert.Equal(6, Assert.Single(fixture.Events).InputTokens);
    }

    [Fact]
    public async Task NonSuccessfulUpstreamResponseKeepsStatusAndStoresNoTokens()
    {
        await using var fixture = new Fixture();
        fixture.Upstream.Status = 429;
        fixture.Upstream.Response = """{"usage":{"prompt_tokens":12,"completion_tokens":3}}""";

        var context = await fixture.Invoke("byok", "/v1/chat/completions", """{"model":"client-alias"}""");

        Assert.Equal(429, context.Response.StatusCode);
        var stored = Assert.Single(fixture.Events);
        Assert.Null(stored.InputTokens);
        Assert.Null(stored.OutputTokens);
        Assert.Equal(429, stored.UpstreamStatus);
        Assert.Equal("upstream_error", stored.Outcome);
    }

    [Fact]
    public async Task UpstreamTimeoutIsRecordedAsTimeout()
    {
        await using var fixture = new Fixture();
        fixture.Upstream.TimeoutAttempts = 1;

        var context = await fixture.Invoke("byok", "/v1/chat/completions", """{"model":"client-alias"}""");

        Assert.Equal(504, context.Response.StatusCode);
        var stored = Assert.Single(fixture.Events);
        Assert.Null(stored.UpstreamStatus);
        Assert.Equal("timeout", stored.Outcome);
    }

    [Fact]
    public async Task LocalRejectionDoesNotCreateUsageRecord()
    {
        await using var fixture = new Fixture(translate: true);

        var context = await fixture.Invoke("byok", "/v1/messages/count_tokens", """{"model":"client-alias","messages":[]}""");

        Assert.Equal(501, context.Response.StatusCode);
        Assert.Empty(fixture.Events);
        Assert.Equal(0, fixture.Upstream.Calls);
    }

    [Fact]
    public async Task DifferentByokSecretsAreNeverCopiedIntoUsageRecords()
    {
        await using var fixture = new Fixture();
        fixture.Upstream.Response = """{"model":"upstream-model","usage":{"prompt_tokens":1,"completion_tokens":2},"choices":[]}""";

        await fixture.Invoke("secret-one", "/v1/chat/completions", """{"model":"client-alias"}""");
        await fixture.Invoke("secret-two", "/v1/chat/completions", """{"model":"client-alias"}""");

        await using var database = await KeyTestDatabase.CreateAsync();
        await new UsageStore(database.Factory).AppendAsync(fixture.Events, default);
        await using var db = database.Factory.CreateDbContext();
        var events = await db.UsageEvents.ToArrayAsync();
        Assert.Equal(2, events.Length);
        Assert.All(events, usage => Assert.Null(usage.KeyId));
        var storedJson = JsonSerializer.Serialize(events);
        Assert.DoesNotContain("secret-one", storedJson);
        Assert.DoesNotContain("secret-two", storedJson);
    }

    [Fact]
    public async Task ClientCancellationAfterUsageObservationStillRecordsObservedFields()
    {
        await using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Upstream.SetSse("data: {\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}\n\n");
        var context = fixture.Context("byok", "/v1/chat/completions", """{"model":"client-alias","stream":true}""");
        context.RequestAborted = cancellation.Token;
        // Usage is observed at the blank-line event boundary, not on the data line alone.
        context.Response.Body = new CancelOnEventBoundaryStream(cancellation);

        await fixture.Proxy.Invoke(context);

        var stored = Assert.Single(fixture.Events);
        Assert.Equal(5, stored.InputTokens);
        Assert.Equal(2, stored.OutputTokens);
        Assert.Equal("client_canceled", stored.Outcome);
    }

    private static string Body(DefaultHttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<UsageEvent> _events = new();
        private readonly TestClock _clock = new();
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        private readonly BackendOptions _backends;
        public RecordingUpstream Upstream { get; } = new();
        public ProxyHandler Proxy { get; }
        public IReadOnlyList<UsageEvent> Events => _events.ToArray();

        public Fixture(bool translate = false, OpenAIProtocol protocol = OpenAIProtocol.ChatCompletions, bool proxyRetries = false,
            bool observeUsage = true, IUsageSink? usageSink = null)
        {
            _backends = new BackendOptions
            {
                [BackendOptions.DefaultBackendName] = new() { BaseUrl = "https://default.example/api", ApiKey = "default-provider-secret" },
                ["provider-x"] = new()
                {
                    BaseUrl = "https://provider.example/api",
                    ApiKey = "provider-secret",
                    TranslateAnthropicToOpenAI = translate,
                    OpenAIProtocol = protocol
                }
            };
            var backendOptions = Options.Create(_backends);
            var admin = Options.Create(new AdminOptions { RuntimeConfigPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "mappings.json") });
            var proxyOptions = new ProxyServerOptions
            {
                ["proxy-a"] = new() { Address = "socks5://127.0.0.1:7891" },
                ["proxy-b"] = new() { Address = "socks5://127.0.0.1:7892" }
            };
            var proxies = Options.Create(proxyOptions);
            var mapping = new RuntimeMappingStore(
                Options.Create(new ModelMappingOptions { Rules = [new() { Prefix = "client-", Target = "upstream-model", Backend = "provider-x", ProxyServers = proxyRetries ? ["proxy-a", "proxy-b"] : null }] }),
                admin, proxies, backendOptions, NullLogger<RuntimeMappingStore>.Instance);
            var classifier = new RuntimeClassifierStore(
                Options.Create(new ClassifierOptions { Target = "classifier-target", Backend = "provider-x" }),
                admin, backendOptions, proxies, NullLogger<RuntimeClassifierStore>.Instance);
            Proxy = new ProxyHandler(
                Upstream,
                NullLogger<ProxyHandler>.Instance,
                new ModelMapper(mapping),
                classifier,
                backendOptions,
                authentication: ClientAuthenticationTests.Auth(false),
                credentials: new BackendCredentialStore(backendOptions),
                usageSink: observeUsage ? usageSink ?? new CollectingSink(_events) : null,
                timeProvider: _clock);
        }

        public DefaultHttpContext Context(string? key, string path, string body)
        {
            var context = ClientAuthenticationTests.Context(key);
            context.Request.Method = "POST";
            context.Request.Path = path;
            context.Request.ContentType = "application/json";
            if (path == "/v1/messages") context.Request.Headers["anthropic-version"] = "2023-06-01";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            context.RequestServices = _services;
            return context;
        }

        public async Task<DefaultHttpContext> Invoke(string? key, string path, string body)
        {
            var context = Context(key, path, body);
            await Proxy.Invoke(context);
            return context;
        }

        public ValueTask DisposeAsync()
        {
            Upstream.Dispose();
            return _services.DisposeAsync();
        }
    }

    private sealed class CollectingSink(ConcurrentQueue<UsageEvent> events) : IUsageSink
    {
        public bool TryRecord(UsageEvent usage)
        {
            events.Enqueue(usage);
            return true;
        }
    }

    internal sealed class RecordingUpstream : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public int FailAttempts;
        public int TimeoutAttempts;
        public int Status = 200;
        public string Response = "{}";
        private string? _sse;

        public void SetSse(string sse) => _sse = sse;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls <= TimeoutAttempts)
                throw new TaskCanceledException("simulated upstream timeout");
            if (Calls <= FailAttempts)
                throw new HttpRequestException("simulated retryable connection failure");
            var content = _sse is not null
                ? new StringContent(_sse, Encoding.UTF8, "text/event-stream")
                : new StringContent(Response, Encoding.UTF8, "application/json");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)Status) { Content = content });
        }
    }

    private sealed class CancelOnEventBoundaryStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!buffer.Span.SequenceEqual("\n"u8))
                return base.WriteAsync(buffer, cancellationToken);

            cancellation.Cancel();
            return ValueTask.FromException(new OperationCanceledException(cancellationToken));
        }
    }
}
