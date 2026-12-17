#!/usr/bin/env bash
# Builds the self-contained linux-x64 package and the release tarball.
# Needs the .NET 8 SDK. No root, no extra system packages.
set -euo pipefail

VERSION="${VERSION:-0.4.0}"
ROOT="$(cd "$(dirname "$0")" && pwd)"
OUT="$ROOT/publish/linux-x64"
TARBALL="$ROOT/publish/bridgekit-${VERSION}-linux-x64.tar.gz"

echo "== restoring and publishing BridgeKit $VERSION for linux-x64"
dotnet publish "$ROOT/src/BridgeKit/BridgeKit.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:Version="$VERSION" \
  -p:InformationalVersion="$VERSION" \
  -o "$OUT"

chmod +x "$OUT/BridgeKit"

echo "== packaging"
# The tarball holds one top-level bridgekit/ folder, so a plain `tar -xzf` gives a single
# directory instead of 200+ loose files in the current one.
STAGE="$ROOT/publish/stage"
rm -rf "$STAGE"
mkdir -p "$STAGE/bridgekit"
cp -a "$OUT/." "$STAGE/bridgekit/"
rm -f "$TARBALL"
tar -czf "$TARBALL" -C "$STAGE" bridgekit
rm -rf "$STAGE"
sha256sum "$TARBALL" | tee "$TARBALL.sha256"

echo
echo "Package:  $TARBALL"
echo "Unpack:   tar -xzf $TARBALL   (gives ./bridgekit/)"
echo "Run it:   ./bridgekit/BridgeKit"
echo "Attach the .tar.gz to a GitHub release tagged v$VERSION so the Update button can find it."
