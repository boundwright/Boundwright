#!/usr/bin/env bash
# Validate the state a flavour publication is allowed to consume.
#
# The workflow resolves BASE_REFERENCE before calling this guard. Keeping the decision in a small
# shell contract makes failed, cancelled, and empty base publications testable without GitHub Actions.
set -euo pipefail

: "${BASE_CHANGED:?BASE_CHANGED is required}"
: "${PUBLISH_BASE_RESULT:?PUBLISH_BASE_RESULT is required}"
: "${BASE_REFERENCE:?BASE_REFERENCE is required}"
: "${EVENT_NAME:?EVENT_NAME is required}"
: "${REF:?REF is required}"

case "$EVENT_NAME" in
    push|workflow_dispatch) ;;
    *) echo "refusing publication for event '$EVENT_NAME'" >&2; exit 1 ;;
esac

if [[ "$REF" != refs/heads/main ]]; then
    echo "refusing publication from non-main ref '$REF'" >&2
    exit 1
fi

if [[ ! "$BASE_REFERENCE" =~ ^.+@sha256:[0-9a-f]{64}$ ]]; then
    echo "refusing publication with invalid base reference '$BASE_REFERENCE'" >&2
    exit 1
fi

case "$BASE_CHANGED:$PUBLISH_BASE_RESULT" in
    true:success)
        echo "base changed and published; using $BASE_REFERENCE"
        ;;
    false:skipped)
        echo "base unchanged and publication intentionally skipped; using $BASE_REFERENCE"
        ;;
    *)
        echo "refusing publication: base_changed=$BASE_CHANGED publish_base_result=$PUBLISH_BASE_RESULT" >&2
        exit 1
        ;;
esac
