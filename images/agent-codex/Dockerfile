# Boundwright agent image: Codex CLI.
#
# This image is independent of images/agent-pi. Codex is a native release artifact, so this image
# carries no Pi package, Pi bridge, or Pi RPC dependency. Common-tooling duplication is documented
# in ADR-0053 and remains separate until a runtime-neutral shared base is justified.

# syntax=docker/dockerfile:1

# Digest-pinned Debian bookworm userspace. Codex itself is the native release binary below; no Node
# package or Pi package is installed in this image.
ARG NODE_IMAGE=node@sha256:115c0283a4266dd3efe6c0cd3841738842d8fd66fb8b4fd2eebbaee2ff7d27b8
ARG CODEX_VERSION=0.180.0

# Common workflow tools, pinned independently of the Codex runtime.
ARG GH_VERSION=2.106.1
ARG GH_SHA256_AMD64=1bbab1a7006c882dcfb729ea48dd592958b0a681b38da26692018f941955266d
ARG GH_SHA256_ARM64=b661012cb007e5bb27ddc95946c1a4280d266f93af0c99cae7623b7480b72024
ARG HELM_VERSION=4.3.3
ARG HELM_SHA256_AMD64=6cdf79e68da335e67f615c89c9ff090ff4733dbfef5ee8fd5f93ffbdd7460656
ARG HELM_SHA256_ARM64=4df87b2eb63600185b960efb3eb16524e4cc50a0165555943639fae4ca462637

# Cosign is a build-time verifier and is removed before the final layer is complete.
ARG COSIGN_VERSION=3.1.6
ARG COSIGN_SHA256_AMD64=318a99ade4156a0c4113aa983b46c0a0830fa7896a096c63121ee47b610a94c6
ARG COSIGN_SHA256_ARM64=bbb2ebc765f483cf9fac42da8763dddc2b55b350ee12ea0c44a520a6d6d52334

FROM ${NODE_IMAGE}

ARG TARGETARCH
ARG CODEX_VERSION
ARG GH_VERSION
ARG GH_SHA256_AMD64
ARG GH_SHA256_ARM64
ARG HELM_VERSION
ARG HELM_SHA256_AMD64
ARG HELM_SHA256_ARM64
ARG COSIGN_VERSION
ARG COSIGN_SHA256_AMD64
ARG COSIGN_SHA256_ARM64

SHELL ["/bin/bash", "-o", "pipefail", "-c"]

RUN set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends \
        bash bubblewrap ca-certificates curl git jq less openssh-client python3 python3-pip ripgrep tini unzip; \
    rm -rf /var/lib/apt/lists/*; \
    case "${TARGETARCH}" in \
        amd64) cosign_sha="${COSIGN_SHA256_AMD64}"; gh_sha="${GH_SHA256_AMD64}"; helm_sha="${HELM_SHA256_AMD64}"; codex_arch=x86_64 ;; \
        arm64) cosign_sha="${COSIGN_SHA256_ARM64}"; gh_sha="${GH_SHA256_ARM64}"; helm_sha="${HELM_SHA256_ARM64}"; codex_arch=aarch64 ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image supports amd64 and arm64" >&2; exit 1 ;; \
    esac; \
    cosign_bin="cosign-linux-${TARGETARCH}"; \
    cosign_base="https://github.com/sigstore/cosign/releases/download/v${COSIGN_VERSION}"; \
    curl -fsSL -o "/tmp/${cosign_bin}" "${cosign_base}/${cosign_bin}"; \
    curl -fsSL -o /tmp/cosign_checksums.txt "${cosign_base}/cosign_checksums.txt"; \
    curl -fsSL -o /tmp/cosign_checksums.txt.sigstore.json "${cosign_base}/cosign_checksums.txt.sigstore.json"; \
    /tmp/${cosign_bin} verify-blob /tmp/cosign_checksums.txt \
        --bundle /tmp/cosign_checksums.txt.sigstore.json \
        --certificate-identity keyless@projectsigstore.iam.gserviceaccount.com \
        --certificate-oidc-issuer https://accounts.google.com; \
    expected_cosign="$(awk -v asset="${cosign_bin}" '$2 == asset { print $1 }' /tmp/cosign_checksums.txt)"; \
    test "${expected_cosign}" = "${cosign_sha}"; \
    echo "${expected_cosign}  /tmp/${cosign_bin}" | sha256sum -c -; \
    install -m 0755 "/tmp/${cosign_bin}" /usr/local/bin/cosign; \
    gh_archive="gh_${GH_VERSION}_linux_${TARGETARCH}.tar.gz"; \
    curl -fsSL -o "/tmp/${gh_archive}" "https://github.com/cli/cli/releases/download/v${GH_VERSION}/${gh_archive}"; \
    echo "${gh_sha}  /tmp/${gh_archive}" | sha256sum -c -; \
    tar -xzf "/tmp/${gh_archive}" -C /tmp; \
    install -m 0755 "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}/bin/gh" /usr/local/bin/gh; \
    helm_archive="helm-v${HELM_VERSION}-linux-${TARGETARCH}.tar.gz"; \
    curl -fsSL -o "/tmp/${helm_archive}" "https://get.helm.sh/${helm_archive}"; \
    echo "${helm_sha}  /tmp/${helm_archive}" | sha256sum -c -; \
    tar -xzf "/tmp/${helm_archive}" -C /tmp; \
    install -m 0755 "/tmp/linux-${TARGETARCH}/helm" /usr/local/bin/helm; \
    codex_asset="codex-package-${codex_arch}-unknown-linux-musl.tar.gz"; \
    codex_base="https://github.com/openai/codex/releases/download/rust-v${CODEX_VERSION}"; \
    curl -fsSL -o /tmp/codex-package_SHA256SUMS "${codex_base}/codex-package_SHA256SUMS"; \
    curl -fsSL -o "/tmp/${codex_asset}" "${codex_base}/${codex_asset}"; \
    curl -fsSL -o "/tmp/${codex_asset}.sigstore" "${codex_base}/${codex_asset}.sigstore"; \
    cosign verify-blob "/tmp/${codex_asset}" \
        --bundle "/tmp/${codex_asset}.sigstore" \
        --certificate-identity-regexp "^https://github.com/openai/codex/.github/workflows/rust-release\\.yml@refs/tags/rust-v${CODEX_VERSION}$" \
        --certificate-oidc-issuer https://token.actions.githubusercontent.com; \
    expected_codex="$(awk -v asset="${codex_asset}" '$2 == asset { print $1 }' /tmp/codex-package_SHA256SUMS)"; \
    test -n "${expected_codex}"; \
    echo "${expected_codex}  /tmp/${codex_asset}" | sha256sum -c -; \
    mkdir -p /tmp/codex-extract; \
    tar -xzf "/tmp/${codex_asset}" -C /tmp/codex-extract; \
    codex_binary="$(find /tmp/codex-extract -type f -path "*/package/vendor/${codex_arch}-unknown-linux-musl/codex/codex" -print -quit)"; \
    if [ -z "${codex_binary}" ]; then codex_binary="$(find /tmp/codex-extract -type f -name "codex-${codex_arch}-unknown-linux-musl" -print -quit)"; fi; \
    test -n "${codex_binary}"; \
    install -m 0555 "${codex_binary}" /usr/local/bin/codex; \
    rm -rf /tmp/codex-extract /tmp/codex-* /tmp/cosign-* /tmp/${cosign_bin} /tmp/gh_* /tmp/helm-* /tmp/linux-${TARGETARCH} /usr/local/bin/cosign; \
    groupadd --gid 10001 agent; \
    useradd --uid 10001 --gid 10001 --create-home --shell /bin/bash agent; \
    mkdir -p /workspace /home/agent/.codex /tmp/boundwright-codex; \
    chown -R 10001:10001 /workspace /home/agent/.codex /tmp/boundwright-codex; \
    chmod 0700 /home/agent/.codex /tmp/boundwright-codex

WORKDIR /workspace

ENV HOME=/home/agent \
    CODEX_HOME=/home/agent/.codex \
    TMPDIR=/tmp/boundwright-codex

COPY --chmod=0755 <<'EOF' /usr/local/bin/verify-runtime
#!/usr/bin/env bash
set -euo pipefail
launcher="$1"
expected="$2"
actual="$($launcher --version 2>&1 | head -1)"
case "$actual" in
    "$expected"*) printf 'runtime ok: %s\n' "$actual" ;;
    *) echo "runtime $launcher reported '$actual', expected '$expected'" >&2; exit 1 ;;
esac
EOF

COPY --chmod=0755 <<'EOF' /usr/local/bin/verify-codex-capabilities
#!/usr/bin/env bash
set -euo pipefail
# Help parsing exercises both command parsers without starting a model call or requiring credentials.
codex exec --json --help >/dev/null
codex app-server --listen stdio:// --help >/dev/null
printf 'codex capability probes ok\n'
EOF

COPY --chmod=0644 <<'EOF' /opt/boundwright/container-notes.md
# This container

- No Docker daemon, Docker socket, or PostgreSQL client is provided.
- The image is non-root and is intended for a restricted Kubernetes Pod with default-deny egress.
- The platform supplies credentials at runtime; no Codex auth file, token, or API key is in the image.
- `CODEX_HOME` and `TMPDIR` are prepared as writable mount points for a read-only root filesystem.
EOF

RUN set -eu; \
    verify-runtime /usr/local/bin/codex "${CODEX_VERSION}"; \
    verify-codex-capabilities; \
    test "$(stat -c '%a' /opt/boundwright/container-notes.md)" = 644; \
    chmod a-w /usr/local/bin/codex /usr/local/bin/verify-runtime /usr/local/bin/verify-codex-capabilities /opt/boundwright/container-notes.md

USER 10001:10001

ENTRYPOINT ["/usr/bin/tini", "--"]
CMD ["codex"]
