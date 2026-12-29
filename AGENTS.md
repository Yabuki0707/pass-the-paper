# AGENTS.md — Machine-First Handbook for `nwzl` (`v1.1.4`)

`nwzl` (**拿我纸来 / `pass-the-paper`**) is an **Agent-first** single-solution .NET 10 CLI for multi-lane downloading, pluggable external sources (`IDownloadSource`), AI-assisted title/tag/archive curation, HEVC compatibility repair, safe deduplication, manifest/subtitle/sprite indexing, and hardened local HTTPS/PWA playback.

License: **MITNC-1.1** (`LicenseRef-MITNC-1.1`, MIT + No Capture — source-available, free for non-Excluded commercial and personal use; independent users may send code to AI assistants for ephemeral session inference under Section 2(d)).

This file is written directly for AI Agents (Claude Code, Codex, Antigravity, Cursor, OpenCode, etc.). Follow these rules strictly to operate `nwzl` safely with zero accidents.

---

## 1. Golden Rules (Non-Negotiable)

1. **Always pass `--json`** on every operational command. Never parse human-formatted prose or ASCII QR art when structured JSON is available.
2. **Branch exclusively on `exitCode` and `errorCode`**, never by substring-matching `summary` or `error` text.
3. **Run `nwzl doctor --config <path> --offline --json` (or full `doctor`) before `nwzl run`**. Never start downloads blindly if dependencies, config, egress uniqueness, or auth checks fail.
4. **Never inspect, print, copy, or commit secrets or user credentials**:
   - Do not dump environment variables (`NWZL_LLM_API_KEY`, `NWZL_SERVER_PFX_PASSWORD`, `NWZL_SERVER_PIN`, `NWZL_API_PROXY`).
   - Do not store plaintext API keys, PFX passwords, or PINs in `nwzl.json`.
   - Do not put `--pin` values in URLs, QR codes, or logs; prefer `NWZL_SERVER_PIN` env var.
   - Do not read or exfiltrate `accountPoolDir`, `*.pfx`, `*.key`, `*.pem`, `.env`, or personal media libraries.
5. **Respect single-instance locking (`exitCode: 2`)**. If `nwzl run` returns `2`, inspect `nwzl status --json` — never delete `nwzl.lock` manually.
6. **Stop gracefully with `nwzl stop --config <path> --timeout <sec> --json`**. Do not hard-kill processes unless `stop` fails and the user explicitly confirms.
7. **Default to dry-run for mutating media commands**:
   - `nwzl title run --dry-run --limit 5 --json` skips LLM token spend unless `--preview-llm` is explicitly requested.
   - `nwzl transcode` defaults to dry-run; only pass `--apply` after user confirmation.
   - `nwzl dedupe` defaults to dry-run; only pass `--move-to-trash` (never deletes permanently!) after user confirmation.
8. **Keep playback loopback-only by default**. Never pass `--allow-lan` or `--replace` or `--force` unless the user explicitly approves.
9. **Discover exact flags dynamically** with `nwzl schema` or `nwzl schema --command <name>`.

---

## 2. Exact Command Surface (`v1.1.4`)

Do **not** invent flags outside this table.

| Command | Supported Flags | Mutates Disk | Purpose |
| --- | --- | :---: | --- |
| `nwzl init` | `[--dir <path>] [--force] [--json]` | Yes | Scaffold starter config templates |
| `nwzl doctor` | `[--config <path>] [--offline] [--json]` | No | Preflight check (config, lanes, IP dedup, auth, quota, disk, ffmpeg) |
| `nwzl run` | `[--config <path>] [--dry-run] [--stop-on-quota] [--post-pipeline] [--from-file <path>] [--source <name>] [--json]` | Yes | Multi-lane PikPak supervisor OR URL-list download via `IDownloadSource` |
| `nwzl stop` | `[--config <path>] [--timeout <sec>] [--json]` | Yes | Graceful stop via `stop.flag` (safe PID + process-name check) |
| `nwzl status` | `[--config <path>] [--tail <n>] [--json]` | No | Read atomic `status.json` + tail `nwzl_events.jsonl` |
| `nwzl lanes` | `list\|probe\|restart [--config <path>] [--lane <name>] [--json]` | No | Inspect, probe, or restart enabled `usque` lanes (never `direct`) |
| `nwzl sources` | `list\|resolve [--config <path>] [--url <uri>] [--file <path>] [--source <name>] [--json]` | No | Inspect registered sources (`pikpak`/`direct`/`external`) or probe URLs |
| `nwzl archive build` | `[--config <path>] [--json]` | Yes | Build `download_archive.json` & UTF-8 BOM RFC-4180 `.csv` |
| `nwzl title` | `run\|apply\|status\|undo [--config <path>] [--apply-only] [--dry-run] [--preview-llm] [--limit <n>] [--only <kw>] [--force] [--log <path>] [--batch <id>] [--last <n>] [--all] [--apply] [--json]` | Yes | Vision AI titles (keeps `第NN期`/`番外`/`EP`/`SxxExx` prefixes via `preserveSeriesPrefixes`, custom `preservePrefix` / `prefixFormat` rules without consuming `maxTitleLength` budget, optional `reasoningEffort` e.g. `low`/`none`), optional non-filename tags (`enableTags`), safe rename (`rename-log.json` chains honored by `nwzl run` & `--from-file`), and reversible `undo` (dry-run by default; pass `--apply`) |
| `nwzl manifest build` | `[--config <path>] [--incremental] [--force] [--no-sprites] [--json]` | Yes | Probe media, detect HEVC, discover `.vtt`/`.srt` subtitles, build thumbs/sprites & `manifest.json` |
| `nwzl transcode` | `[--config <path>] [--dry-run] [--apply] [--replace] [--all] [--out <dir>] [--crf <n>] [--max-height <n>] [--audio-bitrate <ab>] [--hwaccel <cpu\|auto\|nvenc\|qsv\|vaapi>] [--vaapi-device <path>] [--concurrency <n>] [--only <kw>] [--limit <n>] [--report <path>] [--json]` | Yes (with `--apply`) | Repair HEVC/incompatible videos to H.264/AAC MP4 (`faststart`); optional hwaccel auto-falls back to `libx264`; `.bak` kept on `--replace` |
| `nwzl dedupe` | `[restore] [--config <path>] [--dry-run] [--move-to-trash] [--trash-dir <dir>] [--log <path>] [--batch <id>] [--all] [--apply] [--probe-dimensions] [--fast] [--json]` | Yes (with `--move-to-trash` / `restore --apply`) | Exact fingerprint + SHA-256 duplicate finder; moves to trash dir with `dedupe-log.json` undo manifest, and restores safely via `dedupe restore` (dry-run by default) |
| `nwzl serve` | `[--config <path>] [--host <h>] [--port <n>] [--allow-lan] [--https-pfx <path>] [--pin <pin>] [--pwa-disguise <none\|calculator\|notes\|reader>] [--pwa-name <name>] [--no-subtitles] [--no-qr] [--json]` | No | Hardened Kestrel HTTP/HTTPS player + PWA disguise + `.srt→VTT` + optional PIN + LAN ASCII QR |
| `nwzl pipeline` | `[--config <path>] [--dry-run] [--apply-only] [--no-sprites] [--json]` | Yes | End-to-end `run -> archive -> title -> manifest` |
| `nwzl schema` | `[--command <name>]` | No | Emit machine-readable CLI JSON contract |

---

## 3. Uniform JSON Envelope

Every `--json` command outputs a single object matching `schemaVersion: "1.0"`:

```json
{
  "schemaVersion": "1.0",
  "command": "doctor",
  "ok": true,
  "exitCode": 0,
  "timestampUtc": "2026-12-29T00:00:00Z",
  "summary": "All checks passed",
  "data": {}
}
```

When `ok` is `false`, inspect `exitCode` and `errorCode`. Note `nwzl serve --json` prints a compact single-line `server_ready` envelope containing `urls`, `lanUrls`, `pinEnabled`, `pwaDisguise`, and `subtitlesEnabled` (suppresses ASCII QR on stdout so JSON stays clean).

---

## 4. Semantic Exit Code Action Table

| Exit Code | Constant | Meaning | Agent Action |
| ---: | --- | --- | --- |
| `0` | `Ok` | Command succeeded | Proceed to next step |
| `1` | `GenericError` | Unexpected runtime failure | Inspect `error`, `errorCode`, and events; stop and report |
| `2` | `Locked` | Another `nwzl` instance holds `nwzl.lock` | Do not delete lock; inspect with `nwzl status --json` |
| `3` | `AuthExpired` | Remote auth/session token expired | Halt immediately; ask user to re-login in account pool |
| `4` | `QuotaExhausted` | Daily quota exhausted (`outcome=QuotaExhausted` with `--stop-on-quota`) | Stop cleanly; resume next day or rotate account |
| `5` | `PartialFailure` | Completed with some failed files/items | Inspect `data` / `errors`; report failed items, safe to retry |
| `6` | `NetworkError` | Network/proxy/resolver failed across items | Run `nwzl lanes probe --json` or `nwzl sources list --json` |
| `10` | `ConfigError` | Invalid config/flag or security policy refusal (e.g. `0.0.0.0` without `--allow-lan`) | Fix config/flags before re-running |
| `11` | `DependencyMissing` | Required tool missing (`ffmpeg`, `ffprobe`, etc.) | Set `NWZL_FFMPEG_DIR` or ask user to install |
| `130` | `Interrupted` | Graceful stop or Ctrl+C | Clean cancellation; safe to resume later |

---

## 5. Environment Variables

| Variable | Purpose |
| --- | --- |
| `NWZL_API_PROXY` | Overrides `apiProxy` for API requests |
| `NWZL_LLM_API_KEY` | Vision LLM API key (preferred over `titlePipeline.apiKey`) |
| `NWZL_LLM_BASE_URL` | Overrides `titlePipeline.baseUrl` |
| `NWZL_LLM_MODEL` | Overrides `titlePipeline.model` |
| `NWZL_SERVER_PFX_PASSWORD` | Password for `--https-pfx` |
| `NWZL_SERVER_PIN` | Optional LAN access passcode (preferred over `--pin` / JSON) |
| `NWZL_FFMPEG_DIR` | Directory containing `ffmpeg` and `ffprobe` |

---

## 6. Standard Agent Workflows

### A. First-Time Workspace Setup
```text
1. nwzl init --dir ./local --json
2. Ask user to configure ./local/nwzl.json (shareId or externalResolvers, lanes, libraryRoot) and env vars.
3. nwzl doctor --config ./local/nwzl.json --offline --json
```

### B. External Cloud-Drive Bridge (`IDownloadSource`: YunX / OpenList / AList)

`nwzl` does **not** bundle or copy third-party cloud-drive parsers (such as AGPL-3.0 `YunX-Desktop`). Use either path below:

1. **Direct URL handoff (recommended, zero scripting)** — export resolved `http(s)://` URLs from YunX / OpenList / AList into `./local/urls.txt` (one URL per line, `#` comments allowed):
   ```text
   1. nwzl sources list --config ./local/nwzl.json --json
   2. nwzl sources resolve --config ./local/nwzl.json --file ./local/urls.txt --json
   3. nwzl run --config ./local/nwzl.json --from-file ./local/urls.txt --dry-run --json
   4. nwzl run --config ./local/nwzl.json --from-file ./local/urls.txt --post-pipeline --json
   ```
2. **External CLI resolver plugin** — configure `externalResolvers` in `nwzl.json` (`name`, `executable`, `args` with `{url}`, `urlPrefixes`, `timeoutSeconds`, `env`, `enabled`). Routing order under `defaultSource: "auto"`: longest matching enabled `external` prefix → built-in `pikpak` → fallback `direct`.
   - Security: `ProcessStartInfo.ArgumentList` only (no shell interpolation), timeout tree-kill, redacted error messages.
   - Stdout contract (exit `0`): single JSON object `{"url","fileName","size","supportsRange","headers"}`.
   - Known limits: `headers` are validated/preserved but **not yet forwarded per-request by `HttpBlockFetcher`** (use a local proxy if cookies/Referer are mandatory); chunked resume currently requires HTTP `Range`.

See [docs/SOURCES.md](docs/SOURCES.md) for the full contract and license boundary.

### C. Safe Media Maintenance (Titles, HEVC Repair, Dedupe, Manifest)
```text
1. nwzl archive build --config ./local/nwzl.json --json
2. nwzl dedupe --config ./local/nwzl.json --json                    # dry-run report only
   # Ask user before: nwzl dedupe --config ./local/nwzl.json --move-to-trash --json
3. nwzl transcode --config ./local/nwzl.json --json                 # dry-run plan only
   # Ask user before: nwzl transcode --config ./local/nwzl.json --apply --json
4. nwzl title run --config ./local/nwzl.json --dry-run --limit 5 --json
   # Ask user before spending tokens or running `title apply`
5. nwzl manifest build --config ./local/nwzl.json --incremental --json
```

### D. Hardened Local / LAN Playback
```text
# Loopback default
nwzl serve --config ./local/nwzl.json --host 127.0.0.1 --port 8080 --json

# LAN only after explicit user approval (prefer NWZL_SERVER_PIN in env)
nwzl serve --config ./local/nwzl.json --host 0.0.0.0 --port 8080 --allow-lan --pwa-disguise notes --json
```

---

## 7. Escalate to the Human Before Acting When...

- `exitCode` is `3` (`AuthExpired`) or `4` (`QuotaExhausted`)
- Passing `--allow-lan`, `--force`, `--apply` (on `transcode`), `--replace`, `--move-to-trash`, or `--preview-llm`
- Editing `externalResolvers` executables/args or `titlePipeline.namingRules`
- Resolving `state/rename-log.json` or restoring items from `.nwzl_trash/`
- Committing to Git (verify `./local/`, `nwzl.json`, `links.json`, `status.json`, `state/`, `data/`, `downloads/`, `.nwzl_trash/`, `*.pfx`, `*.env` stay ignored)

---

## 8. Companion Documentation

- [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) — Formal JSON envelope, exit codes, and file contracts
- [docs/SOURCES.md](docs/SOURCES.md) — `IDownloadSource`, external resolver JSON contract, and YunX/OpenList pairing
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — System design and lane health state machine
- [docs/SECURITY.md](docs/SECURITY.md) — Secret handling, PIN gate, allowlist, HTTPS, and privacy hygiene
- [docs/MIGRATION.md](docs/MIGRATION.md) — Upgrading from legacy scripts
