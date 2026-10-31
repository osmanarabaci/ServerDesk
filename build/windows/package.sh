#!/bin/sh
# Builds the Windows (x64) release on macOS with Velopack: publish win-x64, add FreeRDP from CI,
# pack Setup.exe + update files. Unsigned for now (SmartScreen warns on first install).
#
#   build/windows/package.sh 0.2.0
#
# FreeRDP comes from the CI artifact "freerdp-win-x64" (job "FreeRDP (Windows)"):
#   FREERDP_WIN_DIR=<unzipped artifact folder>   or   gh (GitHub CLI, signed in) to download it from this commit's CI run.
# SERVERDESK_UPDATE_FEED (optional): GitHub repo the app checks for updates.
set -eu
VERSION="${1:?usage: package.sh <version>}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PUBLISH="$ROOT/artifacts/publish/win-x64"
OUT="$ROOT/artifacts/releases/win-x64"
if [ -n "${FREERDP_WIN_DIR:-}" ]; then
  FREERDP="$FREERDP_WIN_DIR"
else
  # Always this commit's build: a folder left from an earlier release would ship an old shim.
  command -v gh >/dev/null || { echo "Set FREERDP_WIN_DIR to the unzipped freerdp-win-x64 artifact, or install and sign in to gh." >&2; exit 1; }
  SHA=$(git -C "$ROOT" rev-parse HEAD)
  FREERDP="$ROOT/artifacts/freerdp-win-x64-$SHA"
  # The green CI run of this commit, so the FreeRDP build matches the source being released.
  RUN=$(gh run list --workflow ci.yml --commit "$SHA" --status success --limit 1 --json databaseId --jq '.[0].databaseId')
  [ -n "$RUN" ] || { echo "No successful CI run for this commit; push it and wait for CI." >&2; exit 1; }
  rm -rf "$FREERDP" && gh run download "$RUN" --name freerdp-win-x64 --dir "$FREERDP"
fi
for required in sdfreerdp.dll freerdp3.dll legacy.dll vcruntime140.dll; do
  [ -f "$FREERDP/$required" ] || { echo "$required missing in $FREERDP (an artifact from before the fix?)" >&2; exit 1; }
done

rm -rf "$PUBLISH"
npm ci --prefix "$ROOT/src/ServerDesk.App/Terminal/web" --silent
dotnet publish "$ROOT/src/ServerDesk.App" -c Release -r win-x64 --self-contained \
  -p:Version="$VERSION" ${SERVERDESK_UPDATE_FEED:+-p:UpdateFeed="$SERVERDESK_UPDATE_FEED"} -o "$PUBLISH"
cp "$FREERDP"/*.dll "$PUBLISH"/
{
  echo "ServerDesk includes the following third-party libraries (Windows build, from vcpkg)."
  echo "Each is distributed under its own license, reproduced below."
  for license in "$FREERDP"/licenses/*.txt; do
    echo; echo "==== $(basename "$license" .txt) ===="; cat "$license"
  done
} > "$PUBLISH/THIRD-PARTY-NOTICES.txt"

cd "$ROOT" && dotnet tool restore >/dev/null
dotnet vpk "[win]" pack --packId ServerDesk --packVersion "$VERSION" --packDir "$PUBLISH" --mainExe ServerDesk.exe \
  --packTitle ServerDesk --packAuthors ServerDesk --runtime win-x64 --channel win-x64 --icon "$ROOT/build/icon/ServerDesk.ico" --outputDir "$OUT"
echo "Release files: $OUT"
