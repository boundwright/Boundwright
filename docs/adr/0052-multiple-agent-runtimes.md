# ADR-0052: Agent runtime, toolchain, authentication, and orchestration boundaries

|                  |                                                                                                                                                                                                                                                                                                                                                              |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (architecture; Codex adapter deferred)                                                                                                                                                                                                                                                                                                              |
| **Date**         | 2026-12-27                                                                                                                                                                                                                                                                                                                                                   |
| **Spec**         | [§16.3 Steering modes](../../SPEC.md#163-steering-modes) · [§16.7 Supervisor and runtime adapter](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) · [§21 Roadmap](../../SPEC.md#21-roadmap) · [§27 Contract status](../../SPEC.md#27-contract-status)          |
| **Related**      | [ADR-0029](0029-supervisor-fake-runtime-adapter.md) · [ADR-0041](0041-pi-rpc-runtime-adapter.md) · [ADR-0044](0044-supervisor-is-a-separate-image.md) · [ADR-0045](0045-lease-owner-and-supervisor-transport.md) · issue [#158](https://github.com/boundwright/Boundwright/issues/158) · issue [#159](https://github.com/boundwright/Boundwright/issues/159) |
| **Verification** | This ADR is verified by review of `IAgentRuntime`, `SupervisorRuntimeAdapterCatalog`, `FakeAgentRuntime`, and `PiRpcAgentRuntime`; no Codex adapter or image is introduced here.                                                                                                                                                                             |

## Context

Boundwright has two different kinds of agent concern that are easy to conflate:

1. The development toolchain is the image contract: shell, Git, GitHub CLI, language SDKs, test tools,
   `ripgrep`, and the selected coding engine binary. The image is also where the Pod's non-root and
   filesystem assumptions are made.
2. The runtime is the Supervisor contract: start one session, deliver an instruction, abort a turn,
   report status, relay structured events, wait for exit, and stop the session. The current seam is
   `IAgentRuntime`; Pi is its first real implementation and the fake remains the deterministic test
   implementation.

Authentication, task preparation, and orchestration are separate again. A runtime should not mint
credentials, decide which task revision is authoritative, or own the run lease. Those are platform
responsibilities. The runtime may consume a credential that the platform gives it, and it may report
facts that the Supervisor forwards, but it does not become the policy authority.

Codex has both an interactive terminal UI and non-interactive/structured surfaces. Its official
documentation describes `codex exec --json` as newline-delimited JSON, `codex app-server` as a
JSON-RPC protocol with a default `stdio` transport, and `thread/resume` for persisted threads
([CLI reference](https://developers.openai.com/codex/cli/reference/),
[App Server](https://developers.openai.com/codex/app-server/)). It also documents ChatGPT account
authentication and API-key authentication as different flows, and says that the app-server usage
surface is authentication-dependent. Those facts make Codex a plausible second runtime, but they do
not make it a drop-in Pi process protocol or prove that subscription-backed usage can be charged by
Boundwright's Gateway.

## Decision

### Five boundaries, with one direction of authority

The system keeps these boundaries explicit:

| Boundary                                 | Owns                                                                                                                                | Does not own                                                                                   |
| ---------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------- |
| Agent image / development toolchain      | Pinned runtime binary, common utilities, language tools, non-root user, writable runtime directories, and the executable entrypoint | A task's authorization, a lease, a provider credential, or a run outcome                       |
| `IAgentRuntime` adapter                  | Runtime-specific process/protocol translation, session lifecycle, runtime capability advertisement, and bounded event translation   | Credential minting/revocation, budget decisions, task preparation, or Kubernetes orchestration |
| Authentication                           | The selected credential flow and its secret storage boundary                                                                        | Which task is allowed, what code is changed, or whether the run may continue                   |
| Task preparation                         | Checkout/worktree, task and requirements revision, instructions, branch, environment, and workspace handoff                         | How Pi or Codex parses or executes the instruction                                             |
| Supervisor / Control Plane orchestration | Lease fencing, deadlines, commands, lifecycle transitions, budget policy, cleanup, and durable history                              | Runtime-specific assumptions such as Pi JSONL field names or Codex thread internals            |

The dependency direction is image → runtime process, task preparation → runtime start input, and
Supervisor/Control Plane → runtime adapter. Runtime output flows back through the adapter to the
Supervisor and then to the platform's fenced reports and durable records. No runtime is allowed to
reach around the adapter to claim a lease or call the Control Plane with a platform credential.

### Common contract versus runtime-specific capability

`IAgentRuntime` remains the common contract. It is intentionally small and capability-based:

- start and stop a session in a prepared workspace;
- deliver an instruction only in an advertised mode;
- abort a turn without claiming that provider billing stopped;
- report status and exit;
- relay bounded, source-labelled runtime events; and
- expose only capabilities the adapter can prove.

The adapter owns everything that is protocol-shaped: Pi's JSONL request/response correlation and
steering extension, or Codex's `exec` JSONL and app-server JSON-RPC/thread model. A capability is
advertised only when the adapter can preserve its semantics. In particular, a runtime's local
"resume" or "usage" feature is not automatically a platform resume or budget ledger feature.

This is an extension of the existing seam, not a replacement or a new runtime base class. The
existing `IAgentRuntime` was evaluated first: `AgentSupervisor` already composes only the interface,
`SupervisorRuntimeAdapterCatalog` is the single registration point, and `RuntimeCapabilities`
already makes optional behavior explicit. Extending the interface would force every adapter to
implement another engine's protocol. A shared base class would make Pi's process and JSONL mechanics
part of Codex. Therefore a future Codex implementation will be a new `CodexAgentRuntime :
IAgentRuntime` plus one catalog descriptor, with private collaborators for its own transport and
session state.

### Interactive and managed execution are different products

Interactive execution is operator-driven. The operator selects the runtime, sees the TUI, supplies
or approves authentication, and may resume an interactive session. A local `codex` invocation is
the reference shape: the official CLI reference describes the bare command as the interactive
terminal UI and separately documents `codex resume`.

Managed execution is Supervisor-driven. It is non-interactive, has a fixed prepared workspace and
credential scope, uses structured events, has bounded time and output, and ends through the
Supervisor's lifecycle rather than a terminal UI prompt. Codex `exec --json` and app-server over
`stdio` are candidate transports because their documented outputs are machine-readable. They are
not production integration until a Codex adapter proves start, steering, stop, exit, event bounds,
credential isolation, and honest failure behavior under `IAgentRuntime`.

Runtime selection is therefore explicit at the boundary:

- interactive mode selects `Pi` or `Codex` for the operator's process and may use that runtime's
  native session persistence;
- managed mode selects only a registered adapter that declares the required capabilities; and
- an unknown or unsupported selection fails closed. It never silently falls back to `Fake` or to a
  different runtime.

The current local development default remains `Fake`, and the current shipped real adapter remains
Pi. Production selection is deferred to the runtime declaration on the Agent definition / Job
template. When that is implemented, the Control Plane will validate the selected runtime against a
reviewed allowlist and the Worker will render the corresponding image by digest. A task or model
instruction must never select an image or runtime at execution time.

### Credentials belong to the platform boundary

The Control Plane owns attempt-scoped credentials, revocation, and the Gateway policy. The
Supervisor receives only the credential scope needed for the selected managed runtime, and the
adapter keeps it out of logs, event payloads, and general child environment. This is the Pi shape
recorded in ADR-0041: the attempt token is written to a per-session `models.json`, while the
upstream provider key is not passed to Pi.

Codex has two relevant authentication families. The official [Codex authentication
documentation](https://developers.openai.com/codex/auth/) describes ChatGPT sign-in with local
auth state and API-key authentication for programmatic execution. A
ChatGPT subscription credential is an account credential, not an attempt-scoped Gateway token. It
may authorize inference directly at Codex services and therefore cannot be treated as proof that
the Boundwright Gateway saw, metered, or revoked the request. The managed path must use a
platform-approved credential flow; subscription-backed auth is interactive-only until an approved
brokered design exists.

Credential ownership is consequently:

- interactive auth belongs to the operator's local runtime home and is never copied into a managed
  Pod;
- managed auth is minted and revoked by the platform, injected through the existing attempt-scoped
  secret path, and consumed only by the adapter/runtime process; and
- neither an image layer nor task text contains credentials.

Session persistence follows the same split. Interactive sessions may use Codex's local persisted
threads or Pi's local session behavior. Managed sessions are attempt-scoped process state. A
checkpoint or recovery creates a new attempt with new credentials and an explicit checkpoint
reference; it does not copy an auth file or assume a runtime's local session store is durable
platform state. If a future Codex adapter supports resume, it must validate the workspace,
requirements revision, credential scope, and runtime version before resuming.

### Sandbox compatibility is layered, not delegated

The Pod sandbox and NetworkPolicy remain the platform boundary for both engines: non-root execution,
no privileged mode, no host namespaces or Docker socket, default-deny network policy, and the
approved egress path are not runtime options.

Pi currently runs as a child/bridge process inside that boundary and does not add a second sandbox
contract to the `IAgentRuntime` interface. Codex additionally has its own command sandbox. OpenAI's
official description says that Linux Codex sandboxing uses bubblewrap and seccomp-bpf, with CLI
profiles such as read-only and workspace-write ([Inside the Codex sandbox](https://openai.com/index/inside-the-codex-sandbox/)).

That extra sandbox is useful defense in depth but is not a substitute for the Pod controls. The
Codex image and managed adapter must verify that the required bubblewrap/seccomp path is available
or deliberately select an externally sandboxed mode; they must never silently select Codex's
danger-full-access mode to make a run pass. A runtime's sandbox policy is configuration owned by
the Supervisor/Job, not by repository instructions or model output.

### Task preparation is runtime-neutral

The future `pi-task.sh`-equivalent is a task-preparation step, not a Pi or Codex launcher. It will:

1. materialize the approved task and requirements revision in the assigned workspace;
2. create or check out the required branch/worktree;
3. write the runtime-neutral instruction/context files and the allowed environment; and
4. return a prepared workspace descriptor to the selected runtime.

The runtime receives a prepared `AgentTask` and may add only its own protocol configuration. Pi may
consume the task through its RPC start shape; Codex may receive `-C`/`--cd`, a prompt, or an
app-server `thread/start` request. Neither runtime decides which revision was prepared, fetches
unapproved task text, or changes the branch policy. This keeps a toolchain/image change from
duplicating task semantics and keeps task text untrusted, as required by the platform contract.

## Runtime capability matrix

The matrix describes the current evidence and the managed decision. “Yes” for Codex means the
official surface exists; it does not mean Boundwright has an adapter for it.

| Capability                    | Pi (current managed adapter)                                                         | Codex (documented surface; adapter deferred)                                                                                              |
| ----------------------------- | ------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------- |
| Interactive mode              | Pi's terminal UI exists; the shipped Supervisor path uses Pi RPC rather than the TUI | Bare `codex` launches the TUI; operator-driven selection is suitable                                                                      |
| Non-interactive mode          | Pi RPC child/bridge process                                                          | `codex exec`; official docs describe JSON output with `--json`                                                                            |
| Structured events             | Pi RPC JSONL records are translated to bounded `RuntimeEvent` values                 | `exec --json` is JSONL; app-server is bidirectional JSON-RPC over stdio                                                                   |
| Session resume                | Not advertised by `PiRpcAgentRuntime`; a finished attempt is not resumed             | `codex resume` and app-server `thread/resume` exist, but managed resume requires new validation                                           |
| Usage reporting               | Not advertised; Gateway accounting remains the source of truth                       | App-server exposes account usage/rate-limit methods for supported authenticated accounts; normalization and API-key behavior are unproven |
| Auth model                    | Attempt-scoped Gateway token; upstream provider key is outside the agent             | ChatGPT account auth or API-key auth; only the platform-approved managed flow is eligible                                                 |
| Sandbox behavior              | Relies on the Pod sandbox and platform egress controls                               | Adds Codex's bubblewrap/seccomp command sandbox on Linux; Pod controls remain mandatory                                                   |
| Model/provider flexibility    | Provider/model are passed to the Gateway-backed Pi configuration                     | Supports Codex's documented providers/auth modes; Gateway compatibility is not yet demonstrated                                           |
| Credential refresh            | Platform revokes/mints attempt credentials around lifecycle transitions              | No managed refresh contract; ChatGPT subscription refresh cannot be treated as Gateway revocation                                         |
| Managed integration readiness | Implemented PoC adapter behind `IAgentRuntime`                                       | Not implemented; requires adapter, image, isolation probes, and a real managed smoke test                                                 |

## Consequences

- Pi and Codex can share a Supervisor contract without sharing process or authentication mechanics.
- The image issue (#159) can add a Codex base image without changing Pi's image or pretending that an
  image is an adapter.
- Interactive Codex subscription use remains useful for operators, but it is explicitly outside
  platform budget enforcement. If it is ever admitted to managed execution, the design must add an
  authoritative usage/charge path or state a revised accounting guarantee first.
- `RuntimeCapabilities` and the catalog remain the extension points. No speculative common process
  library, task script fork, or runtime-specific credential type is introduced by this ADR.
- Codex's persisted sessions, auth files, account usage, and local sandbox state are not durable
  Boundwright state. Managed recovery remains checkpoint-based and attempt-scoped.

## Deferred decisions and capabilities

- Codex `IAgentRuntime` adapter and its exact `exec` versus app-server transport.
- The production runtime declaration and image-by-digest selection on an Agent definition / Job.
- A Gateway-compatible Codex authentication mode that preserves attempt revocation and budget
  accounting.
- Whether managed Codex uses Codex's bubblewrap/seccomp sandbox in addition to the Pod sandbox, or
  uses an externally managed sandbox mode after an explicit compatibility test.
- A normalized usage event contract that can distinguish model token usage, ChatGPT subscription
  limits, and unavailable usage without charging guessed values.
- Session resume policy for managed runs, including checkpoint identity, runtime-version pin, and
  credential re-minting.

## Verification

The architectural claims are grounded in the existing source and these official Codex references:

- [Codex CLI reference](https://developers.openai.com/codex/cli/reference/) — interactive CLI,
  `exec`, `--json`, `resume`, sandbox flags, and `--cd`.
- [Codex App Server](https://developers.openai.com/codex/app-server/) — stdio JSON-RPC,
  structured notifications, thread resume, authentication surfaces, and account usage/rate-limit
  methods.
- [Inside the Codex sandbox](https://openai.com/index/inside-the-codex-sandbox/) — Linux
  bubblewrap and seccomp-bpf sandbox implementation.
- [OpenAI Codex repository](https://github.com/openai/codex) — the official open-source CLI
  repository and Apache-2.0 project surface.

No Codex binary, image, launcher, or Supervisor adapter is implemented by this ADR.
