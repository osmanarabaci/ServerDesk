# Terminal Spike (F0)

Goal: prove that xterm.js inside Avalonia `NativeWebView`, fed by SSH.NET, is good enough
for ServerDesk's in-app terminal (vim, nano, htop, colors, Unicode, resize, clipboard, throughput).

Not part of `ServerDesk.slnx`; CI does not build it.

```
SSH.NET ShellStream ──bytes──► base64 ─InvokeScript─► xterm.js (sd.write)
      ▲                                                   │
      └── Write / ChangeWindowSize ◄─ invokeCSharpAction ─┘  (data, resize, copy, paste)
```

## Setup

```bash
# 1. Test key (gitignored) and SSH server on 127.0.0.1:2222
ssh-keygen -q -t ed25519 -N "" -C serverdesk-spike -f spikes/TerminalSpike/docker/.keys/id_ed25519
docker compose -f spikes/TerminalSpike/docker/compose.yaml up -d --build

# 2. Pinned xterm.js assets (install scripts disabled via .npmrc)
npm ci --prefix spikes/TerminalSpike/web

# 3. Run
dotnet run --project spikes/TerminalSpike
```

Other targets: `dotnet run --project spikes/TerminalSpike -- <host> <port> <user> <keyPath>`.

## Results

macOS 27.0.1 arm64, Avalonia 12.1.4, Avalonia.Controls.WebView 12.1.1 (WKWebView),
xterm.js 6.0.0 (WebGL renderer), SSH.NET 2026.0.0, Debian bookworm OpenSSH. 2026-10-31:

| Check | macOS | Windows |
|---|---|---|
| vim (alternate screen), nano | ✅ | not run |
| htop, live resize | ✅ | not run |
| 256 colors, truecolor | ✅ | not run |
| Unicode: Turkish, emoji, CJK width | ✅ | not run |
| Ctrl+C | ✅ | not run |
| Copy/paste via host clipboard | ✅ | not run |
| `seq 1 100000`, `yes \| head -c 50M` without UI freeze | ✅ | not run |

Decision: the xterm.js + NativeWebView approach is accepted for macOS. Windows (WebView2)
must pass the same table before F0 is closed.

## Known spike shortcuts

- Any host key is trusted; the fingerprint is only shown in the status bar.
- No reconnect, no multiple tabs, no settings.
