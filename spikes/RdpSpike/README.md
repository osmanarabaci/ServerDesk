# RDP Spike (F0)

Goal: decide how ServerDesk shows RDP sessions inside the app on macOS and Windows, by running
two engines behind the same Avalonia framebuffer view and comparing them against a real server.

Not part of `ServerDesk.slnx`; CI does not build it.

```
                    ┌─ IronRdpEngine ── Devolutions.IronRdp (Rust, NuGet) ── RGBA
RdpView (Avalonia) ─┤
 WriteableBitmap    └─ FreeRdpEngine ── P/Invoke ── native/sdfreerdp.c ── FreeRDP 3 (GDI) ── BGRA
```

- `IRdpEngine`: connect, copy dirty regions, keyboard (set-1 scancodes + extended flag), mouse,
  wheel, clipboard (text and files).
- `RdpView`: merges dirty regions, copies them into a `WriteableBitmap` once per UI dispatch,
  maps pointer positions to desktop pixels (Retina-aware).
- `KeyMap`: physical keys → scancodes, including extended keys, AltGr and the ISO `<>` key, so the
  server's keyboard layout (Turkish Q) decides the characters.

## Setup (macOS)

```bash
brew install freerdp            # spike only; the product needs its own FreeRDP build
dotnet run --project spikes/RdpSpike
```

The FreeRDP shim is compiled by `native/build-macos.sh` as part of the build (clang, no cmake).
Enter host, user and password in the window; the password is cleared from the form and from the
FreeRDP settings right after authentication and is never written to disk or logs.

## Results

Target: Windows server on the LAN (10.0.0.244), NLA on, self-signed certificate. Client: macOS
27.0.1 arm64, Retina, desktop requested at 2560×1584. 2026-10-31.

| Check | IronRDP 2026.10.29 | FreeRDP 3.32.2 (Homebrew) |
|---|---|---|
| TLS + NLA/CredSSP | ✅ | ✅ (≈1.0–1.6 s to connect) |
| Image, Retina sharpness | ✅ | ✅ |
| Mouse, wheel | ✅ | ✅ |
| Keyboard incl. Turkish Q, AltGr | ✅ | ✅ |
| General smoothness | ✅ "gayet iyi" | ✅ no issues |
| Text clipboard ↔ | ❌ no macOS backend (upstream ships Windows/Linux only; .NET bindings only expose `WinCliprdr`) | ✅ both ways |
| File copy/paste ↔ | ❌ same reason | ✅ both ways (folders, Turkish names) |
| Certificate verification hook | ❌ `Connection.Connect` accepts any certificate; we would fork the connect sequence | ✅ `VerifyCertificateEx` / `VerifyChangedCertificateEx` |
| Native dependency | single NuGet package, prebuilt for win/mac/linux | we build and sign FreeRDP + its deps (openssl, ffmpeg…) per platform |
| Integration effort | C# API, no native code | ~1000-line C shim (half of it clipboard) |

Performance caveat: the Homebrew FreeRDP build has `WITH_VERBOSE_WINPR_ASSERT=ON` and no NEON path
for the NSC codec, so a product build should be at least as fast as what we saw.

### Decision (2026-10-31): FreeRDP

FreeRDP passes every check, including the clipboard features IronRDP cannot provide on macOS
today, and exposes the certificate hooks the product needs. The accepted cost is owning a native
build: FreeRDP and its dependencies per platform, signed and notarized on macOS (F5).

IronRDP stays the fallback: far cheaper to ship, but it blocks clipboard on macOS until a macOS
cliprdr backend exists upstream or we write one in Rust.

Open before F0 closes: run the same table on a Windows client.

## Known spike shortcuts

- **Server certificates are not verified.** IronRDP: upstream `Connection.Connect` accepts any
  certificate. FreeRDP: the shim accepts the certificate for the session and only records its
  fingerprint. The product must verify against the system trust store plus a known-hosts store,
  show the fingerprint for unknown certificates before credentials are sent, and reject changed
  certificates by default.
- Files copied on the server are downloaded eagerly on copy (Finder pastes cannot be
  intercepted). The product should defer the transfer with macOS file promises
  (`NSFilePromiseProvider`), add cancel and size limits.
- Downloaded clipboard files live under `~/Library/Application Support/ServerDesk/rdp-clipboard/`
  and are deleted when the session ends.
- Remote file names are treated as untrusted: `..`, absolute paths, drive letters and `/` inside a
  component are rejected (checked with a 10-case harness against `sd_download_path`).
- No dynamic resolution, no reconnect, no audio, no drive redirection, Windows client not run.
