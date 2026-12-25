# Frequently Asked Questions

### Can I use UnityLab just for Hot Reload without any AI or MCP?
**Yes.** UnityLab's ~0.15s live C# Hot Reload, Play-mode asset reload (`Texture2D`, Shaders, Spine, `TextAsset`/JSON), **Compile Guard**, and **Reload Profiler** work completely standalone. Just import the `.unitypackage` and toggle **Hot Reload on Save** in **Tools → UnityLab** — no AI assistant or MCP configuration needed.

### How does UnityLab compare to Fast Script Reload and Hot Reload (4coder)?
UnityLab is **100% Apache-2.0 open source** (free even for commercial Unity Pro/Enterprise studios, unlike paid Hot Reload tiers) and adds Play-mode asset hot reload, **Compile Guard** (blocking stray plugin recompiles), a **Reload Profiler** for slow `[InitializeOnLoad]` hooks, and an optional 39-tool MCP server. The main current trade-off is that UnityLab's C# Hot Reload detour runtime currently supports **Windows 10/11 (x64)** only, while macOS/Linux support is tracked in [Issue #1](https://github.com/ngdinhanh/UnityLab/issues/1). See the full table in [Hot Reload Guide](hot-reload.md#comparison-with-other-unity-hot-reload-tools).

### Is UnityLab really free for commercial games?
**Yes — 100% free forever under the [Apache License 2.0](https://github.com/ngdinhanh/UnityLab/blob/main/LICENSE).** There are no license keys, no per-seat fees, no paywalled features, and no restrictions on commercial or studio game development.

### Does UnityLab ever ship inside my game builds?
**No.** UnityLab scripts live in Editor-only assemblies (`UnityLab.Editor`, `UnityLab.TestRunner`) and are excluded from player builds. Installation also adds `Assets/UnityLab` to `.git/info/exclude` so your repository stays clean.

### Which AI coding assistants work with UnityLab?
Any assistant supporting **Model Context Protocol (MCP)** or shell CLI commands:
- **Claude Code**
- **OpenAI Codex CLI**
- **Gemini CLI & Google Antigravity**
- **Cursor**
- **Windsurf**
- **VS Code (GitHub Copilot / MCP extensions)**
- Any custom agent or script calling `unitylab <command>`

### Which Unity versions are supported?
Unity **2021.3 LTS**, **2022.3 LTS**, and **Unity 6 (6000.x)**. Hot patching uses Unity 6's built-in .NET runtime automatically, or any installed .NET 6+ runtime on Unity 2021/2022.

### What about macOS and Linux?
- **MCP Server, CLI, Automated Playtesting, Scene/UI Editing & Roslyn Intelligence:** Supported on **Windows, macOS (Apple Silicon & Intel), and Linux** (via `node tools/mcp.mjs` / `node tools/unitylab.mjs`, CI-tested on `windows-latest`, `macos-latest`, and `ubuntu-latest`).
- **Live C# Hot Reload (~0.15s) & Zero-Node Native Rust Binary:** Currently supported on **Windows 10/11 (x64)**. Porting the C# detour runtime to Linux x64 and macOS Apple Silicon (ARM64) is tracked in [Issue #1](https://github.com/ngdinhanh/UnityLab/issues/1) — contributions are very welcome!

### How is UnityLab different from other Unity MCP servers?
Most Unity MCP bridges stop at basic Editor RPC calls and still force you to wait 8–20 seconds for Unity's Domain Reload after every C# edit. UnityLab combines **39 MCP tools** with **~0.1–0.2s live Hot Reload (even in Play Mode and Release mode)**, **one-shot deterministic `scenario` playtesting**, **non-invasive `watch`/`trace` debugging**, **multi-agent turn queues**, and a **zero-dependency standalone package** — all free and Apache-2.0.

### Does UnityLab send any telemetry or open network ports?
**No telemetry.** The Editor bridge binds strictly to `127.0.0.1` (localhost only) with a random per-project token and rejects browser `Origin` requests. See [SECURITY.md](https://github.com/ngdinhanh/UnityLab/blob/main/SECURITY.md).
