#!/usr/bin/env bash
# Builds every service image.
#   scripts/build-images.sh            -> multi-stage build inside Docker (normal CI / laptop)
#   scripts/build-images.sh --prebuilt -> dotnet publish on the host, then runtime-only images
# Env: ONLY=gateway,feed-api (subset)  TAG=dev  EXTRA_CA_DIR=<dir of *.crt> (TLS-intercepting proxy)
#      BUILD_NETWORK=host (when the proxy listens on the host loopback)
set -euo pipefail
cd "$(dirname "$0")/.."
MODE="${1:-}"
EXTRA_CA_DIR="${EXTRA_CA_DIR:-infrastructure/docker/extra-ca}"
TAG="${TAG:-dev}"
NETWORK_ARGS=()
[[ -n "${BUILD_NETWORK:-}" ]] && NETWORK_ARGS=(--network "$BUILD_NETWORK")
PROXY_ARGS=()
[[ -n "${https_proxy:-${HTTPS_PROXY:-}}" ]] && PROXY_ARGS=(--build-arg "https_proxy=${https_proxy:-$HTTPS_PROXY}")

# image-name | project path | dll | ffmpeg
SERVICES=(
  "gateway|src/Gateway/Instagram.Gateway/Instagram.Gateway.csproj|Instagram.Gateway.dll|false"
  "identity-api|src/Services/Instagram.Identity.Api/Instagram.Identity.Api.csproj|Instagram.Identity.Api.dll|false"
  "upload-api|src/Services/Instagram.Upload.Api/Instagram.Upload.Api.csproj|Instagram.Upload.Api.dll|false"
  "social-api|src/Services/Instagram.Social.Api/Instagram.Social.Api.csproj|Instagram.Social.Api.dll|false"
  "feed-api|src/Services/Instagram.Feed.Api/Instagram.Feed.Api.csproj|Instagram.Feed.Api.dll|false"
  "ranking-grpc|src/Services/Instagram.Ranking.Grpc/Instagram.Ranking.Grpc.csproj|Instagram.Ranking.Grpc.dll|false"
  "notifications-api|src/Services/Instagram.Notifications.Api/Instagram.Notifications.Api.csproj|Instagram.Notifications.Api.dll|false"
  "fanout-worker|src/Workers/Instagram.FanOut.Worker/Instagram.FanOut.Worker.csproj|Instagram.FanOut.Worker.dll|false"
  "media-worker|src/Workers/Instagram.Media.Worker/Instagram.Media.Worker.csproj|Instagram.Media.Worker.dll|true"
  "maintenance-worker|src/Workers/Instagram.Maintenance.Worker/Instagram.Maintenance.Worker.csproj|Instagram.Maintenance.Worker.dll|false"
)
ONLY="${ONLY:-}"
for entry in "${SERVICES[@]}"; do
  IFS='|' read -r name project dll ffmpeg <<<"$entry"
  [[ -n "$ONLY" && ",$ONLY," != *",$name,"* ]] && continue
  echo "==> $name"
  if [[ "$MODE" == "--prebuilt" ]]; then
    out="artifacts/publish/$name"
    rm -rf "$out"
    dotnet publish "$project" -c Release -o "$out" --no-self-contained /p:UseAppHost=false -v quiet -nologo
    docker build -q "${NETWORK_ARGS[@]}" "${PROXY_ARGS[@]}" -f infrastructure/docker/Dockerfile.prebuilt \
      --build-context extraca="$EXTRA_CA_DIR" --build-arg PUBLISH_DIR="$out" --build-arg APP_DLL="$dll" \
      --build-arg INSTALL_FFMPEG="$ffmpeg" -t "instagram/$name:$TAG" .
  else
    docker build "${NETWORK_ARGS[@]}" "${PROXY_ARGS[@]}" -f infrastructure/docker/Dockerfile \
      --build-context extraca="$EXTRA_CA_DIR" --build-arg PROJECT="$project" --build-arg APP_DLL="$dll" \
      --build-arg INSTALL_FFMPEG="$ffmpeg" -t "instagram/$name:$TAG" .
  fi
done

# Blazor WebAssembly front end, served by nginx.
if [[ -z "$ONLY" || ",$ONLY," == *",web,"* ]]; then
  echo "==> web"
  if [[ "$MODE" == "--prebuilt" ]]; then
    rm -rf artifacts/publish/web
    dotnet publish src/Web/Instagram.Web/Instagram.Web.csproj -c Release -o artifacts/publish/web -v quiet -nologo
    docker build -q -f infrastructure/docker/Dockerfile.web.prebuilt --build-arg PUBLISH_DIR=artifacts/publish/web -t "instagram/web:$TAG" .
  else
    docker build "${NETWORK_ARGS[@]}" "${PROXY_ARGS[@]}" -f infrastructure/docker/Dockerfile.web --build-context extraca="$EXTRA_CA_DIR" -t "instagram/web:$TAG" .
  fi
fi
