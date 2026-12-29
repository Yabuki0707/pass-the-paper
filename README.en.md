<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# Pass The Paper · `pass-the-paper` (`nwzl`)

### **Hoard terabytes silently on your PC or NAS. Scan the QR code on your phone and watch right away.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1-f43f5e?style=for-the-badge)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Docker-0ea5e9?style=for-the-badge)](scripts/install.sh)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![CI](https://img.shields.io/badge/CI-Win%20%26%20Linux-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

[中文](README.md) | **English**

</div>

> **Disclaimer**: No media, links, accounts, or proxies are included. Just the shovel.

---

## What It Does

One tool to turn a pile of messy downloads on your PC or NAS into a private phone-ready library: **multi-lane downloads → safe deduplication → AI-cleaned titles → browser-friendly video repair → scan-and-watch over Wi-Fi**. No remote-desktop apps, no popups, no mobile app install.

## Plug-In Cloud Drives (Don't Reinvent the Wheel)

- **Built-in**: **PikPak** shares and any **HTTP/HTTPS direct URL**.
- **Other drives (Quark, Baidu, 115, 123, Xunlei, UC, etc.)**: pair cleanly with standalone tools such as **[YunX-Desktop](https://github.com/tidain/YunX-Desktop)**, **OpenList**, or **AList**:
  1. **Export direct links**: drop resolved URLs into `urls.txt` and pass them to `nwzl run --from-file urls.txt --post-pipeline`.
  2. **Auto-invoke a resolver**: register a local script or CLI under `externalResolvers` so `nwzl` calls it automatically for matching URL prefixes.

## Thoughtful Little Touches

- **Terminal QR code**: prints an ASCII QR code straight in your terminal — scan on your phone and play instantly.
- **Discreet by default**: PWA disguise presets (`calculator` / `notes` / `reader`), one-tap privacy blur, and optional PIN lock.
- **Prefixes kept intact**: preserves `EP` / `SxxExx` / `第NN期` / `番外` prefixes without stealing title length budget, and can generate prefixes from folder names + episode/date templates (`prefixFormat`).
- **Trash-first deduplication**: exact fingerprint + full SHA-256 check; moves duplicates to `.nwzl_trash/` with an undo log (`dedupe-log.json`), never hard-deletes.
- **Safe compatibility repair**: converts HEVC/legacy clips to H.264/AAC MP4 (`faststart`), verifies with `ffprobe` before swap, and keeps `.bak` on `--replace`.
- **Phone gestures & subtitles**: double-tap `±10s`, long-press `2×`, left/right swipe brightness/volume, `localStorage` A-B loop & bookmarks, and sibling `.vtt`/`.srt` (live `.srt → WebVTT`).
- **Rename-aware resume**: tracks rename chains in `rename-log.json` so re-running downloads never re-fetches renamed files.

## How to Use (Paste This to Your AI Agent & Relax)

Whether you run **DeepSeek Harness**, **OpenClaw**, **Claude Code**, or any other **AI Agent** that can run commands, just hand it this prompt:

```text
Set up and run pass-the-paper (nwzl) for me:
https://github.com/Yabuki0707/pass-the-paper

First read AGENTS.md, docs/AGENT_CONTRACT.md, and docs/SOURCES.md.
Always pass --json and branch on exitCode. Never read or print my secrets, account pool, certs, or PIN.
Ask me before enabling --allow-lan or running mutating flags (--apply / --move-to-trash / --replace).

Please:
1. Install nwzl, initialize ./local, run an offline doctor check, and report any missing config or env vars;
2. Once I give you share links or direct URLs from YunX/OpenList, download and organize them into the library;
3. After I confirm, start the server with a PIN lock and disguise preset so I can scan the QR code on my phone.
```

---

<details>
<summary><h2>Technical & AI Agent Zone (Expand)</h2></summary>

Single `.NET 10` solution · zero Python/PS · zero external NuGet · Windows / Linux / Docker.

### Install & Manual CLI (Reference)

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

# Direct URLs exported from YunX / OpenList
nwzl sources resolve --config .\local\nwzl.json --file .\local\urls.txt
nwzl run --config .\local\nwzl.json --from-file .\local\urls.txt --post-pipeline

# Safe cleanup (dry-run by default)
nwzl dedupe --config .\local\nwzl.json           # add --move-to-trash to move duplicates
nwzl transcode --config .\local\nwzl.json        # add --apply to encode

# Stream over LAN with PIN lock + notes disguise + QR code
$env:NWZL_SERVER_PIN = "your-pin"
nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan --pwa-disguise notes
```

- **External resolver contract (`IDownloadSource`)**: `externalResolvers` are routed ahead of built-in `pikpak` and `direct`, executed via `ProcessStartInfo.ArgumentList` (no shell interpolation), timeout tree-kill, redacted error messages, and stdout JSON `{ "url", "fileName", "size", "supportsRange", "headers" }`.
  - Per-request sanitized `headers` are forwarded by `HttpBlockFetcher`, `supportsRange: false` (including unknown `size`) falls back to single-stream download, and `--from-file` honors `RenameMap` / `DuplicateMap`.
- **Undo & hardware acceleration**: `nwzl dedupe restore` and `nwzl title undo` default to dry-run (`--apply` to execute); `nwzl transcode` supports `--hwaccel cpu|auto|nvenc|qsv|vaapi` with automatic fallback to `libx264`.
- **Title pipeline options**: `preserveSeriesPrefixes`, `namingRules[].preservePrefix`, `namingRules[].prefixFormat` (supports `{folder}`, `{ep:00}` / `{ep:02d}`, `{month}`, `{day}`, `{group:N}`), `enableTags`, and optional `reasoningEffort` (`low` / `medium` / `high` / `none`).
- **Agent-first CLI**: every command emits `--json` (`schemaVersion: "1.0"`) with exit codes `0/1/2/3/4/5/6/10/11/130`. Run `nwzl schema` for the live contract.
- **Env vars**: `NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_SERVER_PIN` · `NWZL_FFMPEG_DIR`.
- **Docs**: [AGENTS.md](AGENTS.md) · [docs/SOURCES.md](docs/SOURCES.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md).

</details>

---

<div align="center">

Source-available under **[MITNC-1.1](LICENSE)** (not OSI Open Source — see [LICENSE](LICENSE)). External resolvers remain independent and under their own licenses.

</div>
