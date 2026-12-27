# Boundwright agent image: Codex + Java.
# This flavour starts from the independent Codex base, never from a Pi image.

# syntax=docker/dockerfile:1

ARG BASE_IMAGE=boundwright/agent-codex-base:local
ARG TEMURIN_JDK_IMAGE=eclipse-temurin@sha256:43d6f1775a0660b561c1c42edfdf8538a89672a040961acb3730c3ccc53c53de

FROM ${TEMURIN_JDK_IMAGE} AS java-sdk
FROM ${BASE_IMAGE}

USER root
COPY --from=java-sdk /opt/java/openjdk /opt/java/openjdk

RUN set -eu; \
    ln -s /opt/java/openjdk/bin/java /usr/local/bin/java; \
    verify-runtime /usr/local/bin/java 'openjdk 25.'; \
    mkdir -p /home/agent/.m2 /home/agent/.gradle; \
    chown -R 10001:10001 /home/agent/.m2 /home/agent/.gradle

USER 10001:10001

ENV JAVA_HOME=/opt/java/openjdk \
    PATH=/opt/java/openjdk/bin:${PATH}

USER root
COPY --chmod=0644 container-notes.md /opt/boundwright/container-notes.md

RUN set -eu; \
    test "$(stat -c '%a' /opt/boundwright/container-notes.md)" = 644; \
    chmod a-w /opt/boundwright/container-notes.md

USER 10001:10001
