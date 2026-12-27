#!/usr/bin/env bash
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$dir/runtime.sh"

assert_eq() {
    local expected="$1" actual="$2" message="$3"
    if [[ "$expected" != "$actual" ]]; then
        echo "FAIL: $message (expected '$expected', got '$actual')" >&2
        exit 1
    fi
}

BOUNDWRIGHT_AGENT=pi BOUNDWRIGHT_STACK=dotnet
bw_runtime_validate
assert_eq pi "$(bw_runtime_command | head -1)" "Pi command selected"
assert_eq 1 "$(bw_runtime_command | grep -c -- '--no-approve')" "Pi approval flag selected"
assert_eq "ghcr.io/boundwright/boundwright/agent-pi-dotnet@sha256:47cf89de96b65666c8b2be89f7342acadbf5f088abcd5d58e4ebfcb6ae736904" \
    "$(bw_runtime_image)" "default Pi .NET image remains pinned"

BOUNDWRIGHT_AGENT=codex BOUNDWRIGHT_STACK=java
BOUNDWRIGHT_CODEX_JAVA_IMAGE='registry.example/codex-java@sha256:abc123'
bw_runtime_validate
assert_eq codex "$(bw_runtime_command | head -1)" "Codex command selected"
assert_eq 1 "$(bw_runtime_command | grep -c -- '--sandbox')" "Codex sandbox flag selected"
assert_eq "$BOUNDWRIGHT_CODEX_JAVA_IMAGE" "$(bw_runtime_image)" "Codex Java image is selected independently"

if BOUNDWRIGHT_AGENT=other BOUNDWRIGHT_STACK=dotnet bw_runtime_validate 2>/dev/null; then
    echo 'FAIL: unsupported runtime was accepted' >&2
    exit 1
fi
if BOUNDWRIGHT_AGENT=pi BOUNDWRIGHT_STACK=python bw_runtime_validate 2>/dev/null; then
    echo 'FAIL: unsupported stack was accepted' >&2
    exit 1
fi

echo 'runtime launcher checks passed'
