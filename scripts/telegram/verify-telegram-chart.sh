#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo_root/charts/boundwright-telegram"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

test_digest='sha256:0000000000000000000000000000000000000000000000000000000000000000'
helm template telegram "$chart" \
  --set "image.digest=$test_digest" \
  --set "telegram.botId=123456789" \
  >"$tmp/rendered.yaml"

grep -q '^kind: Deployment$' "$tmp/rendered.yaml"
grep -q '^  replicas: 1$' "$tmp/rendered.yaml"
grep -q 'runAsNonRoot: true' "$tmp/rendered.yaml"
grep -q 'fsGroup: 10001' "$tmp/rendered.yaml"
grep -q 'readOnlyRootFilesystem: true' "$tmp/rendered.yaml"
grep -q 'kind: NetworkPolicy$' "$tmp/rendered.yaml"
grep -q 'ingress: \[\]' "$tmp/rendered.yaml"
grep -q 'port: 443' "$tmp/rendered.yaml"
grep -q 'port: 8080' "$tmp/rendered.yaml"
grep -q 'api.telegram.org' "$chart/values.yaml"
grep -q 'secretName: boundwright-telegram-credentials' "$tmp/rendered.yaml"
grep -q 'defaultMode: 0440' "$tmp/rendered.yaml"
grep -q 'path: bot-token' "$tmp/rendered.yaml"
grep -q 'path: control-plane-token' "$tmp/rendered.yaml"

if grep -Eq '^kind: (Service|Ingress)$' "$tmp/rendered.yaml"; then
  echo 'telegram chart must not render a Service or Ingress' >&2
  exit 1
fi

if grep -Eiq 'token[[:space:]]*:[[:space:]]*[^#]*(token|[A-Za-z0-9._~-]{12,})' "$chart/values.yaml"; then
  echo 'telegram chart values must contain paths, not token values' >&2
  exit 1
fi

if grep -Eiq '(^|[[:space:]])(bot|control)[_-]?token[[:space:]]*[:=][[:space:]]*[A-Za-z0-9._~-]{12,}' "$tmp/rendered.yaml"; then
  echo 'telegram rendered manifests contain a credential literal' >&2
  exit 1
fi

echo 'telegram chart checks passed'
