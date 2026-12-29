#!/usr/bin/env bash
# Start the Telegram transport host for a local Development run.
#
# The ignored appsettings.local.json contains only paths and non-secret settings; the BotFather and Control Plane
# credentials remain in private files referenced by that configuration. The working directory matters because the host
# loads appsettings.local.json relative to the project directory.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT_DIR="$REPO_ROOT/src/Boundwright.Telegram"

if [ ! -f "$PROJECT_DIR/appsettings.local.json" ]; then
  printf 'error: %s is missing; create it from docs/dev-setup.md.\n' \
    "$PROJECT_DIR/appsettings.local.json" >&2
  exit 1
fi

cd "$PROJECT_DIR"
exec env "DOTNET_ENVIRONMENT=${DOTNET_ENVIRONMENT:-Development}" \
  dotnet run --no-launch-profile "$@"
