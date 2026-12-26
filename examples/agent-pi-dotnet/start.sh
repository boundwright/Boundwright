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
# a checkout. A fresh session is the default; RESUMED=1 resumes this task's previous one.
set -euo pipefail

context="${CONTEXT:-docker-desktop}"
base_pod=agent-pi-dotnet
instance="${INSTANCE:-}"
label="app.kubernetes.io/name=agent-pi-dotnet-example"
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mode="${1:-debug}"
shift || true

# allocate_instance picks the next free id by looking at what already exists. `chat` and the other
# interactive modes call this when INSTANCE is unset: sharing one Pod between terminals shares one
# container, one /workspace, and one Pi session directory, so three terminals became three `pi`
# processes editing the same checkout. An explicit INSTANCE still wins, for resuming a session.
allocate_instance() {
    local used max=0 name n
    used="$(kubectl --context "$context" get pods -o name 2>/dev/null | sed 's|^pod/||' || true)"
    for name in $used; do
        case "$name" in
            "$base_pod") n=0 ;;
            "$base_pod"-*) n="${name#"$base_pod"-}"; [[ "$n" =~ ^[0-9]+$ ]] || continue ;;
            *) continue ;;
        esac
        # `if`, not `(( … )) && …`: a false arithmetic test returns 1, and under `set -e` that
        # can end the script instead of just skipping the assignment.
        if (( n > max )); then
            max="$n"
        fi
    done
    echo $(( max + 1 ))
}

if [[ -z "$instance" ]]; then
    case "$mode" in
        debug|chat|rpc|developer|reviewer|fix|re-review) instance="$(allocate_instance)" ;;
    esac
fi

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

# The entrypoint creates the provider config in a 0700 temp directory and exports
# PI_CODING_AGENT_DIR for the process it starts. `kubectl exec` starts a new process from the
# pod spec, so that variable is absent there and `pi` reports "No models available". Discover
# the directory the entrypoint made and put the variable back before the shell runs.
kube() { kubectl --context "$context" "$@"; }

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

# usage prints every call this script accepts, with the one thing each is for. One place, so `help`, a
# bad mode, and a missing task number cannot describe the script differently.
usage() {
    cat >&2 <<'USAGE'
Apply the example Pod and enter it, or prepare a role session inside it.

Session modes (each allocates its own Pod and its own /workspace):
  ./start.sh                     idle Pod, then a prepared shell (debug)
  ./start.sh chat [args...]      idle Pod, then Pi's TUI; extra args go to pi
  ./start.sh rpc                 idle Pod, then Pi RPC over stdin, no session saved
  ./start.sh once                one-shot run, print the logs, delete the Pod (KEEP=1 keeps it)

Task modes (prepare the task, write the role prompt, start Pi with both):
  ./start.sh developer <n>       issue #n     -> branch, change, tests, pull request
  ./start.sh reviewer <n>        PR #n        -> one review with inline findings
  ./start.sh fix <n>             PR #n        -> apply the previous review's findings, push
  ./start.sh re-review <n>       PR #n        -> verify the fixes since the previous review
  ./start.sh re-review <n> --full            -> force a full review instead of an incremental one

Task state:
  ./start.sh clean <n>           remove prepared task text and session files for #n
  ./start.sh list                the Pods this example owns, with their phase
  ./start.sh delete [all]        remove one Pod (INSTANCE=<id>) or every Pod and both Secrets

This help:
  ./start.sh help | -h | --help  print this text and exit

Environment:
  INSTANCE=<id>     reuse a named Pod instead of allocating one
  RESUMED=1         resume this task's previous Pi session instead of starting a fresh one
  KEEP=1            with `once`, keep the Pod so the filesystem can be inspected
  CONTEXT=<name>    kubectl context (default docker-desktop)

Examples:
  ./start.sh chat --model boundwright/deepseek-v4.1-flash:cloud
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
# The credential helper reads $GITHUB_TOKEN at call time, so only the variables are restored —
# the secret itself is already in the container environment from the Secret.
prepare_agent_env='
    agent_dir="$(ls -d /tmp/boundwright-pi-* 2>/dev/null | head -1)"
    if [ -n "$agent_dir" ]; then
        export PI_CODING_AGENT_DIR="$agent_dir"
    else
        echo "warning: no generated config directory found; pi will report no models" >&2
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
    sed -e "s|^  name: $base_pod\$|  name: $pod|" "$dir/pod.yaml" >"$out"
    if [[ -n "$extra" ]]; then
        sed -i.bak -e "$extra" "$out" && rm -f "$out.bak"
    fi
    if ! grep -qx "  name: $pod" "$out"; then
        echo "render failed: pod name not replaced in $out" >&2
        exit 1
    fi
}

apply_interactive() {
    local phase
    phase="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    case "$phase" in
        Running|Pending)
            kube label pod "$pod" "$label" --overwrite >/dev/null 2>&1 || true
            ;;
        *)
            kube delete pod "$pod" --ignore-not-found >/dev/null
            local rendered
            rendered="$(mktemp)"
            render_pod "$rendered"
            kube apply -f "$rendered" >/dev/null
            rm -f "$rendered"
            ;;
    esac
    kube wait --for=condition=Ready "pod/$pod" --timeout=180s >/dev/null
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
        exec kubectl --context "$context" exec -it "$pod" -- \
            env "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                echo "PI_CODING_AGENT_DIR=${PI_CODING_AGENT_DIR:-<unset>}"
                echo "gh: $(gh auth status 2>&1 | grep -m1 -i "logged in" || echo "not logged in")"
                echo "try: pi --print \"Reply only: OK\""
                exec bash -i
            '
        ;;
    chat)
        # Pi's TUI needs a TTY and a TERM it can render under. `-it` supplies the TTY; kubectl sets
        # TERM=dumb when it has no local terminal to copy from, so a dumb value is replaced here.
        apply_interactive
        term="${TERM:-xterm-256color}"
        case "$term" in dumb) term=xterm-256color ;; esac
        exec kubectl --context "$context" exec -it "$pod" -- \
            env "TERM=$term" "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                cd /workspace
                exec pi --no-approve "$@"
            ' bash "$@"
        ;;
    rpc)
        apply_interactive
        exec kubectl --context "$context" exec -i "$pod" -- \
            env "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                exec pi --no-approve --mode rpc --no-session
            '
        ;;
    once)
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
            echo "keeping pod/$pod (KEEP=1): kubectl --context $context exec -it $pod -- bash"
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
        number="${1:-}"
        shift || true
        if [[ ! "$number" =~ ^[0-9]+$ ]]; then
            echo "usage: $0 $mode <issue-or-pr-number>" >&2
            case "$mode" in
                developer) echo "  for example: $0 developer 123   (an issue)" >&2 ;;
                reviewer)  echo "  for example: $0 reviewer 136    (a pull request)" >&2 ;;
                fix)       echo "  for example: $0 fix 136         (a pull request with review findings)" >&2 ;;
                re-review) echo "  for example: $0 re-review 136   (a pull request with fixes to verify)" >&2 ;;
            esac
            exit 2
        fi
        case "$mode" in
            developer) role=developer; intent=review ;;
            fix)       role=developer; intent=fix ;;
            reviewer)  role=reviewer;  intent=review ;;
            re-review) role=reviewer;  intent=re-review ;;
        esac
        full=0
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
        apply_interactive
        tar -C "$dir" -cf - start.sh check.sh pi-context.sh pi-task.sh task-session.sh \
            | kube exec -i "$pod" -- tar -C /tmp -xf - || {
                echo "copying the task helpers into the pod failed" >&2
                exit 1
            }
        kube exec "$pod" -- chmod 700 /tmp/start.sh /tmp/check.sh /tmp/pi-context.sh /tmp/pi-task.sh /tmp/task-session.sh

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
        exec kubectl --context "$context" exec -it "$pod" -- \
            env "TERM=$term" "FORGE_FLEET_PREAMBLE=$prepare_agent_env" \
                "TASK_ROLE=$role" "TASK_INTENT=$intent" "TASK_NUMBER=$number" \
                "TASK_FULL=$full" "TASK_RESUME=${RESUMED:-0}" "PI_EXTRA_ARGS=$extra_args" \
            bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                exec /tmp/task-session.sh
            '
        ;;
    *)
        echo "unknown mode: $mode" >&2
        echo >&2
        usage
        exit 2
        ;;
esac
