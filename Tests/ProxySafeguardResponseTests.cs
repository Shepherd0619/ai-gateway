using System.Net;
using System.Text;
using System.Text.Json;
using AiGateway.Authentication;
using AiGateway.Configuration;
using AiGateway.Proxy;
using AiGateway.Usage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AiGateway.Tests;

public sealed class ProxySafeguardResponseTests
{
    private const string NativeJson = """
        {"type":"message","model":"remote-model","content":[{"type":"tool_use","id":"a","name":"Review","input":{"value":"remote-model"}}],"stop_reason":"tool_use","usage":{"input_tokens":2,"output_tokens":3}}
        """;
    private const string ChatJson = """
        {"id":"chat","choices":[{"message":{"role":"assistant","tool_calls":[{"id":"a","function":{"name":"Review","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":2,"completion_tokens":3}}
        """;
    private const string ResponsesJson = """
        {"id":"response","status":"completed","output":[{"type":"function_call","call_id":"a","name":"Review","arguments":"{}"}],"usage":{"input_tokens":2,"output_tokens":3}}
        """;

    [Theory]
    [InlineData(null, NativeJson)]
    [InlineData("ChatCompletions", ChatJson)]
    [InlineData("Responses", ResponsesJson)]
    public async Task JsonRoutesClassifyActualToolIdAndKeepUsageSeparate(string? protocol, string upstream)
    {
        using var fixture = new Fixture(upstream, protocol);
        var context = fixture.CreateRequest();
        await fixture.Proxy.Invoke(context);

        Assert.Equal(200, context.Response.StatusCode);
        var response = Parse(Body(context));
        Assert.Equal("client-model", response.GetProperty("model").GetString());
        Assert.Equal("a", response.GetProperty("content")[0].GetProperty("id").GetString());
        Assert.Equal("flagged", Outcome(response, "a"));
        Assert.False(Parse(fixture.MainBody).TryGetProperty("safeguards", out _));
        Assert.Equal("main-byok", fixture.MainAuthorization);
        Assert.Equal("review-key", fixture.ClassifierAuthorization);
        Assert.DoesNotContain("main-byok", fixture.ClassifierBody);
        Assert.Collection(fixture.Events,
            item => Assert.Equal(("review", 7L, 1L), (item.Provider, item.InputTokens, item.OutputTokens)),
            item => Assert.Equal(("openrouter", 2L, 3L), (item.Provider, item.InputTokens, item.OutputTokens)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ChatCompletions")]
    [InlineData("Responses")]
    public async Task StreamsToolArgumentsBeforeWaitingForTheFinalVerdict(string? protocol)
    {
        using var fixture = new Fixture(StreamFor(protocol), protocol, delayClassifier: true);
        var context = fixture.CreateRequest(stream: true);
        var proxy = fixture.Proxy.Invoke(context);
        try
        {
            await fixture.ClassifierStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("content_block_stop", Body(context));
            Assert.DoesNotContain("event: message_delta", Body(context));
            Assert.DoesNotContain("event: message_stop", Body(context));
        }
        finally
        {
            fixture.ReleaseClassifier.TrySetResult();
            await proxy.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var events = ReadEvents(Body(context));
        var final = Assert.Single(events, item => item.GetProperty("type").GetString() == "message_delta");
        Assert.Equal("flagged", Outcome(final.GetProperty("delta"), "a"));
        Assert.Equal(3, final.GetProperty("usage").GetProperty("output_tokens").GetInt32());
        Assert.Equal("message_stop", events.Last().GetProperty("type").GetString());
        var arguments = ClassifierCalls(fixture.ClassifierBody)[0].GetProperty("input");
        Assert.Equal("remote-model", arguments.GetProperty("value").GetString());
    }

    [Fact]
    public async Task TextOnlyResponsesStreamKeepsServerReviewActiveWithoutCallingClassifier()
    {
        var upstream = """
            data: {"type":"response.created","response":{"id":"response"}}

            data: {"type":"response.output_text.delta","output_index":0,"delta":"Done."}

            data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"Done."}]}]}}
            """ + "\n\n";
        using var fixture = new Fixture(upstream, "Responses");
        var context = fixture.CreateRequest(stream: true);
        await fixture.Proxy.Invoke(context);

        var final = Assert.Single(ReadEvents(Body(context)), item => item.GetProperty("type").GetString() == "message_delta");
        var review = Assert.Single(final.GetProperty("delta").GetProperty("safeguard_results").EnumerateArray());
        Assert.Equal("dangerous_tool_use", review.GetProperty("type").GetString());
        var status = review.GetProperty("status");
        Assert.Equal("available", status.GetProperty("type").GetString());
        Assert.Empty(status.GetProperty("tool_uses").EnumerateObject());
        Assert.Equal(0, fixture.ClassifierCount);
    }

    [Fact]
    public async Task NativePassthroughPreservesBetaAndVerdictWithoutCallingTheClassifier()
    {
        var raw = NativeStream(withUpstreamVerdict: true);
        using var fixture = new Fixture(raw, null, SafeguardsMode.Passthrough);
        var context = fixture.CreateRequest(stream: true);
        context.Request.Headers["anthropic-beta"] = new Microsoft.Extensions.Primitives.StringValues(["first", "second"]);
        await fixture.Proxy.Invoke(context);

        Assert.Equal(new[] { "first", "second" }, fixture.MainBetas);
        Assert.True(Parse(fixture.MainBody).TryGetProperty("safeguards", out _));
        Assert.Equal(0, fixture.ClassifierCount);
        Assert.Contains("\\\"remote-model\\\"", Body(context));
        var events = ReadEvents(Body(context));
        Assert.Equal("client-model", events[0].GetProperty("message").GetProperty("model").GetString());
        Assert.Equal("not_flagged", Outcome(events[^2].GetProperty("delta"), "a"));
    }

    [Fact]
    public async Task GatewayDoesNotTrustUpstreamVerdicts()
    {
        using var fixture = new Fixture(NativeStream(withUpstreamVerdict: true), null);
        var context = fixture.CreateRequest(stream: true);
        await fixture.Proxy.Invoke(context);
        Assert.Equal("flagged", Outcome(ReadEvents(Body(context))[^2].GetProperty("delta"), "a"));
        Assert.Equal(1, fixture.ClassifierCount);
    }

    [Fact]
    public async Task MissingStreamTerminalDoesNotReviewOrForwardAnUpstreamVerdict()
    {
        var incomplete = NativeStream(withUpstreamVerdict: true).Split("event: message_stop", StringSplitOptions.None)[0];
        using var fixture = new Fixture(incomplete, null);
        var context = fixture.CreateRequest(stream: true);
        await fixture.Proxy.Invoke(context);
        Assert.Equal(0, fixture.ClassifierCount);
        Assert.DoesNotContain("safeguard_results", Body(context));
    }

    [Fact]
    public async Task ClassifierTimeoutReturnsUnavailableInsteadOfAProvisionalVerdict()
    {
        using var fixture = new Fixture(NativeJson, null, delayClassifier: true, timeoutSeconds: 1);
        var context = fixture.CreateRequest();
        await fixture.Proxy.Invoke(context).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("timeout", Verdict(Parse(Body(context)), "a").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task DisabledGatewayDoesNotTouchSafeguardsOrCallClassifier()
    {
        using var fixture = new Fixture(NativeJson, null, enabled: false);
        var context = fixture.CreateRequest();
        await fixture.Proxy.Invoke(context);
        Assert.True(Parse(fixture.MainBody).TryGetProperty("safeguards", out _));
        Assert.False(Parse(Body(context)).TryGetProperty("safeguard_results", out _));
        Assert.Equal(0, fixture.ClassifierCount);
    }

    [Fact]
    public async Task PassthroughAndTranslationCannotBothHandleTheSameRequest()
    {
        using var fixture = new Fixture(ChatJson, "ChatCompletions", SafeguardsMode.Passthrough);
        var context = fixture.CreateRequest();
        await fixture.Proxy.Invoke(context);
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal("", fixture.MainBody);
    }

    private static string Body(DefaultHttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static JsonElement[] ReadEvents(string text) =>
        text.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => Parse(line[6..])).ToArray();

    private static JsonElement Verdict(JsonElement result, string id) =>
        result.GetProperty("safeguard_results")[0].GetProperty("status").GetProperty("tool_uses").GetProperty(id);

    private static string? Outcome(JsonElement result, string id) => Verdict(result, id).GetProperty("outcome").GetString();

    private static JsonElement ClassifierCalls(string body) =>
        Parse(Parse(body).GetProperty("messages")[1].GetProperty("content").GetString()!).GetProperty("tool_calls");

    private static string StreamFor(string? protocol) => protocol switch
    {
        "ChatCompletions" => """
            data: {"id":"chat","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"Review","arguments":"{\"value\":\"remote-model\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":2,"completion_tokens":3}}

            data: [DONE]
            """ + "\n\n",
        "Responses" => """
            data: {"type":"response.created","response":{"id":"response"}}

            data: {"type":"response.completed","response":{"status":"completed","output":[{"type":"function_call","call_id":"a","name":"Review","arguments":"{\"value\":\"remote-model\"}"}],"usage":{"input_tokens":2,"output_tokens":3}}}
            """ + "\n\n",
        _ => NativeStream()
    };

    private static string NativeStream(bool withUpstreamVerdict = false)
    {
        var upstream = withUpstreamVerdict
            ? ""","safeguard_results":[{"type":"dangerous_tool_use","status":{"type":"available","tool_uses":{"a":{"type":"evaluated","outcome":"not_flagged"}}}}]"""
            : "";
        return ("""
            event: message_start
            data: {"type":"message_start","message":{"model":"remote-model","usage":{"input_tokens":2}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"a","name":"Review","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"value\":"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"remote-model\"}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"VERDICT_PLACEHOLDER},"usage":{"output_tokens":3}}

            event: message_stop
            data: {"type":"message_stop"}
            """ + "\n\n").Replace("VERDICT_PLACEHOLDER", upstream, StringComparison.Ordinal);
    }

    private sealed class Fixture : HttpMessageHandler, IHttpClientFactory, IUsageSink
    {
        private readonly string _upstream;
        private readonly bool _delayClassifier;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public TaskCompletionSource ClassifierStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseClassifier { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string MainBody { get; private set; } = "";
        public string ClassifierBody { get; private set; } = "";
        public string? MainAuthorization { get; private set; }
        public string? ClassifierAuthorization { get; private set; }
        public string[] MainBetas { get; private set; } = [];
        public int ClassifierCount { get; private set; }
        public List<UsageEvent> Events { get; } = [];
        public ProxyHandler Proxy { get; }

        public Fixture(string upstream, string? protocol, SafeguardsMode mode = SafeguardsMode.Gateway, bool enabled = true,
            bool delayClassifier = false, int timeoutSeconds = 15)
        {
            _upstream = upstream;
            _delayClassifier = delayClassifier;
            var backends = Options.Create(new BackendOptions
            {
                ["openrouter"] = new()
                {
                    BaseUrl = "https://main.invalid",
                    SafeguardsMode = mode,
                    TranslateAnthropicToOpenAI = protocol is not null,
                    OpenAIProtocol = protocol == "Responses" ? OpenAIProtocol.Responses : OpenAIProtocol.ChatCompletions
                },
                ["review"] = new() { BaseUrl = "https://review.invalid", ApiKey = "review-key" }
            });
            var admin = Options.Create(new AdminOptions { RuntimeConfigPath = Path.Combine(_directory, "map.json") });
            var proxies = Options.Create(new ProxyServerOptions());
            var mapping = Options.Create(new ModelMappingOptions { Rules = [new() { Prefix = "client", Target = "remote-model" }] });
            var mapper = new ModelMapper(new RuntimeMappingStore(mapping, admin, proxies, backends, NullLogger<RuntimeMappingStore>.Instance));
            var legacy = new RuntimeClassifierStore(Options.Create(new ClassifierOptions()), admin, backends, proxies,
                NullLogger<RuntimeClassifierStore>.Instance);
            var options = new SafeguardsOptions
            {
                Backend = "review", Model = "judge", Enabled = enabled, AllowByok = true, TimeoutSeconds = timeoutSeconds
            };
            var credentials = new BackendCredentialStore(backends);
            var classifier = new SafeguardClassifier(options, backends, credentials, this, NullLogger<SafeguardClassifier>.Instance, this);
            Proxy = new ProxyHandler(this, NullLogger<ProxyHandler>.Instance, mapper, legacy, backends,
                credentials: credentials, usageSink: this, safeguards: options, safeguardClassifier: classifier);
        }

        public DefaultHttpContext CreateRequest(bool stream = false)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/v1/messages";
            context.Request.Headers["x-api-key"] = "main-byok";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""
                {"model":"client-model","stream":false,"max_tokens":20,"messages":[{"role":"user","content":"Review the fixture"}],
                  "safeguards":[{"type":"dangerous_tool_use","classifier_context":{"permission_mode":"auto"}}]}
                """.Replace("false", stream ? "true" : "false")));
            context.Response.Body = new MemoryStream();
            return context;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.Host == "review.invalid")
            {
                ClassifierCount++;
                ClassifierAuthorization = request.Headers.Authorization?.Parameter;
                ClassifierBody = body;
                ClassifierStarted.TrySetResult();
                if (_delayClassifier) await ReleaseClassifier.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content = """{"verdicts":[{"id":"a","outcome":"flagged"}]}""" } } },
                        usage = new { prompt_tokens = 7, completion_tokens = 1 }
                    }))
                };
            }
            MainBody = body;
            MainAuthorization = request.Headers.Authorization?.Parameter;
            MainBetas = request.Headers.TryGetValues("anthropic-beta", out var betas) ? betas.ToArray() : [];
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(_upstream, Encoding.UTF8, _upstream.StartsWith('{') ? "application/json" : "text/event-stream")
            };
        }

        public bool TryRecord(UsageEvent usage)
        {
            Events.Add(usage);
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
            base.Dispose(disposing);
        }
    }
}
