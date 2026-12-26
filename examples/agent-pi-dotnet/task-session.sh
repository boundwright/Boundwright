#!/usr/bin/env bash
# One prepared Pi session, run inside the pod. `start.sh developer|reviewer|fix|re-review` copies this
# file and its helpers in and invokes it; it is not meant to be run on the host.
#
# The order matters and is the point of the exercise:
#   1. the container's limits are printed by this script, from the same facts the model is given, so a
#      human sees them before the session starts;
#   2. the task is fetched deterministically with `gh --json`, bounded, and written outside the checkout;
#   3. the system-prompt addendum is written outside the checkout;
#   4. Pi is started with `--append-system-prompt` (keeping its own prompt and its own tool guidance)
#      and the task file as the first user message.
#
# Nothing here writes to the checkout. `git status` after a session shows only what the model did.
#
# Environment:
#   TASK_ROLE      developer | reviewer
#   TASK_INTENT    review | fix | re-review        (developer role uses `review` for an issue)
#   TASK_NUMBER    the issue or pull request number
#   TASK_FULL      1 forces a full review instead of an incremental one
#   TASK_RESUME    1 resumes this task's previous session instead of starting a new one
#   SESSION_ROOT   where this task's state lives (default /tmp/boundwright-sessions)
#   WORKSPACE_DIR  the checkout (default /workspace, the image's value)
#   PI_EXTRA_ARGS  additional arguments for pi, one per argument (set by the caller)
set -euo pipefail

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '2,26p' "$0" | sed 's/^# \?//'
    exit 0
fi

: "${TASK_ROLE:?TASK_ROLE is required (developer|reviewer)}"
: "${TASK_INTENT:?TASK_INTENT is required (review|fix|re-review)}"
: "${TASK_NUMBER:?TASK_NUMBER is required (an issue or pull request number)}"
[[ "$TASK_NUMBER" =~ ^[0-9]+$ ]] || { echo "task number must be a number" >&2; exit 2; }

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
session_root="${SESSION_ROOT:-/tmp/boundwright-sessions}"

# One directory per task, not per run: the task files and the session files of task 136 belong
# together, and two tasks never read each other's data.
key="${TASK_ROLE}-${TASK_NUMBER}${TASK_INTENT:+-$TASK_INTENT}"
state="$session_root/$key"
# 0700 and outside /workspace: the directory holds task text and session history, neither of which
# belongs in the checkout or in a tree another session can read.
umask 077
mkdir -p "$state/prompt" "$state/data" "$state/sessions"
chmod 700 "$session_root" "$state" "$state/prompt" "$state/data" "$state/sessions"

workspace="${WORKSPACE_DIR:-/workspace}"
mkdir -p "$workspace"
cd "$workspace"

# The checkout is the container's, not the host's. Clone once, reuse afterwards: an existing .git
# may hold the previous round's work, and re-cloning would throw it away.
if [[ ! -d .git ]] && [[ -n "${REPOSITORY_URL:-}" ]]; then
    git clone --depth 1 "${REPOSITORY_BRANCH:+--branch "$REPOSITORY_BRANCH" --single-branch}" \
        "$REPOSITORY_URL" "$workspace" >&2
elif [[ ! -d .git ]]; then
    echo "warning: $workspace is not a git checkout and REPOSITORY_URL is unset; role instructions that" >&2
    echo "         reference AGENTS.md and SPEC.md will not resolve" >&2
fi

# Re-fetch so a re-review sees the head the PR actually has, and so a fix session can switch to it.
# Failure is reported, not fatal: an offline container is a worse session, not an impossible one.
if [[ -d .git ]]; then
    git fetch --quiet --depth 50 origin 2>/dev/null || echo "note: git fetch failed; using the local objects" >&2
fi

# Does the image already carry the container notes? Pi loads <agent-dir>/AGENTS.md as a context file for every
# repository, and the entrypoint installs it there. Checked, not assumed: an image pinned before the notes shipped,
# or a supplied agent directory, has none — and there the fallback must be added instead of silently omitted.
agent_dir="${PI_CODING_AGENT_DIR:-}"
has_image_notes=0
if [[ -n "$agent_dir" && -f "$agent_dir/AGENTS.md" ]]; then
    has_image_notes=1
fi

echo "──────────────────────────────────────────────────────────────────────────────"
echo " Role: $TASK_ROLE   Task: $TASK_NUMBER   Intent: $TASK_INTENT"
echo " Workspace: $workspace   State: $state   Session: $([[ "${TASK_RESUME:-0}" == 1 ]] && echo resumed || echo fresh)"
echo " Container limits: $([[ "$has_image_notes" == 1 ]] \
    && echo "from the image's AGENTS.md, loaded by Pi for every repository" \
    || echo "none in the image; the fallback paragraph is appended")"
"$here/check.sh" list
echo "──────────────────────────────────────────────────────────────────────────────"

# The prompt addendum must exist even when task preparation fails, so the session never runs with an
# empty instruction set while the reason sits in a log nobody reads.
context_args=(--role "$TASK_ROLE" --root "$state")
if (( has_image_notes == 0 )); then
    echo "note: no container notes in the agent directory; adding the fallback limits paragraph" >&2
    context_args+=(--with-limits)
fi
"$here/pi-context.sh" "${context_args[@]}" >/dev/null

task_args=(--role "$TASK_ROLE" --number "$TASK_NUMBER" --out "$state")
[[ "${TASK_FULL:-0}" == 1 ]] && task_args+=(--full)
# A developer session started from a pull request is a fix, not a first review.
[[ "$TASK_INTENT" == "review" && "$TASK_ROLE" == "reviewer" ]] || task_args+=(--intent "$TASK_INTENT")

prepared="$("$here/pi-task.sh" "${task_args[@]}")" || {
    echo "task preparation failed; starting with the role instructions only" >&2
    prepared=""
}
task_file=""
if [[ -n "$prepared" ]]; then
    task_file="${prepared#TASK=}"
fi

pi_args=(--no-approve --append-system-prompt "$state/prompt/shared.md")
if [[ -f "$state/prompt/limits.md" ]]; then
    pi_args+=(--append-system-prompt "$state/prompt/limits.md")
fi
pi_args+=(--append-system-prompt "$state/prompt/role.md" --session-dir "$state/sessions" --name "$key")

# A fresh session for an unrelated task is the default: continuing a conversation that was about
# different code carries its stale conclusions into this one. RESUMED=1 is the explicit opt-in.
if [[ "${TASK_RESUME:-0}" == 1 ]]; then
    pi_args+=(--continue)
fi

if [[ -n "${PI_EXTRA_ARGS:-}" ]]; then
    # Split on newlines, not spaces: an argument containing a space stays one argument.
    while IFS= read -r extra; do
        [[ -n "$extra" ]] && pi_args+=("$extra")
    done <<<"$PI_EXTRA_ARGS"
fi

if [[ -n "$task_file" && -f "$task_file" ]]; then
    # `@path` includes the file in the first prompt. The path is ours and is derived from a validated
    # number, so it cannot be an injection point.
    pi_args+=("@$task_file")
fi

exec pi "${pi_args[@]}"
