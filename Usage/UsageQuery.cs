using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiGateway.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiGateway.Usage;

internal enum UsageGroupBy { Alias, Key, Provider, Model }
internal sealed record UsageQueryRequest(long FromMs, long ToMs, string? Provider, UsageGroupBy GroupBy, int Page);
internal record UsageMetrics(long Requests, UInt128? InputTokens, UInt128? OutputTokens, long TokenReportedRequests)
{
    public UInt128? TotalTokens => InputTokens is null && OutputTokens is null
        ? null : (InputTokens ?? 0) + (OutputTokens ?? 0);
}

internal sealed record UsageTrend(string Date, [property: JsonIgnore] UsageMetrics Metrics)
    : UsageMetrics(Metrics.Requests, Metrics.InputTokens, Metrics.OutputTokens, Metrics.TokenReportedRequests);

internal sealed record UsageTarget(string Provider, string? Model);

internal sealed record UsageRow(string? Id, string Label, [property: JsonIgnore] UsageMetrics Metrics)
    : UsageMetrics(Metrics.Requests, Metrics.InputTokens, Metrics.OutputTokens, Metrics.TokenReportedRequests)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<UsageTarget>? Targets { get; init; }
}

internal sealed record UsageReport(string From, string To, IReadOnlyList<string> Providers, UsageMetrics Summary,
    IReadOnlyList<UsageTrend> Trend, IReadOnlyList<UsageRow> Rows, int Page, int PageSize, long TotalGroups);

internal sealed class UsageQuery(IDbContextFactory<GatewayKeyDbContext> factory, IOptions<UsageOptions> options, TimeProvider clock)
{
    private const int PageSize = 100;
    private const string Range = "started_at_ms >= $from AND started_at_ms < $to";
    private const string ProviderKey = "provider COLLATE ORDINAL_NOCASE";
    private const string DisplayProvider = "MIN(provider COLLATE BINARY)";
    private const string Filter = Range + " AND ($provider IS NULL OR " + ProviderKey + " = $provider)";
    private const string Metrics = "COUNT(*) AS requests, token_sum(input_tokens, NULL), token_sum(output_tokens, NULL), " +
        "COUNT(CASE WHEN input_tokens IS NOT NULL OR output_tokens IS NOT NULL THEN 1 END) AS reported";
    private const string TokenOrder = "token_sum(input_tokens, output_tokens) COLLATE BINARY DESC";
    private const string UtcDay = "date(started_at_ms / 1000 - (started_at_ms % 1000 < 0), 'unixepoch')";
    private static readonly UsageMetrics Empty = new(0, null, null, 0);

    public async Task<UsageReport> ReadAsync(UsageQueryRequest query, CancellationToken ct)
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(query.FromMs);
        var to = DateTimeOffset.FromUnixTimeMilliseconds(query.ToMs);
        var cutoffMs = clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)options.Value.RetentionDays * 86_400_000;
        await using var db = await factory.CreateDbContextAsync(ct);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        connection.CreateCollation("ORDINAL_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
        // SQLite integers are signed 64-bit. Return fixed-width decimal text so
        // SQLite can also sort the exact totals without converting them to REAL.
        connection.CreateAggregate<long?, long?, UInt128?, string?>("token_sum", null,
            static (sum, input, output) => input is null && output is null
                ? sum : (sum ?? 0) + (UInt128)(input ?? 0) + (UInt128)(output ?? 0),
            static sum => sum?.ToString("D39", CultureInfo.InvariantCulture), isDeterministic: true);
        // Hold a consistent read snapshot without reserving the SQLite writer lock.
        await using var transaction = connection.BeginTransaction(deferred: true);

        SqliteCommand Command(string sql, bool filterProvider = true)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$from", Math.Max(query.FromMs, cutoffMs));
            command.Parameters.AddWithValue("$to", query.ToMs);
            if (filterProvider) command.Parameters.AddWithValue("$provider", (object?)query.Provider ?? DBNull.Value);
            return command;
        }

        var providers = new List<string>();
        await using (var command = Command($"SELECT {DisplayProvider} AS name FROM usage_events WHERE {Range} GROUP BY {ProviderKey} ORDER BY name COLLATE BINARY", false))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) providers.Add(reader.GetString(0));
        var providerNames = providers.ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);

        UsageMetrics summary = Empty;
        await using (var command = Command($"SELECT {Metrics} FROM usage_events WHERE {Filter}"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) summary = ReadMetrics(reader, 0);

        var daily = new Dictionary<string, UsageMetrics>(StringComparer.Ordinal);
        await using (var command = Command($"SELECT {UtcDay} AS day, {Metrics} FROM usage_events WHERE {Filter} GROUP BY day"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) daily.Add(reader.GetString(0), ReadMetrics(reader, 1));

        var trend = new List<UsageTrend>();
        var endDay = DateOnly.FromDateTime(to.UtcDateTime.AddMilliseconds(-1)).DayNumber;
        for (var day = DateOnly.FromDateTime(from.UtcDateTime).DayNumber; day <= endDay; day++)
        {
            var date = DateOnly.FromDayNumber(day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            trend.Add(new UsageTrend(date, daily.GetValueOrDefault(date, Empty)));
        }

        // Only these fixed SQL fragments are interpolated; query strings and row IDs are bound as parameters.
        var (group, columns, order) = query.GroupBy switch
        {
            UsageGroupBy.Alias => ("alias", "alias AS identity, NULL AS backend", "requests DESC, identity COLLATE BINARY"),
            UsageGroupBy.Key => ("key_id", "COALESCE(LOWER(key_id), 'byok') AS identity, NULL AS backend", TokenOrder + ", identity COLLATE BINARY"),
            UsageGroupBy.Provider => (ProviderKey, $"{DisplayProvider} AS identity, NULL AS backend", TokenOrder + ", identity COLLATE BINARY"),
            UsageGroupBy.Model => ($"{ProviderKey}, model", $"model AS identity, {DisplayProvider} AS backend", TokenOrder + ", backend COLLATE BINARY, identity COLLATE BINARY"),
            _ => throw new ArgumentOutOfRangeException(nameof(query))
        };

        long totalGroups;
        await using (var command = Command($"SELECT COUNT(*) FROM (SELECT 1 FROM usage_events WHERE {Filter} GROUP BY {group})"))
            totalGroups = (long)(await command.ExecuteScalarAsync(ct))!;

        var rows = new List<UsageRow>();
        await using (var command = Command($"SELECT {columns}, {Metrics} FROM usage_events WHERE {Filter} GROUP BY {group} ORDER BY {order} LIMIT $limit OFFSET $offset"))
        {
            command.Parameters.AddWithValue("$limit", PageSize);
            command.Parameters.AddWithValue("$offset", ((long)query.Page - 1) * PageSize);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.IsDBNull(0) ? null : reader.GetString(0);
                var metrics = ReadMetrics(reader, 2);
                var row = query.GroupBy switch
                {
                    UsageGroupBy.Alias => new UsageRow(id, id ?? "No client alias", metrics),
                    UsageGroupBy.Key => new UsageRow(id, id == "byok" ? "BYOK" : $"Key {id}", metrics),
                    UsageGroupBy.Provider => new UsageRow(id, id!, metrics),
                    _ => ModelRow(providerNames[reader.GetString(1)], id, metrics)
                };
                rows.Add(row);
            }
        }

        if (query.GroupBy == UsageGroupBy.Alias && rows.Count > 0)
        {
            // Use the page's actual IDs, including a null alias if it made this page.
            await using var command = Command("");
            var aliases = rows.Select(row => row.Id).OfType<string>().Select((alias, index) =>
            {
                var name = $"$alias{index}";
                command.Parameters.AddWithValue(name, alias);
                return name;
            }).ToArray();
            var nullAlias = rows.Any(row => row.Id is null) ? "alias IS NULL" : "0";
            var namedAliases = aliases.Length > 0 ? $"alias IN ({string.Join(", ", aliases)})" : "0";
            command.CommandText = $"""
                SELECT alias, {DisplayProvider} AS backend, model FROM usage_events
                WHERE {Filter} AND ({nullAlias} OR {namedAliases})
                GROUP BY alias, {ProviderKey}, model ORDER BY backend COLLATE BINARY, model COLLATE BINARY
                """;
            var targets = rows.Where(row => row.Id is not null).ToDictionary(row => row.Id!, _ => new List<UsageTarget>(), StringComparer.Ordinal);
            var nullTargets = new List<UsageTarget>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var list = reader.IsDBNull(0) ? nullTargets : targets[reader.GetString(0)];
                list.Add(new UsageTarget(providerNames[reader.GetString(1)], reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
            for (var i = 0; i < rows.Count; i++)
                rows[i] = rows[i] with { Targets = rows[i].Id is { } alias ? targets[alias] : nullTargets };
        }

        return new UsageReport(Timestamp(from), Timestamp(to), providers, summary, trend, rows, query.Page, PageSize, totalGroups);
    }

    private static UsageMetrics ReadMetrics(DbDataReader row, int start) => new(row.GetInt64(start),
        ReadTokens(row, start + 1), ReadTokens(row, start + 2), row.GetInt64(start + 3));

    private static UInt128? ReadTokens(DbDataReader row, int index) =>
        row.IsDBNull(index) ? null : UInt128.Parse(row.GetString(index), CultureInfo.InvariantCulture);

    private static UsageRow ModelRow(string provider, string? model, UsageMetrics metrics) => new(
        model is null ? null : JsonSerializer.Serialize(new[] { provider.ToUpperInvariant().ToLowerInvariant(), model }),
        model ?? "Unknown upstream model", metrics) { Provider = provider };

    private static string Timestamp(DateTimeOffset time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
