# Boundwright Codex Java agent image

- This flavour carries Eclipse Temurin OpenJDK 25 and is intended for Java 25 language and runtime features.
- Other JDK major versions, Maven, and Gradle are not included; projects requiring them must use a matching image flavour or provide them in the workspace.
- No Docker daemon, Docker socket, or PostgreSQL client is provided.
- The image is non-root and is intended for a restricted Kubernetes Pod with default-deny egress.
- The platform supplies credentials at runtime; no Codex auth file, token, or API key is in the image.
- `CODEX_HOME` and `TMPDIR` are prepared as writable mount points for a read-only root filesystem.
