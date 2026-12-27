#!/usr/bin/env bash
# Install the image's container boundary notes into the selected runtime's supported global
# instruction location. This script never writes into the repository checkout.
set -euo pipefail

agent="${BOUNDWRIGHT_AGENT:-pi}"
notes="${BOUNDWRIGHT_CONTAINER_NOTES:-/opt/boundwright/container-notes.md}"
marker="<!-- boundwright-container-notes -->"

fallback_notes() {
    cat <<'NOTES'
# This container

- **No Docker daemon and no container runtime.** `docker` fails. Testcontainers cannot start.
- **No PostgreSQL server.** Tests backed by Postgres cannot run here.
- **You are not root:** `apt-get` exists but fails with a permission error. Do not try to install them.
- **Delegate to CI:** anything needing a daemon or a database runs there. Report it as delegated, never as
  passing, and never as a defect in the change.
NOTES
}

append_notes() {
    local target="$1" tmp
    if [[ -f "$target" ]] && grep -Fqx "$marker" "$target"; then
        return 0
    fi
    tmp="$(mktemp "${target}.tmp.XXXXXX")"
    if [[ -f "$target" ]]; then
        cat "$target" >"$tmp"
        printf '\n\n%s\n' "$marker" >>"$tmp"
    else
        printf '%s\n' "$marker" >"$tmp"
    fi
    if [[ -f "$notes" ]]; then cat "$notes" >>"$tmp"; else fallback_notes >>"$tmp"; fi
    chmod 600 "$tmp"
    mv -f "$tmp" "$target"
}

case "$agent" in
    pi)
        target="${PI_CODING_AGENT_DIR:-}"
        if [[ -z "$target" || ! -d "$target" ]]; then
            echo "note: no generated Pi agent directory; container limits are not installed" >&2
            exit 0
        fi
        if [[ -f "$target/AGENTS.md" ]]; then
            exit 0
        fi
        if [[ -f "$notes" ]]; then cp "$notes" "$target/AGENTS.md"; else fallback_notes >"$target/AGENTS.md"; fi
        chmod 600 "$target/AGENTS.md"
        echo "installed container limits in $target/AGENTS.md" >&2
        ;;
    codex)
        codex_home="${CODEX_HOME:-${HOME:-/home/agent}/.codex}"
        mkdir -p "$codex_home"
        append_notes "$codex_home/AGENTS.md"
        echo "installed container limits in $codex_home/AGENTS.md" >&2
        ;;
    *)
        echo "unsupported agent runtime: $agent" >&2
        exit 2
        ;;
esac
