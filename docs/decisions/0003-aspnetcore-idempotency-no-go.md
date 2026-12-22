# ADR 0003: ASP.NET Core Idempotency-Key (P5) is a no-go for now

- **Status:** Accepted (no-go, keep gated).
- **Date:** 2026-12-22
- **Context documents:** [research memo](../research/2026-12-21-aspnetcore-idempotency.md); Leonix blueprint,
  section 15.11 and phase P5.

## Context

Phase P5 adds `Leonix.OnceGuard.AspNetCore`, an HTTP `Idempotency-Key` adapter that stores the response in the same
transaction as the business writes. The phase is gated: build it only if research shows what it adds over the existing
`IdempotencyGuard` package.

The research memo found:

- `IdempotencyGuard` 2.1.0 is MIT licensed, active, and already covers HTTP `Idempotency-Key` with PostgreSQL, SQL Server
  and Redis stores.
- `IdempotentAPI` 2.6.0 covers the same case, though it depends on Newtonsoft.Json and has had no push since 2024.
- The draft standard (`draft-ietf-httpapi-idempotency-key-header`) defines 400, 409 and 422 responses and response replay.

The one candidate advantage is atomic response storage: the endpoint writes the key, the business rows and the response
bytes in one database transaction. Existing middleware normally stores the response in a separate record.

## Decision

Do not build `Leonix.OnceGuard.AspNetCore` now. Keep the phase gated.

- OnceGuard documents point users to `IdempotencyGuard` for HTTP `Idempotency-Key`.
- The ASP.NET Core package is built only if a user asks for atomic response storage with the database transaction.
- If the gate is re-opened, write a revised ADR and a conformance suite against the draft standard before any code.
  Do not ship the package without that suite.

## Consequences

- No new package, no new public API and no extra maintenance surface.
- The docs must state clearly that OnceGuard is not HTTP middleware.
- The candidate advantage stays recorded in the research memo, so a later decision starts from known facts.
