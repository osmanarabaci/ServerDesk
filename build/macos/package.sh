#!/bin/sh
# Builds the macOS (Apple Silicon) release with Velopack: publish, bundle FreeRDP, sign, notarize.
#
#   build/macos/package.sh 0.2.0
#
# Environment (all optional; without them the package is ad-hoc signed and not notarized):
#   SERVERDESK_UPDATE_FEED   GitHub repo the app checks for updates, e.g. https://github.com/owner/ServerDesk-releases
#   SIGN_APP_IDENTITY        "Developer ID Application: Name (TEAMID)" from your Keychain
#   SIGN_INSTALL_IDENTITY    "Developer ID Installer: Name (TEAMID)" from your Keychain
#   NOTARY_PROFILE           keychain profile created once with: xcrun notarytool store-credentials <name>
# Credentials stay in your Keychain; this script only passes their names to vpk.
set -eu
VERSION="${1:?usage: package.sh <version>}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PUBLISH="$ROOT/artifacts/publish/osx-arm64"
OUT="$ROOT/artifacts/releases/osx-arm64"

rm -rf "$PUBLISH"
npm ci --prefix "$ROOT/src/ServerDesk.App/Terminal/web" --silent
dotnet publish "$ROOT/src/ServerDesk.App" -c Release -r osx-arm64 --self-contained \
  -p:Version="$VERSION" ${SERVERDESK_UPDATE_FEED:+-p:UpdateFeed="$SERVERDESK_UPDATE_FEED"} -o "$PUBLISH"
python3 -I "$ROOT/build/macos/bundle_freerdp.py" "$PUBLISH"

set -- pack --packId ServerDesk --packVersion "$VERSION" --packDir "$PUBLISH" --mainExe ServerDesk \
  --packTitle ServerDesk --packAuthors ServerDesk --bundleId com.serverdesk.app --runtime osx-arm64 --channel osx-arm64 \
  --icon "$ROOT/build/icon/ServerDesk.icns" --outputDir "$OUT"
if [ -n "${SIGN_APP_IDENTITY:-}" ]; then
  set -- "$@" --signAppIdentity "$SIGN_APP_IDENTITY" --signEntitlements "$ROOT/build/macos/entitlements.plist"
  [ -n "${SIGN_INSTALL_IDENTITY:-}" ] && set -- "$@" --signInstallIdentity "$SIGN_INSTALL_IDENTITY"
  [ -n "${NOTARY_PROFILE:-}" ] && set -- "$@" --notaryProfile "$NOTARY_PROFILE"
else
  echo "SIGN_APP_IDENTITY not set: ad-hoc signed, not notarized (local testing only)." >&2
fi
cd "$ROOT" && dotnet tool restore >/dev/null && dotnet vpk "$@"
# Installs into ~/Applications without an administrator password (updates then need none either).
"$ROOT/build/macos/per_user_pkg.sh" "$OUT/ServerDesk-osx-arm64-Setup.pkg"
echo "Release files: $OUT"
