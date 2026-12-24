using AiGateway.Authentication;
using AiGateway.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AiGateway.Tests;

public sealed class UsageRecordingTests
{
    [Fact]
    public async Task RecorderPersistsQueuedUsageOnOrderlyShutdown()
    {
        await using var database = await KeyTestDatabase.CreateAsync();
        var recorder = CreateRecorder(database.Factory, database.Clock);
        await recorder.StartAsync(CancellationToken.None);
        Assert.True(recorder.TryRecord(Event(42)));

        await recorder.StopAsync(CancellationToken.None);

        await using var db = database.Factory.CreateDbContext();
        var stored = await db.UsageEvents.SingleAsync();
        Assert.Equal(42, stored.StartedAtMs);
        Assert.Equal("openrouter", stored.Provider);
        Assert.Equal(12, stored.InputTokens);
        Assert.Equal(3, stored.OutputTokens);
    }

    [Fact]
    public async Task FullQueueRejectsWithoutWaitingForBlockedDatabaseWriter()
    {
        await using var database = await KeyTestDatabase.CreateAsync();
        var oldEvent = Event(1);
        var store = new UsageStore(database.Factory);
        await store.AppendAsync([oldEvent], CancellationToken.None);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingFactory = new BlockingAppendFactory(database.Factory, gate, entered);
        var recorder = CreateRecorder(blockingFactory, database.Clock);
        await recorder.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var db = database.Factory.CreateDbContext();
            return await db.UsageEvents.CountAsync() == 0;
        });
        Assert.True(recorder.TryRecord(Event(10)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            for (var i = 0; i < UsageRecorder.QueueCapacity; i++)
                Assert.True(recorder.TryRecord(Event(i)));

            var started = System.Diagnostics.Stopwatch.StartNew();
            var accepted = recorder.TryRecord(Event(2049));
            started.Stop();
            Assert.False(accepted);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"TryRecord took {started.Elapsed} while the database writer was blocked.");

            await using var proxy = new ProxyUsageTests.Fixture(usageSink: recorder);
            var context = await proxy.Invoke("byok", "/v1/chat/completions", """{"model":"client-alias"}""")
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(200, context.Response.StatusCode);
            Assert.Equal(1, proxy.Upstream.Calls);
        }
        finally
        {
            gate.TrySetResult();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StartupCleanupDeletesOnlyEventsOlderThanRetentionCutoff()
    {
        await using var database = await KeyTestDatabase.CreateAsync();
        var cutoff = database.Clock.UtcNow.AddDays(-90).ToUnixTimeMilliseconds();
        var store = new UsageStore(database.Factory);
        await store.AppendAsync(
        [
            Event(cutoff - 1),
            Event(cutoff),
            Event(cutoff + 1)
        ], CancellationToken.None);
        var recorder = CreateRecorder(database.Factory, database.Clock);

        await recorder.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            await using var db = database.Factory.CreateDbContext();
            return await db.UsageEvents.CountAsync() == 2;
        });
        await recorder.StopAsync(CancellationToken.None);

        await using var result = database.Factory.CreateDbContext();
        var remaining = await result.UsageEvents.OrderBy(e => e.StartedAtMs).ToListAsync();
        Assert.Equal(new[] { cutoff, cutoff + 1 }, remaining.Select(e => e.StartedAtMs));
    }

    private static UsageRecorder CreateRecorder(IDbContextFactory<GatewayKeyDbContext> factory, TimeProvider clock) =>
        new(new UsageStore(factory), Options.Create(new UsageOptions { Enabled = true, RetentionDays = 90 }), clock,
            NullLogger<UsageRecorder>.Instance);

    private static UsageEvent Event(long startedAt) => new()
    {
        StartedAtMs = startedAt,
        Provider = "openrouter",
        Outcome = "completed",
        InputTokens = 12,
        OutputTokens = 3
    };

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await predicate())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class BlockingAppendFactory(
        IDbContextFactory<GatewayKeyDbContext> inner,
        TaskCompletionSource release,
        TaskCompletionSource entered) : IDbContextFactory<GatewayKeyDbContext>
    {
        private int _calls;

        public GatewayKeyDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<GatewayKeyDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) > 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return await inner.CreateDbContextAsync(cancellationToken);
        }
    }
}
