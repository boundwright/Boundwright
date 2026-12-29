# 0055: One consensus notification is a durable outbox row the transport claims

| **Status**       | Accepted (PoC) |
| **Date**         | 2027-01-01 |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§16.10 Telegram and UI](../../SPEC.md#1610-telegram-and-ui) · [§11.4 Message trust](../../SPEC.md#114-message-trust) · [§27 Contract status](../../SPEC.md#27-contract-status) |
| **Related**      | [ADR index](README.md) · [ADR-0023](0023-durable-agent-event-log.md) events · [ADR-0049](0049-dev-review-loop.md) the loop that reaches consensus · [ADR-0051](0051-telegram-adapter.md) the transport host · [ADR-0054](0054-telegram-intake-realization.md) intake persistence · [#82](https://github.com/boundwright/Boundwright/issues/82) this record |
| **Verification** | [TelegramConsensusMessageTests](../../tests/unit/Boundwright.Contracts.Tests/TelegramConsensusMessageTests.cs) · [PostgresTaskIterationStoreTests](../../tests/unit/Boundwright.ControlPlane.Tests/PostgresTaskIterationStoreTests.cs) · [PostgresTelegramNotificationStoreTests](../../tests/unit/Boundwright.ControlPlane.Tests/PostgresTelegramNotificationStoreTests.cs) · [TelegramNotificationProcessorTests](../../tests/unit/Boundwright.Telegram.Tests/TelegramNotificationProcessorTests.cs) · [TelegramControlPlaneClientTests](../../tests/unit/Boundwright.Telegram.Tests/TelegramControlPlaneClientTests.cs) · [TelegramPollerTests](../../tests/unit/Boundwright.Telegram.Tests/TelegramPollerTests.cs) |

## Context

[§16.10](../../SPEC.md#1610-telegram-and-ui) makes Telegram an entry point an operator already watches, and
[§5](../../SPEC.md#5-core-value-scenario) ends the loop when a reviewer approves the observed head. An operator
who has to poll the console to learn that is doing work the platform already knows the answer to.

Three constraints decide the shape:

1. **The transition and the message must not be separable by a crash.** The loop's `Review → Done` move is one
   locked transaction ([ADR-0049](0049-dev-review-loop.md)); a send attempted after that commit can be lost, and
   a send attempted inside it would hold a task while an HTTP call to Telegram runs.
2. **The Control Plane never holds the bot token.** [ADR-0051](0051-telegram-adapter.md) confines it to the
   transport host, which presents its own Development token to the Control Plane and nothing else.
3. **Deduplication must survive a restart.** A reconciler that runs again after `Done`, or a process that dies
   after the transition, must not produce a second *message row* — so the evidence is a row, not a flag. That
   bounds what is written; it cannot bound what is sent, because a send the Bot API accepted and a lost report is
   indistinguishable from a send that never happened.

## Decision

- **The row is written with the transition.** The approval path inserts one
  `control_plane.telegram_notifications` row in the same transaction as `Review → Done` and the
  `TaskStateChanged` event. A unique index on `(TaskId, RequirementsRevision)` makes "one message per revision"
  a database guarantee rather than the reconciler's discipline.
- **The recipient is the chat that submitted the task's newest requirements revision**, read from the existing
  `telegram_updates` row for that task. A task with no Telegram origin — created through the API — has no chat
  to tell and writes no row. Because the row is only written by the approval path, a task that is cancelled,
  superseded, or capped without approval writes nothing at all.
- **The message is composed by `TelegramConsensusMessage.Compose` in `Contracts`** from the task id, the
  revision's repository URL, the pull request number, and the reviewed head SHA. It never receives the
  instruction, so no instruction text can reach it; the repository URL is bounded and stripped of control
  characters and the whole message is bounded. The composed text is stored on the row, so the transport relays
  it verbatim and cannot extend it.
- **The transport claims, sends, and reports — at-least-once, not exactly-once.** `GET
  /v1/telegram/notifications/{botId}` claims up to a bounded batch with `FOR UPDATE SKIP LOCKED` plus a claim
  window, so two instances claim different rows and a crashed owner's row becomes reclaimable by time rather than
  by a sweeper. `POST /v1/telegram/notifications/{id}/deliveries` records the Bot API's answer: `Sent` is terminal,
  a failure keeps the row `Pending` with its reason and releases the claim so the next poll retries, and the attempt
  bound marks it `Failed` with the last reason. The poller drains one batch per poll cycle, so a notification does
  not wait for the next update to arrive. A send whose report never reached the Control Plane keeps its claim until
  the window lapses and is then sent again: the row guarantee is "one message per revision", not "one delivery per
  message". Telegram offers no idempotency key to close that gap, so the guarantee is stated rather than pretended.
- **A failed send cannot block the transition.** The transition already committed before the transport ever
  reads the row; a refusal is recorded against the row and logged. Rejected: the Control Plane calling the Bot
  API itself, which would put the bot token in the authorizing process ([ADR-0051](0051-telegram-adapter.md)), and
  an in-process dedup flag, which a restart clears.
- Two-way conversation, inline buttons, and command confirmation over Telegram remain out of scope; the
  transport has no other outbound message.

## Consequences

- A restart between the transition and the send leaves the row pending and the next poll sends it.
- Delivery is **at-least-once**: a send that the Bot API accepted but whose report was lost is repeated after the
  claim window, and a crash between `sendMessage` and the report is the same case. The unique index prevents a
  second row, not a second send; no test claims otherwise.
- A permanently refused chat (blocked bot, deleted chat) is retried ten times and then abandoned with its
  reason, instead of every poll forever and without hiding the failure.
- The Control Plane stores a bounded message body per notified revision. That is a small duplication of facts it
  already holds, paid so the transport cannot compose text of its own.
- What is **not** proven: no real Telegram deployment has delivered one of these messages, and the Postgres half
  is exercised in CI against a real PostgreSQL container, not in the constrained agent container.

## Verification

| Claim | The test that proves it |
| --- | --- |
| The message names the task, repository, pull request, and head SHA and stays bounded | `TelegramConsensusMessageTests` |
| The approval writes exactly one notification naming that chat, and a task without a Telegram origin writes none | `PostgresTaskIterationStoreTests` |
| A reconciler run after consensus writes no second row, and the unique index refuses a duplicate | `PostgresTaskIterationStoreTests` |
| A capped, cancelled, or superseded task sends nothing | `PostgresTaskIterationStoreTests` |
| A claim belongs to one owner, lapses by time, and a failed attempt is retried with its reason until the bound | `PostgresTelegramNotificationStoreTests` |
| The row is bound to the immutable requirements revision, not to the task alone | `PostgresTelegramNotificationStoreTests.A_notification_naming_a_revision_that_does_not_exist_is_refused` |
| The transport sends each claimed row once and reports the answer, including a thrown send | `TelegramNotificationProcessorTests`, `TelegramPollerTests` |
| The notification read and report are closed results rather than a null that also means "nothing pending" | `TelegramControlPlaneClientTests` |
