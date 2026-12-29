# Architecture (`pass-the-paper` / `nwzl`)

**拿我纸来 (`pass-the-paper`)** is a single-solution **.NET 10** application designed from the ground up to replace fragile, ad-hoc Python and PowerShell downloader/player scripts with an **Agent-first**, crash-safe, hardened media pipeline.

- **Runtime**: Pure .NET 10 (`net10.0`), zero Python runtime dependency, zero PowerShell runtime dependency.
- **Dependencies**: Zero external NuGet packages in `Nwzl.Core` and `Nwzl.Cli`; local HTTP/HTTPS serving uses the built-in `Microsoft.AspNetCore.App` Kestrel framework reference.
- **Optional External Tools**:
  - `ffmpeg` / `ffprobe` for video probing, frame contact sheets, thumbnails, and single-pass sprite sheets (located via `ffmpegDir` -> `NWZL_FFMPEG_DIR` / `FFMPEG_DIR` -> `PATH` -> common Windows package-manager paths).
  - `usque` proxy binaries for optional multi-egress proxy lanes.

---

## 1. Repository Layout

```text
NaWoZhiLai.slnx
├── AGENTS.md                 # Machine-first Agent handbook
├── README.md                 # Primary Chinese README
├── README.en.md              # English mirror README
├── config/                   # Sanitized example configs & prompt template
│   ├── nwzl.example.json
│   ├── links.example.json
│   ├── duplicates.example.json
│   └── prompt.example.md
├── docs/                     # Architecture, contract, security, migration
│   └── assets/banner.jpg
├── src/
│   ├── Nwzl.Core/            # Core library (no external NuGet deps)
│   │   ├── Accounts/         # Account pool & token store (BYO credentials)
│   │   ├── Common/           # AtomicFile, ExitCodes, JsonEnvelope, FfmpegLocator, ProcessProbe
│   │   ├── Config/           # NwzlConfig + environment variable overrides
│   │   ├── Download/         # BlockPlanner, BlockScheduler, HttpBlockFetcher, DownloadState, SpeedMeter
│   │   ├── Lanes/            # LaneRegistry, LaneHealth, LaneGuard
│   │   ├── Media/            # Archive, title curation, manifest & sprite pipeline
│   │   ├── Monitor/          # DownloadMonitor + JSONL events
│   │   ├── PikPak/           # API client
│   │   ├── Pipeline/         # FilePipeline, Supervisor, ShareLinks, DuplicateMap, RenameMap, SingleInstanceLock
│   │   └── Server/           # Hardened Kestrel HTTP/HTTPS local media player server
│   └── Nwzl.Cli/             # CLI executable (AssemblyName: nwzl)
├── tests/
│   └── Nwzl.Core.Tests/      # Unit & behavioral tests
└── web/                      # Static local player UI copied beside nwzl binary
```

---

## 2. End-to-End Pipeline

```mermaid
flowchart LR
    A["Links & Dup Map (links.json)"] --> B["Multi-Lane Engine (usque + Account Pool)"]
    B --> C["Atomic Block Download (.dlstate.json)"]
    C --> D["Archive Builder (JSON + CSV)"]
    D --> E["Vision Title Pipeline (ffmpeg + LLM)"]
    E --> F["Manifest & Single-Pass Sprites"]
    F --> G["Kestrel HTTPS Player (127.0.0.1)"]
    B -.-> H["LaneGuard Probe & IP Dedup"]
    C -.-> I["status.json & nwzl_events.jsonl"]
```

---

## 3. Core Subsystems

### 3.1 Configuration & Environment Overrides (`NwzlConfig`)
- Loads camelCase or case-insensitive JSON (`ReadCommentHandling.Skip`, `AllowTrailingCommas = true` for forgiving manual edits; official examples stay strict JSON).
- All relative paths resolve relative to the config file directory (`BaseDir`).
- Environment variables override file values so secrets stay out of disk configs:
  - `NWZL_API_PROXY` -> `apiProxy`
  - `NWZL_LLM_API_KEY` (legacy alias: `TITLE_API_KEY`) -> `titlePipeline.apiKey`
  - `NWZL_LLM_BASE_URL` (legacy alias: `TITLE_API_BASE`) -> `titlePipeline.baseUrl`
  - `NWZL_LLM_MODEL` (legacy alias: `TITLE_MODEL`) -> `titlePipeline.model`
  - `NWZL_SERVER_PFX_PASSWORD` -> `server.pfxPassword`

### 3.2 Multi-Lane Engine (`LaneRegistry`, `LaneHealth`, `LaneGuard`)
- Supports four lane kinds: `direct`, `usque` (local proxy), `worker` (URL prefix relay), and `vps`.
- **Egress IP Deduplication**: `LaneRegistry` groups lanes by observed `EgressIp` and dispatches blocks only to each IP group's `Primary` lane. Multiple local proxy ports sharing one upstream IP never multiply rate-limit pressure.
- **Health State Machine**: `LaneHealth` adjusts dispatch weight using an exponential moving average of observed throughput, clamped to `[0.05, 4.0]`.
- **Cooldown-Gated Restarts**: `LaneGuard` probes each lane's egress IP through that lane's proxy, requires consecutive probe failures before attempting restart, enforces per-lane restart cooldowns, and skips restarting `direct` lanes.

```mermaid
stateDiagram-v2
    [*] --> Unknown
    Unknown --> Healthy: Probe / block success
    Unknown --> Degraded: Transient failure
    Healthy --> Degraded: Failure below threshold
    Degraded --> Healthy: Success
    Degraded --> Cooling: Threshold reached / 403 / 429
    Healthy --> Cooling: Forced throttle cooldown
    Cooling --> HalfOpen: Cooldown elapsed
    HalfOpen --> Healthy: Probe / block success
    HalfOpen --> Cooling: Failure
    Cooling --> Dead: Manual / unrecoverable
```

### 3.3 Block Planner, Scheduler & Crash-Safe Resume
- **Block sizing (`BlockPlanner`)**: Picks block sizes between `256 KiB` and `4 MiB` aligned to `256 KiB` targeting `max(totalConns * 6, 16)` blocks — preserving compatibility with legacy `.dlstate.json` checkpoints.
- **Shared Queue Scheduling (`BlockScheduler`)**: Workers pull pending block indices from a shared queue; cooling lanes wait cleanly for recovery instead of exiting permanently or burning block retry budgets.
- **HTTP Range Verification (`HttpBlockFetcher`)**: Sends `Range: bytes=start-end` with `Accept-Encoding: identity`, verifies HTTP `206` plus exact `Content-Range` bounds, and constructs fresh request objects per attempt.
- **Atomic File Writes (`AtomicFile`)**: Writes JSON/state to a unique `<path>.<pid>.<guid>.tmp` file using `FileOptions.WriteThrough` and `Flush(flushToDisk: true)`, then moves with bounded retry — preventing partial files and writer-collision sharing errors.

### 3.4 Pipeline Supervisor & Deduplication
- `SingleInstanceLock` acquires an exclusive OS handle on `nwzl.lock` containing the PID; OS releases it automatically on crash.
- `DuplicateMap` maps duplicate file IDs (verified identical content) to a primary file ID so finished duplicates are skipped instead of re-downloaded.
- `stop.flag` enables cooperative, clean cancellation via `nwzl stop` (exit code `130`).
- `DownloadMonitor` maintains atomic `status.json` snapshots and append-only `nwzl_events.jsonl` logs.

### 3.5 Media Curation Pipeline (Archive, Title, Manifest)
- **Archive Builder (`nwzl archive build`)**: Exports normalized library inventories to `download_archive.json` and `download_archive.csv`.
- **Vision Title Pipeline (`nwzl title run|apply|status`)**: Extracts evenly spaced frames into contact sheets via `ffmpeg`, calls any OpenAI-compatible vision endpoint configured via `titlePipeline` + `NWZL_*` env vars, applies user-supplied external prompt templates (`promptFile`) and regex `namingRules`, caches state in `state/titles`, previews safely via `--dry-run`, and logs applied renames in `state/rename-log.json`.
- **Manifest & Single-Pass Sprites (`nwzl manifest build`)**: Runs `ffprobe` metadata extraction, generates thumbnails and sprite sheets in a single decoding pass (`spriteFrames`, `spriteCols`, `thumbnailWidth/Height`, `spriteWidth/Height`), supports `--incremental` and `--no-sprites`, and isolates per-file errors so one corrupt file never aborts the entire library build.

### 3.6 Hardened Kestrel Local Media Server (`nwzl serve`)
- Hosted in-process via `Microsoft.AspNetCore.App` Kestrel — replacing ad-hoc PowerShell HTTP servers.
- Defaults to loopback binding (`127.0.0.1:8080`). LAN exposure requires explicit `--allow-lan` (or `server.allowLan: true`).
- Optional TLS via `--https-pfx` / `server.httpsPfxPath` with password supplied via `NWZL_SERVER_PFX_PASSWORD`.
- Enforces `allowedExtensions`, `skipDirs` exclusion, strict path-root confinement, and `maxConcurrentRequests`.

---

## 4. Nine Classic Failures Eliminated

| # | Naive Script Failure | `nwzl` Design Fix |
| ---: | --- | --- |
| 1 | Reusing `HttpRequestMessage` across retries throws `InvalidOperationException` | Fresh request instance constructed on every attempt |
| 2 | Error `4126` / token refresh storms under concurrent workers | Synchronized refresh/auth failure handling instead of parallel retry stampedes |
| 3 | Aggressive 25s whole-body read timeout kills healthy slow lanes | Timeout semantics separated so slow-but-progressing downloads finish safely |
| 4 | HTTP `5xx` server errors misclassified as client throttling | Distinct classification separating server transients from CDN throttle responses |
| 5 | `LaneGuard` restart loops killing `direct` lanes with no proxy daemon | Only proxy-managed lanes (`usque`) are eligible for restart, gated by consecutive failures and cooldown |
| 6 | 32-bit `int` byte-count overflow on files larger than 2 GiB | 64-bit `long` byte accounting across planning, progress, and reporting |
| 7 | Duplicate share file IDs re-downloading identical gigabytes | `DuplicateMap` primary/duplicate tracking skips mirrors once primary succeeds |
| 8 | One unreadable/corrupt file's `ffprobe` error aborting manifest generation | Per-file fault isolation records the failure and continues the batch |
| 9 | Legacy `serve.ps1` security holes (wildcard bind, weak path checks, unencrypted exposure) | Hardened Kestrel server: loopback default, opt-in LAN, HTTPS PFX, extension allowlist, concurrency limit, path confinement |

---

## 5. Build & Test

CI runs on `windows-latest` with .NET 10 (`10.0.x`) via [.github/workflows/ci.yml](../.github/workflows/ci.yml):

```powershell
dotnet restore NaWoZhiLai.slnx
dotnet build NaWoZhiLai.slnx -c Release --no-restore
dotnet test NaWoZhiLai.slnx -c Release --no-build --verbosity normal
```
