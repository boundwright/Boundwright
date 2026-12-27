#!/usr/bin/env bash
# Runtime-neutral launcher helpers. Keep runtime policy here so the launcher does not grow a
# second copy of its pod and task orchestration for every agent engine.

bw_runtime_validate() {
    case "${BOUNDWRIGHT_AGENT:-}" in
        pi|codex) ;;
        *) echo "--agent must be pi or codex, got '${BOUNDWRIGHT_AGENT:-}'" >&2; return 2 ;;
    esac
    case "${BOUNDWRIGHT_STACK:-}" in
        dotnet|java) ;;
        *) echo "--stack must be dotnet or java, got '${BOUNDWRIGHT_STACK:-}'" >&2; return 2 ;;
    esac
}

bw_runtime_command() {
    if [[ "$BOUNDWRIGHT_AGENT" == codex ]]; then
        # These are Codex's explicit interactive safety settings. Never silently switch to a
        # danger-full-access or bypass mode inside the launcher.
        printf '%s\n' codex --sandbox workspace-write --ask-for-approval on-request
    else
        printf '%s\n' pi --no-approve
    fi
}

bw_runtime_image() {
    local agent_key stack_key key
    agent_key="$(printf '%s' "$BOUNDWRIGHT_AGENT" | tr '[:lower:]' '[:upper:]')"
    stack_key="$(printf '%s' "$BOUNDWRIGHT_STACK" | tr '[:lower:]' '[:upper:]')"
    key="BOUNDWRIGHT_${agent_key}_${stack_key}_IMAGE"
    local image="${!key:-}"
    if [[ -z "$image" && "$BOUNDWRIGHT_AGENT" == pi && "$BOUNDWRIGHT_STACK" == dotnet ]]; then
        image="$(sed -n 's/^[[:space:]]*image:[[:space:]]*//p' "$dir/pod.yaml" | head -1)"
    fi
    if [[ -z "$image" ]]; then
        echo "set $key to the immutable image reference for $BOUNDWRIGHT_AGENT/$BOUNDWRIGHT_STACK" >&2
        return 2
    fi
    printf '%s\n' "$image"
}
