# Run the agent image in a Pod

A recipe for driving the published `agent-pi-dotnet` image inside Kubernetes, for the things a
`docker run` cannot check: the Pod security context, the non-root uid, a mounted workspace, and
reaching a model provider from inside a container network.

This is **not** part of the platform. Attempt namespaces are created by the Worker from a fixed
template ([ADR-0028](../../docs/adr/0028-worker-workspace-reconciler.md)), so a Pod in the chart
would make every attempt a Git change. `examples/` is the place [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach)
reserves for a runnable recipe.

| File | Purpose |
| --- | --- |
| `pod.yaml` | The Pod. `args` is the container command. |
| `start.sh` | Applies it and enters a mode; supports multiple instances, task modes, and Pi/Codex selection. |
| `runtime.sh` | Small runtime adapter shared by the launcher; validates runtime/toolchain pairs and safety flags. |
| `task-session.sh` | One prepared Pi session: role prompt, task file, fresh or resumed session. |
| `pi-context.sh` | Copies the system-prompt addendum into the session: shared, one role, and the limits fallback. |
| `prompts/` | The prompt text: `shared.md`, `limits.md`, and `roles/{developer,reviewer}.md`. Edit these. |
| `pi-task.sh` | Fetches the task's fields with `gh --json`, bounded, outside the checkout. |
| `check.sh` | Runs the validation this container can do; one line per step, logs outside the tree. |
| `usage-report.sh` | Token, tool-call, and compaction totals from Pi's own session files. |

## Prerequisites

```bash
kubectl config get-contexts                      # a cluster with a node Ready
curl -s http://localhost:11434/api/tags >/dev/null && echo ollama ok
```

`start.sh` uses whatever kubectl context is current, so it acts on the cluster you are already
pointed at; `CONTEXT=<name> ./start.sh …` overrides it, and `docker-desktop` is the fallback when
the kubeconfig has no current context. The model provider points at Ollama on the host, one line in
`pod.yaml`; change it for your machine.

The image is private, so the kubelet needs its own credential. `pod.yaml` references a pull secret
named `agent-registry`; create it once, from the `gh` login you already have:

```bash
kubectl create secret docker-registry agent-registry --docker-server=ghcr.io \
  --docker-username="$(gh api user --jq .login)" --docker-password="$(gh auth token)"
```

For a Lima/K3s cluster, point the interactive launcher at Lima's host gateway instead of Docker
Desktop's hostname:

```bash
ALLOW_HOST_NETWORK=1 PI_BASE_URL=http://host.lima.internal:11434/v1 ./start.sh chat
```

The same override applies to task modes such as `reviewer`. `ALLOW_HOST_NETWORK=1` is a local Lima-only
exception: it lets this interactive example reach Ollama when the Lima CNI cannot route to the host-only
address. Keep it unset for normal cluster use; the tracked Pod manifest has `hostNetwork` disabled.

A missing secret is not fatal at admission — the Pod starts only if the node already holds the
image — so the symptom is a Pod stuck in `ImagePullBackOff` with `401 Unauthorized` in
`kubectl describe pod`. `delete all` does not remove this secret, because it is yours rather than
the example's.

`pod.yaml` names the image by **digest**, not by tag, so two runs of the same file fetch the same
bytes — not that the digest survives forever. GHCR prunes untagged versions, so an old pin can
fail with `not found` (or an anonymous `401`) long after it worked. Re-pin when that happens:

```bash
docker buildx imagetools inspect ghcr.io/boundwright/boundwright/agent-pi-dotnet:latest | grep Digest
# then replace the pin in pod.yaml — the index digest, not a per-architecture one
```

## Credentials — two Secrets, both from your own config

`pod.yaml` carries no personal data. It references two Secrets, both `optional: true` so the
example still starts before they exist:

```yaml
      envFrom:
        - secretRef: { name: agent-git, optional: true }     # GIT_AUTHOR_NAME, GIT_AUTHOR_EMAIL
        - secretRef: { name: agent-github, optional: true }  # GITHUB_TOKEN
```

Create them straight from what you already have, so nothing is retyped and nothing lands in a file:

```bash
# Commit identity, from your global git config.
kubectl create secret generic agent-git \
  --from-env-file=<(printf 'GIT_AUTHOR_NAME=%s\nGIT_AUTHOR_EMAIL=%s\n' \
      "$(git config --global user.name)" "$(git config --global user.email)")

# Repository access, from the token gh already holds.
kubectl create secret generic agent-github \
  --from-env-file=<(printf 'GITHUB_TOKEN=%s\n' "$(gh auth token)")
```

`--from-env-file`, never `--from-file` or `--from-literal`: a file adds a trailing newline to the
token and `gh` then reports an authentication failure that looks like a bad token.

Without the identity, the container still starts and the entrypoint logs:

```
[entrypoint] GIT_AUTHOR_NAME/GIT_AUTHOR_EMAIL are not set; git will refuse to commit until they are
```

`git commit` then fails with *"Please tell me who you are"* — at the first commit, not at startup.
Without `GITHUB_TOKEN`, `git` and `gh` reach only public repositories.

Both are read from the environment by the entrypoint, which sets `git config --global user.name`
and `user.email` and wires the token into a git credential helper. The token deliberately stays in
the agent's environment, so a command the model runs can read it — an installation token scoped to
one repository in the platform, your own token here.

## Runtime and toolchain selection

The launcher defaults to the existing Pi/.NET workflow. Select the runtime and language toolchain
independently; CLI options override environment defaults:

```bash
./start.sh chat --agent pi --stack dotnet
./start.sh chat --agent codex --stack dotnet
./start.sh developer 123 --agent codex --stack java
BOUNDWRIGHT_AGENT=codex BOUNDWRIGHT_STACK=java ./start.sh reviewer 136
```

The selected runtime and stack are part of the Pod name and label, so a Pi Pod is never reused for
Codex or for a different toolchain. Each pair uses its own immutable image reference. Pi/.NET uses
the digest in `pod.yaml`; set `BOUNDWRIGHT_<AGENT>_<STACK>_IMAGE` to a digest-pinned image for the
other pairs, for example:

```bash
BOUNDWRIGHT_CODEX_DOTNET_IMAGE=ghcr.io/boundwright/boundwright/agent-codex-dotnet@sha256:<index-digest> \
  ./start.sh chat --agent codex --stack dotnet
```

Codex is launched with `--sandbox workspace-write --ask-for-approval on-request`. The launcher never
enables danger-full-access or bypasses approvals. Codex discovers repository `AGENTS.md` files itself;
the task runner passes only the shared role and bounded task context, so repository instructions are
not copied into the initial prompt twice. Codex `rpc` is intentionally refused because Pi RPC is not
a Codex protocol. `RESUMED=1` is intentionally refused for Codex task modes: the pinned CLI can resume
by session id or most-recent session, but cannot prove that a saved session belongs to the requested
repository, role, task, and intent. Codex starts a fresh task session with refreshed context instead;
authentication remains in `CODEX_HOME` and is independent of task state.

Plain Codex chat receives the image's container limits through `$CODEX_HOME/AGENTS.md`, the supported
global instruction location. An existing operator file is preserved and the bounded note block is
appended once; repository `AGENTS.md` files are never modified. The note states that Docker,
PostgreSQL, and Testcontainers are unavailable.

`once` remains the Pi/.NET smoke path. Other runtime/toolchain combinations are refused before any
Kubernetes mutation because the one-shot probe is intentionally not a paid Codex or Java call.

For interactive authentication, mount only a dedicated writable `CODEX_HOME` (the image sets it to
`/home/agent/.codex`) rather than the operator's complete home directory. Use the Codex-supported
OAuth flow for ChatGPT account access, or pipe an API key to `codex login --with-api-key`; use
`CODEX_API_KEY` only for supported non-interactive commands. Check status with `codex auth status`
where available, and rotate with `codex logout` followed by login. Never put credentials in the
image, Pod manifest, command arguments, task prompt, or repository. ChatGPT subscription auth bypasses
the LLM Gateway's token accounting and is therefore for trusted interactive development, not an
implicit production credential.

## Modes

```bash
./start.sh chat     # idle pod, then Pi's TUI — ready to type
./start.sh once     # one-shot run: print the logs, then delete the Pod (KEEP=1 to inspect)
./start.sh          # idle pod, then a prepared shell (kubectl exec)
./start.sh rpc      # idle pod, then Pi RPC on stdin
./start.sh list     # the pods this example owns, with their phase
./start.sh delete [all]
CONTEXT=microk8s ./start.sh
./start.sh help     # every call, with what each is for; also printed by a bad mode
```

Four task modes prepare a real piece of work instead of opening a blank session — see
[Task modes](#task-modes).

`once` deletes its Pod after printing the logs. A bare Pod has **no garbage collector** — unlike a
`Job`, it keeps its terminal `Completed` phase forever — so without this every smoke test would
leave a row behind. `KEEP=1 ./start.sh once` keeps it so the filesystem can be inspected.

Every mode restores the environment the entrypoint exported: `PI_CODING_AGENT_DIR` so `pi` finds
its models, and `GH_TOKEN` plus the git credential helper so `gh` and `git push` work. `kubectl
exec` starts a new process from the pod spec and inherits none of it — which is why a bare
`kubectl exec … -- pi` reports no models and a push asks for a username.

## Task modes

The four modes that do work, rather than give you a shell:

```bash
./start.sh developer 123      # issue #123 -> branch, change, tests, pull request
./start.sh reviewer 136       # PR #136 -> one review with inline findings
./start.sh fix 136            # apply the previous review's findings on the PR's branch
./start.sh re-review 136      # verify the fixes; incremental when the previous SHA is an ancestor
./start.sh re-review 136 --full   # force a full review
./start.sh clean 136          # remove the prepared task text and session files for #136
INSTANCE=2 ./start.sh clean 136   # only that instance's Pod
```

Each gets its own Pod and its own `/workspace`, so two developers cannot share a checkout.

**The task modes need a checkout.** `pod.yaml` mounts an `emptyDir`, so the Pod starts empty; without
a repository the task cannot be fetched and the session opens with role instructions only. Point the
Pod at one, in `pod.yaml`:

```yaml
        - { name: REPOSITORY_URL,    value: "https://github.com/boundwright/boundwright.git" }
        - { name: REPOSITORY_BRANCH, value: "main" }   # optional; the remote default otherwise
```

The entrypoint clones once and reuses the checkout afterwards, so a restart keeps the previous
round's work. `gh` reaches the repository through the remote the clone leaves behind, which is also how
`pi-task.sh` knows which project to read. A **fresh
session is the default** — continuing a conversation about different code carries its stale
conclusions into the new task. `RESUMED=1 ./start.sh developer 123` resumes that task's previous
session, which is what you want when a terminal died, not when the task changed.

### Naming a task in any repository

A bare number means "in the repository this pod holds". Every other form names a task **anywhere**,
which is what makes the workflow usable on a project other than this one:

```bash
./start.sh reviewer 136                                         # this pod's repository
./start.sh reviewer '#136'                                      # the same
./start.sh developer https://github.com/other/project/issues/42  # that project's issue
./start.sh re-review https://github.com/other/project/pull/42    # that project's pull request
./start.sh fix other/project#42                                  # the same, short form
```

A URL or an `owner/repo#n` reference reaches the Pod as `REPOSITORY_URL` and `GH_REPO`, so the pod
clones **that** repository and `gh` reads it — not whatever `pod.yaml` defaulted to. A reference that is
neither a number nor GitHub (`https://gitlab.com/…`, `owner/repo#x`) is refused rather than guessed at,
because reviewing the wrong repository is the one substitution worth refusing outright.

Two consequences worth knowing before using the URL form:

- A reused Pod that holds a **different** repository refuses the task (exit `5`) and names both ways
  forward: a fresh Pod, or `BOUNDWRIGHT_REPLACE_CHECKOUT=1` to consent to replacing its checkout. Without
  the flag nothing is deleted — a Pod's environment is fixed at creation, so it cannot be re-pointed, and
  the one action that could destroy work nobody can recover is the one this does not take. A fresh Pod
  per task makes this a non-issue; it only matters when you set `INSTANCE`.
- The instance is still allocated per run, so a URL task and a bare-number task never share a workspace.

### What a task mode does before the model starts

Three things, deterministically, so the first model turn is already about the work:

1. **Prints the limits.** `check.sh list` names the projects this container runs and the two it
   delegates, and whether a Docker daemon is reachable. The same facts are in the system prompt, so
   the model does not discover them by failing.
2. **Fetches the task.** `pi-task.sh` makes bounded `gh --json` calls — the issue's body and recent
   comments, or the PR's head SHA, changed files, linked issues, and previous reviews — and writes a
   single `task.md`. It does **not** preload the diff, the specification, or the commit history: those
   cost the most and are the most often wasted. Truncation is marked in the file, with the path to the
   full text.
3. **Writes the role prompt.** `pi-context.sh` copies the text from `prompts/` into a `0700`
   directory: `shared.md` (what this session should know that the checkout does not say, ~680 tokens),
   `roles/<role>.md` (~440), and `limits.md`. The text lives in files you can read, diff, and
   spell-check on their own — the script only copies, so a prompt edit never means editing shell.
   `limits.md` is always written; `task-session.sh` decides whether Pi receives it, which it does only
   when the image does not already carry the same facts. They reach Pi through
   `--append-system-prompt <path>`, so Pi's own system prompt, its tool guidance, and `AGENTS.md`
   through context-file discovery all remain — the addendum replaces nothing.

   The container's **limits** — no Docker daemon, no PostgreSQL — are not in that prompt. They belong
   to the image, in [images/agent-pi/container-notes.md](../../images/agent-pi/container-notes.md),
   which the entrypoint installs as `<agent-dir>/AGENTS.md`: a Pi context file that applies to every
   working directory, so a developer of any other repository is told the same thing without editing
   that repository. `task-session.sh` checks whether that file is present and, only when it is not,
   appends a fallback paragraph. The pinned digest now carries it, so that path is dormant for the
   example as written; it still runs for a supplied `PI_CODING_AGENT_DIR`, and for an older digest if
   you re-pin backwards.

```
/tmp/boundwright-sessions/reviewer-136-review/
├── prompt/shared.md       the container's limits and working rules
├── prompt/role.md         the reviewer's instructions
├── task.md                the prepared task, as the first user message
├── data/                  full gh responses, for the parts task.md truncated
└── sessions/              Pi's own session files (only these are measurable)
```

Nothing is written into the checkout, so `git status` after a session shows only what the model did.

### Developer, reviewer, fix, re-review

- **developer** reads the issue's acceptance criteria, branches `issue-<n>-<slug>`, implements, runs
  `check.sh all`, and opens the PR from the repository template.
- **reviewer** fetches `refs/pull/<n>/head`, checks **that** revision out into a detached worktree under
  the session's state directory, reviews it against the criteria, and takes CI's check for **that SHA**
  as the evidence for what the container cannot run. The session exports `TASK_REVIEW_TREE`, so
  `check.sh` builds the reviewed tree rather than the default branch — a gate on the wrong tree is
  worse than no gate, because it looks like evidence. The ancestry test for an incremental re-review
  reads the same fetch, which is why it can succeed at all.
- **fix** reads the same review history — bodies **and** the inline findings, which is where this
  repository's reviews actually put their work — but is told it is not a review: it applies the
  findings to the PR's branch and pushes. A first review fetches no threads, because it has no
  previous findings to read.
- **re-review** checks whether the previous findings are fixed at the new head. It reads only the
  intervening change (`git diff <prev-sha>..<head>`) when the previous SHA is an ancestor, and
  **falls back to a full review** — saying which reason applied — when the previous review is
  unavailable, the SHA is not an ancestor, the base moved under it, or the requirements changed. A
  stale approval and a stale CI result are never reused.

### Review threads: one paginated source, with honest coverage

`fix` and `re-review` page GitHub's GraphQL `reviewThreads` rather than reading the REST comment list.
GraphQL is the only view that carries resolution and outdated state, and one source means the open
count the incremental decision uses and the list the session works cannot disagree.

- Every page is fetched (`first: 100`, up to a page bound), so a pull request with more than 100
  threads over several review rounds is prepared whole rather than from a first page.
- Each rendered thread carries its id, location, author, the revision it is anchored to, the finding
  body, and up to three replies. Unresolved threads are the list; resolved ones are summarized by
  count, and their detail stays in `<state>/data/review-threads.jsonl` (outside the checkout) rather
  than in the prompt.
- An outdated thread is **labelled**, not dropped: the code moved, not the finding.
- A GraphQL failure — including an HTTP 200 with an `errors` array — is reported as **incomplete
  coverage** with a conservative instruction, never as "no findings". A successful empty query says
  the list is genuinely empty. Hitting the page bound is reported as a **partial** list, and a partial
  list cannot bound the open work list, so the incremental decision falls back to a full review.
- The rendered list is bounded like every other section: beyond the bound, the omitted count is
  stated and the missing threads are in the data file.

## Validating in the container

```bash
./examples/agent-pi-dotnet/check.sh all       # build, runnable tests, format, analyzers
./examples/agent-pi-dotnet/check.sh list      # what runs here and what is delegated
./examples/agent-pi-dotnet/check.sh log build # the full log of the last build, on demand
```

Measured, not assumed: of the six test projects, the four whose sources never reference PostgreSQL or
Testcontainers run here — `Contracts`, `Integrations`, `Worker`, `Supervisor`. `ControlPlane` and
`LlmGateway` use Testcontainers and need a Docker daemon, so they are **delegated to CI** and reported
as delegated. A passing local run is evidence for the half it ran.

The helper prints one line per step and keeps the full log in `${TMPDIR:-/tmp}/boundwright-check-<uid>`
— not in `artifacts/`, not in the working tree. A failing step prints its error lines and the `log`
command that yields the rest, so reading a failure does not mean reading the whole build. Exit codes
are the commands' own.

## Measuring a run

```bash
# Inside the pod (or from a directory that holds a copy of the sessions):
./usage-report.sh                 # every session under /tmp/boundwright-sessions
./usage-report.sh --json          # one JSON object per session

# One task only, from the host, after copying its sessions out:
kubectl cp agent-pi-dotnet-1:/tmp/boundwright-sessions/developer-123-review ./123
./usage-report.sh --session-dir ./123/sessions
```

The default matches the producer: `task-session.sh` writes
`/tmp/boundwright-sessions/<role>-<n>[-<intent>]/sessions`. Sessions started with `chat` use Pi's own
default directory instead, so measure a task mode or pass `--session-dir`.

Everything comes from Pi's own session files; nothing is estimated and no prompt text is printed.
`rpc` and `once` run with `--no-session` and cannot be measured — that is stated rather than guessed.

### Comparing the two workflows

The comparison is a procedure, not a claim. Run it with the same model, the same task, and a warm
provider cache, because a cold cache moves `in` more than any prompt change does.

```bash
# Baseline: the old way — a blank chat, the task described by hand.
./start.sh chat                       # "Implement issue 123. Read AGENTS.md…" etc., then work
./start.sh clean 123                  # then read the session's numbers

# New: the prepared role session.
./start.sh developer 123
./usage-report.sh --session-dir /tmp/boundwright-sessions/developer-123-review/sessions
```

Three tasks make a useful set, and they are the ones the workflow targets: a **first
implementation** (`developer 123`), a **first review** (`reviewer 136`), and a **re-review**
(`re-review 136`) — the re-review is where the incremental path should show the largest difference,
because it replaces "read the whole diff and rediscover the PR" with a bounded intervening diff.

Record per run: `in`, `out`, `cache_r`, `tools`, `comp`, and wall-clock duration from `/session` in
the TUI. Compare `in` and `tools` first: input tokens and tool calls are what the workflow reduces,
and output tokens mostly follow the model's verbosity rather than the prompt.

What is measured and what is estimated:

- **Measured** — every column `usage-report.sh` prints, from Pi's own `usage` fields, and the tool
  and compaction counts.
- **Estimated, and labelled so** — prompt size in tokens (`sys_promptB` is characters; ≈ bytes ÷ 4),
  and therefore any "the addendum costs N tokens" statement.
- **Not measured here at all** — a saving on a task that was never run both ways. Do not extrapolate
  from one run, and do not quote a number this procedure did not produce.

## Several agents at once

`chat`, `debug`, and `rpc` **allocate a new Pod each time they run**. Allocation is a
`kubectl create` of `agent-pi-dotnet-N`, starting at 1 and moving past a name the API server reports
`AlreadyExists` — the server admits exactly one create per name, so two launches started at the same
moment get two Pods instead of attaching to one:

```bash
./start.sh chat     # terminal 1 -> agent-pi-dotnet-1
./start.sh chat     # terminal 2 -> agent-pi-dotnet-2
./start.sh list
agent-pi-dotnet-1   Running
agent-pi-dotnet-2   Running
```

Set `INSTANCE` to reuse a specific one, which is how a session is resumed after a terminal closes:

```bash
INSTANCE=2 ./start.sh chat
```

Sharing a Pod was the earlier behaviour and it was wrong: one container means one `/workspace`, one
Pi session directory, and one clone — three terminals became three `pi` processes editing the same
checkout. Each Pod now has its own `emptyDir` workspace, its own session directory, and its own
entrypoint, and they all read the same Secrets. A name a launch lost the race for belongs to another
session: it is never deleted, relabelled, or entered, and running out of ids is a refusal rather than
a fallback.

`delete` refuses to guess when several instances exist:

```console
$ ./start.sh delete
which one? pass INSTANCE=<id> or 'delete all'.
agent-pi-dotnet-1   Running
agent-pi-dotnet-2   Running
```

`./start.sh delete all` removes every instance and both Secrets. Pods are selected by the
`app.kubernetes.io/name` label, so it cannot touch anything this example did not create.

## Interactive login (local only)

`pod.yaml` sets `AGENT_ALLOW_INTERACTIVE_AUTH=1`. Without it the image fails closed by design
(SPEC §19 LC-09): `git push` returns *"could not read Username"* and `gh` says *"not logged into any
GitHub hosts"* instead of waiting for a human. With it, both prompt — `gh` prints a device code you
approve — which is what a debugging session wants and an unattended run must not have.

Remove the variable to see the refusal. Two limits: the prompt needs a TTY (`chat` has one; `once`,
`rpc`, and anything piped do not), and the login lives only in the container's
`~/.config/gh/hosts.yml`, so it disappears with the pod.

`chat`, `debug`, and `rpc` **reuse a pod that is already running** and only replace one that is
`Completed`, `Error`, or absent. That matters: deleting a pod an interactive `kubectl exec` is
attached to sends SIGTERM then SIGKILL, and the attached shell exits `137`, which looks like an
out-of-memory kill but is not.

`chat` is the one for interactive work: it sets `PI_CODING_AGENT_DIR` and a usable `TERM`, then
`exec`s `pi`, so the TUI starts with the model already selected. Extra arguments go to `pi`:

```bash
./start.sh chat --model boundwright/deepseek-v4.1-flash:cloud
./start.sh chat --list-models
```

`once` output:

```
[entrypoint] git identity set to Your Name <you@example.com>   # from the agent-git Secret
[entrypoint] gh authenticated from GITHUB_TOKEN
uid=10001(agent)  11.0.101  ONCE-OK
```

## Why `pi` reports "No models available" in a plain shell

`kubectl exec` starts a process from the **pod spec**, not from the entrypoint's process. The
entrypoint generates Pi's config into a `0700` temp directory and exports `PI_CODING_AGENT_DIR`;
that export is invisible to `exec`. `start.sh` finds the directory and sets the variable back:

```console
$ ./start.sh
PI_CODING_AGENT_DIR=/tmp/boundwright-pi-a7UdOo
try: pi --print "Reply only: OK"
agent@agent-pi-dotnet:/workspace$ pi --print "Reply only: OK"
OK
```

A bare `kubectl exec … -- pi` still fails, because it does not run that preamble. The same
preamble restores `GH_TOKEN` and the git credential helper, so `gh` and `git push` work from the
shell too.

`chat` also replaces `TERM=dumb`, which `kubectl` sets when it has no local terminal to copy
from. Pi's full-screen TUI cannot render under it.

## Why one manifest and not two

`args` is the only line that differs between "idle so I can exec" (`sleep infinity`) and "run once
and print". A second file would duplicate the whole manifest for one line, so `start.sh once`
renders the command into a temp file instead. A Pod cannot be patched after creation —
`spec.containers[*].args` is immutable — which is why the render happens before `apply`.

## What this does not prove

- **Not the platform topology.** In the real cluster an agent reaches models only through the LLM
  Gateway ([docs/egress-profiles.md](../../docs/egress-profiles.md)); this talks to the host
  because the Gateway does not front the agent yet (#42, #88).
- **Not a Boundwright run.** No Supervisor in the image yet, so no lease, no Control Plane client,
  no run state. Steering works at Pi's RPC level only; the Control Plane path is #94.
- **Not the Lima cluster as written.** There `host.docker.internal` does not exist (use the VM's
  host gateway) and the private image needs an `imagePullSecrets` entry.
- **Not amd64.** Verified on arm64 only.
- **Not the Control Plane's loop.** `fix` and `re-review` are a human-driven sequence. The durable
  iteration loop in [ADR-0049](../../docs/adr/0049-dev-review-loop.md) is the platform's, and this
  example does not create iterations, assign roles, or read `task_iterations`.
- **Not a measured saving yet.** `usage-report.sh` reads real numbers, but the before/after comparison
  needs the same task run both ways; it has not been run against a provider here.
- **Not the platform's credential boundary.** The token in this Pod is your own `gh` token, wider than
  the installation token the platform issues to an attempt.

## Cleanup

```bash
./start.sh delete all
./start.sh clean 136        # or `docker`/`kubectl exec` into the pod before deleting it
kubectl get pods,secret
```

Prepared task text and session files live in `/tmp` inside a pod, so `delete` removes them with it.
`clean <n>` removes them while a pod still exists, which matters when the next session reuses the same
task number and would otherwise read the previous round's text. It searches every pod this example
owns, because a task mode allocates `agent-pi-dotnet-N` and the number is not recorded anywhere;
`INSTANCE=<id>` narrows it to one.

A `reviewer` session **refuses to start** if it had the pull request's head and could not check it out
(exit 4): reviewing the default branch while believing it is the PR is the failure the checkout
exists to prevent. It also refuses (exit 4) when the head GitHub reports after the worktree was created
is no longer the revision it fixed in `TASK_REVIEW_SHA`: the task text, the changed-file list, and the
review instructions would then describe one commit while the session builds another. Preparation re-reads
the head a bounded number of times so a push that lands and settles is prepared normally; a head that
stays different names both SHAs and asks for the session to be started again once the push has settled.
A session that never had the head — an offline container, a merged PR — is degraded instead, and says
which SHA it is using, including a stated notice that the revision was **not** checked when
`TASK_REVIEW_SHA` is unset.

A mismatch is never absorbed into "task preparation failed; starting with the role instructions only":
that fallback is for a preparation that produced no text at all, and starting a role-only session would
hide the disagreement the check exists to surface.

A `Completed` Pod that is not deleted is normal but permanent: `restartPolicy: Never` plus no
controller means nothing reaps it. Use `list` to find them.
