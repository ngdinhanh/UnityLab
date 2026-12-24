# Multi-Agent & Multi-Session Workflows

UnityLab allows multiple AI coding sessions (for example, two Claude Code terminals or a mix of Codex and Cursor) to work safely against a single Unity project without colliding or corrupting Editor state.

## Built-In Turn Queue (Default — Zero Setup)

When two AI agents send commands to the same Unity Editor at the same time:
- UnityLab queues turns in FIFO order automatically.
- Each session can tag itself with `--as <session>` (CLI) or `session: "<name>"` (MCP); otherwise UnityLab derives a session ID automatically.
- If a session crashes or stops heartbeating for **30 s**, its turn lock is automatically released so other agents never get stuck.
- Compile errors introduced by another session are explicitly flagged (`not from your changes`) so an agent won't waste time debugging someone else's broken edit.

### Useful Queue Commands

```bash
# See who currently holds the Editor turn and who is waiting
unitylab queue

# Fail fast instead of waiting if the Editor is busy
unitylab compile --no-wait

# Manually clear a stale lock if needed
unitylab release --stale
```

## Isolated Git Worktree Sessions (`lab`)

If you want multiple AI agents editing different Git branches concurrently while sharing a warm Unity Editor without duplicating full multi-gigabyte Unity projects from scratch:

```bash
# Create a shared lab Editor once for your repo
unitylab lab create --game "C:\Projects\MyGame"

# Spin up an isolated worktree session for a feature branch
unitylab lab new feature-combat --game "C:\Projects\MyGame"

# Inspect active lab sessions
unitylab lab status --game "C:\Projects\MyGame"

# Clean up a finished worktree session
unitylab lab done "C:\Projects\MyGame-feature-combat"
```

Run `unitylab help lab` and `unitylab help queue` for full options.
