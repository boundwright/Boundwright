#!/usr/bin/env bash
# Regression tests for the publication contract used by agent-images.yml.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
guard="$repo_root/scripts/m0/verify-agent-image-publication.sh"
valid='ghcr.io/boundwright/boundwright/agent-codex-base@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'

pass=0
fail=0
expect_success() {
    if BASE_CHANGED="$1" PUBLISH_BASE_RESULT="$2" BASE_REFERENCE="$3" EVENT_NAME="$4" REF="$5" "$guard" >/dev/null 2>&1; then
        pass=$((pass + 1))
    else
        echo "FAIL: expected publication decision to pass: $*" >&2
        fail=$((fail + 1))
    fi
}
expect_failure() {
    if BASE_CHANGED="$1" PUBLISH_BASE_RESULT="$2" BASE_REFERENCE="$3" EVENT_NAME="$4" REF="$5" "$guard" >/dev/null 2>&1; then
        echo "FAIL: expected publication decision to fail: $*" >&2
        fail=$((fail + 1))
    else
        pass=$((pass + 1))
    fi
}

# An unchanged base may resolve the already-published digest; a changed base must consume this run's digest.
expect_success false skipped "$valid" push refs/heads/main
expect_success true success "$valid" push refs/heads/main

# Failed, cancelled, or digest-less publication can never feed a flavour.
expect_failure true failure "$valid" push refs/heads/main
expect_failure true cancelled "$valid" push refs/heads/main
expect_failure true success '' push refs/heads/main
expect_failure true success "${valid%@*}@sha256:deadbeef" push refs/heads/main

# Pull requests and manual runs from a feature branch never replace production tags.
expect_failure true success "$valid" pull_request refs/heads/main
expect_failure false skipped "$valid" workflow_dispatch refs/heads/feature

if (( fail > 0 )); then
    echo "$fail publication regression(s) failed; $pass passed" >&2
    exit 1
fi
echo "agent image publication checks passed ($pass cases)"
