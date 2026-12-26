#!/usr/bin/env bash
# Run the validation this container can actually perform, print one line per step, and keep the full
# log outside the checkout so a model never has to read it into its context to learn a fact that fits
# on one line.
#
# Why a helper and not three raw commands: `dotnet build` prints hundreds of lines to say "succeeded",
# and a model that reads them pays for all of it to learn nothing. The failure path is the opposite —
# the errors are what matter — so a failing step prints its error lines and the command that yields
# the rest.
#
# Project selection is measured, not assumed: of the six test projects, this container can run the
# four whose files never reference PostgreSQL or Testcontainers. `list` prints them, so the claim is
# checkable rather than asserted. The other two are delegated to CI, and this script says so instead
# of reporting them as green.
#
# The checkout is never written: logs go to $BOUNDWRIGHT_CHECK_LOG_DIR, defaulting to a directory
# under the system temp root, never to `artifacts/` or the working tree.
#
# Usage:
#   ./check.sh all         build, the runnable tests, format
#   ./check.sh build|test|format|analyzers
#   ./check.sh list        the steps and the test projects, with why each is or is not runnable
#   ./check.sh log NAME    the full log of the most recent run of NAME
#
# Exit code: the last step's own code, unchanged. A failing step never reports 0.
set -uo pipefail

self="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"

log_dir="${BOUNDWRIGHT_CHECK_LOG_DIR:-${TMPDIR:-/tmp}}"
# TMPDIR may carry a trailing separator; joining it twice would print `//` in every path we show.
log_dir="${log_dir%/}/boundwright-check-$(id -u)"
mkdir -p "$log_dir"
chmod 700 "$log_dir"

solution="Boundwright.sln"
# Runnable here: no `Testcontainers`, no `PostgresFixture`, no Docker socket. Keeping this an explicit
# list rather than a glob means a new project is a deliberate decision, not a silent extra step.
runnable_projects=(
    tests/unit/Boundwright.Contracts.Tests
    tests/unit/Boundwright.Integrations.Tests
    tests/unit/Boundwright.Worker.Tests
    tests/unit/Boundwright.Supervisor.Tests
)
infra_projects=(
    tests/unit/Boundwright.ControlPlane.Tests
    tests/unit/Boundwright.LlmGateway.Tests
)

# err_lines prints the interesting part of a failed log: compiler and test-failure lines, then the
# tail, bounded. Reading 400 lines of MSBuild output to find one CS0123 is the cost this avoids.
err_lines() {
    local file="$1" n="${2:-25}"
    grep -E '(^|: )(error|Error|FAIL|Failed!|CS[0-9]{4}|warning CS)' "$file" 2>/dev/null | head -n "$n" || true
    if ! grep -qE 'error|FAIL' "$file" 2>/dev/null; then
        tail -n "$n" "$file"
    fi
}

step() {
    local name="$1"; shift
    local log="$log_dir/$name.log"
    local start
    start="$(date +%s)"
    "$@" >"$log" 2>&1
    local status=$?
    local seconds=$(( $(date +%s) - start ))
    if (( status == 0 )); then
        printf '✓ %-10s %3ss  ok\n' "$name" "$seconds"
    else
        printf '✗ %-10s %3ss  exit %s — first errors below; full log: %s\n' \
            "$name" "$seconds" "$status" "$log"
        err_lines "$log" | sed 's/^/    /'
        printf '    inspect: %s log %s\n' "$self" "$name"
    fi
    return "$status"
}

do_build() {
    dotnet build "$solution" -warnaserror
}

do_test() {
    local project failed=0
    for project in "${runnable_projects[@]}"; do
        echo "== $project"
        dotnet test "$project" --no-build --nologo -v minimal || failed=1
    done
    return "$failed"
}

do_format() {
    dotnet format "$solution" --verify-no-changes --no-restore
}

do_analyzers() {
    # Compares against origin/main, which a shallow clone may not have. Fall back to the working tree
    # diff so the step still answers "did I introduce a finding".
    if git rev-parse --verify --quiet origin/main >/dev/null; then
        ./scripts/ci/check-analyzers.sh origin/main
    elif [[ -x ./scripts/ci/check-analyzers.sh ]]; then
        ./scripts/ci/check-analyzers.sh HEAD
    else
        echo "check-analyzers.sh is missing"
        return 1
    fi
}

summary() {
    cat <<TEXT
Constrained validation — what this container can and cannot prove.

  runs here:   ${runnable_projects[*]}
  delegated:   ${infra_projects[*]}  (need PostgreSQL via Testcontainers and a Docker daemon)
  docker:      $(
        if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
            echo "reachable — still not used; this image mounts no socket"
        else
            echo "unavailable — no daemon; do not try to start one"
        fi
    )
  logs:        $log_dir  (outside the checkout; \`check.sh log <step>\`)

CI's "Build, test, format" check for the exact revision is the evidence for the delegated half.
Say so; never report it as passing locally.
TEXT
}

case "${1:-all}" in
    -h|--help)
        sed -n '2,25p' "$self" | sed 's/^# \?//'
        ;;
    list)
        summary
        ;;
    build) do_build ;;
    test) do_test ;;
    format) do_format ;;
    analyzers) do_analyzers ;;
    log)
        name="${2:-}"
        [[ -n "$name" ]] || { echo "usage: check.sh log <build|test|format|analyzers>" >&2; exit 2; }
        [[ -f "$log_dir/$name.log" ]] || { echo "no log for '$name' in $log_dir" >&2; exit 2; }
        exec cat "$log_dir/$name.log"
        ;;
    all)
        summary
        echo
        status=0
        step build do_build < /dev/null || status=1
        step test do_test < /dev/null || status=1
        step format do_format < /dev/null || status=1
        # Analyzers need the build's output and are the slowest step; they run only after a green
        # build, because an analyzer diff on a broken compile reports the compiler's noise.
        if (( status == 0 )); then
            step analyzers do_analyzers < /dev/null || status=1
        fi
        echo
        if (( status == 0 )); then
            echo "Local gate green. Postgres-backed tests still run only in CI."
        else
            echo "Local gate red — fix the failed step above before continuing."
        fi
        exit "$status"
        ;;
    *)
        echo "usage: check.sh [all|build|test|format|analyzers|list|log <step>]" >&2
        exit 2
        ;;
esac
