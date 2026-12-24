using AiGateway.Authentication;
using AiGateway.Usage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AiGateway.Tests;

public sealed class UsageStoreTests
{
    [Fact]
    public async Task LatestMigrationPreservesGatewayKeysAndOptionalUsageMetadataAfterReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), "gateway-usage-" + Guid.NewGuid().ToString("N") + ".db");
        var originalKeyId = Guid.NewGuid();
        try
        {
            var factory = CreateFactory(path);
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.MigrateAsync("20261111053034_InitialGatewayKeys");
                db.Keys.Add(new GatewayApiKey
                {
                    Id = originalKeyId,
                    Name = "preserved-key",
                    TokenHash = new byte[32],
                    CreatedAt = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc)
                });
                await db.SaveChangesAsync();
                await db.Database.MigrateAsync();
                await db.Database.MigrateAsync();
            }

            var store = new UsageStore(factory);
            await store.AppendAsync(
            [
                new UsageEvent { StartedAtMs = 1_798_092_800_000, KeyId = originalKeyId, Provider = "openrouter", Alias = "work", Model = "model-a", Outcome = "completed", OutputTokens = 0 },
                new UsageEvent { StartedAtMs = 1_798_092_800_001, Provider = "openrouter", Outcome = "upstream_error" }
            ], CancellationToken.None);
            await store.AppendAsync(
            [
                new UsageEvent { StartedAtMs = 1_798_092_800_002, Provider = "openrouter", Outcome = "completed" }
            ], CancellationToken.None);

            await using var reopened = factory.CreateDbContext();
            var key = await reopened.Keys.SingleAsync();
            Assert.Equal(originalKeyId, key.Id);
            var events = await reopened.UsageEvents.OrderBy(e => e.StartedAtMs).ToListAsync();
            var recorded = events[0];
            var unreported = events[1];
            var byok = events[2];
            Assert.Equal(0L, recorded.OutputTokens);
            Assert.Null(unreported.OutputTokens);
            Assert.Null(byok.KeyId);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public async Task DeleteBeforeRemovesOnlyEventsStrictlyEarlierThanCutoff()
    {
        var path = Path.Combine(Path.GetTempPath(), "gateway-usage-retention-" + Guid.NewGuid().ToString("N") + ".db");
        const long cutoffMs = 1_798_092_800_000;
        try
        {
            var factory = CreateFactory(path);
            await using (var db = factory.CreateDbContext()) await db.Database.MigrateAsync();
            var store = new UsageStore(factory);
            await store.AppendAsync(
            [
                new UsageEvent { StartedAtMs = cutoffMs - 1, Provider = "openrouter", Outcome = "completed" },
                new UsageEvent { StartedAtMs = cutoffMs, Provider = "openrouter", Outcome = "completed" }
            ], CancellationToken.None);

            Assert.Equal(1, await store.DeleteBeforeAsync(cutoffMs, CancellationToken.None));
            await using var reopened = factory.CreateDbContext();
            var remaining = await reopened.UsageEvents.SingleAsync();
            Assert.Equal(cutoffMs, remaining.StartedAtMs);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static KeyContextFactory CreateFactory(string path) => new(
        new DbContextOptionsBuilder<GatewayKeyDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False")
            .Options);

    private static void DeleteDatabase(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
    }
}
