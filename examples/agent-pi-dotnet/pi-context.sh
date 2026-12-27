#!/usr/bin/env bash
# Write the one system-prompt addendum a Pi session runs with, into a private directory outside the
# checkout. Two files: what this container can and cannot do (shared), then what the selected role
# does (developer, or reviewer for review/fix/re-review).
#
# Pi accepts `--append-system-prompt <text|path>` and repeats it, joining the parts, and reads the file
# when the argument is an existing path. Verified against the pinned release (1.12.0,
# dist/core/agent-session.js and resource-loader.js) rather than assumed, because a version that changed
# this would silently start the session with none of these instructions.
# Appending keeps Pi's own system prompt — its tool guidance and its security framing — intact; the
# repository's AGENTS.md still arrives through Pi's context-file discovery, so it is not restated here.
#
# Deliberately absent: any task content. An issue body is untrusted input and belongs in the user
# message, never in the system prompt. Also absent: the other role's instructions, the other agent
# definitions, and every repository skill — they are read on demand from the checkout.
#
# Usage:
#   ./pi-context.sh --role developer --root <dir>
#   ./pi-context.sh --role reviewer  --root <dir>
#
# Three files are written every time: shared.md, roles/<role>.md, and limits.md. The caller decides which
# ones to pass to Pi, so this script has no mode and no branch about what is needed; `task-session.sh`
# passes limits.md only when the image does not already carry the notes as a context file.
set -euo pipefail

role=""
root=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --role) role="${2:-}"; shift 2 ;;
        --root) root="${2:-}"; shift 2 ;;
        -h|--help) sed -n '2,26p' "$0"; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

case "$role" in
    developer|reviewer) ;;
    "") echo "--role is required (developer|reviewer)" >&2; exit 2 ;;
    *) echo "--role must be developer or reviewer, got '$role'" >&2; exit 2 ;;
esac
[[ -n "$root" ]] || { echo "--root is required" >&2; exit 2; }

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# 0700: the directory names the session and its task, and nothing else may read a session's files.
mkdir -p "$root/prompt"
chmod 700 "$root" "$root/prompt"

shared="$root/prompt/shared.md"
role_file="$root/prompt/role.md"

# The text lives in prompts/, not in this script: a prompt is prose someone edits and reviews, and a
# heredoc inside a shell case made it visible only to someone reading shell. The files ship beside this
# script and are copied into the pod with it, which matters because `--no-approve` leaves project-local
# `.pi/` resources untrusted — a prompt under the checkout would be loaded by nothing.
prompts="$here/prompts"
[[ -d "$prompts" ]] || { echo "prompts/ is missing beside $0" >&2; exit 2; }

cp "$prompts/shared.md" "$shared"
cp "$prompts/roles/$role.md" "$role_file"

# Always written, never passed to Pi by this script. It is the fallback for an image built before
# images/agent-pi/container-notes.md shipped, or a supplied agent directory; writing it unconditionally keeps
# the decision — needs the fallback or not — in the one place that can observe it, rather than in a flag a
# caller has to remember to set.
cp "$prompts/limits.md" "$root/prompt/limits.md"

printf 'SHARED=%s\n' "$shared"
printf 'ROLE=%s\n' "$role_file"
printf 'LIMITS=%s\n' "$root/prompt/limits.md"
