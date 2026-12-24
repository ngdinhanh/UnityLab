---
name: unity-bridge
description: Control the Unity Editor via UnityLab (MCP or CLI) to edit and verify Unity games fast — apply C# edits with ~0.1-0.2s live hot reload, run one-shot Play-mode scenarios with screenshots and assertions, execute C# snippets (eval), inspect/edit scenes, prefabs, and UI safely by path (tree/get/set/edit/check), run Unity tests (test), attach live watches/logpoints (watch/trace), create ready-to-code projects (new), and coordinate multi-agent sessions (queue).
---

# UnityLab Agent Playbook

UnityLab installs its bridge under `<project>/Assets/UnityLab/` (hidden via `.git/info/exclude`). **Treat `Assets/UnityLab/` as tooling, not game code — do not read, search, or edit files inside it.**

Run `unitylab help <command>` (offline, instant) whenever you need exact flags or JSON schemas.

## Core Rules for Fast AI Iteration

1. **Start every session with `overview` (`unity_overview`):**
   Gives a compact (~3 KB) map of Unity version, Input System, packages, Build Settings scenes, key classes, tests, and Editor status — without opening Unity or scanning directories manually.

2. **Combine code edits + verification in ONE turn:**
   After editing `.cs` files, call `scenario` (`unity_scenario`) or `test` (`unity_test`) directly. Both compile automatically (using ~0.1–0.2s live Hot Reload whenever safe, or falling back to a full Unity compile with a clear reason) and stop immediately on compile errors.

3. **Prefer one `scenario` call over many small commands:**
   Bundle `play`, `time { fixed: 60, seed: 1 }`, `wait`, `click` / `input`, `eval` assertions, `shot`, and `stop` into a single `scenario` call. Works even when Unity is minimized or headless.

4. **Never hand-edit `.unity` or `.prefab` YAML:**
   Use `tree`, `get`, `set`, and atomic `edit` commands so references, anchors, serialized properties, and undo stacks stay valid.

5. **Debug without littering code with `Debug.Log`:**
   - Use `eval` (`unity_eval`) for one-off queries or live mutations (~0.2s).
   - Use `watch` (`unity_watch`) to sample values per frame and pause on a condition (`until` + `pause`).
   - Use `trace` (`unity_trace`) to attach a temporary method logpoint without modifying source files.

6. **Inspect MCP tool groups on demand:**
   In default `compact` mode, **22** core tools are active. Call `unity_tools` to unlock specialized groups (`time_input`, `trace_watch`, `profiler_spatial`, `editor_ops`, `multi_session`) or switch `UNITYLAB_MCP_PROFILE=full` for all **39** tools upfront.

7. **Visual overlays & lifecycle utilities:**
   - Use `shot --debug colliders|bounds` to inspect physics colliders or renderer bounds visually (see `reference/diagnostics.md`).
   - CLI lifecycle utilities include `update`, `register`, and `gh-release` for managing packaged installs and signed releases.

8. **Respect existing Editors and multi-agent turns:**
   - If the user already has a GUI Unity Editor open, UnityLab connects to it directly (never spawns a duplicate Editor).
   - If no Editor is open, MCP tools can auto-launch a headless Editor (`up`); close it with `down` when finished.
   - If another agent holds the turn, inspect `queue` (`unity_queue`) or use `--no-wait` to avoid blocking.
