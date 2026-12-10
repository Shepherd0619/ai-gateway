# Model Mapping Glob Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Map versioned OpenAI model names to fixed targets using `*` in `Prefix`.

**Architecture:** Keep matching in `ModelMapper` and the existing ordered runtime store. Match literal segments with ordinal case-insensitive span comparisons.

**Tech Stack:** .NET 9 and xUnit.

**Spec:** `docs/superpowers/specs/2026-12-10-model-mapping-glob-design.md`

## Constraints and checks

Preserve the rule schema, ordinary prefix matching, order and chained mappings. Cover empty wildcard matches, adjacent stars, literal punctuation, full-name boundaries and catch-all order. Verify outgoing OpenAI request model and backend with a fake upstream.

- [x] Add regression cases in `Tests/ModelMapperTests.cs` and `Tests/TranslationRoutingTests.cs`. Run `dotnet test Tests/AiGateway.Tests.csproj --filter 'FullyQualifiedName~Glob'` and confirm the new matches fail before implementation.
- [x] Implement the matcher in `Proxy/ModelMapper.cs`. Document syntax, ordering and the bare `*` catch-all in `README.md` and the design.
- [x] Run `dotnet test Tests/AiGateway.Tests.csproj` and `git diff --check`.
