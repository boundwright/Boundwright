# ADR-0054: Control Plane Telegram intake persistence and API realization

|                |                                                                                                                                                                                                                                   |
| -------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**     | Accepted — issue #97                                                                                                                                                                                                              |
| **Date**       | 2026-12-28                                                                                                                                                                                                                        |
| **Supersedes** | The implementation details of [ADR-0051](0051-telegram-adapter.md), not its host boundary                                                                                                                                         |
| **Spec**       | [§10](../../SPEC.md#10-data-model) · [§11.4](../../SPEC.md#114-message-trust) · [§12.3](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.10](../../SPEC.md#1610-telegram-and-ui) · [§27](../../SPEC.md#27-contract-status) |

## Context

Issue #97 realizes the Control Plane half of ADR-0051. The transport remains a separate
`Boundwright.Telegram` host; the Control Plane owns the durable intake decision and the poller
coordination state. The original ADR predates that implementation and therefore names provisional
paths and tables and describes intake persistence as outstanding.

## Decision

- The Control Plane exposes `POST /v1/telegram/intake`, the poller lease endpoints under
  `/v1/telegram/poller/leases`, the offset read under `/v1/telegram/poller/offsets/{botId}`, and
  the refusal read at `/v1/telegram/refusals`. The transport calls these APIs and does not receive a
  database connection.
- Durable tables are `telegram_updates`, `telegram_refusals`, `telegram_poller_leases`,
  `telegram_poller_offsets`, and `telegram_retryable_updates`. `(BotId, UpdateId)` is the
  idempotency key for supported deliveries and retryable markers.
- Accepted and refused supported messages write their update/refusal/task/revision/audit facts in
  one transaction. Unsupported messages are ignored and write no `telegram_updates` or refusal row,
  but their observed update id advances the durable offset.
- `NextUpdateId` is computed from observed terminal update ids. A gap does not imply a missing update:
  observing update 12 advances an offset at 11 to 13 when no retryable marker exists. A retryable
  intake persists one row in `telegram_retryable_updates` and leaves `NextUpdateId` at the lowest
  retryable update; higher terminal updates record `HighestObservedUpdateId` but cannot advance the
  poller past that marker. Retrying an update removes only its marker and advances to the next
  lowest retryable update, or to one past the highest observed terminal id when no markers remain.
- Lease acquisition takes a PostgreSQL transaction advisory lock keyed by `BotId` before looking up
  the lease row. This closes the missing-row race where two first pollers could both pass a row lock
  and one would otherwise surface an unhandled unique-key exception.
- Refusal reads remain behind `ITelegramIntakeStore`; endpoint handlers do not inject the persistence
  context. The refusal decision is a closed Contracts constant, and each top-level API type has its
  own file.

## Verification

`PostgresTelegramIntakeStoreTests` covers creation/replay, refusal persistence, stale generation,
unsupported-message omission, gap-safe offsets, durable multiple-retryable blocking, and concurrent
first lease acquisition. The unreleased Telegram migration contains the retryable-update table and
no dead update status column.
`TelegramIntakeEndpointTests` covers the HTTP lease and creation/replay marker. Configuration and
authorization tests from ADR-0051 remain part of the acceptance surface.
`TelegramControlPlaneClientTests` proves the adapter's offset read answers `Read` or `Failed` and never
folds a failed read into "no row", and `TelegramPollerTests` proves the poller backs off on `Failed`
instead of polling with no offset.
