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

assert_chart() {
  local rendered=$1

  grep -q '^kind: Deployment$' "$rendered"
  grep -q '^  replicas: 1$' "$rendered"
  grep -q 'runAsNonRoot: true' "$rendered"
  grep -q 'fsGroup: 10001' "$rendered"
  grep -q 'readOnlyRootFilesystem: true' "$rendered"
  grep -q 'kind: NetworkPolicy$' "$rendered"
  grep -q 'policyTypes: \[Ingress, Egress\]' "$rendered" || return 1
  grep -q 'ingress: \[\]' "$rendered"
  grep -q 'port: 443' "$rendered"
  grep -q 'port: 8080' "$rendered"
  grep -q 'api.telegram.org' "$chart/values.yaml"
  grep -q 'secretName: boundwright-telegram-credentials' "$rendered"
  grep -q 'defaultMode: 0440' "$rendered"
  grep -q 'path: bot-token' "$rendered"
  grep -q 'path: control-plane-token' "$rendered"

  if grep -Eq '^kind: (Service|Ingress)$' "$rendered"; then
    echo 'telegram chart must not render a Service or Ingress' >&2
    return 1
  fi

  if grep -Eiq 'token[[:space:]]*:[[:space:]]*[^#]*(token|[A-Za-z0-9._~-]{12,})' "$chart/values.yaml"; then
    echo 'telegram chart values must contain paths, not token values' >&2
    return 1
  fi

  if grep -Eiq '(^|[[:space:]])(bot|control)[_-]?token[[:space:]]*[:=][[:space:]]*[A-Za-z0-9._~-]{12,}' "$rendered"; then
    echo 'telegram rendered manifests contain a credential literal' >&2
    return 1
  fi
}

assert_chart "$tmp/rendered.yaml"

# `ingress: []` is inert when Ingress is absent from policyTypes. Mutate that one property in a temporary copy and
# require the same verifier to reject it, so this gate proves default-deny rather than merely finding a YAML key.
broken_chart="$tmp/broken-chart"
cp -R "$chart" "$broken_chart"
sed -i.bak 's/policyTypes: \[Ingress, Egress\]/policyTypes: [Egress]/' "$broken_chart/templates/networkpolicy.yaml"
rm "$broken_chart/templates/networkpolicy.yaml.bak"
helm template telegram "$broken_chart" \
  --set "image.digest=$test_digest" \
  --set "telegram.botId=123456789" \
  >"$tmp/broken.yaml"
if assert_chart "$tmp/broken.yaml" >/dev/null 2>&1; then
  echo 'telegram chart gate accepted a NetworkPolicy without default-deny ingress' >&2
  exit 1
fi

echo 'telegram chart checks passed'
