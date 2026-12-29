#!/usr/bin/env bash
# One prepared agent session, run inside the pod. `start.sh developer|reviewer|fix|re-review` copies this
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
# Nothing here writes to the checkout, except a consented `BOUNDWRIGHT_REPLACE_CHECKOUT=1` replacement,
# which deletes it and clones the task's repository. `git status` otherwise shows only what the model did.
#
# Environment:
#   TASK_ROLE      developer | reviewer
#   TASK_INTENT    review | fix | re-review        (developer role uses `review` for an issue)
#   TASK_NUMBER    the issue or pull request number
#   TASK_FULL      1 forces a full review instead of an incremental one
#   TASK_RESUME    1 resumes this task's previous Pi session; Codex refuses it because the CLI cannot
#                  prove that a saved session belongs to this task's repository, role, number, and intent
#   SESSION_ROOT   where this task's state lives (default /tmp/boundwright-sessions)
#   WORKSPACE_DIR  the checkout (default /workspace, the image's value)
#   BOUNDWRIGHT_REPLACE_CHECKOUT  1 replaces a checkout that holds another repository, losing it
#   BOUNDWRIGHT_AGENT  pi or codex (default pi)
#   PI_EXTRA_ARGS  additional arguments for pi/codex, one per argument (set by the caller)
set -euo pipefail

# `kubectl exec` starts a fresh process, so restore the generated Pi config directory that the image
# entrypoint exported only for its own process.
agent_dir="$(ls -d /tmp/boundwright-pi-* 2>/dev/null | head -1 || true)"
if [[ -n "$agent_dir" ]]; then
    export PI_CODING_AGENT_DIR="$agent_dir"
fi

# The image scrubs GITHUB_TOKEN before its long-lived command starts. Interactive task sessions mount the
# optional Secret as a file, so restore it only for this short-lived task process. This keeps preparation and
# later git/gh operations authenticated without relying on the entrypoint's discarded environment.
# Prefer the mounted file over envFrom. A Secret created with `--from-file` can contain the
# producer's trailing newline; command substitution removes it before gh sees the token.
if [[ -r /run/secrets/boundwright/GITHUB_TOKEN ]]; then
    GITHUB_TOKEN="$(cat /run/secrets/boundwright/GITHUB_TOKEN)"
    export GITHUB_TOKEN
fi
if [[ -n "${GITHUB_TOKEN:-}" ]]; then
    export GH_TOKEN="$GITHUB_TOKEN"
    export GIT_CONFIG_COUNT=1
    export GIT_CONFIG_KEY_0="credential.https://github.com.helper"
    export GIT_CONFIG_VALUE_0='!f() { echo "username=x-access-token"; echo "password=${GITHUB_TOKEN}"; }; f'
    export GIT_TERMINAL_PROMPT=0 GH_PROMPT_DISABLED=1
fi

agent="${BOUNDWRIGHT_AGENT:-pi}"
case "$agent" in pi|codex) ;; *) echo "unsupported agent runtime: $agent" >&2; exit 2 ;; esac
if [[ "$agent" == codex && "${TASK_RESUME:-0}" == 1 ]]; then
    echo "Codex task resumption is refused: this launcher cannot bind a Codex session to the requested repository, role, task, and intent." >&2
    echo "Start a fresh Codex task session; authentication remains in CODEX_HOME, while task context is refreshed." >&2
    exit 2
fi

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    # The comment block, derived rather than a hand-maintained line range: a range that was widened once
    # carried `set -euo pipefail` into the help. `$d` drops the first non-comment line that ends the range.
    sed -n '2,/^[^#]/p' "$0" | sed 's/^# \?//; $d'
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
# may hold the previous round's work, and re-cloning would throw it away — unless the task names another
# repository and the operator consented to replacing it.
#
# The flags are an array, not one `${VAR:+...}` expansion inside quotes: a quoted expansion is a single
# word, so `--branch main --single-branch` would reach git as one unknown option.
clone_args=(clone --depth 1)
if [[ -n "${REPOSITORY_BRANCH:-}" ]]; then
    clone_args+=(--branch "$REPOSITORY_BRANCH" --single-branch)
fi

# A task reference that named a repository wins over the pod's default. The launcher passes both GH_REPO
# and REPOSITORY_URL; deriving the URL from GH_REPO here as well makes a direct invocation work, and keeps the
# clone, `gh`, and `git push` pointed at one repository.
task_repo="${GH_REPO:-}"
if [[ -n "$task_repo" ]]; then
    export GH_REPO="$task_repo"
    # A clone of a different repository must not sit on top of one already here.
    #
    # The comparison is a suffix match on the full owner/repo, not a substring: `https://github.com/other/project.git`
    # contains `other/proj`, so a substring test would treat two different repositories as the same one and
    # leave the wrong checkout in place. `GH_REPO` is `owner/repo`, and both the https and ssh forms end with it.
    if [[ -d .git ]]; then
        existing="$(git remote get-url origin 2>/dev/null || true)"
        case "$existing" in
            *"github.com:$task_repo.git"|*"github.com:$task_repo"|\
            *"github.com/$task_repo.git"|*"github.com/$task_repo"|\
            "$task_repo") : ;;
            *)
                if [[ "${BOUNDWRIGHT_REPLACE_CHECKOUT:-0}" == "1" ]]; then
                    # The operator consented on the host, which cannot act on a Running Pod: its environment
                    # is fixed at creation. Deleting the checkout is what replacing it means, and the
                    # workspace is the Pod's emptyDir, so no host directory is touched.
                    echo "note: replacing the checkout at $workspace, which held $existing, with $task_repo" >&2
                    find "$workspace" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
                else
                    # Refused without consent. Deleting a checkout is the one action here that can destroy work
                    # nobody can recover, and the correct fix is usually a fresh Pod: a Pod's environment is
                    # fixed at creation, so this one cannot be pointed at another repository at all.
                    echo "ERROR: $workspace holds $existing, and task $TASK_NUMBER belongs to $task_repo." >&2
                    echo "       This Pod cannot be re-pointed at another repository. Start a fresh session" >&2
                    echo "       for this task:" >&2
                    echo "         ./start.sh $TASK_ROLE $TASK_NUMBER          (omit INSTANCE)" >&2
                    echo "       or pass BOUNDWRIGHT_REPLACE_CHECKOUT=1 to replace this checkout, losing it." >&2
                    exit 5
                fi
                ;;
        esac
    fi
    REPOSITORY_URL="https://github.com/${task_repo}.git"
fi

if [[ ! -d .git ]] && [[ -n "${REPOSITORY_URL:-}" ]]; then
    git "${clone_args[@]}" "$REPOSITORY_URL" "$workspace" >&2
elif [[ ! -d .git ]]; then
    echo "warning: $workspace is not a git checkout and REPOSITORY_URL is unset; role instructions that" >&2
    echo "         reference AGENTS.md and SPEC.md will not resolve" >&2
fi

# `gh` resolves its repository from the remote, and refuses to guess outside a clone. The Pod's
# workspace is an emptyDir that nothing clones into, so a task mode run there would fail at preparation
# with "not a git repository" — the normal case, not an edge. GH_REPO makes the repository explicit and
# costs nothing when a remote is already present.
if [[ -d .git ]] && [[ -z "${GH_REPO:-}" ]]; then
    remote="$(git remote get-url origin 2>/dev/null || true)"
    case "$remote" in
        *github.com[:/]*)
            slug="${remote##*github.com[:/]}"
            slug="${slug%.git}"
            export GH_REPO="$slug"
            ;;
    esac
fi

# A pull-request task needs the reviewed tree, not the default branch. Three sources must agree on one
# revision before a reviewer may call its gate evidence about the change:
#
#   1. GitHub's `headRefOid` — the revision CI ran on, and the one a review is bound to;
#   2. the object fetched from `pull/<n>/head`;
#   3. the worktree the gate builds.
#
# A previous version fell back to `FETCH_HEAD` or the workspace `HEAD` when the fetch failed. That produced
# a session claiming to review one commit while the task context named another, and the gate ran a third —
# the exact misreport this block exists to prevent. There is now no fallback revision: a reviewer either has
# the agreed SHA or is explicitly degraded.
#
# The worktree's git metadata is kept under the session's state directory, not the checkout's `.git`, so a
# session that must not write into the repository can still check out its own tree.
canonical_sha=""
canonical_source=""
github_head=""
if [[ "$TASK_ROLE" == "reviewer" || "$TASK_INTENT" == "fix" ]]; then
    git_dir="$(git rev-parse --git-dir 2>/dev/null || true)"
    top_level="$(git rev-parse --show-toplevel 2>/dev/null || true)"

    # GitHub first: this is the SHA a review is bound to and the one CI reports on. A failure here is not
    # fatal — the session is degraded, not misdirected.
    github_head="$(gh pr view "$TASK_NUMBER" --json headRefOid --jq .headRefOid 2>/dev/null || true)"

    fetched_sha=""
    if [[ -n "$git_dir" ]] &&
        git fetch --quiet --depth 50 origin "pull/$TASK_NUMBER/head:refs/remotes/origin/pr-$TASK_NUMBER" 2>/dev/null; then
        fetched_sha="$(git rev-parse --verify --quiet "refs/remotes/origin/pr-$TASK_NUMBER" || true)"
    fi

    case "${github_head:+gh}:${fetched_sha:+fetched}" in
        gh:fetched)
            if [[ "$github_head" == "$fetched_sha" ]]; then
                canonical_sha="$github_head"
                canonical_source="GitHub head and the fetched pull request ref"
            else
                # The head moved between the two reads. Re-read GitHub once, since a push during preparation
                # is ordinary; a second disagreement means the branch is moving faster than a review can
                # start, and reviewing it would be reviewing a revision nobody agreed on.
                sleep 2
                recheck="$(gh pr view "$TASK_NUMBER" --json headRefOid --jq .headRefOid 2>/dev/null || true)"
                if [[ "$recheck" != "$fetched_sha" ]]; then
                    echo "ERROR: pull request #$TASK_NUMBER head moved during preparation:" >&2
                    echo "       GitHub $recheck, fetched $fetched_sha. Wait for the push to settle, or pass" >&2
                    echo "       --full after it does. Refusing to review a revision nobody agreed on." >&2
                    exit 4
                fi
                # GitHub caught up to the object we already have; that is now the agreed revision.
                canonical_sha="$fetched_sha"
                canonical_source="the fetched pull request ref, after GitHub's head caught up to it"
                echo "note: the head moved during preparation; reviewing the ref GitHub now reports" >&2
            fi
            ;;
        :fetched)
            # No authenticated gh (offline, or a token without read): the object is still the pull
            # request's own ref, so it is a defensible revision — but CI evidence and the PR metadata are
            # unavailable, and the session says so rather than implying it checked them.
            canonical_sha="$fetched_sha"
            canonical_source="the fetched pull request ref only (GitHub metadata unavailable)"
            echo "note: GitHub's head could not be read; using the fetched ref $fetched_sha" >&2
            echo "      CI evidence and pull request metadata are unavailable in this session" >&2
            ;;
        gh:)
            # GitHub names a head we do not have. We must not substitute anything: a worktree at some other
            # commit would be reviewed evidence about the wrong code.
            echo "ERROR: could not fetch pull/$TASK_NUMBER/head, but GitHub reports head $github_head." >&2
            echo "       Refusing to review a substitute revision; local validation is unavailable for this" >&2
            echo "       session. Check the network and the remote, or review it where the clone reaches GitHub." >&2
            exit 4
            ;;
        *:*)
            echo "note: neither GitHub's head nor the pull request ref is available; the review will run" >&2
            echo "      without a verified revision and must report local validation as unavailable" >&2
            ;;
    esac

    if [[ -n "$canonical_sha" ]]; then
        export TASK_REVIEW_SHA="$canonical_sha"
        echo "canonical review revision: $canonical_sha (from $canonical_source)" >&2

        review_tree="$state/tree"
        # A plain worktree, as the pr-review skill tells a reviewer to create one: it adds `.git/worktrees`
        # metadata beside the checkout, which is not a tracked file, and leaves `git status` empty.
        git worktree remove --force "$review_tree" 2>/dev/null || true
        rm -rf "$review_tree"
        git worktree prune 2>/dev/null || true

        if git worktree add --quiet --detach "$review_tree" "$canonical_sha" 2>/dev/null; then
            echo "checked out the reviewed revision in $review_tree" >&2
            # Exported for the reviewer only. A fix session starts at the same head but edits and pushes from
            # the workspace, so a gate run in this read-only tree would build the *unfixed* head.
            if [[ "$TASK_INTENT" != "fix" ]]; then
                export TASK_REVIEW_TREE="$review_tree"
            fi
        else
            echo "ERROR: could not check out $canonical_sha into a worktree." >&2
            echo "       A review without that tree would report a gate over different code, so this" >&2
            echo "       session refuses rather than degrade. The revision is verified; the checkout is not." >&2
            exit 4
        fi
    fi
fi

# One stable command for the container's validation, so the prompt never points at a repository-relative
# path: /workspace may be any repository, an old branch may have no helper at all, and a pull request that
# edits this example would otherwise change how its own validation runs. `start.sh` puts this file on PATH
# as `bw-check`; the link below makes it work for a host invocation too, when the directory is writable.
if [[ -x "$here/check.sh" ]]; then
    bw_bin="/usr/local/bin/bw-check"
    if [[ -w "$(dirname "$bw_bin")" ]] || [[ -w "$bw_bin" ]]; then
        ln -sf "$here/check.sh" "$bw_bin" 2>/dev/null || true
    fi
    if [[ ! -x "$bw_bin" ]]; then
        bw_bin="$state/bin/bw-check"
        mkdir -p "$state/bin"
        ln -sf "$here/check.sh" "$bw_bin" 2>/dev/null || true
        PATH="$state/bin:$PATH"
        export PATH
    fi
    export BOUNDWRIGHT_CHECK="$here/check.sh"
fi

# Does the selected runtime already carry the container notes in its supported global instruction location?
# Codex uses CODEX_HOME/AGENTS.md; Pi uses its generated agent directory. This prevents a Codex task prompt
# from duplicating notes that native AGENTS.md discovery already loaded.
agent_dir="${PI_CODING_AGENT_DIR:-}"
has_image_notes=0
if [[ "$agent" == codex ]]; then
    codex_global="${CODEX_HOME:-${HOME:-/home/agent}/.codex}/AGENTS.md"
    if [[ -f "$codex_global" ]] && grep -Fq '<!-- boundwright-container-notes -->' "$codex_global"; then
        has_image_notes=1
    fi
elif [[ -n "$agent_dir" && -f "$agent_dir/AGENTS.md" ]]; then
    has_image_notes=1
fi

echo "──────────────────────────────────────────────────────────────────────────────"
echo " Role: $TASK_ROLE   Task: $TASK_NUMBER   Intent: $TASK_INTENT"
echo " Workspace: $workspace   State: $state   Session: $([[ "${TASK_RESUME:-0}" == 1 ]] && echo resumed || echo fresh)"
# Named per role: a developer has no reviewed tree, and "none" beside a workspace checkout invites the
# question this line exists to answer.
if [[ "$TASK_ROLE" == "reviewer" ]]; then
    echo " Reviewed tree: ${TASK_REVIEW_TREE:-none — the workspace checkout is the tree}"
else
    echo " Editing tree:  $workspace"
fi
echo " Container limits: $([[ "$has_image_notes" == 1 ]] \
    && echo "from the image's AGENTS.md, loaded by Pi for every repository" \
    || echo "none in the image; the fallback paragraph is appended")"
# The banner is information, so its failure must not abort a session with no repository — but it must not
# vanish either: a silent `|| true` hides a broken helper, which is how the previous regression reached a
# review. Report it, then continue with the role prompt and an empty task.
if ! "$here/check.sh" list; then
    echo "warning: the validation banner failed; the steps above are incomplete" >&2
fi
echo "──────────────────────────────────────────────────────────────────────────────"

# The prompt addendum must exist even when task preparation fails, so the session never runs with an
# empty instruction set while the reason sits in a log nobody reads.
if (( has_image_notes == 0 )); then
    echo "note: no container notes in the agent directory; adding the fallback limits paragraph" >&2
fi
# Always writes prompt/limits.md. Whether Pi receives it is decided below, from what the image carries.
"$here/pi-context.sh" --role "$TASK_ROLE" --root "$state" >/dev/null

task_args=(--role "$TASK_ROLE" --number "$TASK_NUMBER" --out "$state")
[[ "${TASK_FULL:-0}" == 1 ]] && task_args+=(--full)
# A developer session started from a pull request is a fix, not a first review.
[[ "$TASK_INTENT" == "review" && "$TASK_ROLE" == "reviewer" ]] || task_args+=(--intent "$TASK_INTENT")

# A revision mismatch is not "preparation failed": this script already fixed `TASK_REVIEW_SHA` and checked it
# out, and a task file rendered from a newer head would describe one commit while the session builds another.
# Falling back to role instructions there would start exactly the session the mismatch check exists to refuse,
# so that exit code is re-raised rather than absorbed.
prepared=""
if prepared="$("$here/pi-task.sh" "${task_args[@]}")"; then
    :
else
    status=$?
    if (( status == 4 )); then
        echo "refusing to start: the prepared task and this session's reviewed revision disagree." >&2
        echo "               Start the session again once the push has settled." >&2
        exit 4
    fi
    echo "task preparation failed; refusing to start Pi without task context." >&2
    echo "               Fix GitHub authentication or the preparation error, then retry." >&2
    exit "$status"
fi
task_file=""
if [[ -n "$prepared" ]]; then
    task_file="${prepared#TASK=}"
fi

pi_args=(--no-approve --append-system-prompt "$state/prompt/shared.md")
# `limits.md` exists on every run; it is passed only when the image does not already load the same facts.
if (( has_image_notes == 0 )); then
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

# Pi's own tools — read, grep, git — resolve from its working directory. Telling a reviewer about a tree
# while launching elsewhere made every ordinary read, search, and `git diff` operate on the default branch:
# the validation helper understood `TASK_REVIEW_TREE`, but the model's other tools had no such guidance, and
# a reviewer that greps the wrong tree can "find" a fix that is not there. So a reviewer runs *in* the
# reviewed tree. `-na` (already in pi_args) is unchanged: a worktree checked out from a PR is still a
# project directory, and its `.pi` resources stay untrusted.
if [[ "${TASK_INTENT}" == "fix" ]]; then
    # The fix session edits and pushes from the workspace; its tree is the editable one.
    :
elif [[ -n "${TASK_REVIEW_TREE:-}" && -d "$TASK_REVIEW_TREE" ]]; then
    cd "$TASK_REVIEW_TREE"
    echo "starting pi in the reviewed tree: $(pwd)" >&2
fi

if [[ "$agent" == pi ]]; then
    exec pi "${pi_args[@]}"
fi

# Codex discovers repository AGENTS.md files itself. The prepared files contain only the shared, role,
# and bounded task context, so repository instructions are not copied into the initial prompt twice. The
# container notes are likewise omitted when the entrypoint installed them in CODEX_HOME/AGENTS.md.
codex_prompt="$state/prompt/codex.md"
{
    cat "$state/prompt/shared.md"
    cat "$state/prompt/role.md"
    if (( has_image_notes == 0 )); then cat "$state/prompt/limits.md"; fi
    if [[ -n "$task_file" && -f "$task_file" ]]; then cat "$task_file"; fi
} >"$codex_prompt"
chmod 600 "$codex_prompt"

codex_args=(--sandbox workspace-write --ask-for-approval on-request)
if [[ -n "${PI_EXTRA_ARGS:-}" ]]; then
    while IFS= read -r extra; do
        [[ -n "$extra" ]] && codex_args+=("$extra")
    done <<<"$PI_EXTRA_ARGS"
fi
exec codex "${codex_args[@]}" "$(cat "$codex_prompt")"
