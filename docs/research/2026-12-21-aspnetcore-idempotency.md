# Research memo: ASP.NET Core Idempotency-Key (phase P5, gated)

- **Date:** 2026-12-21
- **Status:** Closed. No-go recorded in [ADR 0003](../decisions/0003-aspnetcore-idempotency-no-go.md) on 2026-12-22.
- **Blueprint reference:** section 15.11 and phase P5.

## Question

Does `Leonix.OnceGuard.AspNetCore` add something that `IdempotencyGuard` (MIT, active, PostgreSQL, SQL Server and Redis
stores) and `IdempotentAPI` do not?

## Facts from the 2026-11-30 landscape research

- `IdempotencyGuard` 2.1.0 is MIT licensed, actively maintained, and already provides HTTP `Idempotency-Key` middleware
  with PostgreSQL, SQL Server and Redis stores.
- `IdempotentAPI` 2.6.0 has more stars but depends on Newtonsoft.Json and had no push since 2024-11-09.
- The IETF HTTPAPI working group has a draft for the `Idempotency-Key` header
  (`draft-ietf-httpapi-idempotency-key-header`): 400 for a bad key, 409 for a key in progress with a different request,
  422 for a reused key with a different payload, and response replay.

## Candidate advantage

An endpoint that only writes to its own database could store the response **atomically in the same transaction** as
the business writes and the idempotency key. Existing middleware stores the response in a separate record and usually
in a separate commit. OnceGuard's claim and lease modes already make the key atomic with the business writes. The ASP.NET
Core layer would be a thin adapter on top of them:

- Parse and validate `Idempotency-Key` and the request fingerprint (hash of method, path and body).
- Run the endpoint inside a transaction, claim the key first, and save the response bytes on the same transaction.
- Replay the stored response for duplicates; use the leased mode for endpoints with external side effects.
- Map to the draft's status codes.

## Recommendation

**No-go for now (keep gated).** The adapter needs its own conformance tests against the draft standard, and
`IdempotencyGuard` already covers the common HTTP case. Build it only if users ask for atomic response storage with the
database transaction. Until then, the docs point to `IdempotencyGuard`.

## Decision needed from the owner

Go or no-go. If go, write ADR 0003 and add a draft-standard test suite before the code.
