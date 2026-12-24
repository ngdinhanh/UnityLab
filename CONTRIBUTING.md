# Contributing to UnityLab

Thank you for your interest in contributing to **UnityLab**! UnityLab is free, open-source (Apache-2.0), and community-driven.

## High-Impact Areas ("Help Wanted")

We especially welcome contributions in:
- **macOS & Linux support:** Porting platform-specific parts of the native CLI (`tools/native/`), process/pipe helpers, and HotPatch runtime so Unity developers on macOS and Linux get the exact same sub-second experience.
- **Unity version & render pipeline compatibility:** Testing and fixes across Unity 2021.3 LTS, 2022.3 LTS, Unity 6 (6000.x), URP, HDRP, UI Toolkit, and the New Input System.
- **MCP & AI client integrations:** Improving compatibility and documentation for Claude Code, OpenAI Codex, Gemini CLI, Antigravity, Cursor, Windsurf, and VS Code.
- **Documentation & demos:** Guides, example playtest scenarios, and tutorials.

## Development Setup

### Prerequisites
- Windows 10/11 x64 (or macOS/Linux if working on cross-platform ports)
- [Node.js 20+](https://nodejs.org/) (zero npm dependencies required!)
- [.NET 8+ / 10 SDK](https://dotnet.microsoft.com/download)
- [Rust toolchain](https://rustup.rs/) (for building the native CLI/MCP binary `tools/native/`)
- Unity 2021.3+ or Unity 6 (only needed for live Editor testing; the offline test suite runs without Unity)

### Build & Run Offline Tests (~2 minutes, no Unity required)

```bash
# 1. Build and test the native Rust CLI & MCP server
cargo test --manifest-path tools/native/Cargo.toml
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml
# Copy binary into tools/ for local testing (gitignored):
cp tools/native/target/release/unitylab.exe tools/unitylab.exe

# 2. Build and test the HotPatch helper
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
dotnet test tools/hotpatch.tests/HotPatch.Tests.csproj -c Release

# 3. Run all offline Node integration tests
npm test
```

### Testing Against a Real Unity Project

```bash
# Install the development bridge into a disposable Unity test project
node tools/unitylab.mjs install --dev --game "C:\Projects\MyTestGame"

# After editing files in unity-package/, sync them into the test project
node tools/unitylab.mjs sync --game "C:\Projects\MyTestGame"

# If you added new C# files in unity-package/, generate matching .meta files
node tools/unitylab.mjs meta
```

### Keeping Native Catalogs in Sync

If you modify CLI help text (`tools/cli/help-text.mjs`) or MCP tool schemas (`tools/mcp.mjs`), regenerate the embedded Rust catalogs before committing:

```bash
node tools/native/gen-help-catalog.mjs
node tools/native/gen-mcp-catalog.mjs
```

## Pull Request Guidelines

1. Keep PRs focused and well-scoped.
2. Run `cargo test`, `dotnet test`, and `npm test` before opening a PR.
3. Never commit personal machine paths, compiled `.exe`/`.dll` build outputs (except tracked analyzer assets), or private project data.
4. All contributions are licensed under the **Apache License, Version 2.0**.
