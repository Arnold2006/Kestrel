#!/usr/bin/env bash
# Build Kestral Server as a static Linux binary.
#
# Usage: ./build.sh [amd64|arm64]   (default: amd64)
# Output: ./kestral-server-<arch>   (copy it to the server as 'kestral-server')
set -euo pipefail
cd "$(dirname "$0")"

ARCH="${1:-amd64}"
case "$ARCH" in
  amd64|arm64) ;;
  *) echo "usage: $0 [amd64|arm64]" >&2; exit 2 ;;
esac

CGO_ENABLED=0 GOOS=linux GOARCH="$ARCH" go build -trimpath -ldflags="-s -w" \
  -o "kestral-server-$ARCH" .
echo "Built kestral-server-$ARCH"
