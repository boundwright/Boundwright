#!/usr/bin/env bash
# Report whether the digests pinned in the image Dockerfiles still match their base tags.
#
# Why this exists: the Dockerfile pins by digest only, because a digest is what Docker resolves
# and carrying a tag as well is reported as redundant (docker:S8431). A digest does not say which
# release it is, so this script restores that information and answers the question that matters —
# "has the tag moved since we pinned?" — without guessing.
#
# A digest that no longer matches its tag is not a failure: it means a deliberate bump is due.
# This script only reports; it never rewrites the Dockerfile.
#
#   ./scripts/m0/check-base-images.sh            # report
#   ./scripts/m0/check-base-images.sh --strict   # exit non-zero when a pin is stale (for CI)

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
strict=false

if [[ "${1:-}" == "--strict" ]]; then
  strict=true
fi

# dockerfile|repository|tag — keep in step with the ARG lines in each Dockerfile. The same digest
# can appear in more than one file (the two Dockerfiles share the .NET SDK pin), which is why the
# file is part of the entry rather than assumed.
images=(
  "images/gateway/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/gateway/Dockerfile|mcr.microsoft.com/dotnet/aspnet|11.0"
  "images/agent-pi/Dockerfile|node|24-bookworm-slim"
  "images/supervisor/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/supervisor/Dockerfile|mcr.microsoft.com/dotnet/runtime-deps|11.0"
  "images/agent-pi-dotnet/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/agent-pi-java/Dockerfile|docker.io/library/eclipse-temurin|25-jdk-jammy"
  "images/agent-codex/Dockerfile|node|24-bookworm-slim"
  "images/agent-codex-dotnet/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/agent-codex-java/Dockerfile|docker.io/library/eclipse-temurin|25-jdk-jammy"
  # The Worker image (#76). Same SDK and runtime digests as the gateway, listed per file so a drift is visible.
  "images/worker/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/worker/Dockerfile|mcr.microsoft.com/dotnet/aspnet|11.0"
  "images/telegram/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/telegram/Dockerfile|mcr.microsoft.com/dotnet/runtime-deps|11.0"
)

stale=0

for entry in "${images[@]}"; do
  IFS='|' read -r dockerfile_rel repository tag <<<"$entry"
  dockerfile="$repo_root/$dockerfile_rel"

  # Match the name as the Dockerfile writes it, with or without an intervening tag: a pin may be
  # `name@sha256:...` or `name:tag@sha256:...`, and both name the same digest.
  bare="${repository##*/}"
  pinned="$(grep -oE "${bare}(:[^@[:space:]]+)?@sha256:[a-f0-9]+" "$dockerfile" | head -1 | sed 's/.*@//' || true)"

  if [[ -z "$pinned" ]]; then
    echo "FAIL  ${bare}: no digest pin found in ${dockerfile_rel}"
    stale=$((stale + 1))
    continue
  fi

  # The Dockerfile writes a bare name (`eclipse-temurin@sha256:...`); the tag lookup needs a
  # resolvable reference, so a bare name is qualified with the default registry.
  lookup="${repository}"
  [[ "$lookup" == */* ]] || lookup="docker.io/library/${lookup}"
  current="$(docker buildx imagetools inspect "${lookup}:${tag}" --format '{{json .Manifest}}' 2>/dev/null \
    | python3 -c 'import json,sys; print(json.load(sys.stdin)["digest"])' 2>/dev/null || true)"

  if [[ -z "$current" ]]; then
    echo "SKIP  ${repository}:${tag} — could not resolve the tag (offline?)"
    continue
  fi

  echo "${repository}:${tag}  (${dockerfile_rel})"
  echo "   pinned : ${pinned}"
  echo "   tag resolves  : ${current}"

  if [[ "$pinned" == "$current" ]]; then
    echo "   current"
  else
    echo "   STALE — the tag has moved; bump the pin in ${dockerfile_rel} deliberately"
    stale=$((stale + 1))
  fi
done

# ---------------------------------------------------------------------------------------------------------------------
# The Boundwright images the charts run. A base-image pin protects the layer a tag re-point would change; these protect
# what the deployment actually starts, and the install criteria in #76 ask for a digest rather than a tag for every one.
# The check reads each chart's values and reports whether the image is pinned by digest. A chart that names a tag alone is
# reported, not failed, unless --strict: the digest is set by whoever publishes the image, and this script does not guess.
# ---------------------------------------------------------------------------------------------------------------------
echo
echo "Boundwright images referenced by the install charts:"

# chart|values path to the image repository|values path to the digest
# The Control Plane and Gateway charts exist but the local install keeps those processes on the host (`make dev-stack`),
# and there is no chart at all for PostgreSQL. The Telegram chart is included because it is a shipped deployment package,
# even though the local install does not install it yet.
charts=(
  "charts/boundwright-worker|image"
  "charts/boundwright-telegram|image"
)

unpinned=0
for entry in "${charts[@]}"; do
  IFS='|' read -r chart key <<<"$entry"
  values="$repo_root/$chart/values.yaml"

  if [[ ! -f "$values" ]]; then
    echo "  SKIP  ${chart}: no values.yaml"
    continue
  fi

  # A tiny YAML read rather than a helm template: the two keys are in a known block, and rendering would fail on a chart
  # whose required Secret is not set, which is a different problem from an unpinned image.
  IFS='|' read -r repository digest tag < <(ruby -ryaml -e '
    node = YAML.load_file(ARGV[0])
    ARGV[1].split(".").each { |part| node = (node || {})[part] || {} }
    puts [node["repository"], node["digest"], node["tag"]].map { |v| v.to_s }.join("|")
  ' "$values" "$key")

  if [[ -n "$digest" ]]; then
    echo "  OK    ${chart}: ${repository}@${digest}"
  elif [[ -z "$tag" ]]; then
    echo "  REQUIRED ${chart}: set image.digest before rendering or installing"
    unpinned=$((unpinned + 1))
  else
    echo "  TAG   ${chart}: ${repository}:${tag:-?} has no digest; a tag can be re-pointed (SEC-08)"
    unpinned=$((unpinned + 1))
  fi
done

# ---------------------------------------------------------------------------------------------------------------------
# The example Pods. `examples/agent-pi-dotnet/pod.yaml` names the agent image by digest so a run reproduces the same
# bytes, and a stale pin silently costs the behaviour the digest was chosen for: the pin that predated
# `container-notes.md` made every session write its own copy of the same warning, with nothing reporting it. The chart
# check above did not look here, so the pin only moved when someone remembered.
#
# Reported, not failed, without --strict: the digest moves on every image publish, and a check that fails on `main`
# after an unrelated merge would be switched off within a week.
# ---------------------------------------------------------------------------------------------------------------------
echo
echo "Boundwright image digests pinned by the example Pods:"

examples_stale=0
for pod in "$repo_root"/examples/*/pod.yaml; do
  [[ -f "$pod" ]] || continue
  rel="${pod#"$repo_root"/}"
  while IFS=' ' read -r image repository digest; do
    [[ -n "$repository" && -n "$digest" ]] || continue
    local_tag="${repository##*/}"
    published="$(docker buildx imagetools inspect "${repository}:latest" 2>/dev/null |
      sed -n 's/^Digest: *//p' | head -1 || true)"
    if [[ -z "$published" ]]; then
      echo "  SKIP  ${rel}: could not read ${local_tag}:latest (no registry access?)"
    elif [[ "sha256:${digest#sha256:}" == "$published" ]]; then
      echo "  OK    ${rel}: ${local_tag}@${digest:0:19}…"
    else
      echo "  STALE ${rel}: ${local_tag}@${digest:0:19}… but :latest is ${published:0:19}…"
      examples_stale=$((examples_stale + 1))
    fi
  done < <(grep -oE 'image: *[a-z0-9./-]+@sha256:[a-f0-9]+' "$pod" |
    sed -E 's/^image: *//' |
    # `ref` is `registry/owner/repo@sha256:…`; the repository is everything before the `@`, which is what a
    # registry lookup needs. Splitting on `/` would drop the tag-less last segment.
    awk -F@ '{ print $0, $1, $2 }')
done

if [[ "$examples_stale" -gt 0 ]]; then
  echo
  echo "${examples_stale} example Pod digest(s) are behind :latest; re-pin deliberately after verifying the new image"
  if [[ "$strict" == true ]]; then
    stale=$((stale + examples_stale))
  fi
fi

if [[ "$unpinned" -gt 0 ]]; then
  echo
  echo "${unpinned} chart image(s) are tag-pinned; set the published digest before a release install"
  if [[ "$strict" == true ]]; then
    stale=$((stale + unpinned))
  fi
fi

echo
if [[ "$stale" -eq 0 ]]; then
  echo "base image pins are current"
  exit 0
fi

echo "${stale} pin(s) need attention"
if [[ "$strict" == true ]]; then
  exit 1
fi
