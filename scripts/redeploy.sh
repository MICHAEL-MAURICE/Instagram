#!/usr/bin/env bash
# Rebuild (prebuilt mode) and recreate selected services: scripts/redeploy.sh identity-api,upload-api
set -euo pipefail
cd "$(dirname "$0")/.."
ONLY="$1" scripts/build-images.sh --prebuilt
docker compose up -d --no-deps $(echo "$1" | tr ',' ' ')
