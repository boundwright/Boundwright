#!/usr/bin/env bash
# Verify the Codex agent image's pinned runtime, capabilities, toolchain, and isolation claims.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/agent-codex"
dockerfile="$context/Dockerfile"
pin="$(grep -oE '^ARG CODEX_VERSION=[^ ]+' "$dockerfile" | cut -d= -f2)"
image="boundwright/agent-codex:verify"

pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

echo "== building ${image}"
docker build --file "$dockerfile" --tag "$image" "$context" >/dev/null

echo "== non-root user and pinned Codex version"
uid="$(docker run --rm --entrypoint id "$image" -u)"
[ "$uid" = 10001 ] || fail "image runs as uid ${uid}, expected 10001"
pass "image runs as uid 10001"
installed="$(docker run --rm --entrypoint codex "$image" --version)"
[ "$installed" = "$pin" ] || fail "codex --version reports '${installed}', Dockerfile pins '${pin}'"
pass "codex --version reports ${pin}"

echo "== shared development utilities"
docker run --rm --entrypoint bash "$image" -c '
    set -eu
    for tool in bash git gh helm python3 rg tini unzip jq; do command -v "$tool" >/dev/null || exit 1; done
' || fail "one or more shared development utilities are missing"
pass "git, gh, helm, shell, Python 3, ripgrep, tini, unzip, and jq are available"

echo "== no Pi dependency and no embedded credentials"
docker run --rm --entrypoint bash "$image" -c '
    set -eu
    ! command -v pi >/dev/null
    ! test -e /opt/boundwright/agent
    ! find /home /root /opt /workspace \( -name auth.json -o -name models.json \) -print -quit | grep -q .
    ! env | grep -qE "^(CODEX_API_KEY|OPENAI_API_KEY|PI_API_KEY)="
' || fail "Pi or credential material is present in the image"
pass "no Pi executable, Pi bridge, auth file, or API key is embedded"

echo "== runtime directories support read-only rootfs mounts"
docker run --rm --read-only \
    --tmpfs /tmp:rw,noexec,nosuid,nodev \
    --tmpfs /home/agent/.codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --tmpfs /tmp/boundwright-codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --entrypoint bash "$image" -c '
        set -eu
        test "$(id -u)" = 10001
        test -w "$CODEX_HOME" && touch "$CODEX_HOME/probe"
        test -w "$TMPDIR" && touch "$TMPDIR/probe"
    ' || fail "Codex runtime directories are not writable under read-only rootfs mounts"
pass "CODEX_HOME and TMPDIR are writable mount points under read-only rootfs"

echo "== capability probes"
docker run --rm --entrypoint verify-codex-capabilities "$image" | sed 's/^/    /'
pass "codex exec --json and codex app-server --listen stdio:// parse successfully"

echo "== immutable image-owned files"
docker run --rm --entrypoint bash "$image" -c '
    set -eu
    test ! -w /usr/local/bin/codex
    test ! -w /usr/local/bin/verify-runtime
    test ! -w /usr/local/bin/verify-codex-capabilities
    test ! -w /opt/boundwright/container-notes.md
' || fail "image-owned runtime files are writable by uid 10001"
pass "runtime binary, probes, and container notes are not writable by the agent"

echo "Codex image verification passed."
