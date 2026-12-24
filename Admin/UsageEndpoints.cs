using System.Globalization;
using AiGateway.Usage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace AiGateway.Admin;

internal static class UsageEndpoints
{
    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFF"
    ];

    internal static void MapUsageEndpoints(this RouteGroupBuilder admin) => admin.MapGet("/usage", (Delegate)ReadAsync);

    private static async Task<IResult> ReadAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var options = context.RequestServices.GetRequiredService<IOptions<UsageOptions>>().Value;
        if (!options.Enabled)
            return Results.NotFound(new { code = "usage_analytics_disabled", error = "Usage analytics is disabled." });

        var parameters = context.Request.Query;
        if (!TryParameter(parameters, "from", out var fromText) || !TryTimestamp(fromText, out var from) ||
            !TryParameter(parameters, "to", out var toText) || !TryTimestamp(toText, out var to) ||
            to <= from || to - from > TimeSpan.FromDays(366))
            return Results.BadRequest(new { error = "from and to must be explicit UTC ISO-8601 timestamps, with at most millisecond precision and a positive range of at most 366 days." });

        if (!TryParameter(parameters, "groupBy", out var groupText) || !TryGroup(groupText, out var group))
            return Results.BadRequest(new { error = "groupBy must be alias, key, provider, or model." });
        var page = 1;
        if (!TryParameter(parameters, "page", out var pageText) || (pageText is not null &&
            (!int.TryParse(pageText, NumberStyles.None, CultureInfo.InvariantCulture, out page) || page < 1)))
            return Results.BadRequest(new { error = "page must be a positive integer." });
        if (!TryParameter(parameters, "provider", out var provider))
            return Results.BadRequest(new { error = "provider must be a single backend name." });

        var request = new UsageQueryRequest(from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds(), provider, group, page);
        try
        {
            var query = context.RequestServices.GetRequiredService<UsageQuery>();
            return Results.Json(await query.ReadAsync(request, context.RequestAborted));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
        {
            return Results.Json(new { error = "Usage storage is temporarily unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool TryParameter(IQueryCollection query, string name, out string? value)
    {
        value = null;
        if (!query.TryGetValue(name, out var values)) return true;
        if (values.Count != 1) return false;
        value = values[0];
        return true;
    }

    private static bool TryTimestamp(string? text, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (text is null) return false;
        var utcSuffixLength = text.EndsWith('Z') ? 1 : text.EndsWith("+00:00", StringComparison.Ordinal) ? 6 : 0;
        return utcSuffixLength != 0 && DateTimeOffset.TryParseExact(text[..^utcSuffixLength], TimestampFormats,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestamp);
    }

    private static bool TryGroup(string? text, out UsageGroupBy group)
    {
        group = text switch
        {
            null or "alias" => UsageGroupBy.Alias,
            "key" => UsageGroupBy.Key,
            "provider" => UsageGroupBy.Provider,
            "model" => UsageGroupBy.Model,
            _ => (UsageGroupBy)(-1)
        };
        return group >= UsageGroupBy.Alias;
    }
}
