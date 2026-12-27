# ADR-0053: Codex image and common agent tooling

|                  |                                                                                                                                                                                                 |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (Codex image; shared-base extraction deferred)                                                                                                                                         |
| **Date**         | 2026-12-27                                                                                                                                                                                      |
| **Spec**         | [§3 Required properties](../../SPEC.md#3-required-properties) · [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) · [§20 Acceptance criteria](../../SPEC.md#20-acceptance-criteria) |
| **Related**      | [ADR-0044](0044-supervisor-is-a-separate-image.md) · [ADR-0052](0052-multiple-agent-runtimes.md) · issue [#159](https://github.com/boundwright/Boundwright/issues/159) |
| **Verification** | [`verify-codex-image.sh`](../../scripts/m0/verify-codex-image.sh) and the multi-architecture `agent-images.yml` workflow |

## Context

The Pi image already carries Git, `gh`, shell tooling, Python, ripgrep, `tini`, and related
utilities. Codex needs most of the same development baseline, but Codex is a separate runtime with a
different release artifact, command surface, authentication model, and sandbox behavior. Copying the
Pi image would make Codex depend on Pi and would also inherit Pi's runtime-specific entrypoint and
configuration.

## Decision

`images/agent-codex` is an independent, digest-pinned base image. It uses the existing Debian bookworm
userspace digest only as a stable OS base, installs the common development utilities explicitly, and
installs the official Codex Linux release package for the target architecture. It does not `FROM`
`images/agent-pi`, install Pi, copy the Pi bridge, or use Pi RPC.

The Codex archive is pinned to one exact version and target architecture. The build downloads the
official release archive and its checksum manifest, verifies the archive's Sigstore bundle with a
certificate identity bound to the OpenAI Codex release workflow, and then checks the archive against
the manifest. Cosign is itself downloaded at an exact version and verified against its signed
checksum manifest; it is removed before the final layer is complete. A build that cannot verify the
release fails rather than falling back to an unsigned or floating artifact.

The image runs as uid/gid 10001, owns prepared `CODEX_HOME` and temporary directories, uses `tini`,
and starts `codex` without an auth file or provider credential. Runtime auth and any attempt-scoped
configuration are supplied by the platform later. `verify-runtime` checks the pinned version, and
`verify-codex-capabilities` checks the two managed integration command shapes without making a model
call: `codex exec --json --help` and `codex app-server --listen stdio:// --help`.

Language flavours are built on that base: `images/agent-codex-dotnet` adds the pinned .NET 11 SDK,
and `images/agent-codex-java` adds the pinned Temurin 25 JDK. The workflow publishes the base first
and publishes changed flavours in a matrix, passing the freshly built base by digest.

### Common tooling extraction evaluation

The viable options were:

1. make both Pi and Codex `FROM` a new shared toolchain image;
2. move the current Pi Dockerfile's common layer into reusable Dockerfile stages; or
3. keep the two images independent until a third runtime or a platform-wide toolchain contract
   justifies extraction.

Option 1 would require changing the working Pi image and would create a new published-base migration
for every Pi flavour. Option 2 reduces Dockerfile duplication but still couples the images through a
repository build stage and makes unrelated runtime changes invalidate the same base. Both options
also need a written contract for common utility versions, ownership, writable directories, and
security probes. Option 3 is the smallest reversible choice for this issue: it keeps Pi unchanged,
lets Codex prove its own requirements, and leaves extraction to a follow-up that can measure cache
reuse and image size across at least two stable runtime images.

Therefore this issue deliberately duplicates the common-tooling install list. Future extraction is
approved in principle only if the resulting base remains runtime-neutral, is digest-pinned and
multi-architecture, preserves uid 10001 and read-only-rootfs behavior, and has one verification gate
per runtime. The extraction must not put Pi or Codex authentication, launchers, runtime state, or
Supervisor code into the shared base.

## Consequences

- Codex can be built and verified without Pi and without changing the existing Pi images.
- The repository carries a small amount of intentional package-install duplication.
- Codex's own sandbox helper (`bubblewrap`) is present, but Kubernetes Pod isolation and egress
  policy remain the security boundary; the image does not add privilege or a Docker socket.
- The workflow builds both `linux/amd64` and `linux/arm64`, verifies the base and language flavours,
  publishes `agent-codex-base`, `agent-codex-dotnet`, and `agent-codex-java` to GHCR, and attaches
  build provenance on main.
- A later common base extraction is a separate change with explicit migration and compatibility
  evidence.

## Verification

The image gate checks uid 10001, the exact Codex version, common utilities, absence of Pi and auth
material, writable runtime mounts under a read-only rootfs, both capability parsers, and immutable
image-owned files. The workflow's build action supplies both target platforms and the publication
job adds the registry provenance attestation.
