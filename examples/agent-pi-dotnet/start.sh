#!/usr/bin/env bash
# Apply the example Pod and enter it. A recipe a human runs by hand, not a cluster fact:
# attempt namespaces come from the Worker's fixed template (ADR-0028), so this lives in
# `examples/` rather than in the chart the platform applies.
#
# Usage:
#   ./start.sh help              every call this script accepts, with what each is for
#
# The short version: `chat`, `rpc`, `once`, and a bare invocation open a session by hand; `developer`,
# `reviewer`, `fix`, and `re-review` prepare a numbered task and start Pi with a role prompt; `clean`,
# `list`, and `delete` manage the Pods and the prepared state. `./start.sh help` is authoritative and
# is what a bad mode prints, so the two cannot drift.
#
# Every interactive mode allocates its own Pod and its own workspace, so concurrent agents cannot share
# a checkout. A fresh session is the default; RESUMED=1 resumes a Pi task session. Codex task resumption
# is refused because the pinned CLI has no safe task-binding mechanism.
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# The helper is deliberately outside the image: this example can switch runtimes without rebuilding
# the Pi image, and a host edit is applied to the next disposable Pod.
# shellcheck source=runtime.sh
source "$dir/runtime.sh"

# The context is whatever the operator is already pointed at, so this script never acts on a cluster
# they did not choose. `docker-desktop` is the fallback for a kubeconfig with no current context set;
# CONTEXT still overrides for a one-off launch against another cluster.
#
# Resolved on first use rather than here: some modes refuse before doing anything (an unsupported
# `once` runtime), and those must not run a single kubectl command.
resolved_context=""
resolve_context() {
    if [[ -z "$resolved_context" ]]; then
        resolved_context="${CONTEXT:-$(kubectl config current-context 2>/dev/null || true)}"
        resolved_context="${resolved_context:-docker-desktop}"
    fi
    printf '%s\n' "$resolved_context"
}
BOUNDWRIGHT_AGENT="${BOUNDWRIGHT_AGENT:-pi}"
BOUNDWRIGHT_STACK="${BOUNDWRIGHT_STACK:-dotnet}"
instance="${INSTANCE:-}"
mode="${1:-debug}"
shift || true

# Runtime and stack switches are launcher options, not arguments for Pi or Codex. They may appear
# after the mode and task reference so existing commands remain valid and model flags are untouched.
declare -a launch_args=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --agent)
            BOUNDWRIGHT_AGENT="${2:-}"; shift 2 ;;
        --stack)
            BOUNDWRIGHT_STACK="${2:-}"; shift 2 ;;
        --agent=*) BOUNDWRIGHT_AGENT="${1#--agent=}"; shift ;;
        --stack=*) BOUNDWRIGHT_STACK="${1#--stack=}"; shift ;;
        *) launch_args+=("$1"); shift ;;
    esac
done
set -- ${launch_args[@]+"${launch_args[@]}"}
bw_runtime_validate

base_pod="agent-${BOUNDWRIGHT_AGENT}-${BOUNDWRIGHT_STACK}"
label="app.kubernetes.io/name=${base_pod}-example"

# Allocation is a create, not a read of what exists. The id used to be `max + 1` over the Pod list,
# and two launches reading that list at the same moment picked the same number: the second `apply`
# found the first's Pod already Running and attached to it, so two `pi` processes shared one
# /workspace and one session directory. A create is a compare-and-set on the name — the API server
# admits exactly one — so the loser is refused `AlreadyExists` and takes the next id rather than
# entering a Pod it does not own. An explicit INSTANCE still wins, for resuming a session.
#
# The bound keeps a cluster whose names are all taken from looping; running out is a refusal, never a
# fallback to an existing Pod.
allocation_attempts=20

if [[ -n "$instance" ]]; then
    # No dot in a Pod name, and DNS-1123 caps it at 63 characters.
    if [[ ! "$instance" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ ]]; then
        echo "INSTANCE must be lowercase letters, digits, or '-': got '$instance'" >&2
        exit 2
    fi
    pod="$base_pod-$instance"
else
    pod="$base_pod"
fi

# The interactive modes allocate. Deferred to `apply_interactive` because a task mode's repository is
# written into the manifest, so the Pod must not be created before `TASK_REPO` is known. Every other
# mode (`once`, `clean`, `list`, `delete`) keeps the base name it always used.
allocate=0
if [[ -z "$instance" ]]; then
    case "$mode" in
        debug|chat|rpc|developer|reviewer|fix|re-review) allocate=1 ;;
    esac
fi

# The entrypoint creates the provider config in a 0700 temp directory and exports
# PI_CODING_AGENT_DIR for the process it starts. `kubectl exec` starts a new process from the
# pod spec, so that variable is absent there and `pi` reports "No models available". Discover
# the directory the entrypoint made and put the variable back before the shell runs.
kube() { kubectl --context "$(resolve_context)" "$@"; }

# remove_task_state ROOT NUMBER: remove every prepared-state directory for a task under ROOT, and print
# one line per candidate. A state directory is named <role>-<number>[-<intent>], so the number is a middle
# field — `*-<n>` alone matches nothing, which is the defect this function exists to avoid.
#
# It lives here, not inline in the `clean` arm, so a test can run this exact code against a temporary
# directory: a stub that answers `kubectl exec` tests the stub, not the pattern.
remove_task_state() {
    local root="$1" number="$2" found=0 dir
    for dir in "$root"/*-"$number" "$root"/*-"$number"-*; do
        [ -d "$dir" ] || continue
        echo "removing $dir"
        rm -rf -- "$dir"
        found=1
    done
    [ "$found" = 1 ] || echo "no prepared state for #$number"
}

# tar_helpers writes the helpers and prompts to stdout as a tar stream.
#
# A function so the Python one-liner stays out of the middle of a shell pipeline, where a quoting slip is
# silent. `argv` is passed positionally rather than interpolated, so a path with a space is safe.
tar_helpers() {
    # `mode="w|"`, not `"w"`: standard output is a pipe, and the seekable mode calls `tell()` on it and
    # fails with "Illegal seek". The `|` form streams and needs no seeking.
    python3 -c '
import sys, tarfile
root, names = sys.argv[1], sys.argv[2:]
with tarfile.open(fileobj=sys.stdout.buffer, mode="w|") as archive:
    for name in names:
        archive.add(root + "/" + name, arcname=name)
    ' "$dir" start.sh runtime.sh container-notes.sh check.sh pi-context.sh pi-task.sh task-session.sh prompts
}

# ensure_container_notes: install the container boundary notes through the selected runtime's supported
# global instruction location. The helper preserves operator-owned Codex instructions and never writes
# into /workspace, so repository AGENTS.md files remain untouched.
#
# PI_CODING_AGENT_DIR is exported by the entrypoint for the process it starts, not for the container, so
# `kubectl exec` does not see it. Discover the directory the entrypoint made and pass it in; without it
# the helper cannot place the notes and reports that it installed nothing.
ensure_container_notes() {
    kube exec -i "$pod" -- bash -lc 'cat > /tmp/container-notes.sh && chmod 700 /tmp/container-notes.sh' <"$dir/container-notes.sh"
    kube exec "$pod" -- env "BOUNDWRIGHT_AGENT=$BOUNDWRIGHT_AGENT" bash -lc '
        agent_dir="$(ls -d /tmp/boundwright-pi-* 2>/dev/null | head -1)"
        PI_CODING_AGENT_DIR="$agent_dir" bash /tmp/container-notes.sh
    '
}

# parse_task_reference REF: split a task reference into TASK_NUMBER and TASK_REPO.
#
# `#n` alone only works in the repository the pod happens to hold. A URL is how a task is named anywhere
# else — another project, a fork, a PR someone pasted into a chat — so every form below is accepted:
#
#   136                                        a number, in this pod's repository
#   #136                                       the same
#   https://github.com/owner/repo/issues/136   an issue, in owner/repo whatever this pod holds
#   https://github.com/owner/repo/pull/136     a pull request
#   owner/repo#136                             a cross-repository reference
#
# Prints two lines, `number=…` and `repo=…`, with repo empty when the reference did not name one. Returns 1
# on anything it does not recognize — refused rather than guessed, because a wrong repository reviews the
# wrong code.
parse_task_reference() {
    local ref="$1" number="" repo=""

    case "$ref" in
        \#*)
            number="${ref#\#}"
            ;;
        https://github.com/*/*/issues/*|https://github.com/*/*/pull/*)
            # Trailing fragments, query strings, a final `/`, and a /files suffix are all common in a pasted
            # URL. The trailing slashes are stripped first and last, because `/pull/42/` and
            # `/pull/42/files/` both otherwise leave an empty last segment.
            local trimmed="${ref%%[?#]*}"
            while [[ "$trimmed" == */ ]]; do trimmed="${trimmed%/}"; done
            trimmed="${trimmed%/files}"
            trimmed="${trimmed%/commits}"
            while [[ "$trimmed" == */ ]]; do trimmed="${trimmed%/}"; done
            local path_part="${trimmed#https://github.com/}"
            # The first two path segments are owner/repo; the rest is the kind and the number.
            repo="$(cut -d/ -f1,2 <<<"$path_part")"
            number="${path_part##*/}"
            ;;
        http://*|https://*)
            # A non-GitHub host: the shape is not known, so refuse rather than strip the wrong segments.
            return 1
            ;;
        */*\#*)
            repo="${ref%%\#*}"
            number="${ref#*\#}"
            ;;
        *[!0-9]*)
            return 1
            ;;
        *)
            number="$ref"
            ;;
    esac

    # A number is the one part that must survive every form.
    [[ "$number" =~ ^[0-9]+$ ]] || return 1
    # A slug must look like owner/repo; anything else is a malformed reference, not a repository.
    if [[ -n "$repo" && ! "$repo" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]]; then
        return 1
    fi

    printf 'number=%s\nrepo=%s\n' "$number" "$repo"
}

# remote_is_repo REMOTE OWNER_REPO: whether a clone's origin URL names exactly owner/repo.
#
# A substring test is wrong here: `https://github.com/other/project.git` contains `other/proj`, so it would
# treat two different repositories as the same and leave the wrong checkout in place. The URL forms GitHub
# hands out all end with owner/repo, with or without `.git`, so a suffix match on those is exact.
remote_is_repo() {
    local remote="$1" repo="$2"
    case "$remote" in
        "github.com:$repo"|"github.com:$repo.git"|\
        *"github.com:$repo"|*"github.com:$repo.git"|\
        *"github.com/$repo"|*"github.com/$repo.git"|\
        "$repo") return 0 ;;
        *) return 1 ;;
    esac
}

# usage prints every call this script accepts, with the one thing each is for. One place, so `help`, a
# bad mode, and a missing task number cannot describe the script differently.
usage() {
    cat >&2 <<'USAGE'
Apply the example Pod and enter it, or prepare a role session inside it.

Session modes (each allocates its own Pod and its own /workspace):
  ./start.sh                     idle Pod, then a prepared shell (debug)
  ./start.sh chat [args...]      idle Pod, then the selected runtime's TUI
  ./start.sh rpc                 idle Pod, then Pi RPC over stdin, no session saved
  ./start.sh once                one-shot run, print the logs, delete the Pod (KEEP=1 keeps it)

Task modes (prepare the task, write the role prompt, start the selected runtime with both):
  ./start.sh developer <task>    issue        -> branch, change, tests, pull request
  ./start.sh reviewer <task>     PR           -> one review with inline findings
  ./start.sh fix <task>          PR           -> apply the previous review's findings, push
  ./start.sh re-review <task>    PR           -> verify the fixes since the previous review
  ./start.sh re-review <task> --full         -> force a full review instead of an incremental one

<task> is a number, a #number, owner/repo#number, or a GitHub URL. A URL is how a task in another
repository is named — the pod clones that repository instead of the one pod.yaml defaults to:
  ./start.sh reviewer 136
  ./start.sh developer https://github.com/other/project/issues/42
  ./start.sh re-review other/project/pull/42

Task state:
  ./start.sh clean <n>           remove prepared task text and session files for #n
  ./start.sh list                the Pods this example owns, with their phase
  ./start.sh delete [all]        remove one Pod (INSTANCE=<id>) or every Pod and both Secrets

This help:
  ./start.sh help | -h | --help  print this text and exit

Environment:
  BOUNDWRIGHT_AGENT  default runtime (pi or codex; CLI --agent wins)
  BOUNDWRIGHT_STACK  default toolchain (dotnet or java; CLI --stack wins)
  BOUNDWRIGHT_<AGENT>_<STACK>_IMAGE  immutable image override for a selected pair
  INSTANCE=<id>     reuse a named Pod instead of allocating one
  RESUMED=1         resume this task's previous Pi session; Codex refuses task resumption safely
  KEEP=1            with `once`, keep the Pod so the filesystem can be inspected
  CONTEXT=<name>    kubectl context (default: the current context of your kubeconfig)

Examples:
  ./start.sh chat --model boundwright/deepseek-v4.1-flash:cloud
  ./start.sh chat --agent codex --stack dotnet
  BOUNDWRIGHT_AGENT=codex BOUNDWRIGHT_STACK=java ./start.sh reviewer 136
  ./start.sh developer 123
  INSTANCE=2 ./start.sh chat
  RESUMED=1 ./start.sh reviewer 136
USAGE
}

# prepare_agent_env: the entrypoint exports PI_CODING_AGENT_DIR, GH_TOKEN, and the git credential
# helper variables for the process it starts. `kubectl exec` starts a NEW process from the pod spec,
# so none of that is inherited: `pi` reports no models, `gh auth status` says not logged in, and a
# push fails with "could not read Username" even though the entrypoint printed
# "gh authenticated from GITHUB_TOKEN". Put the same environment back before the shell runs.
# Task sessions restore GITHUB_TOKEN from the optional Secret volume themselves. This preamble also
# restores it for chat/debug/rpc, using command substitution so a file-created Secret's trailing newline
# does not become part of the token.
prepare_agent_env='
    agent_dir="$(ls -d /tmp/boundwright-pi-* 2>/dev/null | head -1)"
    if [ -n "$agent_dir" ]; then
        export PI_CODING_AGENT_DIR="$agent_dir"
    else
        echo "warning: no generated config directory found; pi will report no models" >&2
    fi
    if [ -r /run/secrets/boundwright/GITHUB_TOKEN ]; then
        GITHUB_TOKEN="$(cat /run/secrets/boundwright/GITHUB_TOKEN)"
        export GITHUB_TOKEN
    fi
    if [ -n "${GITHUB_TOKEN:-}" ]; then
        export GH_TOKEN="$GITHUB_TOKEN"
        export GIT_CONFIG_COUNT=1
        export GIT_CONFIG_KEY_0="credential.https://github.com.helper"
        export GIT_CONFIG_VALUE_0='"'"'!f() { echo "username=x-access-token"; echo "password=${GITHUB_TOKEN}"; }; f'"'"'
        export GIT_TERMINAL_PROMPT=0 GH_PROMPT_DISABLED=1
    fi
'

# render_pod FILE [sed-expression]: write the manifest with this instance's name, and optionally
# with the command replaced. A Pod cannot be patched after creation — spec.containers[*].args is
# immutable — so the one-shot command is rendered into a temp file rather than kept as a second
# manifest that would drift.
render_pod() {
    local out="$1" extra="${2:-}"
    sed -e "s|^  name: agent-pi-dotnet\$|  name: $pod|" \
        -e "s|app.kubernetes.io/name: agent-pi-dotnet-example|app.kubernetes.io/name: ${base_pod}-example|" \
        "$dir/pod.yaml" >"$out"
    local selected_image
    selected_image="$(bw_runtime_image)"
    # Keep the existing key's own indentation. Hard-coding it puts the image under whatever indents
    # the file happens to have nearby — a comment block, once — and kubectl then rejects the manifest.
    awk -v image="$selected_image" '
        !replaced && $1 == "image:" {
            match($0, /^[[:space:]]*/)
            $0 = substr($0, 1, RLENGTH) "image: " image
            replaced = 1
        }
        { print }
    ' "$out" >"$out.tmp" && mv "$out.tmp" "$out"
    # Docker Desktop provides host.docker.internal; Lima/K3s provides host.lima.internal. Keep the
    # manifest's Docker Desktop default for backwards compatibility, but let the operator select the
    # provider endpoint for the cluster being used without editing a tracked file.
    if [[ -n "${PI_BASE_URL:-}" ]]; then
        awk -v base_url="$PI_BASE_URL" '
            /name: PI_BASE_URL/ {
                sub(/value: "[^"]*"/, "value: \"" base_url "\"")
            }
            { print }
        ' "$out" >"$out.tmp" && mv "$out.tmp" "$out"
    fi
    # Lima's pod network cannot route to the host-only Ollama endpoint. Host networking is an explicit,
    # local-development exception; it is never enabled by pod.yaml's secure default.
    if [[ "${ALLOW_HOST_NETWORK:-0}" == 1 ]]; then
        awk '/^  restartPolicy:/ { print; print "  hostNetwork: true"; print "  dnsPolicy: ClusterFirstWithHostNet"; next } { print }' \
            "$out" >"$out.tmp" && mv "$out.tmp" "$out"
    fi
    # A reference that named a repository overrides whatever pod.yaml holds. Three values, because the clone,
    # `gh`, and `git push` each resolve the repository independently.
    if [[ -n "${TASK_REPO:-}" ]]; then
        # Rewritten with awk, not `sed -i … a\`: the append form differs between BSD and GNU sed, and a
        # rendered manifest that silently lacks the repository would review the wrong project.
        local repo_url="https://github.com/${TASK_REPO}.git"
        awk -v url="$repo_url" -v repo="$TASK_REPO" '
            /^      env:[[:space:]]*$/ { print; print "        - { name: REPOSITORY_URL, value: \"" url "\" }";
                                          print "        - { name: GH_REPO, value: \"" repo "\" }"; next }
            { print }
        ' "$out" >"$out.tmp" && mv "$out.tmp" "$out"
        if ! grep -q "REPOSITORY_URL, value: \"$repo_url\"" "$out"; then
            echo "render failed: REPOSITORY_URL not injected for $TASK_REPO" >&2
            exit 1
        fi
    fi

    if [[ -n "$extra" ]]; then
        sed -i.bak -e "$extra" "$out" && rm -f "$out.bak"
    fi
    if ! grep -qx "  name: $pod" "$out"; then
        echo "render failed: pod name not replaced in $out" >&2
        exit 1
    fi
    if ! grep -q "^[[:space:]]*image: $selected_image$" "$out"; then
        echo "render failed: selected image was not written" >&2
        exit 1
    fi
}

# create_allocated_pod: create the first Pod name the server accepts, setting `pod` to it.
#
# `kubectl create` of a named Pod either creates it or fails `AlreadyExists`; there is no window in
# which two launches believe the same name is free. A name that is taken belongs to another launch's
# Pod, so it is left alone — never deleted, relabelled, or entered — which is why the retry moves to
# the next id instead of applying over the one it found.
create_allocated_pod() {
    local n=1 rendered output
    while (( n <= allocation_attempts )); do
        pod="$base_pod-$n"
        rendered="$(mktemp)"
        render_pod "$rendered"
        if output="$(kube create -f "$rendered" 2>&1)"; then
            rm -f "$rendered"
            return 0
        fi
        rm -f "$rendered"
        case "$output" in
            *AlreadyExists*) n=$(( n + 1 )) ;;
            *)
                echo "allocating a pod failed; nothing was started: $output" >&2
                return 1
                ;;
        esac
    done
    echo "no free pod id in $allocation_attempts attempts; nothing was started" >&2
    return 1
}

# wait_ready: block until the Pod is Ready, and name why it is not when it never becomes Ready.
#
# The bare `kubectl wait` timeout says only "timed out waiting for the condition", which is the same
# line for a pull that failed authorization and for a container that crash-loops. The two are fixed
# differently, so the reason is read from the Pod's own status and events before exiting.
wait_ready() {
    local timeout="${1:-180s}" status="" reason="" message=""
    if kube wait --for=condition=Ready "pod/$pod" --timeout="$timeout" >/dev/null; then
        return 0
    fi
    echo "pod/$pod did not become Ready within $timeout" >&2
    status="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    reason="$(kube get pod "$pod" \
        -o jsonpath='{.status.containerStatuses[0].state.waiting.reason}' 2>/dev/null || true)"
    message="$(kube get pod "$pod" \
        -o jsonpath='{.status.containerStatuses[0].state.waiting.message}' 2>/dev/null || true)"
    [[ -n "$status" ]] && echo "  phase:   ${status}" >&2
    [[ -n "$reason" ]] && echo "  waiting: ${reason}" >&2
    [[ -n "$message" ]] && echo "  detail:  ${message}" >&2
    # A pull failure also records the registry's own answer, which the message above abbreviates.
    kube get events --field-selector "involvedObject.name=$pod" \
        -o jsonpath='{range .items[?(@.type=="Warning")]}  event:   {.reason}: {.message}{"\n"}{end}' \
        1>&2 2>/dev/null || true
    echo "  inspect: kubectl --context $(resolve_context) describe pod $pod" >&2
    return 1
}

# wait_entrypoint: block until the container's entrypoint has finished its own startup.
#
# `Ready` is true the moment the container starts, which is before the entrypoint has written the provider
# config and cloned the repository. A task mode exec'd in during that window finds an empty /workspace and
# no generated agent directory, and a reviewer that cannot fetch `pull/<n>/head` refuses rather than
# substitute a revision — the right refusal for a race that should not exist.
#
# The entrypoint's last startup act is `log "starting: $*"`, so its presence in the log is the signal that
# the clone is done. A container that has already exited has nothing left to wait for.
wait_entrypoint() {
    local timeout="${1:-120}" logs="" empty=0
    local deadline=$(( SECONDS + timeout ))
    while (( SECONDS < deadline )); do
        logs="$(kube logs "$pod" 2>/dev/null || true)"
        case "$logs" in
            *"[entrypoint] starting: "*|*"[entrypoint] ERROR: "*) return 0 ;;
        esac
        # A container that died during startup will never log the marker; a terminal phase has nothing
        # left to wait for, and the exec that follows reports the truth.
        case "$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)" in
            Failed|Succeeded) return 0 ;;
        esac
        # Every entrypoint startup step logs before it does the slow work, so an empty log means either
        # the entrypoint is already past startup or this cluster cannot read logs. Neither is a reason
        # to spend the timeout.
        if [[ -z "$logs" ]]; then
            empty=$(( empty + 1 ))
            (( empty >= 4 )) && return 0
        else
            empty=0
        fi
        sleep 0.5
    done
    echo "warning: the entrypoint did not finish starting within ${timeout}s; continuing" >&2
    return 0
}

apply_interactive() {
    local phase rendered
    if [[ "$allocate" == 1 ]]; then
        create_allocated_pod || exit 1
        wait_ready || exit 1
        wait_entrypoint
        return
    fi
    phase="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    case "$phase" in
        Running|Pending)
            kube label pod "$pod" "$label" --overwrite >/dev/null 2>&1 || true
            ;;
        *)
            kube delete pod "$pod" --ignore-not-found >/dev/null
            rendered="$(mktemp)"
            render_pod "$rendered"
            kube apply -f "$rendered" >/dev/null
            rm -f "$rendered"
            ;;
    esac
    wait_ready || exit 1
    wait_entrypoint
}

# Internal, not a documented mode: a copy of this file is shipped to the Pod, and `clean` runs it there so
# the removal loop exists once and is executed rather than pasted into an exec string. Nothing outside this
# script calls it, and `usage` does not list it.
if [[ "$mode" == "__clean" ]]; then
    # `mode` is $1 and was shifted off already, so the number is $1 now.
    remove_task_state "${STATE_ROOT:-/tmp/boundwright-sessions}" "${1:-}"
    exit 0
fi

case "$mode" in
    help|-h|--help)
        usage
        exit 0
        ;;
    debug)
        apply_interactive
        exec kubectl --context "$(resolve_context)" exec -it "$pod" -- \
            env "BOUNDWRIGHT_AGENT=$BOUNDWRIGHT_AGENT" "BOUNDWRIGHT_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$BOUNDWRIGHT_PREAMBLE"
                echo "PI_CODING_AGENT_DIR=${PI_CODING_AGENT_DIR:-<unset>}"
                echo "gh: $(gh auth status 2>&1 | grep -m1 -i "logged in" || echo "not logged in")"
                if [[ "${BOUNDWRIGHT_AGENT:-pi}" == codex ]]; then
                    echo 'try: codex --sandbox workspace-write --ask-for-approval on-request'
                else
                    echo 'try: pi --print "Reply only: OK"'
                fi
                exec bash -i
            '
        ;;
    chat)
        # Pi's TUI needs a TTY and a TERM it can render under. `-it` supplies the TTY; kubectl sets
        # TERM=dumb when it has no local terminal to copy from, so a dumb value is replaced here.
        apply_interactive
        # `chat` has no task preparation to carry the fallback, so the limits are installed here. Without
        # this, a pod on an older image runs with no warning that Docker and PostgreSQL are absent.
        ensure_container_notes
        term="${TERM:-xterm-256color}"
        case "$term" in dumb) term=xterm-256color ;; esac
        exec kubectl --context "$(resolve_context)" exec -it "$pod" -- \
            env "TERM=$term" "BOUNDWRIGHT_AGENT=$BOUNDWRIGHT_AGENT" "BOUNDWRIGHT_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$BOUNDWRIGHT_PREAMBLE"
                cd /workspace
                if [[ "${BOUNDWRIGHT_AGENT:-pi}" == codex ]]; then
                    exec codex --sandbox workspace-write --ask-for-approval on-request "$@"
                fi
                exec pi --no-approve "$@"
            ' bash "$@"
        ;;
    rpc)
        if [[ "$BOUNDWRIGHT_AGENT" != pi ]]; then
            echo "rpc is Pi-specific; use chat or a task mode with --agent codex" >&2
            exit 2
        fi
        apply_interactive
        exec kubectl --context "$(resolve_context)" exec -i "$pod" -- \
            env "BOUNDWRIGHT_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$BOUNDWRIGHT_PREAMBLE"
                exec pi --no-approve --mode rpc --no-session
            '
        ;;
    once)
        if [[ "$BOUNDWRIGHT_AGENT" != pi || "$BOUNDWRIGHT_STACK" != dotnet ]]; then
            echo "once supports only the existing pi/dotnet smoke path; refusing before creating a Pod" >&2
            exit 2
        fi
        rendered="$(mktemp)"
        render_pod "$rendered" \
            's|^      args: .*$|      args: ["bash", "-lc", "id; dotnet --version; pi --print '"'"'Reply only: ONCE-OK'"'"'"]|'
        grep -q 'ONCE-OK' "$rendered" || { echo 'render failed: args line not found' >&2; exit 1; }
        kube delete pod "$pod" --ignore-not-found >/dev/null
        kube apply -f "$rendered" >/dev/null
        rm -f "$rendered"
        kube wait --for=jsonpath='{.status.phase}'=Succeeded "pod/$pod" --timeout=300s || true
        kube logs "$pod"
        # A bare Pod has no garbage collector: unlike a Job, it keeps its terminal phase forever
        # until something deletes it. Remove it once the logs are read, unless KEEP=1 asks to
        # inspect the filesystem afterwards.
        if [[ "${KEEP:-}" == "1" ]]; then
            echo "keeping pod/$pod (KEEP=1): kubectl --context $(resolve_context) exec -it $pod -- bash"
        else
            kube delete pod "$pod" --ignore-not-found >/dev/null
        fi
        ;;
    clean)
        # Prepared task text and session history live in /tmp inside a Pod, not in the checkout, so they
        # outlive `delete`. Two things make the Pod hard to guess: task modes allocate `agent-pi-dotnet-N`,
        # and `clean` itself is not in the allocate list. So an explicit INSTANCE wins, and otherwise every
        # Pod this example owns is searched for state matching the number.
        number="${1:-}"
        [[ "$number" =~ ^[0-9]+$ ]] || { echo "usage: $0 clean <issue-or-pr-number>" >&2; exit 2; }

        if [[ -n "$instance" ]]; then
            targets=("$pod")
        else
            targets=()
            while IFS= read -r name; do
                [[ -n "$name" ]] && targets+=("$name")
            done < <(kube get pods -l "$label" -o jsonpath='{range .items[*]}{.metadata.name}{"\n"}{end}' 2>/dev/null || true)
            if (( ${#targets[@]} == 0 )); then
                echo "no pod from this example is running; nothing to clean" >&2
                exit 0
            fi
        fi

        # The loop itself is `remove_task_state`, defined beside `usage`, so a test can run the same code
        # against a temporary directory. It is shipped to the Pod inside this script's own body, which is
        # why the remote call invokes this script rather than pasting a copy of the loop.
        cleaned=0
        for target in "${targets[@]}"; do
            output="$(kube exec "$target" -- bash /tmp/start.sh __clean "$number" 2>&1 || true)"
            case "$output" in
                *"removing "*) cleaned=1 ;;
            esac
            # Name the Pod even when there is nothing to report: a search across several is only useful
            # if it says which Pod answered, including the ones that had no state.
            if [[ -n "$output" ]]; then
                sed "s/^/[$target] /" <<<"$output" >&2
            else
                echo "[$target] no access or no state; check the Pod is reachable" >&2
            fi
        done
        if (( cleaned == 0 )); then
            echo "nothing was removed; if the state is on a Pod that is not running, delete it instead" >&2
        fi
        ;;
    list)
        kube get pods -l "$label" -o custom-columns='NAME:.metadata.name,PHASE:.status.phase,AGE:.metadata.creationTimestamp' || true
        ;;
    delete)
        if [[ "${1:-}" == "all" ]]; then
            kube delete pods -l "$label" --ignore-not-found
            kube delete secret agent-git agent-github --ignore-not-found
        elif [[ -n "${INSTANCE:-}" ]]; then
            kube delete pod "$pod" --ignore-not-found
            # The Secrets are shared by every instance, so they go only when nothing is left.
            if [[ -z "$(kube get pods -l "$label" -o name 2>/dev/null)" ]]; then
                kube delete secret agent-git agent-github --ignore-not-found
            fi
        else
            # Refuse rather than guess. `delete` used to target the base Pod, which is now one of
            # several, so a bare `delete` could remove the session another terminal is using.
            echo "which one? pass INSTANCE=<id> or 'delete all'." >&2
            kube get pods -l "$label" -o custom-columns='NAME:.metadata.name,PHASE:.status.phase' >&2 || true
            exit 2
        fi
        ;;
    developer|reviewer|fix|re-review)
        # The number is the task. A mode without one has nothing to prepare, so it is refused rather
        # than started as a chat with no context.
        reference="${1:-}"
        shift || true
        parsed=""
        if ! parsed="$(parse_task_reference "$reference")"; then
            echo "usage: $0 $mode <issue-or-pr>" >&2
            echo "  where <issue-or-pr> is 123, #123, owner/repo#123, or a GitHub URL:" >&2
            echo "    https://github.com/owner/repo/issues/123     (an issue)" >&2
            echo "    https://github.com/owner/repo/pull/123       (a pull request)" >&2
            echo "  the URL form is how a task in another repository is named; a bare number uses" >&2
            echo "  whatever repository this pod holds." >&2
            exit 2
        fi
        number="$(sed -n 's/^number=//p' <<<"$parsed")"
        task_repo="$(sed -n 's/^repo=//p' <<<"$parsed")"
        case "$mode" in
            developer) role=developer; intent=review ;;
            fix)       role=developer; intent=fix ;;
            reviewer)  role=reviewer;  intent=review ;;
            re-review) role=reviewer;  intent=re-review ;;
        esac
        full=0
        # Consent to replace a reused Pod's checkout with the task's repository. A Pod's environment is
        # fixed at creation, so the host cannot re-point it; this is forwarded for `task-session.sh`, which
        # is the only place the replacement can happen.
        replace_checkout="${BOUNDWRIGHT_REPLACE_CHECKOUT:-0}"
        [[ "$replace_checkout" == "1" ]] || replace_checkout=0
        # `declare -a` before any element is appended: `declare` after an assignment would reset it.
        declare -a forwarded=()
        for extra in "$@"; do
            case "$extra" in
                # `--full` is this launcher's; everything else is Pi's and is forwarded unchanged, so
                # `./start.sh developer 123 --model …` reaches Pi the way `./start.sh chat --model …` does.
                --full) full=1 ;;
                *) forwarded+=("$extra") ;;
            esac
        done

        # The helpers are copied into the pod on every start, so a host edit takes effect without a
        # rebuild. They land in /tmp, not /workspace: the checkout stays exactly the code under work.
        # A reference that names a repository must reach the container, because the Pod is created from
        # pod.yaml whose workspace is an emptyDir. Without this, `#42` in another project would review this
        # one's #42 — the worst possible silent substitution.
        #
        # Two paths, and the second is the one that used to leak: a *new* Pod gets the values in its
        # manifest, while a *reused* Pod cannot (env is immutable after creation), so it is refused unless
        # the operator consents to replacing the checkout. Without this, a `Running` Pod silently reviewed
        # its own repository for a URL that named another.
        if [[ -n "$task_repo" && "$allocate" == 1 ]]; then
            # A fresh Pod carries the repository in its manifest, and there is no existing checkout to
            # compare it with.
            TASK_REPO="$task_repo" apply_interactive
        elif [[ -n "$task_repo" ]]; then
            existing_phase="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
            case "$existing_phase" in
                Running|Pending)
                    held_repo="$(kube exec "$pod" -- bash -lc '
                        git -C "${WORKSPACE_DIR:-/workspace}" remote get-url origin 2>/dev/null || true
                    ' 2>/dev/null || true)"
                    if [[ -z "$held_repo" ]] || remote_is_repo "$held_repo" "$task_repo"; then
                        : # the same repository, or an empty checkout the clone will fill
                    elif [[ "$replace_checkout" == "1" ]]; then
                        # The operator consented to losing this checkout, and only the container can act
                        # on it: the exec environment below is what `task-session.sh` reads.
                        echo "note: $pod holds $held_repo; replacing it with $task_repo at your request" >&2
                    else
                        # Refused without consent: a Pod's environment is fixed at creation, and its
                        # checkout may hold work nobody can recover. A fresh instance is one command away.
                        echo "$pod holds $held_repo, and task #$number belongs to $task_repo." >&2
                        echo "A Pod cannot be re-pointed at another repository. Start a fresh session" >&2
                        echo "instead (omit INSTANCE):" >&2
                        echo "  $0 $mode $reference" >&2
                        echo "or replace this Pod's checkout, losing it, with:" >&2
                        echo "  BOUNDWRIGHT_REPLACE_CHECKOUT=1 $0 $mode $reference" >&2
                        exit 5
                    fi
                    apply_interactive
                    ;;
                *)
                    TASK_REPO="$task_repo" apply_interactive
                    ;;
            esac
        else
            apply_interactive
        fi
        ensure_container_notes
        # `prompts/` rides along: `pi-context.sh` copies from it, and a prompt left behind on the host
        # would make the session start with no instructions at all.
        #
        # Written by Python's `tarfile`, not `tar`. macOS tags every file with `com.apple.provenance`, a
        # kernel-set extended attribute that `xattr -cr` cannot remove and bsdtar has no switch to skip;
        # it is encoded in a header the container's tar does not understand, so every start printed a dozen
        # "Ignoring unknown extended header keyword" lines before the session began. Python writes no
        # xattrs, and its output is an ordinary tar stream.
        tar_helpers | kube exec -i "$pod" -- tar -C /tmp -xf - || {
            echo "copying the task helpers into the pod failed" >&2
            exit 1
        }
        kube exec "$pod" -- chmod 700 /tmp/start.sh /tmp/check.sh /tmp/pi-context.sh /tmp/pi-task.sh /tmp/task-session.sh
        kube exec "$pod" -- chmod -R a+rX /tmp/prompts
        # One stable name for the container's validation, available in every mode — `chat` included. It is a
        # link, so a helper edit on the host takes effect on the next start without an image rebuild.
        kube exec "$pod" -- sh -c 'mkdir -p /usr/local/bin 2>/dev/null; ln -sf /tmp/check.sh /usr/local/bin/bw-check 2>/dev/null ||
            { mkdir -p /tmp/bin && ln -sf /tmp/check.sh /tmp/bin/bw-check; }'

        term="${TERM:-xterm-256color}"
        case "$term" in dumb) term=xterm-256color ;; esac
        # PI_EXTRA_ARGS is passed newline-separated so one argument containing a space stays one
        # argument. `--full` was consumed above and cannot appear here.
        extra_args=""
        # `${arr[@]+…}`, not `${arr[@]}`: bash 3.2 (macOS) reports an *empty declared* array as unset
        # under `set -u`, which made every `developer N` with no Pi arguments die at this line.
        for extra in ${forwarded[@]+"${forwarded[@]}"}; do
            extra_args+="$extra"$'\n'
        done
        exec kubectl --context "$(resolve_context)" exec -it "$pod" -- \
            env "TERM=$term" \
                "TASK_ROLE=$role" "TASK_INTENT=$intent" "TASK_NUMBER=$number" \
                "BOUNDWRIGHT_AGENT=$BOUNDWRIGHT_AGENT" "BOUNDWRIGHT_STACK=$BOUNDWRIGHT_STACK" \
                "GH_REPO=$task_repo" "TASK_REPO=$task_repo" \
                "TASK_FULL=$full" "TASK_RESUME=${RESUMED:-0}" "PI_EXTRA_ARGS=$extra_args" \
                "BOUNDWRIGHT_REPLACE_CHECKOUT=$replace_checkout" \
            /tmp/task-session.sh
        ;;
    *)
        echo "unknown mode: $mode" >&2
        echo >&2
        usage
        exit 2
        ;;
esac
