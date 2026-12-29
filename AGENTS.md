# AGENTS.md — Machine-First Handbook for `nwzl`

`nwzl` (**拿我纸来 / `pass-the-paper`**) is an **Agent-first** single-solution .NET 10 CLI for multi-lane downloading, AI-assisted title/archive curation, manifest + sprite indexing, and hardened local HTTPS playback.

This file is written directly for AI Agents (Claude Code, Codex, Antigravity, Cursor, OpenCode, etc.). Follow these rules strictly to operate `nwzl` safely with zero accidents.

---

## 1. Golden Rules (Non-Negotiable)

1. **Always pass `--json`** on every operational command (`init`, `doctor`, `run`, `stop`, `status`, `lanes`, `archive`, `title`, `manifest`, `serve`, `pipeline`). Never parse human-formatted prose when structured JSON is available.
2. **Branch exclusively on `exitCode` and `errorCode`**, never by substring-matching `summary` or `error` text.
3. **Run `nwzl doctor --config <path> --json` before `nwzl run`**. Do not start downloads blindly if dependencies, config, egress uniqueness, or auth checks fail.
4. **Never inspect, print, copy, or commit secrets or user credentials**:
   - Do not dump environment variables (`NWZL_LLM_API_KEY`, `NWZL_SERVER_PFX_PASSWORD`, etc.).
   - Do not store plaintext API keys or PFX passwords in `nwzl.json`.
   - Do not read or exfiltrate `accountPoolDir`, `*.pfx`, `*.key`, `*.pem`, `.env`, or local media libraries unless the task specifically requires a safe check.
5. **Respect single-instance locking (`exitCode: 2`)**. If `nwzl run` returns `2`, another instance holds `nwzl.lock`. Inspect it with `nwzl status --json` — do **not** delete `nwzl.lock` manually.
6. **Stop gracefully with `nwzl stop --config <path> --timeout <sec> --json`**. Do not hard-kill processes unless `stop` fails and the user explicitly confirms.
7. **Preview before mutating titles or running long batches**: use `nwzl title run --dry-run --limit 5 --json` before full runs or `nwzl title apply`.
8. **Keep local playback loopback-only by default**. Never pass `--allow-lan` unless the user explicitly asks to expose the server on the LAN.
9. **Discover exact schemas dynamically** with `nwzl schema` or `nwzl schema --command <name>` when unsure about a command's JSON payload.

---

## 2. Exact Command Surface

Do **not** invent flags outside this table.

| Command | Supported Flags | Purpose |
| --- | --- | --- |
| `nwzl init` | `[--dir <path>] [--json]` | Scaffold a starter config workspace |
| `nwzl doctor` | `[--config <path>] [--json]` | Preflight check (config, lanes, IP uniqueness, auth, quota, disk, ffmpeg) |
| `nwzl run` | `[--config <path>] [--dry-run] [--stop-on-quota] [--post-pipeline] [--json]` | Single-instance multi-lane downloader |
| `nwzl stop` | `[--config <path>] [--timeout <sec>] [--json]` | Signal graceful stop via `stop.flag` and wait |
| `nwzl status` | `[--config <path>] [--tail <n>] [--json]` | Read atomic `status.json` + tail `nwzl_events.jsonl` |
| `nwzl lanes list` | `[--config <path>] [--json]` | List configured lanes and dedup groups |
| `nwzl lanes probe` | `[--config <path>] [--lane <name>] [--json]` | Probe egress IP and latency per lane |
| `nwzl lanes restart` | `[--config <path>] [--lane <name>] [--json]` | Restart optional `usque` proxy lane(s) |
| `nwzl archive build` | `[--config <path>] [--json]` | Build `download_archive.json` & `.csv` |
| `nwzl title run` | `[--config <path>] [--apply-only] [--dry-run] [--limit <n>] [--only <kw>] [--force] [--json]` | Generate AI titles/summaries from frame contact sheets |
| `nwzl title apply` | `[--config <path>] [--dry-run] [--limit <n>] [--only <kw>] [--force] [--json]` | Apply pending title rename plans safely |
| `nwzl title status` | `[--config <path>] [--json]` | Report title pipeline progress and state counts |
| `nwzl manifest build` | `[--config <path>] [--incremental] [--force] [--no-sprites] [--json]` | Probe media, generate thumbnails, single-pass sprites, and manifest |
| `nwzl serve` | `[--config <path>] [--host <h>] [--port <n>] [--allow-lan] [--https-pfx <path>] [--json]` | Start hardened Kestrel local HTTP/HTTPS media player |
| `nwzl pipeline` | `[--config <path>] [--dry-run] [--apply-only] [--no-sprites] [--json]` | Run archive + title + manifest curation pipeline |
| `nwzl schema` | `[--command <name>]` | Emit machine-readable CLI/envelope schema |

---

## 3. Uniform JSON Envelope

When `--json` is supplied, every command outputs a single JSON object matching `schemaVersion: "1.0"`:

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

On failure, `ok` is `false`, `error` carries a concise human-readable diagnostic, and `errorCode` provides a stable identifier. Fields that are `null` are omitted (`DefaultIgnoreCondition.WhenWritingNull`).

See [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) for full contract details.

---

## 4. Semantic Exit Code Action Table

| Exit Code | Constant | Meaning | Agent Action |
| ---: | --- | --- | --- |
| `0` | `Ok` | Command succeeded | Proceed to next step |
| `1` | `GenericError` | Unexpected runtime failure | Inspect `error`, `errorCode`, and `nwzl_events.jsonl`; stop and report |
| `2` | `Locked` | Another `nwzl` instance holds `nwzl.lock` | Do not retry blindly or delete lock; inspect with `nwzl status --json` |
| `3` | `AuthExpired` | Remote auth/session token expired | Halt retries; ask the user to refresh credentials in their account pool |
| `4` | `QuotaExhausted` | Account/share quota exhausted | Stop cleanly (especially with `--stop-on-quota`); report remaining items |
| `5` | `PartialFailure` | Completed with some failed files/items | Inspect `data` and `status.json` / events; report failed items, safe to retry |
| `6` | `NetworkError` | Transient or persistent network failure | Run `nwzl lanes probe --json`; retry with backoff if lanes recover |
| `10` | `ConfigError` | Missing/invalid config file or field | Fix config schema issues before re-running; do not loop |
| `11` | `DependencyMissing` | Required optional tool missing (`ffmpeg`, `ffprobe`, etc.) | Set `NWZL_FFMPEG_DIR`/`ffmpegDir` or ask user to install dependency |
| `130` | `Interrupted` | Interrupted / graceful stop requested | Treat as clean cancellation; resume safely later |

---

## 5. Environment Variables

Prefer environment variables over putting secrets or machine-specific paths in `nwzl.json`.

| Variable | Purpose |
| --- | --- |
| `NWZL_API_PROXY` | Overrides `apiProxy` for API requests |
| `NWZL_LLM_API_KEY` | LLM API key (preferred over `titlePipeline.apiKey` in JSON) |
| `NWZL_LLM_BASE_URL` | Overrides `titlePipeline.baseUrl` |
| `NWZL_LLM_MODEL` | Overrides `titlePipeline.model` |
| `NWZL_SERVER_PFX_PASSWORD` | Password for `--https-pfx` / `server.httpsPfxPath` (preferred over JSON) |
| `NWZL_FFMPEG_DIR` (or `FFMPEG_DIR`) | Directory containing `ffmpeg` and `ffprobe` |

---

## 6. Standard Agent Workflows

### A. First-Time Workspace Setup
```text
1. nwzl init --dir ./local --json
2. Instruct user to edit ./local/nwzl.json (shareId, lanes, libraryRoot) and set NWZL_LLM_API_KEY if using title curation.
3. nwzl doctor --config ./local/nwzl.json --json
```

### B. Safe Download & Monitor Loop
```text
1. nwzl doctor --config ./local/nwzl.json --json          # must return exitCode 0
2. nwzl run --config ./local/nwzl.json --dry-run --json   # verify plan
3. nwzl run --config ./local/nwzl.json --stop-on-quota --json
4. Poll (in separate call while running):
   nwzl status --config ./local/nwzl.json --tail 20 --json
5. To stop cleanly:
   nwzl stop --config ./local/nwzl.json --timeout 30 --json
```

### C. Safe Media Curation Pipeline
```text
1. nwzl archive build --config ./local/nwzl.json --json
2. nwzl title run --config ./local/nwzl.json --dry-run --limit 5 --json
3. Review proposed titles with the user when changing prompts or rules.
4. nwzl title apply --config ./local/nwzl.json --json
5. nwzl manifest build --config ./local/nwzl.json --incremental --json
```
Or combine steps after verifying prompts:
```text
nwzl pipeline --config ./local/nwzl.json --dry-run --json
nwzl pipeline --config ./local/nwzl.json --json
```

### D. Local Playback Server
```text
nwzl serve --config ./local/nwzl.json --host 127.0.0.1 --port 8080 --json
```
For HTTPS, ensure `NWZL_SERVER_PFX_PASSWORD` is exported in the environment and pass `--https-pfx <path>`.

---

## 7. Escalate to the Human Before Acting When...

- `exitCode` is `3` (`AuthExpired`) or `4` (`QuotaExhausted`)
- Passing `--force` to `title run`/`title apply`/`manifest build` on a large library
- Passing `--allow-lan` to `nwzl serve`
- Editing `config/prompt.example.md` copies or `titlePipeline.namingRules` that rename real files
- Encountering `state/rename-log.json` conflicts or deleting any downloaded files
- Committing files to Git (verify `nwzl.json`, `links.json`, `status.json`, `state/`, `data/`, `downloads/`, `*.pfx`, `*.env` are ignored)

---

## 8. Companion Documentation

- [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) — Formal JSON envelope, schema, exit codes, and file contracts
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — System design, lane health state machine, and reliability fixes
- [docs/SECURITY.md](docs/SECURITY.md) — Secret handling, loopback/HTTPS hardening, and privacy hygiene
- [docs/MIGRATION.md](docs/MIGRATION.md) — Upgrading from legacy Python/PowerShell/`pkdl` scripts
