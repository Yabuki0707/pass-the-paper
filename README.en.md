<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# Pass The Paper · `pass-the-paper` (`nwzl`)

### **Hoard terabytes silently on your PC or NAS. Scan the QR code on your phone and swipe right in.**

*Plain English: pull links from PikPak, direct URLs, or external resolvers (YunX / OpenList), SHA-256 dedupe safely, let a Vision LLM fix ugly filenames & add tags, repair HEVC clips, mount `.srt`/`.vtt` subtitles, and stream over Wi-Fi with PIN lock, PWA disguise, touch gestures, and one-click blur.*  
*Under the hood: single `.NET 10` solution · Win/Linux/Docker · zero Python/PS · zero external NuGet · `IDownloadSource` · Kestrel HTTPS/PWA · Agent-first `--json` contract · **MITNC-1.1**.*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1%20(No%20Capture)-f43f5e?style=for-the-badge)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Docker-0ea5e9?style=for-the-badge)](scripts/install.sh)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![Zero Python](https://img.shields.io/badge/Runtime-Zero%20Python%20%2F%20PS-10b981?style=for-the-badge)](docs/ARCHITECTURE.md)
[![CI](https://img.shields.io/badge/CI-Win%20%26%20Linux-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

[中文](README.md) | **English**

</div>

## What's New in `v1.1.0`

- **License upgraded to [MITNC-1.1](LICENSE) (`LicenseRef-MITNC-1.1`, MIT + No Capture · Source-Available, not OSI Open Source)**: `NC` means **No Capture** — **not** NonCommercial. Free personal and commercial use, forks, and ephemeral AI assistant inference for non-Excluded parties; bars entities that restrict public research or gate frontier models asymmetrically.
- **Cross-Platform + One-Line Install + Docker**: Windows `win-x64`, Linux `linux-x64` / `linux-arm64`, `[windows-latest, ubuntu-latest]` CI matrix, Linux `ss`/`lsof`/`/proc` support in `UsqueRestarter`, SHA-256-verified `scripts/install.ps1` & `scripts/install.sh`, and `Dockerfile` + `docker-compose.yml`.
- **Clean-room `IDownloadSource` abstraction** (`src/Nwzl.Core/Sources/`): built-in `pikpak`, `direct` HTTP(S), and `external` CLI resolver adapter (`ArgumentList`, timeout, secret masking) — pair cleanly with external parsers such as [YunX-Desktop](https://github.com/tidain/YunX-Desktop) (AGPL-3.0, kept strictly external), OpenList, or AList. See [docs/SOURCES.md](docs/SOURCES.md).
- **Terminal ASCII QR code + optional `--pin` gate**: zero-dep ISO/IEC 18004 QR code printed when serving on LAN (`--no-qr` to suppress), plus constant-time SHA-256 PIN check, per-IP `429` rate limit, and `HttpOnly` HMAC session cookie (`NWZL_SERVER_PIN`).
- **PWA disguise + mobile gestures + A-B loop + subtitles**: `/manifest.webmanifest`, `/icon.svg`, `/sw.js` with `calculator`/`notes`/`reader` presets, client-side quick mask, double-tap `±10s`, long-press `2×`, left/right swipe brightness/volume, `localStorage` A-B loop & bookmarks, and sibling `.vtt` / `.srt` (on-the-fly WebVTT conversion).
- **Safe maintenance tools**: `nwzl transcode` (HEVC/incompatible → H.264/AAC MP4 `faststart`, dry-run by default, `.bak` preserved on `--replace`), `nwzl dedupe` (fingerprint + full SHA-256, dry-run by default, moves to `.nwzl_trash/` with `dedupe-log.json`, never hard-deletes), optional non-filename AI tags (`enableTags`), `summaryEntry.Title` precedence, and `SupervisorOutcome.QuotaExhausted` rename.

## Quick Start

```powershell
# Windows (PowerShell 5.1+)
irm https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.ps1 | iex
```

```sh
# Linux (x86_64 / arm64)
curl -fsSL https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.sh | sh
```

```powershell
nwzl init --dir .\local
nwzl doctor --config .\local\nwzl.json --offline
nwzl sources resolve --config .\local\nwzl.json --file .\local\urls.txt
nwzl run --config .\local\nwzl.json --from-file .\local\urls.txt --post-pipeline
nwzl dedupe --config .\local\nwzl.json           # dry-run; --move-to-trash to act
nwzl transcode --config .\local\nwzl.json        # dry-run; --apply to encode

$env:NWZL_SERVER_PIN = "your-pin"
nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan --pwa-disguise notes
```

## Agent-First Contract

All commands support `--json` (`schemaVersion: "1.0"`) and exit codes `0/1/2/3/4/5/6/10/11/130`. Run `nwzl schema` and read [AGENTS.md](AGENTS.md) + [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md).

**Env vars**: `NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_SERVER_PIN` · `NWZL_FFMPEG_DIR`.

## Docs & License

[AGENTS.md](AGENTS.md) · [docs/SOURCES.md](docs/SOURCES.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md)

Source-available under **[MITNC-1.1 (MIT + No Capture License)](LICENSE)** (`LicenseRef-MITNC-1.1`, license text from [the-shop/mitnc](https://github.com/the-shop/mitnc)) — **not** OSI Open Source; commercial and personal use remain free for non-Excluded parties. No media, links, accounts, or proxies are included.
