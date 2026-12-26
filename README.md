<div align="center">

<img src="docs/assets/hero-banner.jpg" alt="UnityLab — Unity MCP Server & 0.1s Live Hot Reload" width="100%" />

<br />

### Free, open-source ~0.15s Live C# Hot Reload & Unity MCP Server.

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Unity](https://img.shields.io/badge/Unity-2021.3_%7C_Unity_6-111827.svg?logo=unity)](#requirements--docs)
[![Hot Reload](https://img.shields.io/badge/Hot_Reload-~0.15s_Live_C%23-10b981.svg)](docs/hot-reload.md)
[![MCP Tools](https://img.shields.io/badge/MCP-39_Tools-6366f1.svg)](docs/commands.md)
[![CI](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml/badge.svg)](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml)
[![Releases](https://img.shields.io/github/v/release/ngdinhanh/UnityLab?label=Release&color=0ea5e9)](https://github.com/ngdinhanh/UnityLab/releases)
[![UnityLab MCP server](https://glama.ai/mcp/servers/ngdinhanh/UnityLab/badges/score.svg)](https://glama.ai/mcp/servers/ngdinhanh/UnityLab)
[![As seen on Open Source Alternatives](https://www.opensourcealternatives.to/badge-osa.svg)](https://www.opensourcealternatives.to)

[![Indexed on TensorBlock MCP Index](https://mcp-index.tensorblock.co/v1/servers/github-ngdinhanh-unitylab-1bbffaab/badge.svg)](https://www.tensorblock.co/mcp/servers/github-ngdinhanh-unitylab-1bbffaab)

[Demos](#demos) · [Highlights](#highlights) · [Quick Start](#quick-start) · [Connect AI](#connect-your-ai) · [Website & Docs](https://ngdinhanh.github.io/UnityLab/) · [Support](SPONSORS.md)

</div>

---

## Overview

**UnityLab** gives Unity developers **two tools in one free Apache-2.0 package**:

1. **Standalone Live C# & Asset Hot Reload (~0.15s, no AI required)** — edit C#, Textures, Shaders, Spine, and JSON/TextAssets while in Play Mode without Domain Reload pauses or losing game state, plus **Compile Guard** and **Reload Profiler**. Use it purely as a free open-source Unity hot reload tool with zero AI setup.
2. **Optional Built-in Unity MCP Server** — connect **Claude Code**, **Codex**, **Gemini**, **Cursor**, or any MCP client directly to the Unity Editor to iterate, playtest, and verify games automatically.

## Highlights

- **⚡ Standalone Live Hot Reload (~0.15s)** — Hot-patch C# and Play-mode assets on save without losing Play state — works with or without AI (see [Hot Reload comparison](docs/hot-reload.md#comparison-with-other-unity-hot-reload-tools)).
- **🎮 Automated Playtesting** — Compile, play, interact with UI, assert state, and capture screenshots in one call.
- **🧠 Lightweight MCP** — `compact` **22-tool** default (+ `unity_tools` for all **39 tools**, or `UNITYLAB_MCP_PROFILE=full`).
- **🛡️ Production-Safe** — Safe scene/UI editing, clean `git status`, Editor-only, `127.0.0.1` local auth, and `30s` multi-agent turn queue recovery.
- **✨ Free & Open Source** — Zero setup `.unitypackage`, built-in `update` / `register` / `gh-release`, continuously updated under **Apache-2.0** (free for indie & commercial Unity Pro/Enterprise teams).

<p align="center">
  <img src="docs/assets/speed-comparison.png" alt="UnityLab Speed Comparison vs Standard Unity AI Loop" width="100%" />
</p>

<p align="center">
  <img src="docs/assets/features-overview.png" alt="UnityLab 6 Core Capabilities" width="100%" />
</p>

---

## Demos

### 1. Live Hot Reload (~0.15s, Play State Preserved)

Edit C# live without restarting Play Mode. Instant `file(line,col)` compiler errors come back in ~0.1s, and modified Textures, Shaders, and JSON/TextAssets refresh in memory right inside Play Mode.

<p align="center">
  <img src="docs/assets/demo-hotreload.gif" alt="UnityLab Live Hot Reload vs Standard Unity Domain Reload" width="100%" />
</p>

### 2. One-Shot Automated Playtesting (`scenario`)

Compile, Play, click UI, step deterministic frames, assert gameplay values, capture a screenshot, and read Console errors in **one single call** — even with Unity minimized or running headless in the background.

<p align="center">
  <img src="docs/assets/demo-scenario.gif" alt="UnityLab One-Shot Automated Playtesting Scenario Demo" width="100%" />
</p>

---

## Quick Start

### 1. Prebuilt `.unitypackage` *(Recommended — 2-Minute Setup)*

1. Download **`UnityLab-<version>.unitypackage`** from [**GitHub Releases**](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. In Unity, import via **Assets → Import Package → Custom Package…** (or double-click the file).
3. UnityLab installs its local tools automatically, keeps your repo clean via `.git/info/exclude`, and opens **Tools → UnityLab** — turn on **Hot Reload on Save** to use it standalone right away, or click **Auto-Connect** for 1-click AI MCP setup.

### 2. OpenUPM (`com.unitylab.bridge`)

```bash
openupm add com.unitylab.bridge
```
Or install from the [OpenUPM package page](https://openupm.com/packages/com.unitylab.bridge/) (`https://package.openupm.com`, scope `com.unitylab`).

### 3. From Source

```bash
git clone https://github.com/ngdinhanh/UnityLab.git
cd UnityLab
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml
node tools/unitylab.mjs install --game "C:\Projects\MyUnityGame"
```

---

## Connect Your AI

**Claude Code**
```bash
claude mcp add --scope user unity -- "%LOCALAPPDATA%\UnityLab\tools\unitylab.exe" mcp
```

**Claude Desktop** (`%APPDATA%\Claude\claude_desktop_config.json`)
```json
{
  "mcpServers": {
    "unity": {
      "command": "C:\\Users\\<YOU>\\AppData\\Local\\UnityLab\\tools\\unitylab.exe",
      "args": ["mcp"]
    }
  }
}
```

**OpenAI Codex CLI** (`~/.codex/config.toml`)
```toml
[mcp_servers.unity]
command = "C:/Users/<YOU>/AppData/Local/UnityLab/tools/unitylab.exe"
args = ["mcp"]
```

**Gemini CLI / Antigravity / Cursor / Windsurf**
```json
{
  "mcpServers": {
    "unity": {
      "command": "C:\\Users\\<YOU>\\AppData\\Local\\UnityLab\\tools\\unitylab.exe",
      "args": ["mcp"]
    }
  }
}
```

**VS Code (Copilot / MCP)** (`.vscode/mcp.json`)
```json
{
  "servers": {
    "unity": {
      "type": "stdio",
      "command": "C:\\Users\\<YOU>\\AppData\\Local\\UnityLab\\tools\\unitylab.exe",
      "args": ["mcp"]
    }
  }
}
```

> Agent playbook included at [`skill/unity-bridge/SKILL.md`](skill/unity-bridge/SKILL.md).

---

## Requirements & Docs

- **Unity Versions:** Unity **2021.3 LTS**, **2022.3 LTS**, and **Unity 6 (6000.x)**.
- **Platforms:**
  - **Windows 10/11 (x64):** Full support — standalone ~0.15s Live C# & Asset Hot Reload, zero-Node native Rust CLI (`unitylab.exe`), and all 39 MCP tools.
  - **macOS (Apple Silicon & Intel) & Linux:** Unity Editor Bridge, all 39 MCP tools, automated Playtesting, Roslyn analysis, and CLI via Node.js (`node tools/mcp.mjs`, CI-tested on `macos-latest` & `ubuntu-latest`). Native macOS/Linux C# Hot Reload detour porting is tracked in [Issue #1](https://github.com/ngdinhanh/UnityLab/issues/1).
- **Docs:** [Website](https://ngdinhanh.github.io/UnityLab/) · [Getting Started](docs/getting-started.md) · [Commands & MCP Tools](docs/commands.md) · [Scenarios](docs/scenarios.md) · [Hot Reload](docs/hot-reload.md) · [Multi-Session](docs/multi-session.md) · [FAQ](docs/faq.md) · [Security](SECURITY.md) · [Changelog](CHANGELOG.md) · [llms.txt](llms.txt)

---

## License & Support

Licensed under [**Apache-2.0**](LICENSE) — 100% free for personal, indie, and commercial games.

If UnityLab speeds up your workflow, starring the repo or [optionally supporting development](SPONSORS.md) is always appreciated.
