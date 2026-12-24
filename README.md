<div align="center">

<img src="docs/assets/hero-banner.jpg" alt="UnityLab — Unity MCP Server & 0.1s Live Hot Reload" width="100%" />

<br />

### Make Unity feel as fast as Godot for AI coding agents.

**Free, Open-Source Unity MCP Server · ~0.15s Live Hot Reload · Autonomous Play-Mode Testing**

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Unity](https://img.shields.io/badge/Unity-2021.3_%7C_Unity_6-111827.svg?logo=unity)](#requirements--docs)
[![MCP Tools](https://img.shields.io/badge/MCP-39_Tools-6366f1.svg)](docs/commands.md)
[![CI](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml/badge.svg)](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml)
[![Releases](https://img.shields.io/github/v/release/ngdinhanh/UnityLab?label=Release&color=0ea5e9)](https://github.com/ngdinhanh/UnityLab/releases)

[Demos](#demos) · [Why UnityLab](#why-developers-switch-to-unitylab) · [Quick Start](#quick-start) · [Connect AI](#connect-your-ai) · [Docs](docs/getting-started.md) · [Support](SPONSORS.md)

</div>

---

## Turn Unity Into a Sub-Second Playground for AI

AI coding agents can write Unity C# in seconds — then lose all momentum waiting 10–20 seconds for every Domain Reload, burning 7 turns just to click one menu button, or breaking scenes with raw YAML edits.

**UnityLab removes the friction completely.** Tell **Claude Code**, **OpenAI Codex**, **Gemini**, **Antigravity**, **Cursor**, **Windsurf**, or **VS Code** what you want — *"tune jump feel, fix the HUD overlap, and playtest level 1"* — and watch your AI edit C#, **hot-patch your running game in ~0.15 seconds without losing Play Mode state**, click through your UI at deterministic 60 FPS, snap a screenshot to visually verify the fix, and confirm zero Console errors — **all in one turn, without you touching the mouse.**

---

## Why Developers Switch to UnityLab

- **⚡ Iterate at Godot Speed Inside Unity (~0.15s Live Hot Reload)** — Tweak gameplay logic, physics, UI, shaders, textures, and JSON configs *while the game is running*. No Domain Reload freezes, no lost Play state — even in Release mode.
- **🎮 AI That Actually Plays & Verifies Your Game** — Instead of guessing whether a change works, your agent compiles, enters Play Mode, clicks real UI buttons, drives input, asserts live state, captures screenshots, and checks Console logs in **1 atomic `scenario` call**.
- **💰 Save Tokens & Cut Wait Time by Up to 80×** — A lean **`compact` 22-tool** MCP profile (+ `unity_tools` to unlock all **39 tools** or switch to `UNITYLAB_MCP_PROFILE=full`) keeps your agent sharp and cuts 6–8 tool round-trips down to a single call.
- **🛡️ Safe for Real Production Projects** — Path-based scene/prefab/UI editing with atomic rollback (zero broken `.unity` YAML), hidden from `git status`, completely excluded from game builds, `127.0.0.1`-only with per-project token auth, zero telemetry, and built-in multi-agent turn queuing with automatic `30s` stale-lock recovery.
- **✨ 100% Free, Zero Setup, Always Improving** — Drop in one `.unitypackage` (zero external runtimes required), stay current with `unitylab update` (`register` & `gh-release` included), and ship commercial games freely under **Apache-2.0**.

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

<details>
<summary>🎬 Watch the full HD demo video &amp; view the example <code>scenario</code> command</summary>

- Full MP4 video: [`docs/assets/unitylab-demo.mp4`](docs/assets/unitylab-demo.mp4)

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

## Quick Start

### 1. Prebuilt `.unitypackage` *(Recommended — 2-Minute Setup)*

1. Download **`UnityLab-<version>.unitypackage`** from [**GitHub Releases**](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. In Unity, import via **Assets → Import Package → Custom Package…** (or double-click the file).
3. UnityLab installs its local tools automatically, keeps your repo clean via `.git/info/exclude`, and opens **Tools → UnityLab** for 1-click AI client setup.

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

If UnityLab speeds up your workflow, starring the repo or [optionally supporting development](SPONSORS.md) is always appreciated.
