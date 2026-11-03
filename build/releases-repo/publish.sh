#!/bin/sh
# Publishes the front page of the public releases repo: the READMEs in this folder, LICENSE and
# the screenshots from docs/images. The source repo is private, so the releases repo carries its
# own copies of the images.
#
#   build/releases-repo/publish.sh          # commit and push the changes
#   build/releases-repo/publish.sh --dry-run  # show what would change, push nothing
#
# Needs gh signed in with push access to the releases repo. The token stays with gh.
set -eu
RELEASES_REPO="osmanarabaci/ServerDesk-releases"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
DRY_RUN=false
[ "${1:-}" = "--dry-run" ] && DRY_RUN=true

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
gh repo clone "$RELEASES_REPO" "$WORK/repo" -- --quiet --depth 1

cp "$ROOT/build/releases-repo/README.md" "$ROOT/build/releases-repo/README.tr.md" "$ROOT/LICENSE" "$WORK/repo/"
mkdir -p "$WORK/repo/docs/images"
cp "$ROOT"/docs/images/*.png "$WORK/repo/docs/images/"

cd "$WORK/repo"
git add -A
if git diff --cached --quiet; then
  echo "releases-repo: already up to date"
  exit 0
fi
git diff --cached --stat
if $DRY_RUN; then
  echo "releases-repo: dry run, nothing pushed"
  exit 0
fi
git commit --quiet -m "Update the front page from ServerDesk $(git -C "$ROOT" rev-parse --short HEAD)"
git push --quiet
echo "releases-repo: pushed to https://github.com/$RELEASES_REPO"
