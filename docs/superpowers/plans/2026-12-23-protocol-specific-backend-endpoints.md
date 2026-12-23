# Protocol-Specific Backend Endpoints Implementation Plan

**Goal:** Allow a single logical backend/provider to use separate OpenAI-compatible and Anthropic-compatible upstream URLs.

**Architecture:** Keep model mapping, credentials, and translation settings keyed by logical backend. Add nested optional endpoint configs. Resolve the effective outbound API protocol after translation and use that protocol's URL. Preserve `BaseUrl` as a fallback for both endpoints and retain legacy `Upstream:BaseUrl` normalization.

**Tech Stack:** .NET 9 and xUnit.

**Spec:** `docs/superpowers/specs/2026-12-23-protocol-specific-backend-endpoints-design.md`

## Tasks

- [x] Add failing tests for endpoint selection, legacy fallback, missing endpoint, and health checks; run the focused tests and confirm the new cases fail.
- [x] Implement endpoint configuration and normalization, outbound protocol selection, route building, and health checks.
- [x] Update README and architecture notes with the new config, selection rules, and legacy behavior.
- [x] Run focused and full tests, then `git diff --check`.
- [x] Narrow protocol classification to supported Anthropic routes, header-disambiguated `/v1/models`, and OpenAI-compatible default routing.
