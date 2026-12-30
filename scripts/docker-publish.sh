#!/usr/bin/env bash
# Build & (optionally) push a multi-arch narwal2mqtt image to Docker Hub.
#
#   HUB=docker.io/<yourhubuser> TAG=1.0.0 [LATEST=1] ./scripts/docker-publish.sh
#   ./scripts/docker-publish.sh --load        # local amd64-only test build
set -euo pipefail
cd "$(dirname "$0")/.."

HUB="${HUB:?export HUB=docker.io/<yourhubuser> first}"
TAG="${TAG:-$(git describe --tags --always 2>/dev/null || echo dev)}"
BUILDER=narwal2mqtt-buildx

image() { printf '%s/narwal2mqtt:%s' "${HUB%/}" "$1"; }
TAGS=(-t "$(image "$TAG")")
[ "${LATEST:-0}" = "1" ] && TAGS+=(-t "$(image latest)")

# docker-container driver is required for multi-arch manifests
docker buildx inspect "$BUILDER" >/dev/null 2>&1 ||
  docker buildx create --name "$BUILDER" --driver docker-container --bootstrap >/dev/null

MODE="--push"
PLATFORMS="linux/amd64,linux/arm64"
if [ "${1:-}" = "--load" ]; then          # load into local docker (single arch only)
  MODE="--load"; PLATFORMS="linux/amd64"
fi

docker buildx build --builder "$BUILDER" --platform "$PLATFORMS" \
  "${TAGS[@]}" --provenance=false "$MODE" .

echo "OK: ${TAGS[*]}  [$MODE $PLATFORMS]"
