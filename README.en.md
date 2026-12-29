<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# Pass The Paper · `pass-the-paper` (`nwzl`)

### **Hoard terabytes silently on your PC. Lie back and swipe through your private library on your phone.**

*Plain English: pull messy cloud-share batches down, deduplicate them, let a Vision LLM fix unreadable filenames, and stream everything over Wi-Fi with hover sprites and one-click blur.*  
*Under the hood: single `.NET 10` binary · zero Python/PS · zero external NuGet · self-healing multi-lane downloader · Kestrel Range server · Agent-first `--json` contract.*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e?style=for-the-badge)](LICENSE)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![Zero Python](https://img.shields.io/badge/Runtime-Zero%20Python%20%2F%20PS-0ea5e9?style=for-the-badge)](docs/ARCHITECTURE.md)
[![Kestrel HTTPS](https://img.shields.io/badge/LAN%20Player-Kestrel%20HTTPS-10b981?style=for-the-badge)](docs/SECURITY.md)
[![CI](https://img.shields.io/badge/CI-dotnet%20test-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

[中文](README.md) | **English**

</div>

```text
╔══════════════════════════════════════════════════════════════════════════════╗
║   ____   _    ____ ____    _____ _   _ _____   ____   _    ____  _____ ____  ║
║  |  _ \ / \  / ___/ ___|  |_   _| | | | ____| |  _ \ / \  |  _ \| ____|  _ \ ║
║  | |_) / _ \ \___ \___ \    | | | |_| |  _|   | |_) / _ \ | |_) |  _| | |_) |║
║  |  __/ ___ \ ___) |__) |   | | |  _  | |___  |  __/ ___ \|  __/| |___|  _ < ║
║  |_| /_/   \_\____/____/    |_| |_| |_|_____| |_| /_/   \_\_|   |_____|_| \_\║
║                                                                              ║
║   PC Multi-Lane Hoarding  ──▶  AI Fixes Chaos Names  ──▶  Phone Wi-Fi Cinema ║
╚══════════════════════════════════════════════════════════════════════════════╝
```

---

## Why This Feels Ridiculously Good

> **Ground rules**: zero media, zero links, zero accounts, zero proxies, and zero custom prompts ship in this repo. Just the ruthless pipeline.

1. **Your PC becomes a quiet hoarding rig** — multi-lane `usque` tunneling, resumable chunks, egress IP deduplication, duplicate skipping, auth-expiry circuit breaking, and `--stop-on-quota` exit `4` instead of babysitting dead runs.
2. **AI unpacks the mystery meat filenames** — grayscale motion-score frame picking (weighted toward lower-screen subtitles) sends compact contact sheets to any OpenAI-compatible vision model (including local Ollama/vLLM). One bad file never kills a batch, and `--dry-run` spends zero tokens.
3. **Your phone becomes a zero-app LAN theater** — open Wi-Fi, tap the IP, scrub smoothly with sprite previews over Kestrel `Range / 206`, smash the **privacy blur button** the second footsteps hit the hallway, and keep favorites/history strictly inside your own browser.

---

## The Engineering Muscle (For The Nerds)

```mermaid
flowchart LR
    A["links.json + duplicates.json"] --> B["Multi-Lane Engine (usque + Account Pool)"]
    B --> C["Resumable Chunks (.dlstate.json)"]
    C --> D["ArchiveBuilder (JSON + UTF-8 BOM CSV)"]
    D --> E["TitlePipeline (Motion Scan + Vision LLM)"]
    E --> F["ManifestBuilder (long + Single-Pass Tile)"]
    F --> G["Kestrel HTTPS Server (Range 206 + Allowlist)"]
    G --> H["Mobile / Desktop UI (Privacy Blur + Shortcuts)"]
    B -.-> I["LaneGuard (IP Dedup + Decoupled Probe)"]
    C -.-> J["Atomic status.json + Structured jsonl"]
```

- **Fresh request per retry** + **per-`ReadAsync` idle timeouts** (slow healthy lanes live) + **`5xx` != `429` throttling** + instant queue break on `16 / 4121 / 4122 / 4126 / invalid_grant`.
- **Safe process hygiene**: `usque` executable check before port kills, TCP readiness probe on restart, `stop.flag` graceful shutdown before verified force-kill, `AtomicFile` temp+fsync+replace everywhere, `seed_refresh_token` preserved (refuses overwriting corrupt token JSON), masked UIDs.
- **Overflow-safe & collision-free**: `long` file sizes, pure content-byte fingerprint + deterministic duplicate IDs, single-pass `ffmpeg` `tile` sprite sheets, incremental builds that never mask corrupt files as `ok: true`, `HEVC` codec warnings.
- **Locked-down Kestrel server**: refuses `0.0.0.0` without `--allow-lan`; blocks `.dlstate.json` (and active partial downloads), `.env`, `.json` configs, `.pfx`, `.log`, dotfiles, path traversal, and Windows ADS; security headers + concurrency limit.
- **Zero Python, zero PowerShell, zero `System.Drawing`, zero external NuGet dependencies** in core/CLI.

---

## Agent-First (`--json` + 10 Semantic Exit Codes)

Built for **Claude Code, Codex, Antigravity, Cursor, and OpenCode**:
- Every command emits `schemaVersion: "1.0"` JSON envelopes with `--json` (add `--compact` for one-line logs).
- Exit codes: `0` Ok · `1` Generic · `2` Locked · `3` AuthExpired · `4` QuotaExhausted · `5` PartialFailure · `6` NetworkError · `10` ConfigError · `11` DependencyMissing · `130` Interrupted.
- `nwzl schema` prints the full machine-readable contract.

```text
Use the nwzl CLI from pass-the-paper. Read AGENTS.md and docs/AGENT_CONTRACT.md first.
Always pass --json and branch strictly on exitCode. Never read or print secrets, account pools, or certificates,
and never pass --allow-lan or --force without confirmation.
Start with `nwzl init --dir ./local --json` and `nwzl doctor --config ./local/nwzl.json --offline --json`.
```

---

## 3-Minute Launch

```powershell
git clone https://github.com/Yabuki0707/pass-the-paper.git
cd pass-the-paper
dotnet build NaWoZhiLai.slnx -c Release

$nwzl = ".\src\Nwzl.Cli\bin\Release\net10.0\nwzl.exe"
& $nwzl init --dir .\local
& $nwzl doctor --config .\local\nwzl.json --offline
& $nwzl pipeline --config .\local\nwzl.json
& $nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan
```

HTTPS over LAN:
```powershell
$env:NWZL_SERVER_PFX_PASSWORD = "your-cert-password"
& $nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8443 --allow-lan --https-pfx .\local\lan-cert.pfx
```

**Env vars**: `NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_FFMPEG_DIR`

---

## Verification Scope

- **Black-box verified locally**: `.NET 10 Release` build (0 warnings), `185/185` tests passing, real `ffmpeg`-generated H.264/HEVC/duplicate/corrupt clips through `manifest build` (including incremental corrupt-file retention), `archive build`, `title run` (`--dry-run`, `--apply-only`, loopback LLM mock), and 17 live security attacks + byte-verified `Range 206` against `nwzl.exe serve`.
- **Needs your live environment**: live PikPak `4126` rotation, daily quota exhaustion, multi-tunnel `usque` throughput, live Chrome LevelDB sync, live external Vision LLM API, and phone HTTPS cert trust.

## Docs & License

[AGENTS.md](AGENTS.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md) · [MIT License](LICENSE)
