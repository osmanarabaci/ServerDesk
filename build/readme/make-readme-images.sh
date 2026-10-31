#!/bin/sh
# Regenerates the README screenshots in docs/images (light and dark) from made-up data
# (tests/ServerDesk.App.Tests/ReadmeShowcase.cs). No local containers, contexts or hosts are used.
set -eu
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
OUT="$ROOT/docs/images"
mkdir -p "$OUT"
SERVERDESK_README_OUT="$OUT" dotnet test --project "$ROOT/tests/ServerDesk.App.Tests" -- --filter-class "*ReadmeShowcase"
cp "$ROOT/build/icon/ServerDesk-1024.png" "$OUT/icon.png"
sips -z 256 256 "$OUT/icon.png" >/dev/null
ls "$OUT"
