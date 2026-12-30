#!/usr/bin/env bash
# The one-command install of the cluster side of the vertical slice (issue #76; SPEC §20.1 AC-10).
#
# What runs where is the decision this script encodes: the trusted cloud half — PostgreSQL, the Control Plane with the
# console, and the LLM Gateway — stays on the developer's machine under `make dev-stack`, and only the cluster-side
# components go into Kubernetes: the platform foundation, the Worker and its cluster authority, and the egress proxy.
# Both halves meet over the Control Plane's URL and the database the Worker does not use, so nothing about the trust
# boundary depends on the database living in the cluster (SPEC §6.2, §13; docs/architecture/
# infrastructure-management.md §2).
#
# The charts for the host half exist and are kept for a future in-cluster install; this script does not install them.
# `charts/boundwright-postgres` and the Control Plane and Gateway Deployments are deliberately not part of this path.
#
#   make dev-stack                     # the host half first; this script needs its URL and token
#   ./scripts/local/install.sh install # or: make install
#   ./scripts/local/install.sh status
#   ./scripts/local/install.sh uninstall
#
# Credentials come from `.dev/` (the dev stack's, gitignored) or are generated into `.dev/k8s/` on the first run. A
# second install of the same version converges and recreates nothing, because every release is an `upgrade --install`.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
kube_context="${CONTEXT:-boundwright}"
prefix="${RELEASE_PREFIX:-boundwright}"
core_namespace="${CORE_NAMESPACE:-boundwright}"
platform_namespace="${PLATFORM_NAMESPACE:-platform}"
dev_dir="${boundwright_INSTALL_DIR:-$repo_root/.dev/k8s}"
dev_stack_dir="${boundwright_DEV_STACK_DIR:-$repo_root/.dev}"
worker_id="${WORKER_ID:-worker-local}"
timeout_seconds="${TIMEOUT_SECONDS:-300}"
# The Worker image. The default is the immutable image published from the current `main` line. Set WORKER_IMAGE to a
# different digest-pinned reference for an explicit image override, or to `boundwright/worker:local` to build and import
# the checkout into the target node.
published_worker_image="ghcr.io/boundwright/boundwright/worker@sha256:2d981c02583f2e0a79f2ee2513d75e8bad9bbf76ccd49f2baaa148a6f67142de"
worker_image="${WORKER_IMAGE:-$published_worker_image}"
worker_image_built=0
# The agent image the Worker starts per attempt. Empty keeps the namespace-only mode; a value must be digest-pinned, and
# the chart refuses a tag-only one before the cluster sees it (SEC-08). With an image set, AGENT_MODEL is required: the
# image is provider-agnostic and refuses to start without a model id, which is what an attempt Job observed on the K3s
# install — the container pulled, started, and died with "PI_MODEL is required and is not set" (#117).
agent_image="${AGENT_IMAGE:-}"
agent_model="${AGENT_MODEL:-}"
agent_context_window="${AGENT_CONTEXT_WINDOW:-}"
agent_max_output_tokens="${AGENT_MAX_OUTPUT_TOKENS:-}"
# Pull Secret for the Worker image itself. The published GHCR package may be private, so the Secret must already exist
# in the platform namespace; the Worker chart references it without copying credentials into the release values.
worker_image_pull_secret="${WORKER_IMAGE_PULL_SECRET:-}"
# The pull Secret the attempt Pod references. Empty means the node pulls the agent image anonymously, which only works for
# a public image; a private registry (including a private GHCR package) needs one or every attempt Pod sits in
# ImagePullBackOff. The Secret must exist in the attempt namespace, which the Worker creates after the claim, so this names
# it rather than creating it there.
agent_pull_secret="${AGENT_PULL_SECRET:-}"
worker_token_file="$dev_dir/worker-token"

# Keep the platform install on the same Lima K3s cluster as the agent example by default. Docker Desktop remains an
# explicit option (`CONTEXT=docker-desktop make install`) rather than an accidental target selected by a stale kubeconfig.
kube() { command kubectl --context "$kube_context" "$@"; }
helm_context_args=(--kube-context "$kube_context")

release_foundation="$prefix"
release_worker="$prefix-worker"
release_egress="$prefix-egress"

log() { printf '%s\n' "$*"; }
fail() { printf 'error: %s\n' "$*" >&2; exit 1; }
require() { command -v "$1" >/dev/null 2>&1 || fail "'$1' is required but not on PATH."; }

rand_hex() { openssl rand -hex 32; }
rand_base64() { openssl rand -base64 32; }

# A dev stack's secret file carries a trailing newline; a token or DSN that keeps it is a credential that fails to
# authenticate with no visible difference. Every read of one goes through here.
read_secret() { tr -d '\r\n' <"$1"; }

# Whether the file's JWT is still valid. The token is a credential with an `exp`; a file that exists is not the same as a
# credential the Control Plane still accepts, and reusing an expired one makes a re-install report success while the
# Worker is refused. The `exp` claim is read without verifying the signature: this side only needs to know whether to mint
# a new one, and verification is the Control Plane's job (ADR-0003).
worker_token_valid() {
  [ -s "$worker_token_file" ] || return 1
  local payload claims expiry subject now
  payload=$(cut -d. -f2 "$worker_token_file" | tr '_-' '/+')
  case $(( ${#payload} % 4 )) in
    2) payload="$payload==" ;;
    3) payload="$payload=" ;;
  esac
  claims=$(printf '%s' "$payload" | openssl base64 -d -A 2>/dev/null)
  expiry=$(printf '%s' "$claims" | sed -n 's/.*"exp":\([0-9]*\).*/\1/p')
  subject=$(printf '%s' "$claims" | sed -n 's/.*"sub":"\([^"]*\)".*/\1/p')
  [ -n "$expiry" ] || return 1
  # The subject must be this Worker's id: the Control Plane refuses a token whose `sub` is another identity, so reusing
  # one after WORKER_ID changed would install a Worker that registers and is then rejected (ADR-0025).
  [ "$subject" = "$worker_id" ] || return 1
  now=$(date +%s)
  # A minute of margin: a token that expires while the install runs is a token that fails immediately after it.
  [ "$expiry" -gt "$((now + 60))" ]
}

ensure_worker_token() {
  mkdir -p "$dev_dir"
  chmod 700 "$dev_dir"
  if worker_token_valid; then
    return 0
  fi

  # Minted by the Control Plane binary's own `token` verb, never by a shell signer: the signing key, the audience, and the
  # capability vocabulary are the host's, so a second minter would drift from the bearer scheme that validates it. The
  # subject must equal WorkerId, or every call is refused as another identity (ADR-0003, ADR-0025).
  require dotnet
  local signing_key
  signing_key=$(read_secret "$dev_stack_dir/signing-key")

  env \
    ASPNETCORE_ENVIRONMENT=Development \
    "Authentication__Schemes__Bearer__SigningKeys__0__Issuer=dotnet-user-jwts" \
    "Authentication__Schemes__Bearer__SigningKeys__0__Value=$signing_key" \
    dotnet run --project "$repo_root/src/Boundwright.ControlPlane" --no-launch-profile -- \
    token --actor-id "$worker_id" \
    | grep -E '^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$' >"$worker_token_file"
  chmod 600 "$worker_token_file"
  [ -s "$worker_token_file" ] || fail "the Control Plane printed no token for '$worker_id' (see the output above)"
  log "worker token minted for '$worker_id'"
}

ensure_core_namespace() {
  kube create namespace "$core_namespace" --dry-run=client -o yaml | kube apply -f - >/dev/null
  log "namespace $core_namespace ready"
}

install_foundation() {
  # The foundation chart owns the platform namespaces and their Pod Security labels, so it goes first. Its release lives
  # in `default` because a release cannot be stored in a namespace the same chart creates: Helm refuses to adopt it.
  helm upgrade --install "$release_foundation" "$repo_root/charts/boundwright" \
    "${helm_context_args[@]}" \
    --namespace default --wait --timeout "${timeout_seconds}s" >/dev/null
  log "platform foundation ready"
}

apply_worker_secret() {
  kube create secret generic "$release_worker" \
    --namespace "$platform_namespace" \
    --from-file=token="$worker_token_file" \
    --dry-run=client -o yaml | kube apply -f - >/dev/null
}

# The Lima instance whose K3s is the cluster this kubectl points at, discovered rather than configured. A Lima node is
# named `lima-<instance>`, which is the one mapping that holds for every Lima-managed cluster, so the install needs no
# per-machine variable and cannot import into the wrong VM. Prints nothing when the node is not a Lima node.
lima_instance_for_node() {
  command -v limactl >/dev/null 2>&1 || return 0

  local node instance
  node=$(kube get nodes -o jsonpath='{.items[0].metadata.name}' 2>/dev/null || true)
  case "$node" in
    lima-*) instance="${node#lima-}" ;;
    *) return 0 ;;
  esac

  limactl list --json "$instance" 2>/dev/null \
    | python3 -c 'import json,sys
data = sys.stdin.read().strip()
if not data:
    raise SystemExit(1)
entry = json.loads(data.splitlines()[0])
raise SystemExit(0 if entry.get("status") == "Running" else 1)' \
    && printf '%s\n' "$instance"
}

# Build the Worker image when the reference is the default local tag. Neither Docker Desktop's Kubernetes nor K3s can see
# the host's image store, so the build is loaded straight into the node's containerd — the same import the install used by
# hand.
build_worker_image() {
  case "$worker_image" in
    *@sha256:*|ghcr.io/*)
      return 0 ;;
  esac
  [ "${worker_image##*:}" = "local" ] || return 0
  [ "$worker_image_built" = "1" ] && return 0

  require docker
  # The token file's directory is where the temporary tarball goes, and `ensure_worker_token` has not run yet.
  mkdir -p "$dev_dir"
  docker buildx build --build-context repo="$repo_root" \
    --tag "$worker_image" --load "$repo_root/images/worker" >/dev/null \
    || fail "the Worker image did not build"
  # Neither node kind shares the host's image store, so the image is imported into the node's containerd. The target is
  # decided by the node kubectl reports, not by which node container happens to exist on this machine: a Mac commonly runs
  # both Docker Desktop's Kubernetes and a Lima VM, and picking the container merely because it is there imported the image
  # into a cluster the install was not talking to.
  local node lima tarball=""
  node="${KIND_NODE:-$(kube get nodes -o jsonpath='{.items[0].metadata.name}' 2>/dev/null || true)}"
  lima="$(lima_instance_for_node)"
  if [ -n "$lima" ]; then
    # Lima/K3s: its node is a VM rather than a container, so the same save is piped over `limactl shell` into the node's
    # own containerd namespace.
    tarball=$(mktemp "${TMPDIR:-/tmp}/worker-image.XXXXXX.tar")
    docker save "$worker_image" -o "$tarball"
    limactl shell "$lima" -- sh -c 'sudo k3s ctr -n k8s.io images import -' <"$tarball" >/dev/null \
      || fail "the Worker image could not be imported into Lima instance '$lima'"
    rm -f "$tarball"
    log "worker image imported into Lima instance: $lima"
  elif docker inspect --type container "$node" >/dev/null 2>&1; then
    tarball=$(mktemp "${TMPDIR:-/tmp}/worker-image.XXXXXX.tar")
    docker save "$worker_image" -o "$tarball" \
      && docker exec -i "$node" ctr -n k8s.io images import - <"$tarball" >/dev/null \
      || fail "the Worker image could not be imported into $node"
    rm -f "$tarball"
  else
    # The default local tag exists only on this machine. A cluster whose node is neither a Docker container nor a Lima VM
    # cannot pull it, so the install would report success while the Worker sits in ImagePullBackOff. Fail and say what to
    # do.
    if [ "$worker_image" = "boundwright/worker:local" ]; then
      fail "no node to import '$worker_image' into (cluster node '${node:-unknown}' is not a Docker container and has no running Lima instance), and that tag exists only on this machine. Set WORKER_IMAGE to a published digest (for example ghcr.io/boundwright/boundwright/worker@sha256:...)."
    fi
    log "no local node to import into; '$worker_image' must be pullable from the cluster"
  fi
  worker_image_built=1
  log "worker image built: $worker_image"
}

install_worker() {
  # --atomic so a failed install rolls back instead of leaving the release in `pending-upgrade`, which blocks every
  # later `helm upgrade` with "another operation is in progress" and makes a re-install of the same version fail even
  # though nothing is running (AC-1's idempotence is exactly a second install).
  local image_args
  if [[ "$worker_image" == *@sha256:* ]]; then
    image_args=(
      --set-string "image.repository=${worker_image%@*}"
      --set-string "image.digest=${worker_image#*@}"
      --set-string "image.tag="
    )
  else
    image_args=(
      --set-string "image.repository=${worker_image%:*}"
      --set-string "image.digest="
      --set-string "image.tag=${worker_image##*:}"
    )
  fi

  helm upgrade --install "$release_worker" "$repo_root/charts/boundwright-worker" \
    "${helm_context_args[@]}" \
    --namespace "$platform_namespace" \
    --atomic \
    --set "namespace=$platform_namespace" \
    "${image_args[@]}" \
    --set "image.pullPolicy=IfNotPresent" \
    --set "controlPlane.baseUrl=$control_plane_url_in_cluster" \
    --set "controlPlanePolicy.offCluster.hostGatewayCIDR=$host_gateway_cidr" \
    --set "workspace.storageClass=$storage_class" \
    --set "workspace.gateway.cidrs[0]=$host_gateway_cidr" \
    --set "workspace.gateway.port=$gateway_port" \
    --set "workspace.gateway.baseUrl=$gateway_url_in_cluster" \
    --set-string "workspace.egressProxy.noProxy=localhost\\,127.0.0.1\\,$host_gateway_name" \
    --set "kubernetesApi.cidr=${api_endpoint%:*}/32" \
    --set "kubernetesApi.port=${api_endpoint##*:}" \
    ${worker_image_pull_secret:+--set-string imagePullSecret=$worker_image_pull_secret} \
    ${agent_image:+--set-string workspace.agent.enabled=true --set-string workspace.agent.image=$agent_image --set-string workspace.agent.model=$agent_model} \
    ${agent_pull_secret:+--set-string workspace.agent.imagePullSecret=$agent_pull_secret} \
    ${agent_context_window:+--set workspace.agent.contextWindow=$agent_context_window} \
    ${agent_max_output_tokens:+--set workspace.agent.maxOutputTokens=$agent_max_output_tokens} \
    --set "controlPlane.workerId=$worker_id" \
    --set "controlPlane.existingSecret=$release_worker" \
    --wait --timeout "${timeout_seconds}s" >/dev/null
  kube --namespace "$platform_namespace" rollout status "deployment/$release_worker" \
    --timeout="${timeout_seconds}s" >/dev/null
  log "worker ready (registered against $control_plane_url_in_cluster)"
}

install_egress() {
  # OPTIONAL and off by default. It was skipped because the pinned Squid build was OOM-killed by the kind node's cgroup
  # accounting; on Lima/K3s it runs at ~156 MiB of its 512 MiB limit (measured, #117), and the config's `workers 1` /
  # `cache_mem 16 MB` lines are what keep it there. Skipping stays the default because an attempt's proxy variables
  # point at this Service whether or not it exists, so enabling it is a decision about the install, not a free win.
  if [ "${INSTALL_EGRESS:-}" != "true" ]; then
    log "egress proxy skipped; set INSTALL_EGRESS=true to install it and EGRESS_ALLOWED_DOMAINS to open destinations"
    return 0
  fi

  # Which destinations the proxy may reach. Empty keeps the fail-closed default: squid.conf ends in `http_access deny
  # all`, so an empty list denies every request rather than opening the internet. The names come from
  # deploy/egress-profiles/<profile>.yaml, which is the catalog's source of truth; the profile reconciler that would
  # compile that file itself is not built, so the chart renders the same allow from a value instead of somebody editing
  # a ConfigMap on a live cluster.
  local domains="${EGRESS_ALLOWED_DOMAINS:-}"
  # The proxy needs an egress rule to the address a name resolves to: squid.conf's allow only answers "which name", and
  # NetworkPolicy separately decides "which address". The chart renders no external rule from an empty list, so without
  # this the proxy resolves a host and then times out reaching it — the failure observed on the local install (#117).
  # The CIDR is stated here rather than defaulted in the chart, because "the proxy may reach the internet" is an
  # operator decision and the chart's own comment says so. The name allowlist is what actually narrows the traffic.
  local internet_cidr="${EGRESS_INTERNET_CIDR:-}"
  if [ -n "$domains" ] && [ -z "$internet_cidr" ]; then
    internet_cidr="0.0.0.0/0"
    log "egress internet CIDR: 0.0.0.0/0 (the name allowlist narrows it; set EGRESS_INTERNET_CIDR to tighten)"
  fi

  local helm_args=(--namespace "$platform_namespace" --set "namespace=$platform_namespace")
  if [ -n "$internet_cidr" ]; then
    helm_args+=(
      --set "egress.internetDestinations[0].cidr=$internet_cidr"
      --set "egress.internetDestinations[0].except[0]=10.0.0.0/8"
      --set "egress.internetDestinations[0].except[1]=172.16.0.0/12"
      --set "egress.internetDestinations[0].except[2]=192.168.0.0/16"
      --set "egress.internetDestinations[0].except[3]=169.254.0.0/16"
      --set "egress.internetDestinations[0].except[4]=100.64.0.0/10"
    )
  fi
  if [ -n "$domains" ]; then
    helm_args+=(--set-string "compiledAcls.allowedDomains={$domains}")
    log "egress allowlist: $domains"
  else
    log "egress allowlist: none (deny all; set EGRESS_ALLOWED_DOMAINS to open destinations)"
  fi

  # --atomic for the same reason the Worker release uses it: a broken Squid config fails the rollout, and a release left
  # in `failed` blocks the next `helm upgrade` with "another operation is in progress". This happened twice on the local
  # install while the rendered ACL was being got right.
  helm upgrade --install "$release_egress" "$repo_root/charts/boundwright-egress" \
    "${helm_context_args[@]}" \
    "${helm_args[@]}" \
    --atomic --wait --timeout "${timeout_seconds}s" >/dev/null
  log "egress proxy ready"
}

check_host_half() {
  [ -s "$dev_stack_dir/signing-key" ] || fail "no $dev_stack_dir/signing-key; run 'make dev-stack' first"
  curl -fsS --max-time 5 "$control_plane_url_local/healthz" >/dev/null 2>&1 \
    || fail "the Control Plane does not answer at $control_plane_url_local; run 'make dev-stack' first"
}

# The one name a pod uses for the machine this script runs on, and its address. Both are discovered because neither is
# portable: Docker Desktop's Kubernetes injects `host.docker.internal`, while Lima/K3s resolves `host.lima.internal` and
# answers NXDOMAIN for the former. A hard-coded name silently installs a Worker whose NetworkPolicy and Control Plane URL
# name a host that does not exist, and the symptom is a Worker that never registers.
#
# The probe runs as an ordinary Job-less Pod and is read through `kubectl logs`, never `kubectl run -i`. Attaching is a
# websocket upgrade that fails intermittently when stdout is redirected (the exact shape of a CI run), and a failed attach
# was indistinguishable from a host that does not resolve — the install then refused with the wrong reason.
resolve_host_gateway_name_and_ip() {
  local name pod phase output address attempt
  for name in ${HOST_GATEWAY_NAME:-host.docker.internal host.lima.internal}; do
    pod="host-probe-$RANDOM"
    kube run "$pod" --restart=Never --image=postgres:18-alpine --command -- getent hosts "$name" >/dev/null 2>&1 || continue

    phase=""
    for attempt in $(seq 1 30); do
      phase=$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)
      case "$phase" in
        Succeeded|Failed) break ;;
      esac
      sleep 1
    done

    output=$(kube logs "$pod" 2>/dev/null || true)
    kube delete pod "$pod" --ignore-not-found --wait=false >/dev/null 2>&1 || true

    # `getent hosts` answers `<address> <name> <aliases...>`; an NXDOMAIN prints nothing and the pod exits Failed.
    address=$(printf '%s\n' "$output" | awk '$1 ~ /^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$/ {print $1; exit}')
    if [ -n "$address" ]; then
      printf '%s %s\n' "$name" "$address"
      return 0
    fi
  done
  return 1
}

resolve_host_gateway() {
  local resolved
  resolved=$(resolve_host_gateway_name_and_ip) || fail "no pod could resolve a host gateway name (tried ${HOST_GATEWAY_NAME:-host.docker.internal host.lima.internal}); set HOST_GATEWAY_CIDR and HOST_GATEWAY_NAME to the host's address and name as the cluster sees them"
  printf '%s\n' "${resolved#* }"
}

install() {
  require kubectl
  require helm
  require curl

  # Two addresses for one Control Plane, and they are not interchangeable: this script runs on the Mac, where the dev
  # stack listens on loopback, while the Worker runs in a pod, which reaches the Mac through the cluster's host gateway.
  # A single value would be wrong in exactly one of the two places.
  #
  # The host's *name* is discovered too. Docker Desktop's Kubernetes answers `host.docker.internal`; Lima/K3s resolves
  # `host.lima.internal` and NXDOMAIN for that name, so a default baked into the URL is a Worker that never connects.
  host_gateway_name="$(resolve_host_gateway_name_and_ip | cut -d' ' -f1)" \
    || fail "no pod could resolve a host gateway name; set HOST_GATEWAY_NAME and HOST_GATEWAY_CIDR"
  control_plane_url_local="${CONTROL_PLANE_URL:-http://127.0.0.1:5031}"
  control_plane_url_in_cluster="${CONTROL_PLANE_URL_IN_CLUSTER:-http://$host_gateway_name:5031}"
  # The StorageClass attempt PVCs ask for. The chart cannot ship a working constant: Docker Desktop's default is
  # `hostpath`, K3s's is `local-path`, and neither is `standard`. The Worker refuses to start against a class that does not
  # exist (SPEC §16.8), so the install reads the cluster's own default rather than naming one. An operator override is
  # still honoured, and a cluster with no default class fails here with a message instead of a Worker that never claims.
  storage_class="${STORAGE_CLASS:-$(kube get storageclass \
    -o jsonpath='{range .items[?(@.metadata.annotations.storageclass\.kubernetes\.io/is-default-class=="true")]}{.metadata.name}{end}' \
    2>/dev/null)}"
  [ -n "$storage_class" ] || fail "the cluster has no default StorageClass and STORAGE_CLASS is unset; attempt PVCs need a class that exists (SPEC §16.8)"
  log "storage class: $storage_class"
  # The dev stack's Gateway listens on the Mac, so an attempt reaches it through the same host gateway the Control
  # Plane uses. The chart's default is an in-cluster Service; this install overrides all four Gateway coordinates
  # together (peer CIDR, port, base URL, NO_PROXY) so the Job is admitted by the attempt allow-policy (ADR-0040).
  gateway_port="${GATEWAY_PORT:-5249}"
  gateway_url_in_cluster="${GATEWAY_URL_IN_CLUSTER:-http://$host_gateway_name:${gateway_port}/v1}"
  # The allow-policy admits the CIDR on workspace.gateway.port, so the port must come from the same URL. A
  # GATEWAY_URL_IN_CLUSTER override with a different port would otherwise leave the peer and the address disagreeing.
  if [[ "$gateway_url_in_cluster" =~ ^([A-Za-z]+)://(\[[^]]+\]|[^/:]+)(:([0-9]+))?(/|$) ]]; then
    if [[ -n "${BASH_REMATCH[4]:-}" ]]; then
      gateway_port="${BASH_REMATCH[4]}"
    elif [[ "${BASH_REMATCH[1],,}" == "https" ]]; then
      gateway_port=443
    else
      gateway_port=80
    fi
  else
    fail "cannot derive the Gateway port from '$gateway_url_in_cluster'; set GATEWAY_URL_IN_CLUSTER to an http(s) URL with a host and optional port, or set GATEWAY_PORT to the same port the URL uses"
  fi
  # The address the Worker's NetworkPolicy names for the off-cluster Control Plane (SPEC §6.2). It must be the address a
  # pod resolves the host to, which is not the address the Mac uses: the pod network reaches the host through a gateway
  # this script cannot derive from the host side. Resolved, not assumed, so a different network is not silently blocked.
  if [ -n "${HOST_GATEWAY_CIDR:-}" ]; then
    host_gateway_cidr="$HOST_GATEWAY_CIDR"
  else
    host_gateway_cidr="$(resolve_host_gateway)/32"
  fi
  # The API server as the kubelet sees it, not as a pod addresses it: kube-proxy DNATs the Service IP to this address and
  # port before NetworkPolicy matches, so a rule on the ClusterIP would admit nothing and the Worker's first namespace
  # read would hang. Read from the API's own Endpoints rather than guessed (SPEC §17 SEC-03).
  api_endpoint="${API_ENDPOINT:-$(kube -n default get endpoints kubernetes -o jsonpath='{.subsets[0].addresses[0].ip}:{.subsets[0].ports[0].port}' 2>/dev/null)}"
  [ -n "$api_endpoint" ] || fail "could not read the API server endpoint from the cluster"

  kube version >/dev/null 2>&1 || fail "kubectl cannot reach context '$kube_context'; set CONTEXT=<name> or start the Lima K3s context"
  check_host_half

  ensure_core_namespace
  install_foundation
  build_worker_image
  ensure_worker_token
  apply_worker_secret
  install_worker
  install_egress

  printf '\n'
  log "The cluster side is installed. The trusted half runs on the host via 'make dev-stack':"
  log "  Control Plane + console  $control_plane_url_local (Worker reaches it at $control_plane_url_in_cluster)"
  log "  Worker                   $platform_namespace/$release_worker"
  log "  Worker token             $worker_token_file"
  log "  Agent image              ${agent_image:-none — namespaces only; set AGENT_IMAGE to start a runtime}"
  log "  Agent model              ${agent_model:-none — set AGENT_MODEL with AGENT_IMAGE}"
  log "  Agent pull secret        ${agent_pull_secret:-none — the image must be anonymously pullable}"
  log "  Storage class            $storage_class"
  log ""
  log "  kubectl --namespace $platform_namespace get pods"
  log "  kubectl --namespace $platform_namespace logs deploy/$release_worker -f"
}

status() {
  kube --namespace "$platform_namespace" get pods
  helm list "${helm_context_args[@]}" --all-namespaces 2>/dev/null || true
}

uninstall() {
  helm "${helm_context_args[@]}" --namespace "$platform_namespace" uninstall "$release_egress" --ignore-not-found || true
  helm "${helm_context_args[@]}" --namespace "$platform_namespace" uninstall "$release_worker" --ignore-not-found || true
  helm "${helm_context_args[@]}" --namespace default uninstall "$release_foundation" --ignore-not-found || true
  log "releases uninstalled; the Worker token and the platform namespaces are kept"
}

case "${1:-}" in
  install) install ;;
  status) status ;;
  uninstall) uninstall ;;
  *) printf 'usage: %s install|status|uninstall\n' "$0" >&2; exit 2 ;;
esac
