# Download Sources (`IDownloadSource`) & External Resolvers

`nwzl` (**拿我纸来 / `pass-the-paper`**) separates **multi-lane downloading, media curation, and playback** from **cloud-drive link parsing**.

Instead of rebuilding a dozen proprietary drive parsers inside `nwzl` (or mixing incompatible copyleft code into this `MITNC-1.1` repository), `v1.1.0` introduces the clean-room `IDownloadSource` abstraction (`src/Nwzl.Core/Sources/`).

---

## 1. Built-In Sources

| Source Name | Kind | Matches | Notes |
| --- | --- | --- | --- |
| `pikpak` | `pikpak` | `pikpak://`, `mypikpak.com` | Full built-in PikPak share flow (restore, own-copy cleanup, quota rotation, auth expiry halt) |
| `direct` | `direct` | `http://`, `https://` | Sends `HEAD` probe (falls back to `GET Range: bytes=0-0`) for size, `Accept-Ranges`, and RFC 5987 filename |
| `<custom>` | `external` | Configured `urlPrefixes` (or `--source <name>`) | Runs a user-supplied CLI resolver via `ProcessStartInfo.ArgumentList` (no shell interpolation) |

Routing priority in `auto` mode (`defaultSource: "auto"`):
1. Longest matching enabled `external` resolver `urlPrefixes`
2. Specialized built-in sources (`pikpak`)
3. Fallback `direct` HTTP(S)

---

## 2. Pairing with 云析 (`YunX-Desktop`), OpenList, or AList

Tools such as [YunX-Desktop (云析)](https://github.com/tidain/YunX-Desktop) (AGPL-3.0) already solve multi-drive link parsing (Quark, UC, Xunlei, Baidu, 139, 123, 115, Lanzou, Bilibili, etc.).

**License boundary**: `pass-the-paper` contains **zero** code from `YunX-Desktop` or any AGPL-3.0 project and does not bundle external parsers. You keep external tools completely separate and feed their outputs into `nwzl`:

### Option A — Feed Direct URLs (`direct` source)
Copy or export resolved `http://` / `https://` direct links into a plain text file (`urls.txt`, one URL per line, `#` comments allowed):

```powershell
# Inspect routing and remote headers without downloading
nwzl sources resolve --config ./local/nwzl.json --file ./local/urls.txt --json

# Dry-run download plan
nwzl run --config ./local/nwzl.json --from-file ./local/urls.txt --dry-run --json

# Download using nwzl's multi-lane engine, resume state, and optional post-pipeline
nwzl run --config ./local/nwzl.json --from-file ./local/urls.txt --post-pipeline --json
```

### Option B — Plug In a CLI Resolver (`external` source)
Configure `externalResolvers` in `nwzl.json` so `nwzl` invokes your own wrapper script, OpenList helper, or CLI resolver on demand:

```json
{
  "defaultSource": "auto",
  "externalResolvers": [
    {
      "name": "my-resolver",
      "executable": "python",
      "args": ["C:\\path\\to\\resolver.py", "{url}"],
      "urlPrefixes": ["https://pan.example.com/"],
      "timeoutSeconds": 30,
      "env": {},
      "enabled": true
    }
  ]
}
```

Security guarantees built into `ExternalResolverSource`:
- Arguments are passed strictly via `ProcessStartInfo.ArgumentList` (`UseShellExecute = false`). `{url}` is substituted verbatim as a single argument — **never shell-interpolated**.
- Strict timeout (`timeoutSeconds`, default 30s) kills the process tree on timeout or cancellation.
- Error messages mask `env` values, URL query strings, Bearer/Basic tokens, and JSON credential fields.
- Non-`http(s)` returned URLs and CR/LF header injection attempts are rejected.

---

## 3. External Resolver JSON Contract

The executable must exit `0` and print a single JSON object to `stdout`:

```json
{
  "url": "https://cdn.example.com/path/video.mp4",
  "fileName": "example_clip.mp4",
  "size": 104857600,
  "supportsRange": true,
  "headers": {
    "Referer": "https://pan.example.com/"
  }
}
```

| Field | Required | Notes |
| --- | --- | --- |
| `url` | Yes | Must be `http://` or `https://` |
| `fileName` | No | Sanitized against path traversal; falls back to URL basename |
| `size` | Yes (for ranged download) | Byte length (`> 0`). May be `0`/omitted when `supportsRange` is `false` (unknown-length single-stream download) |
| `supportsRange` | No (default `true`) | When `false`, `FilePipeline` falls back to single-stream sequential download (`FetchStreamAsync`) with lane rotation and link refresh |
| `headers` | No | Forwarded per request for both ranged and single-stream downloads. `Range`, `Host`, and `Content-Length` are ignored; keys/values with CR/LF are dropped; a custom `User-Agent` cleanly overrides the default without duplication |

---

## 4. Implementing a Custom C# `IDownloadSource`

Implement `Nwzl.Core.Sources.IDownloadSource`:

```csharp
public interface IDownloadSource
{
    string Name { get; }
    string Kind { get; }
    bool CanHandle(string input);
    Task<ResolvedDownload> ResolveAsync(SourceItem item, CancellationToken ct = default);
    Task<ResolvedDownload?> RefreshAsync(SourceItem item, ResolvedDownload previous, CancellationToken ct = default);
    Task ReleaseAsync(SourceItem item, ResolvedDownload resolved, CancellationToken ct = default);
}
```

Register it with `SourceRegistry.Register(source)` and pass items into `FilePipeline.RunAsync(source, items, ct)` or `ProcessSourceItemAsync(source, item, ct)`.
