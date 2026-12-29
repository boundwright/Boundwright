#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image="boundwright/telegram:local"
readonly_tmp="$(mktemp -d)"
readonly_container="boundwright-telegram-readonly-$$"

cleanup() {
    docker rm -f "$readonly_container" >/dev/null 2>&1 || true
    rm -rf "$readonly_tmp"
}
trap cleanup EXIT

docker buildx build --load --build-context repo="$repo_root" --tag "$image" images/telegram

version="$(docker image inspect "$image" --format '{{index .Config.Labels "org.opencontainers.image.version"}}')"
[ -n "$version" ] || { echo 'telegram image has no version label' >&2; exit 1; }
user="$(docker image inspect "$image" --format '{{.Config.User}}')"
[ "$user" = '10001:10001' ] || { echo "telegram image user is '$user', expected 10001:10001" >&2; exit 1; }

grep -Eq '^ARG DOTNET_SDK_IMAGE=.*@sha256:[0-9a-f]{64}$' "$repo_root/images/telegram/Dockerfile"
grep -Eq '^ARG DOTNET_RUNTIME_IMAGE=.*@sha256:[0-9a-f]{64}$' "$repo_root/images/telegram/Dockerfile"

set +e
docker run --rm "$image" >"$readonly_tmp/incomplete.out" 2>&1
status=$?
set -e
[ "$status" -ne 0 ] || { echo 'telegram image idled or exited successfully with incomplete configuration' >&2; exit 1; }
grep -q 'Telegram:BotId must be a positive numeric Telegram bot id' "$readonly_tmp/incomplete.out" \
    || { echo 'telegram image did not fail on options validation with incomplete configuration' >&2; exit 1; }

printf '%s\n' fake-bot-token >"$readonly_tmp/bot-token"
printf '%s\n' fake-control-plane-token >"$readonly_tmp/control-plane-token"
# Docker bind mounts retain the host file owner; world-readable mode is the
# portable equivalent of the chart's fsGroup-backed 0440 Secret mount here.
chmod 0444 "$readonly_tmp/bot-token" "$readonly_tmp/control-plane-token"
docker run --detach --name "$readonly_container" --read-only \
    --env Telegram__BotId=1 \
    --env Telegram__ApiBaseUrl=https://api.telegram.org \
    --env Telegram__BotTokenFile=/var/run/secrets/boundwright/bot-token \
    --env Telegram__ControlPlaneBaseUrl=http://127.0.0.1:1 \
    --env Telegram__ControlPlaneTokenFile=/var/run/secrets/boundwright/control-plane-token \
    --env Telegram__PollerOwnerId=readonly-test \
    --volume "$readonly_tmp/bot-token:/var/run/secrets/boundwright/bot-token:ro" \
    --volume "$readonly_tmp/control-plane-token:/var/run/secrets/boundwright/control-plane-token:ro" \
    "$image" >/dev/null
sleep 3
readonly_state="$(docker inspect --format '{{.State.Status}}' "$readonly_container")"
[ "$readonly_state" = running ] || {
    echo "telegram image did not stay running with a read-only root filesystem (state: $readonly_state)" >&2
    docker logs "$readonly_container" >&2 || true
    exit 1
}

echo "telegram image checks passed (version $version)"
