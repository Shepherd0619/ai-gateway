using AiGateway.Authentication;
using Microsoft.EntityFrameworkCore;

namespace AiGateway.Usage;

internal sealed class UsageStore(IDbContextFactory<GatewayKeyDbContext> factory)
{
    public async Task AppendAsync(IReadOnlyList<UsageEvent> events, CancellationToken ct)
    {
        if (events.Count == 0) return;

        await using var db = await factory.CreateDbContextAsync(ct);
        db.UsageEvents.AddRange(events);
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> DeleteBeforeAsync(long cutoffMs, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.UsageEvents
            .Where(usageEvent => usageEvent.StartedAtMs < cutoffMs)
            .ExecuteDeleteAsync(ct);
    }
}
