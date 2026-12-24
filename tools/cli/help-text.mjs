import { IS_PACKAGED_BUILD } from './cli-helpers.mjs';

export const HELP = `UnityLab — control Unity Editors and manage the UnityLab bridge
  Detailed help for any command:  node tools/unitylab.mjs help <command>   (or <command> --help)

Project & setup:
  node tools/unitylab.mjs new       <folder> [--name <name>] [--unity <ver>] [--dev] [--no-up] [--full-packages] [--keep-open-spare]
  node tools/unitylab.mjs install   --game <project> | --scan <dir> [--dev | --pin <version>] [--non-interactive]
  node tools/unitylab.mjs sync      [--game <project>]     recopy bridge from the installed channel
  node tools/unitylab.mjs update    [--check | --download] [--game <project>] [--force] [--force-git] [--no-refresh] [--raw]
  node tools/unitylab.mjs register  --game <project>       register a .unitypackage-imported project for updates
  node tools/unitylab.mjs uninstall --game <project> | --scan <dir>
  node tools/unitylab.mjs status    [--game <project> | --scan <dir>]
  node tools/unitylab.mjs wait      [--game <project>] [--timeout <seconds>]
  node tools/unitylab.mjs up        [--game <project>] [--timeout <seconds>] [--idle <min>] [--release]   start headless Unity (Debug by default)
  node tools/unitylab.mjs down      [--game <project>] [--if-headless] [--keep-open-spare]   stop headless Unity (never closes GUI Editor)

Commands for AI (without --game: current directory, UNITY_PROJECT, or the only open Editor; exit code 0 = ok, 1 = error):
  node tools/unitylab.mjs overview  [--game <project>] [--full]   offline project map (Unity version, packages, scenes, classes, tests)
  node tools/unitylab.mjs agents    [--game <project>] [--refresh-only | --remove]   write/update AGENTS.md, CLAUDE.md and local launchers
  node tools/unitylab.mjs scenario  <steps.json|-> | --steps '<json>' [--from <N>] [--keep-playing] [--no-keep] [--keep-minutes <N>] [--no-auto-shot] [--continue] [--logs error|none] [--strict]
  node tools/unitylab.mjs compile   [--game <project>] [--no-hot] [--force-hot] [--wait] [--restart-play] [--strict] [--analyze bug|perf|none] [--no-analyze] [--burst-fallback] [--timeout <sec>] [--raw]
  node tools/unitylab.mjs play      [scene] [--scene <path|name>] [--fresh] [--frames <n>] [--game <project>] [--raw]
  node tools/unitylab.mjs stop      [--game <project>] [--raw]
  node tools/unitylab.mjs reload    [assets|spine] [--paths <Assets/...,...>] [--force] [--raw]   load edited shaders / prefabs / scenes / images / Spine into the running Editor (also in Play)
  node tools/unitylab.mjs shot      [out.png] [--mode game|camera|sceneview|focus|prefab] [--path …] [--angles iso,front] [--annotate] [--debug colliders|bounds] [--max-dim N] [--format png|jpg] [--quality 85] [--strip N,I] [--contact-sheet] [--w W] [--h H] [--ref <design.png>] [--golden <png>] [--raw]
  node tools/unitylab.mjs probe     [--include status,tree,get,ui,check,spy,logs] [--path …] [--live] [--raw]   single-batch multi-view state bundle
  node tools/unitylab.mjs code      <sym|xref|map|impact|audit> [<symbol>|<file.cs[:line]>] [--kind mono|so|burst|editor|bug|perf] [--raw]
  node tools/unitylab.mjs spatial   <frustum|navmesh|lighting|render|vram|all> [--camera <name>] [--from …] [--to …] [--raw]
  node tools/unitylab.mjs verify    <sanity|leaks|preflight|fuzz|ui_sweep|recorder> [--target android|ios|windows|webgl] [--seed N] [--steps N] [--raw]
  node tools/unitylab.mjs recorder  [--frames 60] [--crash] [--clear] [--raw]   180-frame Play Flight Recorder ring buffer & crash snapshot
  node tools/unitylab.mjs eval      '<C# code>' | - | --file <file.cs> [--raw]
  node tools/unitylab.mjs logs      [--types error,warning,log] [--since <n>] [--limit 50] [--filter <text>] [--stack] [--clear] [--raw]
  node tools/unitylab.mjs tree      [--scene <path|name> | --prefab <path> | --asset <path>] [--root <path>] [--depth 12] [--find <text>|t:<Type>|tag:<T>|layer:<L>|missing|inactive]
  node tools/unitylab.mjs get       [--scene … | --prefab … | --asset …] --path <path> [--component Image] [--props m_Color,m_Sprite] [--overrides] [--live] [--import] [--arrayOffset N] [--arrayLimit N]
  node tools/unitylab.mjs set       [--scene … | --prefab … | --asset …] --path <path> [--component Image] --values '{"m_Color":[1,0,0,1]}' [--strict]
  node tools/unitylab.mjs edit      [--scene … | --prefab …] [--new-scene [empty]] [--build-settings [first|only]] --ops '[…]' | --file <ops.json> [--strict]
  node tools/unitylab.mjs check     [--scene … | --prefab … | --asset … | --all] [--root <path>] [--max 300] [--strict] [--raw]
  node tools/unitylab.mjs ui        [--scene … | --prefab …] [--root <path>] [--all] [--changes] [--max 300] [--raw]
  node tools/unitylab.mjs hit       <path|#id|[x,y]> [--physics] [--raw]   raycast debugger (UI stack + Physics/Physics2D + collision diagnosis)
  node tools/unitylab.mjs spy       <path> [--component Comp] [--raw]      inspect UnityEvent (persistent + runtime) & C# event subscribers
  node tools/unitylab.mjs settings  [section] [--json '<edits>'] [--raw]   read/edit Tags, Layers, SortingLayers, Physics matrix, Render/Quality/Time/Player/BuildScenes
  node tools/unitylab.mjs editor    undo|redo|select|ping|frame|saveAll|reloadScene [path|asset] [--scene <s>] [--force] [--raw]
  node tools/unitylab.mjs input     tap|drag|swipe|pinch|scroll|down|move|up|type|key|axis|safearea|inputaction|gamepad|unfake [--at <path|#id|[x,y]>] [--from …] [--to …] [--frames n]
  node tools/unitylab.mjs time      --pause | --resume | --step <n> | --scale <x> | --fixed <fps> [--seed <n>] [--hold] | --advance <frames>
  node tools/unitylab.mjs watch     '<C# expr>' ['<expr2>'…] [--frames N | --seconds S] [--every 1] [--until '<bool>'] [--pause]
  node tools/unitylab.mjs trace     <Ns.Type.Method> [--frames N | --seconds S | --calls N] [--no-args] [--expr '<C#>'] [--max 50] [--raw]
  node tools/unitylab.mjs profile   [--frames 300] [--markers "A,B"] [--raw]
  node tools/unitylab.mjs test      [--init [--play] [--game-asmdef <dir>]] [--mode edit|play] [--filter <regex>] [--category <c>] [--assembly <asm>]
  node tools/unitylab.mjs refs      <Assets/... | GUID | ClassName> [--uses] [--limit 100]
  node tools/unitylab.mjs dialog    [--press <button>] [--title <text>]

Advanced, multi-session & release tools:
  node tools/unitylab.mjs queue     [--game <project>] [--raw]   (alias: who) inspect shared-Editor turn holder, FIFO queue, and Unity busy state
  node tools/unitylab.mjs release   [--stale | --force] [--game <project>]   release orphaned / stale shared-Editor turn leases
  node tools/unitylab.mjs serve     [--game <project>] [--idle <minutes>] [--status | --stop [--all]]   per-project CLI daemon (auto-started)
  node tools/unitylab.mjs lab       create | up | down | status | ps | kill <pid|all> | sync | sessions | config | new | done
  node tools/unitylab.mjs worker    up|down|list|rm [--name w1] [--import]
  node tools/unitylab.mjs call      <endpoint> --game <project> [--json '<body>']
  node tools/unitylab.mjs import    --game <project> --folder <layout> [--out Assets/...] [--shot file.png] [--raw]
${IS_PACKAGED_BUILD ? '  node tools/unitylab.mjs warm | hotstats | usage | errors | playcheck' : '  node tools/unitylab.mjs warm | hotstats | usage | errors | selftest | difftest | bench | playcheck | publish | rollback | list | meta | pack | gh-release'}

Shared single-Editor flags (any AI command):
  --as <session>   name this agent session for turn-queue notices & compile-error attribution (or env UNITYLAB_SESSION; default parent PID)
  --no-wait        return immediately with holder / Unity-busy details instead of waiting in the queue

Environment variables (CI / batch / unattended):
  UNITYLAB_NONINTERACTIVE=1  suppress Unity setup popups & update checks (alias: UNITYLAB_NO_PROMPT=1, or CI=1 / -batchmode)
  UNITYLAB_IDLE_DOWN_MIN=N   minutes before headless Unity auto-exits when idle (default 15; 0 = disable)
  UNITYLAB_AUTOUP=0          never auto-start headless Unity on commands
  UNITYLAB_TOOLS_ARCHIVE     path to standalone UnityLab-tools.tar.gz for --slim packages`;

export const COMMAND_HELP = {
  help: `Usage: node tools/unitylab.mjs help [<command>]
       node tools/unitylab.mjs <command> --help | -h

Prints full syntax, flags, and examples for <command> (offline, without touching Unity).`,

  scenario: `Usage:
  node tools/unitylab.mjs scenario <steps.json> [options]
  node tools/unitylab.mjs scenario - [options]                  (read JSON from stdin)
  node tools/unitylab.mjs scenario --file <steps.json|-> [options]
  node tools/unitylab.mjs scenario --steps '<json>' [options]

Runs multiple Unity actions in one round-trip. Auto-compiles changed C# files before running (hot reload or waited full compile; <70 ms no-op when unchanged).
In the open Play session (no play step): if the change cannot be hot-loaded (Unity defers the full compile until Play stops, or Awake / Start of
live objects changed), the scenario stops Play, compiles, re-enters Play, checks the new code is running, then runs the steps - it never tests old
code silently (--no-restart-play: fail instead). Edited assets (shader, prefab, Spine...) are loaded too (see help reload). Long --steps (over
~24000 characters, "Argument list too long") go through a file automatically with the bash launcher; in PowerShell use --file or stdin (-).
JSON "\n" inside an eval string reaches C# as a real line break; UnityLab turns it back into \n (no "Newline in constant").
When a step fails during Play, Play stays open by default (and auto-exits on the bridge after 10 min without UnityLab commands) so you can edit C# code (hot-patched) and resume from the failing step with --from <N>.

Options:
  --file <path|->      JSON file (array of steps or { steps, from?, keepPlaying?, keepOnFail?, keepMinutes?, autoShot?, logs? }) or "-" for stdin
  --steps '<json>'     Inline JSON array/object (prefer single quotes or stdin "-" in PowerShell)
  --from <N>           Resume from 1-based step N on the already-open Play session (hot-patches code edits; fails clearly if full compile is required)
  --keep-playing       Keep Play mode open after all steps pass (default: exit Play on pass)
  --no-keep            Exit Play mode immediately when a step fails (same as keepOnFail: false; alias: --stop-on-fail)
  --keep-minutes <N>   Auto-exit Play kept after a failure if no UnityLab command arrives for N minutes (default 10, or env UNITYLAB_KEEP_PLAY_MINUTES)
  --continue           Continue running remaining steps even after a step fails (exit code is still 1)
  --no-auto-shot       Disable automatic final-frame screenshot when the scenario has play and no shot step
  --logs <types>       Console log types read at the end since scenario start: "error" (default), "error,warning", "none"
  --strict             Treat [bug] Unity static-analysis warnings on changed code as compile errors
  --analyze <mode>     Unity static analysis on changed code: "bug" (default), "perf" (bug + perf), or "none"
  --no-analyze         Disable Unity static analysis for this run
  --restart-play       Also allow re-entering Play after write / replace steps in the middle of the run (before the first step it is the default)
  --no-restart-play    Never re-enter Play: a change that cannot be hot-loaded fails the scenario instead (it never runs the steps on old code)
  --no-reenable        Do not disable / enable live components whose OnEnable / OnDisable changed (see help compile)
  --no-keep-running    Let the game pause itself when the Unity Editor loses focus (by default UnityLab undoes Time.timeScale = 0 set in
                       OnApplicationFocus(false) while the scenario runs, and reports it)
  --as <session>       Name this agent session for shared-Editor turn-queue notices & compile-error attribution
  --no-wait            Return immediately with holder / Unity-busy details instead of waiting in the queue
  --game <project>     Unity project path (default: cwd, UNITY_PROJECT, or the only open Editor)
  --raw                Print full JSON result (still exits with code 1 when ok is false)

Step actions (each step is "action" or { <action>: <value>, ... }):
  Lifecycle & time:
    "compile" | { compile: { hot?: true } }
    "reload" | { reload: "spine" | { spine?: true, paths?: ["Assets/..."] } }   load edited assets / rebuild live Spine skeletons (help reload)
    { play: "Assets/Scenes/Main.unity" | { scene?, fresh?: false, frames?: 2 } }
    "stop"
    { wait: 250 | { ms?, frames?, seconds?, until?: "<C# bool>", exists?, gone?, scene?, log?, text?, settled?: true, timeoutSec?: 10 } }
    { assert: { exists?, gone?, active?, ui?, clickable?, path?, prop?, count?, find?, eq?, ne?, gt?, gte?, lt?, lte?, contains?, scene?, log?, noConsoleErrors?: true } }
    { snapshot: "name" | { name, path?, root?, depth? } }
    { diff: { from: "nameA", root?, depth? } }   (diffs live hierarchy & UI against snapshot "nameA")
    { time: { pause?: bool, step?: N, scale?: x, fixed?: 60, seed?: N, hold?: bool } }
        fixed: every frame is exactly 1/fps game seconds. In a scenario the game is then HELD: it stands still between steps and advances only in
        wait {seconds | frames | until} (exactly that many frames) and input steps (exactly the frames they need), so an eval sees the state at
        the exact game time you asked for, the same on every run. Put it right after play: fixed / seed then apply from the very first frame.
        hold: false = old behaviour (the game keeps running between steps, faster than real time when headless).

  Code editing (auto-compiled before the next Unity step):
    { write: { file: "Assets/Scripts/Foo.cs", text: "<full UTF-8 content>" } }
    { replace: { file: "Assets/Scripts/Foo.cs", old: "<exact snippet>", new: "<replacement>", all?: false } }

  Code execution & live diagnostics:
    { eval: "<C# expression or statements>", expect?: "<expected string>" }
    { watch: "<expr>" | ["<e1>", "<e2>"] | { exprs: [...], frames?: 60, seconds?, every?: 1, until?: "<C# bool>", pause?: false } }
    { trace: "Ns.Type.Method" | { method: "Ns.Type.Method", frames?: 60, seconds?, calls?, args?: true, expr?: "<C#>", max?: 50 } }
    { profile: 300 | { frames: 300, markers?: ["Physics.Simulate", "Gfx.WaitForPresent"] } }
    { logs: "error,warning" | { types?: "error,warning,log", filter?: "text", limit?: 30, stack?: false } }

  Screenshots & visual verification:
    { shot: "out.png" | { out?, w?, h?, render?: false, scene?, prefab?, object?, root?, pos?: [x,y,z], lookAt?: [x,y,z], dist?, bg?: "#1E1E1EFF", debug?,
        annotate?: false, onlyInteractive?: false,
        ref?: "design/shop.png", region?: [x, y, w, h], fit?: "stretch" | "contain", overlay?: true,
        golden?: "tests/golden/shop.png", update?: false, threshold?: 0.002, tolerance?: 8 } }
      - ref: compares against an external design/reference PNG (auto-resizes, reports diff % + largest diff region, writes .diff.png and 50% .overlay.png, warns on transparent/blank regions, NEVER overwrites a missing ref)
      - golden: regression baseline (saves the first run if golden does not exist yet)

  UI & input (works in headless Unity via EventSystem):
    { ui: { scene?, prefab?, root?, all?: false, changes?: false, max?: 80 } }
    { click: "Canvas/Menu/PlayBtn" | { path } }
    { buttons: "optionalNameFilter" }
    { tap: "#id" | "Canvas/Btn" | [x, y] | { at, hold?: frames } }
    { drag: { from: "Canvas/Card" | [x, y], to: { path: "Canvas/Slot", offset?: [dx, dy] } | [x, y], frames?: 10 } }
    { swipe: { from: [x, y], delta: [dx, dy], frames?: 10 } }
    { pinch: { at?: [x, y], fromDistance: 100, toDistance: 240, frames?: 10 } }
    { type: { at?: "Canvas/Input", text: "Hello", submit?: false } }
    { scroll: { at: "Canvas/List" | [x, y], delta: [0, -1] } }
    { pointer: { action: "down" | "move" | "up", at: "Canvas/Btn" | [x, y] } }
    { key: "Space" | { key: "Space", mode?: "press" | "down" | "up", frames?: 1 } }
    { inputaction: { name: "Player/Jump", value?: 1 | [x, y], frames?: 1 } }
    { gamepad: { button?: "south", leftStick?: [x, y], rightStick?: [x, y], leftTrigger?: 0..1, rightTrigger?: 0..1, frames?: 1 } }
    { hit: "Canvas/Btn" | "#id" | [x, y] | { at, physics?: true } }
    { safearea: [x, y, w, h] | null }
    { gamesize: [1080, 1920] | "1080x1920" | { w: 1080, h: 1920 } }

  Scene, prefab, Editor & tests:
    { tree: { scene?, prefab?, asset?, root?, depth?: 12, find?, components?: true, maxNodes?: 400 } }
    { get: { scene?, prefab?, asset?, path: "Canvas/Panel", component?: "Image", props?: ["m_Color"] } }
    { set: { scene?, prefab?, asset?, path: "Canvas/Panel", component?: "Image", values: { color: [1, 0, 0, 1] }, save?: true, strict?: false } }
    { edit: [ops] | { scene?, prefab?, newScene?, buildSettings?, ops: [...], save?: true, strict?: false } }
    { check: "all" | "Assets/Scenes/Main.unity" | { scene?, prefab?, asset?, all?, root?, failOnBroken?: true } }
    { menu: "Tools/Run Action" | { item: "Tools/Run Action" } }
    { test: { mode?: "edit" | "play", filter?, category?, assembly? } }
    { cmd: "refresh" | { name: "playshot", w: 640, h: 360 } }

Examples:
  # Run a scenario file; if step 4 fails in Play, fix C# code and resume straight from step 4:
  node tools/unitylab.mjs scenario steps.json
  node tools/unitylab.mjs scenario steps.json --from 4

  # Pipe JSON via stdin in PowerShell (avoids quote-escaping issues):
  @'
  [
    { "play": "Assets/Scenes/Main.unity" },
    { "tap": "Canvas/Menu/StartButton" },
    { "wait": { "frames": 10 } },
    { "eval": "GameManager.Instance.State.ToString()", "expect": "Playing" },
    { "shot": { "w": 1080, "h": 1920, "ref": "design/gameplay.png", "threshold": 0.02 } }
  ]
  '@ | node tools/unitylab.mjs scenario -`,

  compile: `Usage: node tools/unitylab.mjs compile [--game <project>] [--no-hot] [--force-hot] [--wait] [--restart-play] [--strict] [--analyze bug|perf|none] [--no-analyze] [--burst-fallback] [--timeout <sec>] [--raw]
Compiles changed .cs files, runs Microsoft.Unity.Analyzers on changed declarations (~1-10 ms in the daemon), and warns on deleted scripts, unattachable MonoScripts, or renamed serialized fields (~1 ms, no Unity needed).
Uses hot reload (~0.1-0.3 s, keeps Play state) when possible; otherwise runs a quick syntax/type check and triggers a Unity full compile.
Options:
  --no-hot         Always run a full Unity compile instead of hot reload
  --force-hot      In a Release Editor, also hot-patch tiny methods that may have been inlined
  --burst-fallback Hot-patch [BurstCompile] methods by temporarily falling back to managed execution until next full compile
  --wait           Wait for a full Unity compile + domain reload to finish before returning
  --restart-play   During Play, if the change cannot be hot-loaded (full compile needed, Awake / Start of live objects changed, prefab change
                   not syncable): stop Play, compile, re-enter Play (same scene) and check the new code is the one running
  --no-reenable    During Play, do not disable / enable live components whose OnEnable / OnDisable changed (only report them)
  --strict         Treat [bug] static-analysis warnings on changed code as errors (exits 1 without patching)
  --analyze <m>    Static-analysis mode: "bug" (default), "perf" (bug + performance rules), or "none"
  --no-analyze     Disable Unity static analysis (or set env UNITYLAB_ANALYZE=0)
  --timeout <sec>  Max wait time in seconds (default 300)
  --raw            Print JSON result (exits 1 on compile error)

What happens to the running game when you edit during Play:
  - method bodies, new methods / fields, changed const values: hot-patched, game state kept
  - changed initializer of a static field / auto-property (e.g. static readonly Look Rest = new Look(...)): re-initialized with the new value
    (types with a static constructor: full compile)
  - OnEnable / OnDisable edited: live components are disabled with the OLD code and enabled with the NEW code (--no-reenable: only report)
  - Awake / Start edited (or OnEnable without OnDisable): live objects already ran the old version -> reported "stale" with the object count;
    --restart-play re-enters Play for it (scenario does by default). A type with "void OnHotReload()" gets it called instead (static: once;
    instance: on each live object) - put cache clearing / re-registration there
  - edited assets (shader, material, prefab, image, Spine data): imported even when the Editor is headless / unfocused; runtime materials get
    the recompiled shader, live prefab instances get NEW nodes, Spine skeletons are rebuilt keeping animation + time; what cannot be updated in
    place in Play is marked "stale" and --restart-play handles it too`,

  reload: `Usage: node tools/unitylab.mjs reload [assets|spine] [--paths Assets/a.shader,Assets/b.prefab] [--force] [--game <project>] [--raw]
Imports edited assets (shaders, materials, textures, prefabs, scenes, Spine data, scripts...) into the running Editor even when it is headless
or unfocused (when Unity does not refresh automatically), reloads modified open scenes cleanly, updates live materials / prefab instances / SkeletonRenderer / SkeletonGraphic, and
reports anything whose change only takes effect on re-entering Play (e.g. a component deleted from a prefab while Play is running).
  --force        discard unsaved Editor changes when reloading modified open scenes
  reload spine   rebuild every active Spine skeleton in the scene (keeping current animation and track time)`,

  play: `Usage: node tools/unitylab.mjs play [scene] [--scene <path|name>] [--fresh] [--frames <n>] [--game <project>] [--raw]
Auto-compiles changed C# files first, enters Play mode (optionally opening <scene> cleanly without saving dirty changes), and steps N frames (default 2).`,

  stop: `Usage: node tools/unitylab.mjs stop [--game <project>] [--raw]
Exits Play mode.`,

  shot: `Usage: node tools/unitylab.mjs shot [out.png] [options]
Captures a screenshot during Play (or renders an object/scene/prefab in Edit mode), with optional Set-of-Marks annotation and reference image comparison.
Options:
  [out.png], --out <file>     Output PNG path (default: Library/UnityLab/shots/<timestamp>.png)
  --w <px> --h <px>           Target width and height (headless Unity renders at w x h)
  --max-dim <px>              Cap longest image edge to <px> while preserving aspect ratio
  --format png|jpg            Output image format (default: png; --quality 1..100 for jpg, default 85; --ref/--golden/--annotate/--contact-sheet require png)
  --mode <m>                  Capture mode: game | camera | sceneview | focus | prefab
  --path <p> --camera <c>     Target GameObject path (focus) or Camera name/path (camera)
  --angles <list>             Comma-separated multi-angle list for focus/prefab (e.g. front,side,iso,top)
  --debug <mode>              Debug render overlay: colliders | bounds
  --strip <frames,interval>   Multi-frame Play filmstrip contact sheet (or JSON '{"frames":4,"interval":15}')
  --contact-sheet             Stitch multi-angle captures into a single labeled contact sheet PNG
  --render                    Render cameras + canvases directly to a RenderTexture even in GUI Editor
  --scene <s> --prefab <p>    Edit-mode scene or prefab render without entering Play
  --object <path> --root <p>  Focus render on a GameObject or UI root
  --pos '[x,y,z]' --look-at '[x,y,z]' --dist <d> --bg '#RRGGBBAA'   3D camera framing & background color
  --annotate                  Draw Set-of-Marks numbered UI boxes (#id) onto the shot (ref/golden diffs still compare the clean unannotated frame)
  --only-interactive          With --annotate, label only interactive UI elements
  --ref <design.png>          Compare against an external design PNG (resizes, reports largest diff region, writes .diff.png + .overlay.png; missing ref fails)
  --region '[x,y,w,h]'        Compare only this pixel rectangle
  --fit stretch|contain       How --ref of a different aspect ratio is fitted (default: stretch)
  --no-overlay                Skip writing the 50% translucent .overlay.png when using --ref
  --golden <baseline.png>     Regression baseline PNG (first run saves it if missing; --update overwrites)
  --update                    Overwrite --golden with the new screenshot
  --threshold <0..1>          Max allowed differing pixel ratio (default 0.002 = 0.2%)
  --tolerance <0..255>        Per-channel tolerance 0..255 before a pixel counts as different (default 8)
  --raw                       Print JSON result (exits 1 on capture or diff failure)`,

  eval: `Usage: node tools/unitylab.mjs eval '<C# code>' | - | --file <file.cs> [--game <project>] [--raw]
PowerShell (keeps double quotes in C# strings intact):
  @'
  var gm = Object.FindObjectOfType<GameManager>(); Debug.Log("score " + gm.score); return gm.score;
  '@ | node tools/unitylab.mjs eval -
Compiles and executes a C# expression or statement block inside the open Editor (Edit or Play mode) in ~0.1 s without recompiling the project.
Use single quotes or pipe stdin ("eval -") in PowerShell so double quotes inside C# strings are preserved.`,

  logs: `Usage: node tools/unitylab.mjs logs [--types error,warning,log] [--since <n>] [--limit 50] [--filter <text>] [--stack] [--clear] [--game <project>] [--raw]
Reads Unity Console entries. Explicitly states when entries exist in Console but none matched --since / --types / --filter.`,

  tree: `Usage: node tools/unitylab.mjs tree [--scene <s > | --prefab <p> | --asset <folder>] [--root <path>] [--depth 12] [--find <text|t:Type|tag:Tag|layer:Layer|missing|inactive>] [--maxNodes 400] [--raw]
Prints the GameObject hierarchy of open scenes, a scene file, or a prefab, with active state and key components.`,

  get: `Usage: node tools/unitylab.mjs get [--scene <s > | --prefab <p> | --asset <a>] --path <goPath> [--component <Type>] [--props p1,p2] [--overrides] [--live] [--import] [--raw]
Reads serialized Inspector properties of a GameObject, component, ScriptableObject, or Material.
Options:
  --overrides Read Prefab instance property/component overrides
  --live      During Play (or Edit), include live runtime diagnostics (Rigidbody velocity, Animator state, NavMeshAgent, non-serialized fields)
  --import    With --asset, read TextureImporter / ModelImporter / AudioImporter settings instead of serialized asset fields`,

  set: `Usage: node tools/unitylab.mjs set [--scene <s > | --prefab <p> | --asset <a>] --path <goPath> [--component <Type>] --values '<json>' [--save false] [--strict] [--raw]
Sets serialized properties via Unity's Undo/SerializedObject API, checks touched objects for newly broken/unassigned references, and saves (with --strict: rolls back if a new broken reference is introduced).`,

  edit: `Usage: node tools/unitylab.mjs edit [--scene <s > | --prefab <p>] [--new-scene [empty]] [--build-settings [first|only]] (--ops '<json>' | --file <ops.json>) [--save false] [--strict] [--raw]
Runs structural scene/prefab/asset operations atomically through the Unity API (never edit .unity/.prefab YAML by hand), saves once,
and checks touched objects for broken/unassigned wiring. If any op fails, every earlier op is undone and nothing is saved
(--strict: also roll back when a new broken reference appears). During Play it edits live objects only (not saved).

--ops is a JSON array of { "op": "<name>", ... }. Paths are hierarchy paths ("Canvas/Shop/Buy"); in a prefab, omit the root name.
Ops (required, optional?):
  create       path, components?: ["Image","Button",...], values?, anchor?: "<preset>" | {preset,size?,pos?,margins?},
               primitive?: Cube|Sphere|Capsule|Cylinder|Plane|Quad, collider?: false, ui?: true, index?
               Parent must exist (or be created by an earlier op). Under a RectTransform / with UI components it gets a RectTransform.
  instantiate  prefab: "Assets/.../X.prefab", parent, name?, index?, values?     (keeps the prefab link)
  delete       path                                    (objects inside a nested prefab: unpack first or edit the source prefab)
  move         path, parent?, index?, name?, keepWorld?: false
  duplicate    path, name?, parent?
  add          path, component, values?
  remove       path, component                         (refused when another component requires it)
  set          path, component?, values  |  asset: "Assets/.../X.asset", values
  anchor       path, preset, size?: [w,h], pos?: [x,y], margins?: [left,bottom,right,top] | margin?: n, pivot?: false
               presets: top-left top top-right left center right bottom-left bottom bottom-right
                        top-stretch middle-stretch bottom-stretch stretch-left stretch-center stretch-right stretch
  listen       path, target, method, event?: "onClick", component?, arg?   (persistent UnityEvent listener, saved like Inspector drag-drop;
               method: public void; arg: int | float | string | bool | "go:Path/To/Obj" | "Assets/...")
  unlisten     path, event?, method?                   (no method: remove all listeners of that event)
  unpack            path, completely?: false
  createAsset       path: "Assets/.../X.asset|.mat|.controller|.anim|.renderTexture|.physicsMaterial2D|.physicMaterial|.spriteatlas", type, shader?, values?
  savePrefab        path, prefab: "Assets/.../X.prefab", connect?: true
  applyOverrides    path                               (applies prefab instance overrides back to source prefab asset)
  revertOverrides   path                               (reverts prefab instance overrides to source prefab)
  reorderComponent  path, component, delta: -1 | 1     (moves component up/down on GameObject)
  copyComponent     path, from, component, replace?: false
  bulkSet           find, root?, component?, values    (find: substring | t:Type | tag:Tag | layer:Layer | missing | inactive)
  setImport         asset: "Assets/...", values        (TextureImporter / ModelImporter / AudioImporter settings + reimport)
  moveAsset         asset (or from): "Assets/...", to: "Assets/..."     (GUID-safe AssetDatabase move)
  renameAsset       asset: "Assets/...", name: "NewName"                (GUID-safe AssetDatabase rename)
  copyAsset         asset (or from): "Assets/...", to: "Assets/..."     (AssetDatabase copy)
  deleteAsset       asset: "Assets/..."                                 (AssetDatabase delete, rolled back if later op fails)
  editAnimator      asset: "Assets/.../X.controller", layer?, addParams?, removeParams?, addStates?, setStates?, removeStates?, addTransitions?, removeTransitions?
  editClip          asset: "Assets/.../X.anim", frameRate?, loop?, setCurve?, setCurves?, setSpriteCurve?, addEvents?, clearEvents?
  sliceSprite       asset: "Assets/.../sheet.png", cols?, rows?, cellW?, cellH?, pad?, pivot?: [x,y], rects?: [{name,x,y,w,h,pivot?,border?}], ppu?
  editSpriteAtlas   asset: "Assets/.../X.spriteatlas", create?: true, add?: ["Assets/..."], remove?: ["Assets/..."], packing?: {...}, texture?: {...}
  createPrefabVariant  basePrefab: "Assets/.../Base.prefab", variant: "Assets/.../Var.prefab", overrides?: [{path?,component?,values}]
  editTilemap       path: "Grid/Tilemap", tiles?: [{x,y,z?,tile}], boxFill?: {from:[x,y],to:[x,y],tile}, clear?: false

values: flat {"color": "#FFCC00FF", "text": "Buy"} or per component {"Image": {"color": [1,1,1,1]}, "Button": {"interactable": true}}.
Value formats: color [r,g,b,a] 0..1 or "#RRGGBBAA"; vectors [x,y] / [x,y,z]; enums by name ("Sliced"); sprite/asset "Assets/ui/a.png";
object reference "go:Canvas/Panel"; rotation [x,y,z] = Euler. Component names: short class name (Image, Button, TextMeshProUGUI, your script)
or full name. Read current values first with "get" (same property names).

Examples:
  1) uGUI button with a child label, centered, wired to GameManager.Buy(3):
     [{"op":"create","path":"Canvas/Buy","components":["Image","Button"],"values":{"color":"#2E7D32FF"},"anchor":{"preset":"center","size":[220,80]}},
      {"op":"create","path":"Canvas/Buy/Label","components":["TextMeshProUGUI"],"anchor":"stretch",
       "values":{"text":"Buy","fontSize":36,"horizontalAlignment":"Center","verticalAlignment":"Middle","color":"#FFFFFFFF"}},
      {"op":"listen","path":"Canvas/Buy","target":"GameManager","method":"Buy","arg":3}]
  2) hidden panel stretched to the top 300 px of the screen:
     [{"op":"create","path":"Canvas/Shop","components":["Image"],"values":{"color":"#202020E0"},"anchor":{"preset":"top-stretch","size":[0,300]}},
      {"op":"set","path":"Canvas/Shop","values":{"active":false}}]
  3) ScriptableObject asset with values:
     [{"op":"createAsset","path":"Assets/Data/Shop.asset","type":"ShopConfig","values":{"price":5,"title":"Starter pack"}}]

PowerShell: put the JSON in a file (--file ops.json) or pipe it: @' [ ...ops ] '@ | node tools/unitylab.mjs edit --file -
Inside "scenario", the same array goes in a step: { "edit": [ ...ops ] }.`,

  check: `Usage: node tools/unitylab.mjs check [--scene <s> | --prefab <p> | --asset <a> | --all] [--root <goPath>] [--max 300] [--strict] [--game <project>] [--raw]
Checks scene, prefab, or asset wiring for broken or unassigned references (read-only: never modifies or saves scenes).
Severity levels:
  broken      Missing script (<missing script>), prefab instance missing source prefab, dangling ObjectReference (deleted asset/object),
              UnityEvent persistent listener with null/missing target, empty method name, missing method, or signature mismatch.
  unassigned  Null serialized ObjectReference fields / array elements on project MonoBehaviours and ScriptableObjects.
Options:
  --all       Scan all scenes in EditorBuildSettings.scenes plus all prefabs in Assets/ additively without disturbing open scenes
  --root <p>  Only check the hierarchy under this GameObject path
  --max <n>   Max issue lines printed (default 300)
  --strict    Exit with code 1 when any broken or unassigned issue is found`,

  ui: `Usage: node tools/unitylab.mjs ui [--scene <s > | --prefab <p>] [--root <path>] [--all] [--changes] [--max 300] [--game <project>] [--raw]
Text snapshot of on-screen UI elements: #id, role, label, pixel rect [x,y,w,h], and hit-test warnings (COVERED, OFFSCREEN, not clickable).`,

  input: `Usage: node tools/unitylab.mjs input <tap|drag|swipe|pinch|type|scroll|down|move|up|key|axis|inputaction|gamepad|safearea|unfake> [--at <path|#id|[x,y]>] [--from …] [--to …] [--delta '[dx,dy]'] [--text '...'] [--name '<Action>'] [--value <v>] [--frames n] [--raw]
Simulates pointer/touch, text input, pinch, legacy Input keys/axes, and New Input System keys/InputActions/virtual Gamepad during Play (works in headless Unity).`,

  time: `Usage: node tools/unitylab.mjs time [--pause | --resume | --step <frames> | --scale <x> | --fixed <fps>] [--seed <n>] [--hold | --hold false] [--advance <frames>] [--game <project>] [--raw]
Controls Play-mode time: pause/resume, exact frame stepping, Time.timeScale, or deterministic fixed-fps game time.
  --fixed <fps>      every frame advances exactly 1/fps game seconds (headless: faster than real time). The game keeps running between commands unless --hold.
  --hold             (with --fixed) the game stands still between commands; advance it with --advance <frames> (or scenario wait steps). --hold false / --resume: let it run.
  --advance <frames> run exactly that many frames, then pause (needs --fixed).
In a scenario, {time: {fixed: 60, seed: 1}} holds by default: see help scenario.`,

  watch: `Usage:
  node tools/unitylab.mjs watch '<C# expr>' ['<expr2>'…] [--frames N | --seconds S] [--every 1] [--until '<C# bool>'] [--pause] [--raw]
  node tools/unitylab.mjs watch --game <project> [--pid <Unity PID>] [--debounce <ms>]   (background file-save hot-reload watcher for GUI Editor; --debounce: quiet time before patching, default 30)
Samples C# expressions every frame on Unity's main thread during Play, printing only changed frames + min/max/first/last.`,

  trace: `Usage: node tools/unitylab.mjs trace <Ns.Type.Method> [--frames N | --seconds S | --calls N] [--no-args] [--expr '<C#>'] [--max 50] [--game <project>] [--raw]
Attaches a temporary, non-destructive hot-reload logpoint to a C# method, records calls/args/return/exceptions/timing, and restores original code.`,

  profile: `Usage: node tools/unitylab.mjs profile [--frames 300] [--markers m1,m2] [--game <project>] [--raw]
Records N frames in Play and summarizes frame time (avg/p50/p95/max), GC allocs, draw calls, hottest PlayerLoop subsystems, and optional custom ProfilerRecorder --markers.`,

  test: `Usage: node tools/unitylab.mjs test [--init [--play] [--game-asmdef <dir>]] [--mode edit|play] [--filter <regex>] [--category <c>] [--assembly <asm>] [--fresh] [--strict] [--analyze bug|perf|none] [--no-analyze] [--timeout <sec>] [--raw]
Auto-compiles changed code and runs Unity Test Framework tests (or sets up Test Framework + sample assembly with --init).`,

  overview: `Usage: node tools/unitylab.mjs overview [--full] [--game <project>] [--raw]
One-screen summary of the project for the first turn (~3 KB, reads files, Unity does not need to be open): product and Unity version,
input system and notable packages, Build Settings scenes with their root objects, assemblies with script counts, the main MonoBehaviour /
ScriptableObject classes (those used in the build scenes first) with a few public methods, test count, Editor state when it is open.
  --full   do not cut the lists`,

  refs: `Usage: node tools/unitylab.mjs refs <Assets/... | GUID | ClassName> [--uses] [--limit 100] [--game <project>] [--raw]
Finds which scenes/prefabs/assets reference a target asset or script GUID (or what assets it uses with --uses). Runs offline without Unity.`,

  dialog: `Usage: node tools/unitylab.mjs dialog [--press <button>] [--title <text>] [--game <project>]
Lists modal Win32 dialogs blocking a GUI Unity Editor on Windows, or presses a button by label.`,

  up: `Usage: node tools/unitylab.mjs up [--game <project>] [--timeout <sec>] [--idle <minutes>] [--release]
Starts a headless (batchmode) Unity Editor in Debug mode (for hot reload) if none is open, and waits until the bridge responds.
Options:
  --idle <minutes>   Auto-exit headless Unity after N idle minutes with no UnityLab commands (default 15; 0 = disable; env: UNITYLAB_IDLE_DOWN_MIN)
  --release          Start without -debugCodeOptimization
  --timeout <sec>    Max wait time in seconds (default 600)
Set UNITYLAB_AUTOUP=0 to prevent AI commands from auto-starting headless Unity.`,

  down: `Usage: node tools/unitylab.mjs down [--game <project>] [--if-headless] [--keep-open-spare] [--no-open-spare] [--raw]
Cleanly shuts down the headless Unity started by UnityLab and waits for Temp/UnityLockfile to be released (never closes a user's GUI Editor).
Options:
  --if-headless      Exit 0 (no-op) when a GUI Unity Editor is open instead of returning an error — safe to run before studio batch builds/tests.`,

  new: `Usage: node tools/unitylab.mjs new <folder> [--name <productName>] [--unity <ver>] [--dev] [--no-up] [--keep-open-spare] [--raw]
Creates a ready-to-code Unity project from a warmed template and starts headless Unity.`,

  install: `Usage: node tools/unitylab.mjs install (--game <project> | --scan <dir>) [--dev | --pin <version>] [--non-interactive] [--no-agent-docs]
Copies the UnityLab Editor package into <project>/Assets/UnityLab (excluded via .git/info/exclude).
Also writes, unless --no-agent-docs: a launcher in the project folder (unitylab.cmd / unitylab, hidden from git) and a UnityLab section in
AGENTS.md / CLAUDE.md at the repository root (skipping CLAUDE.md when it already imports @AGENTS.md), so any AI agent finds and uses UnityLab by itself.
Options:
  --non-interactive  Unattended / CI install mode (alias: --no-prompt; sets UNITYLAB_NONINTERACTIVE=1)
  --no-agent-docs    Skip writing AGENTS.md / CLAUDE.md and launcher scripts
uninstall removes both.`,

  agents: `Usage: node tools/unitylab.mjs agents --game <project> [--refresh-only] [--remove]
Writes only the AI agent part of install: the launcher in the project folder (unitylab.cmd / unitylab, hidden from git) and the
UnityLab section in AGENTS.md and CLAUDE.md at the repository root. The bridge imported from the .unitypackage runs it by itself.
--refresh-only: update what is already there, add nothing new. --remove: take both out again.`,

  sync: `Usage: node tools/unitylab.mjs sync [--game <project> | --scan <dir>]
Recopies the UnityLab package from each project's configured channel (current / dev / pin).`,

  update: `Usage: node tools/unitylab.mjs update [--check | --download] [--game <project>] [--force] [--force-git] [--no-refresh] [--allow-play] [--raw]
Checks GitHub Releases for a signed UnityLab update, verifies SHA-256 + ECDSA P-256 signature, and self-applies the update cleanly across tools and installed projects.`,

  register: `Usage: node tools/unitylab.mjs register --game <project> | --scan <dir>
Records a project that already imported UnityLab (.unitypackage) in state/installs.json so future updates sync it automatically.`,

  'gh-release': `Usage: node tools/unitylab.mjs gh-release [--init-key | --dry-run] [--dev] [--repo owner/repo]
Packages, cryptographically signs (ECDSA P-256 + manifest), and publishes a UnityLab release to GitHub Releases.`,

  uninstall: `Usage: node tools/unitylab.mjs uninstall (--game <project> | --scan <dir>)
Removes Assets/UnityLab and its .git/info/exclude entry from the project.`,

  status: `Usage: node tools/unitylab.mjs status [--game <project> | --scan <dir>]
Shows installed bridge channel/version and live Editor state (PID, batchmode, compiling, compile errors).`,

  wait: `Usage: node tools/unitylab.mjs wait [--game <project>] [--timeout <seconds>]
Waits until the project's Unity Editor bridge is online and idle.`,

  call: `Usage: node tools/unitylab.mjs call <endpoint> [--game <project>] [--json '<body>']
Sends a raw HTTP request to the Unity bridge (status, compile, logs, tree, get, set, edit, cmd, ...). Exits 1 when ok is false.`,

  import: `Usage: node tools/unitylab.mjs import --game <project> --folder <layoutDir> [--out Assets/...] [--shot out.png] [--raw]
Builds a Unity UI prefab from PSD layout export files.`,

  worker: `Usage: node tools/unitylab.mjs worker <up|down|list|rm> [--name w1] [--import] [--game <project>] [--raw]
Manages read-only secondary headless Editors sharing Assets/Packages/ProjectSettings with the main project.`,

  lab: `Usage: node tools/unitylab.mjs lab <create|up|down|status|ps|kill|sync|sessions|config|new|done> [--game <mainProject>] [...]
Manages a single shared headless Editor serving multiple git worktree AI sessions in turns.`,

  warm: `Usage: node tools/unitylab.mjs warm [--game <project>]
Starts and warms the Roslyn HotPatch daemon ahead of the first compile/eval.`,

  hotstats: `Usage: node tools/unitylab.mjs hotstats [--game <project>] [--top 15] [--reset]
Prints hot-reload hit rate and most common fallback reasons for the project.`,

  usage: `Usage: node tools/unitylab.mjs usage [--game <project>] [--since <iso|30m|2h|7d|today>] [--top 15] [--reset] [--raw]
Summarizes CLI + MCP tool call counts, latency, and grouped failure causes from Library/UnityLab/usage.jsonl.`,

  errors: `Usage: node tools/unitylab.mjs errors [--top 20] [--reset]
Prints grouped MCP tool error shapes logged across sessions.`,

  selftest: `Usage: node tools/unitylab.mjs selftest [--game <devProject>] [--only <regex>] [--reuse] [--keep-up] [--worker] [--legacy-bridge] [--force]
Runs the end-to-end integration test suite on a dev-channel test project (cleans up generated assets afterwards).`,

  difftest: `Usage: node tools/unitylab.mjs difftest [--game <devProject>] [--only <regex>] [--line <n>] [--keep] [--keep-up] [--json <out.json>]
Verifies hot-patch parity against full Unity compilation across tools/difftest-cases.mjs.`,

  bench: `Usage: node tools/unitylab.mjs bench [--game <project>] [--n 5] [--only hot,play,...] [--asm <asmdef>] [--tag <label>]
Benchmarks median/p90 latency of common AI operations and writes JSON into state/bench/.`,

  playcheck: `Usage: node tools/unitylab.mjs playcheck [--game <project>] [--scene <path>] [--seconds 15] [--raw]
Verifies that fast Play (without domain reload) matches domain-reloaded Play on GameObjects, Console errors, and statics.`,

  publish: `Usage: node tools/unitylab.mjs publish [--no-pack]
Publishes unity-package/ as a new local release version, updates games on the current channel,
removes older versions from releases/ that a git tag v<version> already holds (rollback / --pin restore them from the tag),
then builds build/UnityLab-<version>.unitypackage for other machines (--no-pack skips that).`,

  rollback: `Usage: node tools/unitylab.mjs rollback [--to <version>]
Retargets the current release channel to the previous (or specified) version.`,

  list: `Usage: node tools/unitylab.mjs list
Lists local published release versions and highlights the active current version.`,

  meta: `Usage: node tools/unitylab.mjs meta
Generates any missing .meta files inside unity-package/.`,

  pack: `Usage: node tools/unitylab.mjs pack [--dev | --version <ver>] [--out <file.unitypackage>] [--slim] [--zero-node]
Builds a distributable .unitypackage archive in build/.
Options:
  --zero-node         Pack standalone native Rust tools/unitylab.exe + HotPatch only (~2 MB total, no Node.js runtime or .mjs files)
  --slim, --no-tools  Omit embedded Tools/ from the .unitypackage (~1.2 MB) and emit a separate UnityLab-<ver>-tools.tar.gz beside it`,

  survey: `Usage: node tools/unitylab.mjs survey --game <testCopy> [--n 100] [--seed 1] [--dirs Assets] [--no-diff] [--json <out.json>]
Measures real-world hot-reload rate across sampled edits on a disposable test copy.`,

  hrcompare: `Usage: node tools/unitylab.mjs hrcompare --game <testCopyWithHR> --plan <plan.json> [--ref <survey.json>] [--json <out.json>]
Replays a survey edit plan against Hot Reload for Unity for side-by-side comparison.`,

  replay: `Usage: node tools/unitylab.mjs replay --game <testCopy> --repo <gitRepo> [--n 50] [--onto-head] [--json <out.json>]
Replays historical git commits on a test copy to measure hot-reload coverage.`,

  stress: `Usage: node tools/unitylab.mjs stress --game <testCopy> [--patches 100] [--reloads 20] [--keep-up]
Runs sustained hot-patch + domain-reload stress tests and tracks Unity memory usage.`,

  queue: `Usage: node tools/unitylab.mjs queue [--game <project>] [--raw]   (alias: who)
Shows the current shared-Editor turn holder, FIFO waiting queue, and whether Unity itself is busy (importing, compiling, modal dialog).`,

  who: `Usage: node tools/unitylab.mjs who [--game <project>] [--raw]   (alias of: queue)
Shows the current shared-Editor turn holder, FIFO waiting queue, and whether Unity itself is busy.`,

  release: `Usage: node tools/unitylab.mjs release [--stale | --force] [--game <project>] [--raw]
Releases orphaned / stale shared-Editor turn leases and dead queue tickets (pass --force to break a live holder lease).`,

  serve: `Usage: node tools/unitylab.mjs serve [--game <project>] [--idle <minutes>] [--status | --stop [--all]] [--raw]
Manages the per-project background CLI daemon over Named Pipe (auto-started on the first command; bypass with --no-serve).`,

  hit: `Usage: node tools/unitylab.mjs hit [<path|#id|[x,y]>] [--physics] [--origin '[x,y,z]' --dir '[dx,dy,dz]' | --radius <r>] [--maxDist <d>] [--layerMask <mask>] [--is2D] [--whyNoCollision '["pathA","pathB"]'] [--game <project>] [--raw]
Inspects the full EventSystem / UI Toolkit raycast stack (plus optional Physics/Physics2D raycasts), runs 3D/2D spatial Raycast/Overlap queries, or diagnoses why two objects do not collide (--whyNoCollision).`,

  probe: `Usage: node tools/unitylab.mjs probe [--include status,tree,get,ui,check,spy,logs] [--scene <s> | --prefab <p> | --asset <a>] [--root <path>] [--path <goPath>] [--component <Type>] [--live] [--depth 4] [--maxNodes 200] [--game <project>] [--raw]
Single-roundtrip Editor snapshot combining status, hierarchy tree, UI snapshot, component properties, event spy, recent Console logs, and reference check in one /batch request.`,

  settings: `Usage: node tools/unitylab.mjs settings [<section>] [--render|--quality|--graphics|--time|--player '<json>'] [--game <project>] [--raw]
Reads or modifies Unity ProjectSettings (tags, layers, sortingLayers, physics, physics2d, buildScenes, render, quality, graphics, time, player).`,

  spy: `Usage: node tools/unitylab.mjs spy <goPath> [--component <Type>] [--scene <s> | --prefab <p>] [--game <project>] [--raw]
Inspects UnityEvent persistent & runtime listeners and active C# event/delegate subscribers on a GameObject component.`,

  editor: `Usage: node tools/unitylab.mjs editor <undo|redo|select|ping|frame|saveAll|reloadScene> [<goPath|Assets/...>] [--path <goPath>] [--asset <Assets/...>] [--scene <s>] [--force] [--game <project>] [--raw]
Controls Unity Editor Undo/Redo, selection, Project/Hierarchy ping, SceneView framing, saving open scenes & assets (saveAll), and reloading open scenes from disk (reloadScene).`,

  code: `Usage: node tools/unitylab.mjs code <sym|xref|map|impact|audit> [<symbol>|<file.cs[:line]>] [--file <path>] [--line <n>] [--assembly <name>] [--kind <mono|so|burst|editor|bug|perf>] [--max <n>] [--game <project>] [--raw]
Fast Roslyn semantic code intelligence (~5-15 ms) powered by the warm HotPatch daemon:
  sym     Go-to-definition, signature, XML doc, base/derived types, overrides & Burst flags
  xref    Exact semantic Find All References (C# read/write/call + SendMessage + Unity YAML users)
  map     Unity semantic map (MonoBehaviour lifecycle, serialized fields, ExecutionOrder, InitHooks, Burst jobs)
  impact  Pre-edit refactor & hot-patch risk oracle (predicts hot_body_edit vs full_compile_required)
  audit   On-demand Microsoft.Unity.Analyzers (36 bug/perf rules) + Burst blittability + FastPlay static checks`,

  spatial: `Usage: node tools/unitylab.mjs spatial <frustum|navmesh|lighting|render|vram|all> [--camera <name>] [--from <path|xyz>] [--to <path|xyz>] [--point <path|xyz>] [--max <n>] [--game <project>] [--raw]
3D/2D spatial & rendering audit: camera frustum/LOS, NavMesh & agents, Lighting, URP/CameraStack/Volumes, and VRAM asset footprint.`,

  verify: `Usage: node tools/unitylab.mjs verify <sanity|leaks|preflight|fuzz|ui_sweep|recorder> [--target <android|ios|windows|webgl>] [--seed <n>] [--steps <n>] [--game <project>] [--raw]
Comprehensive verification suite:
  sanity     One-shot scene health (broken refs, cameras, EventSystem, NaN transforms, shaders, Console errors)
  leaks      Runtime leaked Texture/Material/Mesh census + zombie C# event/delegate listeners
  preflight  Real PlayerBuildInterface.CompilePlayerScripts check (no UNITY_EDITOR!) + Build Settings audit
  fuzz       Deterministic seeded Play UI/input monkey fuzzer with FlightRecorder crash capture
  ui_sweep   Multi-resolution UI layout & safe-area sweep with labeled contact sheet PNG`,

  recorder: `Usage: node tools/unitylab.mjs recorder [--frames <n>] [--crash] [--clear] [--game <project>] [--raw]
Reads the always-on 180-frame Play Flight Recorder ring buffer (frame timing, GC alloc, synthetic inputs, logs, and auto-captured crash snapshot).`,
};

export const COMMAND_ALIASES = {
  screenshot: 'shot', snap: 'shot', capture: 'shot', playshot: 'shot', shotscene: 'shot',
  start: 'up', open: 'up', launch: 'up',
  quit: 'down', close: 'down', exit: 'down',
  console: 'logs', log: 'logs',
  hierarchy: 'tree', scene: 'tree', find: 'tree',
  inspect: 'get', read: 'get', props: 'get',
  run: 'eval', exec: 'eval', cs: 'eval', csharp: 'eval',
  steps: 'scenario',
  build: 'compile', hotpatch: 'compile', patch: 'compile',
  click: 'input', tap: 'input', drag: 'input', swipe: 'input', scroll: 'input', key: 'input',
  pause: 'time', resume: 'time', step: 'time', timescale: 'time',
  tests: 'test',
};

function editDistance(a, b) {
  const m = a.length, n = b.length;
  const dp = Array.from({ length: m + 1 }, (_, i) => i);
  for (let j = 1; j <= n; j++) {
    let prev = dp[0];
    dp[0] = j;
    for (let i = 1; i <= m; i++) {
      const tmp = dp[i];
      dp[i] = a[i - 1] === b[j - 1] ? prev : 1 + Math.min(prev, dp[i], dp[i - 1]);
      prev = tmp;
    }
  }
  return dp[m];
}

export function suggestCommand(raw, validNames) {
  if (!raw) return null;
  const q = String(raw).toLowerCase();
  if (COMMAND_ALIASES[q]) return COMMAND_ALIASES[q];
  const pref = validNames.filter((c) => c.startsWith(q) || q.startsWith(c));
  if (pref.length === 1) return pref[0];
  let best = null, bestDist = Infinity;
  for (const name of validNames) {
    const d = editDistance(q, name.toLowerCase());
    if (d < bestDist) { bestDist = d; best = name; }
  }
  const maxAllowed = q.length <= 3 ? 1 : q.length <= 6 ? 2 : 3;
  return bestDist <= maxAllowed ? best : null;
}

export function unknownCommandMessage(bad, validNames) {
  const s = suggestCommand(bad, validNames);
  return `✘ unknown command "${bad}"${s ? ` — did you mean "${s}"?` : ''}\n  Run "node tools/unitylab.mjs help" to list commands, or "node tools/unitylab.mjs help <command>" for options.`;
}
