#!/usr/bin/env bash
# Verify the Codex agent image's pinned runtime, capabilities, toolchain, and isolation claims.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/agent-codex"
dockerfile="$context/Dockerfile"
pin="$(grep -oE '^ARG CODEX_VERSION=[^ ]+' "$dockerfile" | cut -d= -f2)"
image_base="boundwright/agent-codex-base:local"
image_dotnet="boundwright/agent-codex-dotnet:verify"
image_java="boundwright/agent-codex-java:verify"

pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

echo "== building ${image_base}"
docker build --file "$dockerfile" --tag "$image_base" "$context" >/dev/null

for flavour in dotnet java; do
    image="boundwright/agent-codex-$flavour:verify"
    echo "== building ${image}"
    docker build --file "$repo_root/images/agent-codex-$flavour/Dockerfile" \
        --build-arg "BASE_IMAGE=$image_base" --tag "$image" \
        "$repo_root/images/agent-codex-$flavour" >/dev/null
done

echo "== non-root user and pinned Codex version"
uid="$(docker run --rm --entrypoint id "$image_base" -u)"
[ "$uid" = 10001 ] || fail "image runs as uid ${uid}, expected 10001"
pass "image runs as uid 10001"
installed="$(docker run --rm --network none --entrypoint codex "$image_base" --version)"
expected="codex-cli ${pin}"
[ "$installed" = "$expected" ] || fail "codex --version reports '${installed}', Dockerfile pins '${expected}'"
pass "codex --version reports ${expected}"

echo "== shared development utilities"
docker run --rm --network none --entrypoint bash "$image_base" -c '
    set -eu
    for tool in bash git gh helm python3 rg tini unzip jq; do command -v "$tool" >/dev/null || exit 1; done
' || fail "one or more shared development utilities are missing"
pass "git, gh, helm, shell, Python 3, ripgrep, tini, unzip, and jq are available"

echo "== no Pi dependency and no embedded credentials"
docker run --rm --network none --entrypoint bash "$image_base" -c '
    set -eu
    ! command -v pi >/dev/null
    ! command -v docker >/dev/null
    ! command -v psql >/dev/null
    ! test -S /var/run/docker.sock
    ! test -S /run/docker.sock
    ! test -e /opt/boundwright/agent
    ! find /home /root /opt /workspace \( -name auth.json -o -name models.json \) -print -quit | grep -q .
    ! env | grep -qE "^(CODEX_API_KEY|OPENAI_API_KEY|PI_API_KEY)="
' || fail "Pi or credential material is present in the image"
pass "no Pi executable, Pi bridge, auth file, or API key is embedded"

echo "== runtime directories support read-only rootfs mounts"
docker run --rm --read-only \
    --network none \
    --tmpfs /tmp:rw,noexec,nosuid,nodev \
    --tmpfs /home/agent/.codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --tmpfs /tmp/boundwright-codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --entrypoint bash "$image_base" -c '
        set -eu
        test "$(id -u)" = 10001
        test "$CODEX_HOME" = /home/agent/.codex
        test "$TMPDIR" = /tmp/boundwright-codex
        test -w "$CODEX_HOME" && touch "$CODEX_HOME/probe"
        test -w "$TMPDIR" && touch "$TMPDIR/probe"
        test -w /tmp && touch /tmp/probe
    ' || fail "Codex runtime directories are not writable under read-only rootfs mounts"
pass "CODEX_HOME and TMPDIR are writable mount points under read-only rootfs"

echo "== capability probes"
docker run --rm --read-only --network none \
    --tmpfs /tmp:rw,noexec,nosuid,nodev \
    --tmpfs /home/agent/.codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --tmpfs /tmp/boundwright-codex:rw,noexec,nosuid,nodev,uid=10001,gid=10001,mode=700 \
    --entrypoint verify-codex-capabilities "$image_base" | sed 's/^/    /'
pass "codex exec --json and codex app-server --listen stdio:// parse successfully"

echo "== immutable image-owned files"
docker run --rm --network none --entrypoint bash "$image_base" -c '
    set -eu
    test ! -w /usr/local/bin/codex
    test ! -w /usr/local/bin/verify-runtime
    test ! -w /usr/local/bin/verify-codex-capabilities
    test ! -w /usr/local/bin/boundwright-entrypoint
    test ! -w /opt/boundwright/container-notes.md
' || fail "image-owned runtime files are writable by uid 10001"
pass "runtime binary, probes, and container notes are not writable by the agent"

echo "== language flavour runtimes"
for image in "$image_dotnet" "$image_java"; do
    uid="$(docker run --rm --network none --entrypoint id "$image" -u)"
    [ "$uid" = 10001 ] || fail "${image##*/} runs as uid ${uid}, expected 10001"
    pass "${image##*/} runs as uid 10001"
    docker run --rm --network none --entrypoint bash "$image" -c '
        set -eu
        for tool in git gh; do command -v "$tool" >/dev/null || exit 1; done
    ' || fail "git or gh is missing from ${image##*/}"
    pass "${image##*/} includes git and gh"
done

dotnet_version="$(docker run --rm --network none --entrypoint dotnet "$image_dotnet" --version)"
[[ "$dotnet_version" == 11.* ]] || fail "Codex .NET flavour reports '${dotnet_version}'"
pass "Codex .NET flavour reports ${dotnet_version}"
dotnet_probe="$(docker run --rm --network none --entrypoint bash "$image_dotnet" -c '
    set -eu
    work="$(mktemp -d)"
    trap "rm -rf \"$work\"" EXIT
    cd "$work"
    dotnet new console --framework net11.0 --no-restore >/dev/null
    dotnet build --nologo -v:q >/dev/null
    echo built=yes
')"
grep -qx 'built=yes' <<<"$dotnet_probe" || fail "Codex .NET flavour could not build a representative project"
pass "Codex .NET flavour builds a representative project as uid 10001"

java_all="$(docker run --rm --network none --entrypoint java "$image_java" --version 2>&1)"
java_version="${java_all%%$'\n'*}"
[[ "$java_version" == *'openjdk 25.'* || "$java_version" == *'openjdk version "25.'* ]] || fail "Codex Java flavour reports '${java_version}'"
pass "Codex Java flavour reports ${java_version}"
java_probe="$(docker run --rm --network none --entrypoint bash "$image_java" -c '
    set -eu
    work="$(mktemp -d)"
    trap "rm -rf \"$work\"" EXIT
    cd "$work"
    printf "%s\\n" "public class Hello { public static void main(String[] args) {} }" > Hello.java
    javac Hello.java
    test -f Hello.class
    echo built=yes
')"
grep -qx 'built=yes' <<<"$java_probe" || fail "Codex Java flavour could not build a representative project"
pass "Codex Java flavour builds a representative project as uid 10001"

echo "== documented flavour limitations"
dotnet_notes="$(docker run --rm --network none --entrypoint cat "$image_dotnet" /opt/boundwright/container-notes.md)"
grep -q 'SDK 11.x' <<<"$dotnet_notes" || fail "Codex .NET flavour does not document its SDK boundary"
java_notes="$(docker run --rm --network none --entrypoint cat "$image_java" /opt/boundwright/container-notes.md)"
grep -q 'OpenJDK 25' <<<"$java_notes" || fail "Codex Java flavour does not document its JDK boundary"
pass "language version boundaries are documented in each flavour"

echo "Codex base and language flavour verification passed."
