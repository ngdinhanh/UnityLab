# Diagnostics & Visual Debug Reference

Quick reference for visual inspection, Console logs, reference audits, and performance profiling in UnityLab.

## Screenshots & Debug Overlays
- `unitylab shot --out frame.png` (`unity_shot`): Captures the Game view (works minimized or headless).
- `unitylab shot --debug colliders --out col.png`: Renders physics `colliders` overlays onto the capture.
- `unitylab shot --debug bounds --out bounds.png`: Renders renderer `bounds` overlays onto the capture.
- Valid values for `--debug`: `colliders|bounds`.

## Layout, References & Console
- `unitylab spatial` (`unity_spatial`): Checks UI overlaps, clipping, and off-screen elements.
- `unitylab check` (`unity_check`): Detects missing scripts, broken prefabs, and broken UnityEvents.
- `unitylab logs --types error` (`unity_logs`): Streams Console errors and stack traces.
- `unitylab profile --kind reload` (`unity_profile`): Reports the slowest `[InitializeOnLoad]` and `AssetPostprocessor` hooks after full reloads.
