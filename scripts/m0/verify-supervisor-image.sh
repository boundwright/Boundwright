#!/usr/bin/env bash
# Verify the Supervisor image: it builds for amd64 and arm64, runs as non-root, fails closed with no assignment,
# reads its per-run control-surface capability from a mounted file rather than the environment, and contains no
# credential. Issue #95, SPEC §17 SEC-06, §19 LC-09, ADR-0029, ADR-0045.
#
# Why a separate image and a separate gate: the Supervisor is a host process the agent image does not
# contain. It is published on its own so a fix republishes one small image, and its security claims are
# its own — a passing agent-image check would say nothing about them.
#
# The build takes the repository as a named `repo` context, because the image directory is the default one
# and the SDK stage needs the source tree.
#
#   ./scripts/m0/verify-supervisor-image.sh            build, then run the offline checks
#   ./scripts/m0/verify-supervisor-image.sh --multiarch  also assert both architectures in the OCI index
#
# Offline: no Control Plane, no provider, no credential.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/supervisor"
image="boundwright/supervisor:verify"

multiarch=false
if [[ "${1:-}" == "--multiarch" ]]; then
    multiarch=true
fi

workdir="$(mktemp -d)"
chmod 0755 "$workdir"
trap 'rm -rf "$workdir"' EXIT

failures=0
pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*"; failures=$((failures + 1)); }

echo "== building $image"
docker buildx build --build-context "repo=$repo_root" --tag "$image" --load "$context" >/dev/null

echo "== the image runs as a non-root user"
uid="$(docker run --rm --entrypoint id "$image" -u)"
if [[ "$uid" == "10001" ]]; then
    pass "runs as uid ${uid}"
else
    fail "runs as uid '${uid}'"
fi

echo "== the image configures Pi, and the host reads that file"
# Two facts, both observed rather than inferred. The file is in the image and names the Pi adapter (SPEC §16.7), so a
# container cannot fall back to the fake; and the host's own log names the directory as its content root, so a file
# placed there is the one it binds. The alternative — overriding the adapter and observing a refusal — would prove
# only that the catalog knows the name, not that the shipped file was read.
adapter="$(docker run --rm --entrypoint sh "$image" -c \
    "sed -n 's/.*\"Adapter\": *\"\([A-Za-z]*\)\".*/\1/p' /opt/boundwright/supervisor/appsettings.json")"
if [[ "$adapter" == "Pi" ]]; then
    pass "the shipped appsettings.json selects the ${adapter} adapter"
else
    fail "the shipped appsettings.json selects '${adapter}', not Pi"
fi
assignment_env=(
    -e Supervisor__Assignment__RunId=1
    -e Supervisor__Assignment__LeaseId=1
    -e Supervisor__Assignment__LeaseEpoch=1
    -e Supervisor__Assignment__LeaseExpiresAt=2099-01-01T00:00:00Z
    -e Supervisor__Assignment__AttemptId=verify
)
probe="$(timeout 20 docker run --rm "${assignment_env[@]}" \
    -e Supervisor__ControlSurface__BaseUrl=http://127.0.0.1:9 \
    -e Supervisor__ControlSurface__Capability=x "$image" 2>&1 || true)"
case "$probe" in
    *"Content root path: /opt/boundwright/supervisor"*) pass "the host reads that directory as its content root" ;;
    *) fail "the content root is not the shipped directory: $(tr '\n' ';' <<<"${probe:0:400}")" ;;
esac

echo "== the container notes are shipped at the path the settings name"
# Both halves, read from the image: the file exists where appsettings.json points, and it carries the
# absence facts. Without this, a rename inside the Dockerfile or the settings file degrades to a log
# warning at run time with every unit test green — the tests inject the path, so they cannot see it.
notes_path="$(docker run --rm --entrypoint sh "$image" -c \
    "sed -n 's/.*\"ContainerNotesPath\": *\"\([^\"]*\)\".*/\1/p' /opt/boundwright/supervisor/appsettings.json" | head -1)"
if [[ -z "$notes_path" ]]; then
    fail "the shipped appsettings.json names no ContainerNotesPath"
elif ! docker run --rm --entrypoint sh "$image" -c "test -f '$notes_path'" >/dev/null 2>&1; then
    fail "ContainerNotesPath names '$notes_path', which the image does not contain"
elif docker run --rm --entrypoint sh "$image" -c "grep -q 'No Docker daemon' '$notes_path'" >/dev/null 2>&1; then
    pass "the image ships '$notes_path' with the absent-infrastructure note"
else
    fail "'$notes_path' does not carry the absent-infrastructure note"
fi

echo "== a Supervisor with no assignment fails closed"
if docker run --rm "$image" >/dev/null 2>&1; then
    fail "started without the run the Worker assigned it (SPEC §19 LC-09, ADR-0045)"
else
    pass "refused to start without an assignment"
fi

echo "== the control-surface capability is read from a file, not the environment"
# The capability file is the image's documented credential path: a mounted Secret is unreadable from
# /proc/<pid>/environ and is not inherited by a child. Bind-mounting a directory the way the Pod does proves the read.
mkdir -p "$workdir/capability"
printf 'mounted-capability\n' > "$workdir/capability/capability"
chmod 0644 "$workdir/capability/capability"
# Keep the whole output for the two greps, and truncate only a failure message: the loop's frame is past the
# first 40 lines of a normal run (HttpClient tracing plus two stack traces), so a `head` here would make the
# positive path look like a probe that never reached the Worker.
capability_probe="$(timeout 20 docker run --rm "${assignment_env[@]}" \
    -v "$workdir/capability:/var/run/secrets/control-surface:ro" \
    -e Supervisor__ControlSurface__BaseUrl=http://127.0.0.1:9 \
    -e Supervisor__ControlSurface__CapabilityFile=/var/run/secrets/control-surface/capability \
    "$image" 2>&1 || true)"
# The host must get past Bind and reach the Worker call. A missing file throws from
# SupervisorControlSurfaceOptions.Bind, so its frame is the negative control; a host that never reached the
# loop (a Docker failure, a timeout, a startup refusal) has no SupervisorLoop frame and also fails.
if grep -q 'SupervisorControlSurfaceOptions' <<<"$capability_probe"; then
    fail "the capability file was not read before the startup check: $(tr '\n' ';' <<<"${capability_probe:0:400}")"
elif ! grep -q 'SupervisorLoop' <<<"$capability_probe"; then
    fail "the capability probe never reached the Worker call: $(tr '\n' ';' <<<"${capability_probe:0:400}")"
else
    pass "the capability file was read and the host reached the Worker call"
fi
if grep -q 'mounted-capability' <<<"$capability_probe"; then
    fail "the capability value appeared in the log"
else
    pass "the capability value is not logged"
fi

echo "== the image contains no credential and no provider"
scan="$(docker run --rm --entrypoint sh "$image" -c "
    grep -rIlE 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}' /etc /opt /var 2>/dev/null | head -3
    for path in '/home/*/.pi' '/root/.pi'; do for hit in \$path; do [ -e \"\$hit\" ] && echo \"agent-state: \$hit\"; done; done
    find / -name auth.json -not -path '/proc/*' -not -path '/sys/*' 2>/dev/null | head -1
" 2>/dev/null || true)"
if [[ -z "$scan" ]]; then
    pass "no credential, no auth.json, no agent state directory"
else
    fail "$(tr '\n' ';' <<<"$scan")"
fi

echo "== a scan finds a planted canary, so an empty result means something"
# The same pattern and the same directories as the real scan, run against a planted key. Without this, an empty
# result above is also what a broken scanner prints.
cat >"$workdir/canary.sh" <<'CANARY'
set -u
# Assembled at run time, as the agent image's canary is: a literal shaped like a key in this repository
# would be a false positive for every scanner that reads it. Only the shape matters here — the scan looks
# for the prefix and a run of characters, and never validates a value.
key="sk-$(printf 'c%.0s' $(seq 1 32))"
mkdir -p /opt/canary
printf 'token=%s\n' "$key" > /opt/canary/planted
grep -rIlE 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}' /etc /opt /var 2>/dev/null | head -3
CANARY
chmod 0644 "$workdir/canary.sh"
# `--user 0` only for this probe: the canary must write under /opt, which the image's own uid cannot, and the point
# is to prove the scan's pattern and directories find a planted key.
canary="$(docker run --rm --user 0 --entrypoint sh -v "$workdir/canary.sh:/canary:ro" "$image" /canary 2>/dev/null || true)"
if [[ -n "$canary" ]]; then
    pass "canary detected: ${canary##*/}"
else
    fail "the scanner missed a planted canary, so its clean result proves nothing"
fi

if [[ "$multiarch" == true ]]; then
    echo "== both architectures are present in the OCI index"
    out="$(mktemp -d)"
    docker buildx build --build-context "repo=$repo_root" \
        --platform linux/amd64,linux/arm64 \
        --output "type=oci,dest=$out/image.tar" "$context" >/dev/null
    tar -xf "$out/image.tar" -C "$out"
    index_digest="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["manifests"][0]["digest"].split(":")[1])' "$out/index.json")"
    platforms="$(python3 "$repo_root/scripts/m0/manifest_platforms.py" "$out/blobs/sha256/$index_digest")"
    rm -rf "$out"
    for required in linux/amd64 linux/arm64; do
        if grep -qx "$required" <<<"$platforms"; then
            pass "$required present"
        else
            fail "$required missing"
        fi
    done
fi

echo
if [[ "$failures" -ne 0 ]]; then
    echo "supervisor image verification FAILED (${failures} check(s))"
    exit 1
fi

echo "supervisor image verification PASSED"
