<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# 拿我纸来 · `pass-the-paper` (`nwzl`)

### **电脑后台静音狂囤几个 T，半夜躺床上手机一扫二维码直接开看**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1-f43f5e?style=for-the-badge)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Docker-0ea5e9?style=for-the-badge)](scripts/install.sh)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![CI](https://img.shields.io/badge/CI-Win%20%26%20Linux-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

**中文** | [English](README.en.md)

</div>

> **先叠甲**：仓库里**没有资源、没有链接、没有账号、没有代理**。只卖铲子，不带货。

---

## 这是干嘛的？（人话版）

把你囤在电脑或 NAS 里的视频，一条龙搞定：**多路下载 → 自动去重 → AI 看画面把乱码改成正经标题 → 修好播不了的视频 → 躺床上手机扫码直连看**。

不用折腾远程桌面，没有会员弹窗，不用在手机上装 App，也不用对着一堆 `20250918(3).mp4` 开盲盒。

---

## 外挂网盘，各家通吃（不重复造轮子）

很多网盘解析器已经做得很好了，我们没必要重写一遍，也方便你自由换工具：

- **自带能力**：开箱支持 **PikPak 分享** 和 **任意 HTTP/HTTPS 直链**。
- **其他网盘（夸克、百度、115、123、迅雷、UC 等）**：直接搭配 **[云析 YunX-Desktop](https://github.com/tidain/YunX-Desktop)** 或 **OpenList / AList** 等独立工具使用：
  1. **最省事（导出直链）**：在云析 / OpenList 里解析出下载链接，一行一条放进 `urls.txt`，交给 `nwzl` 后台全自动下完、整理好、挂进手机影院。
  2. **更省心（挂插件自动调）**：在配置里填一个本地小脚本或命令，遇到对应网盘域名时，`nwzl` 自动调用它拿直链并开下。

> 第三方解析工具与本仓库完全独立，请自行安装并遵守对方协议。

---

## 几个顺手的小巧思

- **终端直接吐二维码**：敲一行开服命令，黑框框里直接出二维码，手机一扫就进，不用手抄 IP 和端口。
- **防社死全套**：添加到手机桌面可伪装成 **计算器 / 笔记 / 阅读**；顶栏一键模糊打码；还能加一层 **密码锁**。
- **改名不丢期号、不砍尾巴**：自动保留 `第NN期 / 番外 / 预告` 等前缀，而且前缀**不占标题字数额度**；还能按目录名+期号/日期模板给没前缀的原始文件自动补前缀。
- **AI 帮你认片，但不污染文件名**：看抽帧帮你起好名字，可选额外生成标签放进网页筛选栏，文件名保持干净。
- **去重绝不手滑硬删**：按文件内容抓出真重复，**只移进 `.nwzl_trash/` 回收文件夹**并附带撤回清单，放心大胆扫。
- **黑屏老格式一键修好**：专治手机浏览器放不了的编码，先试转校验通过再替换，还自动留一份 `.bak` 原文件备份。
- **手机真手势 + 高光书签**：左右双击快进/快退 10 秒、长按 2 倍速、左滑亮度右滑音量、A-B 循环、书签记录，全部存在你自己手机里。
- **外挂字幕自动挂上**：同目录放 `.vtt` 或 `.srt` 就自动识别，`.srt` 打开时顺手帮你转好。
- **防重复下载**：已经改过名的文件有账本记录，下次重跑不会傻傻再下一遍。

---

## 怎么用？把下面这段丢给你的大肥鱼，然后躺着

不管你养的是 **大肥鱼（DeepSeek）**、**龙虾（OpenClaw）**，还是其他任何能跑命令的 **AI Agent**，直接复制这段话发给它就行：

```text
帮我把 pass-the-paper（nwzl）装好并跑起来：
https://github.com/Yabuki0707/pass-the-paper

先读仓库里的 AGENTS.md、docs/AGENT_CONTRACT.md 和 docs/SOURCES.md。
全程加 --json 按 exitCode 判断；别读别打印我的密钥、账号池、证书或 PIN；
需要开局域网（--allow-lan）、动盘改名/移垃圾/转码（--apply / --move-to-trash / --replace）之前先问我确认。

帮我：
1. 安装 nwzl，初始化到 ./local 并做一次离线体检，把缺的配置或环境变量报给我；
2. 等我把分享链接或云析/OpenList 导出的直链丢给你后，下载并整理进手机影院；
3. 我确认后开服，带密码锁和伪装标题，把二维码留给我扫码躺床看。
```

---

<details>
<summary><h2>🔧 技术与 AI Agent 专区（点击展开）</h2></summary>

*以下内容面向开发者与 AI Agent。单 `.NET 10` 解决方案 · 零 Python/PS · 零外部 NuGet · Windows / Linux / Docker。*

### 架构总览

```mermaid
flowchart LR
    S["IDownloadSource (pikpak / direct / external)"] --> B["Multi-Lane Engine (usque + Account Pool)"]
    B --> C["Resumable Chunks (.dlstate.json)"]
    C --> D["Archive + Dedupe (SHA-256 Trash) + Transcode (H.264)"]
    D --> E["TitlePipeline (Motion Scan + Vision LLM + Tags + PrefixFormat)"]
    E --> F["ManifestBuilder (Subtitles + Single-Pass Sprite)"]
    F --> G["Kestrel HTTPS / PWA / PIN / SRT->VTT / ASCII QR"]
    G --> H["Mobile Gestures + A-B Loop + Privacy Blur"]
```

### 外挂网盘解析桥接（`IDownloadSource` & `externalResolvers`）

详情见 [docs/SOURCES.md](docs/SOURCES.md)。

- **路由优先级**（`defaultSource: "auto"`）：最长匹配已启用 `externalResolvers.urlPrefixes` → 内置 `pikpak` → 兜底 `direct` HTTP(S)。
- **外部解析器配置示例**（`nwzl.json`）：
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
- **stdout JSON 契约**：退出码 `0` 并输出单个 JSON 对象：`{ "url", "fileName", "size", "supportsRange", "headers" }`。
- **安全约束**：参数严格经 `ProcessStartInfo.ArgumentList` 传递（无 Shell 拼接）；超时强杀进程树；错误消息自动脱敏 `env` 值、查询串与令牌；拒绝非 `http(s)` URL 与 CR/LF header 注入。
- **传输能力**：`HttpBlockFetcher` 逐请求转发清洗后的 `headers`（忽略 `Range`/`Host`/`Content-Length` 与 CR/LF，自定义 `User-Agent` 不重复），并对 `supportsRange: false`（含未知 `size`）提供单流顺序下载兜底；`nwzl run --from-file` 接入 `RenameMap` 与 `DuplicateMap` 防重下。

### 核心命令速查

| 命令 | 职责 | 关键工程特性 |
|---|---|---|
| `nwzl run` | `pikpak` 多通道下载 OR `--from-file` 多源直链下载 | 断流续传、`5xx`/`429` 区分、`4126` 熔断、`--stop-on-quota` 退 `4` (`QuotaExhausted`) |
| `nwzl sources` | `list` / `resolve` 管理 `pikpak` / `direct` / `external` | `ArgumentList` 零注入、超时杀树、脱敏报错 |
| `nwzl lanes` | 探测/重启启用的 `usque` 通道（不碰 `direct`） | Windows `netstat` + Linux `ss`/`lsof`/`/proc` 防 PID 复用 |
| `nwzl archive build` | 归档重复项与 `rename-log.json` 改名链 | UTF-8 BOM + RFC-4180 CSV |
| `nwzl title` | 视觉 AI 改名 + 可选非污染标签 + `undo` 回滚 | `preserveSeriesPrefixes`、`prefixFormat` 模板（兼容 `:00`/`:D2`/`:02d`）、前缀不占 `maxTitleLength` 预算、可选 `reasoningEffort`（如 `low`/`none`）、`title undo` 按批/链式倒序回滚 |
| `nwzl dedupe` | 字节指纹 + 全量 SHA-256 去重 + `restore` 还原 | 默认 dry-run，仅移 `.nwzl_trash/` + `dedupe-log.json`，`dedupe restore` 可一键按批/全量撤回 |
| `nwzl transcode` | 修复 HEVC/不兼容格式为 H.264/AAC MP4 `faststart` | 默认 dry-run，支持 `--hwaccel cpu\|auto\|nvenc\|qsv\|vaapi`（失败回退 `libx264`），临时编码 + `ffprobe` 校验通过再替换，`--replace` 留 `.bak` |
| `nwzl manifest build` | 增量索引、字幕发现、单遍雪碧图 | 摘要标题优先、自动清理过期缩略图 |
| `nwzl serve` | Kestrel HTTP/2 HTTPS + PWA 伪装 + `--pin` + `.srt→VTT` + ASCII QR | 禁未授权 `0.0.0.0`、常量时间 PIN + 防爆破 `429` + 服务端登出撤销 |

### 安装与手动运行（备查）

**Windows（PowerShell）**
```powershell
irm https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.ps1 | iex
```

**Linux（`x86_64` / `arm64`）**
```sh
curl -fsSL https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.sh | sh
```

**Docker / NAS 挂机**
```sh
cp docker-compose.yml local-compose.yml
docker compose -f local-compose.yml up -d
```

**典型调用链**
```powershell
nwzl init --dir .\local
nwzl doctor --config .\local\nwzl.json --offline

# 路线 A：直接吃云析 / OpenList 导出的直链列表
nwzl sources resolve --config .\local\nwzl.json --file .\local\urls.txt
nwzl run --config .\local\nwzl.json --from-file .\local\urls.txt --post-pipeline

# 路线 B：PikPak 分享一条龙（下载 -> 归档 -> AI 改名 -> 生成影院索引）
nwzl pipeline --config .\local\nwzl.json

# 安全整理（默认 dry-run）
nwzl dedupe --config .\local\nwzl.json          # 确认后加 --move-to-trash
nwzl transcode --config .\local\nwzl.json       # 确认后加 --apply

# 局域网开服（带密码锁 + 伪装 + 二维码）
$env:NWZL_SERVER_PIN = "你的密码"
nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan --pwa-disguise notes
```

**契约与环境变量**：所有命令支持 `--json`（`schemaVersion: "1.0"`）与 10 个语义退出码（`0/1/2/3/4/5/6/10/11/130`），可用 `nwzl schema` 动态查契约。环境变量：`NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_SERVER_PIN` · `NWZL_FFMPEG_DIR`。

### 从源码编译

```powershell
git clone https://github.com/Yabuki0707/pass-the-paper.git
cd pass-the-paper
dotnet build NaWoZhiLai.slnx -c Release
dotnet test NaWoZhiLai.slnx -c Release
```

### 测试边界（诚实声明）

- **已验证**：`.NET 10 Release` 编译、305 项单元测试、`windows-latest` + `ubuntu-latest` CI 矩阵、离线黑盒验收（二维码真实解码、PIN 防爆破、登出吊销、`.srt→VTT`、穿越拦截、`dedupe`/`restore`/`title undo`/`transcode`/`IDownloadSource`）。
- **离线无法代验**：真实 PikPak `4126` 轮换与 20G 配额截断、多路真 `usque` 吞吐、真 Chrome LevelDB 活态同步、外部视觉模型出词质量、手机端自签 HTTPS 信任、第三方解析工具长期稳定性。

### 详细文档

[AGENTS.md](AGENTS.md) · [docs/SOURCES.md](docs/SOURCES.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md)

</details>

---

<div align="center">

源码可用协议 **[MITNC-1.1](LICENSE)**（非 OSI 开源，条款见 [LICENSE](LICENSE)）· 外部解析工具须独立安装并遵守其各自协议。

</div>
