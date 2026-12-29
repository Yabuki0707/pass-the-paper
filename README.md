<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# 拿我纸来 · `pass-the-paper` (`nwzl`)

### **电脑后台静音狂囤几个 T，半夜躺床上手机一划直接开冲**

*白话版：把网盘里乱七八糟的资源拖下来、去重、AI 看图改名、铺成带预览和一键打码的私人局域网影院。*  
*技术版：单一 `.NET 10` 二进制 · 零 Python/PS · 零外部 NuGet · 多出口自愈下载 · Kestrel Range 流服务 · Agent-First `--json` 契约。*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e?style=for-the-badge)](LICENSE)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![Zero Python](https://img.shields.io/badge/Runtime-Zero%20Python%20%2F%20PS-0ea5e9?style=for-the-badge)](docs/ARCHITECTURE.md)
[![Kestrel HTTPS](https://img.shields.io/badge/LAN%20Player-Kestrel%20HTTPS-10b981?style=for-the-badge)](docs/SECURITY.md)
[![CI](https://img.shields.io/badge/CI-dotnet%20test-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

**中文** | [English](README.en.md)

</div>

```text
╔══════════════════════════════════════════════════════════════════════════════╗
║   ____   _    ____ ____    _____ _   _ _____   ____   _    ____  _____ ____  ║
║  |  _ \ / \  / ___/ ___|  |_   _| | | | ____| |  _ \ / \  |  _ \| ____|  _ \ ║
║  | |_) / _ \ \___ \___ \    | | | |_| |  _|   | |_) / _ \ | |_) |  _| | |_) |║
║  |  __/ ___ \ ___) |__) |   | | |  _  | |___  |  __/ ___ \|  __/| |___|  _ < ║
║  |_| /_/   \_\____/____/    |_| |_| |_|_____| |_| /_/   \_\_|   |_____|_| \_\║
║                                                                              ║
║   PC 端多出口拉满宽带   ──▶   AI 挑帧治好乱码文件名   ──▶   手机连 Wi-Fi 秒拖开看 ║
╚══════════════════════════════════════════════════════════════════════════════╝
```

---

## 这玩意到底有多爽？

> **先叠甲**：仓库里**没有一片资源、没有一条链接、没有一个号、没有一根梯子**。你看到的只有一套把“囤货 → 洗名 → 关灯刷库”打磨到发疯的开源工具链。

### 你以前怎么刷？
- 分享链接里躺着几百部，文件名全是 `xxx.site@tg@9981_final_v2.mp4`——**开盲盒呢？**
- 硬盘悄悄吃进一堆一模一样的重复件，删吧怕删错，不删白占几十 G。
- 手机连电脑？不是装一堆臃肿 App，就是卡得进度条转圈圈；家里来人屏幕一亮，**当场社会性死亡**。

### 装上 `nwzl` 之后：
1. **电脑当闷声发财的囤货机**——丢进去链接表，它拉起多路代理隧道分片并发狂飙；断流自动续、限流自动冷、重复自动跳、登录炸了立刻刹停不狂砸接口、日流量烧干加 `--stop-on-quota` 准时收工。
2. **AI 帮你把盲盒拆明白**——`ffmpeg` 扫全片挑画面变化最大的帧（专门照顾下半屏字幕区），拼图丢给视觉大模型，不管你接云端还是本地 Ollama/vLLM，**坏 1 条片跳过 1 条，绝不连坐整批**；跑 `--dry-run` 一分钱 token 不烧。
3. **手机躺床上连 Wi-Fi 秒变私人影院**——不用装 App，浏览器直接开；进度条拖哪儿出哪儿的雪碧图缩略图，Kestrel 原生 `Range / 206` 秒切秒播；顶栏**一键隐私模糊**，推门进来瞬间变马赛克艺术展；收藏/历史/续播全留你自己手机浏览器里。

---

## 硬核底牌（给技术佬看，吃瓜群众直接滑到下面抄命令）

```mermaid
flowchart LR
    A["links.json + duplicates.json"] --> B["Multi-Lane Engine (usque + Account Pool)"]
    B --> C["Resumable Chunks (.dlstate.json)"]
    C --> D["ArchiveBuilder (JSON + UTF-8 BOM CSV)"]
    D --> E["TitlePipeline (Grayscale Motion + Vision LLM)"]
    E --> F["ManifestBuilder (long + Single-Pass Tile)"]
    F --> G["Kestrel HTTPS Server (Range 206 + Allowlist)"]
    G --> H["Mobile / Desktop UI (Privacy Blur + Shortcuts)"]
    B -.-> I["LaneGuard (IP Dedup + Decoupled Probe)"]
    C -.-> J["Atomic status.json + Structured jsonl"]
```

| 模块 | 干了什么硬活 | 关键工程指标 |
|---|---|---|
| **多出口下载器** `nwzl run` | 每次重试新建 `HttpRequestMessage`；逐块 `ReadAsync` 空闲超时；`5xx` 与 `429` 彻底分家；`16/4121/4122/4126/invalid_grant` 立即熔断队列 | 原子 `status.json`、`stop.flag` 优雅停机、核验进程名防 PID 复用、`seed_refresh_token` 只增不丢 |
| **隧道守护** `LaneGuard` | 只探测/重启启用的 `usque` 通道（绝不碰 `direct`）；出口 IP 去重；重启前校验进程名是 `usque`，起后实测 TCP 就绪 | `ProbeOk` 与下载 `Cooling` 状态解耦，权重缩放调度 + 冷却实时回写监控 |
| **归档去重** `nwzl archive` | 解析 `duplicates.json` 把跳过项如实记成 `skipped_duplicate`；沿 `rename-log.json` 追踪改名链；缓存 `ffprobe` `creation_time` | RFC-4180 转义 + UTF-8 BOM CSV，Excel 双击不乱码 |
| **AI 起名** `nwzl title` | 灰度帧差分评分抓字幕关键帧；OpenAI 兼容接口（可留空 Key 连本地）；`401/403` 即停、`429/5xx` 退避重试 | 逐文件异常隔离 + 单条完成即原子缓存 + `--apply-only` + `--dry-run` 默认零消耗 |
| **清单索引** `nwzl manifest` | 全程 `long` 不怕大文件溢出；纯内容字节指纹 + 确定性无碰撞 ID；单遍 `ffmpeg` `tile` 拼雪碧图；标记 `HEVC` 兼容性 | 增量模式严格检查 `cached.Ok`，绝不把坏片洗白成 `ok: true`；自动清理过期图片 |
| **局域网影院** `nwzl serve` | 基于 ASP.NET Core Kestrel：HTTP/1.1 Keep-Alive、HTTPS HTTP/2、`Range 206`、并发限流 `503` | 不加 `--allow-lan` 拒绝绑 `0.0.0.0`；严格白名单拦死 `.dlstate.json` / `.env` / `.json` / `.pfx` / `.log` / 隐藏文件 / 路径穿越 / ADS；全套安全响应头 |
| **体积与依赖** | **单一 `.NET 10` 解决方案，零 Python，零 PowerShell，零 `System.Drawing`** | 核心与 CLI **零外部 NuGet 依赖**（按需调用系统 `ffmpeg`/`ffprobe` 与自带 `usque`） |

---

> [!IMPORTANT]
> ### 懒得敲命令？直接甩给 AI Agent 干活（Agent-First）
> 所有子命令统一带 **`--json`**（输出 `schemaVersion: "1.0"` 标准信封）和 **10 个语义化退出码**（`0/1/2/3/4/5/6/10/11/130`），外加 `nwzl schema` 自描述契约。Claude Code / Codex / Antigravity / Cursor / OpenCode 接上就能稳稳托管，不瞎猜报错、不误删文件、不爆 token。
>
> **复制这段话发给你的 Agent 就完事：**
> ```text
> 使用仓库 pass-the-paper 的 CLI 工具 nwzl，先读 AGENTS.md 与 docs/AGENT_CONTRACT.md。
> 全程加 --json 并按 exitCode 分支，严禁读取或打印密钥/账号池/证书，未经我同意别传 --allow-lan 或 --force。
> 先跑 nwzl init --dir ./local --json 和 nwzl doctor --config ./local/nwzl.json --offline --json，把缺的配置和环境变量报给我。
> ```

---

## 三分钟点火（Copy & Run）

```powershell
git clone https://github.com/Yabuki0707/pass-the-paper.git
cd pass-the-paper
dotnet build NaWoZhiLai.slnx -c Release

$nwzl = ".\src\Nwzl.Cli\bin\Release\net10.0\nwzl.exe"

# 1. 在 .gitignore 保护的 ./local 里初始化干净配置
& $nwzl init --dir .\local

# 2. 先离线体检（装没装 ffmpeg、盘够不够大、配置对不对）
& $nwzl doctor --config .\local\nwzl.json --offline

# 3. 电脑端一条龙：下载 -> 归档 -> AI 看图起名 -> 生成封面和雪碧图
& $nwzl pipeline --config .\local\nwzl.json

# 4. 关门，开手机！局域网一键起影院（可信 Wi-Fi 下使用）
& $nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan

# 想要手机端满血 HTTPS / HTTP/2：
$env:NWZL_SERVER_PFX_PASSWORD = "你的证书密码"
& $nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8443 --allow-lan --https-pfx .\local\lan-cert.pfx
```

手机连同一 Wi-Fi 打开 `http://<电脑局域网IP>:8080` —— 顶栏有**一键隐私模糊**，输入 `/` 秒搜，按 `R` 抽盲盒随机播放，拖进度条直接看雪碧图。

---

## 命令 & 退出码速查

| 命令 | 关键参数 | 一句话说明 |
|---|---|---|
| `nwzl init` | `--dir <path>` `--force` | 生成干净模板（配置/链接表/重复表/提示词） |
| `nwzl doctor` | `--offline` `--json` | 体检环境、代理、通道 IP 去重、账号（UID 脱敏）与磁盘 |
| `nwzl run` | `--dry-run` `--stop-on-quota` `--post-pipeline` | 多通道分片下载（配额撞墙加 `--stop-on-quota` 直接退 `4`） |
| `nwzl stop` | `--timeout <sec>` | `stop.flag` 礼貌收工，超时且核验进程名后才强杀 |
| `nwzl status` | `--tail <n>` | 查原子 `status.json`、锁状态与结构化事件 |
| `nwzl lanes` | `list` / `probe` / `restart --lane <name>` | 管理 `usque` 通道（绝不重启 `direct`） |
| `nwzl archive build` | `--json` | 产出 JSON + UTF-8 BOM CSV 档案（含 `skipped_duplicate`） |
| `nwzl title` | `run` / `apply` / `status` `--dry-run` `--preview-llm` `--apply-only` | 视觉 AI 洗文件名（`--dry-run` 默认零消耗） |
| `nwzl manifest build` | `--incremental` `--force` `--no-sprites` | 增量索引、封面、单遍雪碧图、兼容提醒与过期清理 |
| `nwzl serve` | `--host` `--port` `--allow-lan` `--https-pfx` | 加固版 Kestrel 私人影院（默认仅绑 `127.0.0.1`） |
| `nwzl pipeline` | `--dry-run` `--apply-only` `--no-sprites` | `run -> archive -> title -> manifest` 一条龙 |
| `nwzl schema` | `--command <name>` | 输出给 Agent 看的完整契约 |

**退出码**：`0` 搞定 · `1` 通用报错 · `2` 已有实例在跑 · `3` 登录过期（立刻停手）· `4` 日配额用干 · `5` 大部成功少量翻车 · `6` 网络/代理全挂 · `10` 参数/安全策略拒绝 · `11` 缺外部工具 · `130` 礼貌中断。

**环境变量**（密钥别往 JSON 里塞）：`NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_FFMPEG_DIR`。

---

## 坦白局：测过啥、没测啥

- **真刀真枪黑盒测过**：`.NET 10 Release` 0 警告编译、`185/185` 单测全绿、真 `ffmpeg` 造 H.264/HEVC/重复片/坏片跑 `manifest build`（含增量重跑保留坏片状态）、`archive build`、`title run`（`--dry-run` / `--apply-only` / 回环模拟视觉 API）、真 `nwzl.exe serve` 17 项越权/穿越/敏感后缀攻防与 `Range 206` 逐字节校验。
- **离线没法替你验真**：真实 PikPak 线上 `4126` 轮换、20G 日配额截断、多路真 `usque` 隧道并发测速、真 Chrome LevelDB 活态同步、外部真实视觉模型出词质量、手机端自签 HTTPS 证书信任。

---

## 传送门 & 协议

[AGENTS.md](AGENTS.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md)

只卖铲子，不带货。本仓库不包含任何媒体内容、分享链接、账号、代理或提示词；使用者须自行遵守当地法规与服务条款。[MIT License](LICENSE)。
