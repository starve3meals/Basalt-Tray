<div align="center">

<img src="assets/logo.svg" width="84" height="84" alt="Basalt Tray Logo" />

# Basalt Tray

**Zero-Dependency Native Windows System Tray Supervisor for the Basalt Local LLM Engine**

On-Demand VRAM Residency · Instant EN/中文 Bilingual UI · ComfyUI GPU Handoff · Minisign-Verified Atomic Upgrades & Rollback · OpenCode Dynamic Model Routing

[![Release](https://img.shields.io/github/v/release/starve3meals/Basalt-Tray?display_name=tag&cacheSeconds=300&style=flat-square&label=Release&color=0e8a6d)](https://github.com/starve3meals/Basalt-Tray/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-0078D4?style=flat-square)](https://github.com/starve3meals/Basalt-Tray)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8%20Built--in-512BD4?style=flat-square)](https://github.com/starve3meals/Basalt-Tray)
[![Dependencies](https://img.shields.io/badge/NuGet%20Dependencies-0-16a34a?style=flat-square)](./build.ps1)
[![Crypto](https://img.shields.io/badge/Security-Ed25519%20%2B%20BLAKE2b%20%2B%20SHA256-d97706?style=flat-square)](./src/Crypto.cs)
[![License](https://img.shields.io/badge/License-MIT-334155?style=flat-square)](./LICENSE)

[简体中文](./README.md) · **English**

</div>

---

## Interface Gallery

Native WPF flyout built to blend seamlessly into Windows 10 and Windows 11, structured into a **top Hero Model Card (with inline status pill and `Console ↗` shortcut) + dedicated 2-column Bento Hardware Telemetry cards (GPU VRAM & Host RAM)**. Features automatic OS locale detection (**English** by default on non-Chinese systems, with one-click **`中` / `EN`** hot-switching next to the footer version), automatic light/dark theme tracking, and full keyboard navigation (`Tab`, arrow keys, and `Esc`).

| Light Theme · Dual Hardware Telemetry | Dark Theme · System Theme Sync |
| :---: | :---: |
| <img src="assets/preview-light-en.png" width="380" alt="Basalt Tray English Light Flyout" /> | <img src="assets/preview-dark-en.png" width="380" alt="Basalt Tray English Dark Flyout" /> |

| Config Drift & New Weights Detection | One-Click Engine Rollback | Zero-Downtime Tray Hot Self-Update |
| :---: | :---: | :---: |
| <img src="assets/preview-config-light-en.png" width="252" alt="Config Drift and Unregistered Model Notice" /> | <img src="assets/preview-rollback-dark-en.png" width="252" alt="One-Click Basalt Version Rollback" /> | <img src="assets/preview-self-update-dark-en.png" width="252" alt="Seamless Tray Hot Self-Update" /> |

---

## Key Engineering Highlights

Running 30B+ local LLMs on a daily desktop workstation rarely fails at token generation—it fails at **VRAM contention with creative apps, tedious multi-model switching, risky binary upgrades, and orphaned background processes**. `Basalt Tray` distills local engine supervision into a single native executable:

### 1. Zero-Dependency Native Binary & Instant Bilingual UI
- **No SDKs, No NuGet, No Electron/WebView**: Compiles directly with the built-in Windows `.NET Framework 4.8` C# compiler (`csc.exe`) into a single self-contained native executable (`~240 KB`, zero satellite `.resources.dll` files). Adds zero listening ports and never proxies inference traffic.
- **Native English & Simplified Chinese Hot-Switch**: Automatically matches your Windows UI language on first launch (`English` on all non-`zh*` systems, `简体中文` on `zh*` systems), with a compact footer pill (**`中` / `EN`**) next to the version badge to toggle the entire UI, in-flight status summaries, and tray tooltips instantly without restarting or expanding the 4-row baseline height.

### 2. On-Demand VRAM Lifecycle & Dual-Track Telemetry
- **Lazy-Load Supervision (`--lazy`)**: Silently launches Basalt at sign-in with zero VRAM footprint, loading weights only when the first inference request arrives, and automatically unloading after `5 / 15 / 30 / 60 min` of inactivity (`/v1/unload`).
- **Multi-Source Hardware Metrics**: Combines `NVML` board-wide VRAM & temperature, per-process-tree `WDDM GPU Engine` dedicated VRAM deltas across physical adapters, and `GlobalMemoryStatusEx` host RAM telemetry. Before resuming from pause, it compares free VRAM against the measured release delta and prompts inline if headroom is tight.

### 3. Process Identity Anti-Spoofing & ComfyUI GPU Handoff
- **Kernel-Level Endpoint Verification**: Verifies executable path, process creation timestamp, `/v1/status` instance token, and same-PID loopback `web-port` listeners via `GetExtendedTcpTable` before issuing any control request (with built-in support for `//` JSONC comments and local `--api-key` / `--api-key-file` auth).
- **ComfyUI handoff** keeps tray controls disabled while the GPU mutex or `gpu-reservation.json` indicates a reservation. ComfyUI-MCP checks the queue, GPU activity and ownership of the pause. Basalt sizes the load using current VRAM. On a multi-model server, **Load pending** means the service can accept requests while the previous model waits to load. If the worker exits or ownership is unclear, check the handoff in ComfyUI-MCP.

### 4. Built-in Minisign Cryptography, Atomic Engine Rollback & Seamless Tray Self-Update
- **Cryptographically Verified Engine Upgrades**: Includes a self-contained C# implementation of `RFC 8032 Ed25519` + `RFC 7693 BLAKE2b-512` (Minisign) pinned to the official Basalt release public key, combined with single-handle `SHA-256` verification and pre-flight checks for NVIDIA driver major version, `uv.exe`, and disk space.
- **Managed Asset Preservation & One-Click Rollback**: Performs atomic file swaps inside the GPU mutex while preserving `FFmpeg` / `cuBLAS` DLLs, model weights, configs, and manual backups. Retains the 2 most recent managed upgrade backups for `SHA-256`-verified one-click rollback.
- **Zero-Downtime Tray Hot Self-Update**: Click `Basalt Tray · v1.6.1` in the footer to check for tray updates, verify archive `SHA-256` and assembly metadata, atomically swap the running executable in place, and hand off the singleton mutex via `--relaunch`—**without interrupting the running Basalt inference server**, while automatically syncing your installed OpenCode plugin.

### 5. Dynamic OpenCode Model Routing & Reasoning Variants
- Companion plugin [`opencode/basalt-tray.js`](./opencode/basalt-tray.js) hooks `experimental.model.resolve` so every OpenCode agent bound to `basalt/tray-follow` dynamically follows your preferred model in real time without restarting sessions.
- Automatically synchronizes context window limits, `image` / `video` input modalities, and `reasoning.supported_efforts` variants (including `basalt/tray-follow#<effort>`), failing closed rather than silently rerouting private prompts to cloud providers.

---

## Architecture & State Lifecycle

```mermaid
flowchart LR
    OC["OpenCode CLI<br/>(basalt-tray.js Router)"] -- "Read-only models.json" --> Store[("%LOCALAPPDATA%\BasaltTray<br/>Prefs · Catalog · State")]
    Tray["Basalt Tray<br/>(Native WPF Supervisor)"] -- "Atomic Catalog & Telemetry" --> Store
    OC -- "OpenAI API (:17891/v1)" --> Engine["Basalt Inference Engine<br/>(API Port + Loopback web-port)"]
    Tray -- "Verified PID · /v1/status<br/>/v1/load · /v1/unload · /pause · /wake" --> Engine
    Comfy["ComfyUI-MCP<br/>(GPU Workflow)"] -. "Local GPU Mutex &<br/>gpu-reservation.json" .- Tray
    GH["GitHub Official Releases<br/>(Basalt & Basalt-Tray)"] -- "HTTPS + Minisign Ed25519<br/>+ Single-Handle SHA-256" --> Tray
```

```mermaid
stateDiagram-v2
    [*] --> Offline: Not Running / Offline (Red)
    Offline --> Standby: Silent Sign-in Launch (--lazy) / Manual Start
    Standby --> Ready: First Request Arrives / Manual Load
    Ready --> Standby: Idle Timeout Auto-Unload (/v1/unload)
    Ready --> Busy: Generating or Switching Weights (Blue)
    Busy --> Ready: Generation Complete (Reset Idle Timer)
    Ready --> Paused: Pause Drains Active Jobs & Frees VRAM (Amber)
    Standby --> Paused: Pause Blocks New Loads (Amber)
    Paused --> Ready: Headroom Check Passed, Resume (/wake)
    Ready --> Handoff: ComfyUI-MCP Acquires GPU Lock (Purple)
    Handoff --> Ready: Handoff Released & Previous Model Restored
```

---

## Quick Start

### Prerequisites
- **OS**: Windows 10 or Windows 11 x64 (`.NET Framework 4.8` is pre-installed)
- **Engine**: Local Basalt installation (verified with `v0.10.0` – `v0.11.0+`) configured with `"lazy": true` and `"max-loaded-models": 1` in `basalt_config.json`

### Option A: Prebuilt Release (Recommended)

1. Download `BasaltTray-v1.6.1-windows-x64.zip` from [**Releases**](https://github.com/starve3meals/Basalt-Tray/releases/latest) (verify against `SHA256SUMS.txt` if desired) and extract it to a permanent folder (e.g., `D:\Basalt-Tray`).
2. If your Basalt engine is installed outside the default `D:\Basalt` path, configure `paths.json` first (see [Configuration & Custom Paths](#configuration--custom-paths)).
3. Register user-level shortcuts and launch the tray supervisor via PowerShell:

```powershell
$exe = Join-Path $PWD 'BasaltTray.exe' # Use 'bin\BasaltTray.exe' when building from source
$p = Start-Process -FilePath $exe -ArgumentList '--install-links' -PassThru -Wait -WindowStyle Hidden
if ($p.ExitCode -ne 0) { throw 'Shortcut verification failed; check Startup/Start Menu for conflicting items.' }
Start-Process -FilePath $exe -ArgumentList '--login' -WindowStyle Hidden
```

### Option B: Build from Source (Zero External Tooling)

No Visual Studio or external SDK installation required—run directly in Windows PowerShell:

```powershell
git clone https://github.com/starve3meals/Basalt-Tray.git
Set-Location .\Basalt-Tray

# Compile and execute the isolated test suite (530+ assertions)
.\build.ps1 -Test

# Install Start Menu / Startup shortcuts and start the tray supervisor
Start-Process -FilePath .\bin\BasaltTray.exe -ArgumentList '--install-links' -Wait -WindowStyle Hidden
Start-Process -FilePath .\bin\BasaltTray.exe -ArgumentList '--login' -WindowStyle Hidden
```

---

## Configuration & Custom Paths

Out of the box, `Basalt Tray` uses the following defaults with **zero configuration required** when matching this layout:

| Component | Default Path / Endpoint | Description |
| --- | --- | --- |
| Basalt Root | `D:\Basalt` | Resolves `bin\basalt.exe`, `basalt_config.json`, `models\`, and `backups\` |
| API Port | `17891` | Primary inference & status port; separate loopback `web-port` is auto-discovered per PID |
| ComfyUI Handoff | `D:\ComfyUI-MCP\state\gpu-reservation.json` | Optional; gracefully ignored when ComfyUI-MCP is not present |
| GPU Mutex Name | `Local\ComfyUI_MCP_31bb_gpu` | Local-session cross-process lock acquired during engine swaps (`Local\` prefix enforced) |
| Local State Dir | `%LOCALAPPDATA%\BasaltTray` | Stores user preferences (`language.txt`, `idle-minutes.txt`), `paths.json`, `models.json`, optional `api-key.txt`, and fault summaries |

### Overriding Paths & Language (`paths.json` or Environment Variables)

To point `Basalt Tray` to a custom drive, port, or initial language, create `%LOCALAPPDATA%\BasaltTray\paths.json` (`//` line comments are supported):

```jsonc
{
  // Local drive absolute path to Basalt root (UNC network paths are rejected for security)
  "basaltRoot": "E:\\AI\\Basalt",
  // Basalt API port (1..65535)
  "port": 17891,
  // Optional initial UI language ("en-US" or "zh-CN"; interactive footer toggle saved in language.txt takes priority)
  "language": "en-US",
  // Optional ComfyUI-MCP handoff reservation file and Local\ mutex name
  "handoffPath": "E:\\AI\\ComfyUI-MCP\\state\\gpu-reservation.json",
  "gpuLockName": "Local\\ComfyUI_MCP_31bb_gpu"
}
```

Environment variables can also provide fallback overrides (**Path Precedence: `paths.json` > Environment Variables > Built-in Defaults**; **Language Precedence: `language.txt` > `paths.json` > `BASALT_LANG` > Windows UI Culture**):
- `BASALT_ROOT` -> overrides `basaltRoot`
- `BASALT_PORT` -> overrides `port`
- `BASALT_LANG` -> sets initial UI language (`en-US` / `zh-CN`)
- `COMFYUI_MCP_HANDOFF` -> overrides `handoffPath`
- `COMFYUI_MCP_LOCK` -> overrides `gpuLockName`

> **Local API Key Support**: When Basalt authentication is enabled, the tray automatically discovers credentials from `basalt_config.json` (`api-key` / `api-key-file`), the verified Basalt process command line, or `%LOCALAPPDATA%\BasaltTray\api-key.txt`, sending them strictly to verified `127.0.0.1` endpoints.

---

## Everyday Controls & OpenCode Integration

### Tray Badge Reference

| Badge | Status | Behavior & Available Actions |
| :---: | --- | --- |
| ⚪ **White** | **Standby** | Server online with 0 model VRAM; loads automatically on the next prompt or via **Load** |
| 🟢 **Green** | **Ready** | Model resident in VRAM; displays VRAM, host RAM, GPU temperature, and auto-unload countdown |
| 🔵 **Blue** | **Busy / Upgrading** | Running inference, switching weights, or applying an update; pausing waits for active generation to finish |
| 🟠 **Amber** | **Paused / External Pause** | New requests blocked and VRAM freed; supports manual takeover wakeup when externally paused without an active GPU lock |
| 🟣 **Purple** | **ComfyUI Handoff** | Shows GPU or queue activity, a pending model load, restoration, or a request to check the handoff. Older workers can still report a VRAM shortfall. |
| 🔴 **Red** | **Offline / Fault** | Start the engine with one click, check/apply offline engine updates, or inspect port identity conflicts |

### Setting Up OpenCode Dynamic Model Following (`basalt/tray-follow`)

1. Copy [`opencode/basalt-tray.js`](./opencode/basalt-tray.js) into `%USERPROFILE%\.config\opencode\plugins\basalt-tray.js` (future tray self-updates will keep this managed plugin synchronized automatically).
2. Add the virtual `tray-follow` entry under `providers.basalt.models` in your OpenCode config (do not define an engine model with the reserved alias `tray-follow`) and point your default model to `basalt/tray-follow`:

```json
{
  "model": "basalt/tray-follow",
  "providers": {
    "basalt": {
      "api": "openai-completions",
      "baseUrl": "http://127.0.0.1:17891/v1",
      "models": {
        "tray-follow": {
          "name": "Basalt · Follow Tray"
        }
      }
    }
  }
}
```

Switching the preferred model in the tray immediately routes subsequent prompts in the same OpenCode session to the newly selected model while propagating its context limit, `image` / `video` capabilities, and reasoning effort variants (e.g., `basalt/tray-follow#high`).

---

## Build, Verification & Release Packaging

```powershell
# Compile, run isolated C# unit tests, and render 2x light/dark UI snapshots into obj\previews (offline)
.\build.ps1 -CheckOnly

# Verify OpenCode dynamic routing and reasoning variant injection (requires Node.js >= 22.12)
node --test tests\Follow.mjs

# Build, run all tests, and generate dist\ release archive, tray-release.json, and SHA256SUMS.txt
.\build.ps1 -Test -Package
```

### CLI Flags
- `--login` silently reuses a verified engine at sign-in or starts Basalt with `--lazy`. After the new process starts listening, the tray waits for the first model to register. Other models can finish registering in the background. Only sign-in startup retries timeouts, early exits and transient connection failures, once after 2 seconds and once more after 4 seconds. Manual starts make one attempt. See `%LOCALAPPDATA%\BasaltTray\startup.log` for startup history.
- `--show`: Interactive Start Menu entry point; brings the existing tray flyout to the foreground if already running.
- `--install-links`: Creates verified `Basalt Tray.lnk` Start Menu and Startup shortcuts for the current user (seamlessly compatible with legacy `Basalt 本地模型.lnk` shortcuts; refuses to overwrite unrelated items).
- `--relaunch`: Internal handoff flag waiting for the previous tray instance to release its singleton mutex during hot self-update.

---

## Security & Privacy Boundary

- **Zero Telemetry & Zero Prompt Interception**: Opens no network listening ports and never proxies, logs, or inspects prompts, chat history, or credentials.
- **Explicit User-Initiated Networking Only**: Operates 100% offline during normal residency; connects over TLS 1.2+ strictly to allowlisted official GitHub Release endpoints (`jesdga95/basalt` and `starve3meals/Basalt-Tray`) **only when you explicitly click** check/update.
- **Defense-in-Depth Unpacking**: Enforces single-handle hash verification, path-traversal prevention, UNC remote path blocking, and NTFS reparse-point (symlink/junction) rejection across all update and config paths.

---

## License

Released under the [MIT License](./LICENSE). This repository contains original supervisor source code, vector artwork, and companion routing scripts only—excluding Basalt engine binaries, model weights, and third-party proprietary assets.
