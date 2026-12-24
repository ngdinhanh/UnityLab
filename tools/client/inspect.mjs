// inspect.mjs — UI snapshot, input/time/hit, screenshots, probe, profiling, ref-check, Roslyn CodeIntel, SpatialAudit, VerifySuite & FlightRecorder.
import fs from 'node:fs';
import path from 'node:path';
import { debugSwallow } from '../debug-log.mjs';
import { writeJsonAtomic } from '../state-file.mjs';
import { currentSession, storeFor } from '../lab.mjs';
import { withSharedTurn } from '../shared.mjs';
import { isClientDisconnected, emitProgress } from '../reqctx.mjs';
import { plural, uiSummary, checkSummary, short, demangle } from './formatters.mjs';
import {
  isRepoInstall, missingHotPatchMessage, sleep, readJson, norm, reclaimStopPlay, call, dataDir, mppmClone, hasCap, status,
  evalStatus, waitStatusOrBridge, shotPath, waitForPngFile, runCmd, hotPost, hotCtx, hotDaemon, note, compile,
} from './core.mjs';

// ---------- input / time: AI tự chơi thử lúc Play ----------
// input: Unity xếp hàng các khung hình chuột giả (Runtime/SimPointer.cs, qua EventSystem) rồi trả ngay { frames, startFrame }; chờ chạy hết.
// -> { ok, action, frames, from, to, hitFrom, hitTo?, screen, waitMs }
export async function input(project, args = {}) {
  // phím / trục / safe area cho code đọc thẳng UnityEngine.Input / Screen.safeArea (Core/FakeInput.cs, thử nghiệm)
  if (['key', 'axis', 'safearea', 'unfake'].includes(args.action)) {
    const body = args.action === 'key' ? { key: args.key, mode: args.mode, frames: args.frames }
      : args.action === 'axis' ? { axis: args.axis ?? args.name, value: args.value ?? null }
        : args.action === 'safearea' ? { safeArea: args.rect ?? null } : { clear: true };
    const r = await call(project, 'fakeinput', { body, timeoutMs: 30000 });
    if (r.ok === false || args.action !== 'key' || (args.mode && args.mode !== 'press')) return { ...r, kind: 'fake', action: args.action };
    const until = r.frame + 1 + Math.max(1, args.frames || 2) + 1; // nhả xong
    const w = await waitStatusOrBridge(project, { minFrame: until, allowNotPlaying: true }, (s) => !s.isPlaying || s.frame >= until, { timeoutMs: 60000, intervalMs: 30 });
    return { ...r, kind: 'fake', action: 'key', ok: w.ok, ...(w.ok ? {} : { error: 'the key press did not finish (paused?)' }) };
  }
  args = withUiIds(project, args);
  const r = await call(project, 'input', { body: args, timeoutMs: 60000 });
  if (r.ok === false || r.startFrame === undefined || r.frames === undefined) return r;
  const t0 = Date.now();
  const targetFrame = r.startFrame + r.frames + 2;
  const w = await waitStatusOrBridge(project, { minFrame: targetFrame, allowNotPlaying: true }, (s) => !s.isPlaying || s.frame === undefined || s.frame >= targetFrame, { timeoutMs: 60000, intervalMs: 30 });
  if (!w.ok) return { ...r, ok: false, error: `input did not finish its ${plural(r.frames, 'frame')} within 60 s (paused? use time {step})` };
  return { ...r, waitMs: Date.now() - t0 };
}

// time { pause?, step?, scale? }: step n thì chờ tới khi chạy đủ n khung hình
export async function timeControl(project, args = {}, { timeoutMs = 60000 } = {}) {
  const r = await call(project, 'time', { body: args, timeoutMs: 30000 });
  if (r.ok === false || !(r.steps > 0)) return r;
  // bridge cũ không biết advance (steps = 0 ở trên); bridge mới tự dừng đúng khung đích (Core/Hold.cs), hỏi dày để không chờ thừa
  const targetFrame = r.frame + r.steps;
  const w = await waitStatusOrBridge(project, { minFrame: targetFrame, allowNotPlaying: true }, (s) => !s.isPlaying || s.frame >= targetFrame, { timeoutMs, intervalMs: args.advance ? 8 : 30 });
  return w.ok ? { ...r, frameAfter: w.status.frame } : { ...r, ok: false, error: `did not run all ${plural(r.steps, 'frame')}` };
}

// POST /hit: raycast debugger (chồng UI RaycastAll + chẩn đoán nguyên nhân che/tắt + physics raycast)
export async function hitTest(project, args = {}) {
  const resolved = withUiIds(project, args);
  return call(project, 'hit', { body: resolved, timeoutMs: 60000 });
}

// POST /shot: chụp ảnh đa năng (game | camera | sceneview | focus | prefab 3D/2D/UI), hỗ trợ annotate: true (Set-of-Mark #id),
// contactSheet: true (gộp đa góc vào 1 ảnh), và strip: { frames, interval?, cols?, tileW? } (chụp filmstrip đa khung hình trong Play).
export async function takeShot(project, args = {}) {
  const body = { ...args };
  const annotate = !!body.annotate;
  const onlyInteractive = !!body.onlyInteractive;
  const wantContactSheet = !!body.contactSheet;
  const stripCfg = body.strip && typeof body.strip === 'object' ? body.strip : null;
  const needsPng = annotate || wantContactSheet || !!stripCfg;
  let wantJpg = typeof body.format === 'string' && /^jpe?g$/i.test(body.format.trim());
  if (needsPng && wantJpg) {
    body.format = 'png';
    wantJpg = false;
  }
  if (!body.out) {
    const defOut = shotPath(project);
    body.out = wantJpg ? defOut.replace(/\.png$/i, '.jpg') : defOut;
  } else {
    body.out = norm(body.out);
  }
  delete body.annotate;
  delete body.onlyInteractive;
  delete body.contactSheet;
  delete body.strip;

  // Multi-frame temporal filmstrip capture -> 1 labeled contact-sheet PNG
  if (stripCfg) {
    const count = Math.max(2, Math.min(12, Number(stripCfg.frames) || 4));
    const interval = Math.max(1, Number(stripCfg.interval) || 10);
    const cols = Number(stripCfg.cols) || (count <= 4 ? 2 : 3);
    const tileW = Number(stripCfg.tileW) || 480;
    const tileH = Number(stripCfg.tileH) || 0;
    const baseOut = body.out;
    const bp = path.parse(baseOut);
    const hasImgExt = /\.(png|jpe?g)$/i.test(bp.ext);
    const stemPath = path.join(bp.dir, hasImgExt ? bp.name : bp.base);
    const sheetOut = /\.png$/i.test(bp.ext) ? baseOut : `${stemPath}.png`;
    const tiles = [];
    const tempFiles = [];
    const s0 = await status(project, 2000).catch(() => null);
    if (!s0?.isPlaying) return { ok: false, error: 'shot strip requires Play mode' };
    try {
      for (let fi = 0; fi < count; fi++) {
        if (fi > 0) {
          if (s0.held) {
            await timeControl(project, { advance: interval });
          } else {
            const cur = await status(project, 1500).catch(() => null);
            const targetFrame = (cur?.frame ?? 0) + interval;
            await waitStatusOrBridge(project, { minFrame: targetFrame }, (s) => !s.isPlaying || s.frame >= targetFrame, { timeoutMs: 15000, intervalMs: 30 });
          }
        }
        const st = await status(project, 1500).catch(() => null);
        const tf = `${stemPath}.f${fi}.png`;
        const single = await takeShot(project, { ...body, out: tf, format: 'png' });
        if (single.ok === false) return single;
        const frameNum = st?.frame ?? fi * interval;
        const tSec = typeof st?.gameTime === 'number' ? st.gameTime.toFixed(2) : (fi * interval / 60).toFixed(2);
        tiles.push({ file: single.rawShot || single.shot, label: `f${frameNum} ${tSec}s` });
        tempFiles.push(single.rawShot || single.shot);
      }
      const { composeContactSheet } = await import('../imagediff.mjs');
      const sheet = composeContactSheet(tiles, sheetOut, { cols, tileW, tileH });
      return {
        ok: true,
        mode: 'strip',
        shot: sheet.file,
        rawShot: sheet.file,
        file: sheet.file,
        written: true,
        w: sheet.width,
        h: sheet.height,
        frames: count,
        interval,
        text: `captured ${count}-frame filmstrip (interval ${interval}f, ${sheet.cols}x${sheet.rows}, ${sheet.width}x${sheet.height}) -> ${sheet.file}`,
      };
    } finally {
      for (const f of tempFiles) { try { if (f && f !== sheetOut) fs.unlinkSync(f); } catch (e) { debugSwallow('inspect.strip.unlink', e); } }
    }
  }

  let r;
  const isSpecialMode = !!(body.mode && body.mode !== 'game') || !!body.prefab || !!body.path || !!body.camera;
  if (isSpecialMode || hasCap(project, 'shot2')) {
    r = await call(project, 'shot', { body, timeoutMs: 120000 });
    if (r.ok !== false && r.written !== true && r.shot) {
      const sz = await waitForPngFile(r.shot, 5000);
      if (!(sz > 0)) return { ...r, ok: false, error: `no image ${r.shot} after 5 s (Game view not rendering? try render: true)` };
    }
  } else {
    r = await runCmd(project, 'playshot', body);
  }
  if (r.ok === false) return r;
  if (r.shot) r.rawShot = r.shot;
  // Optional contactSheet stitching for multi-angle captures
  if (wantContactSheet && Array.isArray(r.files) && r.files.length > 1 && r.files.every((f) => f?.file && /\.png$/i.test(f.file) && fs.existsSync(f.file))) {
    const { composeContactSheet } = await import('../imagediff.mjs');
    const cp = path.parse(r.shot || body.out);
    const cStem = path.join(cp.dir, /\.(png|jpe?g)$/i.test(cp.ext) ? cp.name : cp.base);
    const sheetOut = `${cStem}.sheet.png`;
    const sheet = composeContactSheet(
      r.files.map((f) => ({ file: f.file, label: f.angle || '' })),
      sheetOut,
      { cols: r.files.length <= 4 ? 2 : 3, tileW: Math.min(r.w || 512, 512) }
    );
    r.contactSheet = sheet.file;
    r.shot = sheet.file;
    r.rawShot = sheet.file;
    r.files = [{ angle: 'sheet', file: sheet.file }];
  }
  const is3dShot = body.mode === 'focus' || body.mode === 'sceneview' || body.mode === 'scene' || (body.mode === 'prefab' && r.kind === '3d');
  if (wantContactSheet && Array.isArray(r.files) && r.files.length > 1 && !r.contactSheet) {
    r.annotationWarning = (r.annotationWarning ? r.annotationWarning + '; ' : '') + 'contactSheet requires .png output files';
  }
  if (annotate && !is3dShot && r.shot && !/\.png$/i.test(r.shot)) {
    r.annotationWarning = (r.annotationWarning ? r.annotationWarning + '; ' : '') + 'annotate requires a .png output file';
  }
  if (annotate && !is3dShot && r.shot && /\.png$/i.test(r.shot) && fs.existsSync(r.shot)) {
    const uiArgs = {
      diff: false,
      ...(body.scene ? { scene: body.scene } : {}),
      ...(body.prefab ? { prefab: body.prefab } : {}),
      ...(body.root ? { root: body.root } : {}),
    };
    const ui = await uiSnapshot(project, uiArgs).catch(() => null);
    if (ui?.ok !== false && Array.isArray(ui?.items)) {
      const { annotatePng } = await import('../imagediff.mjs');
      const annOut = r.shot.replace(/\.png$/i, '.annotated.png');
      const ann = annotatePng(r.shot, ui.items, annOut, { onlyInteractive, screen: ui.screen, maxLabels: 30 });
      r.annotated = ann.file;
      r.annotationLegend = ann.legend;
      r.shot = ann.file;
      if (ui.screen && r.w && r.h) {
        const [sw, sh] = String(ui.screen).split(/x/i).map(Number);
        if (sw > 0 && sh > 0 && Math.abs((r.w / r.h) - (sw / sh)) > 0.08) {
          r.annotationWarning = `UI layout was measured at ${ui.screen} while shot rendered at ${r.w}x${r.h} (aspect differs — run gamesize [${r.w}, ${r.h}] first for pixel-exact boxes)`;
        }
      }
    }
  }
  return r;
}

// Multi-view read-only bundle (1 POST /batch trên bridge >= 0.9.9, fallback tuần tự trên 0.6.0)
export async function probeProject(project, a = {}) {
  const inc = Array.isArray(a.include) && a.include.length
    ? a.include
    : ['status', 'tree', ...(a.path || a.asset ? ['get'] : []), 'ui', 'logs'];
  const baseWhere = { ...(a.scene ? { scene: a.scene } : {}), ...(a.prefab ? { prefab: a.prefab } : {}), ...(a.asset ? { asset: a.asset } : {}) };
  const formatSection = (kind, r) => {
    if (!r || r.ok === false) return `## ${kind}\nERROR: ${r?.error || 'failed'}`;
    if (kind === 'status') {
      return `## status\nUnity ${r.unityVersion} · ${r.isPlaying ? 'Play' : 'Edit'} · scene ${r.activeScene || '?'} · screen ${r.screen || '?'} · compileErrors=${!!r.hasCompileErrors} · hotApplied=${r.hotApplied || 0}`;
    }
    if (kind === 'tree' || kind === 'get') return `## ${kind}\n${r.text}`;
    if (kind === 'ui') return `## ui\n${uiSummary(r, { max: 60 }).join('\n')}`;
    if (kind === 'check') return `## check\n${checkSummary(r).join('\n')}`;
    if (kind === 'spy') return `## spy\n${r.text || JSON.stringify(r)}`;
    if (kind === 'logs') {
      const lines = r.entries?.length ? r.entries.map((e) => `[${e.i}] ${e.type}: ${demangle(e.message)}`) : ['(no errors or warnings)'];
      return `## logs\n${lines.join('\n')}`;
    }
    return `## ${kind}\n${JSON.stringify(r)}`;
  };
  const ops = [];
  const kinds = [];
  for (const kind of inc) {
    if (kind === 'status') { ops.push({ cmd: 'status', body: {} }); kinds.push(kind); }
    else if (kind === 'tree') { ops.push({ cmd: 'tree', body: { ...baseWhere, ...(a.root ? { root: a.root } : {}), depth: a.depth ?? 6, maxNodes: a.maxNodes ?? 200 } }); kinds.push(kind); }
    else if (kind === 'get' && (a.path || a.asset)) { ops.push({ cmd: 'get', body: { ...baseWhere, ...(a.path ? { path: a.path } : {}), ...(a.component ? { component: a.component } : {}), ...(a.live ? { live: true } : {}), maxLines: 200 } }); kinds.push(kind); }
    else if (kind === 'ui') { ops.push({ cmd: 'ui', body: { ...(a.scene ? { scene: a.scene } : {}), ...(a.prefab ? { prefab: a.prefab } : {}), ...(a.root ? { root: a.root } : {}), max: 100 } }); kinds.push(kind); }
    else if (kind === 'check') { ops.push({ cmd: 'check', body: { ...baseWhere, ...(a.root ? { root: a.root } : {}), max: 80 } }); kinds.push(kind); }
    else if (kind === 'spy' && a.path) { ops.push({ cmd: 'spy', body: { ...baseWhere, path: a.path, ...(a.component ? { component: a.component } : {}) } }); kinds.push(kind); }
    else if (kind === 'logs') { ops.push({ cmd: 'logs', body: { types: 'error,warning', limit: 20 } }); kinds.push(kind); }
  }
  if (ops.length > 1 && hasCap(project, 'batch')) {
    const br = await call(project, 'batch', { body: { ops, continueOnError: true }, timeoutMs: 120000 }).catch(() => null);
    if (br && Array.isArray(br.results) && br.results.length === kinds.length) {
      const sections = kinds.map((k, idx) => formatSection(k, br.results[idx]));
      return { ok: true, batched: true, ms: br.ms, text: sections.join('\n\n') };
    }
  }
  const sections = [];
  for (let i = 0; i < kinds.length; i++) {
    const k = kinds[i];
    try {
      let r;
      if (k === 'status') r = await call(project, 'status', { timeoutMs: 10000 });
      else if (k === 'ui') r = await uiSnapshot(project, { ...ops[i].body, diff: false });
      else if (k === 'check') r = await checkRefs(project, ops[i].body);
      else r = await call(project, ops[i].cmd, { body: ops[i].body, timeoutMs: 120000 });
      sections.push(formatSection(k, r));
    } catch (e) {
      sections.push(`## ${k}\nERROR: ${e.message}`);
    }
  }
  return { ok: true, batched: false, text: sections.join('\n\n') };
}

// ---------- ui: ảnh chụp UI dạng chữ (Core/UiSnapshot.cs), so với lần chụp trước ----------
const uiFile = (project) => path.join(dataDir(project), `ui-last${currentSession() ? '-' + currentSession().id : ''}.json`);

export async function uiSnapshot(project, args = {}) {
  const { diff = true, ...body } = args;
  const r = await call(project, 'ui', { body, timeoutMs: 120000 });
  if (r.ok === false) return r;
  const prev = diff !== false ? readJson(uiFile(project), null) : null;
  if (diff !== false) {
    try {
      writeJsonAtomic(uiFile(project), r, { compact: true });
    } catch (e) {
      debugSwallow('inspect.uiSnapshot.writeLast', e);
    }
  }
  if (prev?.items && prev.screen === r.screen) r.diff = diffUi(prev.items, r.items);
  return r;
}

export function diffUi(a, b) {
  const A = new Map(a.map((x) => [x.id, x])), B = new Map(b.map((x) => [x.id, x]));
  const added = b.filter((x) => !A.has(x.id)), removed = a.filter((x) => !B.has(x.id)), changed = [];
  for (const x of b) {
    const o = A.get(x.id);
    if (!o) continue;
    const what = [];
    if ((o.text ?? '') !== (x.text ?? '')) what.push(`text "${o.text ?? ''}" -> "${x.text ?? ''}"`);
    if (JSON.stringify(o.rect) !== JSON.stringify(x.rect)) what.push(`rect ${o.rect.join(',')} -> ${x.rect.join(',')}`);
    if (!!o.interactable !== !!x.interactable) what.push(x.interactable ? 'now clickable' : 'no longer clickable');
    if ((o.covered ?? '') !== (x.covered ?? '')) what.push(x.covered ? `now covered by ${x.covered}` : 'no longer covered');
    if (!!o.off !== !!x.off) what.push(x.off ? 'hidden' : 'shown');
    if (what.length) changed.push({ id: x.id, path: x.path, what });
  }
  return { added, removed, changed };
}

export function withUiIds(project, args) {
  const keys = ['at', 'from', 'to', 'path'];
  if (!keys.some((k) => (typeof args[k] === 'string' && args[k].startsWith('#')) || (typeof args[k]?.path === 'string' && args[k].path.startsWith('#')))) return args;
  const last = readJson(uiFile(project), null);
  const byId = new Map((last?.items || []).map((x) => [x.id, x.path]));
  const map = (v) => {
    if (typeof v !== 'string' || !v.startsWith('#')) return v;
    const p = byId.get(v.slice(1));
    if (!p) throw new Error(`${v} is not in the last ui snapshot: call ui again`);
    return p;
  };
  const out = { ...args };
  for (const k of keys) {
    if (typeof out[k] === 'string') out[k] = map(out[k]);
    else if (out[k] && typeof out[k] === 'object' && !Array.isArray(out[k])) out[k] = { ...out[k], path: map(out[k].path) };
  }
  return out;
}

// ---------- profile: tóm tắt hiệu năng N khung hình lúc Play (Core/Profile.cs) ----------
export async function profile(project, opts = {}) {
  if (!storeFor(project)) {
    return withSharedTurn(
      {
        dataDirFn: dataDir,
        project,
        cmd: 'profile',
        detail: `${opts.frames || 300}f`,
        onReclaimPlay: () => reclaimStopPlay(project),
      },
      () => profileInner(project, opts)
    );
  }
  return profileInner(project, opts);
}

async function profileInner(project, { frames = 300, markers, timeoutMs = 300000 } = {}) {
  const body = { frames };
  if (Array.isArray(markers) && markers.length) body.markers = markers;
  const s = await call(project, 'profile', { body, timeoutMs: 30000 });
  if (s.ok === false) return s;
  const t0 = Date.now();
  if (typeof s.started === 'number' && hasCap(project, 'wait2')) {
    const targetFrame = s.started + Math.max(1, Number(frames) || 300);
    await waitStatusOrBridge(project, { minFrame: targetFrame, allowNotPlaying: true }, (st) => !st.isPlaying || st.frame >= targetFrame, { timeoutMs, intervalMs: 100, abortOnDisconnect: true });
    if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected', ms: Date.now() - t0 };
    const r0 = await call(project, 'profile', { body: { read: true }, timeoutMs: 30000 });
    if (r0.ok === false || r0.done) return { ...r0, ms: Date.now() - t0 };
  }
  for (;;) {
    if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected', ms: Date.now() - t0 };
    await sleep(50);
    if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected', ms: Date.now() - t0 };
    const r = await call(project, 'profile', { body: { read: true }, timeoutMs: 30000 });
    if (r.ok === false || r.done) return { ...r, ms: Date.now() - t0 };
    if (Date.now() - t0 > timeoutMs) return { ok: false, error: `only ${r.frames}/${r.want} frames ran in ${timeoutMs / 1000} s (paused?)` };
  }
}

// Kiểm tra dây nối hỏng / bỏ trống trên scene, prefab hoặc asset (POST /check -> Core/RefCheck.cs). Bridge cũ chưa có /check: báo rõ để người gọi chạy sync / publish.
export async function checkRefs(project, opts = {}) {
  const r = await call(project, 'check', { body: opts, timeoutMs: 610000 });
  const errMsg = String(r.error || r.message || '');
  if (r.ok === false && /unknown command '?check'?|không có lệnh '?check'?/i.test(errMsg)) {
    const st = await status(project, 2000).catch(() => null);
    const ver = st?.codeVersion ? ` (running ${st.codeVersion})` : '';
    return {
      ok: false,
      legacyBridge: true,
      error: isRepoInstall()
        ? `bridge in this game does not have the check command${ver}: run sync / publish`
        : `bridge in this project is outdated${ver} and does not have the check command: import the newer UnityLab.unitypackage in Unity`,
    };
  }
  if (r.ok === false && !r.error && r.message) return { ...r, error: r.message };
  return r;
}

// Kết quả edit (Core/Edit.cs) thành vài dòng chữ (CLI, MCP, scenario dùng chung)
// B17: compile (lệnh compile của CLI / MCP, không phải bước tự compile của scenario) không thấy đổi gì mà scene đang mở có <missing script>:
// script có đúng GUID nhưng Unity chưa nạp lớp thì bridge nhập lại (ForceUpdate) và compile chờ Unity biên dịch xong; còn lại thì báo GUID + nguyên nhân
// ngay trong kết quả compile (trước đây chỉ "no code changes", agent mất ~10 lượt tự dò AssetDatabase / MonoScript). Chỉ tốn một lần /check
// brokenOnly (vài ms trong Unity) và chỉ khi compile không làm gì.
export async function compileChecked(project, opts = {}) {
  const r = await compile(project, opts);
  const nothing = r.ok && !r.stalled && !r.background && !r.deferred && !r.restored && (r.unchanged || (r.hot === false && !r.compiled));
  if (!nothing) return r;
  const c = await call(project, 'check', { body: { brokenOnly: true, reimportUnloaded: true }, timeoutMs: 30000 }).catch(() => null);
  if (!c || c.ok === false) return r;
  if (c.reimported?.length) {
    const r2 = await compile(project, { ...opts, hot: false, wait: true });
    return { ...r2, reimportedScripts: c.reimported };
  }
  const missing = (c.broken || []).filter((x) => x.component === '<missing script>');
  if (!missing.length) return r;
  const lines = missing.slice(0, 5).map((x) => x.line);
  if (missing.length > 5) lines.push(`... and ${missing.length - 5} more <missing script> (run check for all)`);
  return { ...r, refWarnings: [...(r.refWarnings || []), ...lines] };
}

// C1: edit gắn component mà Unity chưa biên dịch (kiểu mới chỉ chạy từ bản vá nóng, hoặc .cs mới chưa compile) thì tự biên dịch đủ một lần
// rồi chạy lại edit. An toàn: edit là giao dịch, lỗi ở bất kỳ op nào thì mọi op trước đã hoàn tác và không lưu gì, nên chạy lại không làm hai lần.
const HOT_ONLY_TYPE_RE = /(\S+) is a new script running from a hot patch, not compiled by Unity yet/;
const NO_COMPONENT_RE = /no (?:component|ScriptableObject) (\S+) \(the (?:script|class) must be compiled/;

function sourceDeclaresClass(project, typeName) {
  const short = String(typeName).split('.').pop();
  if (!/^\w+$/.test(short)) return false;
  const re = new RegExp('\\bclass\\s+' + short + '\\b');
  let found = false;
  const walk = (dir, depth) => {
    if (found || depth > 12) return;
    let entries;
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (found) return;
      if (e.name.startsWith('.') || e.name.endsWith('~')) continue;
      const full = path.join(dir, e.name);
      if (e.isDirectory()) {
        if (depth === 1 && (e.name === 'UnityLab' || e.name === 'LabCode.PsdUiBridge')) continue;
        walk(full, depth + 1);
      } else if (e.name.endsWith('.cs')) {
        try { if (re.test(fs.readFileSync(full, 'utf8'))) found = true; } catch (e) { debugSwallow('inspect.declaresClass', e); }
      }
    }
  };
  walk(path.join(project, 'Assets'), 1);
  return found;
}

export async function editWithAutoCompile(project, body, { timeoutMs = 610000 } = {}) {
  const r = await call(project, 'edit', { body, timeoutMs });
  if (r?.ok !== false) return r;
  const msg = String(r.error || '');
  const hot = HOT_ONLY_TYPE_RE.exec(msg);
  const miss = hot ? null : NO_COMPONENT_RE.exec(msg);
  if (!hot && !(miss && sourceDeclaresClass(project, miss[1]))) return r;
  const typeName = (hot || miss)[1];
  const st = await status(project, 2000);
  if (st?.isPlaying) {
    return { ...r, error: `${msg} · Unity is in Play mode: stop Play, then run the same edit again (UnityLab then compiles ${typeName} for real automatically)` };
  }
  const c = await compile(project, { hot: false, wait: true });
  if (c?.ok === false) {
    return { ...r, error: `${msg} · tried a full compile so Unity knows ${typeName}, but it failed: ${(c.errors || [c.error]).filter(Boolean).slice(0, 3).join(' | ')}` };
  }
  const r2 = await call(project, 'edit', { body, timeoutMs });
  const note = `compiled for real first (${Math.round((c?.ms || 0) / 100) / 10} s) because ${typeName} ${hot ? 'was only hot-patched' : 'was not compiled by Unity yet'}`;
  return { ...r2, autoCompiled: { type: typeName, ms: c?.ms, note } };
}

// ---------- Roslyn Semantic Code Intelligence (HotPatch /sym, /xref, /unitymap, /impact, /audit) ----------
const CODE_INTEL_ENDPOINTS = { sym: 'sym', xref: 'xref', map: 'unitymap', unitymap: 'unitymap', impact: 'impact', audit: 'audit' };

export async function codeIntel(project, { action = 'sym', symbol, file, line, column, assembly, kind, max, analyze } = {}) {
  const act = String(action || 'sym').trim().toLowerCase();
  const ep = CODE_INTEL_ENDPOINTS[act];
  if (!ep) return { ok: false, error: `unknown code action "${action}" (expected sym, xref, map, impact, or audit)` };
  const t0 = Date.now();
  const clone = mppmClone(project);
  const mainProj = clone ? clone.main : project;
  const port = await hotDaemon(mainProj, { fast: true }).catch(() => 0) || await hotDaemon(mainProj);
  if (!port) return { ok: false, error: missingHotPatchMessage() };
  let key = 0;
  const s = await status(mainProj, 3000).catch(() => null);
  if (s?.processId) {
    evalStatus.set(mainProj, { s, at: Date.now() });
    key = s.processId * 1000000 + s.domain;
  } else {
    const cached = evalStatus.get(mainProj);
    if (cached && Date.now() - cached.at < 10000) {
      key = cached.s.processId * 1000000 + cached.s.domain;
    }
  }
  const payload = {
    domain: key,
    clientProject: norm(mainProj),
    ...(symbol ? { symbol: String(symbol) } : {}),
    ...(file ? { file: String(file) } : {}),
    ...(line !== undefined && line !== null ? { line: Number(line) } : {}),
    ...(column !== undefined && column !== null ? { column: Number(column) } : {}),
    ...(assembly ? { assembly: String(assembly) } : {}),
    ...(kind ? { kind: String(kind) } : {}),
    ...(analyze ? { analyze: String(analyze) } : {}),
    ...(max !== undefined && max !== null ? { max: Number(max) } : {}),
  };
  let r = await hotPost(port, ep, payload, 60000);
  if (r?.status === 'needctx') {
    const ctx = await hotCtx(mainProj);
    if (ctx.ok === false) return { ok: false, error: 'hotctx failed: ' + ctx.error };
    const sAfter = await status(mainProj, 3000).catch(() => null);
    if (sAfter?.processId) {
      evalStatus.set(mainProj, { s: sAfter, at: Date.now() });
      payload.domain = sAfter.processId * 1000000 + sAfter.domain;
    }
    r = await hotPost(port, ep, { ...payload, ctx }, 60000);
  }
  if (!r || r.ok === false) return { ok: false, error: r?.error || r?.status || 'code intelligence query failed', ms: Date.now() - t0 };

  // Fuse Unity YAML asset references onto /xref and /impact when the symbol lives in a .cs script
  const scriptFile = ep === 'xref' ? r.symbol?.location?.file : ep === 'impact' ? r.xref?.symbol?.location?.file : null;
  if (scriptFile && /\.cs$/i.test(scriptFile)) {
    try {
      const { refs } = await import('../refs.mjs');
      const yr = await refs(mainProj, { target: scriptFile, mode: 'users', limit: 30 });
      if (yr?.ok !== false && Array.isArray(yr?.items) && yr.items.length > 0) {
        r.yamlUsers = yr.items.map((it) => ({ asset: it.path || it.asset || String(it), count: it.count || 1 }));
      }
    } catch (e) { debugSwallow('inspect.codeIntel.refs', e); }
  }
  return { ...r, action: act, totalMs: Date.now() - t0 };
}

// ---------- Spatial Audit, Verify Suite & Flight Recorder ----------
export async function spatialAudit(project, args = {}) {
  return call(project, 'spatial', { body: { mode: 'frustum', ...args }, timeoutMs: 60000 });
}

export async function flightRecorder(project, args = {}) {
  return call(project, 'recorder', { body: { frames: 60, ...args }, timeoutMs: 30000 });
}

export async function verifySuite(project, args = {}) {
  const mode = String(args.mode || 'sanity').trim().toLowerCase();
  if (mode === 'recorder') return flightRecorder(project, args);
  const needsTurn = mode === 'fuzz' || mode === 'preflight' || mode === 'ui_sweep';
  if (needsTurn && !storeFor(project)) {
    return withSharedTurn(
      {
        dataDirFn: dataDir,
        project,
        cmd: 'verify',
        detail: mode,
        onReclaimPlay: () => reclaimStopPlay(project),
      },
      () => verifySuiteInner(project, args, mode)
    );
  }
  return verifySuiteInner(project, args, mode);
}

async function verifySuiteInner(project, args, mode) {
  if (mode === 'preflight') {
    return call(project, 'verify', { body: { ...args, mode: 'preflight' }, timeoutMs: 180000 });
  }
  if (mode === 'fuzz') {
    const start = await call(project, 'verify', { body: { ...args, mode: 'fuzz' }, timeoutMs: 30000 });
    if (start.ok === false || !start.started) return start;
    const cancelFuzz = () => call(project, 'verify', { body: { mode: 'fuzz', cancel: true }, timeoutMs: 10000 }).catch(() => null);
    const deadline = Date.now() + Math.max(30000, (Number(args.timeoutSec) || 120) * 1000);
    while (Date.now() < deadline) {
      if (isClientDisconnected()) {
        await cancelFuzz();
        return { ok: false, error: 'cancelled' };
      }
      await sleep(200);
      const poll = await call(project, 'verify', { body: { mode: 'fuzz', read: true }, timeoutMs: 30000 }).catch(() => null);
      if (!poll) continue;
      if (poll.stepsDone !== undefined && poll.totalSteps) emitProgress(poll.stepsDone, poll.totalSteps, `fuzz step ${poll.stepsDone}/${poll.totalSteps}`);
      if (poll.done) return poll;
    }
    await cancelFuzz();
    return { ok: false, error: 'verify fuzz timed out' };
  }
  if (mode === 'ui_sweep') {
    const resolutions = Array.isArray(args.resolutions) && args.resolutions.length
      ? args.resolutions
      : [[1920, 1080], [1080, 1920], [2340, 1080], [2048, 1536]];
    const wantShots = args.shots !== false;
    const reports = [];
    const tiles = [];
    const tempFiles = [];
    const baseOut = args.out ? norm(args.out) : shotPath(project);
    const uip = path.parse(baseOut);
    const uiHasExt = /\.(png|jpe?g)$/i.test(uip.ext);
    const uiStem = path.join(uip.dir, uiHasExt ? uip.name : uip.base);
    const sheetOut = /\.png$/i.test(uip.ext) ? baseOut : `${uiStem}.png`;
    const prevSt = await status(project, 2000).catch(() => null);
    const prevMatch = /^(\d+)x(\d+)$/i.exec(String(prevSt?.screen || ''));
    const prevW = prevMatch ? Number(prevMatch[1]) : 0;
    const prevH = prevMatch ? Number(prevMatch[2]) : 0;
    try {
      for (let i = 0; i < resolutions.length; i++) {
        const [w, h] = Array.isArray(resolutions[i]) ? resolutions[i] : [1920, 1080];
        emitProgress(i, resolutions.length, `ui_sweep ${w}x${h}`);
        await runCmd(project, 'gamesize', { w, h }).catch(() => null);
        await sleep(120);
        const r = await call(project, 'verify', { body: { mode: 'ui_sweep' }, timeoutMs: 30000 });
        reports.push({ w, h, passed: !!r.passed, issues: r.issues || {}, flaggedCount: (r.flagged || []).length, flagged: r.flagged || [] });
        if (wantShots) {
          const tf = `${uiStem}.ui_${w}x${h}.png`;
          const sh = await takeShot(project, { mode: 'game', out: tf, format: 'png' }).catch(() => null);
          if (sh?.ok !== false && (sh?.rawShot || sh?.shot)) {
            tiles.push({ file: sh.rawShot || sh.shot, label: `${w}x${h} ${r.passed ? 'OK' : `${(r.flagged || []).length}iss`}` });
            tempFiles.push(sh.rawShot || sh.shot);
          }
        }
      }
    } finally {
      if (prevW > 0 && prevH > 0) {
        await runCmd(project, 'gamesize', { w: prevW, h: prevH }).catch(() => null);
      }
    }
    let sheet = null;
    try {
      if (tiles.length > 0) {
        const { composeContactSheet } = await import('../imagediff.mjs');
        sheet = composeContactSheet(tiles, sheetOut, { cols: Math.min(2, tiles.length), tileW: 540 });
      }
    } finally {
      for (const f of tempFiles) { try { if (f && f !== sheetOut) fs.unlinkSync(f); } catch (e) { debugSwallow('inspect.sweep.unlink', e); } }
    }
    const allPassed = reports.every((x) => x.passed);
    const lines = [`ui_sweep (${reports.length} resolution(s)): ${allPassed ? 'PASS' : 'ISSUES FOUND'}`];
    for (const rep of reports) {
      const issStr = Object.entries(rep.issues).filter(([, v]) => Number(v) > 0).map(([k, v]) => `${k}=${v}`).join(', ');
      lines.push(`  ${rep.w}x${rep.h}: ${rep.passed ? 'OK' : issStr || `${rep.flaggedCount} flagged`}`);
    }
    if (sheet) lines.push(`  contactSheet: ${sheet.file} (${sheet.width}x${sheet.height})`);
    return {
      ok: true, mode: 'ui_sweep', passed: allPassed, reports,
      ...(prevW > 0 && prevH > 0 ? { restoredScreen: `${prevW}x${prevH}` } : {}),
      ...(sheet ? { shot: sheet.file, file: sheet.file, w: sheet.width, h: sheet.height } : {}),
      text: lines.join('\n'),
    };
  }
  return call(project, 'verify', { body: { ...args, mode }, timeoutMs: 60000 });
}
