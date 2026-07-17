#!/usr/bin/env bash
# Builds beacon-widget.exe inside a .NET 8 SDK container -- no local .NET
# SDK required to build, and the produced exe is self-contained win-x64
# (no local .NET runtime required to run it either). See docs/install.md
# "Widget side" for the full story.
#
# Usage: ./build-widget.sh
# Output: windows/beacon-widget/publish/beacon-widget.exe (+ its bundled
#         runtime files alongside it)
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WIDGET_DIR="$REPO_ROOT/windows/beacon-widget"
OUT_DIR="$WIDGET_DIR/publish"
IMAGE_TAG="beacon-widget-build:latest"

if ! command -v docker >/dev/null 2>&1; then
  echo "error: docker not found on PATH. Install Docker Desktop (with WSL integration enabled for this distro) and retry." >&2
  exit 1
fi

echo "==> Building container image (dotnet publish -c Release -r win-x64 --self-contained true -p:EnableWindowsTargeting=true)"
docker build -f "$WIDGET_DIR/Dockerfile" -t "$IMAGE_TAG" "$WIDGET_DIR"

echo "==> Extracting published artifact"
CID="$(docker create "$IMAGE_TAG")"
trap 'docker rm "$CID" >/dev/null 2>&1 || true' EXIT

rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"
docker cp "$CID:/out/." "$OUT_DIR/"

echo "==> Done: $OUT_DIR/beacon-widget.exe"
