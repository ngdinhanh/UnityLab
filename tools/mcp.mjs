#!/usr/bin/env node
// mcp.mjs — stdio MCP server for AI agents (Claude Code, Codex, Gemini, Cursor) to control Unity Editor.
// Register with Claude Code: claude mcp add --scope user unity -- node <path-to-UnityLab>/tools/mcp.mjs
// Target resolution: explicit `project` arg -> UNITY_PROJECT env -> cwd -> single open Unity Editor.
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import readline from 'node:readline';
import {
  ROOT, readJson, call, status, hasCap, isBridgeKnownAlive, isBridgePidAlive, resolveProject, lastResolvedProject, workingProject, installDir, compileSummary, evaluate, watchValues, watchSummary, traceMethod, traceSummary, unityUp, unityDown, unityRunning, runTests, testSummary, hotWarm,
  runCmd, scenario, scenarioSummary, editSummary, editWithAutoCompile, compileChecked, setSummary, checkRefs, checkSummary, unityPids, input, inputSummary, timeControl, timeSummary, demangle, readableStack, autoApply, stopAutoApply,
  uiSnapshot, uiSummary, hitTest, hitSummary, takeShot, shotSummary, probeProject, profile, profileSummary, sharedQueueStatus, sharedRelease, emptyLogsNote, reloadAssets, reloadSummary, norm, codeIntel, codeIntelSummary, spatialAudit, verifySuite, sleep,
} from './client.mjs';
import { reqStore, reserveStdout } from './reqctx.mjs';
import { describeError, errorNextLines } from './errcodes.mjs';
import { listDialogs, pressDialog, dialogText } from './dialogs.mjs';
import { sessionFor, noLabError, withSession, watchSession, stopSessionWatchers, dropLabLeases, labReport, listProcesses, listOrphanManagedImportWorkers } from './lab.mjs';
import { logToolError } from './errlog.mjs';
import { logUsage } from './usage.mjs';
import { enableRefWatchers, stopRefWatchers } from './refcheck.mjs';
import { enableFsJournal, stopFsJournals } from './fs-journal.mjs';
import { debugSwallow } from './debug-log.mjs';

// stdout chỉ dành cho JSON-RPC: mọi console.log / info / debug (kể cả code chạy ngoài một lời gọi tool, như làm nóng lúc khởi động) sang stderr
reserveStdout();
enableRefWatchers(true);
enableFsJournal(true);

const fatalExit = (kind, detail) => {
  try { logToolError(kind, {}, detail); } catch (e) { debugSwallow('mcp.fatal.logToolError', e); }
  try { process.stderr.write(`[unitylab] ${kind}: ${detail}\n`); } catch (e) { debugSwallow('mcp.fatal.stderr', e); }
  try { stopAutoApply(); } catch (e) { debugSwallow('mcp.fatal.stopAutoApply', e); }
  try { enableFsJournal(false); } catch (e) { debugSwallow('mcp.fatal.disableFsJournal', e); }
  try { stopFsJournals(); } catch (e) { debugSwallow('mcp.fatal.stopFsJournals', e); }
  try { enableRefWatchers(false); } catch (e) { debugSwallow('mcp.fatal.disableRefWatchers', e); }
  try { stopRefWatchers(); } catch (e) { debugSwallow('mcp.fatal.stopRefWatchers', e); }
  try { stopSessionWatchers(); } catch (e) { debugSwallow('mcp.fatal.stopSessionWatchers', e); }
  try { dropLabLeases(); } catch (e) { debugSwallow('mcp.fatal.dropLabLeases', e); }
  process.exit(1);
};
process.on('uncaughtException', (err) => fatalExit('uncaughtException', err?.stack || err?.message || String(err)));
process.on('unhandledRejection', (reason) => fatalExit('unhandledRejection', reason instanceof Error ? (reason.stack || reason.message) : String(reason)));

const VERSION = readJson(path.join(ROOT, 'unity-package', 'package.json'), {}).version ||
  (fs.existsSync(path.join(ROOT, 'version.txt')) ? fs.readFileSync(path.join(ROOT, 'version.txt'), 'utf8').trim() : '0');

// Schema mảnh gọn (~16 KB toàn bộ tools/list thay vì ~55 KB): tài liệu chi tiết nằm ở MCP Resources (unity://help/*).
const project = { type: 'string' };
const sharedTurnProps = {
  session: { type: 'string' },
  noWait: { type: 'boolean' },
};
const whereScenePrefab = {
  scene: { type: 'string' },
  prefab: { type: 'string' },
};
const whereAll = {
  ...whereScenePrefab,
  asset: { type: 'string' },
};
const pathProp = { type: 'string' };
const compProp = { type: 'string' };
const pointSchema = {
  anyOf: [
    { type: 'string' },
    { type: 'array', items: { type: 'number' } },
    { type: 'object', additionalProperties: true },
  ],
};
const spatialRefSchema = {
  anyOf: [
    { type: 'string' },
    { type: 'array', items: { type: 'number' } },
  ],
};
const layerIdSchema = {
  anyOf: [
    { type: 'number' },
    { type: 'string' },
  ],
};
const fieldsParam = {
  type: 'array',
  items: { type: 'string' },
  description: 'Optional RQL field filter keeping only selected fields on returned items.',
};

function pickObjectFields(item, wanted) {
  if (!item || typeof item !== 'object' || Array.isArray(item)) return item;
  const out = {};
  for (const key of wanted) {
    if (Object.prototype.hasOwnProperty.call(item, key)) out[key] = item[key];
  }
  return out;
}

const RQL_COLLECTION_KEYS = ['items', 'visible', 'culled', 'renderers', 'textures', 'meshes', 'materials', 'shaders', 'lights', 'volumes', 'features', 'corners', 'entries'];
function applyRqlFields(obj, fields) {
  if (!obj || typeof obj !== 'object' || !Array.isArray(fields) || !fields.length) return obj;
  const wanted = fields.map((f) => String(f || '').trim()).filter(Boolean);
  if (!wanted.length) return obj;
  const wantedSet = new Set(wanted);
  const out = {};
  for (const metaKey of ['ok', 'mode', 'screen', 'count', 'playing', 'ms', 'totalMs']) {
    if (Object.prototype.hasOwnProperty.call(obj, metaKey)) out[metaKey] = obj[metaKey];
  }
  for (const key of wanted) {
    if (Object.prototype.hasOwnProperty.call(obj, key)) out[key] = obj[key];
  }
  for (const colKey of RQL_COLLECTION_KEYS) {
    if (!Array.isArray(obj[colKey])) continue;
    const mapped = obj[colKey].map((el) => pickObjectFields(el, wantedSet));
    out[colKey] = mapped;
  }
  if (!wantedSet.has('text')) delete out.text;
  return out;
}

const TOOLS = [
  {
    name: 'unity_overview',
    description: 'Compact project map (~3 KB, no Unity needed): Unity version, render pipeline, Input System, packages, build scenes, assemblies, main scripts, tests, live Editor state.',
    inputSchema: { type: 'object', properties: { project, full: { type: 'boolean' } } },
    run: async (p, a) => {
      const { projectOverview } = await import('./overview.mjs');
      const st = await status(p, 1500).catch((e) => { debugSwallow('mcp.overview.status', e); return null; });
      return { ok: true, text: projectOverview(p, { full: !!a.full, editorStatus: st }) };
    },
  },
  {
    name: 'unity_status',
    description: 'Live Editor state: Unity/bridge version, compiling/updating/Play/paused flags, activeScene, compile errors, capabilities.',
    inputSchema: { type: 'object', properties: { project } },
    run: async (p) => call(p, 'status', { timeoutMs: 10000 }),
  },
  {
    name: 'unity_probe',
    description: 'Multi-view read-only state bundle in ONE batched call: combine status, tree, get, ui, check, spy, and logs.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereAll, path: pathProp, component: compProp, root: { type: 'string' },
        include: { type: 'array', items: { type: 'string', enum: ['status', 'tree', 'get', 'ui', 'check', 'spy', 'logs'] }, description: 'Default: ["status","tree","ui","logs"] (plus "get" if path given).' },
        live: { type: 'boolean', description: 'With "get": include live runtime properties.' },
        depth: { type: 'number' }, maxNodes: { type: 'number' },
      },
    },
    run: async (p, a) => probeProject(p, strip(a)),
  },
  {
    name: 'unity_compile',
    description: 'Compile changed C# (hot reload ~0.1-0.3 s — works live during Play without stopping Play or losing game state; or background full compile + Unity analyzers). Note: unity_scenario & unity_test auto-compile, so skip calling this right before them. Details: resource unity://help/hot-reload.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        timeoutSec: { type: 'number' },
        hot: { type: 'boolean', description: 'Hot reload first (default true).' },
        wait: { type: 'boolean', description: 'Wait for full compile here (default false: background).' },
        restartPlay: { type: 'boolean', description: 'Restart Play if full compile or Awake/Start changed.' },
        reenable: { type: 'boolean', description: 'Re-toggle components when OnEnable/OnDisable changed (default true).' },
        forceHot: { type: 'boolean' },
        burstFallback: { type: 'boolean', description: 'Opt-in: bypass Burst native compilation and run hot-patched managed job code until next full compile.' },
        strict: { type: 'boolean', description: 'Fail on [bug] Unity analyzer warnings.' },
        analyze: { type: 'string', enum: ['bug', 'perf', 'none'] },
      },
    },
    run: async (p, a) => compileChecked(p, {
      timeoutMs: (a.timeoutSec || 300) * 1000, hot: a.hot !== false, force: !!a.forceHot, burstFallback: !!a.burstFallback, wait: !!a.wait, restartPlay: !!a.restartPlay, reenable: a.reenable !== false,
      strict: !!a.strict, analyze: a.analyze,
    }),
  },
  {
    name: 'unity_scenario',
    description: 'Run multi-step Play/edit/verify flows in ONE call (auto-compiles changed .cs first; keeps Play open on failure for from: N resume). Supports play, stop, wait (frames/seconds/until/exists/gone/text/scene/log/settled), assert, snapshot, diff, saveAs/$var, eval, tap/drag/swipe/pinch/type/key/inputaction, hit, ui, shot (ref/golden/annotate/mode), watch, trace, profile, time, tree/get/set/edit/check, write/replace, test. Full spec: resource unity://help/scenario.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        steps: { type: 'array', description: 'Ordered step strings or single-key objects.', items: { anyOf: [{ type: 'string' }, { type: 'object', additionalProperties: true }] } },
        from: { type: 'number', description: '1-based step to resume on live Play session.' },
        keepPlaying: { type: 'boolean' },
        keepOnFail: { type: 'boolean', description: 'Keep Play open on failure (default true).' },
        keepMinutes: { type: 'number', description: 'Idle auto-exit minutes when kept open (default 10).' },
        stopOnFail: { type: 'boolean' },
        stopOnError: { type: 'boolean' },
        autoShot: { type: 'boolean', description: 'Auto-capture final Play frame when no shot step (default true).' },
        logs: { type: 'string', description: '"error" (default), "error,warning", or "none".' },
        strict: { type: 'boolean' },
        analyze: { type: 'string', enum: ['bug', 'perf', 'none'] },
        restartPlay: { type: 'boolean' },
        reenable: { type: 'boolean' },
        keepRunning: { type: 'boolean' },
      },
      required: ['steps'],
    },
    run: async (p, a) => scenario(p, a.steps, {
      from: a.from, keepPlaying: !!a.keepPlaying,
      keepOnFail: a.keepOnFail !== false, keepMinutes: a.keepMinutes, stopOnFail: !!a.stopOnFail,
      stopOnError: a.stopOnError !== false, autoShot: a.autoShot !== false, logs: a.logs ?? 'error',
      strict: !!a.strict, analyze: a.analyze, restartPlay: a.restartPlay, reenable: a.reenable !== false, keepRunning: a.keepRunning !== false,
    }),
  },
  {
    name: 'unity_shot',
    description: 'Capture screenshot in Play or Edit mode: game, camera, sceneview, focus (3D/2D object with multi-angle), or prefab (3D/2D/UI). Supports annotate: true (Set-of-Mark #id), ref/golden image diff, and custom camera pos/lookAt/dist/bg.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereScenePrefab, path: pathProp,
        mode: { type: 'string', enum: ['game', 'camera', 'sceneview', 'focus', 'prefab'] },
        camera: { type: 'string', description: 'Camera name/path for mode "camera".' },
        angles: { type: 'array', items: { type: 'string', enum: ['iso', 'front', 'back', 'left', 'right', 'side', 'top'] }, description: 'Camera angle(s) for focus / prefab.' },
        pos: { type: 'array', items: { type: 'number' }, description: '[x,y,z] camera position for sceneview.' },
        lookAt: { type: 'array', items: { type: 'number' }, description: '[x,y,z] look-at point for sceneview.' },
        dist: { type: 'number' },
        bg: { type: 'array', items: { type: 'number' }, description: '[r,g,b,a] background color (0..1).' },
        debug: { type: 'string', enum: ['colliders', 'bounds'], description: 'Optional debug wireframe overlay ("colliders" or "bounds").' },
        w: { type: 'number' }, h: { type: 'number' }, maxDim: { type: 'number', description: 'Downscale largest side to maxDim px (reduces vision tokens).' },
        format: { type: 'string', enum: ['png', 'jpg'], description: 'Image format ("png" default; "jpg" 5-15x smaller for quick inspection).' },
        quality: { type: 'number', description: 'JPEG quality 1-100 (default 85).' },
        contactSheet: { type: 'boolean', description: 'Stitch multi-angle focus/prefab captures into 1 labeled contact sheet PNG.' },
        strip: { type: 'object', additionalProperties: true, description: 'Multi-frame filmstrip in Play: { frames?: 4, interval?: 10, cols?: 2, tileW?: 480 } -> 1 labeled PNG.' },
        out: { type: 'string' },
        render: { type: 'boolean' },
        annotate: { type: 'boolean', description: 'Overlay Set-of-Mark colored boxes and #id tags from unity_ui.' },
        onlyInteractive: { type: 'boolean', description: 'With annotate: skip non-interactive text labels.' },
        ref: { type: 'string', description: 'Compare clean capture against external design PNG (outputs diff + overlay).' },
        region: { type: 'array', items: { type: 'number' }, description: '[x,y,w,h] crop region for ref compare.' },
        fit: { type: 'string', enum: ['stretch', 'contain'] },
        overlay: { type: 'boolean' },
        golden: { type: 'string', description: 'Compare against (or create) a golden PNG.' },
        update: { type: 'boolean' },
        tolerance: { type: 'number' }, threshold: { type: 'number' },
      },
    },
    run: async (p, a) => {
      const { ref, region, fit, overlay, golden, update, tolerance, threshold, ...shotArgs } = strip(a);
      const needsPng = ref !== undefined || !!golden;
      if (needsPng && typeof shotArgs.format === 'string' && /^jpe?g$/i.test(shotArgs.format.trim())) {
        shotArgs.format = 'png';
      }
      const r = await takeShot(p, shotArgs);
      if (r.ok === false) return r;
      const cleanShot = r.rawShot || r.shot;
      const lines = shotSummary(r);
      if (needsPng && cleanShot && !/\.png$/i.test(cleanShot)) {
        return { ...r, ok: false, error: 'ref/golden comparison requires a .png output file', text: lines.join('\n') };
      }
      if (ref !== undefined && cleanShot) {
        const { compareRefPng, diffSummary } = await import('./imagediff.mjs');
        const diffOut = cleanShot.replace(/\.png$/i, '.diff.png');
        const overlayOut = overlay === false ? undefined : cleanShot.replace(/\.png$/i, '.overlay.png');
        const d = compareRefPng(cleanShot, ref, { region, fit: fit || 'stretch', tolerance: tolerance ?? 8, threshold: threshold ?? 0.002, diffOut, overlayOut });
        lines.push(`compared with ${ref}: ${diffSummary(d)}`);
        return { ...r, ok: !!d.ok, ...(d.ok ? {} : { error: d.error || 'differs from reference: ' + diffSummary(d) }), diff: d.diff, overlay: d.overlay, text: lines.join('\n') };
      }
      if (golden && cleanShot) {
        const gPath = norm(golden);
        if (update || !fs.existsSync(gPath)) {
          fs.mkdirSync(path.dirname(gPath), { recursive: true });
          fs.copyFileSync(cleanShot, gPath);
          lines.push(`saved as golden: ${gPath}`);
          return { ...r, savedGolden: gPath, text: lines.join('\n') };
        }
        const { comparePng, diffSummary } = await import('./imagediff.mjs');
        const d = comparePng(cleanShot, gPath, { tolerance: tolerance ?? 8, threshold: threshold ?? 0.002, diffOut: cleanShot.replace(/\.png$/i, '.diff.png') });
        lines.push(`compared with ${gPath}: ${diffSummary(d)}`);
        return { ...r, ok: !!d.ok, ...(d.ok ? {} : { error: 'differs from golden: ' + diffSummary(d) }), diff: d.diff, text: lines.join('\n') };
      }
      return { ...r, text: lines.join('\n') };
    },
  },
  {
    name: 'unity_ui',
    description: 'Semantic UI snapshot (roles, labels, rects [x,y,w,h], #id for tap, covered/offscreen/clipped/hidden flags) with diff vs previous call.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereScenePrefab,
        root: { type: 'string' }, all: { type: 'boolean' }, changes: { type: 'boolean' }, max: { type: 'number' },
        fields: fieldsParam,
      },
    },
    run: async (p, a) => {
      const r = await uiSnapshot(p, strip(a));
      if (r.ok === false) return r;
      if (Array.isArray(a.fields) && a.fields.length) {
        const filtered = applyRqlFields(r, a.fields);
        return { ...filtered, ok: true, text: JSON.stringify(filtered, null, 1) };
      }
      return { ...r, ok: true, text: uiSummary(r, { changes: !!a.changes, ...(a.max ? { max: a.max } : {}) }).join('\n') };
    },
  },
  {
    name: 'unity_hit',
    description: 'Raycast & physics collision debugger: UI EventSystem / UI Toolkit raycast stack + occlusion diagnosis, 3D/2D spatial Raycast/SphereCast/OverlapSphere/OverlapCircle (origin + dir/radius), or whyNoCollision: [pathA, pathB].',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereScenePrefab,
        at: pointSchema,
        physics: { type: 'boolean', description: 'With at: also run 3D Physics.RaycastAll & Physics2D.GetRayIntersectionAll.' },
        origin: { type: 'array', items: { type: 'number' }, description: 'World-space [x,y,z] (or [x,y] for 2D) spatial query origin.' },
        dir: { type: 'array', items: { type: 'number' }, description: 'Direction vector [dx,dy(,dz)] for Raycast/SphereCast/CircleCast.' },
        radius: { type: 'number', description: 'Radius for OverlapSphere/OverlapCircle (or SphereCast/CircleCast when dir is also set).' },
        maxDist: { type: 'number', description: 'Max ray/cast distance (default 1000).' },
        layerMask: { anyOf: [{ type: 'number' }, { type: 'string' }, { type: 'array', items: { type: 'string' } }], description: 'Bitmask or layer name(s) e.g. "Default,Enemy".' },
        is2D: { type: 'boolean', description: 'Force 2D Physics2D query (defaults to true when origin has 2 elements).' },
        triggers: { type: 'boolean', description: 'Include trigger colliders (default true).' },
        whyNoCollision: { type: 'array', items: { type: 'string' }, description: '[pathA, pathB] — diagnose why two GameObjects do not collide or trigger.' },
      },
    },
    run: async (p, a) => {
      const r = await hitTest(p, strip(a));
      return r.ok === false ? r : { ...r, text: hitSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_input',
    description: 'Simulate Play input (Legacy EventSystem, UI Toolkit & Unity 6 New Input System): tap, drag, swipe, pinch, scroll, down/move/up, type (InputField/TMP/UIToolkit), key, axis, safearea, inputaction ("Map/Action" with value), gamepad, unfake.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        action: { type: 'string', enum: ['tap', 'drag', 'swipe', 'pinch', 'scroll', 'down', 'move', 'up', 'type', 'key', 'axis', 'safearea', 'inputaction', 'gamepad', 'unfake', 'pause', 'resume', 'step', 'timescale', 'fixed'] },
        leftStick: { type: 'array', items: { type: 'number' } },
        rightStick: { type: 'array', items: { type: 'number' } },
        leftTrigger: { type: 'number' },
        rightTrigger: { type: 'number' },
        at: pointSchema, from: pointSchema, to: pointSchema,
        button: { type: 'string', description: 'Mouse button (left/right/middle) or gamepad button (south/east/west/north/start/select/leftShoulder/rightShoulder/leftStickPress/rightStickPress/dpadUp/dpadDown/dpadLeft/dpadRight).' },
        delta: { type: 'array', items: { type: 'number' } },
        fromDistance: { type: 'number' }, toDistance: { type: 'number' },
        text: { type: 'string', description: 'Text for action "type".' },
        clear: { type: 'boolean' }, submit: { type: 'boolean' },
        name: { type: 'string', description: 'Action name for "inputaction" (e.g. "Player/Jump").' },
        key: { type: 'string' }, mode: { type: 'string', enum: ['press', 'down', 'up'] },
        axis: { type: 'string' }, value: { anyOf: [{ type: 'number' }, { type: 'boolean' }, { type: 'array', items: { type: 'number' } }, { type: 'object', additionalProperties: true }, { type: 'null' }], description: 'Axis scalar, null (clear), or InputAction value (number, bool, [x,y], or {x,y}).' },
        rect: { anyOf: [{ type: 'array', items: { type: 'number' } }, { type: 'null' }] },
        frames: { type: 'number' }, hold: { type: 'number' },
        fps: { type: 'number' }, seed: { type: 'number' }, held: { type: 'boolean' }, scale: { type: 'number' },
      },
      required: ['action'],
    },
    run: async (p, a) => {
      const { action, frames, scale, ...rest } = strip(a);
      if (action === 'pause' || action === 'resume') return { kind: 'time', ...(await timeControl(p, { pause: action === 'pause' })) };
      if (action === 'step') return { kind: 'time', ...(await timeControl(p, { step: frames || 1 })) };
      if (action === 'timescale') return { kind: 'time', ...(await timeControl(p, { scale: scale ?? 1 })) };
      if (action === 'fixed') return { kind: 'time', ...(await timeControl(p, { fixed: rest.fps ?? 60, ...(rest.seed !== undefined ? { seed: rest.seed } : {}), ...(rest.held !== undefined ? { hold: !!rest.held } : {}) })) };
      return input(p, { action, frames, ...rest });
    },
  },
  {
    name: 'unity_time',
    description: 'Deterministic Play time control: pause/resume, step/advance exact frames, timeScale, fixed capture FPS, RNG seed, and hold mode.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        pause: { type: 'boolean' }, step: { type: 'number' }, advance: { type: 'number' },
        scale: { type: 'number' }, fixed: { type: 'number', description: 'Fixed FPS (0 = real time).' },
        seed: { type: 'number' }, hold: { type: 'boolean' },
      },
    },
    run: async (p, a) => ({ kind: 'time', ...(await timeControl(p, strip(a))) }),
  },
  {
    name: 'unity_eval',
    description: 'Run C# snippet in Editor/Play (~0.1 s, full access incl. private, preloaded UnityEngine/UnityEditor/Linq). Runs for real.',
    inputSchema: { type: 'object', properties: { project, code: { type: 'string' } }, required: ['code'] },
    run: async (p, a) => evaluate(p, a.code),
  },
  {
    name: 'unity_watch',
    description: 'Sample C# expressions per-frame during Play (returns only changed frames + min/max/stats; supports until conditional breakpoint + pause).',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        exprs: { type: 'array', items: { type: 'string' } },
        frames: { type: 'number' }, seconds: { type: 'number' }, every: { type: 'number' },
        until: { type: 'string' }, pause: { type: 'boolean' },
      },
    },
    run: async (p, a) => watchValues(p, { exprs: a.exprs || [], frames: a.frames, seconds: a.seconds, every: a.every || 1, until: a.until, pause: !!a.pause }),
  },
  {
    name: 'unity_trace',
    description: 'Temporary hot-reload method logpoint (records args, expr, return, exceptions, p50/p95 timing without editing files; auto-restores original code).',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        method: { type: 'string', description: '"Ns.Type.Method" or "Type.Method(int, string)".' },
        frames: { type: 'number' }, seconds: { type: 'number' }, calls: { type: 'number' },
        args: { type: 'boolean' }, expr: { type: 'string' }, max: { type: 'number' },
      },
      required: ['method'],
    },
    run: async (p, a) => traceMethod(p, { method: a.method, frames: a.frames, seconds: a.seconds, calls: a.calls, args: a.args !== false, expr: a.expr, max: a.max || 50 }),
  },
  {
    name: 'unity_tree',
    description: 'Hierarchy tree of scene/prefab/folder (name, components, inactive, @prefab). Supports find ("text", "t:Type", "tag:X", "layer:X", "missing", "inactive").',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereAll,
        root: { type: 'string' }, depth: { type: 'number' }, find: { type: 'string' },
        components: { type: 'boolean' }, maxNodes: { type: 'number' },
      },
    },
    run: async (p, a) => call(p, 'tree', { body: strip(a), timeoutMs: 610000 }),
  },
  {
    name: 'unity_get',
    description: 'Read Inspector serialized properties, live runtime state (live: true during Play), or asset/importer diagnostics (import: true, AnimatorController, AnimationClip, Texture2D, Mesh, AudioClip).',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereAll, path: pathProp, component: compProp,
        props: { type: 'array', items: { type: 'string' } },
        live: { type: 'boolean', description: 'Include live runtime state (Rigidbody velocity, Animator active state/params, NavMeshAgent, private runtime fields).' },
        overrides: { type: 'boolean', description: 'Inspect Prefab Instance / Prefab Variant property overrides, added/removed components, and added GameObjects.' },
        import: { type: 'boolean', description: 'With asset: read TextureImporter / ModelImporter / AudioImporter settings.' },
        arrayOffset: { type: 'number' }, arrayLimit: { type: 'number' }, maxLines: { type: 'number' },
      },
    },
    run: async (p, a) => call(p, 'get', { body: strip(a), timeoutMs: 610000 }),
  },
  {
    name: 'unity_set',
    description: 'Set serialized properties via Unity API and save scene/prefab/asset (never hand-edit YAML). Supports strict broken-ref rollback.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereAll, path: pathProp, component: compProp,
        values: { type: 'object', additionalProperties: true }, save: { type: 'boolean' }, strict: { type: 'boolean' },
      },
      required: ['values'],
    },
    run: async (p, a) => call(p, 'set', { body: strip(a), timeoutMs: 610000 }),
  },
  {
    name: 'unity_edit',
    description: 'Atomic multi-op scene/prefab/asset authoring (create, instantiate, delete, move, duplicate, add, remove, set, bulkSet, anchor, listen, unlisten, unpack, savePrefab, applyOverrides, revertOverrides, reorderComponent, copyComponent, createAsset, setImport, moveAsset, renameAsset, copyAsset, deleteAsset, editAnimator, editClip, sliceSprite, editSpriteAtlas, createPrefabVariant, editTilemap; rolls back all on error). Full ops: resource unity://help/edit.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereScenePrefab,
        newScene: { anyOf: [{ type: 'boolean' }, { type: 'string', enum: ['default', 'empty'] }] },
        buildSettings: { anyOf: [{ type: 'boolean' }, { type: 'string', enum: ['add', 'first', 'only'] }] },
        ops: { type: 'array', items: { type: 'object', additionalProperties: true } },
        save: { type: 'boolean' }, strict: { type: 'boolean' },
      },
    },
    run: async (p, a) => editWithAutoCompile(p, strip(a)),
  },
  {
    name: 'unity_settings',
    description: 'Read or edit Unity ProjectSettings: tags, layers, sortingLayers, physics/physics2d collision matrix, buildScenes, render, quality, graphics, time, and player settings.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        section: { type: 'string', enum: ['all', 'tags', 'layers', 'sortingLayers', 'physics', 'physics2d', 'buildScenes', 'render', 'quality', 'graphics', 'time', 'player'] },
        addTag: { type: 'string' }, removeTag: { type: 'string' },
        setLayer: { type: 'object', properties: { index: { type: 'number' }, name: { type: 'string' } } },
        addSortingLayer: { type: 'string' },
        collision: { type: 'object', properties: { layerA: layerIdSchema, layerB: layerIdSchema, ignore: { type: 'boolean' }, is2D: { type: 'boolean' } } },
        buildScenes: { type: 'array', items: { anyOf: [{ type: 'string' }, { type: 'object', additionalProperties: true }] } },
        render: { type: 'object', additionalProperties: true }, quality: { type: 'object', additionalProperties: true }, graphics: { type: 'object', additionalProperties: true }, time: { type: 'object', additionalProperties: true }, player: { type: 'object', additionalProperties: true },
      },
    },
    run: async (p, a) => call(p, 'settings', { body: strip(a), timeoutMs: 30000 }),
  },
  {
    name: 'unity_spy',
    description: 'Inspect UnityEvent persistent + runtime listeners and active C# event/delegate subscribers on a GameObject component.',
    inputSchema: {
      type: 'object',
      properties: { project, ...whereScenePrefab, path: pathProp, component: compProp },
      required: ['path'],
    },
    run: async (p, a) => call(p, 'spy', { body: strip(a), timeoutMs: 30000 }),
  },
  {
    name: 'unity_editor',
    description: 'Editor viewport, undo & scene actions: undo, redo, select, ping, frame (in SceneView), saveAll, or reloadScene.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        action: { type: 'string', enum: ['undo', 'redo', 'select', 'ping', 'frame', 'saveAll', 'reloadScene'] },
        path: pathProp, asset: { type: 'string' }, scene: { type: 'string' },
        force: { type: 'boolean', description: 'With reloadScene: discard unsaved Editor changes and reload from disk.' },
      },
      required: ['action'],
    },
    run: async (p, a) => call(p, 'editor', { body: strip(a), timeoutMs: 30000 }),
  },
  {
    name: 'unity_check',
    description: 'Read-only wiring audit for broken refs (missing scripts, broken prefabs, dangling GUIDs, invalid UnityEvent listeners) and unassigned fields.',
    inputSchema: {
      type: 'object',
      properties: {
        project, ...whereAll,
        all: { type: 'boolean' }, root: { type: 'string' }, brokenOnly: { type: 'boolean' }, max: { type: 'number' },
      },
    },
    run: async (p, a) => checkRefs(p, strip(a)),
  },
  {
    name: 'unity_logs',
    description: 'Read Unity Console (error, warning, log, exceptions, compile errors). Continue with since = next.',
    inputSchema: {
      type: 'object',
      properties: {
        project, types: { type: 'string' }, since: { type: 'number' },
        limit: { type: 'number' }, filter: { type: 'string' }, stack: { type: 'boolean' }, clear: { type: 'boolean' },
      },
    },
    run: async (p, a) => call(p, 'logs', { body: strip(a), timeoutMs: 30000 }),
  },
  {
    name: 'unity_test',
    description: 'Run Unity Test Framework (EditMode/PlayMode; auto-compiles changed .cs first) or initialize tests with init: true.',
    inputSchema: {
      type: 'object',
      properties: {
        project, init: { type: 'boolean' }, play: { type: 'boolean' }, gameAsmdef: { type: 'string' },
        mode: { type: 'string', enum: ['edit', 'play'] }, filter: { type: 'string' },
        category: { type: 'string' }, assembly: { type: 'string' }, fresh: { type: 'boolean' },
        strict: { type: 'boolean' }, analyze: { type: 'string', enum: ['bug', 'perf', 'none'] }, timeoutSec: { type: 'number' },
      },
    },
    run: async (p, a) => {
      if (a.init) {
        const { initTests, initTestsSummary } = await import('./testinit.mjs');
        const r = await initTests(p, { play: !!(a.play || a.mode === 'play'), gameAsmdef: a.gameAsmdef });
        return { ...r, text: initTestsSummary(r).join('\n') };
      }
      return runTests(p, {
        mode: a.mode || 'edit', filter: a.filter, category: a.category, assembly: a.assembly, fresh: !!a.fresh,
        strict: !!a.strict, analyze: a.analyze, timeoutMs: (a.timeoutSec || 600) * 1000,
      });
    },
  },
  {
    name: 'unity_refs',
    description: 'Offline GUID reference index (no Unity needed): find who uses an asset/script ("users") or what it uses ("uses").',
    inputSchema: {
      type: 'object',
      properties: { project, target: { type: 'string' }, mode: { type: 'string', enum: ['users', 'uses'] }, limit: { type: 'number' } },
      required: ['target'],
    },
    run: async (p, a) => {
      const { refs, refsSummary } = await import('./refs.mjs');
      const r = await refs(p, { target: a.target, mode: a.mode || 'users', limit: a.limit || 100 });
      return { ...r, _summary: refsSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_code',
    description: 'Fast Roslyn semantic C# intelligence (~5-15 ms): symbol definition/hierarchy (sym), C#+YAML Find All References (xref), Unity lifecycle/serialized/Burst map (map), pre-edit hot-patch & refactor oracle (impact), and deep 36-rule + Burst/FastPlay static audit (audit).',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        action: { type: 'string', enum: ['sym', 'xref', 'map', 'impact', 'audit'] },
        symbol: { type: 'string', description: 'Type, Type.Member, Ns.Type.Member, or file.cs:line' },
        file: { type: 'string', description: 'Optional .cs file filter or positional lookup file' },
        line: { type: 'number', description: '1-based line number for positional symbol lookup' },
        column: { type: 'number', description: 'Optional 1-based column number' },
        assembly: { type: 'string', description: 'Optional assembly filter' },
        kind: { type: 'string', description: 'Filter: mono|so|burst|editor|all (map) or bug|perf (audit)' },
        max: { type: 'number' },
      },
      required: ['action'],
    },
    run: async (p, a) => {
      const r = await codeIntel(p, strip(a));
      return r.ok === false ? r : { ...r, _summary: codeIntelSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_spatial',
    description: '3D/2D spatial, NavMesh, lighting, URP render pipeline (CameraStack/RendererFeatures/Volumes), and VRAM asset memory audit.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        mode: { type: 'string', enum: ['frustum', 'navmesh', 'lighting', 'render', 'vram', 'all'] },
        camera: { type: 'string' },
        from: { ...spatialRefSchema, description: 'GameObject path or [x,y,z] for LOS or NavMesh path query' },
        to: { ...spatialRefSchema, description: 'GameObject path or [x,y,z] for LOS or NavMesh path query' },
        point: { ...spatialRefSchema, description: 'GameObject path or [x,y,z] for NavMesh SamplePosition' },
        radius: { type: 'number' },
        max: { type: 'number' },
        includeBuiltin: { type: 'boolean' },
        fields: fieldsParam,
      },
      required: ['mode'],
    },
    run: async (p, a) => {
      const r = await spatialAudit(p, strip(a));
      return (r && r.ok !== false && Array.isArray(a.fields) && a.fields.length) ? applyRqlFields(r, a.fields) : r;
    },
  },
  {
    name: 'unity_verify',
    description: 'Verification suite: scene sanity (sanity), leaked runtime objects & zombie listeners (leaks), real player script compile check without UNITY_EDITOR (preflight), seeded headless UI monkey fuzzer (fuzz), multi-resolution UI layout/safe-area sweep (ui_sweep), and 180-frame Play Flight Recorder timeline/crash dump (recorder).',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        mode: { type: 'string', enum: ['sanity', 'leaks', 'preflight', 'fuzz', 'ui_sweep', 'recorder'] },
        target: { type: 'string', description: 'Build target for preflight: android|ios|windows|macos|linux|webgl' },
        seed: { type: 'number', description: 'Deterministic seed for fuzz (default 1337)' },
        steps: { type: 'number', description: 'Number of fuzz actions (default 30)' },
        stepFrames: { type: 'number', description: 'Frames between fuzz actions (default 3)' },
        resolutions: { type: 'array', items: { type: 'array', items: { type: 'number' } }, description: 'Resolutions [[w,h], ...] for ui_sweep' },
        shots: { type: 'boolean', description: 'Capture contact sheet PNG during ui_sweep (default true)' },
        frames: { type: 'number', description: 'Number of frames to read from Flight Recorder (default 60)' },
        crash: { type: 'boolean', description: 'Read frozen Flight Recorder crash snapshot if captured' },
        clear: { type: 'boolean', description: 'Clear Flight Recorder buffer' },
      },
      required: ['mode'],
    },
    run: async (p, a) => verifySuite(p, strip(a)),
  },
  {
    name: 'unity_reload',
    description: 'Import modified non-script assets (shaders, materials, prefabs, scenes, images, Spine), reload modified open scenes cleanly, and hot-update live Play objects.',
    inputSchema: {
      type: 'object',
      properties: {
        project,
        spine: { type: 'boolean' },
        paths: { type: 'array', items: { type: 'string' } },
        force: { type: 'boolean', description: 'Discard unsaved Editor changes when reloading modified open scenes.' },
      },
    },
    run: async (p, a) => {
      const r = await reloadAssets(p, { spine: !!a.spine, paths: a.paths || [], force: !!a.force });
      return r.ok === false ? r : { ok: true, text: reloadSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_profile',
    description: 'Record N Play frames and return compact frame time (avg/p50/p95/max), GC alloc, draw calls/batches, memory, and top PlayerLoop hotspots.',
    inputSchema: {
      type: 'object',
      properties: { project, frames: { type: 'number' }, markers: { type: 'array', items: { type: 'string' } } },
    },
    run: async (p, a) => {
      const r = await profile(p, { frames: a.frames || 300, ...(a.markers ? { markers: a.markers } : {}) });
      return r.ok === false ? r : { ...r, ok: true, text: profileSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_cmd',
    description: 'Direct bridge POST /cmd (play, stop, playshot, buttons, click, gamesize, shotscene, menu, open, refresh, import, bind, tmp, overlay). Prefer unity_scenario for multi-step flows.',
    inputSchema: {
      type: 'object',
      properties: { project, cmd: { type: 'string' }, args: { type: 'object', additionalProperties: true } },
      required: ['cmd'],
    },
    run: async (p, a) => runCmd(p, a.cmd, a.args || {}),
  },
  {
    name: 'unity_up',
    description: 'Start headless Unity Editor (bridge on, Debug mode) if not already open and wait until ready.',
    inputSchema: { type: 'object', properties: { project } },
    run: async (p) => unityUp(p),
  },
  {
    name: 'unity_down',
    description: 'Stop headless Unity started by unity_up (never closes user GUI Editor).',
    inputSchema: { type: 'object', properties: { project } },
    run: async (p) => unityDown(p),
  },
  {
    name: 'unity_new',
    description: 'Create a new Unity project from a warm template (tests, uGUI, UnityLab, sample scene) and start headless Unity.',
    inputSchema: {
      type: 'object',
      properties: {
        folder: { type: 'string' }, name: { type: 'string' }, unity: { type: 'string' },
        dev: { type: 'boolean' }, up: { type: 'boolean' }, fullPackages: { type: 'boolean' }, keepOpenSpare: { type: 'boolean' },
      },
      required: ['folder'],
    },
    run: async (_p, a) => {
      const { newProject, newSummary } = await import('./newproject.mjs');
      const r = await newProject(a.folder || a.project, {
        name: a.name, unity: a.unity, dev: !!a.dev, up: a.up !== false,
        fullPackages: !!a.fullPackages, keepOpenSpare: typeof a.keepOpenSpare === 'boolean' ? a.keepOpenSpare : undefined,
      });
      return { ...r, text: newSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_playcheck',
    description: 'Verify fast Play (no domain reload) matches fresh Play (with domain reload) by comparing hierarchy, logs, and statics.',
    inputSchema: { type: 'object', properties: { project, scene: { type: 'string' }, seconds: { type: 'number' } } },
    run: async (p, a) => {
      const { playcheck, playcheckSummary } = await import('./playcheck.mjs');
      const r = await playcheck(p, { scene: a.scene, seconds: a.seconds || 15 });
      return { ...r, _summary: playcheckSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_dialog',
    description: 'Inspect or dismiss modal OS dialogs blocking a GUI Unity Editor (ask user before pressing save/discard dialogs).',
    inputSchema: {
      type: 'object',
      properties: { project, action: { type: 'string', enum: ['list', 'press'] }, button: { type: 'string' }, title: { type: 'string' } },
    },
    run: async (p, a) => {
      const pids = unityPids(p);
      if (!pids.length) return { ok: false, error: 'no Unity process has this project open' };
      if (a.action === 'press') return await pressDialog(pids, a.button, { title: a.title });
      return { ok: true, dialogs: await listDialogs(pids, { includeProgress: true }) };
    },
  },
  {
    name: 'unity_worker',
    description: 'Manage read-only parallel headless worker Editors (up, down, list, rm) sharing project Assets with separate Library.',
    inputSchema: {
      type: 'object',
      properties: { project, action: { type: 'string', enum: ['up', 'down', 'list', 'rm'] }, name: { type: 'string' }, import: { type: 'boolean' } },
      required: ['action'],
    },
    run: async (p, a) => {
      const { workerUp, workerDown, workerRemove, workerList, workerSummary, sourceOf } = await import('./worker.mjs');
      const source = sourceOf(p), name = a.name || 'w1';
      let r;
      if (a.action === 'up') r = { source, ...(await workerUp(source, name, { importFresh: !!a.import })) };
      else if (a.action === 'down') r = await workerDown(source, name);
      else if (a.action === 'rm') r = await workerRemove(source, name);
      else r = { source, workers: await workerList(source) };
      return { ...r, _summary: workerSummary(r).join('\n') };
    },
  },
  {
    name: 'unity_lab',
    description: 'Inspect shared git-worktree lab Editor status or managed headless Unity processes ("status" | "ps").',
    inputSchema: { type: 'object', properties: { project, action: { type: 'string', enum: ['status', 'ps'] } } },
    run: async (_p, a) => {
      if (a.action === 'ps') {
        const list = listProcesses();
        const orphans = listOrphanManagedImportWorkers();
        const lines = [
          ...list.map((x) => `PID ${x.pid} · ${x.role} · ${x.project}${x.session ? ' · session ' + x.session : ''} · ${x.mb ?? '?'} MB · since ${x.started}`),
          ...orphans.map((w) => `PID ${w.pid} · ${w.role} (${w.workerName}, parent PID ${w.ppid} ${w.reason === 'parent-pid-reused' ? 'reused' : 'exited'}) · ${w.project} · ${w.mb ?? '?'} MB`),
        ];
        return { text: lines.join('\n') || 'no headless Unity started by UnityLab is running' };
      }
      return { text: (await labReport()).join('\n') };
    },
  },
  {
    name: 'unity_queue',
    description: 'Inspect or release shared single-Editor turn queue & leases ("status" | "release").',
    inputSchema: {
      type: 'object',
      properties: { project, ...sharedTurnProps, action: { type: 'string', enum: ['status', 'release'] }, force: { type: 'boolean' } },
    },
    run: async (p, a) => {
      if (a.action === 'release') {
        const r = await sharedRelease(p, { force: !!a.force });
        const msg = r.releasedLease
          ? `released ${r.releasedLease.reason} lease held by ${r.releasedLease.session} (PID ${r.releasedLease.pid}, ${r.releasedLease.cmd})`
          : 'no stale lease to release';
        return { ...r, text: msg + (r.prunedTickets.length ? ` · cleaned ${r.prunedTickets.length} stale ticket(s)` : '') };
      }
      return sharedQueueStatus(p);
    },
  },
  {
    name: 'unity_tools',
    description: 'List, enable, or disable optional MCP tool groups (time_input, trace_watch, profiler_spatial, editor_ops, multi_session) and view full parameter signatures.',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['list', 'enable', 'disable'], description: 'Default "list".' },
        groups: {
          type: 'array',
          items: { type: 'string', enum: ['time_input', 'trace_watch', 'profiler_spatial', 'editor_ops', 'multi_session'] },
          description: 'Optional tool groups to inspect/enable/disable.',
        },
        group: { type: 'string', enum: ['time_input', 'trace_watch', 'profiler_spatial', 'editor_ops', 'multi_session'], description: 'Single tool group shorthand.' },
      },
    },
    run: async (_p, a, ctx) => handleUnityTools(a, ctx?.sessionState),
  },
];

const TOOL_GROUPS = {
  time_input: ['unity_time'],
  trace_watch: ['unity_watch', 'unity_trace', 'unity_spy', 'unity_check'],
  profiler_spatial: ['unity_profile', 'unity_spatial'],
  editor_ops: ['unity_up', 'unity_dialog', 'unity_settings', 'unity_editor', 'unity_reload', 'unity_cmd', 'unity_playcheck'],
  multi_session: ['unity_worker', 'unity_lab', 'unity_queue'],
};
const TOOL_GROUP_NAMES = Object.keys(TOOL_GROUPS);

const OFFLINE_NO_TURN_TOOLS = new Set(['unity_new', 'unity_lab', 'unity_overview', 'unity_refs', 'unity_tools']);
const READ_ONLY_TOOLS = new Set([
  'unity_overview', 'unity_status', 'unity_probe', 'unity_tree', 'unity_get', 'unity_ui', 'unity_hit',
  'unity_spy', 'unity_check', 'unity_logs', 'unity_refs', 'unity_profile', 'unity_lab', 'unity_code', 'unity_spatial',
]);
const DESTRUCTIVE_TOOLS = new Set([
  'unity_eval', 'unity_edit', 'unity_set', 'unity_settings', 'unity_cmd', 'unity_down', 'unity_dialog', 'unity_new',
]);
const IDEMPOTENT_TOOLS = new Set([
  ...READ_ONLY_TOOLS, 'unity_compile', 'unity_up', 'unity_set', 'unity_reload', 'unity_tools',
]);
const COMPACT_PROFILE_TOOLS = new Set([
  'unity_overview', 'unity_status', 'unity_probe', 'unity_compile', 'unity_scenario',
  'unity_shot', 'unity_ui', 'unity_hit', 'unity_input', 'unity_eval', 'unity_tree', 'unity_get', 'unity_set',
  'unity_edit', 'unity_logs', 'unity_test', 'unity_verify', 'unity_code', 'unity_refs', 'unity_new', 'unity_down',
  'unity_tools',
]);
const OUTPUT_SCHEMAS = {
  unity_status: { type: 'object', properties: { ok: { type: 'boolean' }, unityVersion: { type: 'string' }, codeVersion: { type: 'string' }, isPlaying: { type: 'boolean' }, isCompiling: { type: 'boolean' }, activeScene: { type: 'string' }, hasCompileErrors: { type: 'boolean' } } },
  unity_compile: { type: 'object', properties: { ok: { type: 'boolean' }, hot: { type: 'boolean' }, compiled: { type: 'boolean' }, unchanged: { type: 'boolean' }, ms: { type: 'number' }, warnings: { type: 'array', items: { type: 'string' } }, errors: { type: 'array', items: { type: 'string' } } } },
  unity_test: { type: 'object', properties: { ok: { type: 'boolean' }, passed: { type: 'number' }, failed: { type: 'number' }, skipped: { type: 'number' }, total: { type: 'number' }, mode: { type: 'string' } } },
  unity_logs: { type: 'object', properties: { ok: { type: 'boolean' }, total: { type: 'number' }, next: { type: 'number' }, more: { type: 'boolean' }, count: { type: 'number' } } },
  unity_ui: { type: 'object', properties: { ok: { type: 'boolean' }, screen: { type: 'string' }, count: { type: 'number' }, playing: { type: 'boolean' } } },
  unity_hit: { type: 'object', properties: { ok: { type: 'boolean' }, mode: { type: 'string' }, target: { type: 'string' }, targetDiagnosis: { type: 'string' }, canCollide: { type: 'boolean' }, canTrigger: { type: 'boolean' } } },
  unity_check: { type: 'object', properties: { ok: { type: 'boolean' }, brokenCount: { type: 'number' }, unassignedCount: { type: 'number' } } },
  unity_profile: { type: 'object', properties: { ok: { type: 'boolean' }, frames: { type: 'number' }, avgMs: { type: 'number' }, p95Ms: { type: 'number' }, maxMs: { type: 'number' } } },
  unity_watch: { type: 'object', properties: { ok: { type: 'boolean' }, frames: { type: 'number' }, samples: { type: 'number' }, untilHit: { type: 'boolean' }, paused: { type: 'boolean' } } },
  unity_trace: { type: 'object', properties: { ok: { type: 'boolean' }, method: { type: 'string' }, calls: { type: 'number' }, p50Ms: { type: 'number' }, p95Ms: { type: 'number' } } },
  unity_scenario: { type: 'object', properties: { ok: { type: 'boolean' }, passed: { type: 'number' }, total: { type: 'number' }, failedStep: { type: 'number' }, ms: { type: 'number' } } },
  unity_code: { type: 'object', properties: { ok: { type: 'boolean' }, action: { type: 'string' }, count: { type: 'number' }, total: { type: 'number' }, hotPatchPrediction: { type: 'string' }, ms: { type: 'number' } } },
  unity_spatial: { type: 'object', properties: { ok: { type: 'boolean' }, mode: { type: 'string' }, visibleCount: { type: 'number' }, culledCount: { type: 'number' }, totalRenderers: { type: 'number' }, totalMb: { type: 'number' } } },
  unity_verify: { type: 'object', properties: { ok: { type: 'boolean' }, mode: { type: 'string' }, passed: { type: 'boolean' }, issues: { type: 'number' }, ms: { type: 'number' } } },
};

function toolTitle(name) {
  return name.replace(/^unity_/, '').replace(/_/g, ' ').replace(/\b\w/g, (c) => c.toUpperCase());
}

for (const t of TOOLS) {
  if (t.inputSchema?.properties && !OFFLINE_NO_TURN_TOOLS.has(t.name)) {
    Object.assign(t.inputSchema.properties, sharedTurnProps);
  }
  const readOnly = READ_ONLY_TOOLS.has(t.name);
  t.annotations = {
    title: 'Unity ' + toolTitle(t.name),
    readOnlyHint: readOnly,
    destructiveHint: DESTRUCTIVE_TOOLS.has(t.name),
    idempotentHint: IDEMPOTENT_TOOLS.has(t.name),
    openWorldHint: false,
  };
  if (OUTPUT_SCHEMAS[t.name]) t.outputSchema = OUTPUT_SCHEMAS[t.name];
}

function schemaTypeLabel(s) {
  if (!s || typeof s !== 'object') return 'any';
  if (Array.isArray(s.enum)) return s.enum.map((v) => JSON.stringify(v)).join('|');
  if (Array.isArray(s.anyOf)) return s.anyOf.map(schemaTypeLabel).join('|');
  if (s.type === 'array') return `${schemaTypeLabel(s.items)}[]`;
  return s.type || 'object';
}

function formatToolSignature(tool) {
  const props = tool.inputSchema?.properties || {};
  const req = new Set(tool.inputSchema?.required || []);
  const params = Object.entries(props)
    .filter(([k]) => k !== 'session' && k !== 'noWait')
    .map(([k, v]) => `${k}${req.has(k) ? '*' : '?'}: ${schemaTypeLabel(v)}`)
    .join(', ');
  return `- ${tool.name}(${params}) — ${tool.description}`;
}

function handleUnityTools(a = {}, sessionState = stdioSession) {
  const action = String(a.action || 'list').trim().toLowerCase();
  const requested = [
    ...(Array.isArray(a.groups) ? a.groups : []),
    ...(a.group ? [a.group] : []),
  ].map((g) => String(g || '').trim()).filter(Boolean);
  const invalid = requested.filter((g) => !Object.prototype.hasOwnProperty.call(TOOL_GROUPS, g));
  if (invalid.length) {
    return {
      ok: false,
      text: `Unknown tool group(s): ${invalid.join(', ')}. Valid groups: ${TOOL_GROUP_NAMES.join(', ')}`,
    };
  }
  const enabled = sessionState?.enabledToolGroups || new Set();
  let changed = false;
  if (action === 'enable') {
    const targets = requested.length ? requested : TOOL_GROUP_NAMES;
    for (const g of targets) {
      if (!enabled.has(g)) { enabled.add(g); changed = true; }
    }
  } else if (action === 'disable') {
    const targets = requested.length ? requested : TOOL_GROUP_NAMES;
    for (const g of targets) {
      if (enabled.delete(g)) changed = true;
    }
  } else if (action !== 'list') {
    return { ok: false, text: `Invalid action "${action}". Expected "list", "enable", or "disable".` };
  }
  if (changed && sessionState) notifySession(sessionState, 'notifications/tools/list_changed', {});
  const prof = String(process.env.UNITYLAB_MCP_PROFILE || 'compact').trim().toLowerCase();
  const showGroups = requested.length ? requested : TOOL_GROUP_NAMES;
  const lines = [
    `profile=${prof} · core=${COMPACT_PROFILE_TOOLS.size} · total=${TOOLS.length} · enabledGroups=[${[...enabled].join(', ') || 'none'}]`,
    'Note: all 39 tools can also be invoked directly via tools/call using these exact parameter signatures:',
  ];
  for (const g of showGroups) {
    const names = TOOL_GROUPS[g];
    lines.push(`\n[${g}] (${enabled.has(g) || prof === 'full' ? 'active in tools/list' : 'on-demand'})`);
    for (const name of names) {
      const tool = TOOLS.find((t) => t.name === name);
      if (tool) lines.push(formatToolSignature(tool));
    }
  }
  return { ok: true, text: lines.join('\n') };
}

const COMPACT_DESCRIPTIONS = {
  unity_overview: 'Project map (no Unity needed): version, SRP, Input, packages, scenes, scripts, tests.',
  unity_status: 'Live Editor state: Unity/bridge version, Play/compile flags, activeScene, errors.',
  unity_probe: 'One-call bundle (status+tree+get+ui+logs) with shared-turn efficiency.',
  unity_compile: 'Hot-patch .cs edits (~0.1-0.3s) or trigger/wait Unity compile.',
  unity_scenario: 'Run multi-step Play/edit/verify flows (see unity://help/scenario).',
  unity_shot: 'Capture game/camera/sceneview/focus/prefab screenshot, annotate #id, or compare ref/golden.',
  unity_ui: 'Semantic UI snapshot + diff (#id, roles, rects, occlusion flags, RQL fields filter).',
  unity_hit: 'UI EventSystem/UI Toolkit hit test, 3D/2D raycast/overlap, or whyNoCollision.',
  unity_input: 'Simulate tap/drag/swipe/pinch/type/key/inputaction/gamepad/axis in Play Mode.',
  unity_eval: 'Execute C# expression or snippet inside live Unity Editor.',
  unity_tree: 'Dump active/named scene or prefab GameObject hierarchy tree.',
  unity_get: 'Inspect GameObject/Component/asset serialized + live properties.',
  unity_set: 'Set serialized properties via Unity API and save scene/prefab/asset.',
  unity_edit: 'Atomic multi-op scene/prefab/asset authoring (see unity://help/edit).',
  unity_logs: 'Read Unity Console entries filtered by type/since with readable stacks.',
  unity_test: 'Run EditMode/PlayMode NUnit tests (auto-compiles changed .cs first).',
  unity_verify: 'Verification suite: sanity, leaks, preflight, fuzz, ui_sweep, recorder.',
  unity_code: 'Roslyn semantic intel: sym, callers, refs, audit, impact, rename/check.',
  unity_refs: 'Find all references/usages of a Unity asset GUID, prefab, or script.',
  unity_new: 'Create and open a new Unity project from template.',
  unity_down: 'Stop running Unity Editor cleanly.',
  unity_tools: 'List/enable/disable optional tool groups & show exact parameter signatures.',
};
const COMPACT_KEY_OUTPUT_SCHEMAS = new Set([
  'unity_status', 'unity_compile', 'unity_scenario', 'unity_test', 'unity_code', 'unity_verify',
]);

function compactSchema(schema, keepSharedTurn) {
  if (!schema || typeof schema !== 'object') return schema;
  if (Array.isArray(schema)) return schema.map((x) => compactSchema(x, keepSharedTurn));
  const out = {};
  for (const [k, v] of Object.entries(schema)) {
    if (k === 'description') continue;
    if (k === 'properties' && v && typeof v === 'object') {
      const props = {};
      for (const [pk, pv] of Object.entries(v)) {
        if (!keepSharedTurn && (pk === 'session' || pk === 'noWait')) continue;
        props[pk] = compactSchema(pv, keepSharedTurn);
      }
      out.properties = props;
      continue;
    }
    out[k] = compactSchema(v, keepSharedTurn);
  }
  return out;
}

function visibleTools(sessionState = stdioSession) {
  const prof = String(process.env.UNITYLAB_MCP_PROFILE || 'compact').trim().toLowerCase();
  if (prof === 'full') {
    return TOOLS.map(({ name, description, inputSchema, annotations, outputSchema }) => ({
      name, description, inputSchema, annotations, ...(outputSchema ? { outputSchema } : {}),
    }));
  }
  const enabled = sessionState?.enabledToolGroups;
  const allowed = new Set(COMPACT_PROFILE_TOOLS);
  if (enabled) {
    for (const g of enabled) {
      for (const name of TOOL_GROUPS[g] || []) allowed.add(name);
    }
  }
  const keepSharedTurn = !!enabled?.has('multi_session');
  return TOOLS.filter((t) => allowed.has(t.name)).map((t) => {
    const isCore = COMPACT_PROFILE_TOOLS.has(t.name);
    const desc = isCore ? (COMPACT_DESCRIPTIONS[t.name] || t.description) : t.description;
    const schema = isCore ? compactSchema(t.inputSchema, keepSharedTurn) : t.inputSchema;
    const includeOut = t.outputSchema && (!isCore || COMPACT_KEY_OUTPUT_SCHEMAS.has(t.name));
    return {
      name: t.name,
      description: desc,
      inputSchema: schema,
      annotations: t.annotations,
      ...(includeOut ? { outputSchema: t.outputSchema } : {}),
    };
  });
}

// ---------- MCP Resources, Templates, Subscriptions & Guided Prompts ----------
const RESOURCES = [
  { uri: 'unity://help/scenario', name: 'Scenario Step Reference', description: 'Complete unity_scenario step syntax: play, wait, assert, snapshot/diff, saveAs/$var, shot, input, watch, trace.', mimeType: 'text/markdown' },
  { uri: 'unity://help/edit', name: 'Scene & Prefab Edit Ops Reference', description: 'All unity_edit ops (create, instantiate, delete, move, duplicate, add, remove, set, anchor, listen, unlisten, unpack, createAsset, etc.) with JSON examples.', mimeType: 'text/markdown' },
  { uri: 'unity://help/hot-reload', name: 'Hot Reload Capability Guide', description: 'What hot-reloads (~0.1-0.3s) vs requires full compile, Unity lifecycle notes, Release inline behavior, and analyzers.', mimeType: 'text/markdown' },
  { uri: 'unity://overview', name: 'Live Project Overview', description: 'Current Unity project map (same output as unity_overview).', mimeType: 'text/markdown' },
  { uri: 'unity://status', name: 'Live Editor Status', description: 'Current Unity Editor status JSON.', mimeType: 'application/json' },
  { uri: 'unity://logs/errors', name: 'Recent Console Errors', description: 'Latest errors & exceptions from Unity Console.', mimeType: 'text/plain' },
];

const RESOURCE_TEMPLATES = [
  { uriTemplate: 'unity://scene/{scene}/tree', name: 'Scene Hierarchy Tree', description: 'Hierarchy tree of a specific scene path or name.', mimeType: 'text/plain' },
  { uriTemplate: 'unity://object/{path}', name: 'GameObject Inspector', description: 'Serialized + live Inspector dump of a GameObject path.', mimeType: 'text/plain' },
  { uriTemplate: 'unity://logs/{types}', name: 'Filtered Console Logs', description: 'Recent Console entries filtered by comma-separated types (error,warning,log).', mimeType: 'text/plain' },
];

const PROMPTS = [
  {
    name: 'debug-pink-shader',
    description: 'Diagnose pink/broken materials and shader pipeline mismatches in the Unity project.',
    arguments: [{ name: 'scene', description: 'Optional scene path or "all".', required: false }],
  },
  {
    name: 'fix-ui-occlusion',
    description: 'Find why a UI button or widget cannot be clicked (uGUI or UI Toolkit) and propose a minimal fix.',
    arguments: [{ name: 'target', description: 'GameObject path, #id, or ui:... path of the widget.', required: true }],
  },
  {
    name: 'profile-gc-spike',
    description: 'Profile Play frames, identify GC allocations and slowest PlayerLoop subsystems, and inspect hot scripts.',
    arguments: [{ name: 'frames', description: 'Frame count to sample (default 180).', required: false }],
  },
  {
    name: 'diagnose-collision',
    description: 'Explain why two GameObjects fail to collide or trigger in 3D or 2D physics.',
    arguments: [
      { name: 'pathA', description: 'First GameObject path.', required: true },
      { name: 'pathB', description: 'Second GameObject path.', required: true },
    ],
  },
  {
    name: 'verify-play-loop',
    description: 'Build a deterministic hold:true Play verification scenario with assertions, filmstrip shot, and zero-error check.',
    arguments: [{ name: 'scene', description: 'Target scene path.', required: false }],
  },
  {
    name: 'audit-project-health',
    description: 'Run a full Unity health audit: broken references, player-script build gate, VRAM/render audit, and runtime sanity.',
    arguments: [],
  },
];

function buildPrompt(name, args = {}) {
  switch (name) {
    case 'debug-pink-shader':
      return {
        description: 'Diagnose pink/broken shaders',
        messages: [{ role: 'user', content: { type: 'text', text: `Inspect shader and material health in Unity (${args.scene ? 'scene ' + args.scene : 'active scene / all'}): 1) enable editor_ops & trace_watch via unity_tools (or call directly): unity_settings { section: "graphics" } and unity_settings { section: "quality" } to verify active SRP; 2) call unity_check { ${args.scene === 'all' ? 'all: true' : args.scene ? `scene: "${args.scene}"` : ''} } to list pink/broken materials and shader compile errors; 3) for each broken material, inspect via unity_get { asset } and recommend exact shader or URP upgrade fixes.` } }],
      };
    case 'fix-ui-occlusion':
      return {
        description: 'Diagnose UI click/occlusion issue',
        messages: [{ role: 'user', content: { type: 'text', text: `Diagnose why UI target "${args.target || ''}" is unclickable: 1) call unity_ui; 2) call unity_hit { at: "${args.target || ''}" } to inspect the ordered EventSystem / UI Toolkit hit stack and targetDiagnosis; 3) call unity_shot { annotate: true, maxDim: 1024 }; 4) report exact root cause (CanvasGroup, sortingOrder, RaycastTarget, RectMask2D, or PickingMode) and propose an atomic unity_edit fix.` } }],
      };
    case 'profile-gc-spike':
      return {
        description: 'Profile frame time & GC allocations',
        messages: [{ role: 'user', content: { type: 'text', text: `Profile runtime performance: 1) call unity_profile { frames: ${Number(args.frames) || 180} } (enable profiler_spatial via unity_tools if needed); 2) inspect the hottest PlayerLoop markers and GC allocs per frame; 3) run unity_code { action: "audit", kind: "perf" } (if available) to pinpoint Unity allocation anti-patterns; 4) summarize top 3 bottlenecks with exact file:line fixes.` } }],
      };
    case 'diagnose-collision':
      return {
        description: 'Diagnose missing physics collision/trigger',
        messages: [{ role: 'user', content: { type: 'text', text: `Diagnose why "${args.pathA || ''}" and "${args.pathB || ''}" do not collide: 1) call unity_hit { whyNoCollision: ["${args.pathA || ''}", "${args.pathB || ''}"] }; 2) call unity_shot { mode: "focus", path: "${args.pathA || ''}", debug: "colliders" }; 3) explain every blocker (layer matrix, Rigidbody/Rigidbody2D, isTrigger, isKinematic, boundsGap) and propose the minimal fix.` } }],
      };
    case 'verify-play-loop':
      return {
        description: 'Run deterministic Play verification',
        messages: [{ role: 'user', content: { type: 'text', text: `Verify the main gameplay loop${args.scene ? ' in ' + args.scene : ''}: call unity_scenario with play { ${args.scene ? `scene: "${args.scene}", ` : ''}fixed: 60, seed: 1, hold: true }, assert { noConsoleErrors: true }, key/tap interactions, shot { strip: { frames: 4, interval: 15 }, maxDim: 1024 }, and check final state.` } }],
      };
    case 'audit-project-health':
      return {
        description: 'Full Unity project health audit',
        messages: [{ role: 'user', content: { type: 'text', text: 'Run a comprehensive Unity project audit: 1) unity_overview; 2) unity_check { all: true } (trace_watch group); 3) unity_verify { mode: "preflight" } (player build script compile + checks); 4) unity_spatial { mode: "vram" } and unity_spatial { mode: "render" } (profiler_spatial group; or inspect signatures with unity_tools). Prioritize findings by severity.' } }],
      };
    default:
      throw new Error(`Unknown prompt: ${name}`);
  }
}

const HELP_SCENARIO_MD = `# unity_scenario Reference

Auto-compiles changed .cs files before step 1 (skip separate unity_compile). On failure in Play, keeps Play open so you can edit .cs and resume with \`from: N\`.

## Step Syntax
- \`"compile"\` / \`{"compile": {wait?, force?}}\` · \`"stop"\`
- \`{"write": {"file": "Assets/...", "text": "...", "ifSha?": "..."}}\` · \`{"replace": {"file": "Assets/...", "old": "...", "new": "...", "all?": false, "ifSha?": "..."}}\`
- \`{"play": "Assets/Scenes/Main.unity" | {"scene?": "...", "frames?": 2, "fresh?": false, "fixed?": 60, "seed?": 1, "hold?": true}}\`
- \`{"time": {"fixed": 60, "seed?": 1, "hold?": true}}\` (deterministic game time; held between steps)
- \`{"wait": 500 | {"frames?": 10, "seconds?": 1.5, "until?": "<C# bool>", "exists?": "Canvas/Shop", "gone?": "Canvas/Loading", "text?": "Victory", "scene?": "Battle", "log?": "Ready", "settled?": true, "timeoutSec?": 10}}\`
- \`{"assert": {"exists?": "Path", "gone?": "Path", "active?": "Path", "path?": "Path", "component?": "Comp", "prop?": "hp", "ui?": "Play", "scene?": "Main", "noConsoleErrors?": true, "log?": "pattern", "eq?": ..., "ne?": ..., "gt?": ..., "lt?": ..., "contains?": ...}}\`
- \`{"snapshot": "before"}\` · \`{"diff": "before"}\` (lightweight hierarchy + UI delta)
- \`{"eval": "<C#>", "expect?": "42", "saveAs?": "score"}\` — reference saved values in later steps via \`$score\` or \`\${score}\`.
- \`{"tap": "#id" | "Canvas/Btn" | [x,y], "button?": "left"|"right"|"middle"}\` · \`{"drag": {"from": ..., "to": ..., "frames?": 10}}\` · \`{"swipe": {"from": ..., "delta": [dx,dy]}}\` · \`{"pinch": {"at": ..., "fromDistance": 120, "toDistance": 240}}\` · \`{"type": {"at": "Canvas/NameInput", "text": "Hero", "submit?": true}}\` · \`{"key": "Space"}\` · \`{"inputaction": "Player/Jump"}\` · \`{"hit": "#id" | [x,y]}\`
- \`{"ui": {"changes?": true}}\` · \`{"shot": {"w?": 1080, "h?": 1920, "annotate?": true, "mode?": "game"|"camera"|"sceneview"|"focus"|"prefab", "ref?": "design.png", "golden?": "golden.png"}}\`
- \`{"watch": {"exprs": [...], "frames?": 60, "until?": "...", "pause?": true}}\` · \`{"trace": {"method": "Ns.Type.Method", "frames?": 60}}\` · \`{"profile": 300}\`
- \`{"tree|get|set|edit|check|logs|gamesize|test|menu|cmd": ...}\`
`;

const HELP_EDIT_MD = `# unity_edit Reference

Runs ops atomically (rolls back all on error, saves once on success). Pass \`newScene: true|"empty"\` + \`scene: "Assets/Scenes/X.unity"\` and \`buildSettings: true|"first"|"only"\` to create scenes.

## Ops
- \`{op:"create", path:"Canvas/Shop/Title", primitive?:"Cube"|"Sphere"|"Capsule"|"Cylinder"|"Plane"|"Quad", collider?:false, components?:["Image","Button"], anchor?:"stretch"|{preset,size?,pos?,margins?}, values?:{...}, ui?, index?}\`
- \`{op:"instantiate", prefab:"Assets/X.prefab", parent:"Canvas/List"|"", name?, values?}\`
- \`{op:"delete", path}\` · \`{op:"move", path, parent?, index?, name?}\` · \`{op:"duplicate", path, name?, parent?}\`
- \`{op:"add", path, component, values?}\` · \`{op:"remove", path, component}\`
- \`{op:"set", path, component?, values}\` (or \`{op:"set", asset:"Assets/...", values}\`; supports \`"go:Path"\` refs, \`"#RRGGBBAA"\` colors, Euler \`[x,y,z]\`)
- \`{op:"anchor", path, preset:"top-stretch"|"center"|"stretch"|"bottom-left"|..., size?:[w,h], pos?:[x,y], margins?:[l,b,r,t]}\`
- \`{op:"listen", path, event?:"onClick", target, component?, method, arg?}\` · \`{op:"unlisten", path, event?, method?}\`
- \`{op:"unpack", path, completely?:false}\` · \`{op:"savePrefab", path, prefab:"Assets/.../X.prefab", connect?:true}\` · \`{op:"applyOverrides", path}\` · \`{op:"revertOverrides", path}\`
- \`{op:"reorderComponent", path, component, delta:-1|1}\` · \`{op:"copyComponent", path, from, component, replace?:false}\`
- \`{op:"bulkSet", find:"t:Type|tag:X|layer:X|missing|inactive|substr", root?, component?, values}\`
- \`{op:"createAsset", path:"Assets/.../X.asset|.mat|.controller|.anim|.renderTexture|.physicsMaterial2D|.physicMaterial|.spriteatlas", type, shader?, values?}\`
- \`{op:"setImport", asset:"Assets/...", values:{textureType?, spriteImportMode?, mipmapEnabled?, maxTextureSize?, filterMode?, ...}}\`
- \`{op:"moveAsset", asset, to}\` · \`{op:"renameAsset", asset, name}\` · \`{op:"copyAsset", asset, to}\` · \`{op:"deleteAsset", asset}\` (GUID-safe AssetDatabase ops)
- \`{op:"editAnimator", asset:"Assets/.../X.controller", layer?:0, addParams?:[{name,type,default?}], removeParams?:[], addStates?:[{name,motion?,speed?,default?}], setStates?:[], removeStates?:[], addTransitions?:[{from,to,hasExitTime?,duration?,conditions?:[{param,mode,threshold?}]}], removeTransitions?:[{from,to}]}\`
- \`{op:"editClip", asset:"Assets/.../X.anim", frameRate?:60, loop?:true, setCurve?:{path?,type,property,keys:[[t,v],...]}, setCurves?:[], setSpriteCurve?:{path?,frames?:[{time,sprite}],sprites?:[],fps?}, addEvents?:[{time,function,float?,int?,string?}], clearEvents?:false}\`
- \`{op:"sliceSprite", asset:"Assets/.../sheet.png", cols?, rows?, cellW?, cellH?, pad?, pivot?:[x,y], rects?:[{name,x,y,w,h,pivot?,border?}], ppu?}\`
- \`{op:"editSpriteAtlas", asset:"Assets/.../X.spriteatlas", create?:true, add?:["Assets/..."], remove?:["Assets/..."], packing?:{padding?,enableRotation?,enableTightPacking?}, texture?:{filterMode?,readable?,generateMipMaps?}}\`
- \`{op:"createPrefabVariant", basePrefab:"Assets/.../Base.prefab", variant:"Assets/.../Var.prefab", overrides?:[{path?,component?,values}]}\`
- \`{op:"editTilemap", path:"Grid/Tilemap", tiles?:[{x,y,z?,tile}], boxFill?:{from:[x,y],to:[x,y],tile}, clear?:false}\`
`;

const HELP_HOTRELOAD_MD = `# UnityLab Hot Reload Guide

- **Hot-patched (~0.1-0.3 s, keeps Play state):** method/accessor/ctor body edits (incl. \`base.X()\`), added methods/fields/properties/consts/new top-level types, static initializer edits, signature changes with callers updated, new Unity messages (Update/Start/etc. via PlayerLoop driver), private generic methods, safe Inspector attributes.
- **Full compile (background after ~0.2 s quick check):** layout changes to existing serialized fields, struct layout changes, Burst-compiled jobs/methods, Release-inlined short methods with direct callers, compile config/asmdef changes.
- **Runtime notes:** Already-running coroutines/async tasks keep old code until next call; \`Awake\`/\`Start\` on existing live objects don't re-run (use \`restartPlay: true\` if needed); \`OnEnable\`/\`OnDisable\` auto re-toggle components in Play (\`reenable: true\`).
- **Analyzers:** Runs Microsoft.Unity.Analyzers on changed code (\`analyze: "bug"|"perf"|"none"\`, \`strict: true\` fails on \`[bug]\`).
`;

async function readResource(uri, live = null) {
  if (uri === 'unity://help/scenario') return { contents: [{ uri, mimeType: 'text/markdown', text: HELP_SCENARIO_MD }] };
  if (uri === 'unity://help/edit') return { contents: [{ uri, mimeType: 'text/markdown', text: HELP_EDIT_MD }] };
  if (uri === 'unity://help/hot-reload') return { contents: [{ uri, mimeType: 'text/markdown', text: HELP_HOTRELOAD_MD }] };
  const p = live ? live.lab : await resolveProject();
  if (uri === 'unity://overview') {
    const ovProj = live ? live.root : p;
    const { projectOverview } = await import('./overview.mjs');
    const st = await status(p, 1500).catch((e) => { debugSwallow('mcp.resource.overviewStatus', e); return null; });
    return { contents: [{ uri, mimeType: 'text/markdown', text: projectOverview(ovProj, { editorStatus: st }) }] };
  }
  if (uri === 'unity://status') {
    const st = await status(p, 3000).catch((e) => ({ ok: false, error: e?.message || 'Editor not responding' }));
    return { contents: [{ uri, mimeType: 'application/json', text: JSON.stringify(st, null, 2) }] };
  }
  if (uri === 'unity://logs/errors') {
    const r = await call(p, 'logs', { body: { types: 'error', limit: 30, stack: true }, timeoutMs: 15000 }).catch((e) => ({ ok: false, error: e.message }));
    const txt = r.ok === false ? `Error: ${r.error}` : (r.entries?.length ? r.entries.map((e) => `[${e.i}] ${e.type}: ${demangle(e.message)}${e.stack ? '\n' + readableStack(p, e.stack) : ''}`).join('\n\n') : '(no errors in Console)');
    return { contents: [{ uri, mimeType: 'text/plain', text: txt }] };
  }
  const mScene = /^unity:\/\/scene\/(.+)\/tree$/i.exec(uri);
  if (mScene) {
    const scene = decodeURIComponent(mScene[1]);
    const r = await call(p, 'tree', { body: { scene, depth: 8 }, timeoutMs: 30000 });
    return { contents: [{ uri, mimeType: 'text/plain', text: r.text || JSON.stringify(r, null, 2) }] };
  }
  const mObj = /^unity:\/\/object\/(.+)$/i.exec(uri);
  if (mObj) {
    const objPath = decodeURIComponent(mObj[1]);
    const r = await call(p, 'get', { body: { path: objPath, live: true }, timeoutMs: 30000 });
    return { contents: [{ uri, mimeType: 'text/plain', text: r.text || JSON.stringify(r, null, 2) }] };
  }
  const mLogs = /^unity:\/\/logs\/([a-z,]+)$/i.exec(uri);
  if (mLogs) {
    const types = mLogs[1];
    const r = await call(p, 'logs', { body: { types, limit: 40, stack: true }, timeoutMs: 15000 });
    const txt = r.ok === false ? `Error: ${r.error}` : (r.entries?.length ? r.entries.map((e) => `[${e.i}] ${e.type}: ${demangle(e.message)}${e.stack ? '\n' + readableStack(p, e.stack) : ''}`).join('\n\n') : `(no ${types} entries in Console)`);
    return { contents: [{ uri, mimeType: 'text/plain', text: txt }] };
  }
  throw new Error(`Unknown resource URI: ${uri}`);
}

const strip = (a) => Object.fromEntries(Object.entries(a).filter(([k]) => k !== 'project' && k !== 'session' && k !== 'noWait'));
const whereOnly = (a) => ({ ...(a.scene ? { scene: a.scene } : {}), ...(a.prefab ? { prefab: a.prefab } : {}) });
const warmed = new Set();

const prewarming = new Map();
function prewarm() {
  try {
    if ((process.env.UNITYLAB_PREWARM ?? '1') === '0' || (process.env.UNITYLAB_AUTOUP ?? process.env.UNITY_BRIDGE_AUTOUP) === '0') return;
    const p0 = workingProject();
    if (!p0) return;
    const sess = sessionFor(p0);
    if (sess?.noLab) return;
    const p = sess ? sess.lab : p0;
    if (!installDir(p)) return;
    if (sess) watchSession(sess);
    const job = (async () => {
      const open = (await status(p, 2000)) || unityRunning(p);
      if (!open) await unityUp(p);
      if (sess) { await withSession(sess, () => hotWarm(p)); warmed.add('session:' + sess.id); }
      else if (!open) warmed.add(p);
    })().catch((e) => debugSwallow('mcp.prewarm.job', e));
    prewarming.set(p, job);
  } catch (e) { debugSwallow('mcp.prewarm', e); }
}

// ---------- trả kết quả ----------

function pushCaptionedImage(content, file) {
  if (!file || !/\.(png|jpe?g)$/i.test(file) || !fs.existsSync(file)) return false;
  const sz = fs.statSync(file).size;
  if (sz >= 5 * 1024 * 1024) return false;
  const base = path.basename(file);
  const tag = /\.annotated\.png$/i.test(base) ? 'Set-of-Mark annotated'
    : /\.diff\.png$/i.test(base) ? 'pixel diff'
    : /\.overlay\.png$/i.test(base) ? '50% ref overlay'
    : 'screenshot';
  content.push({ type: 'text', text: `[image: ${base} · ${tag} · ${(sz / 1024).toFixed(1)} KB]` });
  content.push({ type: 'image', data: fs.readFileSync(file).toString('base64'), mimeType: /\.png$/i.test(file) ? 'image/png' : 'image/jpeg' });
  return true;
}

function render(name, r, p, a = {}) {
  if (name === 'unity_overview' || name === 'unity_probe') return { content: [{ type: 'text', text: r.text }], isError: r.ok === false };
  const content = [];
  if (name === 'unity_scenario') {
    content.push({ type: 'text', text: scenarioSummary(r).join('\n') });
    for (const f of (r.shots || []).slice(-6)) pushCaptionedImage(content, f);
    const passed = (r.steps || []).filter((s) => s.ok).length;
    const sc = { ok: !!r.ok, passed, total: (r.steps || []).length, ...(r.failedStep ? { failedStep: r.failedStep } : {}), ms: r.ms || 0 };
    const extra = r.warnings?.length ? { _meta: { warnings: r.warnings } } : {};
    return { content, structuredContent: sc, ...extra, isError: !r.ok };
  }
  if (name === 'unity_status') {
    const txt = typeof r.text === 'string' ? r.text : JSON.stringify(r, null, 1);
    content.push({ type: 'text', text: txt });
    const sc = {
      ok: r.ok !== false,
      ...(r.unityVersion ? { unityVersion: r.unityVersion } : {}),
      ...(r.codeVersion ? { codeVersion: r.codeVersion } : {}),
      isPlaying: !!r.isPlaying,
      isCompiling: !!r.isCompiling,
      ...(r.activeScene ? { activeScene: r.activeScene } : {}),
      hasCompileErrors: !!r.hasCompileErrors,
    };
    return { content, structuredContent: sc, isError: r.ok === false };
  }
  if (name === 'unity_compile') {
    const warnings = Array.isArray(r.warnings) ? r.warnings : [];
    content.push({ type: 'text', text: compileSummary(r).join('\n') });
    return {
      content,
      _meta: { warnings },
      structuredContent: {
        ok: r.ok !== false,
        hot: !!r.hot,
        compiled: !!r.compiled,
        unchanged: !!r.unchanged,
        ms: r.ms,
        warnings,
        ...(r.refWarnings?.length ? { refWarnings: r.refWarnings } : {}),
        ...(r.errors?.length ? { errors: r.errors } : {}),
      },
      isError: r.ok === false,
    };
  } else if (name === 'unity_eval') {
    const lines = [
      ...(r.foreignCompileNote ? ['note: ' + r.foreignCompileNote] : []),
      ...(r.repairNote ? [r.repairNote] : []),
      ...(r.logs || []).map((l) => 'log: ' + l),
    ];
    if (r.ok) lines.push(r.result, `-- ${r.type}, ${r.ms} ms`);
    else lines.push('ERROR: ' + demangle(r.error || 'compile'), ...(r.errors || []), ...(r.stack ? [readableStack(p, r.stack)] : []));
    content.push({ type: 'text', text: lines.join('\n') });
    return { content, isError: !r.ok };
  } else if (name === 'unity_watch') {
    content.push({ type: 'text', text: watchSummary(r).join('\n') });
    return { content, structuredContent: { ok: !!r.ok, frames: r.frames || 0, samples: r.samples || 0, untilHit: !!r.untilHit, paused: !!r.paused }, isError: !r.ok };
  } else if (name === 'unity_trace') {
    content.push({ type: 'text', text: traceSummary(r).join('\n') });
    const p50 = typeof r.timing?.p50Ms === 'number' ? r.timing.p50Ms : r.p50Ms;
    const p95 = typeof r.timing?.p95Ms === 'number' ? r.timing.p95Ms : r.p95Ms;
    return { content, structuredContent: { ok: !!r.ok, method: r.method || '', calls: r.totalCalls ?? r.calls ?? 0, ...(typeof p50 === 'number' ? { p50Ms: p50 } : {}), ...(typeof p95 === 'number' ? { p95Ms: p95 } : {}) }, isError: !r.ok };
  } else if (name === 'unity_test') {
    content.push({ type: 'text', text: r.init && typeof r.text === 'string' ? r.text : testSummary(r).join('\n') });
    const extra = r.warnings?.length ? { _meta: { warnings: r.warnings } } : {};
    const sc = { ok: r.ok !== false && !(r.failed > 0) && !r.message, passed: r.passed || 0, failed: r.failed || 0, skipped: r.skipped || 0, total: r.total || 0, mode: r.mode || '' };
    return { content, structuredContent: sc, ...extra, isError: r.ok === false || r.failed > 0 || !!r.message };
  } else if (name === 'unity_up' || name === 'unity_down') {
    content.push({ type: 'text', text: r.note || `${r.started ? 'Started' : 'Already running:'} Unity ${r.status?.unityVersion}, bridge ${r.status?.codeVersion}${r.status?.batchMode ? ', headless' : ''}` });
  } else if (name === 'unity_check') {
    content.push({ type: 'text', text: checkSummary(r).join('\n') });
    return { content, structuredContent: { ok: r.ok !== false, brokenCount: r.brokenCount || 0, unassignedCount: r.unassignedCount || 0 }, isError: r.ok === false };
  } else if (name === 'unity_set') {
    content.push({ type: 'text', text: setSummary(r).join('\n') });
  } else if (name === 'unity_shot') {
    content.push({ type: 'text', text: r.text || shotSummary(r).join('\n') });
    if (Array.isArray(r.files) && r.files.length > 1) {
      for (const f of r.files.slice(0, 6)) pushCaptionedImage(content, f.file);
    } else {
      pushCaptionedImage(content, r.annotated || r.shot || r.file);
    }
    if (r.diff) pushCaptionedImage(content, r.diff);
    if (r.overlay) pushCaptionedImage(content, r.overlay);
    return { content, isError: r.ok === false };
  } else if (name === 'unity_hit') {
    content.push({ type: 'text', text: r.text || hitSummary(r).join('\n') });
    const sc = {
      ok: r.ok !== false,
      ...(r.mode ? { mode: r.mode } : {}),
      ...(r.target ? { target: r.target } : {}),
      ...(r.targetDiagnosis ? { targetDiagnosis: r.targetDiagnosis } : {}),
      ...(typeof r.canCollide === 'boolean' ? { canCollide: r.canCollide } : {}),
      ...(typeof r.canTrigger === 'boolean' ? { canTrigger: r.canTrigger } : {}),
    };
    return { content, structuredContent: sc, isError: r.ok === false };
  } else if (name === 'unity_profile') {
    content.push({ type: 'text', text: r.text || (r.ok === false ? `Error: ${r.error || 'profile failed'}` : JSON.stringify(r, null, 1)) });
    const avgMs = typeof r.frameMs?.avg === 'number' ? r.frameMs.avg : r.avgMs;
    const p95Ms = typeof r.frameMs?.p95 === 'number' ? r.frameMs.p95 : r.p95Ms;
    const maxMs = typeof r.frameMs?.max === 'number' ? r.frameMs.max : r.maxMs;
    return { content, structuredContent: { ok: r.ok !== false, frames: r.frames || 0, ...(typeof avgMs === 'number' ? { avgMs } : {}), ...(typeof p95Ms === 'number' ? { p95Ms } : {}), ...(typeof maxMs === 'number' ? { maxMs } : {}) }, isError: r.ok === false };
  } else if (name === 'unity_ui') {
    content.push({ type: 'text', text: r.text || (r.ok === false ? `Error: ${r.error || 'ui snapshot failed'}` : JSON.stringify(r, null, 1)) });
    return { content, structuredContent: { ok: r.ok !== false, screen: r.screen || '', count: r.count ?? (r.items || []).length, playing: !!r.playing }, isError: r.ok === false };
  } else if (name === 'unity_code') {
    content.push({ type: 'text', text: r.text || codeIntelSummary(r).join('\n') });
    const sc = {
      ok: r.ok !== false,
      action: r.action || a.action || 'sym',
      ...(typeof r.count === 'number' ? { count: r.count } : {}),
      ...(typeof r.total === 'number' ? { total: r.total } : {}),
      ...(r.hotPatchPrediction ? { hotPatchPrediction: r.hotPatchPrediction } : {}),
      ms: r.ms ?? r.totalMs ?? 0,
    };
    return { content, structuredContent: sc, isError: r.ok === false };
  } else if (name === 'unity_spatial') {
    content.push({ type: 'text', text: r.text || JSON.stringify(r, null, 1) });
    const sc = {
      ok: r.ok !== false,
      mode: r.mode || a.mode || 'frustum',
      ...(typeof r.visibleCount === 'number' ? { visibleCount: r.visibleCount } : {}),
      ...(typeof r.culledCount === 'number' ? { culledCount: r.culledCount } : {}),
      ...(typeof r.totalRenderers === 'number' ? { totalRenderers: r.totalRenderers } : {}),
      ...(typeof r.totalsMb?.total === 'number' ? { totalMb: r.totalsMb.total } : {}),
    };
    return { content, structuredContent: sc, isError: r.ok === false };
  } else if (name === 'unity_verify') {
    content.push({ type: 'text', text: r.text || JSON.stringify(r, null, 1) });
    const shotFile = [r.annotated, r.shot, r.out, r.file].find((x) => typeof x === 'string' && /\.(png|jpe?g)$/i.test(x));
    if (shotFile) pushCaptionedImage(content, shotFile);
    const issueCount = Array.isArray(r.issues) ? r.issues.length
      : (Array.isArray(r.zombieListeners) || Array.isArray(r.runtimeObjects))
        ? (Array.isArray(r.zombieListeners) ? r.zombieListeners.length : 0) + (Array.isArray(r.runtimeObjects) ? r.runtimeObjects.length : 0)
      : Array.isArray(r.buildIssues) ? r.buildIssues.length + (Array.isArray(r.errors) ? r.errors.length : 0)
      : Array.isArray(r.leaks) ? r.leaks.length
      : Array.isArray(r.errors) ? r.errors.length
      : Array.isArray(r.reports) ? r.reports.reduce((n, x) => n + (x.flaggedCount || 0), 0)
      : undefined;
    const sc = {
      ok: r.ok !== false,
      mode: r.mode || a.mode || 'sanity',
      ...(typeof r.passed === 'boolean' ? { passed: r.passed } : {}),
      ...(typeof issueCount === 'number' ? { issues: issueCount } : {}),
      ...(typeof r.ms === 'number' ? { ms: r.ms } : {}),
    };
    return { content, structuredContent: sc, isError: r.ok === false };
  } else if (name === 'unity_input' || name === 'unity_time') {
    content.push({ type: 'text', text: (r.kind === 'time' || name === 'unity_time' ? timeSummary(r) : inputSummary(r)).join('\n') });
  } else if (name === 'unity_dialog') {
    const ds = r.dialogs || (r.dialog ? [r.dialog] : []);
    const head = r.ok === false ? 'Error: ' + r.error : r.pressed ? `pressed "${r.pressed}"` : ds.length ? `${ds.length} dialog(s) open` : 'no dialog is open';
    content.push({ type: 'text', text: [head, ...ds.map((d) => '  ' + dialogText(d))].join('\n') });
  } else if (name === 'unity_worker') {
    content.push({ type: 'text', text: r._summary ?? JSON.stringify(r, null, 1) });
  } else if (name === 'unity_playcheck') {
    content.push({ type: 'text', text: r._summary ?? JSON.stringify(r, null, 1) });
    return { content, isError: r.ok === false };
  } else if (name === 'unity_refs') {
    content.push({ type: 'text', text: r._summary ?? JSON.stringify(r, null, 1) });
  } else if (name === 'unity_edit') {
    content.push({ type: 'text', text: editSummary(r).join('\n') });
  } else if (name === 'unity_logs') {
    if (!r.ok) {
      content.push({ type: 'text', text: r.error || JSON.stringify(r, null, 1) });
      return { content, structuredContent: { ok: false, total: 0, next: 0, more: false, count: 0 }, isError: true };
    }
    const bad = (e) => /error|exception|assert/i.test(e.type);
    const lines = r.entries.map((e) => `[${e.i}] ${e.type}: ${demangle(e.message)}${e.file ? `  (${e.file}${e.line ? `:${e.line}` : ''})` : ''}` +
      `${e.stack ? '\n' + (bad(e) ? readableStack(p, e.stack) : demangle(e.stack)).replace(/^/gm, '    ') : ''}`);
    if (r.entries.length === 0) lines.push('(' + emptyLogsNote(r, a) + ')');
    lines.push(`-- ${r.entries.length} entries, Console has ${r.total}, read more: since=${r.next}${r.more ? ' (more remain)' : ''}`);
    content.push({ type: 'text', text: lines.join('\n') });
    return { content, structuredContent: { ok: true, total: r.total || 0, next: r.next || 0, more: !!r.more, count: r.entries.length }, isError: false };
  } else if (typeof r.text === 'string' && r.ok !== false) {
    content.push({ type: 'text', text: r.text });
  } else {
    content.push({ type: 'text', text: JSON.stringify(r, null, 1) });
  }
  const shotFile = [r.annotated, r.shot, r.out, r.file].find((x) => typeof x === 'string' && /\.(png|jpe?g)$/i.test(x));
  if (shotFile) pushCaptionedImage(content, shotFile);
  return { content, isError: r.ok === false };
}

// ---------- JSON-RPC (stdio + optional Streamable HTTP /mcp) ----------

function createSessionState(id = null, isHttp = false) {
  return {
    id,
    isHttp,
    initialized: false,
    sseClients: new Set(),
    subscribedResources: new Set(),
    enabledToolGroups: new Set(),
    inFlightRequests: new Map(),
    subWatchRunning: false,
    subWatchGen: 0,
    subWatchAbort: null,
    lastSubStatusSig: '',
    lastSubErrorCount: -1,
    lastActivity: Date.now(),
  };
}

const stdioSession = createSessionState('stdio', false);
const httpSessions = new Map();
const HTTP_SESSION_IDLE_MS = Math.max(1000, Number(process.env.UNITYLAB_MCP_SESSION_TTL_MS) || 30 * 60 * 1000);
let httpSweepTimer = null;
let httpModeActive = false;

function sweepIdleHttpSessions(now = Date.now()) {
  for (const s of [...httpSessions.values()]) {
    if (s.inFlightRequests.size === 0 && now - s.lastActivity > HTTP_SESSION_IDLE_MS) {
      disposeSession(s);
    }
  }
}

let activeTransportSend = (msg) => process.stdout.write(JSON.stringify(msg) + '\n');
const send = (msg) => activeTransportSend(msg);
const notifySession = (sessionState, method, params) => {
  const payload = { jsonrpc: '2.0', method, params };
  if (sessionState?.isHttp) {
    const frame = `data: ${JSON.stringify(payload)}\n\n`;
    for (const clientRes of sessionState.sseClients) {
      try {
        clientRes.write(frame);
        sessionState.lastActivity = Date.now();
      } catch (e) { debugSwallow('mcp.sse.write', e); sessionState.sseClients.delete(clientRes); }
    }
    return;
  }
  if (!httpModeActive) activeTransportSend(payload);
};
const reply = (id, result, responder = send) => responder({ jsonrpc: '2.0', id, result });
const fail = (id, code, message, responder = send) => responder({ jsonrpc: '2.0', id, error: { code, message } });

function abortRequestEntry(entry) {
  if (!entry) return;
  const { ctx, abortCtrl } = entry;
  if (ctx) ctx.disconnected = true;
  if (abortCtrl && !abortCtrl.signal.aborted) {
    try { abortCtrl.abort(); } catch (e) { debugSwallow('mcp.abortCtrl', e); }
  }
  for (const fn of ctx?.onDisconnect || []) {
    try { fn(); } catch (e) { debugSwallow('mcp.onDisconnect', e); }
  }
}

function abortSessionRequests(sessionState, reqKey = null) {
  if (!sessionState) return;
  if (reqKey !== null) {
    const entry = sessionState.inFlightRequests.get(reqKey);
    if (entry) {
      abortRequestEntry(entry);
      sessionState.inFlightRequests.delete(reqKey);
    }
    return;
  }
  for (const entry of sessionState.inFlightRequests.values()) abortRequestEntry(entry);
  sessionState.inFlightRequests.clear();
}

function statusSubSig(st) {
  return `${st.domain}|${st.isPlaying}|${st.isCompiling}|${st.hasCompileErrors}|${st.activeScene || ''}|${st.compileFinished || 0}|${!!st.paused}`;
}

function stopSubWatcher(sessionState = stdioSession) {
  sessionState.subWatchGen++;
  sessionState.subWatchRunning = false;
  if (sessionState.subWatchAbort) {
    try { sessionState.subWatchAbort.abort(); } catch (e) { debugSwallow('mcp.stopSubWatcher', e); }
    sessionState.subWatchAbort = null;
  }
}

function disposeSession(sessionState) {
  if (!sessionState) return;
  stopSubWatcher(sessionState);
  sessionState.subscribedResources.clear();
  abortSessionRequests(sessionState);
  for (const clientRes of sessionState.sseClients) {
    try { clientRes.end(); } catch (e) { debugSwallow('mcp.sse.end', e); }
  }
  sessionState.sseClients.clear();
  if (sessionState.isHttp && sessionState.id) httpSessions.delete(sessionState.id);
}

function ensureSubPoller(sessionState = stdioSession) {
  if (sessionState.subscribedResources.size === 0) {
    stopSubWatcher(sessionState);
    return;
  }
  if (sessionState.subWatchRunning) return;
  sessionState.subWatchRunning = true;
  const myGen = ++sessionState.subWatchGen;
  (async () => {
    let baseStatus = null;
    try {
      while (sessionState.subWatchRunning && sessionState.subWatchGen === myGen && sessionState.subscribedResources.size > 0) {
        try {
          const p = lastResolvedProject() || workingProject();
          if (!p) {
            baseStatus = null;
            await sleep(1500);
            continue;
          }
          if (!isBridgeKnownAlive(p)) {
            baseStatus = null;
            // Avoid probing dead bridge.json ports (prevents continuous loopback noise and secret leakage to recycled ports)
            if (!isBridgePidAlive(p)) { await sleep(1500); continue; }
            const probe = await status(p, 1200).catch((e) => { debugSwallow('mcp.sub.probe', e); return null; });
            if (!probe?.codeVersion || sessionState.subWatchGen !== myGen) { await sleep(1500); continue; }
            baseStatus = probe;
            const sig0 = statusSubSig(probe);
            if (sessionState.subscribedResources.has('unity://status') && sessionState.lastSubStatusSig && sig0 !== sessionState.lastSubStatusSig) {
              notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://status' });
            }
            sessionState.lastSubStatusSig = sig0;
            if (sessionState.subscribedResources.has('unity://logs/errors') && typeof probe.logErrors === 'number') {
              if (sessionState.lastSubErrorCount >= 0 && probe.logErrors !== sessionState.lastSubErrorCount) {
                notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://logs/errors' });
              }
              sessionState.lastSubErrorCount = probe.logErrors;
            }
          }
          if (!baseStatus) {
            const st0 = await status(p, 1500).catch((e) => { debugSwallow('mcp.sub.st0', e); return null; });
            if (!st0) { await sleep(1000); continue; }
            baseStatus = st0;
            sessionState.lastSubStatusSig = statusSubSig(st0);
            if (typeof st0.logErrors === 'number') sessionState.lastSubErrorCount = st0.logErrors;
          }
          if (baseStatus.paused) {
            await sleep(1500);
            if (sessionState.subWatchGen !== myGen) break;
            const stp = await status(p, 1200).catch((e) => { debugSwallow('mcp.sub.stp', e); return null; });
            if (stp) {
              const sigP = statusSubSig(stp);
              if (sessionState.subscribedResources.has('unity://status') && sessionState.lastSubStatusSig && sigP !== sessionState.lastSubStatusSig) {
                notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://status' });
              }
              sessionState.lastSubStatusSig = sigP;
              if (sessionState.subscribedResources.has('unity://logs/errors') && typeof stp.logErrors === 'number') {
                if (sessionState.lastSubErrorCount >= 0 && stp.logErrors !== sessionState.lastSubErrorCount) {
                  notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://logs/errors' });
                }
                sessionState.lastSubErrorCount = stp.logErrors;
              }
              baseStatus = stp;
            }
            continue;
          }
          if (hasCap(p, 'wait4', baseStatus)) {
            const ctrl = new AbortController();
            sessionState.subWatchAbort = ctrl;
            const tWait = Date.now();
            const w = await call(p, 'wait', {
              body: {
                onAnyChange: true,
                timeoutMs: 25000,
                baseDomain: baseStatus.domain,
                baseCompileFinished: baseStatus.compileFinished,
                baseLogErrors: baseStatus.logErrors ?? -1,
                basePlaying: !!baseStatus.isPlaying,
                baseCompiling: !!baseStatus.isCompiling,
                baseHasErrors: !!baseStatus.hasCompileErrors,
                baseScene: baseStatus.activeScene || '',
              },
              timeoutMs: 28000,
              retry: false,
              signal: ctrl.signal,
            }).catch((e) => { debugSwallow('mcp.sub.wait', e); return null; });
            if (sessionState.subWatchAbort === ctrl) sessionState.subWatchAbort = null;
            if (!sessionState.subWatchRunning || sessionState.subWatchGen !== myGen || sessionState.subscribedResources.size === 0) break;
            if (!w) { baseStatus = null; await sleep(500); continue; }
            if (w.reloading) { baseStatus = null; await sleep(200); continue; }
            const nextSt = w.ready && w.status?.codeVersion ? w.status : (w.lastStatus?.codeVersion ? w.lastStatus : null);
            if (!nextSt) { baseStatus = null; await sleep(250); continue; }
            const sig = statusSubSig(nextSt);
            const statusChanged = !!(sessionState.lastSubStatusSig && sig !== sessionState.lastSubStatusSig);
            if (sessionState.subscribedResources.has('unity://status') && statusChanged) {
              notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://status' });
            }
            sessionState.lastSubStatusSig = sig;
            let errsChanged = false;
            if (sessionState.subscribedResources.has('unity://logs/errors') && typeof nextSt.logErrors === 'number') {
              if (sessionState.lastSubErrorCount >= 0 && nextSt.logErrors !== sessionState.lastSubErrorCount) {
                errsChanged = true;
                notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://logs/errors' });
              }
              sessionState.lastSubErrorCount = nextSt.logErrors;
            }
            baseStatus = nextSt;
            if (!statusChanged && !errsChanged && Date.now() - tWait < 100) await sleep(250);
            continue;
          }
          // Legacy bridge fallback (1500 ms poll)
          await sleep(1500);
          if (!sessionState.subWatchRunning || sessionState.subWatchGen !== myGen || sessionState.subscribedResources.size === 0) break;
          const st = await status(p, 1200).catch((e) => { debugSwallow('mcp.sub.legacyStatus', e); return null; });
          if (!st) { baseStatus = null; continue; }
          baseStatus = st;
          const sig = statusSubSig(st);
          if (sessionState.subscribedResources.has('unity://status') && sessionState.lastSubStatusSig && sig !== sessionState.lastSubStatusSig) {
            notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://status' });
          }
          sessionState.lastSubStatusSig = sig;
          if (sessionState.subscribedResources.has('unity://logs/errors')) {
            const lg = await call(p, 'logs', { body: { types: 'error', limit: 1 }, timeoutMs: 1500, retry: false }).catch((e) => { debugSwallow('mcp.sub.legacyLogs', e); return null; });
            if (lg && typeof lg.total === 'number' && sessionState.lastSubErrorCount >= 0 && lg.total !== sessionState.lastSubErrorCount) {
              notifySession(sessionState, 'notifications/resources/updated', { uri: 'unity://logs/errors' });
            }
            if (lg && typeof lg.total === 'number') sessionState.lastSubErrorCount = lg.total;
          }
        } catch (e) {
          debugSwallow('mcp.sub.loop', e);
          baseStatus = null;
          await sleep(1000);
        }
      }
    } finally {
      if (sessionState.subWatchGen === myGen) sessionState.subWatchRunning = false;
    }
  })().catch((e) => { debugSwallow('mcp.sub.fatal', e); if (sessionState.subWatchGen === myGen) sessionState.subWatchRunning = false; });
}

async function handle(msg, responder = send, sessionState = stdioSession, abortCtrl = null) {
  if (!msg || typeof msg !== 'object' || Array.isArray(msg)) {
    return fail(null, -32600, 'Invalid JSON-RPC request', responder);
  }
  sessionState.lastActivity = Date.now();
  const { id, method, params } = msg;
  if (method === 'notifications/cancelled') {
    const rid = params?.requestId;
    if (rid !== undefined) abortSessionRequests(sessionState, String(rid));
    return;
  }
  if (id === undefined) return;
  switch (method) {
    case 'initialize':
      sessionState.initialized = true;
      prewarm();
      return reply(id, {
        protocolVersion: params?.protocolVersion || '2025-06-18',
        capabilities: {
          tools: { listChanged: true },
          resources: { subscribe: true, listChanged: false },
          prompts: { listChanged: false },
          logging: {},
          completions: {},
        },
        serverInfo: { name: 'unitylab', version: VERSION },
        instructions: 'Controls Unity Editor via UnityLab bridge (auto-starts headless Unity if needed). ' +
          'Default compact profile exposes 22 core tools; call unity_tools to list/enable optional groups (time_input, trace_watch, profiler_spatial, editor_ops, multi_session) or call any of the 39 tools directly. ' +
          'Loop: edit .cs + call unity_scenario or unity_test in the SAME turn (auto-compiles; skip separate unity_compile). ' +
          'Live Play debugging: keep Play open (keepPlaying: true; failed unity_scenario keeps Play open by default) to inspect/edit runtime objects (unity_tree/get/set/edit/ui/eval), hot-patch .cs in place (auto-applied or via unity_compile / unity_scenario from: N without stopping Play), and hot-sync shaders/prefabs/Spine (unity_reload); use restartPlay: true only when full compile is required. ' +
          'Scene/prefab authoring: unity_probe or unity_tree -> unity_get -> unity_set / unity_edit (never hand-edit YAML). ' +
          'Visual/UI: unity_shot (annotate: true, maxDim, format: "jpg", strip/contactSheet), unity_ui, unity_hit (UI + spatial physics + whyNoCollision).',
      }, responder);
    case 'ping':
      return reply(id, {}, responder);
    case 'resources/list':
      return reply(id, { resources: RESOURCES }, responder);
    case 'resources/templates/list':
      return reply(id, { resourceTemplates: RESOURCE_TEMPLATES }, responder);
    case 'resources/subscribe':
      if (params?.uri) { sessionState.subscribedResources.add(String(params.uri)); ensureSubPoller(sessionState); }
      return reply(id, {}, responder);
    case 'resources/unsubscribe':
      if (params?.uri) { sessionState.subscribedResources.delete(String(params.uri)); ensureSubPoller(sessionState); }
      return reply(id, {}, responder);
    case 'resources/read': {
      try {
        const uri = params?.uri;
        const isOfflineHelp = uri === 'unity://help/scenario' || uri === 'unity://help/edit' || uri === 'unity://help/hot-reload';
        if (isOfflineHelp) return reply(id, await readResource(uri), responder);
        const pArg = typeof params?.project === 'string' && params.project ? norm(params.project) : null;
        const sess = sessionFor(pArg || workingProject());
        if (sess?.noLab && uri !== 'unity://overview') throw noLabError(sess);
        const live = sess && !sess.noLab ? sess : null;
        if (live) watchSession(live);
        const out = await withSession(live, () => readResource(uri, live));
        const resVal = out?.value || { contents: [] };
        if (out?.notes?.length) {
          resVal.contents = [...(resVal.contents || []), { uri, mimeType: 'text/plain', text: out.notes.join('\n') }];
        }
        return reply(id, resVal, responder);
      } catch (e) {
        return fail(id, -32602, e.message, responder);
      }
    }
    case 'prompts/list':
      return reply(id, { prompts: PROMPTS }, responder);
    case 'prompts/get': {
      try {
        return reply(id, buildPrompt(params?.name, params?.arguments || {}), responder);
      } catch (e) {
        return fail(id, -32602, e.message, responder);
      }
    }
    case 'completion/complete': {
      const ref = params?.ref || {};
      const arg = params?.argument || {};
      const prefix = String(arg.value || '').toLowerCase();
      let values = [];
      if (ref.type === 'ref/prompt' && arg.name === 'frames') values = ['60', '120', '180', '300'];
      else if (ref.type === 'ref/resource' && arg.name === 'types') values = ['error', 'error,warning', 'error,warning,log'];
      else if (arg.name === 'scene') {
        try {
          const p = lastResolvedProject() || workingProject();
          if (p) {
            const { projectOverview } = await import('./overview.mjs');
            const ov = projectOverview(p, {});
            values = [...ov.matchAll(/Assets\/[^\s,)]+\.unity/gi)].map((m) => m[0]);
          }
        } catch (e) { debugSwallow('mcp.complete.scene', e); }
      }
      const filtered = [...new Set(values)].filter((v) => v.toLowerCase().includes(prefix)).slice(0, 20);
      return reply(id, { completion: { values: filtered, total: filtered.length, hasMore: false } }, responder);
    }
    case 'logging/setLevel':
      return reply(id, {}, responder);
    case 'tools/list':
      return reply(id, { tools: visibleTools(sessionState) }, responder);
    case 'tools/call': {
      const tool = TOOLS.find((t) => t.name === params?.name);
      if (!tool) return fail(id, -32602, `Unknown tool ${params?.name}`, responder);
      const a = params.arguments || {};
      const progressToken = params?._meta?.progressToken;
      const t0 = Date.now();
      const shortCmd = tool.name.replace(/^unity_/, '');
      const fallbackProject = () => {
        if (tool.name === 'unity_new' && (a.folder || a.project)) return norm(a.folder || a.project);
        return mcpCtx?.resolvedProject || (a.project ? norm(a.project) : lastResolvedProject() || workingProject());
      };
      let sess = null;
      let mcpCtx = null;
      const reqAbort = abortCtrl || new AbortController();
      const reqKey = String(id);
      try {
        sess = (tool.name === 'unity_new' || tool.name === 'unity_tools') ? null : sessionFor(a.project ? norm(a.project) : workingProject());
        if (sess?.noLab && tool.name !== 'unity_refs' && tool.name !== 'unity_lab' && tool.name !== 'unity_overview') throw noLabError(sess);
        const live = sess && !sess.noLab ? sess : null;
        if (live) watchSession(live);
        mcpCtx = {
          mcp: true,
          notices: [],
          cwd: process.cwd(),
          env: process.env,
          pid: process.pid,
          ppid: process.ppid,
          session: typeof a.session === 'string' && a.session.trim() ? a.session.trim() : (process.env.UNITYLAB_SESSION || `mcp-${process.pid}`),
          sessionState,
          noWait: !!a.noWait,
          resolvedProject: null,
          signal: reqAbort.signal,
          disconnected: reqAbort.signal.aborted,
          onDisconnect: new Set(),
          onProgress: progressToken !== undefined ? ({ progress, total, message }) => {
            notifySession(sessionState, 'notifications/progress', {
              progressToken,
              progress: Number(progress) || 0,
              ...(total !== undefined ? { total: Number(total) } : {}),
              ...(message ? { message } : {}),
            });
          } : null,
          onNotice: (text) => {
            notifySession(sessionState, 'notifications/message', { level: 'info', logger: 'unitylab', data: text });
          },
        };
        const onSignalAbort = () => {
          mcpCtx.disconnected = true;
          for (const fn of mcpCtx.onDisconnect) {
            try { fn(); } catch (e) { debugSwallow('mcp.signalAbort', e); }
          }
        };
        if (reqAbort.signal.aborted) onSignalAbort();
        else reqAbort.signal.addEventListener('abort', onSignalAbort, { once: true });
        sessionState.inFlightRequests.set(reqKey, { ctx: mcpCtx, abortCtrl: reqAbort });
        const out = await reqStore.run(mcpCtx, () => withSession(live, () => runTool(tool, a, live, mcpCtx)));
        sessionState.inFlightRequests.delete(reqKey);
        reqAbort.signal.removeEventListener('abort', onSignalAbort);
        const res = out.value;
        const errText = res.isError ? (res._errText || res.content.find((c) => c.type === 'text')?.text || '?') : '';
        delete res._errText;
        if (mcpCtx.notices.length) res.content.unshift({ type: 'text', text: mcpCtx.notices.join('\n') });
        if (out.notes.length) res.content.push({ type: 'text', text: out.notes.join('\n') });
        if (res.isError) {
          logToolError(tool.name, a, errText);
          const info = describeError(errText, { cmd: shortCmd, via: 'mcp' });
          if (info) {
            res.content.push({ type: 'text', text: errorNextLines(info).map((l) => l.trim()).join('\n') });
            res._meta = { ...(res._meta || {}), errorInfo: info };
          }
        }
        reply(id, res, responder);
        void logUsage(live?.lab || fallbackProject(), { via: 'mcp', cmd: shortCmd, ms: Date.now() - t0, ok: !res.isError, warnings: mcpCtx.compileWarnings, error: errText });
        return;
      } catch (e) {
        sessionState.inFlightRequests.delete(reqKey);
        logToolError(tool.name, a, e.message);
        const info = describeError(e.message, { cmd: shortCmd, via: 'mcp' });
        reply(id, {
          content: [{ type: 'text', text: [`Error: ${e.message}`, ...errorNextLines(info).map((l) => l.trim())].join('\n') }],
          isError: true,
          ...(info ? { _meta: { errorInfo: info } } : {}),
        }, responder);
        void logUsage(sess?.lab || fallbackProject(), { via: 'mcp', cmd: shortCmd, ms: Date.now() - t0, ok: false, warnings: mcpCtx?.compileWarnings, error: e.message });
        return;
      }
    }
    default:
      return fail(id, -32601, `Unsupported method ${method}`, responder);
  }
}

async function runTool(tool, a, sess, mcpCtx) {
  if (tool.name === 'unity_tools') return render(tool.name, await tool.run(null, a, mcpCtx), null, a);
  if (sess && tool.name === 'unity_worker') throw new Error('in a worktree session, tools run in the shared lab Editor; no extra worker Editor (node tools/unitylab.mjs lab status)');
  if (sess && (tool.name === 'unity_refs' || tool.name === 'unity_overview')) return render(tool.name, await tool.run(sess.root, a, mcpCtx), sess.root, a);
  if (tool.name === 'unity_lab') return render(tool.name, await tool.run(null, a, mcpCtx), null, a);
  if (tool.name === 'unity_new') {
    const r = await tool.run(null, a, mcpCtx);
    if (r.ok && r.started) warmed.add(r.project);
    return render(tool.name, r, r.project, a);
  }
  const p = sess ? sess.lab : await resolveProject(a.project);
  const warmKey = sess ? 'session:' + sess.id : p;
  if (prewarming.has(p)) await prewarming.get(p);
  let upNote = null;
  if (!['unity_status', 'unity_up', 'unity_down', 'unity_refs', 'unity_overview', 'unity_dialog', 'unity_worker', 'unity_queue', 'unity_tools'].includes(tool.name) && (process.env.UNITYLAB_AUTOUP ?? process.env.UNITY_BRIDGE_AUTOUP) !== '0' &&
      !isBridgeKnownAlive(p) && !(await status(p, 2000)) && !unityRunning(p)) {
    const u = await unityUp(p);
    upNote = sess ? `(the shared lab Editor was closed: started it, ${Math.round(u.ms / 1000)} s)`
      : `(no Editor was open: started a headless Unity automatically, ${Math.round(u.ms / 1000)} s; call unity_down when done)`;
    if (!sess) warmed.add(p);
  }
  if (!warmed.has(warmKey)) {
    warmed.add(warmKey);
    if (!['unity_compile', 'unity_scenario', 'unity_test', 'unity_eval', 'unity_watch', 'unity_trace', 'unity_up', 'unity_down', 'unity_refs', 'unity_overview', 'unity_dialog', 'unity_worker', 'unity_queue', 'unity_tools'].includes(tool.name)) hotWarm(p).then((ok) => { if (!ok) warmed.delete(warmKey); });
  }
  const res = render(tool.name, await tool.run(p, a, mcpCtx), sess ? sess.root : p, a);
  if (res.isError) res._errText = res.content.find((c) => c.type === 'text')?.text || '?';
  if (upNote) res.content.unshift({ type: 'text', text: upNote });
  if (!sess && ['unity_compile', 'unity_scenario', 'unity_test'].includes(tool.name)) autoApply(p);
  if (!sess && tool.name === 'unity_down') { stopAutoApply(p); stopRefWatchers(p); }
  return res;
}

const shutdownMcp = () => {
  if (httpSweepTimer) { clearInterval(httpSweepTimer); httpSweepTimer = null; }
  disposeSession(stdioSession);
  for (const s of [...httpSessions.values()]) disposeSession(s);
  httpSessions.clear();
  try { stopAutoApply(); } catch (e) { debugSwallow('mcp.shutdown.stopAutoApply', e); }
  try { enableFsJournal(false); } catch (e) { debugSwallow('mcp.shutdown.disableFsJournal', e); }
  try { stopFsJournals(); } catch (e) { debugSwallow('mcp.shutdown.stopFsJournals', e); }
  try { enableRefWatchers(false); } catch (e) { debugSwallow('mcp.shutdown.disableRefWatchers', e); }
  try { stopRefWatchers(); } catch (e) { debugSwallow('mcp.shutdown.stopRefWatchers', e); }
  try { stopSessionWatchers(); } catch (e) { debugSwallow('mcp.shutdown.stopSessionWatchers', e); }
  try { dropLabLeases(); } catch (e) { debugSwallow('mcp.shutdown.dropLabLeases', e); }
  process.exit(0);
};
for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
  try { process.once(sig, shutdownMcp); } catch (e) { debugSwallow('mcp.signalHook', e); }
}

// Optional Streamable HTTP MCP transport: `node tools/mcp.mjs --http [port]`
const httpFlagIdx = process.argv.indexOf('--http');
if (httpFlagIdx >= 0) {
  httpModeActive = true;
  const port = Number(process.argv[httpFlagIdx + 1]) || Number(process.env.UNITYLAB_MCP_PORT) || 47900;
  const authToken = (process.env.UNITYLAB_MCP_TOKEN || '').trim() || crypto.randomBytes(24).toString('hex');
  const authTokenBuf = Buffer.from(authToken, 'utf8');
  const MAX_BODY_BYTES = 16 * 1024 * 1024;

  const verifyAuth = (req) => {
    const authHeader = String(req.headers.authorization || '');
    const bearer = /^Bearer\s+(.+)$/i.exec(authHeader)?.[1]?.trim() || '';
    const candidate = bearer || String(req.headers['x-mcp-token'] || '').trim();
    if (!candidate) return false;
    const buf = Buffer.from(candidate, 'utf8');
    return buf.length === authTokenBuf.length && crypto.timingSafeEqual(buf, authTokenBuf);
  };

  const server = http.createServer((req, res) => {
    const urlPath = (req.url || '/').split('?')[0];
    if (urlPath !== '/mcp' && urlPath !== '/') {
      res.writeHead(404, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'Not found (use /mcp)' }));
      return;
    }
    // Reject browser cross-origin / DNS-rebinding requests
    if (req.headers.origin) {
      res.writeHead(403, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'Browser Origin header is not allowed on local MCP HTTP endpoint' }));
      return;
    }
    if (!verifyAuth(req)) {
      res.writeHead(401, { 'Content-Type': 'application/json', 'WWW-Authenticate': 'Bearer' });
      res.end(JSON.stringify({ error: 'Unauthorized: send Authorization: Bearer <token> or X-MCP-Token' }));
      return;
    }
    sweepIdleHttpSessions();
    const rawSid = req.headers['mcp-session-id'];
    const reqSid = rawSid !== undefined ? String(rawSid).trim() : '';
    let sess = reqSid ? httpSessions.get(reqSid) : null;
    if (reqSid && !sess) {
      res.writeHead(404, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'Unknown Mcp-Session-Id' }));
      return;
    }
    if (req.method === 'GET') {
      if (!reqSid) {
        res.writeHead(400, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'Missing Mcp-Session-Id header' }));
        return;
      }
      sess.lastActivity = Date.now();
      res.writeHead(200, {
        'Content-Type': 'text/event-stream',
        'Cache-Control': 'no-cache',
        Connection: 'keep-alive',
        'Mcp-Session-Id': sess.id,
      });
      res.write(': connected\n\n');
      sess.sseClients.add(res);
      req.on('close', () => {
        sess.sseClients.delete(res);
        if (sess.sseClients.size === 0) {
          sess.subscribedResources.clear();
          stopSubWatcher(sess);
        }
      });
      return;
    }
    if (req.method === 'DELETE') {
      if (!reqSid) {
        res.writeHead(400, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'Missing Mcp-Session-Id header' }));
        return;
      }
      const deletedId = sess.id;
      disposeSession(sess);
      res.writeHead(200, { 'Mcp-Session-Id': deletedId });
      res.end();
      return;
    }
    if (req.method !== 'POST') {
      res.writeHead(405, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'Method not allowed' }));
      return;
    }
    if (!/^application\/json\b/i.test(String(req.headers['content-type'] || ''))) {
      res.writeHead(415, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'Content-Type must be application/json' }));
      return;
    }
    const chunks = [];
    let totalBytes = 0;
    let tooLarge = false;
    req.on('data', (c) => {
      if (tooLarge) return;
      totalBytes += c.length;
      if (totalBytes > MAX_BODY_BYTES) {
        tooLarge = true;
        res.writeHead(413, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32600, message: 'Request body exceeds 16 MB limit' } }));
        try { req.destroy(); } catch (e) { debugSwallow('mcp.http.destroy', e); }
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => {
      if (tooLarge) return;
      let msg;
      try { msg = JSON.parse(Buffer.concat(chunks).toString('utf8').replace(/^\uFEFF/, '')); }
      catch {
        res.writeHead(400, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32700, message: 'Invalid JSON' } }));
        return;
      }
      if (!msg || typeof msg !== 'object' || Array.isArray(msg)) {
        res.writeHead(400, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32600, message: 'Invalid JSON-RPC payload' } }));
        return;
      }
      if (!sess) {
        if (msg.method !== 'initialize') {
          res.writeHead(400, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ jsonrpc: '2.0', id: msg.id ?? null, error: { code: -32600, message: 'Missing Mcp-Session-Id header' } }));
          return;
        }
        sweepIdleHttpSessions();
        const sid = crypto.randomBytes(12).toString('hex');
        sess = createSessionState(sid, true);
        httpSessions.set(sid, sess);
      }
      sess.lastActivity = Date.now();
      if (msg.id === undefined) {
        handle(msg, send, sess).catch((e) => debugSwallow('mcp.http.notify', e));
        res.writeHead(202, { 'Mcp-Session-Id': sess.id });
        res.end();
        return;
      }
      let replied = false;
      const postAbort = new AbortController();
      const abortOnDisconnect = () => {
        if (!res.writableEnded && !postAbort.signal.aborted) {
          postAbort.abort();
          abortSessionRequests(sess, String(msg.id));
        }
      };
      req.on('aborted', abortOnDisconnect);
      res.on('close', abortOnDisconnect);
      const responder = (payload) => {
        if (replied) return;
        replied = true;
        res.writeHead(200, { 'Content-Type': 'application/json', 'Mcp-Session-Id': sess.id });
        res.end(JSON.stringify(payload));
      };
      handle(msg, responder, sess, postAbort).catch((e) => fail(msg.id, -32603, e.message, responder));
    });
  });
  httpSweepTimer = setInterval(() => sweepIdleHttpSessions(), Math.min(60_000, HTTP_SESSION_IDLE_MS));
  httpSweepTimer.unref?.();
  server.listen(port, '127.0.0.1', () => {
    process.stderr.write(`[unitylab] MCP Streamable HTTP listening on http://127.0.0.1:${port}/mcp (Authorization: Bearer ${authToken})\n`);
  });
} else {
  const rl = readline.createInterface({ input: process.stdin });
  rl.on('line', (line) => {
    if (!line.trim()) return;
    let msg;
    try { msg = JSON.parse(line.replace(/^\uFEFF/, '')); } catch { return fail(null, -32700, 'Invalid JSON'); }
    if (!msg || typeof msg !== 'object' || Array.isArray(msg)) {
      return fail(null, -32600, 'Invalid JSON-RPC request');
    }
    handle(msg, send, stdioSession).catch((e) => {
      if (msg && msg.id !== undefined) fail(msg.id, -32603, e.message);
    });
  });
  rl.on('close', shutdownMcp);
}
