<div align="center">

<img src="docs/assets/hero-banner.jpg" alt="UnityLab — Unity MCP Server & 0.1s Live Hot Reload" width="100%" />

<br />

**Free, Open-Source Unity MCP Server & Sub-Second Live Hot Reload for AI Coding Agents**

Drive the Unity Editor directly from **Claude Code**, **OpenAI Codex**, **Gemini**, **Antigravity**, **Cursor**, **Windsurf**, and **VS Code** — edit C#, hot-reload in **~0.1–0.2s** without Domain Reload, run one-shot Play-mode playtests with screenshots, inspect & edit scenes safely, and verify games end-to-end without touching the mouse.

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Free Forever](https://img.shields.io/badge/Price-100%25_Free_Forever-10b981.svg)](#why-unitylab)
[![Unity](https://img.shields.io/badge/Unity-2021.3_%7C_Unity_6-111827.svg?logo=unity)](#requirements--platform-support)
[![MCP Tools](https://img.shields.io/badge/MCP_Tools-39_Tools-6366f1.svg)](#mcp-tools--cli-overview)
[![CI](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml/badge.svg)](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml)
[![Releases](https://img.shields.io/github/v/release/ngdinhanh/UnityLab?label=Release&color=0ea5e9)](https://github.com/ngdinhanh/UnityLab/releases)
[![Sponsor](https://img.shields.io/badge/Sponsor-♥_Support_UnityLab-ea4aaa.svg)](SPONSORS.md)

[Quick Start](#quick-start) · [Live Demos](#live-feature-demos) · [Connect Your AI](#connect-your-ai-assistant) · [Docs](docs/getting-started.md) · [Donate / Sponsor](SPONSORS.md)

</div>

---

## Live Feature Demos

### 1. Edit C# → Live Hot Reload in ~0.15s (Play State Preserved)

No more waiting 8–20 seconds for Unity's Domain Reload or losing your live Play Mode session on every small C# tweak:

<p align="center">
  <img src="docs/assets/demo-hotreload.gif" alt="UnityLab Live Hot Reload vs Standard Unity Domain Reload" width="100%" />
</p>

- Works in both **Debug** and **Release** Editor modes.
- Syntax/compiler errors (`file(line,col): error CSxxxx`) come back in **~0.1s** without waiting for Unity.
- Also hot-reloads modified **Textures, Shaders, and JSON/TextAssets** right inside Play Mode so you can iterate on UI & configs immediately.

---

### 2. One-Shot Automated Playtesting (`scenario`)

Replace 6–8 slow LLM round-trips with a **single deterministic tool call** — compile, enter Play Mode, simulate UI clicks & inputs, assert gameplay state, capture screenshots, and check Console errors (even with Unity minimized or headless):

<p align="center">
  <img src="docs/assets/demo-scenario.gif" alt="UnityLab One-Shot Automated Playtesting Scenario Demo" width="100%" />
</p>

> 🎬 **Full Showcase Video:** Download or watch [`docs/assets/unitylab-demo.mp4`](docs/assets/unitylab-demo.mp4) *(9-second HD MP4 combining Live Hot Reload + One-Shot Scenario Playtesting)*.

<details>
<summary><b>Click to view the exact <code>scenario</code> command shown in the demo</b></summary>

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

## Why UnityLab?

<p align="center">
  <img src="docs/assets/speed-comparison.png" alt="UnityLab Speed Comparison vs Standard Unity AI Loop" width="100%" />
</p>

<p align="center">
  <img src="docs/assets/features-overview.png" alt="UnityLab 6 Core Capabilities for AI Game Development" width="100%" />
</p>

| Workflow | Standard Unity + AI Loop | With UnityLab |
| --- | --- | --- |
| **Edit C# & verify in Play** | 8–20s full compile + Domain Reload (loses Play state) | **~0.1–0.2s live Hot Reload** (keeps Play state, Debug & Release) |
| **Compile error feedback** | Wait for Unity recompile & parse Console logs | **~0.1s** exact `file(line,col)` errors |
| **Playtest + click UI + screenshot** | 6–8 separate agent tool calls | **1 atomic `scenario` call** (deterministic 60 FPS + assertions) |
| **Edit scenes, prefabs & UI** | Fragile hand-edited YAML files | **Safe path-based commands** (`tree`, `get`, `set`, `edit`) with atomic undo |
| **Inspect runtime values** | Insert `Debug.Log`, recompile, delete `Debug.Log` | **Live `eval`, `watch`, and non-invasive `trace` logpoints** |
| **Multiple AI sessions** | Conflicts, broken locks, manual coordination | **Built-in FIFO turn queue** with automatic 30s stale-lock recovery |
| **Price & License** | Paid per-seat licenses or closed binaries | **100% Free Forever · Apache-2.0 Open Source · Actively Updated** |

---

## Quick Start

### Option 1: One-Click `.unitypackage` (Recommended — Zero External Setup)

1. Download the latest **`UnityLab-<version>.unitypackage`** from [**GitHub Releases**](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. Open your Unity project, double-click the `.unitypackage` (or go to **Assets → Import Package → Custom Package…**), and click **Import**.
3. UnityLab automatically installs its local CLI & MCP tools, hides `Assets/UnityLab` via `.git/info/exclude` (keeping your game's `git status` clean), opens **Tools → UnityLab**, and offers 1-click AI client connection.
4. Keep updated anytime with one command:
   ```bash
   unitylab update
   ```

> **Editor-only & safe:** UnityLab is **never included in your game builds**, listens strictly on `127.0.0.1` with a per-project token, and sends **zero telemetry**.

### Option 2: Install from Source (Contributors & Power Users)

```bash
git clone https://github.com/ngdinhanh/UnityLab.git
cd UnityLab

# Build the HotPatch helper and optional native CLI binary
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml

# Install into any Unity project (keeps your game's git repo untouched)
node tools/unitylab.mjs install --game "C:\Projects\MyUnityGame"
```

---

## Connect Your AI Assistant

UnityLab uses the standard **Model Context Protocol (MCP)** over `stdio` with **39 Unity tools** (default **`compact`** profile exposes **22 core tools** + `unity_tools` so your context stays fast; set `UNITYLAB_MCP_PROFILE=full` to expose all **39 tools** upfront).

### Claude Code
```bash
claude mcp add --scope user unity -- "%LOCALAPPDATA%\UnityLab\tools\unitylab.exe" mcp
```

### OpenAI Codex CLI
Add to `~/.codex/config.toml`:
```toml
[mcp_servers.unity]
command = "C:/Users/<YOU>/AppData/Local/UnityLab/tools/unitylab.exe"
args = ["mcp"]
```

### Gemini CLI / Antigravity / Cursor / Windsurf / VS Code
Add to your MCP config (`mcp_config.json`, `.cursor/mcp.json`, or `settings.json`):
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

> **Agent Skill included:** Point your AI agent to [`skill/unity-bridge/SKILL.md`](skill/unity-bridge/SKILL.md) for optimal Unity workflows.

---

## MCP Tools & CLI Overview

Every capability works identically as an **MCP tool (`unity_<name>`)** and a **CLI command (`unitylab <name>`)**:

| Category | Commands / MCP Tools | What It Does |
| --- | --- | --- |
| **Code & Hot Reload** | `compile`, `reload`, `hotstats`, `code` | Sub-second C# hot reload, Play-mode texture/JSON/shader reload, code intelligence |
| **Automated Playtesting** | `scenario`, `play`, `stop`, `shot`, `input`, `time`, `playcheck` | Single-call deterministic playtests, screenshots, simulated clicks/input, frame stepping |
| **Scene, Prefab & UI** | `overview`, `tree`, `get`, `set`, `edit`, `ui`, `hit`, `spatial`, `check`, `refs` | Safe hierarchy/property reads & atomic edits, UI layout overlap audits, reverse references |
| **Live Debugging** | `eval`, `watch`, `trace`, `logs`, `spy`, `profile`, `recorder` | Live C# execution, frame watches, temporary method logpoints, Console logs, Reload Profiler |
| **Testing & Lifecycle** | `test`, `verify`, `new`, `up`, `down`, `status`, `probe`, `dialog`, `settings`, `editor` | EditMode/PlayMode test runner, fast project scaffolding, headless Editor automation |
| **Multi-Agent & Updates** | `queue`, `release`, `lab`, `worker`, `install`, `sync`, `register`, `update`, `gh-release` | Concurrent AI session turn queue, isolated worktree sessions, signed self-updates & releases |

---

## Requirements & Platform Support

- **Unity:** Unity 2021.3 LTS, 2022.3 LTS, and **Unity 6 (6000.x)**
- **OS:** **Windows 10 / 11 (x64)** supported today
- **macOS & Linux:** **Help Wanted!** Most of the C# Editor bridge and Node tooling is cross-platform — we welcome community PRs to port the native platform layer. See [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Documentation

- [Getting Started & AI Client Setup](docs/getting-started.md)
- [Command & MCP Tool Reference](docs/commands.md)
- [Writing Automated Playtest Scenarios](docs/scenarios.md)
- [Live Hot Reload, Compile Guard & Reload Profiler](docs/hot-reload.md)
- [Multi-Agent Workflows & Turn Queues](docs/multi-session.md)
- [Frequently Asked Questions](docs/faq.md)
- [Security Policy](SECURITY.md) · [Changelog](CHANGELOG.md)

---

## 💖 Support & Sponsor UnityLab

UnityLab is **100% free and open-source forever (Apache-2.0)** — no paywalls, no license keys, no locked features.

If UnityLab saves you or your studio hours every week, consider buying us a coffee or becoming a sponsor to fund faster updates, Unity 6+ testing, and macOS/Linux support:

<div align="center">

[![Sponsor on GitHub](https://img.shields.io/badge/♥_Sponsor_on_GitHub-EA4AAA?style=for-the-badge&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/ngdinhanh)
[![View Donate Tiers](https://img.shields.io/badge/View_Sponsor_Tiers_&_Options-0EA5E9?style=for-the-badge&logo=heart&logoColor=white)](SPONSORS.md)

</div>

- **Can't donate right now?** Giving the repo a **Star ⭐**, sharing UnityLab on `r/Unity3D` / X, or opening a PR helps tremendously!
- See [**SPONSORS.md**](SPONSORS.md) for all sponsorship tiers, studio logo placement, and donation options.

---

## License

Licensed under the [**Apache License, Version 2.0**](LICENSE). Free for personal, indie, studio, and commercial game development.
