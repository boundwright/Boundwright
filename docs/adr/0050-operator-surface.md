# ADR-0050: The operator surface is the console SPA at the Control Plane's origin; an operator owns many projects and acts in one at a time

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted. The console half is implemented; multi-project selection and the confirmation row are decided here and not built — see [Verification](#verification)                                                                                                                                                                                                                                                                                         |
| **Date**         | 2026-12-27                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| **Spec**         | [§3 Required properties](../../SPEC.md#3-required-properties) · [§4 Out of scope](../../SPEC.md#4-out-of-scope) · [§7 Deployment topology and sizing](../../SPEC.md#7-deployment-topology-and-sizing) · [§9.1 Command authorization](../../SPEC.md#91-command-authorization-and-precedence) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.10 Telegram and UI](../../SPEC.md#1610-telegram-and-ui) · [§27 Contract status](../../SPEC.md#27-contract-status) |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) the Development issuer · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) the project claim, superseded in part here · [ADR-0031](0031-capabilities-as-authorization-policies.md) capability policies · [ADR-0034](0034-durable-audit-trail.md) the audit trail · [ADR-0047](0047-console-users-in-identity.md) the user row · [ADR-0048](0048-console-session-cookie.md) the session cookie · [ADR-0051](0051-telegram-adapter.md) the Telegram adapter that consumes this record · [#47](https://github.com/boundwright/Boundwright/issues/47) the record · [#170](https://github.com/boundwright/Boundwright/issues/170) the SPEC §12.3 rows it needs |
| **Verification** | Implemented: [LoginEndpointTests](../../tests/unit/Boundwright.ControlPlane.Tests/LoginEndpointTests.cs) · [ConsoleServingTests](../../tests/unit/Boundwright.ControlPlane.Tests/ConsoleServingTests.cs) · [LoginPage.test.tsx](../../src/Boundwright.Console/src/test/LoginPage.test.tsx) · [TaskDetailPage.test.tsx](../../src/Boundwright.Console/src/test/TaskDetailPage.test.tsx) · [ProjectScopingTests](../../tests/unit/Boundwright.ControlPlane.Tests/ProjectScopingTests.cs). Not implemented: `GET /v1/projects` and the project picker, and the confirmation row — follow-ups, not this record. The SPEC §12.3 rows for both endpoints are in [#170](https://github.com/boundwright/Boundwright/issues/170) |

## Context

[SPEC §21.1](../../SPEC.md#211-lifecycle-implementation-order) puts the human interface at step 5 and
[§16.10](../../SPEC.md#1610-telegram-and-ui) says what a surface shows and which actions it may
offer, but nothing said what the surface *is*. Four choices are expensive to reverse once a component
is written against them: where the surface lives, how it authenticates, how a confirmation binds to an
actor and a command, and whether an operator sees one project or many.

Three facts constrain the answer:

- The console already exists and is served by the Control Plane from `wwwroot`, so API and SPA share
  one origin and one deployment ([`images/control-plane`](../../images/control-plane/Dockerfile)). It
  reads a project's tasks, a run's timeline, its events, its command delivery, and the actions
  `GET /v1/agent-runs/{id}/command-permissions` allows.
- [ADR-0003](0003-development-jwt-authentication.md) registers no authentication scheme outside
  Development, and [ADR-0048](0048-console-session-cookie.md) put the Development token in an
  `HttpOnly` cookie so the page never holds it. A production issuer is still deferred.
- [ADR-0030](0030-project-binding-and-scoped-run-reads.md) made a token name **exactly one** project
  and refuse a token naming more, and it deliberately left "listing a project" out of scope because
  nothing read a project collection. The Telegram flow [#96](https://github.com/boundwright/Boundwright/issues/96)
  describes — an operator instructs the bot, the bot resolves which project the instruction belongs to —
  needs that list.

## Decision

### Question 1 — where the surface lives: the SPA, at the Control Plane's origin

The console is a React/TypeScript SPA built into the Control Plane image and served from the same
origin as `/v1`. It calls the API with the session cookie and holds no token of its own. A
server-rendered BFF inside the Control Plane was rejected because it buys nothing the cookie does not:
the API and the template renderer would still be one process, and a second rendering path is a second
place a state machine rule can be mis-rendered. Telegram-only with a read-only web view was rejected
because [§16.10](../../SPEC.md#1610-telegram-and-ui) requires a surface that shows `Accepted` against
`Applied`, observed against self-reported, and stale metrics — a distinction a chat message cannot
carry.

The choice preserves [§7](../../SPEC.md#7-deployment-topology-and-sizing)'s statelessness: the SPA
holds no server-side session, every read is a Control Plane request, and a second instance behind a
load balancer serves the same files and answers the same queries. There is no sticky routing and no
in-process cache the console depends on.

### Question 2 — how it authenticates: one Identity row, one `HttpOnly` cookie

A console operator is a row in `control_plane.users`, an ASP.NET Core Identity user
([ADR-0047](0047-console-users-in-identity.md)), created by the host's own `users` verb.
`POST /v1/auth/login` verifies the password through `UserManager`, signs a Development-key token whose
`sub` is the row's `ActorId`, whose `project` is the row's, and whose `capabilities` are the row's, and
sets it as an `HttpOnly`, `SameSite=Lax` cookie the page never reads
([ADR-0048](0048-console-session-cookie.md)). The request cannot name any of those three values.

**The production issuer stays deferred, and this record names what replaces it rather than inventing
it.** Outside Development the login endpoint is unavailable and no scheme is registered, so every
authenticated surface — console and Telegram alike — is refused rather than accepted by a fallback
([ADR-0003](0003-development-jwt-authentication.md)). A production issuer must supply the same three
claims: `sub` equal to a `control_plane.users.ActorId`, exactly one `project`, and a `capabilities`
set in the closed vocabulary of [ADR-0031](0031-capabilities-as-authorization-policies.md). Nothing
about this ADR changes when that issuer arrives, which is why it does not block the surface.

A Telegram-originated call is authenticated the same way, in two steps the adapter record decides:
the bot host presents its own credential (the *channel*), and the sender's numeric id is an
**attested** attribute only that credential can vouch for — never a client-supplied actor. The actor
recorded on the change is the human the numeric id maps to, resolved against
`projects.OwnerActorId` ([ADR-0051](0051-telegram-adapter.md)).

### Question 3 — how a confirmation binds: a durable single-use row over a nonce

The console today confirms with a dialog bound to the command and the authenticated actor
(`TaskDetailPage.test.tsx`). That is a *browser* confirmation: it dies with the page, it cannot be
shown in a chat, and nothing stops the same intent being confirmed twice on two surfaces. So a
consequential action submitted from a surface is confirmed against a **row**, not against a message
that says "yes":

- A new table holds `ConfirmationId`, `ActorId`, `Decision`, `TargetKind`, `TargetId`, `PayloadHash`,
  `Payload`, `NonceHash`, `CreatedAt`, `ExpiresAt`, and `ConsumedAt`, with a filtered unique index on
  `NonceHash` where `ConsumedAt IS NULL`, so a confirm is single-use as a database guarantee and not as
  an application check. `Decision` is a closed vocabulary in `Contracts` for the same reason a reason
  code is, and it is not limited to run commands: a consequential command names its run as the target,
  while a Telegram task creation names its project as `TargetId` and keeps the proposed repository URL
  and branch in `Payload` — where `PayloadHash` proves the row was not edited between prepare and
  consume. The physical table name is the work's choice, not this record's; the columns and the index
  are what this decides.
- A surface that needs confirmation asks the platform to *prepare* the action; the platform persists
  the row and returns the nonce and its expiry. The confirmation card carries **the nonce, nothing
  else** — not the decision, not the target, not the payload. Telegram's `callback_data` is 64 bytes,
  so a nonce is compact and the row is the only place the action lives.
- **The nonce comes from a cryptographic random source: at least 128 bits from
  `RandomNumberGenerator`, never `Random`, a timestamp, or a counter**, base64url-encoded so it fits
  `callback_data`. Only its hash is stored (`NonceHash`), for the same reason
  [`AttemptToken`](../../src/Boundwright.Contracts/Llm/AttemptToken.cs) stores a hash rather than the
  credential. Four properties are often collapsed into "the nonce is secure"; they are separate and
  each is enforced by a different mechanism:

  | Property | What it stops | How it is enforced |
  | --- | --- | --- |
  | **Unpredictability** | guessing a live nonce | ≥128 bits from a CSPRNG |
  | **Database uniqueness** | two live challenges sharing a nonce | filtered unique index on `NonceHash` where `ConsumedAt IS NULL` |
  | **Actor binding** | a stranger using a forwarded card | the row's `ActorId`, compared at consume |
  | **Atomic single-use** | a replay racing the first tap | `UPDATE … SET ConsumedAt = now() WHERE NonceHash = @h AND ConsumedAt IS NULL` in the same transaction as the action |

  Entropy alone does not make a challenge single-use, uniqueness alone does not make it unguessable, and
  neither binds it to a person. A missing property is a distinct bug, so a test asserts each one
  rather than the combination.
- Consuming the nonce is one statement that sets `ConsumedAt` under the same lock that performs the
  action, so a replayed tap is refused rather than performed twice. An expired nonce is refused, never
  silently re-issued as the same action.
- **A tap by anyone other than the row's `ActorId` is refused and does not consume the row.** The row
  names the intended actor, so a card forwarded into another chat does nothing for the forwarder and
  leaves the intended actor's challenge intact until it expires. That is actor binding doing its job;
  it is not the nonce's entropy and not its uniqueness, and neither of those can substitute for it.
- **A consume by the intended actor that then fails a revalidation *does* consume.** The challenge was
  answered by the person it was prepared for, so leaving it live would let the same card be retried
  until the authority it lacked returns; the actor must ask for a new challenge instead. This is the
  difference between "not your card" (refused, not consumed) and "your card, but the world changed"
  (refused, consumed).

**Not every write is confirmed.** A command that is fully determined by the caller is not: Telegram's
`/implement <project-alias> <reference>` creates a `Proposed` task and schedules nothing, so the intent is
explicit and there is no irreversible effect to confirm. Confirmation exists for where the platform
chose on the operator's behalf — a model-inferred proposal — and for the consequential `AgentCommandType`
rows below. [ADR-0051](0051-telegram-adapter.md) ("Confirmation semantics") owns that line; this record
owns the row that proves a confirmation happened.

A confirmation proves *who* asked for the action; it is not an authorization decision — which is why
consumption **revalidates** current authority over the row's pinned project, and why a prepared row
goes stale when that authority, the target's state, or the pinned repository and branch change.
[ADR-0051](0051-telegram-adapter.md) ("Confirmation semantics") owns the per-field staleness list and
the difference between a nonce's uniqueness and its atomic conditional consume; this record owns the
row. The capability
gate ([ADR-0031](0031-capabilities-as-authorization-policies.md)) runs on the submit as it always
did, and an audit row for an allow still joins the mutation ([ADR-0034](0034-durable-audit-trail.md)).
This matters: [§16.10](../../SPEC.md#1610-telegram-and-ui)'s "Kill during a security incident may be
initiated by automated policy without user confirmation" is not an exception to this rule, because an
automated policy has no nonce to consume and is authorized by its own capability.

### Question 4 — many projects per operator, one per action

An **operator owns many projects**; an **action happens in exactly one**. The two are different
statements and this is the change [ADR-0030](0030-project-binding-and-scoped-run-reads.md) needs:

- `projects.OwnerActorId` already allows one actor to own several rows. Nothing in this decision
  changes what a project is, who may create one, or how a run binds to it.
- A token still names **exactly one** project, and a run, task, or command still belongs to it. The
  superseded part of [ADR-0030](0030-project-binding-and-scoped-run-reads.md) is only "listing a
  project is out of scope": a surface must now show the operator its projects, so
  `GET /v1/projects` returns the projects the caller owns, cursor-paged, and **only** those. It is a
  read of the caller's own rows, so it needs no platform-wide capability — the platform-wide `workers`
  and `metrics` gates ([ADR-0033](0033-worker-list-is-a-platform-wide-read.md)) exist because those
  reads cross tenants, which this one cannot.

  The endpoint is an addition to [§12.3](../../SPEC.md#123-control-plane-api--agent-runs)'s table.
  [ADR-0030](0030-project-binding-and-scoped-run-reads.md) is what said listing was out of scope, so
  this record supersedes that clause; the endpoint's SPEC §12.3 row is added in
  [#170](https://github.com/boundwright/Boundwright/issues/170), rather than asserted here as
  existing contract.

- Selection happens **before** the token is minted, not per request. `POST /v1/auth/login` keeps its
  current shape: `{ username, password }` and nothing else, with the project coming from the user row,
  so [§12.3](../../SPEC.md#123-control-plane-api--agent-runs)'s "the request cannot name any of them"
  still holds for the credential exchange. Choosing a different project is a **separate** call,
  `POST /v1/auth/session/project`, which takes a project id as a *request* and mints a new cookie only
  after `FindOwnedAsync` proves the caller owns it — exactly the claim-as-request-not-grant rule
  [ADR-0030](0030-project-binding-and-scoped-run-reads.md) applies to a token's `project` claim. The
  user row's project stays the default a plain sign-in lands on, and the endpoint is a second row in
  [§12.3](../../SPEC.md#123-control-plane-api--agent-runs)'s table, added in
  [#170](https://github.com/boundwright/Boundwright/issues/170).

  So [ADR-0030](0030-project-binding-and-scoped-run-reads.md)'s "exactly one `project` claim", and
  every store's project predicate, are untouched. The console shows the picker after sign-in and
  re-mints on a change; the Telegram adapter resolves the project from the confirmed proposal, and
  `(chat, project)` binding ([ADR-0051](0051-telegram-adapter.md)).
- A caller with no project, or a token naming a project it does not own, is still refused exactly as
  [ADR-0030](0030-project-binding-and-scoped-run-reads.md) says. Selection adds a way to choose a
  project; it does not add a way to act in one the caller does not own.

**A stale tab cannot act in the project it was not signed into.** The cookie is shared by every tab of
one origin, so switching project in tab A changes the session tab B submits under — a real hazard, and
the reason the project is not simply read from the cookie at submit time:

- The console keeps the project it opened with in its own state and sends it on every mutation that
  names or implies a project (`POST /v1/projects/{projectId}/tasks`, `POST /v1/agent-runs`, a command
  submission, a confirmation consume).
- **The server compares that value with the session's `project` claim on every such mutation** and
  refuses a mismatch `409` with `reason: ProjectMismatch` — not `403`, because the caller *is*
  authenticated and *may* act in the named project; the session is simply for a different one. The
  console responds by re-reading `GET /v1/auth/me` and asking the operator to confirm the action again
  in the project it has actually become.
- The check is server-side because a tab is client state and client state is not a guard. A read needs
  no such check — it is already scoped by the token's project — so this adds a predicate to writes
  only, where a wrong-project action is a tenant error rather than a stale view.
- A confirmation prepared in tab A and consumed in tab B after a switch therefore fails twice over:
  the `ProjectMismatch` gate, and the consumption-time revalidation in [ADR-0051](0051-telegram-adapter.md)
  ("Confirmation semantics") which re-derives authority for the row's pinned project. Either refusal
  is enough; both existing is deliberate.

Multi-project **reads in one view** — one timeline spanning two projects — is not decided here and is
not a small extension: it would need a project list on every read predicate. It is a SPEC change, not
a second opinion in this ADR.

### What the console is not

- Not an IDE ([§4](../../SPEC.md#4-out-of-scope)). It shows a run; it does not edit a workspace.
- Not a deployment tool ([§3](../../SPEC.md#3-required-properties)). The platform never ships to
  production, so there is no deploy button to design.
- Not a second authorization authority. It renders
  `GET /v1/agent-runs/{id}/command-permissions` instead of deriving availability from a state, and a
  capability it lacks is refused by the API, not hidden by a disabled button ([ADR-0035](0035-command-permission-read.md)).

## Consequences

- The console keeps one origin and one image; no second host, no ingress, no CORS policy.
- `GET /v1/projects` is new work with a store, a page shape, and tests. Until it exists, "many
  projects per operator" is true of the data and not yet reachable from a surface.
- The confirmation row is new work. Until it exists, the console keeps its current dialog, which the
  API cannot verify: a caller that skips the dialog submits the same command and the audit row records
  the same actor. The row is what makes the confirmation a fact the server holds rather than a
  courtesy the client performs.
- A production issuer becomes a smaller, later decision: it must supply three claims, and both
  surfaces already consume exactly those.
- The risk list, cheapest to revisit first:

  | Decision                     | What breaks if it moves later                                                                                                                                    |
  | ---------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------- |
  | Q1 surface placement         | A second host and an ingress; the console's tests and image build change. Survivable.                                                                            |
  | Q3 confirmation binding      | Cards already in chat carry nonces the new row cannot resolve; they expire, so the cost is bounded.                                                              |
  | Q2 authentication model      | Every surface re-authenticates; the cookie and the claims are already the contract a production issuer must meet, so the row is stable.                           |
  | **Q4 many projects, one per action** | **Most expensive.** A token that names a project is in every store predicate, every migration's index, and every test fixture; changing it re-opens [ADR-0030](0030-project-binding-and-scoped-run-reads.md) across the Control Plane. |

## Verification

Implemented and tested: sign-in mints a cookie with no token in the body and the cookie alone
authenticates a capability-gated write (`LoginEndpointTests`); the Control Plane serves the built SPA
from its own origin (`ConsoleServingTests`); the console signs in from `/v1/auth/me`, stores nothing,
and its confirmation dialog binds to the command and the authenticated actor and declines without
submitting (`LoginPage.test.tsx`, `TaskDetailPage.test.tsx`); a run in another project is `404` for
every read and write (`ProjectScopingTests`).

Not implemented, so this record does not claim it works; each row is a future gate:

| Claim | The test that would prove it |
| --- | --- |
| `GET /v1/projects` lists only the caller's own projects, cursor-paged | `ProjectScopingTests`-style: two actors, one list each, no cross-tenant row |
| Switching project re-mints only for an owned project | `POST /v1/auth/session/project` with an owned id is `200` and a new cookie; an unowned id is `403` and no cookie |
| A stale tab cannot act in the session's project | A mutation carrying a project other than the cookie's is `409 ProjectMismatch`; the same mutation with the matching project succeeds |
| A nonce is unpredictable, ≥128 bits, and stored only as a hash | A generated nonce is base64url of at least 16 CSPRNG bytes; no row stores the raw value; two challenges cannot collide (filtered unique index) |
| A confirmation is single-use, expiring, and revalidated | Two consumes of one nonce: the second is `409`; a consume after expiry is `409`; a consume after an ownership change is `409` |
| A different actor's tap does not void the intended actor's challenge | A tap by another actor is `403`, the row stays unconsumed, and the intended actor can still consume it; a tap **by** the intended actor that fails revalidation is `409` and *does* consume it |

Each is follow-up work, not part of this record; the SPEC §12.3 rows are in
[#170](https://github.com/boundwright/Boundwright/issues/170). [§27](../../SPEC.md#27-contract-status)
is unchanged by this ADR; those issues are what turn a row there from `PoC` to `Implemented`.
