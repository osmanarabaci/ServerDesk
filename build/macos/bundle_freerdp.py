#!/usr/bin/env python3
"""Copies Homebrew FreeRDP and every library it loads next to libsdfreerdp.dylib in a publish
folder, together with OpenSSL's "legacy" provider module (MD4/RC4 for NTLM; the shim points
OPENSSL_MODULES at it), rewrites their load paths to @loader_path, ad-hoc signs them (vpk re-signs
with the Developer ID) and writes THIRD-PARTY-NOTICES.txt. Fails if anything still points outside
the app, or if the shim's self-test loads anything from outside it at run time.

Usage: bundle_freerdp.py <publish dir>
"""
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

SYSTEM = ("/usr/lib/", "/System/")
CELLAR = re.compile(r"/(?:opt/homebrew|usr/local)/Cellar/([^/]+)/([^/]+)/")


def run(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout


def load_commands(path):
    """(install id, [dependency install names], [rpaths]) of a Mach-O file."""
    deps = [line.strip().split(" (")[0] for line in run("otool", "-L", path).splitlines()[1:]]
    ident = run("otool", "-D", path).splitlines()[1:]
    ident = ident[0].strip() if ident else None
    rpaths = re.findall(r"cmd LC_RPATH\n\s+cmdsize \d+\n\s+path (\S+)", run("otool", "-l", path))
    return ident, [d for d in deps if d != ident], rpaths


def resolve(ref, owner, rpaths):
    """The real file a dependency name refers to, or None for system libraries."""
    if ref.startswith(SYSTEM):
        return None
    if ref.startswith("@loader_path/"):
        return os.path.realpath(os.path.join(os.path.dirname(owner), ref[len("@loader_path/"):]))
    if ref.startswith("@rpath/"):
        for rpath in rpaths:
            base = rpath.replace("@loader_path", os.path.dirname(owner))
            candidate = os.path.join(base, ref[len("@rpath/"):])
            if os.path.exists(candidate):
                return os.path.realpath(candidate)
        raise SystemExit(f"cannot resolve {ref} from {owner}")
    return os.path.realpath(ref)


def main(publish):
    shim = os.path.join(publish, "libsdfreerdp.dylib")
    if not os.path.exists(shim):
        raise SystemExit(f"{shim} missing (build on macOS with Homebrew freerdp)")

    names = {}    # real path -> file name inside the app
    edits = {}    # file in the app -> [(old ref, new ref)]

    def bundle_closure(queue):  # [(original path to read, path inside the app)]
        while queue:
            original, inside = queue.pop()
            _, deps, rpaths = load_commands(original)
            for ref in deps:
                real = resolve(ref, original, rpaths)
                if real is None or real == os.path.realpath(shim):
                    continue
                if real not in names:
                    names[real] = os.path.basename(ref)
                    target = os.path.join(publish, names[real])
                    shutil.copyfile(real, target)
                    os.chmod(target, 0o755)
                    queue.append((real, target))
                edits.setdefault(inside, []).append((ref, "@loader_path/" + names[real]))

    bundle_closure([(shim, shim)])

    # OpenSSL loads providers from the folder fixed at its build (<keg>/lib/ossl-modules).
    libcrypto = next((real for real in names if os.path.basename(real).startswith("libcrypto.")), None)
    if libcrypto is None:
        raise SystemExit("libcrypto not among FreeRDP's libraries")
    legacy_real = os.path.join(os.path.dirname(libcrypto), "ossl-modules", "legacy.dylib")
    if not os.path.exists(legacy_real):
        raise SystemExit(f"{legacy_real} missing")
    legacy = os.path.join(publish, "legacy.dylib")
    shutil.copyfile(legacy_real, legacy)
    os.chmod(legacy, 0o755)
    names[os.path.realpath(legacy_real)] = "legacy.dylib"
    bundle_closure([(legacy_real, legacy)])

    for inside in [shim] + [os.path.join(publish, n) for n in names.values()]:
        args = []
        for old, new in edits.get(inside, []):
            args += ["-change", old, new]
        if inside not in (shim, legacy):  # the provider is a loadable bundle, it has no install name
            args += ["-id", "@rpath/" + os.path.basename(inside)]
        _, _, rpaths = load_commands(inside)
        for rpath in rpaths:
            if rpath.startswith(("/opt/homebrew", "/usr/local")):
                args += ["-delete_rpath", rpath]
        if args:
            run("install_name_tool", *args, inside)
        run("codesign", "--force", "--sign", "-", inside)  # rewritten files must be re-signed to load on arm64

    # Nothing may still point at Homebrew.
    for inside in [shim] + [os.path.join(publish, n) for n in names.values()]:
        ident, deps, rpaths = load_commands(inside)
        outside = [d for d in deps + rpaths if d.startswith(("/opt/", "/usr/local"))]
        if outside:
            raise SystemExit(f"{inside} still loads {outside}")

    check_at_run_time(shim)
    write_notices(publish, names)
    print(f"Bundled {len(names)} libraries into {publish}")


def check_at_run_time(shim):
    """Loads the shim, runs its MD4/RC4 self-test and fails if any image came from outside the app.
    Catches what otool cannot: libraries and providers loaded on demand."""
    checker_source = os.path.join(os.path.dirname(os.path.abspath(__file__)), "check_bundle.c")
    work = tempfile.mkdtemp()
    try:
        checker = os.path.join(work, "check_bundle")
        run("clang", "-O1", "-o", checker, checker_source)
        result = subprocess.run([checker, shim], capture_output=True, text=True)
        if result.returncode != 0:
            raise SystemExit(f"run-time check failed:\n{result.stdout}{result.stderr}")
        print(result.stdout.strip())
    finally:
        shutil.rmtree(work, ignore_errors=True)


def write_notices(publish, names):
    formulae = {}
    for real in names:
        match = CELLAR.search(real)
        if match:
            formulae[match.group(1)] = match.group(2)
    info = json.loads(run("brew", "info", "--json=v2", *sorted(formulae)))["formulae"]
    lines = [
        "ServerDesk includes the following third-party libraries (macOS build, from Homebrew).",
        "Each is distributed under its own license. GPL/LGPL components: the corresponding source",
        "code is available from the upstream projects below and, on request, from the ServerDesk",
        "maintainers for at least three years from this release.",
        "",
    ]
    for f in sorted(info, key=lambda x: x["name"]):
        version = formulae.get(f["name"]) or f["versions"]["stable"]
        source = (f.get("urls") or {}).get("stable", {}).get("url", "")
        lines += [f"{f['name']} {version}", f"  License: {f.get('license') or 'see upstream'}",
                  f"  Homepage: {f.get('homepage', '')}", f"  Source: {source}", ""]
    with open(os.path.join(publish, "THIRD-PARTY-NOTICES.txt"), "w", encoding="utf-8") as out:
        out.write("\n".join(lines))


if __name__ == "__main__":
    main(sys.argv[1])
