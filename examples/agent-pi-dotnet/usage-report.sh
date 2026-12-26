#!/usr/bin/env bash
# Report token usage for the sessions this example produced, from Pi's own session files. Everything
# here is a fact Pi recorded; nothing is estimated, and no prompt or response text is ever printed.
#
# Pi writes one JSONL file per session. An assistant message carries a `usage` object:
# `input`, `output`, `cacheRead`, `cacheWrite`, `totalTokens`, `cost`. A `compaction` entry means Pi
# had to shrink the history, so the count is a direct measure of how much context was wasted. Tool
# calls are the `toolCall` content blocks in assistant messages.
#
# What this cannot show: a cached read still costs the provider money, and `totalTokens` is the
# provider's count, not the sum of the fields when a provider reports them differently. Comparing two
# runs of the *same task* is what makes the numbers meaningful; a single run is not "savings".
#
# Usage:
#   ./usage-report.sh                    # every session under /tmp/boundwright-sessions
#   ./usage-report.sh --session-dir /tmp/boundwright-sessions/developer-123-review/sessions
#   ./usage-report.sh --session-dir DIR  # another directory (a session dir from an older run)
#   ./usage-report.sh --json             # machine-readable, one object per session
#
# Sessions run with --no-session (rpc, once) leave no file and cannot be measured. That is stated
# rather than guessed.
set -euo pipefail

# The default is the producer's own layout: `task-session.sh` writes
# /tmp/boundwright-sessions/<key>/sessions, and that tree is the parent of both. A default nothing writes
# would make the documented command report "no session directory" on a machine full of sessions.
session_dir="${BOUNDWRIGHT_SESSION_DIR:-/tmp/boundwright-sessions}"
format=table

while [[ $# -gt 0 ]]; do
    case "$1" in
        --session-dir) session_dir="${2:-}"; shift 2 ;;
        --json) format=json; shift ;;
        -h|--help) sed -n '2,22p' "$0"; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

command -v jq >/dev/null 2>&1 || { echo "jq is required" >&2; exit 2; }

if [[ ! -d "$session_dir" ]]; then
    echo "no session directory at $session_dir" >&2
    echo "sessions are written only when Pi is started with a session dir; see the README." >&2
    exit 3
fi

# `find`, not a globstar: bash 3.2 on macOS has no globstar, and a session directory nests one level
# per working directory.
sessions=()
while IFS= read -r file; do sessions+=("$file"); done < <(find "$session_dir" -type f -name '*.jsonl' -print | sort)
if (( ${#sessions[@]} == 0 )); then
    echo "no session files under $session_dir" >&2
    echo "rpc and once run with --no-session and cannot be measured." >&2
    exit 3
fi

# summarize FILE emits one JSON object. `jq -s` over the file's lines because a session is small enough
# (a few MB at worst) and streaming would need more of the format than this needs to know.
summarize() {
    jq -s '
        def header: .[0];
        # `sections` in the first system message names the prompt parts. Counting them would be a
        # proxy for "did extra instructions load"; the sum of their characters is the direct measure.
        def prompt_chars:
            [ .[] | select(.type == "message" and .message.role == "system")
                  | .message.sections // {} | to_entries[] | (.value | if type == "string" then length else 0 end) ]
            | add // 0;
        def usage: [ .[] | select(.type == "message" and .message.role == "assistant") | .message.usage // empty ];
        def tool_calls:
            [ .[] | select(.type == "message" and .message.role == "assistant")
                 | .message.content // []
                 | map(select(type == "object" and .type == "toolCall")) | length ] | add // 0;
        {
            file: input_filename,
            id: (header.id // null),
            cwd: (header.cwd // null),
            model: ([ .[] | select(.type == "message" and .message.role == "assistant") | .message.model // empty ] | last),
            assistant_turns: ([ .[] | select(.type == "message" and .message.role == "assistant") ] | length),
            input: ([usage[] | .input // 0] | add // 0),
            output: ([usage[] | .output // 0] | add // 0),
            cache_read: ([usage[] | .cacheRead // 0] | add // 0),
            cache_write: ([usage[] | .cacheWrite // 0] | add // 0),
            cost: ([usage[] | .cost.total // 0] | add // 0),
            tool_calls: tool_calls,
            compactions: ([ .[] | select(.type == "compaction") ] | length),
            system_prompt_chars: prompt_chars
        }
    ' -c "$1"
}

if [[ "$format" == json ]]; then
    for file in "${sessions[@]}"; do
        summarize "$file"
    done
    exit 0
fi

printf '%-40s %9s %7s %7s %8s %7s %5s %10s\n' \
    session id in out cache_r tools comp sys_promptB
for file in "${sessions[@]}"; do
    summarize "$file" | jq -r '
        [ (.file | split("/") | last),
          (.id // "-" | .[0:8]),
          (.input | tostring),
          (.output | tostring),
          (.cache_read | tostring),
          (.tool_calls | tostring),
          (.compactions | tostring),
          (.system_prompt_chars | tostring) ]
        | @tsv
    ' | awk -F'\t' 'BEGIN { OFS=" " } {
        printf "%-40.40s %9s %7s %7s %8s %7s %5s %12s\n", $1, $2, $3, $4, $5, $6, $7, $8
    }'
done

cat <<'TEXT'

Columns: in/out = provider-reported tokens; cache_r = cached input tokens; tools = tool calls;
comp = compactions; sys_promptB = characters of the system prompt Pi recorded for the session, which
is the shared addendum plus the role addendum plus whatever else loaded. It is characters, not
tokens: divide by roughly 4 for an estimate, and label that an estimate.

To compare workflows, run the same task twice — once without the role prompt and task prep, once
with them — and diff `in` for the same PR or issue. A single run is not a measurement of savings.
TEXT
