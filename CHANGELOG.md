# Changelog

All notable changes to **UnityLab** are documented here.

## [1.2.1] - 2026-12-25

### Cross-Platform MCP Bridge & Packaging
- **macOS (Apple Silicon & Intel) and Linux support** for the Unity Editor Bridge, all 39 MCP tools (`node tools/mcp.mjs`), automated Playtesting, and Roslyn C# analysis — verified automatically on 3-OS GitHub Actions CI (`windows-latest`, `macos-latest`, `ubuntu-latest`).
- **OS-standard user data directories:** `LabSetup.cs` and `tools/state-file.mjs` now use `%LOCALAPPDATA%\UnityLab` on Windows, `~/Library/Application Support/UnityLab` on macOS, and `$XDG_DATA_HOME/UnityLab` (`~/.local/share/UnityLab`) on Linux, and automatically fall back to `node` / `dotnet` on macOS & Linux.
- **macOS self-updater fix:** Resolved `/var` → `/private/var` symlink mismatch in `apply-update.mjs` and `release.mjs`.
- **Signed `updater-feed` automation:** GitHub Releases now automatically sign and publish `updater-feed` (`manifest.json` + lightweight update archive) with ECDSA P-256 on every tag push.

### Editor UX & Docs
- Clarified the UnityLab Editor Release-mode banner wording to reflect v1.2's same-assembly caller repatching while still recommending Debug mode for the most reliable hot reload.
- Added standalone (no-AI) Hot Reload guide and honest comparison table against Fast Script Reload and Hot Reload (4coder).

## [1.2.0] - 2026-12-24

### Open-Source Release (Apache-2.0)
- Released **UnityLab** as 100% free, open-source software under the **Apache License, Version 2.0** — zero license checks, zero obfuscation, zero npm dependencies, and zero Rust crate dependencies.
- Added automated GitHub Actions CI and tag-driven GitHub Releases workflows.
- Added comprehensive English documentation, AI client MCP setup guides (Claude Code, OpenAI Codex, Gemini, Antigravity, Cursor, Windsurf, VS Code), and `llms.txt` for AI tool discovery.

### Performance & Reliability Improvements
- **Cached assembly reference metadata:** Eliminates hundreds of redundant filesystem `stat` calls per hot patch on large Unity projects.
- **Release-mode inline caller repatching:** Automatically repatches direct managed callers when targeting an inlined method in Release mode instead of falling back to a full Domain Reload.
- **Compile Guard (`CompileGuard`):** Opt-in guard in UnityLab Settings that blocks stray third-party Editor plugin `AssetDatabase.Refresh()` / `RequestScriptCompilation()` calls from wiping active hot patches or triggering unexpected freezes.
- **Multi-assembly binary batching:** Batches multi-assembly patches, new types, and new Unity messages over the fast binary bridge transport without Base64 overhead.
- **Concurrent quick checks & overlapped static analysis:** Parallelized fast error checking and overlapped Unity analyzer checks with patch delivery to cut end-to-end compile latency.
- **Binary saved patch persistence:** Stores active patches as raw `.dll`/`.pdb` files with compact JSON metadata for faster re-application across reloads.
- **Play-mode Texture & TextAsset hot reload:** Updates modified `Texture2D` and `TextAsset`/JSON files live in memory during Play Mode without blocking on full asset re-imports.
- **Reload Profiler (`ReloadProfiler`):** Automatically measures and surfaces the slowest `[InitializeOnLoad]` callbacks and `AssetPostprocessor` hooks after full compiles (`unitylab profile --kind reload`).

## [1.1.2] - 2026-12-15
- Native Rust CLI & MCP server covering all 39 MCP tools (`unitylab.exe mcp`) with zero Node.js dependency.
- Automatic open-Editor discovery from outside project folders, automatic HotPatch pre-warm, and Activity Log toast notifications.
- Improved first-run AI MCP onboarding and 1-click Debug/Release switch banner in the UnityLab Editor window.
