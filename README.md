<div align="center">

<img src="assets/logo.svg" width="84" height="84" alt="Basalt Tray Logo" />

# Basalt Tray

**零外部依赖的 Windows 原生系统托盘引擎管家 — 专为本机 Basalt 本地大模型打造**

按需显存驻留 · 中英双语即时热切换 · ComfyUI 跨进程显卡礼让 · Minisign 签名原子升级与回滚 · OpenCode 动态模型跟随

[![Release](https://img.shields.io/github/v/release/starve3meals/Basalt-Tray?display_name=tag&cacheSeconds=300&style=flat-square&label=Release&color=0e8a6d)](https://github.com/starve3meals/Basalt-Tray/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-0078D4?style=flat-square)](https://github.com/starve3meals/Basalt-Tray)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8%20Built--in-512BD4?style=flat-square)](https://github.com/starve3meals/Basalt-Tray)
[![Dependencies](https://img.shields.io/badge/NuGet%20Dependencies-0-16a34a?style=flat-square)](./build.ps1)
[![Crypto](https://img.shields.io/badge/Security-Ed25519%20%2B%20BLAKE2b%20%2B%20SHA256-d97706?style=flat-square)](./src/Crypto.cs)
[![License](https://img.shields.io/badge/License-MIT-334155?style=flat-square)](./LICENSE)

**简体中文** · [English](./README.en.md)

</div>

---

## 界面实拍

原生 WPF 悬浮面板跟随 Windows 10 / 11 系统浅色与深色主题实时切换，采用**置顶模型主控卡（内聚语义状态胶囊与 `管理台 ↗` 快捷入口）+ 独立双列 Bento 硬件遥测小卡（整卡显存 VRAM ∕ 系统内存 RAM）**分层架构；首次启动按系统显示语言自动匹配**简体中文 / English**（点击页脚版本号右侧 **`EN` / `中`** 微胶囊即可零重启即时热切换），支持全键盘方向键与 `Esc` 逐级导航。

| 浅色外观 · 双轨硬件遥测 | 深色外观 · 自适应系统主题 |
| :---: | :---: |
| <img src="assets/preview-light.png" width="380" alt="Basalt Tray 浅色主面板" /> | <img src="assets/preview-dark.png" width="380" alt="Basalt Tray 深色主面板" /> |

| 配置变更与新权重发现 | 引擎受管升级一键回滚 | 托盘自身零中断热自更新 |
| :---: | :---: | :---: |
| <img src="assets/preview-config-light.png" width="252" alt="配置变更与未登记权重提示" /> | <img src="assets/preview-rollback-dark.png" width="252" alt="Basalt 版本一键回滚确认" /> | <img src="assets/preview-self-update-dark.png" width="252" alt="托盘自身原位热更新" /> |

---

## 核心工程亮点

本地运行 30B+ 参数大模型时，最常见的痛点不是推理本身，而是**日常桌面工作流中的显存争用、多模型频繁切模、引擎升级丢配置以及后台幽灵进程**。`Basalt Tray` 以单文件级轻量体积将这些系统工程细节收敛进任务栏右下角：

### 1. 纯粹零依赖原生二进制与双语即时切换（Zero-Dependency Native & Bilingual UI）
- **无需安装额外 SDK 或 WebView 运行时**：完全基于 Windows 系统自带的 `.NET Framework 4.8` `csc.exe` 一步编译，零 NuGet 第三方包、零附属 `.resources.dll`、零新增监听端口、零推理流量代理。
- **中英双语零重启热切换**：首次运行自动跟随 Windows 系统显示语言（`zh*` 默认简体中文，其他国际语种默认 `English`）；点击面板底部版本号右侧 **`EN` / `中`** 微胶囊即可毫秒级切换全界面、在途更新摘要与托盘悬停提示，保持 4 行精简菜单基准高度零膨胀。

### 2. 按需显存驻留与精准双轨硬件遥测（On-Demand VRAM Lifecycle）
- **懒加载守护（`--lazy`）**：登录系统后静默拉起 Basalt 进入零显存占用的「待命」态，第一条推理请求抵达时才按需装入权重；支持 `5 / 15 / 30 / 60 分钟` 空闲自动卸载（`/v1/unload`）。
- **多源硬件指标融合**：结合 `NVML` 整卡显存与核心温度、进程树 `WDDM GPU Engine` 跨适配器专用显存精确差值，以及 `GlobalMemoryStatusEx` 主机物理内存监控。手动暂停排空后再次点击「恢复」前，自动比对当前可用显存与上次释放量，不足时内嵌确认防爆显存。

### 3. 进程身份防伪与 ComfyUI 单卡无抢占交接（Process Guard & GPU Handoff）
- **内核级端点核验**：发送任何控制请求或停止进程树前，严格交叉验证目标可执行路径、进程创建时间、`/v1/status` 实例令牌，并通过 `GetExtendedTcpTable` 动态识别同 PID 本机回环分离的 `web-port` 管理面（兼容含 `//` 注释的 `basalt_config.json` 与 `--api-key` / `--api-key-file` 本机鉴权）。
- **ComfyUI 交接**期间，托盘只读显卡互斥锁和 `gpu-reservation.json`，暂时禁用控制操作。新版 ComfyUI-MCP 先核对队列、显卡负载和暂停归属，再由 Basalt 按当前可用显存加载。托盘显示「等待显卡」或「恢复中」。多模型服务已恢复接收请求、原模型尚待补载时显示「等待加载」。若原执行进程退出或交接归属不明，托盘提示「待核对」，请在 ComfyUI-MCP 中检查。

### 4. 内置 Minisign 密码学验签升级、配额回滚与托盘无感热更新（Verified Upgrades & Hot Self-Update）
- **Basalt 引擎安全升级**：纯 C# 内置实现 `RFC 8032 Ed25519` + `RFC 7693 BLAKE2b-512`（Minisign 规范），固定官方公钥离线核验 `release.json.minisig`、受信任注释标签与单句柄 `SHA-256`，前置检查 NVIDIA 驱动主版本、`uv.exe` 与磁盘余量。
- **增量资产保护与一键回滚**：在显卡互斥锁保护下仅按受管清单备份并替换引擎文件，100% 保留 `bin\` 下的 `FFmpeg` / `cuBLAS` DLL、模型权重、配置文件及个人手工备份；自动留存最近 2 份受管升级备份，发现新版回归可经全量哈希复核一键回退。
- **托盘自身热更新**：点击面板左下角 `Basalt Tray · v1.6.1` 即可在线检查托盘更新，核验 `SHA-256` 与程序集标识元数据后原位原子替换并通过 `--relaunch` 互斥锁平滑交接重启，**全程不中断正在运行的 Basalt 服务**，并自动同步已安装的 OpenCode 插件。

### 5. OpenCode 实时选模跟随与推理档位透传（Dynamic OpenCode Routing）
- 配套插件 [`opencode/basalt-tray.js`](./opencode/basalt-tray.js) 利用 `experimental.model.resolve` 让所有绑定 `basalt/tray-follow` 的 Agent 实时跟随托盘首选模型切换，无需重开终端或改配置文件。
- 自动同步各模型的上下文窗口、`image` / `video` 多模态输入能力与 `reasoning.supported_efforts` 推理思考变体（支持 `basalt/tray-follow#<档位>`），本地模型离线或缺失时明确报错，绝不静默改投云端提供商。

---

## 系统协同架构与状态流转

```mermaid
flowchart LR
    OC["OpenCode CLI<br/>(basalt-tray.js 跟随路由)"] -- "只读订阅 models.json" --> Store[("%LOCALAPPDATA%\BasaltTray<br/>偏好 · 选模清单 · 状态标记")]
    Tray["Basalt Tray<br/>(原生 WPF 托盘管家)"] -- "原子写入选模与遥测" --> Store
    OC -- "OpenAI 兼容推理 (:17891/v1)" --> Engine["Basalt 本地推理引擎<br/>(API 端口 + 回环 web-port)"]
    Tray -- "身份防伪核验 · /v1/status<br/>/v1/load · /v1/unload · /pause · /wake" --> Engine
    Comfy["ComfyUI-MCP<br/>(单卡生图工作流)"] -. "Local GPU Mutex &<br/>gpu-reservation.json" .- Tray
    GH["GitHub Official Releases<br/>(Basalt & Basalt-Tray)"] -- "HTTPS + Minisign Ed25519<br/>+ 单句柄 SHA-256" --> Tray
```

```mermaid
stateDiagram-v2
    [*] --> Offline: 未启动 / 离线 (红)
    Offline --> Standby: 登录静默拉起 (--lazy) / 手动启动
    Standby --> Ready: 首条推理请求抵达 / 面板点选加载
    Ready --> Standby: 空闲超时自动卸载 (/v1/unload)
    Ready --> Busy: 推理执行或切换权重中 (蓝)
    Busy --> Ready: 推理完成 (重置空闲计时)
    Ready --> Paused: 点击「暂停」排空任务并释放显存 (橙)
    Standby --> Paused: 点击「暂停」封锁新加载 (橙)
    Paused --> Ready: 显存水位核验通过后「恢复」 (/wake)
    Ready --> Handoff: ComfyUI-MCP 持锁借用显卡 (紫)
    Handoff --> Ready: 生图结束归还显卡并按需恢复原模型
```

---

## 快速开始

### 环境前置要求
- **操作系统**：Windows 10 / Windows 11 x64（系统自带 `.NET Framework 4.8`）
- **推理引擎**：已部署本机 Basalt 引擎（已验证兼容 `v0.10.0` ~ `v0.11.0+`），并在 `basalt_config.json` 中保持 `"lazy": true` 与 `"max-loaded-models": 1`

### 方式一：下载预编译 Release（推荐）

1. 前往 [**Releases**](https://github.com/starve3meals/Basalt-Tray/releases/latest) 下载最新的 `BasaltTray-v1.6.1-windows-x64.zip`（可通过随附 `SHA256SUMS.txt` 校验完整性）并解压至固定目录（例如 `D:\Basalt-Tray`）。
2. 若你的 Basalt 未安装在默认路径 `D:\Basalt`，请先参阅下方 [自定义路径配置](#路径与环境配置) 创建 `paths.json`。
3. 在解压目录打开 PowerShell 注册当前用户快捷方式并启动托盘：

```powershell
$exe = Join-Path $PWD 'BasaltTray.exe' # 若从源码编译则为 'bin\BasaltTray.exe'
$p = Start-Process -FilePath $exe -ArgumentList '--install-links' -PassThru -Wait -WindowStyle Hidden
if ($p.ExitCode -ne 0) { throw '快捷方式核验未通过，请检查启动目录是否存在同名冲突项' }
Start-Process -FilePath $exe -ArgumentList '--login' -WindowStyle Hidden
```

### 方式二：零依赖源码一键构建

无需安装 Visual Studio 或任何第三方依赖包，在仓库根目录直接执行：

```powershell
git clone https://github.com/starve3meals/Basalt-Tray.git
Set-Location .\Basalt-Tray

# 编译并运行全套隔离单元测试（530+ 断言）
.\build.ps1 -Test

# 注册开始菜单/登录启动项并后台拉起托盘
Start-Process -FilePath .\bin\BasaltTray.exe -ArgumentList '--install-links' -Wait -WindowStyle Hidden
Start-Process -FilePath .\bin\BasaltTray.exe -ArgumentList '--login' -WindowStyle Hidden
```

---

## 路径与环境配置

开箱默认适配以下目录约定，本机符合默认布局时**零配置即用**：

| 组件 | 默认路径 / 地址 | 说明 |
| --- | --- | --- |
| Basalt 根目录 | `D:\Basalt` | 自动定位 `bin\basalt.exe`、`basalt_config.json`、`models\` 与 `backups\` |
| 服务监听端口 | `17891` | 主推理与状态端口；若配置了独立回环 `web-port` 将自动按 PID 发现 |
| ComfyUI 交接文件 | `D:\ComfyUI-MCP\state\gpu-reservation.json` | 可选；未安装 ComfyUI-MCP 时自动跳过交接检测 |
| GPU 互斥锁名 | `Local\ComfyUI_MCP_31bb_gpu` | 引擎升级切换与显存控制前遵循的本会话跨进程锁（仅接受 `Local\` 前缀） |
| 托盘本地状态目录 | `%LOCALAPPDATA%\BasaltTray` | 存放偏好设置（`language.txt`、`idle-minutes.txt`）、`paths.json`、`models.json`、可选 `api-key.txt` 与诊断摘要 |

### 自定义安装路径与初始语言（`paths.json` 或环境变量）

若你的 Basalt 安装在其他盘符或自定义端口，可新建 `%LOCALAPPDATA%\BasaltTray\paths.json`（支持 `//` 行注释）：

```jsonc
{
  // Basalt 引擎安装根目录（必填本机盘符绝对路径，出于安全隔离拒绝 UNC 网络路径）
  "basaltRoot": "E:\\AI\\Basalt",
  // Basalt API 端口（1 ~ 65535）
  "port": 17891,
  // 可选：初始默认界面语言（"zh-CN" 或 "en-US"；面板底部手动切换后的 language.txt 优先级更高）
  "language": "zh-CN",
  // 可选：ComfyUI-MCP 显卡交接状态文件与本会话 Local\ 互斥锁名称
  "handoffPath": "E:\\AI\\ComfyUI-MCP\\state\\gpu-reservation.json",
  "gpuLockName": "Local\\ComfyUI_MCP_31bb_gpu"
}
```

亦可通过环境变量提供环境级配置（路径优先级：**`paths.json` ＞ 环境变量 ＞ 默认值**；语言优先级：**`language.txt` ＞ `paths.json` ＞ `BASALT_LANG` ＞ Windows 系统语言**）：
- `BASALT_ROOT`：覆盖 `basaltRoot`
- `BASALT_PORT`：覆盖 `port`
- `BASALT_LANG`：指定初始界面语言（`zh-CN` / `en-US`）
- `COMFYUI_MCP_HANDOFF`：覆盖 `handoffPath`
- `COMFYUI_MCP_LOCK`：覆盖 `gpuLockName`

> **本机 API Key 鉴权兼容**：若 Basalt 启用了本地鉴权，托盘会自动从 `basalt_config.json`（`api-key` / `api-key-file`）、已核验的 Basalt 进程命令行参数或 `%LOCALAPPDATA%\BasaltTray\api-key.txt` 读取凭据，仅发往本机 `127.0.0.1` 已核验实例。

---

## 日常交互与 OpenCode 接入指南

### 托盘状态角标速查

| 角标颜色 | 运行状态 | 可执行操作与行为说明 |
| :---: | --- | --- |
| ⚪ **白** | **待命** | 服务在线但未占显存；客户端发来下一条消息时自动按需加载模型，亦可手动点 **加载** |
| 🟢 **绿** | **就绪** | 模型驻留显存；实时查看整卡显存、系统内存、GPU 温度与自动卸载倒计时，可随时切换模型或暂停 |
| 🔵 **蓝** | **工作中 / 升级中** | 正在推理、切换权重或应用版本更新；推理期间点击暂停将等待当前输出优雅收尾后再卸载 |
| 🟠 **橙** | **已暂停 / 外部暂停** | 已封锁新请求并释放显存；若由外部程序暂停且无交接锁占用，点击 **恢复 → 仍要恢复** 可手动接管唤醒 |
| 🟣 **紫** | **ComfyUI 交接** | 显示等待显卡、队列状态、等待加载、恢复中或待核对。旧版 MCP 按显存差额等待时仍可显示缺口 |
| 🔴 **红** | **离线 / 异常** | 引擎未启动时可一键 **启动服务** 或离线检查/升级 Basalt 版本；端口被非 Basalt 进程占用时阻断控制请求 |

### 多模型切换：「已加载」与「首选」
- 点击主卡片标题 **`模型名 ›`** 展开模型抽屉，悬停可查看完整模型 ID 与不可用原因。
- **已加载**：当前实际驻留显存的模型；**首选**：供 OpenCode `tray-follow` 路由跟随的目标模型。
- 当你在网页管理台修改了 `basalt_config.json`，或在 `models\` 目录放入了新的 `.basalt` 权重包但尚未登记时，**Basalt 服务管理** 行会自动亮起温和提醒，展开即可一键重启生效。
- 点击主卡右上角 **`管理台 ↗`** 一键打开 Basalt 网页管理端；点击面板底部 **`Basalt Tray · v1.6.1`** 可在线检查并热更新托盘自身，点击紧邻右侧的 **`EN` / `中`** 微胶囊可随时切换中英文界面。

### 配置 OpenCode 动态跟随（`basalt/tray-follow`）

1. 将 [`opencode/basalt-tray.js`](./opencode/basalt-tray.js) 复制到 `%USERPROFILE%\.config\opencode\plugins\basalt-tray.js`（此后托盘自更新会自动保持该插件同步）。
2. 在 OpenCode 配置的 `providers.basalt.models` 中添加虚拟跟随入口 `tray-follow`（请勿在 Basalt 引擎中使用同名别名），并将默认模型指向 `basalt/tray-follow`：

```json
{
  "model": "basalt/tray-follow",
  "providers": {
    "basalt": {
      "api": "openai-completions",
      "baseUrl": "http://127.0.0.1:17891/v1",
      "models": {
        "tray-follow": {
          "name": "Basalt · 跟随托盘"
        }
      }
    }
  }
}
```

配置完成后，在同一 OpenCode 会话中只需在托盘点选新模型，下一条提问即刻路由至新模型，并自动匹配其上下文长度、图像/视频输入模态与推理思考档位（如 `basalt/tray-follow#high`）。

---

## 构建、测试与发行打包

```powershell
# 仅执行构建与 C# 隔离单测，并在 obj\previews 输出 2x 高清明暗界面快照（不触碰真实引擎与外网）
.\build.ps1 -CheckOnly

# 验证 OpenCode 动态选模与推理变体注入逻辑（需 Node.js >= 22.12）
node --test tests\Follow.mjs

# 完整编译、跑通全部单测并生成 dist\ 发行归档、tray-release.json 清单与 SHA256SUMS.txt
.\build.ps1 -Test -Package
```

### 命令行启动参数
- `--login` 在系统登录时静默复用已有引擎，或以 `--lazy` 启动服务。新进程开始监听后，托盘会等待首个模型注册完成，其余模型可以继续注册。遇到启动超时、进程提前退出或短暂的连接故障，仅登录启动会在 2 秒、4 秒后各重试一次。手动启动只尝试一次，启动记录见 `%LOCALAPPDATA%\BasaltTray\startup.log`。
- `--show`：开始菜单交互入口，若托盘已运行则直接唤出主面板。
- `--install-links`：在当前用户「开始菜单」与「启动」目录核验并创建 `Basalt Tray.lnk` 快捷方式（自动兼容旧版 `Basalt 本地模型.lnk`，发现非本程序同名项时安全拒绝覆盖）。
- `--relaunch`：供托盘热自更新接力等待旧实例释放互斥锁的内部参数。

---

## 安全与隐私边界

- **零遥测与零数据截留**：不开启任何监听端口，不中转或记录任何大模型提示词、会话内容与 API 凭据。
- **按需受控联网**：日常驻留完全离线运行；**仅在用户主动点击**「检查更新 / 立即升级」时，通过 TLS 1.2+ 访问官方 GitHub Releases 白名单域名（`jesdga95/basalt` 与 `starve3meals/Basalt-Tray`）。
- **纵深防御解包**：所有更新包与路径配置均强制执行单文件句柄哈希校验、路径穿越拦截、UNC 远程路径阻断与 NTFS 重解析点（符号链接/挂载点）拒绝校验。

---

## 开源许可

本项目基于 [MIT License](./LICENSE) 开源发布。仓库仅包含原创托盘管控代码、矢量图形与配套路由脚本，不包含 Basalt 引擎二进制、模型权重或第三方专有资产。
