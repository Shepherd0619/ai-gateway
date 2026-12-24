using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiGateway.Admin;
using AiGateway.Authentication;
using AiGateway.Configuration;
using AiGateway.Usage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AiGateway.Tests;

public sealed class UsageEndpointsTests
{
    private static readonly DateTimeOffset From = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddDays(1);
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private const string AdminKey = "test-admin";

    [Fact]
    public async Task UsageRequiresAdminAuthAndDisablesCaching()
    {
        await using var host = await Host.Start();
        using var valid = await host.Get();
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.True(valid.Headers.CacheControl?.NoStore);
        using var missing = await host.Get(key: null);
        using var wrong = await host.Get(key: "incorrect");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task DisabledAnalyticsHasASeparateCodeButDoesNotBypassAdminAuth()
    {
        await using var host = await Host.Start(enabled: false);
        using var forbidden = await host.Get(key: null);
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);
        using var disabled = await host.Get();
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        Assert.True(disabled.Headers.CacheControl?.NoStore);
        Assert.Equal("usage_analytics_disabled", (await disabled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task UnconfiguredAdminDoesNotExposeUsage()
    {
        await using var host = await Host.Start(adminConfigured: false);
        using var result = await host.Get();
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.DoesNotContain("usage_analytics_disabled", await result.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("from=2026-12-21T00:00:00Z&to=2026-12-20T00:00:00Z")]
    [InlineData("from=2026-12-20T00:00:00Z&to=2026-12-20T00:00:00Z")]
    [InlineData("from=2026-12-20T00:00:00&to=2026-12-21T00:00:00Z")]
    [InlineData("from=2026-12-20T00:00:00.0001Z&to=2026-12-21T00:00:00Z")]
    [InlineData("from=2026-12-20T00:00:00%2B01:00&to=2026-12-21T00:00:00Z")]
    [InlineData("from=2025-12-19T00:00:00Z&to=2026-12-21T00:00:00Z")]
    [InlineData("to=2026-12-21T00:00:00Z")]
    [InlineData("from=2026-12-20T00:00:00Z&to=2026-12-21T00:00:00Z&groupBy=unknown")]
    [InlineData("from=2026-12-20T00:00:00Z&to=2026-12-21T00:00:00Z&page=0")]
    [InlineData("from=2026-12-20T00:00:00Z&to=2026-12-21T00:00:00Z&page=wat")]
    public async Task RejectsInvalidQuery(string query)
    {
        await using var host = await Host.Start();
        using var result = await host.Get(query);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task RangesAreHalfOpenAndTrendFillsUnobservedUtcDates()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From.AddMilliseconds(-1)), Event(From, input: 2), Event(To.AddMilliseconds(-1), output: 3), Event(To, input: 7));

        var report = await host.Read("from=2026-12-20T00:00:00%2B00:00&to=2026-12-21T00:00:00Z");
        Assert.Equal("2026-12-20T00:00:00.000Z", report.GetProperty("from").GetString());
        Assert.Equal("2026-12-21T00:00:00.000Z", report.GetProperty("to").GetString());
        Assert.Equal(2, Number(report.GetProperty("summary"), "requests"));
        Assert.Equal(5, Number(report.GetProperty("summary"), "totalTokens"));
        Assert.Equal("2026-12-20", Assert.Single(report.GetProperty("trend").EnumerateArray()).GetProperty("date").GetString());

        var next = await host.Read("from=2026-12-21T00:00:00Z&to=2026-12-22T01:00:00Z");
        Assert.Equal(1, Number(next.GetProperty("summary"), "requests"));
        Assert.Equal(7, Number(next.GetProperty("summary"), "totalTokens"));
        var trend = next.GetProperty("trend");
        Assert.Equal(2, trend.GetArrayLength());
        Assert.Equal("2026-12-22", trend[1].GetProperty("date").GetString());
        Assert.Equal(0, Number(trend[1], "requests"));
        Assert.Equal(JsonValueKind.Null, trend[1].GetProperty("totalTokens").ValueKind);
    }

    [Fact]
    public async Task AliasRemapsRankOnceAndProviderFilterDoesNotHideChoices()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From, provider: "Alpha", model: "v1"), Event(From, provider: "Beta", model: "v2"),
            Event(From, provider: "Beta", alias: "Alias", model: null));
        var unfiltered = await host.Read();
        var rows = unfiltered.GetProperty("rows");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("alias", rows[0].GetProperty("id").GetString());
        Assert.Equal(2, Number(rows[0], "requests"));
        Assert.Equal(new (string?, string?)[] { ("Alpha", "v1"), ("Beta", "v2") }, rows[0].GetProperty("targets").EnumerateArray()
            .Select(t => (t.GetProperty("provider").GetString(), t.GetProperty("model").GetString())));
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("targets")[0].GetProperty("model").ValueKind);

        var filtered = await host.Read(suffix: "&provider=aLpHa");
        Assert.Equal(new[] { "Alpha", "Beta" }, filtered.GetProperty("providers").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(1, Number(filtered.GetProperty("summary"), "requests"));
        var onlyAlias = Assert.Single(filtered.GetProperty("rows").EnumerateArray());
        Assert.Equal("Alpha", Assert.Single(onlyAlias.GetProperty("targets").EnumerateArray()).GetProperty("provider").GetString());
    }

    [Fact]
    public async Task KeyGroupsRetainDeletedIdentitiesAndCombineByok()
    {
        await using var host = await Host.Start();
        var first = Guid.Parse("10000000-0000-0000-0000-000000000000");
        var second = Guid.Parse("20000000-0000-0000-0000-000000000000");
        await using (var db = await host.OpenDb())
        {
            db.Keys.AddRange(new GatewayApiKey { Id = first }, new GatewayApiKey { Id = second });
            await db.SaveChangesAsync();
        }
        await host.Seed(Event(From, key: first), Event(From, key: second, input: 1), Event(From, input: 0), Event(From));
        await using (var db = await host.OpenDb())
            await db.Keys.ExecuteDeleteAsync();

        var report = await host.Read(suffix: "&groupBy=key");
        var rows = report.GetProperty("rows");
        Assert.Equal(new[] { second.ToString(), "byok", first.ToString() }, rows.EnumerateArray().Select(row => row.GetProperty("id").GetString()));
        Assert.Equal($"Key {first}", rows[2].GetProperty("label").GetString());
        Assert.Equal("BYOK", rows[1].GetProperty("label").GetString());
        Assert.Equal(2, Number(rows[1], "requests"));
    }

    [Fact]
    public async Task ReportsCoverageIncludingKnownZeroButNeverInventsMissingTokens()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From, input: 0), Event(From, output: 6), Event(From, alias: null));

        var report = await host.Read();
        var summary = report.GetProperty("summary");
        Assert.Equal(3, Number(summary, "requests"));
        Assert.Equal(2, Number(summary, "tokenReportedRequests"));
        Assert.Equal(0, Number(summary, "inputTokens"));
        Assert.Equal(6, Number(summary, "outputTokens"));
        Assert.Equal(6, Number(summary, "totalTokens"));
        var unknown = report.GetProperty("rows")[1];
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("id").ValueKind);
        Assert.Equal("No client alias", unknown.GetProperty("label").GetString());
        foreach (var field in new[] { "inputTokens", "outputTokens", "totalTokens" })
            Assert.Equal(JsonValueKind.Null, unknown.GetProperty(field).ValueKind);
        Assert.Equal(0, Number(unknown, "tokenReportedRequests"));
        foreach (var field in new[] { "costs", "costReportedRequests", "currency" })
            Assert.DoesNotContain($"\"{field}\"", report.GetRawText());
    }

    [Fact]
    public async Task LargeTokenTotalsRemainExactAndSortNumerically()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From, provider: "Alpha", input: long.MaxValue),
            Event(From, provider: "Beta", input: long.MaxValue, output: 1),
            Event(From, provider: "Gamma"));

        var report = await host.Read(suffix: "&groupBy=provider");
        const string expectedInputs = "18446744073709551614";
        const string expectedTotal = "18446744073709551615";
        var summary = report.GetProperty("summary");
        Assert.Equal(expectedInputs, summary.GetProperty("inputTokens").GetRawText());
        Assert.Equal(expectedTotal, summary.GetProperty("totalTokens").GetRawText());
        Assert.Equal(expectedInputs, report.GetProperty("trend")[0].GetProperty("inputTokens").GetRawText());
        var rows = report.GetProperty("rows");
        Assert.Equal(new[] { "Beta", "Alpha", "Gamma" }, rows.EnumerateArray().Select(r => r.GetProperty("id").GetString()));

        await host.Seed(Event(From, provider: "Beta", input: 1));
        rows = (await host.Read(suffix: "&groupBy=provider")).GetProperty("rows");
        Assert.Equal("9223372036854775808", rows[0].GetProperty("inputTokens").GetRawText());
    }

    [Fact]
    public async Task ModelIdentityIncludesProviderAndNullModelsHaveTheirOwnGroup()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From, provider: "Alpha", model: "same", input: 2), Event(From, provider: "alpha", model: "same", input: 2),
            Event(From, provider: "Beta", model: "same", output: 8), Event(From, provider: "Alpha", model: null));
        var rows = (await host.Read(suffix: "&groupBy=model")).GetProperty("rows");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal("[\"beta\",\"same\"]", rows[0].GetProperty("id").GetString());
        Assert.Equal("[\"alpha\",\"same\"]", rows[1].GetProperty("id").GetString());
        Assert.Equal("Beta", rows[0].GetProperty("provider").GetString());
        Assert.Equal(2, Number(rows[1], "requests"));
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("id").ValueKind);
        Assert.Equal("Unknown upstream model", rows[2].GetProperty("label").GetString());
        Assert.False(rows[2].TryGetProperty("targets", out _));

        var providers = (await host.Read(suffix: "&groupBy=provider")).GetProperty("rows");
        Assert.Equal(new[] { "Beta", "Alpha" }, providers.EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(3, Number(providers[1], "requests"));
    }

    [Fact]
    public async Task ModelIdentitySurvivesProviderCasingChangesAcrossWindows()
    {
        await using var host = await Host.Start();
        await host.Seed(Event(From, provider: "Alpha"), Event(To, provider: "alpha"));
        var first = Assert.Single((await host.Read(suffix: "&groupBy=model")).GetProperty("rows").EnumerateArray());
        var next = Assert.Single((await host.Read("from=2026-12-21T00:00:00Z&to=2026-12-22T00:00:00Z", "&groupBy=model"))
            .GetProperty("rows").EnumerateArray());
        Assert.Equal(first.GetProperty("id").GetString(), next.GetProperty("id").GetString());
    }

    [Fact]
    public async Task PaginationUsesStableCaseSensitiveTiesAndDoesNotPaginateSummary()
    {
        await using var host = await Host.Start();
        await host.Seed(Enumerable.Range(0, 100).Select(i => Event(From, alias: $"a{i:000}"))
            .Append(Event(From, alias: "A000")).Append(Event(From, alias: "a100")).Reverse().ToArray());
        var first = await host.Read();
        var second = await host.Read(suffix: "&page=2");
        Assert.Equal(1, Number(first, "page"));
        Assert.Equal(2, Number(second, "page"));
        Assert.Equal(100, Number(first, "pageSize"));
        Assert.Equal(102, Number(second, "totalGroups"));
        Assert.Equal(102, Number(first.GetProperty("summary"), "requests"));
        Assert.True(JsonElement.DeepEquals(first.GetProperty("summary"), second.GetProperty("summary")));
        Assert.Equal(100, first.GetProperty("rows").GetArrayLength());
        Assert.Equal("A000", first.GetProperty("rows")[0].GetProperty("id").GetString());
        Assert.Equal(new[] { "a099", "a100" }, second.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task QueryExcludesExpiredRowsBeforeCleanupButKeepsCutoffAndEmptyDates()
    {
        await using var host = await Host.Start(retentionDays: 1);
        var cutoff = Now.AddDays(-1);
        await host.Seed(Event(cutoff.AddMilliseconds(-1), provider: "expired"), Event(cutoff, provider: "retained"));
        var report = await host.Read("from=2026-12-22T00:00:00Z&to=2026-12-24T12:00:00Z");
        Assert.Equal("retained", Assert.Single(report.GetProperty("providers").EnumerateArray()).GetString());
        Assert.Equal(1, Number(report.GetProperty("summary"), "requests"));
        Assert.Equal(new long[] { 0, 1, 0 }, report.GetProperty("trend").EnumerateArray().Select(r => Number(r, "requests")));
        await using var db = await host.OpenDb();
        Assert.Equal(2, await db.UsageEvents.CountAsync());
    }

    private static UsageEvent Event(DateTimeOffset at, string provider = "Alpha", string? alias = "alias", string? model = "model",
        Guid? key = null, long? input = null, long? output = null) => new()
    {
        StartedAtMs = at.ToUnixTimeMilliseconds(), Provider = provider, Alias = alias, Model = model,
        KeyId = key, InputTokens = input, OutputTokens = output, Outcome = "completed"
    };

    private static long Number(JsonElement item, string property) => item.GetProperty(property).GetInt64();

    private sealed class Host(WebApplication app, HttpClient client, string directory) : IAsyncDisposable
    {
        public static async Task<Host> Start(bool enabled = true, bool adminConfigured = true, int retentionDays = 90)
        {
            var directory = Directory.CreateTempSubdirectory("gateway-usage-query-").FullName;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory });
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:ApiKey"] = adminConfigured ? AdminKey : "",
                ["GatewayKeys:Enabled"] = "false",
                ["UsageAnalytics:Enabled"] = enabled.ToString(),
                ["UsageAnalytics:RetentionDays"] = retentionDays.ToString(),
                ["ConnectionStrings:GatewayKeys"] = $"Data Source={Path.Combine(directory, "usage.db")};Pooling=False"
            });
            builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection("Admin"));
            builder.Services.AddHttpClient();
            builder.Services.AddSingleton<RuntimeMappingStore>();
            builder.Services.AddSingleton<RuntimeClassifierStore>();
            builder.Services.AddSingleton<RuntimeModelDiscoveryStore>();
            builder.Services.AddSingleton<RuntimeBackendTranslationStore>();
            builder.Services.AddSingleton<BackendCredentialStore>();
            builder.Services.AddSingleton<TimeProvider>(new FrozenClock());
            builder.Services.AddGatewayKeys(builder.Configuration);
            var app = builder.Build();
            try
            {
                await GatewayKeyDatabase.InitializeAsync(app.Services);
                app.MapAdminEndpoints();
                await app.StartAsync();
                var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
                return new Host(app, client, directory);
            }
            catch
            {
                await app.DisposeAsync();
                Directory.Delete(directory, true);
                throw;
            }
        }

        public async Task<HttpResponseMessage> Get(string? query = null, string? key = AdminKey, string suffix = "")
        {
            query ??= "from=2026-12-20T00:00:00Z&to=2026-12-21T00:00:00Z";
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/usage?{query}{suffix}");
            if (key is not null) request.Headers.Add("x-admin-key", key);
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Read(string? query = null, string suffix = "")
        {
            using var response = await Get(query, suffix: suffix);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public Task<GatewayKeyDbContext> OpenDb() => app.Services.GetRequiredService<IDbContextFactory<GatewayKeyDbContext>>().CreateDbContextAsync();

        public Task Seed(params UsageEvent[] events) => app.Services.GetRequiredService<UsageStore>().AppendAsync(events, default);

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
