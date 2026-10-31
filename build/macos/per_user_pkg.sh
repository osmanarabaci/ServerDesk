#!/bin/sh
# Makes the Velopack .pkg install into the user's ~/Applications without an administrator password,
# so updates (which replace the bundle where it is) never ask for one either. vpk has no option for
# the install domain, so the flat package is expanded, edited and flattened again; a signed package is
# signed and notarized again afterwards (SIGN_INSTALL_IDENTITY, NOTARY_PROFILE as in package.sh).
#
#   build/macos/per_user_pkg.sh <path to ServerDesk-osx-arm64-Setup.pkg>
set -eu
PKG="${1:?usage: per_user_pkg.sh <pkg>}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

pkgutil --expand "$PKG" "$WORK/pkg"
python3 -I - "$WORK/pkg" <<'PY'
import glob, re, sys
root = sys.argv[1]

def edit(path, pattern, replacement):
    text = open(path, encoding="utf-8").read()
    new, count = re.subn(pattern, replacement, text)
    if count != 1:
        raise SystemExit(f"{path}: expected one match for {pattern!r}, found {count}")
    open(path, "w", encoding="utf-8").write(new)

# Only "Install for me"; the install-location /Applications then means ~/Applications.
edit(f"{root}/Distribution", r'<domains [^>]*/>',
     '<domains enable_anywhere="false" enable_currentUserHome="true" enable_localSystem="false"/>')
[component] = glob.glob(f"{root}/*.pkg")
edit(f"{component}/PackageInfo", r'auth="root"', 'auth="none"')

# Velopack's postinstall runs its steps as the user through sudo, which needs root; here it already is the user.
script = f"{component}/Scripts/postinstall"
text = open(script, encoding="utf-8").read()
if text.count('sudo -u "$USER" ') != 2:
    raise SystemExit("postinstall changed upstream; check the per-user edit")
text = text.replace("#!/bin/sh\n", '#!/bin/sh\nif [ "$(id -u)" = 0 ]; then AS_USER="sudo -u $USER"; else AS_USER=""; fi\n', 1)
text = text.replace('sudo -u "$USER" ', "$AS_USER ")
text = text.replace('open "$2/ServerDesk.app/"', 'open "$([ -d "$2/ServerDesk.app" ] && echo "$2" || echo "$HOME/Applications")/ServerDesk.app/"')
open(script, "w", encoding="utf-8").write(text)
PY

rm -f "$PKG"
pkgutil --flatten "$WORK/pkg" "$PKG"

if [ -n "${SIGN_INSTALL_IDENTITY:-}" ]; then
  productsign --sign "$SIGN_INSTALL_IDENTITY" "$PKG" "$WORK/signed.pkg"
  mv "$WORK/signed.pkg" "$PKG"
  if [ -n "${NOTARY_PROFILE:-}" ]; then
    xcrun notarytool submit "$PKG" --keychain-profile "$NOTARY_PROFILE" --wait
    xcrun stapler staple "$PKG"
  fi
fi
echo "Per-user installer: $PKG"
