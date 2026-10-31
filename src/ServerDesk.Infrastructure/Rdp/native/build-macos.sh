#!/bin/sh
# Builds libsdfreerdp.dylib against Homebrew FreeRDP 3 for development; release builds ship their own FreeRDP (F5).
set -eu
OUT="${1:-.}"
FREERDP="$(brew --prefix freerdp)"
mkdir -p "$OUT"
clang -std=c11 -O2 -Wall -Wextra -Werror -fPIC -dynamiclib -fvisibility=hidden \
  -isystem "$FREERDP/include/freerdp3" -isystem "$FREERDP/include/winpr3" \
  -L"$FREERDP/lib" -lfreerdp3 -lfreerdp-client3 -lwinpr3 \
  -Wl,-rpath,"$FREERDP/lib" -install_name @rpath/libsdfreerdp.dylib \
  -o "$OUT/libsdfreerdp.dylib" "$(dirname "$0")/sdfreerdp.c"
