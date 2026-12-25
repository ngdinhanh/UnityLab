# Free Live C# Hot Reload for Unity, Compile Guard & Reload Profiler

UnityLab includes a **standalone, free (Apache-2.0) live C# and Play-mode asset Hot Reload engine** for Unity 2021.3 LTS, 2022.3 LTS, and Unity 6.

## Use UnityLab Purely for Hot Reload (No AI / No MCP Required)

You do **not** need Claude, Codex, Cursor, or any MCP client to use UnityLab's Hot Reload:

1. Download **`UnityLab-<version>.unitypackage`** from [GitHub Releases](https://github.com/ngdinhanh/UnityLab/releases/latest) (or install via OpenUPM: `openupm add com.unitylab.bridge`).
2. Import into Unity and open **Tools → UnityLab**.
3. Enable **Hot Reload on Save** (and optionally **Compile Guard** in Settings).
4. Edit and save any `.cs` script in Visual Studio, Rider, or VS Code — UnityLab live-patches your running game in **~0.1–0.2s** without triggering a Domain Reload or losing Play Mode state.

No license key, no account, no per-seat Unity Pro/Enterprise paywall, and zero telemetry.

## What Hot-Reloads Instantly (~0.1–0.2s)

When you run `unitylab compile` (or enable **Hot Reload on Save** in **Tools → UnityLab**), UnityLab applies changes live without triggering a Unity Domain Reload and while **preserving Play Mode state**:

- Editing method bodies, constructors, properties, and operators
- Adding new methods, properties, private/static fields, or helper classes
- Changing method signatures, return types, `static` / `async` modifiers, or parameter names (when call sites are updated)
- Works in both **Debug** and **Release** Editor modes (including automatic caller repatching when Release optimization inlined a method)
- **Play-Mode Asset Hot Reload:** Editing **Textures (`Texture2D`)**, **Shaders**, **Spine assets**, and **`TextAsset` / JSON** files while in Play Mode updates live in memory immediately without waiting for a full Unity re-import.

## When UnityLab Performs a Full Unity Compile

Whenever a change requires Unity's own serialization or assembly pipeline to stay 100% consistent, UnityLab automatically falls back to a clean Unity compile and clearly reports why:

- Adding, removing, or changing the type of serialized fields (`[SerializeField]` / public Inspector fields)
- Adding or modifying `.asmdef` files or preprocessor defines
- Adding new `virtual` / `override` methods or new Unity lifecycle callbacks on existing live classes
- Burst-compiled jobs and struct layout changes

If your code has a syntax or type error, UnityLab returns exact `file(line,col): error CSxxxx` diagnostics in **~0.1s** without waiting for Unity to compile.

## Hot Reload on Save

Enable **Hot Reload on Save** directly in the **Tools → UnityLab** Editor window. Whenever you save a `.cs` file in your IDE, UnityLab applies the live patch automatically and posts a brief confirmation in the UnityLab Activity Log.

## Compile Guard (Preventing Accidental Full Recompiles)

Some third-party Unity Editor plugins call `AssetDatabase.Refresh()` or `CompilationPipeline.RequestScriptCompilation()` automatically (for example when entering/exiting Play Mode or focusing Unity), which wipes active hot patches and causes 5–15 second freezes.

- Open **Tools → UnityLab → Settings** and enable **Compile Guard** (opt-in per project).
- Explicit UnityLab compiles and manual Unity menu refreshes (**Assets → Refresh**) continue working normally, while stray plugin-triggered recompiles are blocked and logged.

## Reload Profiler (Diagnosing Slow Full Compiles)

Even with hot reload, structural changes still require a full Unity Domain Reload. UnityLab includes a lightweight **Reload Profiler** that automatically measures every full reload and identifies the slowest `[InitializeOnLoad]` callbacks and `AssetPostprocessor` hooks in your project:

```bash
unitylab profile --kind reload
```

This helps you pinpoint which third-party plugin or project initializer is responsible for multi-second reload pauses.

## Comparison with Other Unity Hot Reload Tools

| Feature | **UnityLab** | **Fast Script Reload** | **Hot Reload (4coder)** |
| --- | --- | --- | --- |
| **License & Commercial Use** | **Apache-2.0** (100% free for indie, Pro & Enterprise) | Open source (MIT) | Free for Unity Personal; paid license for Pro / Enterprise |
| **Works Standalone (No AI)** | Yes (**Hot Reload on Save** in `Tools → UnityLab`) | Yes | Yes |
| **Live C# Method Patching** | ~0.1–0.2s in Edit & Play Mode (state preserved) | Yes (Play Mode method detouring) | Yes (sub-second live patching) |
| **New Methods / Fields / Types** | Yes (new methods, private/static fields, helper types, signature updates) | Partial (focused mainly on method body edits) | Broad support |
| **Release-Mode Inline Handling** | Auto-repatches same-assembly callers (Debug still recommended) | Debug recommended | Handled internally |
| **Play-Mode Asset Hot Reload** | Yes (`Texture2D`, Shaders, Spine, `TextAsset`/JSON) | No | C# focused |
| **Compile Guard** | Yes (blocks stray third-party plugin `Refresh`/`RequestScriptCompilation`) | No | Yes (`disableCompilingFromEditorScripts`) |
| **Domain Reload Profiler** | Built-in (`[InitializeOnLoad]` & `AssetPostprocessor` breakdown) | No | No |
| **Optional AI / MCP Automation** | Built-in 39-tool MCP server + Playtest scenarios | No | No |
| **Platform Support (Hot Reload)** | Windows 10/11 x64 *(macOS/Linux C# detour in [Issue #1](https://github.com/ngdinhanh/UnityLab/issues/1); MCP bridge runs on macOS/Linux)* | Windows, macOS, Linux | Windows, macOS, Linux |
