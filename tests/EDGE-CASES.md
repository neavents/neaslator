# Paranoid Edge Cases & Hardening Registry — Neaslator

All cases listed below are covered by automated tests in `Neaslator.Tests` (`ParanoidNeaslatorTests.cs` plus targeted endpoint, provider, diff, normalization, and integration suites) without making any live external LLM calls.

## 1. Authentication & Header Smuggling
- Duplicate `X-Internal-Key` headers (`[valid, smuggled]`, `[smuggled, valid]`, `[valid, valid]`) -> fail closed with `401 application/problem+json`.
- Missing, empty, wrong-length `X-Internal-Key`, or unconfigured server secret -> fail closed with `401`.
- Exempted infrastructure paths (`/`, `/health/live`, `/health/ready`, `/metrics`, `/hubs/translation`) pass without an internal key.
- Duplicate `X-Tenant-Id` or `X-Account-Role` gateway headers in `GatewayCaller.From` -> fail closed (`TenantId = null`, `IsPlatformAdmin = false`).
- Cross-tenant `MaySee` boundaries across `TranslationStatusEndpoint`, `RetryEndpoint`, and `MemoryStatsEndpoint`.

## 2. On-Demand & Retry Input Boundaries
- Invisible-only text (`\u200B`, `\uFEFF`, `\u200D`, `\u2028`, `\u2029`, `\u00AD`) normalizes to empty string -> rejected with `400 Bad Request` before hitting Garnet lock, Postgres cache, or paid LLM providers.
- NUL `\0` and disallowed C0/DEL control bytes in `Text`, `SourceLanguageCode`, `TargetLanguageCode` (`OnDemandTranslationEndpoint`) or `SourceLanguageCode`, `VenueType`, `CuisineType` (`RetryEndpoint`) -> rejected with `400 Bad Request` (preventing PostgreSQL SQLSTATE `22021` crashes), while preserving legitimate `\t` and `\n` formatting in menu text.

## 3. LLM Provider Failure & Response Hardening (`DeepSeekProvider` + `OnDemandTranslationEndpoint`)
- HTTP `200 OK` carrying HTML error pages or truncated JSON in `ReadFromJsonAsync` -> returns retryable `TranslationBatchResult` (`IsRetryable = true`) and disposes `HttpResponseMessage`, rather than throwing unhandled `JsonException`.
- JSON arrays containing `null` elements (`[null]`, `{"translations":[null]}`) -> returns retryable failure instead of `NullReferenceException`.
- Provider returning `IsSuccess = true` with empty `Translations` list -> `OnDemandTranslationEndpoint` returns `400 Bad Request` without indexing `Translations[0]`.
- Provider returning `\0` inside `TranslatedName` -> NUL bytes stripped before `StoreAsync`; blank post-strip output rejected with `400 Bad Request` without polluting cache/DB.

## 4. DiffEngine Resilience
- Duplicate IDs (`Sections`, `Items`, `SubItems`, `ModifierGroups`, `Options`) inside a historical `previousSnapshot` JSON -> indexed safely without `ArgumentException`.
- Empty, whitespace-only, or invisible-only names across menu, section, item, sub-item, and modifiers -> produce zero empty `TranslationUnit` entries, avoiding wasted paid provider calls.
