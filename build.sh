#!/usr/bin/env bash
# Builds the self-contained linux-x64 package and the release tarball for wasla.
# Needs the .NET 8 SDK. No root, no extra system packages.
set -euo pipefail

VERSION="${VERSION:-0.5.0}"
ROOT="$(cd "$(dirname "$0")" && pwd)"
OUT="$ROOT/publish/linux-x64"
TARBALL="$ROOT/publish/wasla-${VERSION}-linux-x64.tar.gz"

echo "== restoring and publishing wasla $VERSION for linux-x64"
dotnet publish "$ROOT/src/BridgeKit/BridgeKit.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:Version="$VERSION" \
  -p:InformationalVersion="$VERSION" \
  -o "$OUT"

chmod +x "$OUT/wasla"

# Bridge Kit 0.4.x updaters look for a file called BridgeKit in the tarball, then restart it after
# swapping the folder. The shim hands that restart to the real binary next to it, so pressing
# Update in 0.4.6 lands on wasla instead of failing with "no BridgeKit executable".
cat > "$OUT/BridgeKit" <<'SHIM'
#!/bin/sh
# Started by a Bridge Kit updater that expects a binary with this name.
exec "$(dirname "$0")/wasla" "$@"
SHIM
chmod 755 "$OUT/BridgeKit"

echo "== packaging"
# The tarball holds one top-level bridgekit/ folder, so a plain `tar -xzf` gives a single
# directory instead of 200+ loose files in the current one.
STAGE="$ROOT/publish/stage"
rm -rf "$STAGE"
mkdir -p "$STAGE/wasla"
cp -a "$OUT/." "$STAGE/wasla/"
rm -f "$TARBALL"
tar -czf "$TARBALL" -C "$STAGE" wasla
rm -rf "$STAGE"
sha256sum "$TARBALL" | tee "$TARBALL.sha256"

echo
echo "Package:  $TARBALL"
echo "Unpack:   tar -xzf $TARBALL   (gives ./wasla/)"
echo "Run it:   ./wasla/wasla"
echo "Attach the .tar.gz to a GitHub release tagged v$VERSION so the Update button can find it."

