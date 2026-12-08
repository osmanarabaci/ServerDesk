#!/bin/sh
# Prints the Markdown text of a GitHub release: icon, download buttons, what's new, a screenshot
# and install steps (English and Turkish).
#
#   build/release-notes.sh 0.1.3 [commit] > notes.md
#
# "What's new" lists the commit subjects since the source commit of the previous published
# release, read from that release's text ("source <sha>"), that change the app (src/). Phase prefixes (F5: …) are dropped,
# and so are CI and test-only commits.
set -eu
VERSION="${1:?usage: release-notes.sh <version> [commit]}"
RELEASES_REPO="osmanarabaci/ServerDesk-releases"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SHA="$(git -C "$ROOT" rev-parse --short "${2:-HEAD}")"
DOWNLOAD="https://github.com/$RELEASES_REPO/releases/download/v$VERSION"
IMAGES="https://raw.githubusercontent.com/$RELEASES_REPO/main/docs/images"

previous_tag="$(gh release list -R "$RELEASES_REPO" --exclude-drafts --limit 20 --json tagName --jq '.[].tagName' \
  | grep -vx "v$VERSION" | head -1 || true)"
previous_sha=""
if [ -n "$previous_tag" ]; then
  previous_sha="$(gh release view "$previous_tag" -R "$RELEASES_REPO" --json body --jq .body \
    | sed -n 's/.*source `\{0,1\}\([0-9a-f]\{7,40\}\).*/\1/p' | head -1)"
fi

changes=""
if [ -n "$previous_sha" ] && git -C "$ROOT" merge-base --is-ancestor "$previous_sha" "$SHA" 2>/dev/null; then
  changes="$(git -C "$ROOT" log --no-merges --reverse --format=%s "$previous_sha..$SHA" -- src \
    | sed -E 's/^F[0-9]+[a-z]?: //' \
    | grep -viE '(^|[^A-Za-z])(CI|tests?)([^A-Za-z]|$)' \
    | sed 's/^/- /' || true)"
fi
if [ -z "$changes" ]; then
  if [ -n "$previous_tag" ]; then changes="- Maintenance and build fixes."; else changes="- First release of ServerDesk."; fi
fi
since=""
[ -n "$previous_tag" ] && since=" since ${previous_tag#v}"

sed -e "s|@VERSION@|$VERSION|g" -e "s|@SHA@|$SHA|g" -e "s|@DOWNLOAD@|$DOWNLOAD|g" \
    -e "s|@IMAGES@|$IMAGES|g" -e "s|@SINCE@|$since|g" <<'NOTES_EOF' | CHANGES="$changes" awk '$0 == "@CHANGES@" { print ENVIRON["CHANGES"]; next } { print }'
<div align="center">

<img src="@IMAGES@/icon.png" width="96" height="96" alt="ServerDesk icon">

**One desk for every server you run.**<br>
<sub>Yönettiğin tüm sunucular için tek masa.</sub>

[![Download for macOS](https://img.shields.io/badge/macOS-Apple%20Silicon-1D1D1F?style=for-the-badge&logo=apple&logoColor=white)](@DOWNLOAD@/ServerDesk-osx-arm64-Setup.pkg)
&nbsp;
[![Download for Windows](https://img.shields.io/badge/Windows-x64-0078D4?style=for-the-badge&logo=windows&logoColor=white)](@DOWNLOAD@/ServerDesk-win-x64-Setup.exe)

</div>

## What's new@SINCE@ · Yenilikler

@CHANGES@

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="@IMAGES@/servers-dark.png">
  <img src="@IMAGES@/servers-light.png" alt="ServerDesk server inventory with health readings" width="900">
</picture>

## Install · Kurulum

| Platform | Installer · Kurulum | Portable · Taşınabilir |
|---|---|---|
| macOS (Apple Silicon) | [`ServerDesk-osx-arm64-Setup.pkg`](@DOWNLOAD@/ServerDesk-osx-arm64-Setup.pkg) | [`.zip`](@DOWNLOAD@/ServerDesk-osx-arm64-Portable.zip) |
| Windows 10/11 (x64) | [`ServerDesk-win-x64-Setup.exe`](@DOWNLOAD@/ServerDesk-win-x64-Setup.exe) | [`.zip`](@DOWNLOAD@/ServerDesk-win-x64-Portable.zip) |

Already installed? ServerDesk updates itself from this page. · Zaten kurulu mu? ServerDesk kendini bu sayfadan günceller.

> [!IMPORTANT]
> The installers are not code-signed yet. On macOS, open the `.pkg` once and choose **Done** (not *Move to Trash*), then click **Open Anyway** in **System Settings → Privacy & Security**. On Windows, choose **More info → Run anyway** in SmartScreen.
>
> Paketler henüz kod imzalı değil. macOS'te `.pkg`'yi bir kez aç ve **Bitti**'yi seç (*Çöp Sepetine Taşı*'yı değil), ardından **Sistem Ayarları → Gizlilik ve Güvenlik**'te **Yine de Aç**'a bas. Windows'ta SmartScreen'de **Ek bilgi → Yine de çalıştır**'ı seç.

<sub>ServerDesk @VERSION@ · source `@SHA@` · [All releases](https://github.com/osmanarabaci/ServerDesk-releases/releases) · [Türkçe tanıtım](https://github.com/osmanarabaci/ServerDesk-releases/blob/main/README.tr.md)</sub>
NOTES_EOF
