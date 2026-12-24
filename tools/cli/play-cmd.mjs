import fs from 'node:fs';
import path from 'node:path';
import { readStdin, bodyFromArgs } from './cli-helpers.mjs';
import {
  status, runCmd, shotPath, clearKeptPlay, withEditorTurn, resolveProject, compile, compileSummary,
  scenario, scenarioSummary, input, inputSummary, timeControl, timeSummary,
  uiSnapshot, uiSummary, hitTest, hitSummary, takeShot, shotSummary,
  probeProject, profile, profileSummary, spatialAudit, verifySuite, flightRecorder,
} from '../client.mjs';
import { setExitCode, resolveFromCwd } from '../reqctx.mjs';
import { debugSwallow } from '../debug-log.mjs';

export async function cmdPlay(args) {
  const project = await resolveProject(args.game);
  const scene = typeof args.scene === 'string' ? args.scene : args._[1];
  const frames = args.frames !== undefined ? Number(args.frames) : 2;
  await withEditorTurn(project, 'play', async () => {
    if ((await status(project, 3000))?.isPlaying) await runCmd(project, 'stop').catch((e) => debugSwallow('cli.play.stopFirst', e));
    const cr = await compile(project, { wait: true, ifChanged: true, strict: !!args.strict, analyze: args.analyze, noAnalyze: !!args['no-analyze'] });
    if (!cr.ok) {
      setExitCode(1);
      if (args.raw) console.log(JSON.stringify(cr, null, 2));
      else for (const [idx, l] of compileSummary(cr).entries()) console.log(idx === 0 ? `✘ ${l}` : l);
      return;
    }
    const r = await runCmd(project, 'play', { ...(scene ? { scene } : {}), ...(args.fresh ? { fresh: true } : {}) }, { frames });
    if (r.ok === false) setExitCode(1);
    else clearKeptPlay(project);
    if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
    if (!cr.unchanged) console.log(`  compile: ${compileSummary(cr)[0]}`);
    console.log(`${r.ok === false ? '✘' : '✔'} ${r.error || r.text || 'entered Play mode'}`);
  }, { detail: scene || null, enteredPlay: true });
}

export async function cmdStop(args) {
  const project = await resolveProject(args.game);
  const r = await runCmd(project, 'stop');
  if (r.ok === false) setExitCode(1);
  else clearKeptPlay(project);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(`${r.ok === false ? '✘' : '✔'} ${r.error || r.text || 'stopped Play mode'}`);
}

function parseRegionArg(v) {
  if (v === undefined || v === null || v === false) return undefined;
  if (Array.isArray(v)) return v;
  const s = String(v).trim();
  if (s.startsWith('[')) return JSON.parse(s);
  return s.split(',').map((x) => Number(x.trim()));
}

function parseBgArg(v) {
  if (v === undefined) return undefined;
  const s = String(v).trim();
  const hex = /^#([0-9a-f]{6}|[0-9a-f]{8})$/i.exec(s);
  if (hex) {
    const h = hex[1];
    const r = parseInt(h.slice(0, 2), 16) / 255;
    const g = parseInt(h.slice(2, 4), 16) / 255;
    const b = parseInt(h.slice(4, 6), 16) / 255;
    const a = h.length === 8 ? parseInt(h.slice(6, 8), 16) / 255 : 1;
    return [r, g, b, a];
  }
  return parseRegionArg(s);
}

function parseStripArg(v) {
  if (v === undefined || v === false) return undefined;
  if (v === true) return { frames: 4, interval: 10 };
  const s = String(v).trim();
  if (s.startsWith('{')) { try { return JSON.parse(s); } catch (e) { debugSwallow('cli.shot.stripJson', e); } }
  const nums = s.split(',').map((x) => Number(x.trim())).filter(Number.isFinite);
  if (nums.length >= 2) return { frames: nums[0], interval: nums[1], ...(nums[2] ? { cols: nums[2] } : {}) };
  if (nums.length === 1) return { frames: nums[0], interval: 10 };
  return { frames: 4, interval: 10 };
}

export async function cmdShot(args) {
  const project = await resolveProject(args.game);
  const rawOut = typeof args.out === 'string' ? args.out : args._[1];
  const needsPng = args.ref !== undefined || typeof args.golden === 'string';
  const rawFormat = typeof args.format === 'string' ? args.format.trim().toLowerCase() : undefined;
  const format = needsPng && (rawFormat === 'jpg' || rawFormat === 'jpeg') ? 'png' : rawFormat;
  const wantJpg = !needsPng && (format === 'jpg' || format === 'jpeg');
  const defaultOut = shotPath(project);
  const outFile = rawOut ? resolveFromCwd(rawOut) : (wantJpg ? defaultOut.replace(/\.png$/i, '.jpg') : defaultOut);
  const w = args.w !== undefined ? Number(args.w) : undefined;
  const h = args.h !== undefined ? Number(args.h) : undefined;
  const maxDimRaw = args['max-dim'] !== undefined ? args['max-dim'] : args.maxDim;
  const maxDim = maxDimRaw !== undefined ? Number(maxDimRaw) : undefined;
  const quality = args.quality !== undefined ? Number(args.quality) : undefined;
  const strip = parseStripArg(args.strip);
  const contactSheet = !!(args['contact-sheet'] || args.contactSheet);
  const angles = typeof args.angles === 'string' ? args.angles.split(',').map((s) => s.trim()).filter(Boolean) : undefined;
  const isUniversal = !!(args.mode || args.scene || args.prefab || args.path || args.root || args.camera || args.annotate || angles || args.pos || args['look-at'] || args.dist !== undefined || args.bg || args.debug || maxDim !== undefined || format || quality !== undefined || strip || contactSheet);
  const parseVec = (v) => (v === undefined ? undefined : parseRegionArg(v));
  const r = typeof args.object === 'string'
    ? await runCmd(project, 'shotscene', { scene: typeof args.scene === 'string' ? args.scene : undefined, object: args.object, out: outFile, w, h })
    : isUniversal
      ? await takeShot(project, {
        out: outFile, w, h, render: !!args.render, annotate: !!args.annotate, onlyInteractive: !!args['only-interactive'],
        ...(args.mode ? { mode: args.mode } : {}),
        ...(args.scene ? { scene: args.scene } : {}),
        ...(args.prefab ? { prefab: args.prefab } : {}),
        ...(args.path ? { path: args.path } : {}),
        ...(args.root ? { root: args.root } : {}),
        ...(args.camera ? { camera: args.camera } : {}),
        ...(angles ? { angles } : {}),
        ...(args.pos ? { pos: parseVec(args.pos) } : {}),
        ...(args['look-at'] ? { lookAt: parseVec(args['look-at']) } : {}),
        ...(args.dist !== undefined ? { dist: Number(args.dist) } : {}),
        ...(args.bg ? { bg: parseBgArg(args.bg) } : {}),
        ...(args.debug ? { debug: args.debug } : {}),
        ...(maxDim !== undefined ? { maxDim } : {}),
        ...(format ? { format } : {}),
        ...(quality !== undefined ? { quality } : {}),
        ...(strip ? { strip } : {}),
        ...(contactSheet ? { contactSheet: true } : {}),
      })
      : await runCmd(project, 'playshot', { out: outFile, w, h, render: !!args.render });
  if (r.ok === false) {
    setExitCode(1);
    if (args.raw) console.log(JSON.stringify(r, null, 2));
    else console.log(`✘ ${r.error || 'screenshot failed'}`);
    return;
  }
  const cleanShot = r.rawShot || r.shot;
  const sizeLabel = r.w ? ` (${r.w}x${r.h}${r.mode ? ', ' + r.mode : ''})` : '';
  if (needsPng && cleanShot && !/\.png$/i.test(cleanShot)) {
    setExitCode(1);
    const errMsg = 'ref/golden comparison requires a .png output file';
    if (args.raw) { console.log(JSON.stringify({ ...r, ok: false, error: errMsg }, null, 2)); return; }
    console.log(`✘ ${errMsg}`);
    return;
  }
  if (args.ref !== undefined) {
    const { compareRefPng, diffSummary: pngDiffSummary } = await import('../imagediff.mjs');
    const refFile = typeof args.ref === 'string' && args.ref.trim() ? resolveFromCwd(args.ref) : '';
    const diffOut = cleanShot.replace(/\.png$/i, '.diff.png');
    const overlayOut = args['no-overlay'] ? undefined : cleanShot.replace(/\.png$/i, '.overlay.png');
    const d = compareRefPng(cleanShot, refFile, {
      region: parseRegionArg(args.region),
      fit: typeof args.fit === 'string' ? args.fit : 'stretch',
      tolerance: args.tolerance !== undefined ? Number(args.tolerance) : 8,
      threshold: args.threshold !== undefined ? Number(args.threshold) : 0.002,
      diffOut,
      overlayOut,
    });
    if (!d.ok) setExitCode(1);
    if (args.raw) { console.log(JSON.stringify({ ...r, ok: !!d.ok, compare: d }, null, 2)); return; }
    console.log(`${d.ok ? '✔' : '✘'} ${r.shot}${sizeLabel}\n  compared with ${refFile || args.ref}: ${pngDiffSummary(d)}`);
    return;
  }
  if (typeof args.golden === 'string') {
    const { comparePng, diffSummary: pngDiffSummary } = await import('../imagediff.mjs');
    const golden = resolveFromCwd(args.golden);
    if (args.update || !fs.existsSync(golden)) {
      fs.mkdirSync(path.dirname(golden), { recursive: true });
      fs.copyFileSync(cleanShot, golden);
      if (args.raw) { console.log(JSON.stringify({ ...r, savedGolden: golden }, null, 2)); return; }
      console.log(`✔ ${r.shot}${sizeLabel}\n  saved as the reference image: ${golden}`);
      return;
    }
    const d = comparePng(cleanShot, golden, {
      tolerance: args.tolerance !== undefined ? Number(args.tolerance) : 8,
      threshold: args.threshold !== undefined ? Number(args.threshold) : 0.002,
      diffOut: cleanShot.replace(/\.png$/i, '.diff.png'),
    });
    if (!d.ok) setExitCode(1);
    if (args.raw) { console.log(JSON.stringify({ ...r, ok: !!d.ok, compare: d }, null, 2)); return; }
    console.log(`${d.ok ? '✔' : '✘'} ${r.shot}${sizeLabel}\n  compared with ${golden}: ${pngDiffSummary(d)}`);
    return;
  }
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  if (r.annotated || (Array.isArray(r.files) && r.files.length > 1)) {
    for (const l of shotSummary(r)) console.log(l);
  } else {
    console.log(`✔ ${r.shot}${sizeLabel}`);
  }
}

export async function cmdHit(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.at === undefined && body.path === undefined) {
    const raw = args._[1];
    try { body.at = JSON.parse(raw); } catch (e) { debugSwallow('cli.hit.at', e); body.at = raw; }
  }
  const r = await hitTest(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of hitSummary(r)) console.log(l);
}

export async function cmdInput(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  body.action = args._[1] || body.action || 'tap';
  const r = await input(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const [head, ...rest] = inputSummary(r);
  console.log((r.ok === false ? '' : '✔ ') + head);
  for (const l of rest) console.log(l);
}

export async function cmdTime(args) {
  const project = await resolveProject(args.game);
  const body = {};
  if (args.pause) body.pause = true;
  if (args.resume) body.pause = false;
  if (args.step) body.step = Number(args.step === true ? 1 : args.step);
  if (args.scale !== undefined) body.scale = Number(args.scale);
  if (args.fixed !== undefined) body.fixed = Number(args.fixed === true ? 60 : args.fixed);
  if (args.seed !== undefined) body.seed = Number(args.seed);
  if (args.hold !== undefined) body.hold = !(args.hold === false || args.hold === 'false');
  if (args.advance !== undefined) body.advance = Number(args.advance === true ? 1 : args.advance);
  const r = await timeControl(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(timeSummary(r).join('\n'));
}

export async function cmdUi(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  delete body.changes;
  const r = await uiSnapshot(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of uiSummary(r, { changes: !!args.changes, ...(args.max ? { max: Number(args.max) } : {}) })) console.log(l);
}

export async function cmdProbe(args) {
  const project = await resolveProject(args.game);
  const include = typeof args.include === 'string' ? args.include.split(',').map((s) => s.trim()).filter(Boolean) : undefined;
  const r = await probeProject(project, {
    ...(args.scene ? { scene: args.scene } : {}),
    ...(args.prefab ? { prefab: args.prefab } : {}),
    ...(args.asset ? { asset: args.asset } : {}),
    ...(args.path ? { path: args.path } : {}),
    ...(args.component ? { component: args.component } : {}),
    ...(args.root ? { root: args.root } : {}),
    ...(args.live ? { live: true } : {}),
    ...(include ? { include } : {}),
    ...(args.depth !== undefined ? { depth: Number(args.depth) } : {}),
    ...(args.maxNodes !== undefined ? { maxNodes: Number(args.maxNodes) } : {}),
  });
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text);
}

export async function cmdProfile(args) {
  const project = await resolveProject(args.game);
  const markers = typeof args.markers === 'string'
    ? (args.markers.trim().startsWith('[') ? JSON.parse(args.markers) : args.markers.split(',').map((s) => s.trim()).filter(Boolean))
    : undefined;
  const r = await profile(project, { frames: Number(args.frames) || 300, ...(markers?.length ? { markers } : {}) });
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of profileSummary(r)) console.log(l);
}

export async function cmdScenario(args) {
  const project = await resolveProject(args.game);
  const pos = args._.slice(1);
  let raw = null;
  let fileUsed = null;
  if (args.file === '-' || args.steps === '-' || (args.file === undefined && args.steps === undefined && pos.length === 1 && pos[0] === '-')) {
    raw = await readStdin('scenario');
  } else if (typeof args.file === 'string') {
    fileUsed = args.file;
    raw = fs.readFileSync(resolveFromCwd(args.file), 'utf8');
  } else if (typeof args.steps === 'string') {
    raw = args.steps;
  } else if (pos.length >= 1) {
    const candidate = pos[0];
    const resolvedCandidate = resolveFromCwd(candidate);
    if (fs.existsSync(resolvedCandidate)) {
      fileUsed = candidate;
      raw = fs.readFileSync(resolvedCandidate, 'utf8');
    } else if (/^\s*[\[{]/.test(candidate)) {
      raw = candidate;
    } else {
      throw new Error(`scenario file not found: ${candidate}`);
    }
  }
  if (!raw || !raw.trim()) {
    throw new Error(
      "need <steps.json>, --file <steps.json>, --steps '<json>' (PowerShell/bash single quotes), or scenario - (stdin, e.g. PowerShell @' ... '@ | node tools/unitylab.mjs scenario -)"
    );
  }
  let spec;
  try {
    spec = JSON.parse(raw.replace(/^\uFEFF/, ''));
  } catch (e) {
    throw new Error(
      `invalid scenario JSON (${e.message}). Hint: shell quoting often breaks --steps JSON; use single quotes --steps '[...]' (PowerShell/bash), pipe stdin to 'scenario -' (PowerShell @' ... '@ | node tools/unitylab.mjs scenario -), or pass scenario steps.json`
    );
  }
  const steps = Array.isArray(spec) ? spec : spec.steps;
  if (!Array.isArray(steps)) throw new Error('scenario JSON must be an array of steps or { "steps": [...] }');
  const fromArg = args.from !== undefined ? Number(args.from) : spec.from;
  const gameOpt = typeof args.game === 'string' ? ` --game "${args.game}"` : '';
  const resumeCmd = fileUsed
    ? `node tools/unitylab.mjs scenario "${fileUsed}"${gameOpt}`
    : `node tools/unitylab.mjs scenario <steps.json>${gameOpt}`;
  const r = await scenario(project, steps, {
    from: fromArg,
    keepPlaying: !!args['keep-playing'] || !!spec.keepPlaying,
    keepOnFail: !args['no-keep'] && args.keep !== false && args.keep !== 'false' && spec.keepOnFail !== false,
    keepMinutes: args['keep-minutes'] !== undefined ? args['keep-minutes'] : spec.keepMinutes,
    stopOnFail: !!args['stop-on-fail'] || !!spec.stopOnFail,
    stopOnError: !args.continue,
    logs: typeof args.logs === 'string' ? args.logs : spec.logs ?? 'error',
    autoShot: args['no-auto-shot'] ? false : spec.autoShot !== false,
    strict: !!args.strict || !!spec.strict,
    analyze: args.analyze ?? spec.analyze,
    noAnalyze: !!args['no-analyze'] || !!spec.noAnalyze,
    restartPlay: args['no-restart-play'] ? false : args['restart-play'] ? true : spec.restartPlay,
    reenable: !args['no-reenable'] && spec.reenable !== false,
    keepRunning: !args['no-keep-running'] && spec.keepRunning !== false,
    resumeCmd,
  });
  if (args.raw) console.log(JSON.stringify(r, null, 2));
  else for (const l of scenarioSummary(r)) console.log(l);
  if (!r.ok) setExitCode(1);
}

export async function cmdRecorder(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  const r = await flightRecorder(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw || !r.text) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text);
}

export async function cmdSpatial(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.mode === undefined) body.mode = args._[1];
  const r = await spatialAudit(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw || !r.text) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text);
}

export async function cmdVerify(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.mode === undefined) body.mode = args._[1];
  const r = await verifySuite(project, body);
  if (r.ok === false || r.passed === false) setExitCode(1);
  if (args.raw || !r.text) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text);
}

export async function cmdPlaycheck(args) {
  const project = await resolveProject(args.game);
  const { playcheck, playcheckSummary } = await import('../playcheck.mjs');
  const r = await playcheck(project, { scene: typeof args.scene === 'string' ? args.scene : undefined, seconds: Number(args.seconds) || 15 });
  if (!r.ok) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const [head, ...rest] = playcheckSummary(r);
  console.log(`${r.ok ? '✔' : '✘'} ${head}`);
  for (const l of rest) console.log(l);
}
