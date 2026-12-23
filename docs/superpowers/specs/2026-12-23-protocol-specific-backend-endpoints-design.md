# Provider Backends with Protocol-Specific Endpoints

A logical backend represents one provider and retains one credential, model mapping identity, and translation configuration. Providers may expose different URLs for OpenAI-compatible and Anthropic-compatible APIs, so the backend needs an endpoint for each upstream API protocol.

## Configuration

Add optional nested endpoint settings to each backend:

```json
{
  "Backends": {
    "aliyun": {
      "ApiKey": "provider-key",
      "OpenAI": {
        "BaseUrl": "https://dashscope.aliyuncs.com/compatible-mode"
      },
      "Anthropic": {
        "BaseUrl": "https://dashscope.aliyuncs.com/apps/anthropic"
      }
    }
  }
}
```

`BaseUrl` remains supported as a legacy fallback for both protocols. An explicitly configured protocol endpoint takes precedence over the legacy URL. A backend may configure one or both protocol endpoints. A request for an unconfigured endpoint returns a clear 503 rather than silently sending the request to the other protocol's endpoint.

Existing `TranslateAnthropicToOpenAI`, `OpenAIProtocol`, and `ReasoningFormat` settings remain backend-level settings. This preserves the current translation API and semantics.

## Endpoint selection

Resolve the final upstream API protocol after applying translation:

- OpenAI-compatible ingress routes use the OpenAI endpoint.
- Native Anthropic Messages routes use the Anthropic endpoint.
- Anthropic Messages requests translated by the gateway use the OpenAI endpoint.
- Anthropic Messages (`/v1/messages` and its subpaths) and legacy `/v1/complete` use the Anthropic endpoint.
- `/v1/models` is shared, so an inbound `anthropic-version` header selects Anthropic there. All other routes default to OpenAI-compatible passthrough.

Model mapping still selects the logical backend and target model. Endpoint choice is not a model-mapping concern. The selected API endpoint is combined with the effective upstream path and query string.

## Compatibility and health

- `Upstream:BaseUrl` continues to create the default `openrouter` backend if it is otherwise absent.
- Existing per-backend `BaseUrl` values continue to work for either protocol.
- Gateway keys and provider credentials remain keyed by logical backend and are shared by its endpoints.
- Health checks probe every unique configured endpoint. A legacy backend with only `BaseUrl` is checked once.
- Translation and reasoning runtime admin endpoints remain unchanged.

## Verification

Add tests for endpoint choice on OpenAI, native Anthropic, and translated Anthropic requests; legacy URL fallback; missing endpoint behavior; backend configuration normalization; and health checks against both endpoints. Run the focused tests, then the full test project and `git diff --check`.
