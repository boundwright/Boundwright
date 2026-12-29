#!/usr/bin/env bash
# Verify the Control Plane chart's deployment boundary: immutable image, no API token, and non-root runtime.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo_root/charts/boundwright-control-plane"
release="control-plane-check"
digest="sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

helm lint "$chart" --set "image.digest=$digest" --set existingSecret=control-plane-check-secret >/dev/null
helm template "$release" "$chart" \
  --set "image.digest=$digest" \
  --set existingSecret=control-plane-check-secret > "$workdir/manifest.yaml"

ruby -ryaml -rjson -e 'puts JSON.generate(YAML.load_stream($stdin.read).compact)' \
  < "$workdir/manifest.yaml" > "$workdir/manifest.json"

python3 - "$workdir/manifest.json" <<'PY'
import json
import sys

docs = [doc for doc in json.load(open(sys.argv[1])) if doc]
deployment = next(doc for doc in docs if doc["kind"] == "Deployment")
spec = deployment["spec"]["template"]["spec"]
container = spec["containers"][0]
assert container["image"] == "ghcr.io/boundwright/boundwright/control-plane@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
assert spec["automountServiceAccountToken"] is False
assert spec["securityContext"]["runAsUser"] == 10001
service = next(doc for doc in docs if doc["kind"] == "Service")
assert service["spec"]["type"] == "ClusterIP"
PY

if helm template "$release" "$chart" --set-string image.digest= --set existingSecret=control-plane-check-secret >/dev/null 2>&1; then
  echo "tag-only or missing Control Plane image digest was accepted" >&2
  exit 1
fi
if helm template "$release" "$chart" --set image.digest=latest --set existingSecret=control-plane-check-secret >/dev/null 2>&1; then
  echo "tag-only Control Plane image was accepted" >&2
  exit 1
fi

echo "Control Plane chart assertions passed."
