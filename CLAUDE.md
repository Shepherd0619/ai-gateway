# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```bash
# Run locally (listens on http://0.0.0.0:4000)
dotnet run

# Override the legacy/default backend via an environment variable
Upstream__BaseUrl=https://openrouter.ai/api dotnet run

# Run the full test project
dotnet test Tests/AiGateway.Tests.csproj

# Run one test class or test method
dotnet test Tests/AiGateway.Tests.csproj --filter FullyQualifiedName~HealthEndpointsTests
dotnet test Tests/AiGateway.Tests.csproj --filter FullyQualifiedName~HealthEndpointsTests.CheckBackends_ReturnsHealthyForEveryBackend

# Build & publish (Release)
dotnet publish -c Release -o out

# Docker build & run
docker build -t ai-gateway .
docker run -p 4000:4000 ai-gateway

# Verify (model discovery + chat request)
curl http://localhost:4000/v1/models -H "x-api-key: sk-or-v1-YOUR_KEY"
curl http://localhost:4000/v1/messages \
  -H "x-api-key: sk-or-v1-YOUR_KEY" \
  -H "anthropic-version: 2023-06-01" \
  -H "content-type: application/json" \
  -d '{"model":"claude-sonnet-4-20250514","max_tokens":50,"messages":[{"role":"user","content":"Hello"}]}'

# Streaming request (SSE)
curl -N http://localhost:4000/v1/messages \
  -H "x-api-key: sk-or-v1-YOUR_KEY" \
  -H "anthropic-version: 2023-06-01" \
  -H "content-type: application/json" \
  -d '{"model":"claude-haiku-4-20250514","max_tokens":50,"messages":[{"role":"user","content":"Hello"}],"stream":true}'
```

Tests live in `Tests/AiGateway.Tests.csproj` and use xUnit. The main project excludes `Tests/**/*.cs`, so run the test project explicitly.

## Architecture

This is a lightweight reverse proxy that can optionally serve a configurable model catalog in OpenAI-compatible or Anthropic format, and rewrites model names so tools locked to the Anthropic API can use non-Anthropic models via OpenRouter. It is a .NET 9 Minimal API with **zero third-party dependencies**.

### Request flow

1. **Model discovery** — `GET /v1/models` (`Discovery/ModelDiscoveryEndpoints.cs`) serves the configured shared catalog when `ModelDiscovery:Enabled` is true (OpenAI-compatible format by default, Anthropic format when `anthropic-version` is present). It is disabled by default; disabled requests are delegated to the existing proxy and forwarded upstream.
2. **Proxy** — `POST /v1/{**catchAll}` (`Proxy/ProxyHandler.cs`) does the core work:
   - Extracts API key from `x-api-key` (desktop) or `Authorization: Bearer` (CLI) → returns 401 if missing
   - Reads the request body as raw UTF-8 bytes and parses it once with `JsonDocument` (zero-copy over the bytes); detects the client's `"stream": true/false` preference from the top-level `stream` field
   - **Classifier detection** examines the `system` array for auto-mode classifier signatures and routes matching requests to the standalone `Classifier` route instead of the main model mapping
   - **Model rewriting** maps `model` field via `ModelMapper` (prefix-based, first-match-wins)
   - Re-serializes the body only when it actually changed (model rewrite / classifier strip), streaming it through `Utf8JsonWriter` and copying untouched fields verbatim via `JsonElement.WriteTo`. Unchanged bodies are forwarded byte-for-byte.
   - **Non-streaming** (default or `stream: false`): reads full upstream response as bytes, rewrites model name back in the JSON body, sends as single response
   - **Streaming** (`stream: true`): passes `stream: true` through to upstream, streams SSE response line-by-line, rewrites model name in `data:` lines, flushes after each blank-line SSE event boundary
   - Selects a named backend from the matched route (`Backends` plus optional legacy `Upstream:BaseUrl` fallback), then chooses the backend's endpoint based on the final upstream protocol after translation. Messages routes and legacy `/v1/complete` use Anthropic; `/v1/models` uses `anthropic-version`; other routes default to OpenAI.
   - Forwards with `Authorization: Bearer`; native Anthropic requests also receive `anthropic-version`
   - Uses `backend-{name}` clients for direct routes and `backend-{name}-proxy-{proxy}` clients for SOCKS5 routes
   - Log messages include a `[classifier]` role tag for classifier-routed requests

   The request/response bodies are held as bytes (not a `string` → `JsonNode` DOM → re-serialized `string`), so a large body is buffered ~2× instead of ~5–6× — this avoids `OutOfMemoryException` under tight container memory limits.

### SSE streaming (`Proxy/ProxyHandler.cs` → `StreamSseResponse`)

- Detects client streaming preference from request body before any mutation
- Uses `HttpCompletionOption.ResponseHeadersRead` for streaming (reads as stream), `ResponseContentRead` for non-streaming
- Upstream non-2xx responses bypass streaming — errors are read as full JSON and returned normally
- Model name rewriting in SSE uses simple string replacement on `data:` lines only (`upstreamModel → originalModel`), guarded by `doRewrite` null-check
- Sets `Content-Type: text/event-stream`, `Cache-Control: no-cache, no-store`, `Connection: keep-alive`

### Classifier detection (`Proxy/ProxyHandler.cs` + `Proxy/ClassifierDetector.cs`)

Claude Code auto-mode sends lightweight security-classifier requests before executing tool calls. These requests share the main model by default, so when the main model is slow or unavailable, auto-mode breaks. The proxy detects classifier requests by matching two system-prompt signatures:

- A system block starting with `x-anthropic-billing-header:`
- A system block starting with `You are a security monitor`

Both must be present in the `system` array. When detected, the request is routed to `Classifier:Target` (with its optional `Backend` and `ProxyServer`) instead of the main model mapping. The Anthropic-internal `x-anthropic-billing-header` block is stripped before forwarding. Remove or empty `Classifier:Target` to disable.

### Backend configuration and model mapping (`Configuration/BackendConfiguration.cs`, `Proxy/ModelMapper.cs`)

`Backends` is a case-insensitive dictionary of logical providers. Each backend may configure nested `OpenAI.BaseUrl` and `Anthropic.BaseUrl` endpoints; legacy `BaseUrl` remains a fallback for either. Rules are prefix-based and first-match-wins; a rule may select `Backend` and `ProxyServer` independently. Rules without `Backend` use `openrouter`. The `claude-haiku` rule must appear before the `claude` catch-all. No regex — just `string.StartsWith`.

Startup normalizes legacy `Upstream:BaseUrl` into the `openrouter` backend when needed and rejects backends without any URL or rules that reference an undefined backend or SOCKS proxy. `ModelMapper.Map()` returns the rewritten model plus effective backend and proxy; after any Anthropic-to-OpenAI translation, `ProxyHandler` resolves the upstream API protocol and endpoint. Native Anthropic Messages uses the Anthropic endpoint; OpenAI routes and translated Messages use the OpenAI endpoint. A missing protocol endpoint returns 503 unless legacy `BaseUrl` is configured.

Rules come from `RuntimeMappingStore` (a singleton), which merges three sources at startup — highest priority wins:

1. `appsettings.json` → `ModelMapping:Rules` — base rules (committed to git)
2. `mappings-runtime.json` — overrides persisted by the admin API
3. Environment variables (e.g. `ModelMapping__Rules__0__Target`) — docker-compose overrides

The merge is by `Prefix`: a runtime rule with the same `Prefix` as a base rule replaces it; base rules with no runtime override are kept. **Ordering is runtime-first**: the effective list is the runtime rules in array order (the admin UI reorders them via `PUT /admin/mappings`), followed by any base rules not overridden, in base order. This lets a more-specific runtime rule shadow a broader base catch-all. `ModelMapper.Map()` reads the store on every request, so changes take effect immediately with no restart.

Each rule can optionally reference a `ProxyServer` to route requests through a SOCKS5 proxy — useful when the upstream enforces geo-restrictions on certain models.

### Per-model proxy routing (`Proxy/Socks5ConnectCallback.cs` + `Configuration/ProxyServerOptions.cs`)

When OpenRouter blocks models in your region, you can route specific model prefixes through a SOCKS5 proxy. Configure named proxy servers and reference them in model rules:

```json
{
  "ProxyServers": {
    "us-exit": { "Address": "socks5://proxy-host:7890" }
  },
  "ModelMapping": {
    "Rules": [
      { "Prefix": "google/",    "ProxyServer": "us-exit" },
      { "Prefix": "anthropic/", "ProxyServer": "us-exit" }
    ]
  }
}
```

- `ProxyServers` — named proxy server definitions. Each has an `Address` in `socks5://host:port` format. No auth support.
- `ModelMapping.Rules[].ProxyServer` — optional reference to a proxy server name. Omitted/null means direct connection.
- `Target` and `ProxyServer` are independent — a rule can rewrite the model name, route through a proxy, or both.
- Use env vars or `appsettings.Development.json` for the real proxy address — don't commit internal IPs to the public repo.
- The proxy MUST be a SOCKS5 server (no auth). Mihomo/Clash `mixed-port` works.
- Proxy failures are hard errors — no fallback to direct.
- SSE streaming works transparently through the proxy.

### Admin API (`Admin/AdminEndpoints.cs` + `Configuration/RuntimeMappingStore.cs`)

Model mapping rules can be changed at runtime via a REST API under `/admin`, protected by a fixed API key in the `x-admin-key` header (`Admin:ApiKey`).

Endpoints:

- `GET /admin/mappings` — list all effective rules (merged view)
- `GET /admin/mappings/{prefix}` — get a single rule
- `PUT /admin/mappings` — replace all runtime rules
- `PATCH /admin/mappings/{prefix}` — upsert a single rule (prefix from URL takes precedence over body)
- `DELETE /admin/mappings/{prefix}` — remove a runtime override (falls back to base rule)
- `GET /admin/model-discovery` / `PUT /admin/model-discovery` / `DELETE /admin/model-discovery` — read, replace, or reset shared model discovery settings and catalog

Key behaviors:

- `RuntimeMappingStore.Save/Upsert/Delete` write to `mappings-runtime.json` (path from `Admin:RuntimeConfigPath`, default `mappings-runtime.json`), then atomically swap the in-memory merged view (`volatile IReadOnlyList<MappingRule>`). Proxy reads are lock-free.
- No API key configured (`Admin:ApiKey` null/empty) → admin API disabled, `/admin/*` returns 404 (endpoint existence not leaked).
- Invalid `ProxyServer` reference → 400 with the name of the undefined proxy server.
- Runtime overrides are git-ignored and never written back to `appsettings.json`. Mapping overrides use `mappings-runtime.json`; classifier and model discovery overrides are stored beside it as `classifier-runtime.json` and `model-discovery-runtime.json`. To "promote" a runtime change to a default, edit `appsettings.json` manually.
- Docker: set `Admin__RuntimeConfigPath` to a writable volume mount (the chiseled `/app` dir is not guaranteed writable).

### Health checkpoint (`Health/HealthEndpoints.cs`)

`GET /health` checks every distinct configured endpoint concurrently with a separate 5-second timeout per endpoint, using the same `backend-{name}` clients as proxy traffic. Any HTTP response is considered reachable regardless of status code; only timeouts and connection failures are unhealthy. It reports separate protocol endpoint entries when URLs differ; overall status is `503` if any endpoint is unreachable and `200` only when all are reachable. This is a network reachability check, not validation of API compatibility, credentials, model access, or inference availability. Unit tests are in `Tests/HealthEndpointsTests.cs`.

### CORS

A browser CORS policy is configured via `appsettings.json` → `Cors:AllowedOrigins` (array of origin strings, e.g. `["https://pivot.claude.ai"]`). Applied as middleware in `Program.cs`. Configured in `Configuration/CorsOptions.cs`.

### Key constraints

- **Both streaming (SSE) and non-streaming are supported.** Streaming is opt-in via `"stream": true` in the request body.
- **No auth on the proxy itself.** BYOK via `x-api-key` (desktop) or `Authorization: Bearer` (CLI) → forwarded as `Authorization: Bearer`. Deploy on a trusted network.
- **`InvariantGlobalization = true`** in the csproj — no culture-specific behavior.
- **Container base:** `mcr.microsoft.com/dotnet/aspnet:9.0-noble-chiseled` — distroless, no shell. ASP.NET runtime required for Kestrel.

### Configuration pattern

Uses `IOptions<T>` with records (not classes with setters). All settings overridable via env vars with the `__` separator (e.g. `Upstream__BaseUrl`).

Model mapping rules and model discovery settings are mutable at runtime via `RuntimeMappingStore` and `RuntimeModelDiscoveryStore` (singletons holding volatile snapshots, not static `IOptions` snapshots). Discovery is disabled by default via `ModelDiscovery:Enabled`; its shared catalog uses required `Id` and optional `DisplayName`, `CreatedAt` (ISO 8601), and `OwnedBy`. Runtime overrides merge first by case-insensitive model ID and persist to `model-discovery-runtime.json` beside `Admin:RuntimeConfigPath`.
