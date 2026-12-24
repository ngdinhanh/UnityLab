# Automated Playtest Scenarios

`scenario` lets an AI agent compile changes, enter Play Mode, simulate user input, assert gameplay state, capture screenshots, collect Console errors, and return to Edit Mode — **all in a single command or MCP tool call**.

This eliminates 6–8 back-and-forth LLM turns per test cycle and keeps runs deterministic even when Unity is minimized or running headless.

## Basic Example

```json
[
  { "play": true },
  { "time": { "fixed": 60, "seed": 42 } },
  { "wait": { "frames": 5 } },
  { "click": "Canvas/MainMenu/PlayButton" },
  { "wait": { "until": "GameManager.Instance.State == GameState.Playing", "timeout": 5 } },
  { "eval": "Player.Instance.Health", "expect": "100" },
  { "shot": "gameplay-start.png" },
  { "stop": true }
]
```

Run via CLI:
```bash
unitylab scenario --steps-file playtest.json
```

Or via MCP (`unity_scenario`):
```json
{
  "steps": [
    { "play": true },
    { "time": { "fixed": 60, "seed": 1 } },
    { "click": "Canvas/MainMenu/PlayButton" },
    { "wait": { "frames": 30 } },
    { "eval": "GameManager.Instance.Score >= 0", "expect": "true" },
    { "shot": "after-click.png" },
    { "stop": true }
  ]
}
```

## Common Scenario Steps

| Step | Example | Behavior |
| --- | --- | --- |
| **Auto-compile** | *(automatic before `play`)* | Compiles modified `.cs` files automatically (live Hot Reload when possible) and aborts immediately on compile error. |
| **`write` / `replace`** | `{ "replace": { "file": "Assets/Scripts/Player.cs", "old": "speed = 5f;", "new": "speed = 8f;" } }` | Safe edit with optional `ifSha` guard so concurrent edits are never silently overwritten. |
| **`play` / `stop`** | `{ "play": true }`, `{ "stop": true }` | Enters or exits Play Mode and waits until fully settled. |
| **`time`** | `{ "time": { "fixed": 60, "seed": 1 } }` | Locks deterministic 60 FPS stepping and RNG seed; game only advances during `wait` and input steps. |
| **`wait`** | `{ "wait": { "frames": 15 } }` or `{ "wait": { "until": "Score > 10", "timeout": 5 } }` | Advances exact frames, seconds, or waits until a C# condition becomes true. |
| **`click` / `input`** | `{ "click": "Canvas/HUD/JumpButton" }` | Clicks UI elements by path or simulates drag/swipe/key/gamepad inputs through Unity's EventSystem and Input System. |
| **`eval`** | `{ "eval": "Player.Instance.Coins", "expect": "50" }` | Runs C# inside the live game and verifies the result against `expect`. |
| **`shot`** | `{ "shot": "boss-fight.png" }` | Captures the Game view (works minimized or headless). |

## Tips for Reliable Scenarios

1. **Always include `{ "time": { "fixed": 60, "seed": 1 } }` right after `play`** when verifying physics, timers, or animations so frame counts are reproducible across machines.
2. **Batch edits and verification:** Combine your code edit + `scenario` in the same agent turn so the agent sees compile errors, runtime assertions, screenshots, and Console logs all at once.
3. **Inspect available flags anytime:** Run `unitylab help scenario`.
