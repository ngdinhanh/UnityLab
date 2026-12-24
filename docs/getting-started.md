# Getting Started with UnityLab

Get UnityLab running with **Claude Code**, **OpenAI Codex**, **Gemini**, **Antigravity**, **Cursor**, **Windsurf**, or **VS Code** in under 2 minutes.

## Requirements

- **OS:** Windows 10 / 11 (x64)
- **Unity:** Unity 2021.3 LTS, 2022.3 LTS, or **Unity 6 (6000.x)**
- **Runtime (Prebuilt `.unitypackage`):** Zero external dependencies required — the package bundles the native CLI/MCP binary (`unitylab.exe`) and runs HotPatch using Unity 6's built-in .NET runtime (or any installed .NET 6+ runtime on Unity 2021/2022).

---

## Step 1: Install UnityLab into Your Unity Project

### Method A: Prebuilt `.unitypackage` (Fastest)

1. Download **`UnityLab-<version>.unitypackage`** from [GitHub Releases](https://github.com/ngdinhanh/UnityLab/releases/latest).
2. Open your Unity project and select **Assets → Import Package → Custom Package…** (or double-click the downloaded file).
3. Click **Import**.
4. UnityLab automatically:
   - Installs its local CLI & MCP tools to `%LOCALAPPDATA%\UnityLab`.
   - Adds `Assets/UnityLab` to `.git/info/exclude` so your game's `git status` stays clean.
   - Opens **Tools → UnityLab**, where you can connect installed AI clients with one click.

To add UnityLab to other Unity projects on the same machine, open **Tools → UnityLab → Settings → Other projects on this machine → Add UnityLab**.

### Method B: From Source (Contributors / Power Users)

```bash
git clone https://github.com/ngdinhanh/UnityLab.git
cd UnityLab

# Build HotPatch and the native CLI binary
dotnet build tools/hotpatch/HotPatch.csproj -c Release -o tools/hotpatch/bin
cargo build --release --bin unitylab --manifest-path tools/native/Cargo.toml

# Install into your Unity project
node tools/unitylab.mjs install --game "C:\Projects\MyUnityGame"
```

---

## Step 2: Connect Your AI Client (MCP)

UnityLab uses the standard **Model Context Protocol (MCP)** over `stdio`.

If you installed via `.unitypackage`, your MCP executable is:
```text
%LOCALAPPDATA%\UnityLab\tools\unitylab.exe
```

If you are running from a cloned source repository, you can point to either your built `tools/unitylab.exe` or `node <path-to-UnityLab>/tools/mcp.mjs`.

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
Add to your MCP config file (`.cursor/mcp.json`, `mcp_config.json`, or `settings.json`):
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

### Compact vs. Full Tool Profile
- **Default (`compact`):** Exposes the **22 core Unity tools** plus `unity_tools` (keeps LLM context clean and fast). Agents can dynamically unlock specialized groups (`time_input`, `trace_watch`, `profiler_spatial`, `editor_ops`, `multi_session`) whenever needed.
- **Full (`full`):** Set `"env": { "UNITYLAB_MCP_PROFILE": "full" }` to expose all **39 tools** immediately.

---

## Step 3: Your First 5 Commands

Open a terminal inside your Unity project (or ask your AI agent to run the matching `unity_*` MCP tools):

```bash
# 1. Inspect project structure, Unity version, scenes, key classes, and tests (works offline)
unitylab overview

# 2. Check live Editor connection status
unitylab status

# 3. Edit any C# file and hot-reload in ~0.1-0.2s
unitylab compile

# 4. Run a C# snippet directly inside the open Editor
unitylab eval "UnityEngine.SceneManagement.SceneManager.GetActiveScene().name"

# 5. Run EditMode tests (use --init first if the project has no tests yet)
unitylab test --mode edit
```

## Optional Recommended Unity Setting

For the fastest command response while Unity is in the background:
- Open **Edit → Preferences → General → Interaction Mode** and choose **No Throttling**.
