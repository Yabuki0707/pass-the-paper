# Security & Privacy Policy

**拿我纸来 (`pass-the-paper` / `nwzl`)** is a bring-your-own-credentials, bring-your-own-proxies, bring-your-own-prompts tool. The public repository contains **no** real share IDs, **no** account credentials, **no** private proxy lists, **no** personal file paths, **no** private taxonomy/prompt libraries, and **no** media files.

---

## 1. Secret Management

Never place secrets in `nwzl.json`, command history snippets shared publicly, or Git commits. Use environment variables instead — `NwzlConfig.ApplyEnvironmentOverrides()` gives them precedence over JSON fields:

| Secret / Override | Environment Variable | Avoid Storing In |
| --- | --- | --- |
| LLM API Key | `NWZL_LLM_API_KEY` | `titlePipeline.apiKey` |
| HTTPS PFX Password | `NWZL_SERVER_PFX_PASSWORD` | `server.pfxPassword` |
| LAN Access PIN | `NWZL_SERVER_PIN` | `server.pin` / `--pin` |
| API Proxy URL | `NWZL_API_PROXY` | Hardcoded public configs |
| LLM Endpoint / Model | `NWZL_LLM_BASE_URL`, `NWZL_LLM_MODEL` | Shared config templates |

> [!CAUTION]
> Always store your working `nwzl.json`, `links.json`, `duplicates.json`, `prompt.md`, certificates (`*.pfx`, `*.pem`, `*.key`), `.env` files, and runtime state (`status.json`, `nwzl_state.json`, `nwzl_events.jsonl`, `state/`, `data/`, `downloads/`) outside Git tracking. The repository `.gitignore` blocks these patterns by default.

---

## 2. Local Media Server Hardening (`nwzl serve`)

Legacy ad-hoc PowerShell HTTP servers (`serve.ps1`) commonly expose directory traversal risks, bind all network interfaces by default, lack concurrency bounds, and serve unencrypted traffic. `nwzl serve` replaces them with an in-process **Kestrel** server configured defensively:

- **Loopback-First Binding**: Defaults to `127.0.0.1:8080`. Traffic never leaves the host unless you explicitly pass `--allow-lan` (or set `server.allowLan: true`).
- **Optional HTTPS**: Supply `--https-pfx <path>` and export `NWZL_SERVER_PFX_PASSWORD` to serve encrypted HTTPS locally or over a trusted LAN.
- **Extension Allowlist**: Only extensions listed in `server.allowedExtensions` (video formats such as `.mp4`, `.mkv`, `.webm`, `.mov`, etc.) are served as media.
- **Directory Exclusion**: Internal directories listed in `skipDirs` (`assets`, `data`, `tools`, `state`, `web`) are excluded from library scanning and media listing.
- **Path Confinement**: File requests are strictly confined to the configured library root / web root to prevent traversal (`../`).
- **Optional PIN Gate**: Set `NWZL_SERVER_PIN` (preferred over `--pin` or JSON). Uses SHA-256 + `FixedTimeEquals`, per-IP rate limiting (8 failed attempts / 60s → `429`), and `HttpOnly; SameSite=Lax` HMAC-SHA256-signed session cookies. Never accepts PINs in query strings or QR codes.
- **Subtitle Allowlist**: When `server.enableSubtitles` is `true`, only `.vtt` and `.srt` files strictly under `libraryRoot` are served (`.srt` converted on the fly to WebVTT with a 16 MB cap; same traversal/symlink/ADS guards as videos).
- **Concurrency Cap**: `server.maxConcurrentRequests` (default `64`) protects local CPU/disk I/O from runaway requests.

### Safe LAN Checklist
If you intentionally enable `--allow-lan`:
1. Configure a TLS certificate with `--https-pfx` + `NWZL_SERVER_PFX_PASSWORD`.
2. Restrict firewall rules to your trusted private subnet.
3. Verify `libraryRoot` contains only files you intend to serve.
4. Stop the server promptly when finished.

---

## 3. Bring-Your-Own Accounts & Proxies

- Your account pool directory (`accountPoolDir`, kept outside the repo) contains sensitive session credentials. Restrict filesystem permissions to your OS user account.
- Do **not** commit `tools/usque/`, proxy binaries, port maps, or egress IP logs.
- AI Agents operating `nwzl` must never read, print, or upload account pool files, certificates, or API keys (see [AGENTS.md](../AGENTS.md)).

---

## 4. Safe AI Title Curation

- Keep custom prompts in an external local file referenced by `titlePipeline.promptFile` (start from [config/prompt.example.md](../config/prompt.example.md)).
- Always preview renames before modifying files:
  ```powershell
  nwzl title run --config local/nwzl.json --dry-run --limit 5 --json
  ```
- Review `state/rename-log.json` to audit or roll back applied renames.

---

## 5. Pre-Release Hygiene Check

Before pushing commits or opening a pull request, verify your diff contains none of:
- API keys, tokens, cookies, passwords, or `.pfx`/`.pem`/`.key` files
- Real share IDs, email addresses, or personal machine paths
- Private channel names, real downloaded filenames, or screenshots of private media
- Unsanitized runtime logs (`nwzl_events.jsonl`, `status.json`, `download_archive.*`)

---

## 6. Responsible Use & Reporting Vulnerabilities

Use `nwzl` solely with content, accounts, proxies, and API endpoints you are authorized to access, in accordance with applicable laws and upstream terms of service.

If you discover a security issue (such as path traversal, secret leakage in logs/JSON envelopes, or unsafe server binding), report it privately through the repository's security advisory channel rather than posting exploit details in a public issue.
