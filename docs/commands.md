# Command & MCP Tool Reference

Every UnityLab capability is available both through the **CLI** (`unitylab <command>`) and as an **MCP tool** (`unity_<command>`).

Run `unitylab help <command>` offline at any time for full flags and schemas.

## Project Targeting

UnityLab resolves which Unity project to target in this order:
1. Explicit `--game <path>` (CLI) or `project: "<path>"` (MCP)
2. `UNITY_PROJECT` environment variable
3. Current working directory (walking upward to find `Assets/` + `ProjectSettings/`)
4. The single running Unity Editor on your machine (auto-discovered!)

---

## Code, Compile & Hot Reload

| CLI | MCP Tool | Description |
| --- | --- | --- |
| `compile` | `unity_compile` | Apply C# edits: uses ~0.1–0.2s live Hot Reload whenever safe, or falls back to a clean Unity compile with an explanation. |
| `reload` | `unity_reload` | Reload modified shaders, textures, TextAssets, prefabs, or Spine assets in the open Editor (including during Play Mode). |
| `code` | `unity_code` | Fast code intelligence: symbol lookup, cross-references, impact analysis, and Unity lifecycle map. |
| `hotstats` | — | Show local hot-reload hit rate and timing statistics. |

## Automated Playtesting & Visual Verification

| CLI | MCP Tool | Description |
| --- | --- | --- |
| `scenario` | `unity_scenario` | Execute a multi-step test in one call: compile, Play, fixed-timestep wait, UI clicks/input, `eval` assertions, screenshot, Console errors, and Stop. |
| `play` / `stop` | `unity_cmd` | Enter or exit Play Mode and wait cleanly until the transition finishes. |
| `shot` | `unity_shot` | Capture Game view or Scene view screenshots (works even when Unity is minimized or headless), with optional `--debug colliders|bounds` overlays. |
| `input` | `unity_input` | Simulate taps, clicks, drags, swipes, scrolls, keyboard chords, and New Input System actions. |
| `time` | `unity_time` | Pause/resume, step exact frames, set `timeScale`, or lock deterministic fixed timestep & RNG seed. |
| `playcheck` | `unity_playcheck` | Smoke-test Play Mode startup and report any Console errors or exceptions. |

## Scene, Prefab, Asset & UI Inspection / Editing

| CLI | MCP Tool | Description |
| --- | --- | --- |
| `overview` | `unity_overview` | Compact (~3 KB) project map: Unity version, Input System, packages, scenes, key scripts, tests, and Editor status (works without Unity open). |
| `tree` | `unity_tree` | Print the scene or prefab GameObject hierarchy by path. |
| `get` / `set` | `unity_get` / `unity_set` | Read or modify component fields, properties, or assets (ScriptableObjects, Materials) by path. |
| `edit` | `unity_edit` | Atomic batch structural edits: create/delete/reparent objects, add/remove components, anchor UI, bind events, instantiate prefabs, create assets. |
| `ui` / `hit` | `unity_ui` / `unity_hit` | Inspect live UI layouts/bounds and test which UI element receives pointer hits at `(x, y)`. |
| `spatial` | `unity_spatial` | Audit UI overlaps, off-screen elements, clipping, and spatial layout issues. |
| `check` | `unity_check` | Scan scenes and prefabs for missing scripts, broken prefabs, and broken UnityEvents. |
| `refs` | `unity_refs` | Offline reverse-reference lookup: find every scene, prefab, and GameObject referencing a script, prefab, or asset. |

## Live Debugging, Profiling & Logs

| CLI | MCP Tool | Description |
| --- | --- | --- |
| `eval` | `unity_eval` | Compile and execute a C# expression or statement inside the live Editor (~0.2s). Pass `-` to read from `stdin`. |
| `watch` | `unity_watch` | Sample a live C# expression per frame; optionally stop and pause when `--until <expr>` becomes true. |
| `trace` | `unity_trace` | Attach a temporary non-invasive logpoint to a C# method (logs arguments, return value, exceptions, and timing) without editing source files. |
| `logs` | `unity_logs` | Read Unity Console logs, warnings, errors, and stack traces with cursor support across Console clears. |
| `spy` | `unity_spy` | Inspect live component/object state snapshots and deltas. |
| `profile` | `unity_profile` | Profile frame performance or inspect the latest full-compile bottlenecks (`--kind reload`). |
| `recorder` | `unity_recorder` | Inspect the Editor flight recorder timeline of recent state transitions and events. |

## Testing, Editor Lifecycle & Multi-Agent Tools

| CLI | MCP Tool | Description |
| --- | --- | --- |
| `test` | `unity_test` | Run Unity Test Framework EditMode/PlayMode tests (`--init` bootstraps tests automatically). |
| `verify` | `unity_verify` | Run combined verification checks across project health, references, and playability. |
| `new` | `unity_new` | Create a new ready-to-code Unity project with bridge, asmdef, and sample tests in seconds. |
| `up` / `down` | `unity_up` / `unity_down` | Start or stop a headless background Unity Editor (auto-exits after 15 minutes idle by default). |
| `status` / `probe` | `unity_status` / `unity_probe` | Query live Editor health or bundle multiple read-only views into one call. |
| `dialog` | `unity_dialog` | Inspect or click native Unity modal dialogs safely. |
| `settings` / `editor` | `unity_settings` / `unity_editor` | Inspect/update Project Settings, Editor state, active scenes, and menu actions. |
| `queue` / `release` | `unity_queue` | Inspect or release multi-agent Editor turn queue locks. |
| `lab` / `worker` | `unity_lab` / `unity_worker` | Manage shared worktree sessions and parallel read-only worker Editors. |
| `install` / `sync` / `uninstall` / `register` / `update` / `gh-release` | — | Install, sync, remove, register existing installs, self-update from GitHub Releases, or publish signed releases. |

## MCP Tool Profiles (`compact` vs `full`)

By default (`UNITYLAB_MCP_PROFILE=compact`), the MCP server exposes **22 core tools** plus `unity_tools` so agents can dynamically unlock all **39 tools** on demand. Set `UNITYLAB_MCP_PROFILE=full` to expose all 39 tools upfront.
