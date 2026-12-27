#!/usr/bin/env bash
# Small workspace/bootstrap entrypoint shared by the interactive Codex example.
# It deliberately does not create or inspect Codex credentials; CODEX_HOME/auth.json is supplied by
# the operator through a dedicated mount and remains outside this image.
set -euo pipefail

workspace="${WORKSPACE_DIR:-/workspace}"
mkdir -p "$workspace"
git config --global --add safe.directory "$workspace"

if [[ -n "${GIT_AUTHOR_NAME:-}" ]]; then git config --global user.name "$GIT_AUTHOR_NAME"; fi
if [[ -n "${GIT_AUTHOR_EMAIL:-}" ]]; then git config --global user.email "$GIT_AUTHOR_EMAIL"; fi

if [[ -n "${GITHUB_TOKEN:-}" ]]; then
    export GH_TOKEN="$GITHUB_TOKEN"
    export GIT_CONFIG_COUNT=1
    export GIT_CONFIG_KEY_0="credential.https://github.com.helper"
    export GIT_CONFIG_VALUE_0='!f() { echo "username=x-access-token"; echo "password=${GITHUB_TOKEN}"; }; f'
    export GIT_TERMINAL_PROMPT=0 GH_PROMPT_DISABLED=1
fi

if [[ -n "${REPOSITORY_URL:-}" && ! -d "$workspace/.git" ]]; then
    git clone --quiet "${REPOSITORY_URL}" "$workspace"
    if [[ -n "${REPOSITORY_BRANCH:-}" ]]; then
        git -C "$workspace" switch --detach --quiet "$REPOSITORY_BRANCH"
    fi
fi

cd "$workspace"
exec "$@"
