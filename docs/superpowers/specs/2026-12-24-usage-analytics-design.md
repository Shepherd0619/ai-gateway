# AI Gateway Usage Analytics — design for review

## Purpose

Give gateway administrators real request counts and token totals by API key, provider and upstream model. The default view ranks client aliases by request count and distinguishes each alias from the model or models actually sent upstream. Preserve the existing English static UI and its date/time and chart interactions.

## Approach

Reuse EF Core and the existing file-backed SQLite configuration. Store one event per forwarded inference request and aggregate server-side behind `/admin/usage`. This keeps per-request records out of the browser and needs no new database service. In-memory counters would lose history on restart and cannot answer custom ranges; a separate analytics service adds a deployment dependency not justified for the first release.

## Behavior and constraints

- .NET 9, EF Core 9.0.23, SQLite; dependency-free static frontend with native ES modules and one shared asset version.
- `UsageAnalytics:Enabled=false` by default. `UsageAnalytics:RetentionDays=90` by default, configurable. When analytics is enabled, reuse `ConnectionStrings:GatewayKeys` without enabling Gateway Key authentication. When both features are disabled, do not initialize SQLite.
- Count one request once the first upstream send starts, including failed or canceled sends. Internal retries do not add requests. Scope: `POST /v1/chat/completions`, `/v1/responses`, and `/v1/messages`; not discovery, token-count endpoints or locally rejected requests.
- Provider means the gateway's configured backend name, not a vendor inferred from its URL. Record the actual client-supplied model separately from the selected upstream model, including when a classifier injects a default. Group Gateway Keys by ID, with deleted keys still distinguishable. Group BYOK under one `BYOK` entry; never persist or hash the upstream key. Store no credentials, bodies or client IPs in analytics.
- Observe raw upstream metadata, before rewrite/translation, in JSON and SSE. Token totals include cached input without counting it twice. Missing values remain unknown; zero is a known value. Analytics collection is best-effort, with bounded buffering and no effect on the proxy's response.
- The Admin API uses existing Admin authentication and returns aggregates only. Query with UTC ISO-8601 `[from,to)` boundaries and optional provider filter. Trends use UTC dates; the UI converts local date/time inputs to UTC and identifies the chart timezone. No backfill; expired data is not returned even before cleanup. Distinguish disabled, empty and error states; no sample-data fallback.

## Out of scope

Cost and currency collection, billing and price estimates, per-BYOK attribution, cross-gateway rollups, historical import and infrastructure changes.
