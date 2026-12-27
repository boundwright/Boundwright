# Boundwright agent image: Codex + .NET.
# This flavour starts from the independent Codex base, never from a Pi image.

# syntax=docker/dockerfile:1

ARG BASE_IMAGE=boundwright/agent-codex-base:local
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d

FROM ${DOTNET_SDK_IMAGE} AS dotnet-sdk
FROM ${BASE_IMAGE}

USER root
COPY --from=dotnet-sdk /usr/share/dotnet /usr/share/dotnet

RUN set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends libicu-dev; \
    rm -rf /var/lib/apt/lists/*; \
    ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet; \
    verify-runtime /usr/local/bin/dotnet 11.; \
    mkdir -p /home/agent/.dotnet /home/agent/.cache; \
    chown -R 10001:10001 /home/agent/.dotnet /home/agent/.cache

USER 10001:10001

ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

USER root
COPY --chmod=0644 container-notes.md /opt/boundwright/container-notes.md

RUN set -eu; \
    test "$(stat -c '%a' /opt/boundwright/container-notes.md)" = 644; \
    chmod a-w /opt/boundwright/container-notes.md

USER 10001:10001
