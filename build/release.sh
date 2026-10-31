#!/bin/sh
# Builds both installers and uploads them as a draft GitHub release; publish it on GitHub after a look.
#
#   build/release.sh 0.1.0
#
# Needs gh (GitHub CLI) signed in with access to both repos. The token stays with gh.
# Checks first: clean tree on main, pushed, CI green for this commit, version not released yet.
# RELEASE_NOTES (optional): a Markdown file for the release text; otherwise a short default.
set -eu
VERSION="${1:?usage: release.sh <version>}"
SOURCE_REPO="osmanarabaci/ServerDesk"
RELEASES_REPO="osmanarabaci/ServerDesk-releases"
FEED="https://github.com/$RELEASES_REPO"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CHANNELS="osx-arm64 win-x64"

fail() { echo "release: $*" >&2; exit 1; }

echo "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$' || fail "'$VERSION' is not a version like 0.1.0"
command -v gh >/dev/null || fail "gh not found (brew install gh, then gh auth login)"
gh auth status >/dev/null 2>&1 || fail "gh is not signed in (gh auth login)"

cd "$ROOT"
[ -z "$(git status --porcelain)" ] || fail "uncommitted changes"
[ "$(git rev-parse --abbrev-ref HEAD)" = main ] || fail "not on main"
SHA=$(git rev-parse HEAD)
[ "$(gh api "repos/$SOURCE_REPO/commits/main" --jq .sha)" = "$SHA" ] || fail "HEAD is not the pushed main; push first"
[ -n "$(gh run list -R "$SOURCE_REPO" --workflow ci.yml --commit "$SHA" --status success --limit 1 --json databaseId --jq '.[0].databaseId')" ] \
  || fail "no green CI run for $SHA yet"
gh repo view "$RELEASES_REPO" >/dev/null 2>&1 || fail "$RELEASES_REPO not found; create it (public, with a README)"
if gh release view "v$VERSION" -R "$RELEASES_REPO" >/dev/null 2>&1; then fail "v$VERSION already exists in $RELEASES_REPO"; fi

# The previous release of each channel lets Velopack build delta updates; the first release has none.
for channel in $CHANNELS; do
  rm -rf "artifacts/releases/$channel"
  dotnet tool restore >/dev/null
  dotnet vpk download github --repoUrl "$FEED" --channel "$channel" -o "artifacts/releases/$channel"
done

export SERVERDESK_UPDATE_FEED="$FEED"
build/macos/package.sh "$VERSION"
build/windows/package.sh "$VERSION"

# This version's files (Velopack lists them per channel) plus each channel's update feed, cut down to
# this version: every GitHub release carries only its own packages, as `vpk upload github` does.
FEEDS="artifacts/releases/feeds"
rm -rf "$FEEDS" && mkdir -p "$FEEDS"
set --
for channel in $CHANNELS; do
  dir="artifacts/releases/$channel"
  for file in $(python3 -I -c 'import json,sys; print("\n".join(a["RelativeFileName"] for a in json.load(open(sys.argv[1]))))' "$dir/assets.$channel.json"); do
    set -- "$@" "$dir/$file"
  done
  python3 -I -c 'import json,sys
feed = json.load(open(sys.argv[1], encoding="utf-8-sig"))
feed["Assets"] = [a for a in feed["Assets"] if a["Version"] == sys.argv[3]]
assert feed["Assets"], "no assets for this version"
json.dump(feed, open(sys.argv[2], "w"))' "$dir/releases.$channel.json" "$FEEDS/releases.$channel.json" "$VERSION"
  set -- "$@" "$FEEDS/releases.$channel.json"
done

NOTES="${RELEASE_NOTES:-}"
if [ -z "$NOTES" ]; then
  NOTES="$(mktemp)"
  trap 'rm -f "$NOTES"' EXIT
  cat > "$NOTES" <<NOTES_EOF
ServerDesk $VERSION (source $(git rev-parse --short HEAD)).

| Platform | Installer |
|---|---|
| macOS (Apple Silicon) | \`ServerDesk-osx-arm64-Setup.pkg\` |
| Windows 10/11 (x64) | \`ServerDesk-win-x64-Setup.exe\` |

The installers are not code-signed yet. On macOS, open the `.pkg` once and choose **Done**, then click **Open Anyway** in System Settings → Privacy & Security. On Windows, choose **More info → Run anyway** in SmartScreen. Installed apps update themselves from this page.
NOTES_EOF
fi

gh release create "v$VERSION" -R "$RELEASES_REPO" --draft --title "ServerDesk $VERSION" --notes-file "$NOTES" "$@"
echo "Draft release v$VERSION created in $RELEASES_REPO; review and publish it on GitHub."
