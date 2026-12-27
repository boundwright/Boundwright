#!/usr/bin/env bash
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(mktemp -d "${TMPDIR:-/tmp}/bw-container-notes.XXXXXX")"
trap 'rm -rf "$root"' EXIT
notes="$root/image-notes.md"
codex_home="$root/codex-home"
repo="$root/workspace"
mkdir -p "$codex_home" "$repo" "$root/pi-agent"
printf '%s\n' '# Image limits' '- Docker unavailable' '- PostgreSQL unavailable' >"$notes"
printf '%s\n' '# Operator instructions' 'Keep this text.' >"$codex_home/AGENTS.md"
printf '%s\n' '# Repository instructions' >"$repo/AGENTS.md"

BOUNDWRIGHT_AGENT=codex CODEX_HOME="$codex_home" BOUNDWRIGHT_CONTAINER_NOTES="$notes" \
    "$dir/container-notes.sh" >/dev/null
grep -q '# Operator instructions' "$codex_home/AGENTS.md"
grep -q 'Docker unavailable' "$codex_home/AGENTS.md"
grep -q 'PostgreSQL unavailable' "$codex_home/AGENTS.md"
[[ "$(grep -c '<!-- boundwright-container-notes -->' "$codex_home/AGENTS.md")" == 1 ]]
before="$(cat "$codex_home/AGENTS.md")"
BOUNDWRIGHT_AGENT=codex CODEX_HOME="$codex_home" BOUNDWRIGHT_CONTAINER_NOTES="$notes" \
    "$dir/container-notes.sh" >/dev/null
[[ "$before" == "$(cat "$codex_home/AGENTS.md")" ]]
[[ "$(cat "$repo/AGENTS.md")" == '# Repository instructions' ]]

BOUNDWRIGHT_AGENT=pi PI_CODING_AGENT_DIR="$root/pi-agent" BOUNDWRIGHT_CONTAINER_NOTES="$notes" \
    "$dir/container-notes.sh" >/dev/null
grep -q 'Docker unavailable' "$root/pi-agent/AGENTS.md"

echo 'container note discovery checks passed'
