# Boundwright Telegram adapter image.
#
# The adapter is a small, outbound-only .NET host. It is published as one self-contained binary so the runtime image
# contains no .NET installation and no credential. `repo` is a named context so build artifacts and local secrets never
# enter the default context.
#
#   docker buildx build --build-context repo=<repository root> --platform linux/amd64,linux/arm64 \
#     -t boundwright/telegram:local images/telegram

# syntax=docker/dockerfile:1

# .NET SDK 11.0, pinned by digest and shared with the other .NET images (SEC-08).
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d
# Runtime dependencies only: the application is self-contained and single-file.
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps@sha256:e774335391e7f308817411c09dc2066faf8de8250b1a2ee9cd6611024e366e71
ARG VERSION=0.1.0

FROM ${DOTNET_SDK_IMAGE} AS build

ARG TARGETARCH
ARG VERSION
WORKDIR /source

COPY --from=repo Directory.Build.props Directory.Packages.props global.json ./
COPY --from=repo src/ src/

RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) runtime=linux-x64 ;; \
        arm64) runtime=linux-arm64 ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image builds for amd64 and arm64 only" >&2; exit 1 ;; \
    esac; \
    dotnet restore src/Boundwright.Telegram/Boundwright.Telegram.csproj -r "$runtime"; \
    dotnet publish src/Boundwright.Telegram/Boundwright.Telegram.csproj \
        --configuration Release \
        --no-restore \
        -r "$runtime" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:DebugType=none \
        -p:Version="$VERSION" \
        --output /app

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime

ARG VERSION
LABEL org.opencontainers.image.title="Boundwright Telegram adapter" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.description="Outbound Telegram long-poll transport for Boundwright"

WORKDIR /opt/boundwright/telegram
COPY --from=build /app/Boundwright.Telegram /opt/boundwright/telegram/Boundwright.Telegram

RUN set -eu; \
    chmod 0755 /opt/boundwright/telegram/Boundwright.Telegram; \
    groupadd --gid 10001 telegram 2>/dev/null || groupmod --gid 10001 "$(getent group 10001 | cut -d: -f1)"; \
    useradd --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin telegram 2>/dev/null \
        || usermod --uid 10001 --gid 10001 "$(getent passwd 10001 | cut -d: -f1)"; \
    test -x /opt/boundwright/telegram/Boundwright.Telegram

USER 10001:10001

ENV DOTNET_CONTENTROOT=/opt/boundwright/telegram \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

ENTRYPOINT ["/opt/boundwright/telegram/Boundwright.Telegram"]
