# AI Gateway

[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-BSD%203--Clause-blue.svg)](LICENSE)

A lightweight reverse proxy that lets you use non-Anthropic models with tools hard-coded to the Anthropic Messages API. It can optionally serve an administrator-configured model list in OpenAI-compatible or Anthropic format, rewrites model names in-flight, and can translate Anthropic requests and responses to use OpenAI-compatible Chat Completions backends.

**Why?** Some AI tools (e.g. Claude Code) filter available models to Anthropic's own list and won't let you pick anything else — even when the upstream provider speaks the same API format. This proxy sidesteps that limitation without touching the tool itself.

**Claude Code Auto Mode.** The gateway can review tool calls on non-Claude model routes with a separately configured classifier. For native Claude routes it can pass the provider's safeguards through. The original classifier route remains available for clients that send separate classifier requests.

## How it works

```mermaid
flowchart LR
    A[AI Tool<br/>Claude Code, etc.]
    B[AI Gateway<br/>C# proxy]
    C[OpenRouter<br/>Chat Completions]
    D[DeepSeek V4 Pro]
    E[DeepSeek V4 Flash]

    A -- "Anthropic Messages API<br/>x-api-key: sk-or-v1-..." --> B
    B -- "Chat Completions API<br/>Bearer sk-or-v1-...<br/>translated request" --> C
    C --> D
    C --> E
    B -- "model name rewritten back" --> A
```

1. **Optional model discovery** — `GET /v1/models` serves a configured shared catalog when `ModelDiscovery:Enabled` is true (OpenAI-compatible format by default; Anthropic format when `anthropic-version` is present). When disabled (the default), the request is forwarded to the configured upstream unchanged.
2. **Classifier detection** — Auto-mode security classifier requests are identified by their system-prompt signature and routed directly to the configured classifier route (`Classifier:Target` plus optional `Backend` and ordered `ProxyServers`), bypassing ordinary model mapping entirely.
3. **Model rewriting** — `claude-sonnet-4-20250514` in the request body becomes `deepseek/deepseek-v4-pro` before it hits OpenRouter. The response model name is rewritten back so the client never notices.
4. **Credentials** — Both `x-api-key` (desktop) and `Authorization: Bearer` (CLI) are accepted. BYOK forwards the supplied provider key. Optional server keys let a downstream gateway key authenticate locally, then select the provider key for the final backend, including classifier routes. Reserved `sk-aigw-` credentials never fall back to BYOK.

For backends with `TranslateAnthropicToOpenAI: true`, the gateway translates Messages requests to Chat Completions or Responses and translates JSON/SSE responses back to Anthropic format. Other backends retain Anthropic passthrough with model rewriting. The committed OpenRouter backend enables translation.

## Claude Code server-side Auto Mode

Enable this for Claude Code v2.1.345 or later on an approved route. With `Gateway` mode, AI Gateway reviews the main model's proposed tool calls using a separate OpenAI-compatible Chat Completions deployment. The classifier must support JSON object responses. The gateway delivers a verdict per tool call in `safeguard_results` in JSON and in the final SSE `message_delta`. Streaming content continues during the turn, and the final event waits for the classifier.

Merge this example into the existing backend configuration. Set `Backends__internal-classifier__ApiKey` using the same secret configuration used for other backends.

```json
{
  "Safeguards": {
    "Enabled": true,
    "Backend": "internal-classifier",
    "Model": "safety-model",
    "TimeoutSeconds": 15,
    "AllowByok": false
  },
  "Backends": {
    "vendor-main": { "SafeguardsMode": "Gateway" },
    "internal-classifier": {
      "OpenAI": { "BaseUrl": "https://classifier.example" }
    }
  }
}
```

- `Safeguards:Enabled` defaults to `false` and backends default to `Disabled`. Set `Backends:<name>:SafeguardsMode` to `Passthrough` for native Anthropic Messages routes whose upstream produces its own verdicts. This mode forwards `anthropic-beta` and `safeguards` together and preserves the provider's verdicts and tool IDs. The backend must have translation disabled.
- `Safeguards:ProxyServer` optionally names a configured SOCKS5 proxy for the classifier. `Safeguards:TimeoutSeconds` allows 1 through 30 seconds. A missing or invalid verdict returns `unavailable`. In Claude Code headless runs this can deny the tool action. Pure text replies return an available review with an empty tool list and skip the classifier.
- In `Gateway` mode, users with a gateway-issued key can trigger the classifier. `Safeguards:AllowByok=true` also lets BYOK sessions use that deployment at the gateway's expense. The BYOK key authenticates the main model request. The classifier uses its own gateway-managed backend credential.
- The classifier receives pending tool arguments, permission context and trimmed conversation history. The first 500 characters of each included tool result can reach the classifier, including sensitive values. Choose a classifier deployment approved for the same data as the main model. Its calls are recorded separately by Usage Analytics when enabled.

Deploy with the feature disabled, enable one test backend, then start a new Auto Mode session and verify `/status` after the first tool call. Check an allowed tool, a refused tool and an unavailable verdict in both interactive mode and `claude -p`. To roll back, set the backend mode to `Disabled` and restart. Once Claude Code's fallback is retired, disabling server review can result in manual approvals or tool denials. The legacy `Classifier:Target` setting controls separate classifier requests from older clients. [Claude Code verification guide](https://code.claude.com/docs/en/llm-gateway-protocol.md#debug-auto-mode-checks)

## Server keys

Enable `GatewayKeys:Enabled` to issue and revoke downstream keys through the admin API. EF Core 9 / SQLite persists only key digests and metadata, including the last successful authentication time/IP. Provider keys come from `Backends:{name}:ApiKey` (for example Jenkins-injected `Backends__openrouter__ApiKey`); admin overrides stay in memory and reset on restart.

The default remains BYOK with no database access when usage analytics is also disabled. Enabling gateway keys also requires credentials for the local `/v1/models` catalog. All valid gateway keys can use all configured model routes; per-key access rules and quotas are not implemented.

See [server key deployment and admin API](docs/admin-server-keys.md) for SQLite volume permissions, startup migrations, key management, trusted httpd forwarding, backup and recovery. The backend now depends on EF Core and its SQLite provider.

## Usage analytics

Usage analytics is off by default. Set `UsageAnalytics__Enabled=true` to collect new observations and `UsageAnalytics__RetentionDays` to a positive number of days (default `90`). This does not enable Gateway Keys or require provider keys for BYOK. Analytics and Gateway Keys share the file-backed `ConnectionStrings__GatewayKeys` database; when both features are off, startup does not open it.

For containers, point `ConnectionStrings__GatewayKeys` at `Data Source=/data/gateway-keys.db` and mount `/data` as a persistent directory writable by the gateway's runtime user. Mount the directory, not just the file, so SQLite can write its auxiliary files. Before upgrading, stop the gateway and back up the database and accompanying SQLite files together; do not copy only the live `.db` while it is in use. Startup applies the SQLite migrations automatically when either feature is enabled. See [migration recovery and backup instructions](docs/admin-server-keys.md#migrations-backup-and-recovery). There is no backfill. Expired observations are excluded immediately from queries, even before startup/hourly cleanup deletes them.

Analytics counts one attempt per forwarded Chat Completions, Responses, or Messages request, including failed or canceled attempts, but not each internal retry, local rejection, discovery request, or token-count request. It reads input/output token counts from upstream JSON or SSE, including when a response is translated. Cached input is included without double-counting. Missing counts are not estimated; zero is a known count. Recording is best effort: a full queue, unavailable database, or abrupt shutdown can lose observations without delaying inference for a database write. Analytics stores no credentials, request or response bodies, or client IPs. Gateway key IDs remain distinct after key deletion; all BYOK requests share a group.

### Admin usage API

```sh
curl -G 'http://localhost:4000/admin/usage' \
  -H "x-admin-key: $GATEWAY_ADMIN_KEY" \
  --data-urlencode 'from=2026-12-20T00:00:00Z' \
  --data-urlencode 'to=2026-12-21T00:00:00Z' \
  --data-urlencode 'groupBy=alias'
```

Both timestamps are required and must be UTC ISO-8601 with `Z` or `+00:00` (URL-encode the `+`), at most three fractional digits, and a positive range of at most 366 days. `from` is inclusive and `to` is exclusive. Optional query parameters are `groupBy=alias|key|provider|model` (default `alias`), `provider` (a case-insensitive configured backend name), and `page` (positive, default `1`).

- `from` and `to` echo the requested UTC boundaries. `summary` and `trend` cover the filtered range subject to retention; `trend` contains one row per intersecting UTC date, including zero-request dates. `providers` lists retained provider choices in the interval before applying the provider filter.
- `summary`, each `trend` entry and each breakdown `rows` entry report `requests`, `inputTokens`, `outputTokens`, `totalTokens`, and `tokenReportedRequests`. The coverage count includes any attempt with at least one known count. Each token subtotal is `null` when entirely unknown; `totalTokens` sums known input/output and is `null` when both are unknown.
- Breakdown rows include `id` and `label`. Alias matching is case-sensitive and `targets` lists distinct upstream `{provider, model}` pairs; a target's `model` may be `null`. Key IDs are GUIDs or `byok`. Model IDs encode `[normalizedProvider, model]` as JSON (provider casing does not affect the ID), and model rows include `provider` for display; missing aliases or models have a `null` ID. Aliases rank by requests; other groups rank by observed total tokens, unknown last. Ties are stable. `page`, `pageSize` (100), and `totalGroups` paginate only `rows`.
- This endpoint uses the existing Admin key and returns `Cache-Control: no-store` after successful auth. Missing or incorrect Admin credentials yield `401`; an unconfigured Admin API returns `404`. Authenticated requests with analytics disabled return `404` with `code: "usage_analytics_disabled"`; malformed queries return `400`. For cross-origin browser clients, explicitly add their origins to `Cors:AllowedOrigins` (for example `Cors__AllowedOrigins__0=https://dashboard.example`). CORS is not a substitute for Admin authentication.

## Model mapping

| Client sends | Upstream (OpenRouter) |
|---|---|
| `claude-haiku-4-20250514` | `deepseek/deepseek-v4-flash` |
| `claude-haiku-*` | `deepseek/deepseek-v4-flash` |
| `claude-sonnet-4-20250514` | `deepseek/deepseek-v4-pro` |
| `claude-opus-4-20250514` | `deepseek/deepseek-v4-pro` |
| `claude-*` (catch-all) | `deepseek/deepseek-v4-pro` |

Rules are prefix-matched in order — the `claude-haiku` rule must come before the `claude` catch-all. Mappings are defined in `appsettings.json` and can be customized without code changes, or changed at runtime via the [admin API](#runtime-model-mapping-admin-api) without restarting the gateway.

## Quick start

### Prerequisites

- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (for local dev)
- An [OpenRouter API key](https://openrouter.ai/keys)

### Run locally

```bash
# Clone
git clone https://github.com/Shepherd0619/ai-gateway.git
cd ai-gateway

# Run (listens on http://0.0.0.0:4000)
dotnet run

# Or with a custom upstream
Upstream__BaseUrl=https://openrouter.ai/api dotnet run
```

### Docker

```bash
docker build -t ai-gateway .
docker run -p 4000:4000 ai-gateway
```

Pre-built images are published to [GitHub Container Registry](https://github.com/Shepherd0619/ai-gateway/pkgs/container/ai-gateway).

### Verify

```bash
# Model discovery is disabled by default and GET /v1/models is passed through upstream.
# To serve the configured local catalog, first set ModelDiscovery:Enabled=true or use the admin API.

# 1. Model discovery
curl http://localhost:4000/v1/models -H "x-api-key: sk-or-v1-YOUR_KEY"

# 2. Send a chat request
curl http://localhost:4000/v1/messages \
  -H "x-api-key: sk-or-v1-YOUR_KEY" \
  -H "anthropic-version: 2023-06-01" \
  -H "content-type: application/json" \
  -d '{"model":"claude-sonnet-4-20250514","max_tokens":50,"messages":[{"role":"user","content":"Hello"}]}'

# 3. Point your AI tool at the proxy
export ANTHROPIC_BASE_URL=http://localhost:4000
export ANTHROPIC_AUTH_TOKEN=sk-or-v1-YOUR_KEY
```

## Backend protocol translation

Enable translation independently on each named backend:

```json
{
  "Backends": {
    "openrouter": {
      "BaseUrl": "https://openrouter.ai/api",
      "TranslateAnthropicToOpenAI": true,
      "ReasoningFormat": "OpenRouter"
    },
    "openai": {
      "BaseUrl": "https://api.openai.com",
      "TranslateAnthropicToOpenAI": true,
      "OpenAIProtocol": "Responses"
    },
    "native-anthropic": {
      "BaseUrl": "https://example.com",
      "TranslateAnthropicToOpenAI": false
    }
  }
}
```

The flag defaults to `false` when omitted. The committed OpenRouter configuration sets it to `true`. Set `Backends__openrouter__TranslateAnthropicToOpenAI=false` to restore the existing Anthropic route; backend configuration changes require a restart. Model mappings and classifier routing still select the model/backend/SOCKS proxy first, then the selected backend's flag determines translation. The effective provider credential and client identity headers are forwarded; gateway keys are validated locally.

`OpenAIProtocol` selects the upstream endpoint for translated Anthropic Messages: `ChatCompletions` (default) uses `POST <OpenAI.BaseUrl>/v1/chat/completions`; `Responses` uses `POST <OpenAI.BaseUrl>/v1/responses`. Both preserve the query string. For official OpenAI models using reasoning with function tools, use `Responses`: some models reject this combination in Chat Completions. Configure endpoint URLs as path prefixes before the forwarded `/v1/...` path (for example, `https://openrouter.ai/api` or `https://api.openai.com`). Returned messages restore the client's original model name without replacing model-like text inside generated content. Model discovery behavior is unchanged.

A logical backend can configure separate OpenAI-compatible and Anthropic-compatible endpoint URLs. Model mapping still selects the backend once; the gateway picks the endpoint from the final upstream protocol. Native `/v1/messages` requests use `Anthropic.BaseUrl`; OpenAI routes use `OpenAI.BaseUrl`; enabling `TranslateAnthropicToOpenAI` sends Anthropic Messages to the OpenAI endpoint. For example, the same `aliyun` backend can serve both client protocols:

Protocol detection treats `/v1/messages` and its subpaths, plus legacy `/v1/complete`, as Anthropic. `/v1/models` uses the presence of `anthropic-version` to select a format. Other routes default to OpenAI-compatible passthrough.

```json
{
  "Backends": {
    "aliyun": {
      "OpenAI": {
        "BaseUrl": "https://dashscope.aliyuncs.com/compatible-mode"
      },
      "Anthropic": {
        "BaseUrl": "https://dashscope.aliyuncs.com/apps/anthropic"
      }
    }
  },
  "ModelMapping": {
    "Rules": [
      { "Prefix": "qwen", "Target": "qwen-plus", "Backend": "aliyun" }
    ]
  }
}
```

The provider key remains on the backend (`Backends__aliyun__ApiKey`). Root-level `BaseUrl` remains supported as a compatibility fallback for either protocol; an explicit nested endpoint takes precedence. If a request needs an endpoint that is not configured and no legacy `BaseUrl` is available, the gateway returns 503. Health checks probe each distinct configured endpoint.

Supported translation includes system prompts, text, base64/URL images, function tool schemas, tool choice, parallel tool calls, tool results (including image results, carried in a following user message), and token limits. Chat Completions also supports stop sequences and sampling settings (`temperature`, `top_p`). Responses emulates `stop_sequences` locally on answer text (including matches across SSE deltas), excludes the matched delimiter and later content, and returns Anthropic `stop_reason: "stop_sequence"` with the matched string. Thinking and function arguments are not searched. This supports classifier requests carrying stop sequences. Since Responses has no native stop parameter, the gateway still consumes the upstream response through completion for usage and error reporting; upstream generation, latency and billed tokens are not reduced by this local truncation. Sampling settings are omitted when explicit reasoning is enabled. Streaming remains incremental and emits Anthropic message/content-block events with final upstream usage. Prompt cache hits are separated from uncached input tokens. Upstream HTTP errors retain their status and use Anthropic error envelopes; malformed responses return 502, and broken streams emit an SSE error instead of a successful message stop.

For `ChatCompletions`, thinking controls are translated according to the selected backend's `ReasoningFormat` (`OpenAI` by default; the committed OpenRouter backend uses `OpenRouter`). This setting also selects the output limit parameter: Anthropic `max_tokens` becomes `max_completion_tokens` for `OpenAI` and remains `max_tokens` for `OpenRouter`. It only affects translated Messages requests and requires a restart. It is independent of the backend name and URL:

| Anthropic control | `OpenAI` | `OpenRouter` |
|---|---|---|
| `thinking: {"type":"enabled","budget_tokens":4096}` | `reasoning_effort: "medium"` (approximate) | `reasoning: {"enabled":true,"max_tokens":4096}` |
| `thinking: {"type":"adaptive"}` | `reasoning_effort: "high"` | `reasoning: {"enabled":true,"effort":"high"}` |
| `thinking: {"type":"disabled"}` | `reasoning_effort: "none"` | `reasoning: {"enabled":false}` |
| `output_config.effort` | `reasoning_effort` | `reasoning.effort` with `enabled: true` |

Supported explicit effort values are `low`, `medium`, `high`, `xhigh`, and `max`; they are forwarded unchanged. Explicit effort takes precedence over the numeric budget; `thinking.type: disabled` takes precedence over effort. With neither control present, no reasoning setting is sent. Enabled thinking requires a positive integer budget; malformed thinking/effort values return 400. For `OpenAI`, budgets up to 1,024 map to `low`, up to 8,192 to `medium`, and larger budgets to `high`. These thresholds and adaptive's `high` default are gateway policy, not exact equivalents of Anthropic's token allocation or adaptive behavior. OpenRouter receives either a budget or an effort, never both. See the [OpenRouter reasoning documentation](https://openrouter.ai/docs/guides/best-practices/reasoning-tokens) and [OpenAI Chat Completions reference](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create) for upstream semantics. The target model must support the requested controls/effort levels; the gateway does not clamp them per model, guarantee that reasoning can be disabled, or synthesize thinking text when the upstream does not expose it. Total output limits are unchanged and must leave room for both reasoning and the answer.

`Responses` always uses OpenAI semantics, independent of `ReasoningFormat`: the same budget/effort mapping above becomes `reasoning.effort`, and `max_tokens` becomes `max_output_tokens`. Explicit non-`none` effort also requests `reasoning.summary: "auto"`. Requests use `store: false` and request `reasoning.encrypted_content`. Reasoning summaries appear as thinking blocks; each block's opaque `gateway.responses.v1:` signature carries the original reasoning item, including encrypted content, for replay before the next assistant tool calls. This also works with SSE. These signatures transport OpenAI state; they are not Anthropic cryptographic signatures. Existing plaintext thinking history and native Anthropic signatures are omitted on this path. See [OpenAI reasoning state guidance](https://developers.openai.com/api/docs/guides/reasoning). Summary availability and supported effort levels depend on the model and account.

Compatibility limits: Anthropic server tools (including native web search), document blocks, and other unsupported content blocks return 400. `/v1/messages/count_tokens` and other Messages sub-endpoints return 501 on translation backends; no token count is fabricated. Cache-control hints, native Anthropic thinking signatures/display options, metadata, `output_config` fields other than `effort`, and other Anthropic-only top-level options are omitted. In Chat Completions, text reasoning returned as `reasoning_content`/`reasoning` is represented as thinking blocks with empty signatures; assistant thinking history is forwarded as `reasoning_content`. Opaque redacted thinking is omitted on both paths. Anthropic signature verification and server-side features are not emulated. Actual model capabilities and usage reporting depend on the selected upstream.

For client compatibility, translated requests also accept text-only `role: "system"` entries inside `messages`, in addition to the Anthropic top-level `system` field. Inline system entries retain their position and role in the upstream conversation; string content and arrays of text blocks are supported. Native passthrough requests are unchanged.

Claude Code's client-executed MCP tool search is supported: tools marked `defer_loading: true` are omitted until referenced by `tool_reference` blocks in tool results or selected by a named `tool_choice`. Tool references become text in upstream tool replies, with the matching full schemas added to `tools`; call IDs and client-side execution are preserved. The client supplies the catalog on every request, so the gateway keeps no cross-session tool registry. References in retained history keep those schemas active. Responses uses `function_call`/`function_call_output` items and sets function schemas to `strict: false` to preserve optional parameters. This does not emulate Anthropic server-executed tool search or OpenAI hosted tool search.

The `OpenAI` Chat Completions dialect and the Responses translator currently accept at most 128 active tools. If upfront tools plus referenced tools exceed that count, the gateway returns an actionable 400 without truncation. This limit is not imposed on the `OpenRouter` dialect, whose upstream may have its own limits. For a large MCP catalog, start a new Claude Code session with `ENABLE_TOOL_SEARCH=true`; `CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS` can disable deferral, and a previous tool-search rejection may have caused the current conversation to fall back to upfront loading. Disable unused MCP servers or compact/start a new conversation if too many referenced tools accumulate. See [Claude Code MCP tool search](https://code.claude.com/docs/en/mcp#scale-with-mcp-tool-search) and its [gateway protocol](https://code.claude.com/docs/en/llm-gateway-protocol#retry-without-tool-search).

## Configuration

All settings live in `appsettings.json`. `ModelDiscovery` is disabled by default and can expose the same catalog in two formats: OpenAI-compatible unless the inbound request has `anthropic-version`, in which case Anthropic model-list JSON is returned. A listed model does not implicitly create a model mapping; configure `ModelMapping` separately for routing.

| Section | Key | Default | Description |
|---|---|---|---|
| `ModelMapping` | `Rules` | — | Array of `{ "Prefix", "Target", "Backend", "ProxyServers" }` objects for model routing, rewriting, and ordered proxy failover |
| `ModelDiscovery` | `Enabled` | `false` | Serve the configured model catalog locally at `GET /v1/models`; disabled requests continue to the upstream |
| `ModelDiscovery` | `Models` | `[]` | Shared catalog entries with required `Id` and optional `DisplayName`, `CreatedAt` (ISO 8601), and `OwnedBy` |
| `Backends` | `<name>.OpenAI.BaseUrl` | — | OpenAI-compatible endpoint for that backend; used for OpenAI routes and translated Anthropic Messages |
| `Backends` | `<name>.Anthropic.BaseUrl` | — | Native Anthropic-compatible endpoint for that backend |
| `Backends` | `<name>.BaseUrl` | `openrouter` / `https://openrouter.ai/api` | Legacy URL fallback used when the matching nested protocol endpoint is not configured |
| `Backends` | `<name>.ApiKey` | unset | Provider key for gateway-authenticated traffic; optional memory-only admin override |
| `GatewayKeys` | `Enabled` | `false` | Enable SQLite-backed gateway key issuance and authentication |
| `UsageAnalytics` | `Enabled` | `false` | Enable best-effort usage recording and the Admin usage API |
| `UsageAnalytics` | `RetentionDays` | `90` | Retain/query observations for this many days |
| `ConnectionStrings` | `GatewayKeys` | `Data Source=gateway-keys.db` | Shared file-backed SQLite database; use a writable persistent directory in Docker |
| `ForwardedHeaders` | `Enabled`, `KnownProxies` | `false`, `[]` | Accept one normalized X-Forwarded-For hop only from explicitly trusted immediate proxies |
| `Backends` | `<name>.TranslateAnthropicToOpenAI` | `false` (committed `openrouter`: `true`) | Translate Anthropic Messages for this backend |
| `Backends` | `<name>.OpenAIProtocol` | `ChatCompletions` (committed `openai`: `Responses`) | Upstream endpoint for Anthropic-to-OpenAI translation; Responses supports OpenAI reasoning with function tools |
| `Backends` | `<name>.ReasoningFormat` | `OpenAI` (committed `openrouter`: `OpenRouter`) | Chat Completions reasoning and output limit dialect; Responses always uses OpenAI semantics |
| `Upstream` | `BaseUrl` | `https://openrouter.ai/api` | Legacy fallback used when `Backends.openrouter` is not configured |
| `Classifier` | `Target`, `Backend`, `ProxyServers` | — | Dedicated route for auto-mode classifier requests with ordered proxy failover; empty `Target` disables it |
| `Admin` | `ApiKey` | — | API key protecting the admin API (unset disables it) |
| `Admin` | `RuntimeConfigPath` | `mappings-runtime.json` | Where runtime mapping overrides are persisted; classifier and model discovery overrides are stored beside it as `classifier-runtime.json` and `model-discovery-runtime.json`, and backend translations as `backend-translations-runtime.json` (or `backend-translations-runtime-overrides.json` if that basename would collide with this configured path) |

### Model matching

Rules match case insensitively in their effective order. A `Prefix` without `*` matches the start of the model name. With `*`, the whole model name must match. Each `*` matches zero or more characters, and other characters such as `.` are literal.

```json
"ModelMapping": {
  "Rules": [
    { "Prefix": "gpt-5.*-luna", "Target": "provider/model-for-5" },
    { "Prefix": "gpt-*-luna", "Target": "provider/model" }
  ]
}
```

Put specific rules before broader ones. Use `openai/gpt-*-luna` when the request model name includes `openai/`. A bare `*` matches every model name, including targets from earlier rewrites. Put it last in the effective list. To preserve targets in that case, use a rule with no `Target` for their prefix before the catch-all, or give the catch-all itself no `Target` if it only selects routing options.

### Mapping proxy failover

A mapping rule can list SOCKS5 proxies in priority order. The first proxy is the preferred route; later entries are attempted only when connecting through the current proxy fails or times out. Any upstream HTTP response, including an error status, ends the attempt sequence. An empty array clears an inherited proxy route and uses a direct connection.

```json
{
  "ProxyServers": {
    "us-exit": { "Address": "socks5://us-proxy.example:1080" },
    "eu-exit": { "Address": "socks5://eu-proxy.example:1080" }
  },
  "ModelMapping": {
    "Rules": [
      { "Prefix": "google/", "ProxyServers": ["us-exit", "eu-exit"] }
    ]
  }
}
```

The legacy scalar `ProxyServer` is accepted when reading existing mapping and classifier configuration and runtime files. Admin responses and newly persisted runtime data use the canonical `ProxyServers` array.

The admin UI harden/export action includes both `ModelMapping` and the standalone `Classifier` route. Classifier routing is not evaluated through `ModelMapping` at runtime.

The classifier admin endpoints are `GET/PUT/DELETE /admin/classifier`. An empty `Target` disables the classifier-specific route and returns matching requests to ordinary model mapping.

### Classifier configuration breaking change

Classifier routing uses the same ordered proxy list as model mappings. Its first proxy is preferred; connection exceptions and timeouts advance to the next entry, while HTTP responses end the attempt sequence. Classifier routing continues to use its dedicated route settings:

```json
"Classifier": {
  "Target": "deepseek/deepseek-v4-flash",
  "Backend": "openrouter",
  "ProxyServers": ["us-exit", "eu-exit"]
}
```

`Classifier:TargetModel` is no longer supported. Classifier runtime overrides in `classifier-runtime.json` and `PUT /admin/classifier` use `Target`, `Backend`, and `ProxyServers`; existing `TargetModel` values must be migrated manually.


## Runtime model mapping (admin API)
| `Kestrel` | `Endpoints.Http.Url` | `http://0.0.0.0:4000` | Listen address and port |

All settings can also be overridden with environment variables (e.g. `Upstream__BaseUrl`).

### Custom model mapping example

```json
{
  "ModelMapping": {
    "Rules": [
      { "Prefix": "claude-haiku",  "Target": "openai/gpt-4o-mini" },
      { "Prefix": "claude-sonnet", "Target": "openai/gpt-4o" },
      { "Prefix": "claude",        "Target": "deepseek/deepseek-v4-pro" }
    ]
  }
}
```

## Runtime model mapping (admin API)

Model mappings can be changed at runtime without restarting the gateway. Changes take effect immediately and persist to `mappings-runtime.json`, which survives container redeploys when mounted as a volume.

Enable the admin API by setting an API key:

```json
{
  "Admin": {
    "ApiKey": "sk-admin-your-secret",
    "RuntimeConfigPath": "mappings-runtime.json"
  }
}
```

Or via environment variable `Admin__ApiKey`. When no key is set, the admin API is disabled and returns `404`.

All admin endpoints require the `x-admin-key` header:

| Method | Path | Description |
|---|---|---|
| `GET` | `/admin/mappings` | List all effective rules (merged view) |
| `GET` | `/admin/mappings/{prefix}` | Get a single rule |
| `PUT` | `/admin/mappings` | Replace all runtime rules |
| `PATCH` | `/admin/mappings/{prefix}` | Upsert a single rule |
| `DELETE` | `/admin/mappings/{prefix}` | Remove a runtime override (fall back to default) |
| `GET` | `/admin/model-discovery` | Get enabled state and effective merged model catalog |
| `PUT` | `/admin/model-discovery` | Replace runtime discovery settings (`enabled` and `models`) |
| `DELETE` | `/admin/model-discovery` | Remove runtime settings and restore `ModelDiscovery` base configuration |
| `GET` | `/admin/backend-translations` | List effective translation settings for configured backends |
| `PUT` | `/admin/backend-translations/{name}` | Save all three translation fields as a runtime override for one configured backend |
| `DELETE` | `/admin/backend-translations/{name}` | Remove that backend's runtime override and restore its base settings |
| `PUT` | `/admin/backend-translations?name={name}` | Query-name fallback for names containing `/` or `%`, or exactly `.` or `..` |
| `DELETE` | `/admin/backend-translations?name={name}` | Query-name fallback for names containing `/` or `%`, or exactly `.` or `..` |

#### Runtime backend translation settings

`GET /admin/backend-translations` returns `{ "backends": [...] }`. Each backend entry includes its configured `name`, the three effective translation fields below, and `source` (`base` or `runtime`). `source` is read-only. For `PUT /admin/backend-translations/{name}`, provide all three fields; partial updates are not accepted. The path form remains supported for ordinary names; for names containing `/` or `%`, and for names exactly `.` or `..`, use the query form and URL-encode the name (for example, `PUT /admin/backend-translations?name=custom%20backend%2Fblue`):

| JSON field | Required value |
|---|---|
| `translateAnthropicToOpenAI` | Boolean (`true` or `false`) |
| `openAIProtocol` | `ChatCompletions` or `Responses` |
| `reasoningFormat` | `OpenAI` or `OpenRouter` |

Every endpoint requires the `x-admin-key` header. A successful PUT persists the runtime override and applies it to subsequent proxy requests without a gateway restart. Runtime settings are stored in `backend-translations-runtime.json` in the same directory as the file configured by `Admin:RuntimeConfigPath`; if the configured mapping path itself has that basename, translations instead use the distinct sibling `backend-translations-runtime-overrides.json`. They are reloaded after a process restart. For container redeploys, persist that directory on a writable volume. `DELETE /admin/backend-translations/{name}` removes only that backend's runtime override, restoring the configured base `Backends` values; it does not modify the base configuration. These endpoints expose backend names and translation settings only—they do not return `BaseUrl` or credentials.

```bash
# List rules
curl http://localhost:4000/admin/mappings -H "x-admin-key: sk-admin-your-secret"

# Enable model discovery with one shared catalog
curl -X PUT http://localhost:4000/admin/model-discovery \
  -H "x-admin-key: sk-admin-your-secret" \
  -H "content-type: application/json" \
  -d '{"enabled":true,"models":[{"id":"openai/gpt-4o","displayName":"GPT-4o","ownedBy":"openai"},{"id":"claude-sonnet-4-20250514","displayName":"Claude Sonnet 4","createdAt":"2025-05-14T00:00:00Z","ownedBy":"anthropic"}]}'

# Anthropic clients identify their response format with anthropic-version
curl http://localhost:4000/v1/models -H "anthropic-version: 2023-06-01" -H "x-api-key: sk-or-v1-YOUR_KEY"

# OpenAI-compatible clients omit anthropic-version; GET /v1/models defaults to OpenAI format
curl http://localhost:4000/v1/models -H "x-api-key: sk-or-v1-YOUR_KEY"

# Remove runtime override and restore appsettings.json/environment configuration
curl -X DELETE http://localhost:4000/admin/model-discovery -H "x-admin-key: sk-admin-your-secret"

# Change the `claude` catch-all to a different model
curl -X PATCH http://localhost:4000/admin/mappings/claude \
  -H "x-admin-key: sk-admin-your-secret" \
  -H "content-type: application/json" \
  -d '{"target":"openai/gpt-5","proxyServer":null}'

# Remove the override (fall back to appsettings.json default)
curl -X DELETE http://localhost:4000/admin/mappings/claude \
  -H "x-admin-key: sk-admin-your-secret"
```

**Persistence in Docker:** the runtime config path must be a writable volume mount, e.g. `Admin__RuntimeConfigPath=/data/mappings-runtime.json` with `-v ./data:/data`. The distroless container's `/app` directory is not guaranteed writable.

## Health check

```
GET /health → {
  "status": "healthy",
  "backends": {
    "openrouter": {
      "status": "healthy",
      "upstream": "https://openrouter.ai/api",
      "latency_ms": 42,
      "error": null
    },
    "lmstudio": {
      "status": "healthy",
      "upstream": "http://127.0.0.1:1234",
      "latency_ms": 3,
      "error": null
    }
  }
}
```

Checks every distinct configured endpoint concurrently with a 5-second timeout per endpoint. Any HTTP response indicates that the endpoint is reachable, regardless of its status code; only connection failures and timeouts are marked unhealthy. Legacy backends with one shared URL are checked once; dual-endpoint backends report separate `<name>:OpenAI` and `<name>:Anthropic` entries. Returns `503` if any endpoint is unreachable, while still including every result. This checks network reachability only, not API compatibility, credentials, model access, or inference availability.

## Project structure

```
ai-gateway/
├── Program.cs                      # App entry point, DI, middleware pipeline
├── Proxy/
│   ├── ProxyHandler.cs             # Core proxy logic: auth, classifier detection, model rewrite, forwarding
│   ├── ModelMapper.cs              # Prefix-based model name mapping
│   └── ClassifierDetector.cs       # Detects auto-mode classifier requests by system-prompt signature
├── Admin/
│   └── AdminEndpoints.cs           # /admin/mappings CRUD + x-admin-key auth
├── Configuration/
│   ├── MappingRule.cs              # Record: Prefix → Target
│   ├── ModelMappingOptions.cs      # Record: list of MappingRules
│   ├── AdminOptions.cs             # Record: admin API key + runtime config path
│   ├── RuntimeMappingStore.cs      # Merged base + runtime rules, file persistence
│   ├── ModelDiscoveryOptions.cs    # Optional discovery configuration and catalog entries
│   └── RuntimeModelDiscoveryStore.cs # Base + runtime model catalog merge and persistence
├── Discovery/
│   └── ModelDiscoveryEndpoints.cs  # Optional OpenAI/Anthropic GET /v1/models responses
├── Health/
│   └── HealthEndpoints.cs          # GET /health — upstream connectivity check
├── appsettings.json                # Runtime configuration
├── Dockerfile                      # Multi-stage build (SDK → chiseled runtime)
└── ai-gateway.csproj               # .NET 9 Minimal API, EF Core SQLite
```

## Tech stack

| Layer | Choice |
|---|---|
| Runtime | .NET 9 Minimal API |
| Container | `mcr.microsoft.com/dotnet/runtime-deps:9.0-noble-chiseled` |
| Dependencies | EF Core 9.x and SQLite provider; EF Design for migrations |
| Docker image | ~35 MB compressed |
| Memory (idle) | ~50-80 MB |

## Limitations

- **BYOK remains enabled.** Gateway keys authenticate locally when enabled, while BYOK credentials are validated upstream. Deploy on a trusted network or behind your existing access controls.
- **OpenRouter-specific.** The proxy assumes an Anthropic-skin compatible upstream. It may work with other providers that speak the same format but hasn't been tested.
- **Prompt injection protection.** OpenRouter's prompt injection guard may block classifier requests as false positives. If auto-mode fails with a `403` and `"prompt injection patterns detected"`, disable this protection in your [OpenRouter account settings](https://openrouter.ai/settings) under "Prompt Security".

## License

BSD 3-Clause.
