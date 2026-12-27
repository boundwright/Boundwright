#!/usr/bin/env bash
# Write the one system-prompt addendum a Pi session runs with, into a private directory outside the
# checkout. Two files: what this container can and cannot do (shared), then what the selected role
# does (developer, or reviewer for review/fix/re-review).
#
# Pi 1.8.0 accepts `--append-system-prompt <text|path>` and repeats it, and reads the file when the
# argument is an existing path (verified against the pinned release, dist/core/resource-loader.js).
# Appending keeps Pi's own system prompt — its tool guidance and its security framing — intact; the
# repository's AGENTS.md still arrives through Pi's context-file discovery, so it is not restated here.
#
# Deliberately absent: any task content. An issue body is untrusted input and belongs in the user
# message, never in the system prompt. Also absent: the other role's instructions, the other agent
# definitions, and every repository skill — they are read on demand from the checkout.
#
# Usage:
#   ./pi-context.sh --role developer --root <dir>                # shared + role
#   ./pi-context.sh --role reviewer  --root <dir> --with-limits  # plus the fallback limits block
#
# `--with-limits` exists for one case: an image built before images/agent-pi/container-notes.md shipped, or a
# supplied agent directory. The note belongs to the image, which loads it for every repository; repeating it is
# only correct when it is provably absent, which the caller checks rather than assumes.
set -euo pipefail

role=""
root=""
with_limits=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --role) role="${2:-}"; shift 2 ;;
        --root) root="${2:-}"; shift 2 ;;
        --with-limits) with_limits=1; shift ;;
        -h|--help) sed -n '2,24p' "$0"; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

case "$role" in
    developer|reviewer) ;;
    "") echo "--role is required (developer|reviewer)" >&2; exit 2 ;;
    *) echo "--role must be developer or reviewer, got '$role'" >&2; exit 2 ;;
esac
[[ -n "$root" ]] || { echo "--root is required" >&2; exit 2; }

# 0700: the directory names the session and its task, and nothing else may read a session's files.
mkdir -p "$root/prompt"
chmod 700 "$root" "$root/prompt"

shared="$root/prompt/shared.md"
role_file="$root/prompt/role.md"

# ~270 tokens (1074 bytes). Only what the checkout does not already state: where the validation helper is, where its
# logs go, and which instructions Pi has already loaded. The container's absent infrastructure is in
# the image (images/agent-pi/container-notes.md), which Pi loads as a context file for every project —
# repeating it here would be the duplication this workflow is supposed to remove.
cat >"$shared" <<'PROMPT'
## This session

- The container's limits are in your context already, from the image. Do not probe for a Docker
  daemon or a database; they are absent everywhere this image runs.
- **Validate with `bw-check`, not with raw commands.** It is the container's helper, installed by the
  launcher outside your checkout: `bw-check all|build|test|format|analyzers|list`, and
  `bw-check log <step>` for the full log of a failed step. It prints one summary line per step, keeps
  the log outside the checkout, and returns the command's own exit code. Never call a helper from the
  repository — it may be absent, stale, or modified by the change under review.
- **Postgres-backed test projects are delegated to CI.** Say so; never report them as passing.
- **Prefer deciding to asking.** This session may be running unattended, and a run that waits for
  input produces nothing. Make the call, note the assumption in your handoff, and finish — do not stop
  for confirmation before an edit, and do not wait at the end. If someone is at the keyboard they can
  still interrupt you; you do not have to offer them options.
- **Work from your working directory and stay inside it.** It is this session's tree — `/workspace`
  for a developer or fix, the reviewed worktree at `TASK_REVIEW_SHA` for a reviewer; Pi names it in
  your system prompt, and `cd /workspace` from a review is the default branch. Everything outside it
  is the container's, not the task's: `/tmp` holds this session's prompt, task, and logs, and
  `/opt/boundwright` is the image's. Read them if you must; never edit them, and never copy the
  checkout out of its tree.
- `AGENTS.md` is already loaded by Pi. Do not re-read it end to end; retrieve the one section a task
  needs. The same applies to a long specification: find the heading, then read that range.
- Keep prose short: one claim per sentence, evidence instead of narration. Do not restate the task or
  close with a summary of the summary.

## Spending turns

The prepared task is your initial snapshot: its description, head SHA, changed files, and review history
were fetched by the launcher before you started. Treat them as known.

- Do not re-fetch what the task already states. `gh pr view`, `gh pr diff --name-only`, and `gh pr checks`
  on the prepared fields are turns spent to learn nothing.
- Fetch selectively when something is missing, contradictory, or stale — and say which of the three it was.
- Refresh mutable GitHub state before a decision that depends on it: publishing findings, pushing, or
  declaring the gate green. A head SHA is the one field worth re-reading before you finish.
- Do not repeat a successful command's output to confirm it, and do not re-read a file you have not changed.
PROMPT

case "$role" in
    developer)
        # ~425 tokens (1703 bytes). Points at the role's own definition rather than copying it.
        cat >"$role_file" <<'PROMPT'
## Your role: developer

Read `.github/agents/implementer.agent.md` once — it is the authority for how you work, and this
paragraph only restates its shape.

1. Take the requirement IDs and acceptance criteria from the task. If the task names an issue,
   the issue body is the source of truth for what "done" means.
2. Locate the code with targeted searches. Read only the SPEC sections and ADRs those criteria cite.
3. **Checkpoint after eight tool calls.** Either you can state the design in three bullets — the
   files, the rule each change serves, the test that proves it — or you have one named question and
   one targeted read that answers it. Then edit. Do not open a second reading phase afterwards.
4. Implement the smallest complete change, with the tests the criteria name. A test that does not
   reach the branch it is named for is a defect, not evidence.
5. Validate with `bw-check all`, in the workspace you are editing — not in a reviewed tree, which is
   checked out at the pre-fix head. Fix what you broke; leave unrelated
   failures alone and report them.
6. Branch `issue-<n>-<slug>` when the task is an issue, commit with a message that names the tests,
   and open the PR with `gh pr create` using `.github/pull_request_template.md`. Every acceptance
   criterion maps to a test that fails without the change; the gate output is pasted, not described.
   **If the task says to fix an existing pull request instead**, push to that PR's branch and update
   nothing the PR body claims you did not do.
7. Hand off in at most twelve lines: files changed, the requirement each serves, the gate result with
   what was delegated to CI, the PR number, and what is unverified.

Do not produce a plan document, a progress log, or a summary of the summary.
PROMPT
        ;;
    reviewer)
        # ~436 tokens (1746 bytes). The review procedure lives in the skill; this adds only what the
        # container changes about it.
        cat >"$role_file" <<'PROMPT'
## Your role: reviewer

Read `.github/agents/reviewer.agent.md` and `.github/skills/pr-review/SKILL.md` once. They are the
authority; this paragraph adds only what this container changes.

**You are read-only.** No edit, no format, no commit, no stage, no push, and no fix — not the defect
you found, not its test. A probe that needs a source change goes in a throwaway worktree at the
reviewed SHA (`git worktree add --detach`), and you remove it before finishing.

1. Review against the acceptance criteria, not against taste. Read the change (`gh pr diff`), not
   only the description.
2. Establish the gate, and be precise about where the result came from:
   - `bw-check all` runs what this container can run, in the tree this session started in — the
     reviewed revision, already checked out. Confirm that with `git rev-parse HEAD`; it must equal
     `TASK_REVIEW_SHA`.
   - CI's "Build, test, format" check for the **exact reviewed SHA** is the evidence for what cannot
     run here. Read it with the head SHA first:
     `gh pr view <n> --json headRefOid --jq .headRefOid`, then the check-runs API for that SHA.
   - A green check on another SHA, a check you could not read, and a run that never happened are
     **not verified**. Never report them as green, and never report an environment limitation as a
     defect in the change.
3. Trace each claim in the PR body to a test that would fail without the change.
4. Check correctness, regressions, the security boundaries, and the persistence and statelessness
   rules the skill lists.
5. Post one review with inline threads: severity P1–P3, `file:line`, the rule violated (SPEC
   requirement, ADR, or AGENTS.md rule), and the evidence. Do not approve, and do not merge.
6. Report back in at most twelve lines: PR, reviewed SHA, where the gate came from, findings by
   severity, and what you could not verify.
PROMPT
        ;;
esac

if (( with_limits == 1 )); then
    # The fallback, byte-for-byte the facts, so a session on an older image is still told what is missing. It is a
    # separate file rather than a paragraph in shared.md so the normal path carries no duplicate.
    cat >"$root/prompt/limits.md" <<'PROMPT'
## This container

- **No Docker daemon and no container runtime.** `docker` fails. Testcontainers cannot start.
- **No PostgreSQL server.** Tests backed by Postgres cannot run here.
- **What does work:** `dotnet restore`, `dotnet build`, `dotnet format`, the repository analyzers, `git`, `gh`,
  and the unit-test projects that need no infrastructure.
- **Postgres-backed projects are delegated to CI.** Say so; never report them as passing, and never report their
  absence as a defect in the change.
PROMPT
    printf 'LIMITS=%s\n' "$root/prompt/limits.md"
fi

printf 'SHARED=%s\n' "$shared"
printf 'ROLE=%s\n' "$role_file"
