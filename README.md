<div align="center">

# UnityLab

**Free, Open-Source Unity MCP Server & Sub-Second Live Hot Reload for AI Coding Agents**

Drive the Unity Editor directly from **Claude Code**, **OpenAI Codex**, **Gemini**, **Antigravity**, **Cursor**, **Windsurf**, and **VS Code** — edit C#, hot-reload in **~0.1–0.2s** without Domain Reload, run automated Play-mode playtests with screenshots, inspect & modify scenes safely, and verify games end-to-end without touching the mouse.

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Free & Open Source](https://img.shields.io/badge/Price-100%25_Free_Forever-brightgreen.svg)](#why-unitylab)
[![Unity](https://img.shields.io/badge/Unity-2021.3_%7C_Unity_6-black.svg?logo=unity)](#requirements)
[![MCP Tools](https://img.shields.io/badge/MCP_Tools-39_Tools-purple.svg)](#mcp-tools--cli-overview)
[![CI](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml/badge.svg)](https://github.com/ngdinhanh/UnityLab/actions/workflows/ci.yml)
[![Releases](https://img.shields.io/github/v/release/ngdinhanh/UnityLab?label=Release)](https://github.com/ngdinhanh/UnityLab/releases)

[Quick Start](#quick-start) · [Connect Your AI](#connect-your-ai-assistant) · [Feature Demos](#feature-demos) · [Docs](docs/getting-started.md) · [Roadmap & Contributing](CONTRIBUTING.md)

</div>

---

## Why UnityLab?

Working on Unity with AI coding agents usually feels slow: every small C# tweak triggers an 8–20 second Domain Reload, testing a UI button takes 6–8 separate tool calls, and hand-editing `.unity` or `.prefab` YAML files breaks scenes.

**UnityLab** turns Unity into a fast, scriptable loop built for modern AI workflows — **100% free, open-source (Apache-2.0), zero paywalls, and continuously updated**.

| Workflow | Standard Unity + AI Loop | With UnityLab |
| --- | --- | --- |
| **Edit C# & test change** | 8–20s full compile + Domain Reload (loses Play state) | **~0.1–0.2s live Hot Reload** (keeps Play-mode state, works in Debug & Release) |
| **Syntax / compile errors** | Wait for Unity recompile & parse logs | **~0.1s** instant `file(line,col)` diagnostics |
| **Playtest + click UI + verify + screenshot** | 6–8 separate agent tool calls | **1 atomic `scenario` call** (deterministic frames, screenshots, assertions, logs) |
| **Edit scenes, prefabs, & UI** | Fragile raw YAML edits | **Safe path-based commands** (`tree`, `get`, `set`, `edit`) with atomic undo on error |
| **Inspect runtime state** | Add `Debug.Log`, recompile, remove `Debug.Log` | **Live `eval`, `watch`, and temporary `trace` logpoints** without modifying files |
| **Multiple AI sessions on 1 project** | Conflicts, broken locks, extra git worktrees | **Built-in turn queue** with automatic 30s stale-lock recovery |
| **Dependencies & Licensing** | Heavy runtimes or paid per-seat licenses | **Zero-dependency standalone package · Apache-2.0 free for personal & commercial games** |

---

## Feature Demos

> 💡 *Tip: Replace this callout with a 15-second screen recording (`docs/assets/demo.gif`) showing your AI editing C# and hot-reloading live in Play Mode.*

### 1. Edit C# → Live Hot Reload in ~0.15s (Even During Play Mode)

Your AI agent modifies gameplay code and immediately verifies it without waiting for a Domain Reload or restarting Play Mode:

```bash
# 1. Agent edits Assets/Scripts/PlayerController.cs (e.g., changes jump speed or combat logic)
# 2. Apply & verify immediately:
unitylab compile
```

```text
✔ hot-patched 1 method in Assembly-CSharp (142 ms · Play state preserved)
```

- Works in both **Debug** and **Release** Editor modes.
- Instant compiler errors (`Assets/Scripts/PlayerController.cs(42,17): error CS1002`) return in ~0.1s if the edit has a bug.
- Automatically falls back to a clean Unity compile whenever a structural change requires it (such as changing serialized field layouts or adding new `.asmdef` files), and tells the agent why.
- Also hot-reloads modified **textures, shaders, and JSON/TextAssets** right inside Play Mode so you can iterate on UI and configs immediately.

### 2. One-Shot Automated Playtesting (`scenario`)

Instead of spending 6–8 LLM turns clicking Play, waiting, clicking a button, checking a value, taking a screenshot, and reading the Console, your AI runs a single deterministic `scenario`:

```bash
unitylab scenario --steps '[
  {"play": true},
  {"time": {"fixed": 60, "seed": 1}},
  {"wait": {"frames": 10}},
  {"click": "Canvas/HUD/StartButton"},
  {"wait": {"until": "GameManager.Instance.IsPlaying", "timeout": 3}},
  {"eval": "GameManager.Instance.Score", "expect": "0"},
  {"shot": "play-start.png"},
  {"stop": true}
]'
```

```text
✔ compile: hot-patched 1 method (138 ms)
✔ play: entered Play Mode (scene: Main)
✔ click: Canvas/HUD/StartButton
✔ wait: condition met at frame 14
✔ eval: 0 == 0
✔ shot: play-start.png (1280x720)
✔ logs: 0 errors, 0 warnings
```

- Works even when Unity is minimized, unfocused, or running headless in the background.
- Deterministic fixed-timestep stepping keeps every test run reproducible.

### 3. Safe Scene, Prefab & UI Editing (Zero Corrupted YAML)

```bash
# Instant project overview (scenes, key scripts, tests, Unity version — no Editor needed)
unitylab overview

# Inspect a scene hierarchy or live object
unitylab tree --depth 3
unitylab get "Canvas/HUD/ScoreText"

# Batch scene/UI edits atomically (rolls back cleanly if any operation fails)
unitylab edit --ops '[
  {"create": "Canvas/HUD/Banner", "components": ["RectTransform", "Image"]},
  {"anchor": "Canvas/HUD/Banner", "preset": "top-stretch", "height": 64},
  {"set": "Canvas/HUD/Banner", "component": "Image", "props": {"color": "#1E293B"}}
]'

# Audit UI layout overlaps, off-screen elements, or broken scene/prefab references
unitylab spatial
unitylab check
```

### 4. Live Debugging Without Adding `Debug.Log`

```bash
# Run any C# snippet directly inside the live Editor (~0.2s)
unitylab eval "GameObject.FindObjectsByType<Enemy>(FindObjectsSortMode.None).Length"

# Sample a live expression per frame and auto-pause when a condition triggers
unitylab watch "Player.Instance.Health" --until "Player.Instance.Health <= 0" --pause

# Attach a temporary method logpoint (logs args, return value, exceptions, duration — never edits source files)
unitylab trace "CombatSystem.ApplyDamage" --seconds 10
```

### 5. Automated Testing, Project Scaffolding & Bottleneck Profiling

```bash
# Run EditMode or PlayMode tests (or auto-setup Unity Test Framework on legacy projects)
unitylab test --init
unitylab test --mode edit

# Spin up a ready-to-code Unity project with bridge, asmdef, and passing sample tests in seconds
unitylab new C:\Projects\MyNewGame

# Identify slow [InitializeOnLoad] & AssetPostprocessor callbacks after a full reload
unitylab profile --kind reload
```

---

## Quick Start

### Option 1: One-Click `.unitypackage` (Recommended — Zero External Setup)

1. Download the latest **`UnityLab-<version>.unitypackage`** from [**GitHub Releases**](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. Open your Unity project and double-click the `.unitypackage` (or go to **Assets → Import Package → Custom Package…**) and click **Import**.
3. UnityLab automatically sets up its local CLI/MCP tools, adds itself to `.git/info/exclude` (so your game's `git status` stays completely clean), opens the **Tools → UnityLab** window, and offers 1-click connection to your installed AI clients.
4. Stay up to date anytime with:
   ```bash
   unitylab update
   ```

> **Note:** UnityLab is Editor-only and is **never included in your game builds**.

### Option 2: Install from Source (For Contributors & Power Users)

**Prerequisites:** Windows 10/11 x64 · Unity 2021.3+ or Unity 6 · Node.js 20+ · .NET 6+ SDK (or Unity 6's bundled .NET) · Rust toolchain (optional, for native CLI binary).

```bash
git clone https://github.com/ngdinhanh/UnityLab.git
cd UnityLab

# Build the HotPatch helper and optional native CLI binary
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml

# Install the bridge into any Unity project (keeps the game's git repo untouched)
node tools/unitylab.mjs install --game "C:\Path\To\YourUnityGame"
```

---

## Connect Your AI Assistant

UnityLab speaks standard **Model Context Protocol (MCP)** over `stdio` and exposes **39 Unity tools** (starting with a clean **22-tool compact profile** so it doesn't bloat your LLM context window, with 17 specialized tools unlockable on demand via `unity_tools`).

> If you installed via `.unitypackage`, replace `<UNITYLAB_BIN>` with `%LOCALAPPDATA%\UnityLab\tools\unitylab.exe` (or run via `node <path-to-UnityLab>/tools/mcp.mjs` if running from source).

### Claude Code

```bash
# Using the native binary (fastest, zero Node required):
claude mcp add --scope user unity -- "%LOCALAPPDATA%\UnityLab\tools\unitylab.exe" mcp

# Or from source:
claude mcp add --scope user unity -- node "/path/to/UnityLab/tools/mcp.mjs"
```

### OpenAI Codex CLI

Add to `~/.codex/config.toml`:

```toml
[mcp_servers.unity]
command = "C:/Users/<YOU>/AppData/Local/UnityLab/tools/unitylab.exe"
args = ["mcp"]
```

### Gemini CLI / Antigravity / Cursor / Windsurf / VS Code

Add to your client's MCP configuration (`mcp_config.json`, `.cursor/mcp.json`, or `settings.json`):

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

> **Optional:** Set `"env": { "UNITYLAB_MCP_PROFILE": "full" }` to expose all 39 tools upfront instead of the default 22-tool compact profile.
> **Agent Skill included:** Point your AI agent to [`skill/unity-bridge/SKILL.md`](skill/unity-bridge/SKILL.md) for best-practice Unity workflows.

---

## MCP Tools & CLI Overview

Every capability is available both as an **MCP tool (`unity_<name>`)** and a **CLI command (`unitylab <name>`)**:

| Category | Commands / MCP Tools | What It Does |
| --- | --- | --- |
| **Code & Hot Reload** | `compile`, `reload`, `hotstats`, `code` | Sub-second C# hot reload, Play-mode asset reload, code search/impact analysis |
| **Automated Playtesting** | `scenario`, `play`, `stop`, `shot`, `input`, `time`, `playcheck` | Single-call deterministic playtests, screenshots, simulated clicks/drags/keys, frame stepping |
| **Scene, Prefab & UI** | `overview`, `tree`, `get`, `set`, `edit`, `ui`, `hit`, `spatial`, `check`, `refs` | Safe hierarchy/property reads & atomic edits, UI snapshots, overlap audits, reference search |
| **Live Debugging** | `eval`, `watch`, `trace`, `logs`, `spy`, `profile`, `recorder` | Live C# execution, frame watches, temporary method logpoints, Console logs, Reload Profiler |
| **Testing & Lifecycle** | `test`, `verify`, `new`, `up`, `down`, `status`, `probe`, `dialog`, `settings`, `editor` | EditMode/PlayMode test runner, fast project creation, headless Editor control, modal dialog handling |
| **Multi-Agent & Updates** | `queue`, `release`, `lab`, `worker`, `install`, `sync`, `register`, `update`, `gh-release` | Concurrent AI session turn queue, isolated worktree sessions, signed self-updates & releases |

See the full user guide in [**docs/commands.md**](docs/commands.md) and [**docs/scenarios.md**](docs/scenarios.md).

---

## Built-In Safety & Editor Window

Open **Tools → UnityLab** inside Unity to:
- View a live **Activity Log** of every action your AI performs.
- **Pause AI commands** anytime with one click (or disable live code execution with `no-eval` mode).
- Toggle **Hot Reload on Save** and **Compile Guard** (prevents third-party Editor plugins from triggering accidental full recompiles while hot-reloading).
- Check and apply **signed updates** directly from GitHub Releases.

UnityLab listens **only on `127.0.0.1`** with a per-project random auth token, never opens external ports, sends **zero telemetry**, and never enters your game builds. See [SECURITY.md](SECURITY.md).

---

## Requirements & Platform Support

- **Unity:** Unity 2021.3 LTS, 2022.3 LTS, and **Unity 6 (6000.x)**
- **OS:** **Windows 10 / 11 (x64)** currently supported
- **macOS & Linux Support:** **Help Wanted!** Most of UnityLab's C# Editor bridge and Node tooling is cross-platform; we welcome contributors to help bring native macOS and Linux support to the CLI and HotPatch runtime. See [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Documentation

- [Getting Started & AI Client Setup](docs/getting-started.md)
- [Command & MCP Tool Reference](docs/commands.md)
- [Writing Automated Playtest Scenarios](docs/scenarios.md)
- [Live Hot Reload, Compile Guard & Reload Profiler](docs/hot-reload.md)
- [Multi-Agent Workflows & Turn Queues](docs/multi-session.md)
- [Frequently Asked Questions](docs/faq.md)
- [Changelog](CHANGELOG.md)

---

## Contributing & Community

UnityLab is **free forever under the Apache-2.0 License** and actively maintained. Contributions of all sizes are welcome — bug reports, Unity version compatibility fixes, macOS/Linux porting, new MCP tools, and docs!

- Read [CONTRIBUTING.md](CONTRIBUTING.md) to build and run the offline test suite in ~2 minutes.
- Found a bug or have a feature request? [Open an Issue](https://github.com/ngdinhanh/UnityLab/issues).
- If UnityLab speeds up your Unity + AI workflow, consider giving the repo a **Star** ⭐ so more developers can discover it!

---

## License

Licensed under the [**Apache License, Version 2.0**](LICENSE). Free for personal, indie, studio, and commercial game development.
