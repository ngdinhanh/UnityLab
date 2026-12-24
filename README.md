<div align="center">

<img src="docs/assets/hero-banner.jpg" alt="UnityLab — Unity MCP Server & 0.1s Live Hot Reload" width="100%" />

<br />

**Free, Open-Source Unity MCP Server & Sub-Second Live Hot Reload for AI Coding Agents**

Connect **Claude Code**, **OpenAI Codex**, **Gemini**, **Antigravity**, **Cursor**, **Windsurf**, and **VS Code** directly to the Unity Editor — edit C# with **~0.1–0.2s** live Hot Reload, run automated Play-mode scenarios with screenshots, and edit scenes safely without touching the mouse.

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Unity](https://img.shields.io/badge/Unity-2021.3_%7C_Unity_6-111827.svg?logo=unity)](#requirements)
[![MCP Tools](https://img.shields.io/badge/MCP-39_Tools-6366f1.svg)](docs/commands.md)
[![CI](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml/badge.svg)](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml)
[![Releases](https://img.shields.io/github/v/release/ngdinhanh/UnityLab?label=Release&color=0ea5e9)](https://github.com/ngdinhanh/UnityLab/releases)

[Demos](#demos) · [Quick Start](#quick-start) · [Connect AI](#connect-your-ai) · [Docs](docs/getting-started.md) · [Support](SPONSORS.md)

</div>

---

## Demos

### Live Hot Reload (~0.15s, Play State Preserved)

Edit C# in Debug or Release mode without waiting 8–20s for Domain Reload. Instant compiler errors return in ~0.1s, and modified Textures, Shaders, and JSON/TextAssets also hot-reload during Play Mode.

<p align="center">
  <img src="docs/assets/demo-hotreload.gif" alt="UnityLab Live Hot Reload vs Standard Unity Domain Reload" width="100%" />
</p>

### One-Shot Automated Playtesting (`scenario`)

Compile, enter Play Mode, simulate UI clicks & input at deterministic 60 FPS, assert state, capture screenshots, and read Console errors in **1 tool call** — even with Unity minimized or headless.

<p align="center">
  <img src="docs/assets/demo-scenario.gif" alt="UnityLab One-Shot Automated Playtesting Scenario Demo" width="100%" />
</p>

<details>
<summary>🎬 Full HD demo video &amp; example <code>scenario</code> command</summary>

- Watch or download [`docs/assets/unitylab-demo.mp4`](docs/assets/unitylab-demo.mp4)

```bash
unitylab scenario --steps '[
  {"play": true},
  {"time": {"fixed": 60, "seed": 42}},
  {"wait": {"frames": 5}},
  {"click": "Canvas/HUD/StartButton"},
  {"wait": {"until": "GameManager.Instance.IsPlaying", "timeout": 3}},
  {"eval": "Player.Instance.Health", "expect": "100"},
  {"shot": "play-start.png"},
  {"stop": true}
]'
```

</details>

---

## What It Does

<p align="center">
  <img src="docs/assets/speed-comparison.png" alt="UnityLab Speed Comparison vs Standard Unity AI Loop" width="100%" />
</p>

<p align="center">
  <img src="docs/assets/features-overview.png" alt="UnityLab 6 Core Capabilities" width="100%" />
</p>

- **39 MCP tools & CLI commands:** Default `compact` profile loads **22 core tools** + `unity_tools` (keeping context light), or set `UNITYLAB_MCP_PROFILE=full` for all **39 tools**.
- **Multi-agent & safe:** Built-in FIFO turn queue with automatic `30s` stale-lock recovery, `127.0.0.1` loopback-only auth token, zero telemetry, and completely excluded from game builds.
- **Self-updating:** Manage installs and signed GitHub Releases with `unitylab update`, `register`, and `gh-release`.

---

## Quick Start

### 1. Prebuilt `.unitypackage` *(Recommended)*

1. Download **`UnityLab-<version>.unitypackage`** from [**GitHub Releases**](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. In Unity, import via **Assets → Import Package → Custom Package…** (or double-click the file).
3. UnityLab sets up its local CLI/MCP tools automatically, hides `Assets/UnityLab` via `.git/info/exclude`, and opens **Tools → UnityLab** for 1-click AI setup.

### 2. From Source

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

**OpenAI Codex CLI** (`~/.codex/config.toml`)
```toml
[mcp_servers.unity]
command = "C:/Users/<YOU>/AppData/Local/UnityLab/tools/unitylab.exe"
args = ["mcp"]
```

**Gemini CLI / Antigravity / Cursor / Windsurf / VS Code**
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

> Agent playbook included at [`skill/unity-bridge/SKILL.md`](skill/unity-bridge/SKILL.md).

---

## Requirements & Docs

- **Supported:** Unity 2021.3 LTS, 2022.3 LTS, and **Unity 6 (6000.x)** on **Windows 10/11 (x64)**. *(macOS & Linux contributions welcome — see [CONTRIBUTING.md](CONTRIBUTING.md)!)*
- **Docs:** [Getting Started](docs/getting-started.md) · [Commands & MCP Tools](docs/commands.md) · [Scenarios](docs/scenarios.md) · [Hot Reload](docs/hot-reload.md) · [Multi-Session](docs/multi-session.md) · [FAQ](docs/faq.md) · [Security](SECURITY.md) · [Changelog](CHANGELOG.md)

---

## License & Support

Licensed under [**Apache-2.0**](LICENSE) — 100% free for personal, indie, and commercial games.

If UnityLab helps your workflow, starring the repo or [optionally supporting development](SPONSORS.md) is always appreciated.
