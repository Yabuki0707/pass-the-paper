<div align="center">

![NWZL Banner](docs/assets/banner.jpg)

# 拿我纸来 · `pass-the-paper` (`nwzl`)

### **电脑后台静音狂囤几个 T，半夜躺床上手机一扫二维码直接开冲**

*白话版：把各路网盘直链和分享拖下来、指纹去重、AI 看图改名打标、一键修好播不了的 HEVC、挂载字幕，铺成带预览、手势、A-B 循环、口令锁和**桌面伪装+一键打码**的私人局域网影院。*  
*技术版：单一 `.NET 10` 解决方案 · Win/Linux/Docker · 零 Python/PS · 零外部 NuGet · `IDownloadSource` 多源扩展 · Kestrel HTTPS/PWA · Agent-First `--json` 契约 · **MITNC-1.1**。*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1%20(No%20Capture)-f43f5e?style=for-the-badge)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Docker-0ea5e9?style=for-the-badge)](scripts/install.sh)
[![Agent-First](https://img.shields.io/badge/Agent--First-JSON%20v1.0-f59e0b?style=for-the-badge)](AGENTS.md)
[![Zero Python](https://img.shields.io/badge/Runtime-Zero%20Python%20%2F%20PS-10b981?style=for-the-badge)](docs/ARCHITECTURE.md)
[![CI](https://img.shields.io/badge/CI-Win%20%26%20Linux-6366f1?style=for-the-badge)](.github/workflows/ci.yml)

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
║   多源拉满宽带   ──▶   AI 挑帧改名+去重修编码   ──▶   扫码秒开+伪装防社死     ║
╚══════════════════════════════════════════════════════════════════════════════╝
```

---

## `v1.1.0` 有多离谱？

> **先叠甲**：仓库里**没有一片资源、没有一条链接、没有一个号、没有一根梯子**。只卖铲子，不带货。  
> **再玩个大的**：本项目协议已切到 2026 年底爆火的 **[MITNC-1.1](LICENSE)（MIT + No Capture，非 OSI 开源，属于源码可用 Source-Available）**——**`NC` 不是“禁止商用”！** 个人、正常公司随便用、随便改、随便二开商用（含你把代码丢给 AI 助手做临时会话推理），唯独拒绝给“拿公共知识喂闭源大模型还搞不对称封锁”的被排除主体白嫖。

### 装上 `nwzl v1.1.0` 之后你能干嘛：
1. **电脑/NAS 当闷声发财的囤货机**——Windows、Linux（`x64`/`arm64`）、Docker 全支持；多路代理隧道分片并发、断流续传、登录炸了立刻刹停、`--stop-on-quota` 烧干日配额准时退 `4`（枚举名已修正为 `QuotaExhausted`）。
2. **`IDownloadSource` 多源扩展（不造第二个轮子）**——内置 `pikpak` + `direct`（直接吃 [云析 YunX-Desktop](https://github.com/tidain/YunX-Desktop) / OpenList / AList 导出的直链）+ `external`（无 Shell 拼接的通用外部解析器 JSON 协议）。**零 AGPL 代码污染，多网盘扩展权全归你。** 见 [docs/SOURCES.md](docs/SOURCES.md)。
3. **AI 把乱码盲盒拆明白，还不脏文件名**——`ffmpeg` 灰度运动评分挑字幕关键帧丢给视觉模型（云端或本地 Ollama/vLLM），顺带可选生成 **AI 多维标签** 写进 `manifest.json` 供首页芯片筛选；坏 1 条跳 1 条，`--dry-run` 默认一分钱 token 不烧。
4. **治好强迫症与黑屏转圈**——`nwzl dedupe` 靠纯字节指纹 + 全量 SHA-256 揪出真重复件，**只移回收目录带 `dedupe-log.json` 撤回账本，绝不硬删**；`nwzl transcode` 专治 HEVC/老编码浏览器黑屏（先临时编码、`ffprobe` 校验通过才原子切换，`--replace` 留 `.bak`）。
5. **躺床上手机一扫直接开冲，防社死拉满**：
   - `nwzl serve --allow-lan` 终端直接吐出 **纯字符二维码**，手机扫一下就进，不用手敲 `192.168.x.x:8080`。
   - **PWA 桌面伪装**（`calculator` / `notes` / `reader` 图标和标题）+ 顶栏 **一键隐私模糊** + 可选 **`--pin` 口令锁**（`NWZL_SERVER_PIN`，常量时间比对 + 防爆破限流 `429` + `HttpOnly` 签名 Cookie）。
   - **手机真手势**：左右双击 `±10s`、长按 `2×` 倍速、左半屏划亮度、右半屏划音量。
   - **播放器进阶**：**外挂 `.vtt` / `.srt` 字幕自动挂载**（`.srt` 服务端实时转 WebVTT）、**A-B 循环**、**高光书签**（全留手机浏览器 `localStorage`）、`未看` / `4K` / `HEVC` / AI 标签筛选芯片。

---

## 一行安装 / Docker 部署

### Windows (PowerShell 5.1+)
```powershell
irm https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.ps1 | iex
```
### Linux (`x86_64` / `arm64`)
```sh
curl -fsSL https://raw.githubusercontent.com/Yabuki0707/pass-the-paper/main/scripts/install.sh | sh
```
> 两个安装脚本均会自动下载 `SHA256SUMS.txt` 并严格校验哈希，校验不过直接拒装。

### Docker / NAS（24 小时静音挂机）
```sh
cp docker-compose.yml local-compose.yml
# 挂载 ./local:/data，环境变量传 NWZL_SERVER_PIN / NWZL_LLM_API_KEY
docker compose -f local-compose.yml up -d
```

### 从源码编译
```powershell
git clone https://github.com/Yabuki0707/pass-the-paper.git
cd pass-the-paper
dotnet build NaWoZhiLai.slnx -c Release
```

---

## 三分钟点火（Copy & Run）

```powershell
nwzl init --dir .\local
nwzl doctor --config .\local\nwzl.json --offline

# 路线 1：PikPak 分享一条龙（下载 -> 归档 -> AI 改名/打标 -> 清单/字幕/雪碧图）
nwzl pipeline --config .\local\nwzl.json

# 路线 2：吃云析 / OpenList 导出的直链列表
nwzl sources resolve --config .\local\nwzl.json --file .\local\urls.txt
nwzl run --config .\local\nwzl.json --from-file .\local\urls.txt --post-pipeline

# 整理体检（均默认 dry-run，不乱动盘！）
nwzl dedupe --config .\local\nwzl.json                     # 加 --move-to-trash 移进回收目录
nwzl transcode --config .\local\nwzl.json                  # 加 --apply 转浏览器秒播 H.264

# 关门开手机！带口令锁 + 笔记伪装 + 终端二维码
$env:NWZL_SERVER_PIN = "你的口令"
nwzl serve --config .\local\nwzl.json --host 0.0.0.0 --port 8080 --allow-lan --pwa-disguise notes
```

---

## 硬核底牌（给技术佬看）

```mermaid
flowchart LR
    S["IDownloadSource (pikpak / direct / external)"] --> B["Multi-Lane Engine (usque + Account Pool)"]
    B --> C["Resumable Chunks (.dlstate.json)"]
    C --> D["Archive + Dedupe (SHA-256 Trash) + Transcode (H.264)"]
    D --> E["TitlePipeline (Motion Scan + Vision LLM + Tags)"]
    E --> F["ManifestBuilder (long + Subtitles + Single-Pass Tile)"]
    F --> G["Kestrel HTTPS / PWA / PIN / SRT->VTT / QR"]
    G --> H["Mobile Gestures + A-B Loop + Privacy Blur"]
```

| 命令 | 干了什么硬活 | 安全 / 工程指标 |
|---|---|---|
| `nwzl run` | `pikpak` 多通道分片下载 OR `--from-file` 多源直链下载 | 重试新建请求、`5xx`/`429` 分家、登录过期熔断、`--stop-on-quota` 退 `4` (`QuotaExhausted`) |
| `nwzl sources` | `list` / `resolve` 管理 `pikpak` / `direct` / `external` | 无 Shell 拼接（`ArgumentList`）、超时杀进程树、错误自动打码密钥与查询串 |
| `nwzl lanes` | 探测/重启启用的 `usque` 通道（绝不碰 `direct`） | Windows `netstat` + Linux `ss`/`lsof`/`/proc` 双栈核验进程名防 PID 复用 |
| `nwzl archive build` | 归档 `skipped_duplicate` 与改名链 | UTF-8 BOM + RFC-4180 转义 CSV |
| `nwzl title` | 视觉 AI 改名 + 可选非污染文件名标签 | 逐文件隔离 + 原子缓存 + `--dry-run` 默认零消耗 |
| `nwzl dedupe` | 纯字节指纹 + 全量 SHA-256 去重 | **绝不硬删**，只移 `.nwzl_trash/` + `dedupe-log.json` 可撤回 |
| `nwzl transcode` | 修复 HEVC/不兼容格式为 H.264/AAC MP4 `faststart` | 临时文件 + `ffprobe` 校验通过才原子切换，`--replace` 留 `.bak` |
| `nwzl manifest build` | 增量索引、字幕发现、单遍雪碧图、兼容徽章 | 严格检查 `cached.Ok`、摘要标题优先、自动清理过期图片 |
| `nwzl serve` | Kestrel HTTP/2 HTTPS + PWA 伪装 + `--pin` + `.srt→VTT` + 字符二维码 | 禁未授权 `0.0.0.0`、常量时间 PIN + 防爆破 `429`、严格白名单拦死敏感后缀/穿越/ADS |

---

> [!IMPORTANT]
> ### 懒得敲命令？直接甩给 AI Agent（Agent-First）
> 所有子命令统一 **`--json`**（`schemaVersion: "1.0"` 标准信封）+ **10 个语义化退出码**（`0/1/2/3/4/5/6/10/11/130`）+ `nwzl schema`。
>
> ```text
> 使用仓库 pass-the-paper 的 CLI 工具 nwzl（v1.1.0），先读 AGENTS.md、docs/AGENT_CONTRACT.md 和 docs/SOURCES.md。
> 全程加 --json 并严格按 exitCode 分支，严禁读取或打印密钥/账号池/证书/PIN，未经我确认别传 --allow-lan / --apply / --move-to-trash / --force / --replace。
> 先跑 nwzl init --dir ./local --json 和 nwzl doctor --config ./local/nwzl.json --offline --json，把缺的配置和环境变量报给我。
> ```

**退出码**：`0` 搞定 · `1` 通用报错 · `2` 实例锁占用 · `3` 登录过期（立刻停） · `4` 配额烧干（`QuotaExhausted`） · `5` 大部成功少量翻车 · `6` 网络/解析全挂 · `10` 参数/安全策略拒绝 · `11` 缺外部工具 · `130` 礼貌中断。

**环境变量**：`NWZL_API_PROXY` · `NWZL_LLM_API_KEY` · `NWZL_LLM_BASE_URL` · `NWZL_LLM_MODEL` · `NWZL_SERVER_PFX_PASSWORD` · `NWZL_SERVER_PIN` · `NWZL_FFMPEG_DIR`。

---

## 坦白局：测过啥、没测啥

- **已在本机与 CI 实测**：`.NET 10 Release` 编译、单元测试、`win-latest` + `ubuntu-latest` 双平台 CI 矩阵、独立 QA 黑盒验收（二维码真实解码检查、PIN 门禁防爆破、`.srt→VTT`、字幕穿越拦截、`dedupe` / `transcode`、`IDownloadSource` 直链与外部命令桥接）。
- **离线没法替你验真**：真实 PikPak 线上 `4126` 轮换、20G 日配额截断、多路真 `usque` 隧道吞吐、真 Chrome LevelDB 活态同步、外部视觉模型出词质量、手机端自签 HTTPS 证书信任、真实云析桌面端导出链路的长期稳定性。

---

## 传送门 & 协议

[AGENTS.md](AGENTS.md) · [docs/SOURCES.md](docs/SOURCES.md) · [docs/AGENT_CONTRACT.md](docs/AGENT_CONTRACT.md) · [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/SECURITY.md](docs/SECURITY.md) · [docs/MIGRATION.md](docs/MIGRATION.md)

只卖铲子，不带货。本仓库不包含任何媒体内容、分享链接、账号、代理或提示词；外部解析器（如云析/OpenList）须自行独立安装并遵守其各自协议。  
本仓库采用 **[MITNC-1.1（MIT + No Capture License，源码可用 / 非 OSI 开源）](LICENSE)**（`SPDX-License-Identifier: LicenseRef-MITNC-1.1`，协议文本源自 [the-shop/mitnc](https://github.com/the-shop/mitnc)）。`NC` 意为 **No Capture**（非禁止商用）——非排除主体可自由使用、修改与商用。
