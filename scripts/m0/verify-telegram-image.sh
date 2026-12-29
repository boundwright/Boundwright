#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image="boundwright/telegram:local"

docker buildx build --load --build-context repo="$repo_root" --tag "$image" images/telegram

version="$(docker image inspect "$image" --format '{{index .Config.Labels "org.opencontainers.image.version"}}')"
[ -n "$version" ] || { echo 'telegram image has no version label' >&2; exit 1; }
user="$(docker image inspect "$image" --format '{{.Config.User}}')"
[ "$user" = '10001:10001' ] || { echo "telegram image user is '$user', expected 10001:10001" >&2; exit 1; }

grep -Eq '^ARG DOTNET_SDK_IMAGE=.*@sha256:[0-9a-f]{64}$' "$repo_root/images/telegram/Dockerfile"
grep -Eq '^ARG DOTNET_RUNTIME_IMAGE=.*@sha256:[0-9a-f]{64}$' "$repo_root/images/telegram/Dockerfile"

set +e
docker run --rm "$image" >"${TMPDIR:-/tmp}/boundwright-telegram-image.out" 2>&1
status=$?
set -e
[ "$status" -ne 0 ] || { echo 'telegram image idled or exited successfully with incomplete configuration' >&2; exit 1; }

echo "telegram image checks passed (version $version)"
