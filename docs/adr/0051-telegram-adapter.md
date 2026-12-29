# ADR-0051: The Telegram adapter is its own host that long-polls; the bot is a channel, the sender is the principal

> The implementation details completed by issue #97 are recorded by the superseding [ADR-0054](0054-telegram-intake-realization.md). This ADR remains the architectural decision that the Telegram transport is a separate host.

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted — the separate transport-host boundary remains the decision; Control Plane intake implementation details are superseded by [ADR-0054](0054-telegram-intake-realization.md)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| **Date**         | 2026-12-27                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| **Spec**         | [§5 Core value scenario](../../SPEC.md#5-core-value-scenario) · [§6.1 What runs where](../../SPEC.md#61-what-runs-where) · [§6.3 Components](../../SPEC.md#63-components) · [§7 Deployment topology](../../SPEC.md#7-deployment-topology-and-sizing) · [§9.1 Command authorization](../../SPEC.md#91-command-authorization-and-precedence) · [§11.4 Message trust](../../SPEC.md#114-message-trust) · [§16.10 Telegram and UI](../../SPEC.md#1610-telegram-and-ui) · [§21.1 Lifecycle order](../../SPEC.md#211-lifecycle-implementation-order) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                                                     |
| **Related**      | [ADR index](README.md) · [ADR-0050](0050-operator-surface.md) the surface and confirmation model this consumes · [ADR-0003](0003-development-jwt-authentication.md) the Development issuer · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) the project claim · [ADR-0031](0031-capabilities-as-authorization-policies.md) capabilities · [ADR-0034](0034-durable-audit-trail.md) the audit trail, and the capability/other distinction this uses · [ADR-0023](0023-durable-agent-event-log.md) events · [ADR-0011](0011-stateless-services-and-grant-persistence.md) statelessness · [#96](https://github.com/boundwright/Boundwright/issues/96) this record · [#97](https://github.com/boundwright/Boundwright/issues/97) and [#80](https://github.com/boundwright/Boundwright/issues/80) the work it constrains |
| **Verification** | The attribution slice is implemented and tested by `TelegramOptionsTests`, `TelegramIntakeAuthorizationTests`, and `TelegramAuthorizationPostgresTests`; the implemented intake slice is verified by [ADR-0054](0054-telegram-intake-realization.md); the transport host implemented for [#80](https://github.com/boundwright/Boundwright/issues/80) is tested by `TelegramHostRegistrationTests`, `TelegramPollerTests`, and `TelegramControlPlaneClientTests`, while the confirmation surface remains follow-up work                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |

## Context

[§6.3](../../SPEC.md#63-components) lists "Telegram adapter — cloud — resolves a message sender to a
trusted numeric ID; never grants authority from message text", and [§5](../../SPEC.md#5-core-value-scenario)
makes Telegram and GitHub interchangeable entry points for intake, resolving to the same authenticated
actor and the same task revision. [§16.10](../../SPEC.md#1610-telegram-and-ui) adds two rules that bound
what the adapter may ever become: identity is verified by trusted numeric ID, and forwarded message text
is not authority to command.

Nothing said **where** the adapter runs, **how** it receives updates, **where** a refusal is written,
or **what binds a chat to a project**. Four facts make those expensive to leave to the first line of code:

1. `Boundwright.Integrations` today is a `Microsoft.NET.Sdk` executable with
   `Microsoft.Extensions.Hosting` and `Microsoft.Extensions.Http` — no ASP.NET Core, no database, and
   a trust story of "a separate process for credentials" ([ADR-0010](0010-github-app-installation-tokens.md)).
   `Boundwright.ControlPlane` references it as a library, so placing anything there lands inside the
   Control Plane's process when the Control Plane builds.
2. [ADR-0003](0003-development-jwt-authentication.md) registers no authentication scheme outside
   Development. Any cross-process call to intake needs a credential the platform already accepts, and
   "no scheme" is not one.
3. [ADR-0030](0030-project-binding-and-scoped-run-reads.md) makes a token name exactly one project and
   derives the project from the token, never from the body. A Telegram message's text proposes; it
   cannot authorize.
4. [§7](../../SPEC.md#7-deployment-topology-and-sizing) and [ADR-0011](0011-stateless-services-and-grant-persistence.md)
   forbid per-instance state, and Telegram itself forbids a second `getUpdates` consumer on one bot
   token: a second poller is answered `409 Conflict`.

## Decision

### The process: `src/Boundwright.Telegram`, a long-poll host, calling the Control Plane over HTTP

The adapter is its own host project, `Boundwright.Telegram`, with `Microsoft.NET.Sdk` and
`Microsoft.Extensions.Hosting` — the same shape `Boundwright.Integrations` has, and for the same
reason: it holds a credential the agent must never see and it must not be able to authorize anything
it is not told to. It reads configuration, polls Telegram, and calls the Control Plane's API. It
holds no database connection and no `DbContext`: every durable fact it needs is a Control Plane
request, so it cannot become a second writer of the state it is asking for.

Rejected: **in-process in `Boundwright.ControlPlane`.** It is genuinely simpler — the sender becomes an
in-process principal and no credential crosses a boundary — but it puts a parser of untrusted text and
an outbound poller inside the process that makes authorization decisions, and it makes the Control
Plane's startup depend on a bot token. Rejected: **in `Boundwright.Integrations`.** That project is
referenced as a library by the Control Plane, so an adapter hosted there is also inside the Control
Plane's process at build time, while its stated trust story is a separate credential host; and it would
need either a database connection (widening the credential host) or the same HTTP call this design
already makes.

The concrete cost of a separate host, stated rather than hidden: one more deployable, one more token to
provision, and a network path from it to the Control Plane that must be allowed. That is the price of
keeping the poller and the authorizer in different processes.

This is a **third** option [#96](https://github.com/boundwright/Boundwright/issues/96) did not offer:
its criterion named only in-process in the Control Plane or in the existing `Integrations` host. Both
were rejected for the reasons above, so the choice needs its own bookkeeping rather than a quiet
reading of that criterion:

- a new project under `src/` is an addition to [§22](../../SPEC.md#22-repository-layout-and-engineering-approach)'s
  layout block, which is a SPEC edit carried by the code issue, not by this record;
- one new row in the [component map](../architecture/component-map.md), because "what runs where"
  now includes it;
- a deployable and a token to provision, which [#98](https://github.com/boundwright/Boundwright/issues/98)
  does not cover today.

### The credential: a bot token the platform mints, and the sender it attests

The adapter authenticates as **its own actor**, `telegram-bot`, with a Development token its
`--actor-id` names ([`TokenCommand`](../../src/Boundwright.ControlPlane/Auth/TokenCommand.cs)), carrying
one new capability, `telegram`. It names **no** project: the bot belongs to the platform, not to a
tenant, exactly as a worker does ([ADR-0030](0030-project-binding-and-scoped-run-reads.md)).

`telegram` is added to
[`ControlPlaneCapabilities`](../../src/Boundwright.ControlPlane/Authorization/ControlPlaneCapabilities.cs)
and therefore to the closed vocabulary the `token` and `users` commands expand, exactly as `workers`
([ADR-0033](0033-worker-list-is-a-platform-wide-read.md)) and `metrics`
([ADR-0037](0037-metrics-from-durable-tables.md)) were added without a SPEC §9.1 edit — §9.1 names
capabilities as a class ("forced operations each require a separate capability"), not as a fixed list,
and the class comment already says so. The bot's token is minted the way a worker's is: by the host's
own `token` verb, redirected into a `0600` file the adapter mounts, never as an argument in a
Deployment and never logged.

The bot's request therefore names a sender, and that is where the trust question actually sits:

- **The bot is the channel.** Its capability buys it the right to say "Telegram user 12345 said
  this". A token without `telegram` cannot speak for a numeric id, so an operator token presenting a
  numeric id is refused `403` — the refusal is a capability refusal and is audited
  ([ADR-0034](0034-durable-audit-trail.md)).
- **The sender is the principal.** The Control Plane resolves the numeric id to an `ActorId` by
  reading the allowlist's configured owners and then proving membership the same way
  `ProjectIdentity` proves a token's claim: the resolved actor must equal `projects.OwnerActorId` of
  the project the task is filed into ([`ProjectIdentity`](../../src/Boundwright.ControlPlane/Projects/ProjectIdentity.cs)).
  The actor on the change is that human, never the bot.

  One honest gap: `Task` has no creator column today (an operator token is the only intake path, so
  who asked is implied). The audit row is therefore what records the human for a Telegram-created
  task, and a `CreatedByActorId` column would be the durable answer if a task ever needs its
  originator without reading the audit trail. This record does not add the column; it records that the
  audit row is the answer until something needs it.
- **The bot's credential is never forwarded to anything else.** It is presented to the Control Plane
  and to nothing else; the bot token from BotFather is presented to `api.telegram.org` and to nothing
  else. Two credentials, two hosts, no cross-use.

Two subjects therefore appear on one change, and the audit row must not blur them. The **change** is
the human's: the task, its revision, and the `Allowed` audit row written with them name the resolved
`ActorId`, and the capability on that row is `tasks` — the authority `POST /v1/projects/{id}/tasks`
requires ([ADR-0031](0031-capabilities-as-authorization-policies.md)). A sender holds `tasks` by
**owning** the target project, proved with `FindOwnedAsync` exactly as a token's `project` claim is
proved, not by carrying a claims list a chat message could not produce. A sender who does not own it
is the attribution refusal below, so the row is never written claiming an authority the human lacked.

That leaves exactly **one** row per creation, which [ADR-0034](0034-durable-audit-trail.md) needs and
which the two-allowance shape would otherwise break:

- The bot's `telegram` allow persists nothing — holding it is permission to *ask*, not a change — so
  by ADR-0034's own rule ("an allow that persists no change writes no row") it writes none.
- The change is written once, by the store call that inserts the task and its revision, with the
  human's `ActorId` and `tasks`. There is no second allowance, so no second save after the handler.
- The bot's *refusal* — a token without `telegram` — is an ordinary capability refusal and is audited
  under `telegram-bot`, because there the thing refused *is* the caller's stated capability.

A sender has no credential and therefore no claims list, which is why ownership is the predicate and
not a claim: it is exactly what `ProjectIdentity` proves for a token's `project` claim, applied to the
actor the allowlist resolves instead of the actor a `sub` names.

Outside Development this fails closed with everything else: no scheme is registered, so the bot's call
is `401` and intake does not happen. That is the honest state, and it is why the *sender* rule above is
stated as the shape a production issuer must meet rather than as something that already works
([ADR-0050](0050-operator-surface.md)).

### The channel: long-poll, with a durable poller lease, a fenced generation, and a durable offset

The bot long-polls `getUpdates`. A webhook was rejected because it needs a public HTTPS URL, a
certificate, and an ingress for a host that must run on a developer's machine for the recorded
end-to-end run ([#83](https://github.com/boundwright/Boundwright/issues/83)) — three pieces of
infrastructure in exchange for avoiding a loop. It also would turn the adapter into a web host, which
is precisely the ASP.NET Core surface this design keeps out of it.

The loop's state is rows, not fields, because [§7](../../SPEC.md#7-deployment-topology-and-sizing)
allows several instances and the adapter holds no database connection. Both rows are the Control
Plane's and the adapter reaches them as requests:

- `control_plane.telegram_poll_leases` — one row per bot with a holder, a **generation**, and an
  expiry, claimed and renewed through `POST /v1/telegram/poll-lease` in the shape a worker lease has
  ([ADR-0021](0021-lease-lifecycle-and-expiry.md)). Every poller request carries the generation it
  claimed, and the Control Plane refuses one that is not the current holder — so a poller that stalled
  past its expiry cannot commit an offset or a task after a second instance took the lease. Fencing by
  generation, not only by "is there a row", is what makes that safe: the loser wakes up with a stale
  value rather than no value.
- `control_plane.telegram_offsets` — the offset to send on the next `getUpdates`, per bot, advanced by
  the intake endpoint in the request that resolved each update. An instance that cannot claim the lease
  does not poll and exits idle, which turns Telegram's single-consumer rule into a platform decision
  instead of a surprise.

**Telegram's `update_id` contract, checked rather than assumed**
([`getUpdates`](https://core.telegram.org/bots/api#getupdates),
[`Update`](https://core.telegram.org/bots/api#update)):

- `update_id` is unique **per bot**, not per chat, and the API confirms an update only when
  `getUpdates` is called with an `offset` **greater than** its id. An optimistic advance therefore
  *loses* updates rather than replaying them, so the offset advances only past a *terminal* update and
  never past a retryable one (the lifecycle rule below).
- Ids increase sequentially **until the bot sees no update for at least a week**, after which the next
  id is chosen **randomly**. Two consequences the first implementation must honour: `last + 1` is
  unsafe (a random jump would skip everything between), so the offset is computed from ids actually
  observed, never by arithmetic on the previous one; and a large gap does not mean updates were missed.
- Telegram keeps updates at most **24 hours**. A poller down longer cannot recover what it missed, and
  no design here pretends otherwise — the operator re-sends, and the 24-hour bound is a documented
  availability limit rather than a gap this record leaves open.

The poll interval and long-poll timeout are configuration with a documented default, and a failed poll
backs off rather than spinning: an unreachable `api.telegram.org` must not become a busy loop.

### Update lifecycle: every outcome is terminal or retryable, and only a terminal one moves the offset

Each update ends in exactly one of the states below. The distinction the table exists to make is
**terminal versus retryable**, and the offset rule is the strict one: it advances **contiguously**, over
the leading run of terminal updates only, and stops at the first retryable one. That is what makes both
properties hold at once — an ignored or refused message can never block the bot, and no update is ever
passed by an offset while it is still unprocessed:

| Outcome                                         | Class         | Record                                                                     | Offset                                                                    |
| ----------------------------------------------- | ------------- | -------------------------------------------------------------------------- | ------------------------------------------------------------------------- |
| Accepted, task created                          | terminal      | `telegram_updates` row + task                                              | advances past it                                                          |
| Accepted, replay of a resolved update           | terminal      | existing row, replay marker                                                | advances past it                                                          |
| Unauthorized sender (the four refusals)         | terminal      | one refusal row                                                            | advances past it                                                          |
| Unsupported message — not the grammar below     | terminal      | **nothing**; it is not a request                                           | advances past it                                                          |
| Malformed update — no message, no text, no chat | terminal      | nothing                                                                    | advances past it                                                          |
| Forwarded message                               | terminal      | nothing; its text is never read ([§11.4](../../SPEC.md#114-message-trust)) | advances past it                                                          |
| Duplicate delivery of one `update_id`           | terminal      | the idempotency row is the hit                                             | advances past it                                                          |
| Temporary storage failure                       | **retryable** | nothing committed                                                          | **does not advance**; back off and retry the same offset                  |
| Lease lost or stale generation                  | **retryable** | nothing                                                                    | not advanced by the loser; the new holder resumes from the durable row    |
| Poller down longer than 24 h                    | terminal      | nothing; they are gone                                                     | resumes at the stored offset; Telegram simply returns what it still holds |

Two rules fall out and are part of the contract:

- **Silence is not consent, and silence is not a blocker.** An unsupported or forwarded message writes
  no row at all, because "ignored" is not a decision the platform made about a person — it made no
  decision. Only a refusal (a sender the platform evaluated) is durable.
- **A retryable failure never advances the offset, and neither does a later success skip past it.** The
  offset is *not* `max(resolved) + 1`: if update 10 is retryable and update 11 succeeds, committing 12
  would confirm 10 and lose it. The adapter resolves updates **in id order** and advances the offset to
  one past the last id in the leading terminal run; a later update that has already been processed is
  held in its idempotency row, so replaying it after the retry costs nothing and creates nothing.

### Intake: one endpoint, one deterministic grammar, and two independent keys

`POST /v1/telegram/intake`, capability `telegram`, carries the bot id, the sender's numeric id, the
chat id, the `update_id`, the poller generation it was processed under, and the text. It returns `201`
with the task id and state on a creation, `200` with a `replay: true` marker and the same task id on a
replay, and `409` for a stale generation. It is an addition to
[§12.3](../../SPEC.md#123-control-plane-api--agent-runs)'s table; that row and the
[§27](../../SPEC.md#27-contract-status) row land with the code in
[#97](https://github.com/boundwright/Boundwright/issues/97), not here.

**The grammar is deterministic, because the interpreter does not exist yet.** The first form is

```
/implement <project-alias> <reference>
```

- `<project-alias>` is a **server-configured** name for a project id, validated at startup like the
  allowlist. The adapter never derives a project from free text, and the sender cannot name one.
- `<reference>` is an opaque string — an issue number, a URL, a sentence. It becomes the task's
  instruction, stored verbatim as untrusted data
  ([§11.4](../../SPEC.md#114-message-trust), [§9.1](../../SPEC.md#91-command-authorization-and-precedence)).
  It selects nothing.
- `repositoryUrl` and `branch` are still not the sender's: they come from the `(chat, project)`
  binding, so the message cannot choose where code lands.
- **Selecting a project never authorizes it.** The alias only *names* a candidate; the checks below
  decide whether this sender may act in it. A stranger who guesses a valid alias gets the same refusal
  as one who guesses a wrong one.
- A text that is not exactly this form is an **unsupported message**: ignored, no reply, no row, offset
  advances. That is what makes intake work without an interpreter — the grammar is explicit, so no model
  is consulted and none is needed.

Free-text interpretation is **additive and gated**: it starts only when the Gateway has a
platform-workload credential, and it produces a *proposal* rather than a command. That credential does
not exist, so the interpreter path refuses explicitly today
([§16.3](../../SPEC.md#163-steering-modes)) — see "The interpreter spends through the Gateway", below.

**Two keys, doing two different jobs**, and neither substitutes for the other:

- **Transport dedup** is the pair (`BotId`, `UpdateId`) on `control_plane.telegram_updates` — a unique
  index, so one delivery is processed once however many times Telegram hands it over. It deliberately
  does **not** include the chat: Telegram's `update_id` is unique per bot across every chat, so a
  chat column would narrow a key that cannot collide in the first place. A `message_id` would be the
  wrong key — it *is* per chat and repeats.
- **Logical idempotency** is the intent, not the delivery: a confirmed free-text proposal carries the
  confirmation id, but the task's uniqueness still rests on the update row, so preparing two cards for
  one message cannot create two tasks.

### Where the sender refusal is written: its own table, and why that is not a contradiction

This is the one place [ADR-0034](0034-durable-audit-trail.md) needs care, because its rule is precise:
every capability refusal is audited, an allow that persists a change is committed with the change, and
"a `403` that is not a capability decision ... is not audited".

An unknown numeric id and an owner of a *different* project are the second kind. The **capability
decision** was `Allowed`: the caller was `telegram-bot`, it held `telegram`, and it was authorized to
ask. What was refused is **attribution** — whether the platform will record a change as that human's.
That is the same shape as [ADR-0034](0034-durable-audit-trail.md)'s cross-project `404`: a scoping
answer inside an authorized request, not a capability refusal. So the audit trail keeps its own
meaning, and the attribution decision gets its own table:

- A new table holds `RefusalId`, `BotId`, `ChatId`, `SenderNumericId`, `Decision`, `Reason`,
  `MessageId`, and `OccurredAt`; it declares no foreign key to `projects` or `tasks`, because a refusal
  names a sender that may own nothing, and `Reason` is bounded by a closed `TelegramRefusalReason`
  constant in `Contracts` for the same reason `AuditDecisionReason` is code
  ([ADR-0034](0034-durable-audit-trail.md)).
- **One decision, a closed set of reasons, chosen by one ordered check.** Every case is
  `Decision: Refused`; the `Reason` is whichever of the four ordered checks fails first
  (`SenderNotAllowlisted`, `NoOwnedProject`, `SenderDoesNotOwnProject`, `ChatProjectUnbound` — the
  table under "The sender, the chat, and the project"), and each writes exactly one row
  ([#97](https://github.com/boundwright/Boundwright/issues/97)). The set is closed in `Contracts`, so a
  fifth outcome cannot be invented by the first writer that needs one, and the order is stated in one
  place so a caller that satisfies two checks cannot produce a different reason than the record says.
- **The sender is told nothing usable.** No reply, no error text, no distinguishable timing: #80
  asserts the sender sees nothing, so the row — not the chat — is the only evidence. That is what stops
  the bot becoming a probe for which numeric ids exist.
- **The row is read.** A durable refusal nobody can read is a log with a schema. Unlike
  `GET /v1/audit-events`, which is project-scoped, a refusal names a sender who may own nothing, so the
  read is **platform-wide** and is gated by a platform-wide capability in the shape
  [ADR-0033](0033-worker-list-is-a-platform-wide-read.md) chose — the same reason the worker registry
  is gated rather than scoped. The exact capability name belongs to that read's issue, not here; the
  decision that it is platform-wide is this record's, made now so the read is not designed as
  project-scoped and then have to be re-scoped.

The cost is stated plainly: one refusal concept now has two readers, and an operator asking "was this
person allowed?" must look in the refusal table while "was this token allowed?" is in
`audit_events`. The alternative — folding attribution into `audit_events` — would make an
`Allowed` row mean "the bot may ask" and a `Refused` row mean "the human may not", which is two
different subjects in one column and exactly the ambiguity [ADR-0034](0034-durable-audit-trail.md)'s
`ActorId` rule exists to avoid.

### The sender, the chat, and the project

Three mappings, three different lifetimes:

- **Numeric id → `OwnerActorId`.** Configured at startup, validated like
  `GitHubIntegrationOptionsValidator` validates the GitHub integration: an omitted, placeholder, or
  duplicated numeric id fails startup naming the value. This is the allowlist, and it is the only
  place a Telegram identity becomes a platform actor.
- **Chat × project → (repository URL, branch).** A binding is a row per `(ChatId, ProjectId)` in
  startup configuration, validated the way the numeric-id allowlist is
  ([#98](https://github.com/boundwright/Boundwright/issues/98)). It is keyed by the pair, not by the
  chat, and it is what every `TaskRevision` needs: `repositoryUrl` and `branch` are required and no
  `RepositoryBinding` exists yet, so the binding is their **only** source and the message body may
  never supply either ([#97](https://github.com/boundwright/Boundwright/issues/97)).
- **Project alias → project id.** Server-configured, validated at startup with the allowlist, and the
  only way a message names a project (the grammar above). An unknown alias is an unsupported message —
  ignored, not refused — because a typo is a malformed command rather than an authorization attempt,
  and the difference matters: the refusal table records people, not keystrokes.
- **The project an instruction lands in.** Resolved per message: the alias names a candidate, the four
  checks below decide, and the resolved `(project, repository URL, branch)` triple is filed. A
  free-text proposal, once an interpreter exists, is **pinned into the confirmation row** before the
  same four checks run ([ADR-0050](0050-operator-surface.md) question 3).

  The rule that keeps this inside [§9.1](../../SPEC.md#91-command-authorization-and-precedence) and
  [§11.4](../../SPEC.md#114-message-trust): **the interpreter proposes and the binding disposes.** Four
  checks run **in this order, and the first failure decides** — one refusal, one reason, one row. The
  order is part of the contract, not an implementation detail, because more than one check can fail for
  one request and [#97](https://github.com/boundwright/Boundwright/issues/97) asserts a single reason per
  case — so two implementations must reach the same one:

  1. **Identity.** The numeric id is in the allowlist — otherwise `Refused(SenderNotAllowlisted)`.
  2. **Capacity to propose.** The resolved actor owns at least one project — otherwise
     `Refused(NoOwnedProject)`. This precedes any judgement of the proposal, because an actor who owns
     nothing cannot produce one the platform would ever accept.
  3. **Ownership of the target.** The project the alias or proposal names is one the sender owns —
     otherwise `Refused(SenderDoesNotOwnProject)`.
  4. **The chat's binding.** This chat has a binding for that project — otherwise
     `Refused(ChatProjectUnbound)`.

  Each check is evaluated against **current** state at the moment of the write, not against what a
  card or an allowlist said when it was prepared; "Authorization parity" below is where that is bound.

  Check 3 precedes check 4 because a proposal can fail both and the record has to name one winner:
  ownership is the stronger claim — a project this sender does not own is not theirs to file into even
  when the chat happens to be bound to it — so the ownership refusal is the truthful one. The order is
  **determinism, not a security boundary**: the sender is told nothing either way, so the order cannot
  reveal a binding, and no implementation may add a distinguishable response "to enforce" it — that
  would reintroduce exactly the probe the refusal table exists to prevent
  ([§16.10](../../SPEC.md#1610-telegram-and-ui)).

  Only after all four does a card exist. The confirm is the authority, and the capability gate still
  runs on the submit: a confirmation is not a capability.

  A chat is **not** where tenancy is decided. Two people in one group chat may own different projects,
  so one chat may hold several bindings and each sender's instruction lands in a project that sender
  owns *and* that this chat is bound to — sender A's in A's project, sender B's in B's, in the same
  chat. A group chat therefore shares a conversation, never an ownership, and adding a project to a
  chat is a configuration edit rather than an implicit grant.

There is no default project for a chat, and nothing is inferred from "the only binding that exists",
so every one of the four checks is a refusal rather than a substitution — including the last, where the
temptation is to file against the project the chat *is* bound to instead ([§16.3](../../SPEC.md#163-steering-modes)).
Each writes one row and the sender sees nothing:

| Check that failed | Reason                    | Case                                                            |
| ----------------- | ------------------------- | --------------------------------------------------------------- |
| 1                 | `SenderNotAllowlisted`    | an unknown numeric id                                           |
| 2                 | `NoOwnedProject`          | the sender's actor owns no project, whatever the proposal names |
| 3                 | `SenderDoesNotOwnProject` | a proposal naming a project the sender does not own             |
| 4                 | `ChatProjectUnbound`      | a project the sender owns but this chat has no binding for      |

This is the same refusal-not-default rule [ADR-0030](0030-project-binding-and-scoped-run-reads.md)
states for a token, and it is what [#97](https://github.com/boundwright/Boundwright/issues/97) asserts
when it says a chat with no binding is refused rather than defaulted.

### Authorization parity: ownership is the one policy, and it is evaluated at the write

Three surfaces resolve a human and an action: the REST API, the console, and Telegram. They share **one
ownership predicate** and one audit row, and they differ in exactly one place — how the capability is
obtained — which is stated below rather than smoothed over. Four things are easy to conflate, so this
record separates them:

| Concept                  | What it is                                        | Where it comes from      | What it buys                                                                   |
| ------------------------ | ------------------------------------------------- | ------------------------ | ------------------------------------------------------------------------------ |
| Bot permission to submit | `telegram` capability on the `telegram-bot` token | the host's `token` verb  | the right to ask on a chat's behalf; never a grant                             |
| Sender identity          | numeric id → `ActorId`                            | startup allowlist        | says *who* is asking; still not authority                                      |
| Project ownership        | `projects.OwnerActorId == ActorId`                | the `projects` row       | the predicate every surface shares; the whole of a Telegram sender's authority |
| Human task authority     | the `tasks` capability                            | the actor's capabilities | what the write persists and audits as `tasks`                                  |

**Ownership is the predicate every surface shares; the capability is how a token surface adds to it.**
`POST /v1/projects/{projectId}/tasks` is refused unless **both** hold: the token carries `tasks` (the
policy, [ADR-0031](0031-capabilities-as-authorization-policies.md)) **and** the actor owns the project
(`ProjectIdentity` → `FindOwnedAsync`). A Telegram sender has no claims list, so ownership is the whole
of the authority the platform can derive for them.

**So the two do not always agree, deliberately, and this record states the case rather than claiming
parity it does not have.** An allowlisted sender who owns project P but whose operator credential lacks
`tasks` can create a task in P over Telegram and is refused `403` at REST. That asymmetry is intended
for this milestone:

- Telegram's channel cannot express a claims list, so requiring one would make intake unusable until a
  production issuer exists — the same reason the whole surface fails closed outside Development.
- The refusal a token surface gives is not about the project; it is about a credential the sender does
  not present on Telegram. Refusing there would copy a token-shape rule onto a channel that has no
  token.
- The asymmetry is **narrow and named**: a sender who owns P, has `tasks`, and is allowlisted gets the
  same `201` on both; a sender who does not own P is refused on both; only the "owns P, lacks `tasks`"
  cell differs. It disappears when a production issuer can mint a Telegram-bound credential carrying
  `tasks`, and that is a follow-up, not a divergence to be fixed here.

The write is still audited as `tasks` in every case ([ADR-0034](0034-durable-audit-trail.md)): that is
the authority the route requires, and ownership is how this channel establishes it. A reader who needs
to know *how* a Telegram creation was authorized reads the sender and the project, not a capabilities
column — the sender never presented one.

**A revoked permission applies at the next evaluation, not at the next token.** Three revocations exist
and behave differently, and the difference is stated rather than left to be discovered:

- **Deleting a console user** removes the row, so a later sign-in fails — but a token it already minted
  stays valid until it expires (`ControlPlane:Auth:Lifetime`, one hour by default). The `users delete`
  verb says so in its own output. So a console action can succeed for up to an hour after the row is
  gone, and no surface may claim otherwise.
- **Changing a project's owner** (`OwnerActorId`) takes effect immediately, because every write reads
  it with `FindOwnedAsync` rather than trusting a claim. An actor who no longer owns a project is
  refused on the **next** request, on every surface — this is the strongest revocation the platform
  has, and it is why ownership, not a claims list, is the policy for Telegram. No endpoint changes an
  owner yet; the property is a consequence of where the predicate is read, and it holds whenever one
  does.
- **Removing a numeric id from the allowlist** is a configuration change and needs a restart, because
  it is read at startup. Until the adapter restarts, that sender is still resolved; this record accepts
  that and names it, rather than implying the allowlist is live.

No surface may cache an authorization decision across a request. The confirmation row records *who*
asked; the authority to perform the action is re-derived at consumption ("Confirmation semantics").

### Confirmation semantics: delivery dedup, logical idempotency, and a single-use challenge

Three mechanisms answer three different questions, and treating any one as another is the bug this
section prevents:

| Question                                  | Mechanism                                                           | Answers                                                  |
| ----------------------------------------- | ------------------------------------------------------------------- | -------------------------------------------------------- |
| Did we already process this delivery?     | `(BotId, UpdateId)` unique row                                      | transport dedup — one Telegram hand-over, one processing |
| Is this the same logical operation again? | the `(BotId, UpdateId)` row + the resolved `(chat, project)` triple | logical idempotency — one message, at most one task      |
| May this actor perform this action now?   | the confirmation row + a live capability/ownership check            | authority, at this instant                               |

- **Two confirmations for one logical operation cannot execute it twice.** They can both be *prepared*
  — two cards, two nonces — but consuming either runs the same operation against the same update row,
  so the second finds it resolved and returns the same task. The single-use property of a nonce stops a
  *replay of one card*; the idempotency row stops *two cards for one operation*. Neither replaces the
  other. [ADR-0050](0050-operator-surface.md) question 3 owns the nonce's own properties — CSPRNG
  entropy, uniqueness, actor binding, atomic consume — and each is a separate guarantee there; this
  section adds only that *two different challenges* are not one operation.
- **A prepared confirmation goes stale** when any of these changes after it was prepared: its nonce
  expires; the actor's authority over the project changes; the chat's binding changes; the repository
  URL or branch for that `(chat, project)` changes; or the relevant target state changes (a task
  revision it named is no longer current). Staleness is *checked*, not assumed to be impossible —
  consuming revalidates **current** authority, ownership, binding, repository, branch, and target
  state, and a mismatch is `409` with a reason, not a silent success against the old values.
- **A different actor tapping a confirmation does not void the intended actor's challenge, and cannot
  use it.** The row records the intended `ActorId`; a tap from anyone else is refused, and the row is
  **not** consumed by that refusal, so the intended actor's card still works until it expires. The nonce
  *is* spent by an attempt **by the intended actor** that then fails a revalidation — a card answered by
  the person it was prepared for cannot be retried until their authority returns
  ([ADR-0050](0050-operator-surface.md) question 3 states both halves). A card forwarded into another
  chat therefore does nothing for the forwarder and nothing to the original.
- **When confirmation is required.** Deterministic `/implement` commands are idempotent and reversible
  by construction — they create a `Proposed` task and schedule nothing — so they are **not**
  confirmed: the command is explicit, the intent is unambiguous, and a confirmation step would add a
  round trip without adding a decision. A **free-text proposal** is confirmed, because the platform, not
  the sender, chose the project and the reference. A consequential `AgentCommandType` keeps ADR-0050's
  table (`Finalize`, `Cancel`, `Kill`, `ExtendBudget` confirmed). The line is "did a model infer the
  intent", not "did the sender send a message".

### Reply delivery: at most once, with no exactly-once promise

Task creation and the reply are **separate** facts with separate guarantees:

- **Task creation** is at-most-once per update, by the unique row — it is the only thing the platform
  must not repeat.
- **Reply delivery** is the adapter's own problem, and the first implementation chooses **at-most-once
  with no retry**: one `sendMessage`, and a failure is logged and dropped. That is a deliberate choice
  over a retry queue, because a duplicate "task 42 created" message is a small annoyance while a reply
  queue is a second durable subsystem, and the task already exists and is visible in the console. The
  record states the guarantee rather than implying exactly-once, which Telegram provides no mechanism
  for.
- **Crash behaviour** is stated, because it is where a claim would be false: a crash **before** sending
  sends nothing (the update is resolved and the reply is lost — accepted); a crash **after** sending but
  **before** recording anything loses nothing, because the first implementation records no delivery row
  at all; and that is why it does not claim a delivery record it does not have. If a later change adds a
  delivery row for retries, the guarantee becomes at-least-once and the duplicate-reply case must be
  handled then — not asserted now.

### The interpreter spends through the Gateway, and needs a scope that does not exist

The interpretation is a model call, and [§15](../../SPEC.md#15-llm-gateway-and-budget-accounting) is
the only path to a model: provider keys live in the Gateway and nowhere else. But every existing
credential is an **attempt-scoped** grant ([`GrantScope`](../../src/Boundwright.Contracts/Llm/GrantScope.cs):
`Ordinary` and `Finalization`, both over one attempt's ledger). The bot is not an attempt.

So this record decides the shape and refuses to invent the mechanism: the Gateway needs a
**platform-workload** credential — a grant bound to the bot's actor, with its own budget and request
cap, that can never touch an attempt's ledger — and until that exists, the interpreter path is
**refused with an explicit code** rather than answered by a second provider client in the adapter
([§16.3](../../SPEC.md#163-steering-modes): never downgrade quietly). That credential is a follow-up
issue, and it is a [SPEC §15](../../SPEC.md#15-llm-gateway-and-budget-accounting) change before it is a
decision — which is why this record does not make it.

The consequence to state honestly: with `/implement <alias> <reference>` as the only parsed form,
intake works today without the interpreter ([#80](https://github.com/boundwright/Boundwright/issues/80)).
The proposal-and-card flow is additive, blocked on that credential, and — because the deterministic form
is already unconfirmed — it is an enhancement to intake rather than a prerequisite for it.

### What the adapter is not

- **Not a second authorization authority.** It resolves a sender and proposes a project. The Control
  Plane proves ownership, gates the capability, and writes the audit row. Nothing the adapter asserts
  is a grant.
- **Not the command channel of [§16.10](../../SPEC.md#1610-telegram-and-ui).** Steering, pause,
  finalize, and kill stay on the API and the console for this milestone; the run card's actions over
  Telegram, and inline buttons for them, are [ADR-0050](0050-operator-surface.md) question 3's surface
  work and a later issue; #80 says so in scope.
- **Not the surface decision.** Where the operator surface lives, how a browser surface authenticates,
  and how a confirmation binds to an actor are [ADR-0050](0050-operator-surface.md)'s, consumed here.
  This record adds no second tenancy model: one operator may own many projects, an action happens in
  one.
- **Not a bot registration.** The token, the numeric id, the allowlist, and the `(chat, project)`
  bindings are provisioned in configuration ([#98](https://github.com/boundwright/Boundwright/issues/98));
  this record only says where they are read and what a missing one causes.

## Consequences

- One new deployable, one new capability (`telegram`), one new actor (`telegram-bot`), and four new
  durable things: the poller lease, the offset, the per-update idempotency row, and the refusal row.
  The adapter persists nothing itself.
- Two refusal readers instead of one, deliberately, for the reason above.
- One new predicate on writes: the session's project must equal the project a mutation names
  (`409 ProjectMismatch`), which is [ADR-0050](0050-operator-surface.md)'s rule consumed by the
  adapter's intake as it is by the console.
- A Telegram retry produces at most one task, because the update row is unique — not because the
  poller remembers. The **reply** is at most once with no retry, which is a weaker guarantee and is
  stated as such: a duplicate reply is possible only if a retry row is added later, and the task
  itself never duplicates.
- Nothing proves any of this until #97 and #80 land against a fake `api.telegram.org`; until then this
  is a decision, not a capability, and [§27](../../SPEC.md#27-contract-status) does not move.
- The flow the operator described — free text in, a proposed project and a card, confirm, then
  implement → review → QA with updates posted back — is recorded here as the target. Its intake half
  is unblocked by the deterministic grammar, which needs no model; the free-text half is not. The interpreter waits on the platform-workload credential; the card,
  buttons, and progress updates are follow-ups not yet filed. The outbound consensus message of
  [#82](https://github.com/boundwright/Boundwright/issues/82) is realized as a durable outbox the transport claims
  ([ADR-0055](0055-telegram-consensus-notification.md)); nothing else is sent.

## Verification

The attribution slice is implemented and tested. It resolves a numeric id to an actor, validates the
enabled configuration at startup, and applies the four ordered checks in this record using the same
`FindOwnedAsync` predicate ordinary task creation uses. It persists no refusal and creates no task:
those remain gates.

The transport host of [#80](https://github.com/boundwright/Boundwright/issues/80) is implemented and
tested. `TelegramHostRegistrationTests` builds the host's own provider and drives a `302` through the
handler the registration installs, asserting the token in the path reaches only the configured base URL
and that no `System.Net.Http.HttpClient` line is written. `TelegramPollerTests` proves a refused lease
polls nothing and an unreadable durable offset backs off instead of polling with none, and
`TelegramControlPlaneClientTests` proves the offset answer is a closed result rather than a null that
also means "no row".

| Claim                                                                                                   | The test that proves it                                                                                                                                                                                                                  |
| ------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Numeric id → actor, ordered checks, closed reasons                                                      | [`TelegramIntakeAuthorizationTests`](../../tests/unit/Boundwright.ControlPlane.Tests/TelegramIntakeAuthorizationTests.cs) covers overlapping failures, an unbound chat, multiple projects per actor in one chat, and an ownership change |
| Alias resolution never authorizes                                                                       | The same test resolves real aliases, proves case-sensitive normalization, and then applies the ownership checks to the resolved id                                                                                                       |
| Disabled Telegram resolves nothing, even with valid or invalid leftovers                                | The same test constructs a real `TelegramDirectory` for both cases and receives `Unavailable`, not a sender refusal                                                                                                                      |
| The ownership predicate is the REST one, while the tasks-capability gate is the named exception         | The same test compares ownership with `ProjectIdentity` and separately drives the existing `CapabilityAuthorizationHandler` for an owner with and without `tasks`                                                                        |
| Enabled configuration refuses startup when incomplete or unusable; absent/disabled configuration starts | [`TelegramOptionsTests`](../../tests/unit/Boundwright.ControlPlane.Tests/TelegramOptionsTests.cs) starts a real generic host, so removing `ValidateOnStart` fails the invalid case                                                       |
| The durable ownership reads honour the database                                                         | [`TelegramAuthorizationPostgresTests`](../../tests/unit/Boundwright.ControlPlane.Tests/TelegramAuthorizationPostgresTests.cs) (CI's PostgreSQL fixture)                                                                                  |

The remaining gates, each owned by the issue that proves or will prove it:

| Claim                                                                           | The test that would prove it                                                                                                                                                                                                                                       | Issue                                                                                                                    |
| ------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------ |
| One delivery id, one task, one row                                              | `201`, then a replay is `200` with the same id and no second row, asserted against the real unique index                                                                                                                                                           | [#97](https://github.com/boundwright/Boundwright/issues/97)                                                              |
| Unknown sender, foreign project, and unbound project each write one refusal row | Four cases against `PostgresFixture`, asserting `Decision`, `Reason`, and exactly one row each — including a project the sender owns but this chat is not bound to, which must be `ChatProjectUnbound` and not `SenderDoesNotOwnProject`                           | [#97](https://github.com/boundwright/Boundwright/issues/97)                                                              |
| A confirmed project always has a repository URL and branch                      | Two bindings in one chat, one per project, each resolving its own pair; no path reaches `TaskRevision` without both                                                                                                                                                | [#97](https://github.com/boundwright/Boundwright/issues/97), [#98](https://github.com/boundwright/Boundwright/issues/98) |
| A sender sees nothing on refusal                                                | No reply, no error text, no distinguishable timing                                                                                                                                                                                                                 | [#80](https://github.com/boundwright/Boundwright/issues/80)                                                              |
| Two pollers, one consumer                                                       | [`TelegramPollerTests.A_refused_lease_polls_nothing`](../../tests/unit/Boundwright.Telegram.Tests/TelegramPollerTests.cs): a second instance exits without a single `getUpdates`                                                                                      | [#80](https://github.com/boundwright/Boundwright/issues/80)                                                              |
| The bot token leaks nowhere                                                     | `TelegramHostRegistrationTests` drives a `302` through the host's handler (not followed, the other host receives nothing) and asserts no `System.Net.Http.HttpClient` line; `TelegramBotClientTests.A_transport_failure_never_logs_the_token` asserts the token in no line | [#80](https://github.com/boundwright/Boundwright/issues/80)                                                              |
| The interpreter cannot downgrade                                                | A missing platform-workload credential is an explicit refusal, not a direct provider call                                                                                                                                                                          | The interpreter, once the Gateway credential exists                                                                      |
| The grammar is the only thing intake accepts                                    | `/implement <alias> <reference>` creates one task; `/implement` with a bad alias, a missing reference, free text, and a forwarded message each create none and leave the offset advancing                                                                          | [#80](https://github.com/boundwright/Boundwright/issues/80)                                                              |
| An alias never authorizes                                                       | A sender with no ownership of a valid alias's project is `SenderDoesNotOwnProject`; the same alias from its owner is `201`                                                                                                                                         | [#97](https://github.com/boundwright/Boundwright/issues/97)                                                              |
| Offset progression (superseded implementation detail)                           | See [ADR-0054](0054-telegram-intake-realization.md): a durable retryable marker holds the offset at 11 when 12 succeeds; retrying 11 then advances it to 13                                      | [#97](https://github.com/boundwright/Boundwright/issues/97)                                                              |
| A stale poller cannot commit                                                    | A poller whose generation is no longer current is refused `409` on intake and on offset advance, asserted against the lease row                                                                                                                                    | #97's host work                                                                                                          |
| Confirmation consumption revalidates                                            | A row prepared before an ownership change, a binding change, or a revision change is `409` at consume and is spent; two cards for one update create one task; a stranger's tap is `403` and leaves the nonce live                                                  | A follow-up issue, not yet filed                                                                                         |
| Reply delivery is at most once and makes no stronger claim                      | One `sendMessage` per creation; a send failure leaves the task created; no delivery row is asserted                                                                                                                                                                | [#80](https://github.com/boundwright/Boundwright/issues/80)                                                              |
| Parity, including the one intended difference                                   | A sender owning P with `tasks` gets `201` on intake and on `POST /v1/projects/{id}/tasks`; a sender not owning P is refused on both; a sender owning P whose token lacks `tasks` gets `201` on intake and `403` at REST — the asymmetry asserted, not assumed away | [#97](https://github.com/boundwright/Boundwright/issues/97)                                                              |

The remaining work is ordered by dependency: [#98](https://github.com/boundwright/Boundwright/issues/98)
provisions the bot token, allowlist, aliases, and bindings; [#97](https://github.com/boundwright/Boundwright/issues/97)
consumes this slice's decision to create the task, the idempotency row, and the durable refusal; and
[#80](https://github.com/boundwright/Boundwright/issues/80) supplies the long-poll transport and the
reply. The confirmation row is a later follow-up that depends on #97's update row. This slice
implements none of those four.

The attribution decision in this slice is read-only. Because the owner is read before the later task
insert, #97's intake write must re-run the ownership and binding checks in the transaction that
inserts the task, so an ownership change cannot land between the decision and the write. This slice
deliberately adds no locks or intake transaction.
