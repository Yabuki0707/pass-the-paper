# Agent Contract Specification (`nwzl`)

This document defines the machine-readable automation contract implemented by **拿我纸来 (`pass-the-paper` / `nwzl`)**. AI Agents, CI runners, and wrapper scripts should rely exclusively on this contract rather than parsing human-formatted console text.

---

## 1. Design Principles

- **Uniform JSON Envelope**: Every command supports `--json` and emits a single structured JSON object.
- **Semantic Exit Codes**: Process exit codes map directly to actionable failure classes so callers never regex-match prose.
- **Self-Describing Schema**: `nwzl schema [--command <name>]` reports command metadata and output structure directly from the binary.
- **Crash-Safe Observability**: Runtime state is persisted atomically via temp-file + write-through flush + rename (`status.json`), paired with append-only structured events (`nwzl_events.jsonl`).
- **Single-Instance Safety**: Download runs are guarded by an OS-managed file lock (`nwzl.lock`) that releases automatically even on hard crashes.

---

## 2. JSON Envelope (`schemaVersion: "1.0"`)

Defined in `Nwzl.Core.Common.JsonEnvelope<T>`. Serialized with `camelCase` field names, `WhenWritingNull` omission, and relaxed UTF-8 escaping (so CJK paths and titles remain readable).

### Fields

| Field | Type | Always Present | Description |
| --- | --- | --- | --- |
| `schemaVersion` | `string` | Yes | Contract version, currently `"1.0"` |
| `command` | `string` | Yes | Invoked command name (e.g. `"doctor"`, `"run"`, `"status"`) |
| `ok` | `bool` | Yes | `true` only when `exitCode == 0` |
| `exitCode` | `int` | Yes | Matches process exit code verbatim |
| `timestampUtc` | `string` | Yes | ISO-8601 UTC timestamp |
| `summary` | `string` | Optional | Short human-readable summary (informational only) |
| `error` | `string` | On failure | Concise sanitized error message (no plaintext secrets) |
| `errorCode` | `string` | On failure | Stable machine-readable error identifier |
| `data` | `object` | Optional | Command-specific structured payload |

### Success Example

```json
{
  "schemaVersion": "1.0",
  "command": "status",
  "ok": true,
  "exitCode": 0,
  "timestampUtc": "2026-12-29T12:00:00Z",
  "summary": "state=running files=3/12 speed=12.4 MiB/s",
  "data": {
    "state": "running",
    "filesDone": 3,
    "filesTotal": 12
  }
}
```

### Failure Example

```json
{
  "schemaVersion": "1.0",
  "command": "run",
  "ok": false,
  "exitCode": 2,
  "timestampUtc": "2026-12-29T12:00:05Z",
  "error": "Another nwzl instance is already running (lock held).",
  "errorCode": "LOCKED"
}
```

> [!NOTE]
> Example payload fields under `data` are illustrative; run `nwzl schema --command <name>` to inspect the exact schema emitted by your installed build.

---

## 3. Semantic Exit Codes

Defined in `Nwzl.Core.Common.ExitCodes`.

| Code | Name | Meaning | Idempotent Retry? | Recommended Caller Action |
| ---: | --- | --- | --- | --- |
| `0` | `Ok` | Completed cleanly | N/A | Continue pipeline |
| `1` | `GenericError` | Unexpected runtime error | Maybe | Read `error`, `errorCode`, and tail events; escalate if persistent |
| `2` | `Locked` | `nwzl.lock` is held by another live process | No | Poll `nwzl status --json` or wait for completion; never delete lock |
| `3` | `AuthExpired` | Session/account token expired | No | Stop automation; ask human to refresh credentials |
| `4` | `QuotaExhausted` | Remote quota reached | No | Stop cleanly; resume after quota resets |
| `5` | `PartialFailure` | Batch finished with one or more failed items | Yes | Report failed entries; re-run to retry unfinished items |
| `6` | `NetworkError` | Network / proxy / lane failure | Yes (with backoff) | Run `nwzl lanes probe --json`; verify proxy health |
| `10` | `ConfigError` | Missing/malformed config or invalid flags | No | Validate against `config/nwzl.example.json` |
| `11` | `DependencyMissing` | Optional external tool missing (e.g. `ffmpeg`, `ffprobe`) | No | Install tool or set `NWZL_FFMPEG_DIR` / `ffmpegDir` |
| `130` | `Interrupted` | Cancelled via Ctrl-C or `nwzl stop` | Yes | Resume safely later from checkpoint |

---

## 4. Runtime Files & Crash-Safety Contract

All relative paths in `nwzl.json` resolve relative to the directory containing `nwzl.json`.

| File (Default) | Format | Semantics |
| --- | --- | --- |
| `status.json` | JSON | Atomically overwritten (`AtomicFile`: unique temp file + `WriteThrough` + `Flush(flushToDisk: true)` + retry move). Readers never observe half-written JSON. |
| `nwzl_events.jsonl` | JSON Lines | Append-only structured event log. Read tail safely with `nwzl status --tail <n> --json`. |
| `nwzl_state.json` | JSON | Per-file pipeline state (`files` map keyed by file ID). Crash-resumable. |
| `<dest>.dlstate.json` | JSON | Per-file block completion checkpoint (`size`, `blockSize`, `done[]`). Survives restarts. |
| `nwzl.lock` | Text (PID) | Exclusive handle lock. Automatically released by the OS on process exit or crash. |
| `stop.flag` | Sentinel | Created by `nwzl stop` to request graceful cancellation between blocks/files. |
| `download_archive.json` / `.csv` | JSON / CSV | Generated library download inventory. |
| `state/titles/` | Directory | Cached vision title outputs per file for idempotent re-runs. |
| `state/rename-log.json` | JSON | Audit log of renames applied by `nwzl title apply`. |
| `data/summaries.json` | JSON | Generated media summaries consumed by the player UI. |

---

## 5. Idempotency & Dry-Run Matrix

| Command | Dry-Run Flag | Idempotent? | Notes |
| --- | --- | --- | --- |
| `nwzl init` | — | Check target dir first | Scaffolds config workspace |
| `nwzl doctor` | — | Yes (read-only) | Safe to run before every job |
| `nwzl status` | — | Yes (read-only) | Safe to poll concurrently while `run` is active |
| `nwzl lanes list` | — | Yes (read-only) | Lists lanes and IP dedup groups |
| `nwzl lanes probe` | — | Yes (read-only) | Sends outbound probe via each lane |
| `nwzl lanes restart` | — | Safe with cooldown | Restarts optional `usque` proxy lanes only |
| `nwzl run` | `--dry-run` | Yes (resumable) | Skips completed files and blocks; honors `duplicates.json` |
| `nwzl stop` | — | Yes | Signals `stop.flag` and waits up to `--timeout <sec>` |
| `nwzl archive build` | — | Yes | Rebuilds archive JSON/CSV cleanly |
| `nwzl title run` | `--dry-run` | Yes (cached) | Reuses `state/titles` unless `--force` is set |
| `nwzl title apply` | `--dry-run` | Yes | Records every rename in `state/rename-log.json` |
| `nwzl title status` | — | Yes (read-only) | Summarizes pending/applied/cached counts |
| `nwzl manifest build` | — | Yes (`--incremental`) | Skips unchanged files unless `--force` is set |
| `nwzl serve` | — | Long-running | Loopback-only unless `--allow-lan` is explicitly supplied |
| `nwzl pipeline` | `--dry-run` | Yes | Chains archive, title, and manifest steps |

---

## 6. Schema Discovery

```powershell
# Full schema summary
nwzl schema

# Single command schema
nwzl schema --command doctor
nwzl schema --command run
```

Agents should prefer `nwzl schema` over hardcoding assumptions about optional `data` fields across future minor versions.
