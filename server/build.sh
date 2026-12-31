#!/usr/bin/env bash
# Build Kestrel Server as a static Linux binary.
#
# Usage: ./build.sh [amd64|arm64]   (default: amd64)
# Output: ./kestrel-server-<arch>   (copy it to the server as 'kestrel-server')
set -euo pipefail
cd "$(dirname "$0")"

ARCH="${1:-amd64}"
case "$ARCH" in
  amd64|arm64) ;;
  *) echo "usage: $0 [amd64|arm64]" >&2; exit 2 ;;
esac

CGO_ENABLED=0 GOOS=linux GOARCH="$ARCH" go build -trimpath -ldflags="-s -w" \
  -o "kestrel-server-$ARCH" .
echo "Built kestrel-server-$ARCH"
