<div align="center">

<img src="docs/images/icon.png" width="128" height="128" alt="ServerDesk icon">

# ServerDesk

**One desk for every server you run.**<br>
SSH, RDP, SFTP, databases, Docker and Kubernetes in one native app for macOS and Windows, with your secrets in an encrypted vault and guard rails on Production.

[![CI](https://github.com/osmanarabaci/ServerDesk/actions/workflows/ci.yml/badge.svg)](https://github.com/osmanarabaci/ServerDesk/actions/workflows/ci.yml)
![Platforms](https://img.shields.io/badge/platforms-macOS%20%C2%B7%20Windows-0A84FF)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Avalonia 12](https://img.shields.io/badge/Avalonia-12-8B44AC)
[![License: MIT](https://img.shields.io/badge/license-MIT-34C759)](LICENSE)

[**Download**](https://github.com/osmanarabaci/ServerDesk-releases/releases/latest) · [Features](#features) · [Security](#security) · [Build from source](#build-from-source) · [Türkçe](README.tr.md)

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/servers-dark.png">
  <img src="docs/images/servers-light.png" alt="ServerDesk server inventory with health readings" width="900">
</picture>

</div>

## Features

| | |
|---|---|
| **Inventory** | Hundreds of servers in groups, with tags, favorites, environments (Production, Staging, Development, Test) and instant search. |
| **Terminal** | SSH sessions in tabs with a full xterm terminal. Save open tabs as a workspace and restore them later. |
| **Remote Desktop** | RDP sessions built in, through bundled FreeRDP. |
| **SFTP** | Two-pane file transfer with drag and drop. Every transfer is checked with SHA-256 and size, and conflicts are asked about. |
| **Command Center** | Run saved and templated commands, keep a history, and catch critical commands before they run. |
| **Health** | Agentless CPU, RAM and disk readings over SSH (Linux) and WinRM (Windows), scanned every 5 minutes and kept for 24 hours. |
| **Databases** | SQL Server, PostgreSQL and MySQL, connected directly or through an SSH tunnel. Read-only by default. |
| **Docker** | Containers on any SSH host: logs, details, start, stop, restart, remove and a shell inside. |
| **Kubernetes** | Contexts from your kubeconfig: pods, logs, rollout restart, scaling and a pod terminal. |

<table>
  <tr>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
        <img src="docs/images/dashboard-light.png" alt="Dashboard listing servers that need attention">
      </picture>
      <p align="center"><b>Dashboard</b>: what needs attention, at a glance</p>
    </td>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/critical-dark.png">
        <img src="docs/images/critical-light.png" alt="Confirmation that asks for the server name before a critical command">
      </picture>
      <p align="center"><b>Guard rails</b>: type the server name to run a critical command on Production</p>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/docker-dark.png">
        <img src="docs/images/docker-light.png" alt="Docker containers on a Production host with logs">
      </picture>
      <p align="center"><b>Docker</b> over SSH, no agent on the host</p>
    </td>
    <td width="50%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/kubernetes-dark.png">
        <img src="docs/images/kubernetes-light.png" alt="Kubernetes pods with status, restarts and logs">
      </picture>
      <p align="center"><b>Kubernetes</b> straight from your kubeconfig</p>
    </td>
  </tr>
</table>

## Security

- **Encrypted vault.** Passwords, SSH keys and passphrases live in one portable file, encrypted with AES-256-GCM under a key derived with Argon2id. The server list only refers to vault entries by id. The format is documented in [docs/vault-format.md](docs/vault-format.md), and the same vault opens on macOS and Windows.
- **Lock any time.** <kbd>⌘L</kbd> / <kbd>Ctrl+L</kbd> locks the vault. Nothing that needs a secret runs in the background while it is locked.
- **Trust on first use.** SSH host keys, RDP certificates and database certificates are shown once and pinned in the vault. A changed key stops the connection and tells you why.
- **Production guard rails.** Critical commands (`rm -rf`, `shutdown`, `systemctl restart`, `DROP`, …) and destructive actions on Production servers, containers and clusters ask you to type the server name first. You can add your own patterns.
- **Read-only by default.** Database sessions start read-only, and changes are rolled back until you turn it off.

> [!NOTE]
> These are warning and error-reduction layers. They do not replace access control on the servers themselves.

## Download

Installers are published on the [Releases page](https://github.com/osmanarabaci/ServerDesk-releases/releases/latest), and the app updates itself from there.

| Platform | Package |
|---|---|
| macOS (Apple Silicon) | `ServerDesk-osx-arm64-Setup.pkg` (installs into `~/Applications`, no administrator password) |
| Windows 10/11 (x64) | `ServerDesk-win-x64-Setup.exe` |

> [!IMPORTANT]
> The installers are not code-signed yet. On macOS, open the `.pkg` once and choose **Done** (not *Move to Trash*), then go to **System Settings → Privacy & Security** and click **Open Anyway** next to the blocked installer. On Windows, choose **More info → Run anyway** in SmartScreen.

## Build from source

Requirements: [.NET SDK 10](https://dotnet.microsoft.com/download) and Node.js 22 (for the terminal's web assets). On macOS, RDP also needs `brew install freerdp`.

```bash
npm ci --prefix src/ServerDesk.App/Terminal/web
dotnet run --project src/ServerDesk.App
```

Run the tests (integration tests skip themselves when their local targets are not running):

```bash
dotnet test --solution ServerDesk.slnx
```

<details>
<summary>Project layout</summary>

| Path | What is in it |
|---|---|
| `src/ServerDesk.Core` | Domain model, vault format, critical command rules, health rules |
| `src/ServerDesk.Infrastructure` | SSH, SFTP, RDP (FreeRDP shim), databases, Docker, Kubernetes, SQLite |
| `src/ServerDesk.App` | Avalonia UI and view models |
| `tests/` | Unit, UI (headless Avalonia) and integration tests, plus Docker and kind test targets |
| `build/` | Icons, README screenshots and installer scripts for macOS and Windows |

</details>

The screenshots in this README are rendered from made-up data with `build/readme/make-readme-images.sh`.

## License

ServerDesk is released under the [MIT License](LICENSE).

The installers bundle third-party components under their own licenses, listed in `THIRD-PARTY-NOTICES` inside each package. The macOS package includes FreeRDP's Homebrew dependencies, some of which (ffmpeg, x264, x265) are GPL-licensed.
