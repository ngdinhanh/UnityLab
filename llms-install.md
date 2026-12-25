# Installing UnityLab MCP (`io.github.ngdinhanh/unitylab`)

Follow these steps to install **UnityLab v1.2.1** into a Unity project and connect your AI coding assistant over stdio MCP (or use Hot Reload standalone without AI).

> **Platform note:** `v1.2.1` supports **Unity 2021.3 LTS, 2022.3 LTS, and Unity 6 (6000.x)**. **Windows 10/11 (x64)** supports full standalone ~0.15s Live C# Hot Reload, zero-Node native Rust CLI (`unitylab.exe`), and all 39 MCP tools. **macOS (Apple Silicon & Intel) & Linux** support the Unity Editor Bridge, all 39 MCP tools, automated playtesting, and Roslyn analysis via Node.js (`node tools/mcp.mjs`); native C# Hot Reload detour porting is tracked in [Issue #1](https://github.com/ngdinhanh/UnityLab/issues/1).

---

## Step 1: Install the Unity Editor Bridge

Choose one of the three supported installation methods:

### Option A: Prebuilt `.unitypackage` *(Recommended — Zero External Dependencies)*

1. Download `UnityLab-1.2.1.unitypackage` from GitHub Releases:
   `https://github.com/ngdinhanh/UnityLab/releases/latest`
2. Open your Unity project and import via **Assets → Import Package → Custom Package…** (or double-click the `.unitypackage`).
3. On import, UnityLab automatically:
   - Installs `unitylab.exe` and HotPatch tools to `%LOCALAPPDATA%\UnityLab\tools\unitylab.exe`
   - Adds `Assets/UnityLab` to `.git/info/exclude`
   - Opens **Tools → UnityLab** inside the Editor

### Option B: OpenUPM (`com.unitylab.bridge`)

Install via the OpenUPM CLI:
```powershell
openupm add com.unitylab.bridge
```
Or add the scoped registry in Unity **Edit → Project Settings → Package Manager**:
- **Name:** `package.openupm.com`
- **URL:** `https://package.openupm.com`
- **Scope(s):** `com.unitylab`

Package page: `https://openupm.com/packages/com.unitylab.bridge/`

### Option C: Build & Install from Source

Prerequisites: Node.js 20+, .NET 8+ SDK, Rust toolchain (`rustup`).

```powershell
git clone https://github.com/ngdinhanh/UnityLab.git
cd UnityLab
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml
node tools/unitylab.mjs install --game "C:\Projects\MyUnityGame"
```

---

## Step 2: Register the MCP Server in Your AI Client

Verify `unitylab.exe` exists at `%LOCALAPPDATA%\UnityLab\tools\unitylab.exe` (or use `node <UnityLab-repo>\tools\mcp.mjs` if running from source).

### Claude Code
```powershell
claude mcp add --scope user unity -- "%LOCALAPPDATA%\UnityLab\tools\unitylab.exe" mcp
```

### Claude Desktop
Edit `%APPDATA%\Claude\claude_desktop_config.json` (replace `<YOU>` with your Windows username):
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

### OpenAI Codex CLI
Edit `%USERPROFILE%\.codex\config.toml`:
```toml
[mcp_servers.unity]
command = "C:/Users/<YOU>/AppData/Local/UnityLab/tools/unitylab.exe"
args = ["mcp"]
```

### Gemini CLI / Antigravity / Cursor / Windsurf
Add to `~/.gemini/settings.json`, `~/.gemini/antigravity/mcp_config.json`, `.cursor/mcp.json`, or `~/.codeium/windsurf/mcp_config.json`:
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

### VS Code (`.vscode/mcp.json`)
VS Code uses the top-level `"servers"` key and `"type": "stdio"`:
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

### Tool Profile (Optional)
- **Default (`compact`):** 22 core tools + `unity_tools` (which unlocks any of the 5 optional groups on demand).
- **Full (`full`):** Add `"env": { "UNITYLAB_MCP_PROFILE": "full" }` to expose all **39 tools** immediately.

---

## Step 3: Verify Installation

Run from inside your Unity project folder:
```powershell
& "$env:LOCALAPPDATA\UnityLab\tools\unitylab.exe" overview
& "$env:LOCALAPPDATA\UnityLab\tools\unitylab.exe" status
```

Or ask your connected AI client to call `unity_overview` (works offline without Unity open) and `unity_status` (verifies the live `127.0.0.1` Unity Editor bridge).
