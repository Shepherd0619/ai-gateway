using System.Text;
using AiGateway.Proxy;
using Xunit;

namespace AiGateway.Tests;

public sealed class UpstreamUsageTests
{
    [Fact]
    public void ChatUsageCountsPromptAndCompletionWithoutAddingCachedTokensTwice()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);

        usage.ObserveJson(Encoding.UTF8.GetBytes("""
            {"usage":{"prompt_tokens":12,"prompt_tokens_details":{"cached_tokens":5},"completion_tokens":3,"cost":0.42}}
            """));

        Assert.Equal(new UsageSnapshot(12, 3), usage.Snapshot());
    }

    [Fact]
    public void ChatUsagePreservesExplicitZeroOutputTokens()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);

        usage.ObserveJson(Encoding.UTF8.GetBytes("""{"usage":{"completion_tokens":0}}"""));

        Assert.Equal(0L, usage.Snapshot().OutputTokens);
    }

    [Fact]
    public void ResponsesUsageReadsNestedCompletionUsage()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.Responses);

        usage.ObserveJson(Encoding.UTF8.GetBytes("""
            {"type":"response.completed","response":{"usage":{"input_tokens":12,"output_tokens":3,"cost":99}}}
            """));

        Assert.Equal(new UsageSnapshot(12, 3), usage.Snapshot());
    }

    [Fact]
    public void AnthropicSseMergesCumulativeUsageAndPreservesFieldsAcrossMetadata()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.AnthropicMessages);

        usage.ObserveSseLine("data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":10,\"cache_read_input_tokens\":2,\"cache_creation_input_tokens\":3}}}");
        usage.ObserveSseLine("");
        usage.ObserveSseLine("data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":4}}");
        usage.ObserveSseLine("");
        usage.ObserveSseLine("data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":4}}");
        usage.ObserveSseLine("");
        usage.ObserveSseLine("data: {\"type\":\"message_stop\"}");
        usage.ObserveSseLine("");

        Assert.Equal(15, usage.Snapshot().InputTokens);
        Assert.Equal(4, usage.Snapshot().OutputTokens);
    }

    [Fact]
    public void InvalidOrIncompleteUsageDoesNotInventOrClearCounts()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);
        usage.ObserveJson(Encoding.UTF8.GetBytes("""{"usage":{"prompt_tokens":7,"completion_tokens":2}}"""));

        usage.ObserveJson(Encoding.UTF8.GetBytes("""{"usage":{"prompt_tokens":"8","completion_tokens":-1}}"""));
        usage.ObserveJson(Encoding.UTF8.GetBytes("{"));
        usage.ObserveSseLine("data: [DONE]");
        usage.ObserveSseLine("");

        Assert.Equal(new UsageSnapshot(7, 2), usage.Snapshot());
    }

    [Fact]
    public void MultilineDataEventIsObservedOnlyAtSseBoundary()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);

        usage.ObserveSseLine("data: {");
        usage.ObserveSseLine("data:   \"usage\": {");
        usage.ObserveSseLine("data:     \"prompt_tokens\": 12,");
        usage.ObserveSseLine("data:     \"completion_tokens\": 3");
        usage.ObserveSseLine("data:   }");
        usage.ObserveSseLine("data: }");
        Assert.Equal(new UsageSnapshot(null, null), usage.Snapshot());

        usage.ObserveSseLine("");

        Assert.Equal(new UsageSnapshot(12, 3), usage.Snapshot());
    }

    [Fact]
    public void InvalidAndOverflowingTokenFieldsAreIgnoredIndependently()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);
        usage.ObserveJson(Encoding.UTF8.GetBytes("""{"usage":{"prompt_tokens":4,"completion_tokens":9223372036854775808}}"""));
        usage.ObserveJson(Encoding.UTF8.GetBytes("""{"usage":{"prompt_tokens":-1,"completion_tokens":5}}"""));

        Assert.Equal(new UsageSnapshot(4, 5), usage.Snapshot());
    }

    [Fact]
    public void OversizedSseEventDoesNotPreventLaterUsageObservation()
    {
        var usage = new UpstreamUsage(UpstreamUsageProtocol.ChatCompletions);
        usage.ObserveSseLine("data: " + new string('x', 1024 * 1024));
        usage.ObserveSseLine("");
        usage.ObserveSseLine("data: {\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}");
        usage.ObserveSseLine("");

        Assert.Equal(new UsageSnapshot(1, 2), usage.Snapshot());
    }
}
