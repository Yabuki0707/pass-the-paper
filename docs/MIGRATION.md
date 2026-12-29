# Migration Guide: Legacy Scripts (`pkdl` / Python / `serve.ps1`) -> `nwzl` (`pass-the-paper`)

This guide helps existing users migrate smoothly from older Python multi-lane download scripts, `pkdl` builds, and `serve.ps1` local players to the unified **.NET 10 `nwzl`** CLI.

---

## 1. What Changed

| Legacy Component | `nwzl` Equivalent | Improvement |
| --- | --- | --- |
| `multi_dl.py` / PowerShell wrappers | `nwzl run` | Pure .NET 10 binary; zero Python/PowerShell runtime dependency |
| `pkdl.json` | `nwzl.json` | Unified config covering downloader, lanes, title pipeline, manifest, and server |
| `newlinks_list.json` | `links.json` | Same `{ shareId, shareName, files: [{ id, name, size, ancestors }] }` schema |
| `pkdl_state.json` | `nwzl_state.json` | Same `{ files: { ... } }` format; legacy lowercase & PascalCase keys both read |
| `pkdl_events.jsonl` | `nwzl_events.jsonl` | Structured JSONL events surfaced by `nwzl status --tail <n> --json` |
| `pkdl.lock` | `nwzl.lock` | Exclusive PID lock automatically released on process exit/crash |
| `<file>.dlstate.json` | `<file>.dlstate.json` | **Directly compatible** block size formula & JSON layout |
| `TITLE_API_KEY` / `TITLE_API_BASE` / `TITLE_MODEL` | `NWZL_LLM_API_KEY` / `NWZL_LLM_BASE_URL` / `NWZL_LLM_MODEL` | New `NWZL_*` names preferred; legacy aliases remain supported |
| `FFMPEG_DIR` | `NWZL_FFMPEG_DIR` | `NWZL_FFMPEG_DIR` checked first, then `FFMPEG_DIR`, then `PATH` |
| Ad-hoc title scripts / inline prompts | `nwzl title run\|apply\|status` + `promptFile` | Externalized prompts (`config/prompt.example.md`), `--dry-run`, rename audit log |
| Separate manifest / sprite scripts | `nwzl manifest build --incremental` | Single-pass sprites, per-file fault isolation |
| `serve.ps1` | `nwzl serve` | Hardened Kestrel HTTP/HTTPS server (loopback-first, extension allowlist, path confinement) |

---

## 2. Step-by-Step Migration

### Step 1: Back Up Existing State
Copy your existing `pkdl.json`, `newlinks_list.json`, `duplicates.json`, `pkdl_state.json`, and any custom prompt/state folders into a safe backup directory before making changes.

### Step 2: Scaffold a Clean Workspace
```powershell
nwzl init --dir ./local --json
```
Or copy [config/nwzl.example.json](../config/nwzl.example.json) to `./local/nwzl.json`.

### Step 3: Map Legacy Config Fields & Secrets
1. Copy `shareId`, `outDir`, `lanes`, `usqueDir`, and `apiProxy` into `local/nwzl.json`.
2. Move plaintext LLM API keys and PFX passwords **out** of JSON and into environment variables:
   ```powershell
   $env:NWZL_LLM_API_KEY = "YOUR_API_KEY"
   $env:NWZL_SERVER_PFX_PASSWORD = "YOUR_PFX_PASSWORD"
   ```
3. Point `linksFile` to your existing `links.json` (renamed copy of `newlinks_list.json`).
4. Point `stateFile` to `nwzl_state.json` (renamed copy of `pkdl_state.json`) if resuming an active library.
5. Leave existing `<dest>.dlstate.json` files right next to partial downloads — `BlockPlanner` uses the exact same `256 KiB`–`4 MiB` block sizing rules, so interrupted transfers resume seamlessly.
6. Move custom title curation prompts into an external local file (modeled on [config/prompt.example.md](../config/prompt.example.md)) and set `titlePipeline.promptFile`.

### Step 4: Verify with `doctor`
```powershell
nwzl doctor --config ./local/nwzl.json --json
```
Confirm `exitCode` is `0` before launching downloads. If `exitCode` is `11` (`DependencyMissing`), set `NWZL_FFMPEG_DIR` or `ffmpegDir` for title/manifest features.

### Step 5: Dry-Run Each Stage
```powershell
# Downloader plan check
nwzl run --config ./local/nwzl.json --dry-run --json

# Title curation sample (first 5 items, no renames applied)
nwzl title run --config ./local/nwzl.json --dry-run --limit 5 --json

# Incremental manifest & single-pass sprites
nwzl manifest build --config ./local/nwzl.json --incremental --json

# Hardened loopback media player (replaces serve.ps1)
nwzl serve --config ./local/nwzl.json --host 127.0.0.1 --port 8080 --json
```

### Step 6: Switch Automation / AI Agents to `--json`
Update wrapper scripts or Agent prompts to:
- Pass `--json` to every `nwzl` command
- Branch on semantic exit codes (`0, 1, 2, 3, 4, 5, 6, 10, 11, 130`)
- Read [AGENTS.md](../AGENTS.md) and [docs/AGENT_CONTRACT.md](AGENT_CONTRACT.md)

---

## 3. Decommissioning Legacy Scripts

Once `nwzl doctor`, `nwzl run`, `nwzl pipeline`, and `nwzl serve` pass on your workspace:
- Stop running `serve.ps1` and remove any firewall rules you created solely for it.
- Keep your local `local/` directory, state files, certificates, and media strictly outside Git.
- Verify no old scripts still hold `nwzl.lock` or write to the same `status.json` concurrently.
