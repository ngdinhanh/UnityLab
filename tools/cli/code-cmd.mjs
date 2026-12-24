import fs from 'node:fs';
import path from 'node:path';
import { isRepoInstall, isFrameWatchArgs, watchDebounceMs, readStdin, bodyFromArgs } from './cli-helpers.mjs';
import {
  readJson, call, status, resolveProject, compile, compileSummary, evaluate, runTests, testSummary,
  emptyLogsNote, editSummary, editWithAutoCompile, compileChecked, setSummary, checkRefs, checkSummary,
  hotDaemon, hotWarm, unityPids, dataDir, demangle, readableStack, watchValues, watchSummary,
  traceMethod, traceSummary, reloadAssets, reloadSummary, codeIntel, codeIntelSummary,
} from '../client.mjs';
import { setExitCode, writeOut, resolveFromCwd, reqCtx } from '../reqctx.mjs';
import { pidAlive } from '../state-file.mjs';
import { currentSession } from '../lab.mjs';
import { isLiveProjectWatchProcess } from '../orphan-workers.mjs';
import { debugSwallow } from '../debug-log.mjs';

export { watchDebounceMs };

export async function cmdCompile(args) {
  const project = await resolveProject(args.game);
  const r = await compileChecked(project, {
    timeoutMs: parseInt(args.timeout ?? '300', 10) * 1000,
    hot: !args['no-hot'], force: !!args['force-hot'], wait: !!args.wait, restartPlay: !!args['restart-play'], reenable: !args['no-reenable'],
    strict: !!args.strict, analyze: args.analyze, noAnalyze: !!args['no-analyze'], burstFallback: !!args['burst-fallback'],
  });
  if (!r.ok) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const [head, ...rest] = compileSummary(r);
  console.log(`${r.ok ? '✔' : '✘'} ${head}`);
  for (const l of rest) console.log(l);
}

export async function cmdWarm(args) {
  const project = await resolveProject(args.game);
  const port = await hotDaemon(project, { build: !args.quiet });
  if (!port) {
    if (args.quiet) return;
    throw new Error(isRepoInstall()
      ? 'could not start HotPatch (the repo version needs the .NET SDK to build tools/hotpatch)'
      : 'could not start HotPatch (it runs on the .NET runtime inside the Unity 6 Editor, or an installed .NET 6+ runtime from https://dotnet.microsoft.com/download)');
  }
  const warm = await hotWarm(project);
  if (!args.quiet) console.log(`✔ HotPatch running (port ${port})${warm ? ', warmed up' : '; Editor did not answer, not warmed up'}`);
}

export async function cmdWatch(args) {
  if (isFrameWatchArgs(args)) {
    const project = await resolveProject(args.game);
    const exprs = [...args._.slice(1)];
    if (typeof args.expr === 'string') exprs.push(args.expr);
    if (typeof args.exprs === 'string') {
      const s = args.exprs.trim();
      if (s.startsWith('[')) {
        const parsed = JSON.parse(s);
        if (!Array.isArray(parsed)) throw new Error('--exprs JSON must be an array of C# expression strings');
        exprs.push(...parsed.map(String));
      } else exprs.push(s);
    }
    const r = await watchValues(project, {
      exprs,
      frames: args.frames !== undefined ? Number(args.frames) : undefined,
      seconds: args.seconds !== undefined ? Number(args.seconds) : undefined,
      every: args.every !== undefined ? Number(args.every) : 1,
      until: typeof args.until === 'string' ? args.until : undefined,
      pause: !!args.pause,
      timeoutMs: args.timeout !== undefined ? Number(args.timeout) * 1000 : undefined,
    });
    if (args.raw) { console.log(JSON.stringify(r, null, 2)); }
    else for (const l of watchSummary(r)) console.log(l);
    if (r.ok === false) setExitCode(1);
    return;
  }
  const project = await resolveProject(args.game);
  const lock = path.join(dataDir(project), 'watch.json');
  const other = readJson(lock, null);
  if (other?.pid && other.pid !== process.pid && isLiveProjectWatchProcess(other.pid, project)) { console.log(`✔ already watching ${project} (PID ${other.pid})`); return; }
  fs.mkdirSync(path.dirname(lock), { recursive: true });
  fs.writeFileSync(lock, JSON.stringify({ pid: process.pid, unity: Number(args.pid) || 0, since: new Date().toISOString() }));
  const watchers = [];
  let timer = null, iv = null, running = null, again = false, stopped = false, resolveDone = null;
  const stop = () => {
    if (stopped) return;
    stopped = true;
    process.off('SIGINT', stop);
    process.off('SIGTERM', stop);
    if (timer) { clearTimeout(timer); timer = null; }
    if (iv) { clearInterval(iv); iv = null; }
    for (const w of watchers) { try { w.close(); } catch (e) { debugSwallow('cli.watch.close', e); } }
    watchers.length = 0;
    try { if (readJson(lock, null)?.pid === process.pid) fs.rmSync(lock, { force: true }); } catch (e) { debugSwallow('cli.watch.rmLock', e); }
    if (resolveDone) resolveDone();
    if (!reqCtx()?.writeStdout) process.exit(0);
  };
  process.on('SIGINT', stop);
  process.on('SIGTERM', stop);
  const debounceMs = watchDebounceMs(args);
  const schedule = () => { if (!stopped) { clearTimeout(timer); timer = setTimeout(run, debounceMs); } };
  const run = () => {
    if (stopped) return;
    if (running) { again = true; return; }
    running = compile(project, {})
      .then((r) => console.log(`${new Date().toISOString()} ${r.ok ? '✔' : '✘'} ${compileSummary(r)[0] || ''}`))
      .catch((e) => console.log(`${new Date().toISOString()} ✘ ${e.message}`))
      .finally(() => { running = null; if (again && !stopped) { again = false; schedule(); } });
  };
  for (const dir of ['Assets', 'Packages']) {
    const d = path.join(project, dir);
    if (!fs.existsSync(d)) continue;
    try {
      let w = null;
      const dropOne = () => {
        try { w?.close(); } catch (e) { debugSwallow('cli.watch.dropClose', e); }
        const idx = watchers.indexOf(w);
        if (idx >= 0) watchers.splice(idx, 1);
        if (!watchers.length) stop();
      };
      w = fs.watch(d, { recursive: true }, (ev, file) => {
        if (ev === 'rename' && !fs.existsSync(d)) { dropOne(); return; }
        if (!stopped && (!file || /\.(cs|asmdef|asmref|rsp)$/i.test(String(file)))) schedule();
      });
      w.on('error', dropOne);
      watchers.push(w);
    } catch (e) { debugSwallow('cli.watch.dirWatch', e); }
  }
  if (!watchers.length) { stop(); return; }
  console.log(`✔ watching ${project} (PID ${process.pid})`);
  iv = setInterval(() => {
    if (args.pid && !pidAlive(Number(args.pid))) stop();
    if (readJson(lock, null)?.pid !== process.pid) stop();
  }, 1000);
  await new Promise((r) => { resolveDone = r; });
}

export async function cmdTrace(args) {
  const project = await resolveProject(args.game);
  const method = (typeof args.method === 'string' ? args.method : args._.slice(1).join(' ')).trim();
  const wantArgs = !args['no-args'] && args.args !== false && args.args !== 'false';
  const r = await traceMethod(project, {
    method,
    frames: args.frames !== undefined ? Number(args.frames) : undefined,
    seconds: args.seconds !== undefined ? Number(args.seconds) : undefined,
    calls: args.calls !== undefined ? Number(args.calls) : undefined,
    args: wantArgs,
    expr: typeof args.expr === 'string' ? args.expr : undefined,
    max: args.max !== undefined ? Number(args.max) : 50,
    timeoutMs: args.timeout !== undefined ? Number(args.timeout) * 1000 : undefined,
  });
  if (args.raw) console.log(JSON.stringify(r, null, 2));
  else for (const l of traceSummary(r)) console.log(l);
  if (r.ok === false) setExitCode(1);
}

export async function cmdReload(args) {
  const project = await resolveProject(args.game);
  const what = args._[1];
  if (what && what !== 'spine' && what !== 'assets') throw new Error('usage: reload [assets|spine] [--paths Assets/a.shader,Assets/b.prefab] [--force]');
  const paths = typeof args.paths === 'string' ? args.paths.split(',').map((x) => x.trim()).filter(Boolean) : [];
  const r = await reloadAssets(project, { spine: what === 'spine', paths, force: !!args.force });
  if (args.raw) console.log(JSON.stringify(r, null, 2));
  else for (const l of reloadSummary(r)) console.log(l);
  if (r.ok === false) setExitCode(1);
}

export async function cmdHotstats(args) {
  const project = await resolveProject(args.game);
  const file = path.join(dataDir(project), 'hotpatch-stats.json');
  if (args.reset) { fs.rmSync(file, { force: true }); console.log('✔ hot reload stats cleared'); return; }
  const s = readJson(file, null);
  if (!s) { console.log('no hot reload stats yet (they start with the next compile)'); return; }
  const st = s.status || {};
  const total = Object.values(st).reduce((a, b) => a + b, 0);
  const pct = (n) => total ? ` (${Math.round((100 * (n || 0)) / total)}%)` : '';
  console.log(`hot reload since ${s.since}: ${total} compiles · hot-patched ${st.patch || 0}${pct(st.patch)} · restored ${st.restore || 0} · no change ${st.nochange || 0}` +
    ` · full compile ${st.fallback || 0}${pct(st.fallback)} · errors ${st.errors || 0}${pct(st.errors)}`);
  const reasons = Object.entries(s.reasons || {}).sort((a, b) => b[1].count - a[1].count).slice(0, Number(args.top) || 15);
  if (reasons.length) console.log('most common reasons for a full compile:');
  for (const [shape, r] of reasons) console.log(`  ${String(r.count).padStart(4)} × ${shape}\n         e.g. ${r.example}`);
}

export async function cmdEval(args) {
  const project = await resolveProject(args.game);
  const pos = args._.slice(1);
  let code;
  if (args.file === '-' || (args.file === undefined && pos.length === 1 && pos[0] === '-')) {
    code = await readStdin('eval');
  } else if (typeof args.file === 'string') {
    code = fs.readFileSync(resolveFromCwd(args.file), 'utf8').replace(/^\uFEFF/, '');
  } else {
    code = pos.join(' ');
  }
  if (!code.trim()) {
    throw new Error(
      "code required: eval 'return 1;' (PowerShell/bash single quotes), eval - (stdin, e.g. PowerShell @' ... '@ | node tools/unitylab.mjs eval -), or eval --file <file.cs>"
    );
  }
  const r = await evaluate(project, code);
  if (!r.ok) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  if (r.foreignCompileNote) console.log(`  note: ${r.foreignCompileNote}`);
  if (r.repairNote) console.log(`  ${r.repairNote}`);
  for (const l of r.logs || []) console.log(`  log: ${l}`);
  if (r.ok) console.log(r.result);
  else {
    console.log(`✘ ${demangle(r.error) || 'compile error'}`);
    for (const e of r.errors || []) console.log(`  ${e}`);
    if (r.stack) console.log(readableStack(project, r.stack).replace(/^/gm, '    '));
  }
  console.log(`-- ${r.type ?? ''} · ${r.ms} ms`);
}

export async function cmdTest(args) {
  const project = await resolveProject(args.game);
  if (args.init) {
    const { initTests, initTestsSummary } = await import('../testinit.mjs');
    const r = await initTests(project, {
      play: !!(args.play || args.mode === 'play'),
      gameAsmdef: typeof args['game-asmdef'] === 'string' ? args['game-asmdef'] : undefined,
      dir: typeof args.dir === 'string' ? args.dir : undefined,
    });
    if (args.raw) console.log(JSON.stringify(r, null, 2));
    else for (const l of initTestsSummary(r)) console.log(l);
    if (r.ok === false) setExitCode(1);
    return;
  }
  const r = await runTests(project, {
    mode: args.mode || 'edit', filter: args.filter, category: args.category, assembly: args.assembly, fresh: !!args.fresh,
    strict: !!args.strict, analyze: args.analyze, noAnalyze: !!args['no-analyze'],
    timeoutMs: parseInt(args.timeout ?? '600', 10) * 1000,
  });
  if (args.raw) console.log(JSON.stringify(r, null, 2));
  else for (const l of testSummary(r)) console.log(l);
  if (r.ok === false || r.failed || r.message) setExitCode(1);
}

export async function cmdCore(args) {
  const cmd = args._[0];
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  const r = await call(project, cmd, { body, timeoutMs: 610000 });
  if (!r.ok && cmd === 'set' && !args.raw) {
    for (const l of setSummary(r)) console.log(l);
    setExitCode(1);
    return;
  }
  if (args.raw || !r.ok) { console.log(JSON.stringify(r, null, 2)); if (!r.ok) setExitCode(1); return; }
  if (typeof r.text === 'string') { writeOut(r.text); return; }
  if (cmd === 'logs') {
    for (const e of r.entries) {
      console.log(`[${e.i}] ${e.type}: ${demangle(e.message)}${e.file ? `  (${e.file}${e.line ? `:${e.line}` : ''})` : ''}`);
      if (e.stack) console.log((/error|exception|assert/i.test(e.type) ? readableStack(project, e.stack) : demangle(e.stack)).replace(/^/gm, '    '));
    }
    if (r.entries.length === 0) console.log('(' + emptyLogsNote(r, body) + ')');
    console.log(`-- ${r.entries.length} lines · Console has ${r.total} · read more: --since ${r.next}${r.source === 'buffer' ? " · (bridge's own log buffer)" : ''}`);
    return;
  }
  if (cmd === 'set') {
    for (const c of r.changes) console.log(`  ${c}`);
    if (r.warnings?.lines?.length) for (const w of r.warnings.lines) console.log(`  ${w}`);
    console.log(`✔ ${r.saved}`);
    return;
  }
  console.log(JSON.stringify(r, null, 2));
}

export async function cmdEdit(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (body['new-scene'] !== undefined) { body.newScene = body['new-scene']; delete body['new-scene']; }
  if (body['build-settings'] !== undefined) { body.buildSettings = body['build-settings']; delete body['build-settings']; }
  delete body.file;
  const fromStdin = args.file === '-' || args.ops === '-';
  if (fromStdin) {
    delete body.ops;
    const spec = JSON.parse(await readStdin('edit --file'));
    Object.assign(body, Array.isArray(spec) ? { ops: spec } : spec);
  }
  if (body.ops && !Array.isArray(body.ops) && typeof body.ops === 'object') {
    const spec = body.ops;
    delete body.ops;
    Object.assign(body, spec);
  }
  if (typeof args.file === 'string' && !fromStdin) {
    const spec = JSON.parse(fs.readFileSync(resolveFromCwd(args.file), 'utf8').replace(/^\uFEFF/, ''));
    Object.assign(body, Array.isArray(spec) ? { ops: spec } : spec);
  }
  if ((body.newScene || body.buildSettings) && body.ops === undefined) body.ops = [];
  if (!Array.isArray(body.ops)) throw new Error("need --ops '<json array of operations>' or --file <ops.json>");
  const r = await editWithAutoCompile(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const lines = editSummary(r);
  if (r.ok !== false) console.log('✔ ' + lines.pop());
  for (const l of r.ok !== false ? lines.map((x) => '  ' + x) : lines) console.log(l);
}

export async function cmdCheck(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  delete body.strict;
  const pos = args._[1];
  if (pos && !body.scene && !body.prefab && !body.asset && !body.all) {
    if (pos === 'all') body.all = true;
    else if (/\.unity$/i.test(pos)) body.scene = pos;
    else if (/\.prefab$/i.test(pos)) body.prefab = pos;
    else body.asset = pos;
  }
  const r = await checkRefs(project, body);
  if (r.ok === false || (args.strict && (r.brokenCount > 0 || r.unassignedCount > 0))) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const lines = checkSummary(r);
  if (r.ok === false) {
    for (const l of lines) console.log(l);
    return;
  }
  const [head, ...rest] = lines;
  const mark = r.brokenCount > 0 ? '⚠' : '✔';
  console.log(`${mark} ${head}`);
  for (const l of rest) console.log(l);
}

export async function cmdCode(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.action === undefined) body.action = args._[1];
  if (args._[2] && body.symbol === undefined && body.file === undefined) {
    const a2 = String(args._[2]);
    if (a2.endsWith('.cs')) body.file = a2;
    else body.symbol = a2;
  }
  const r = await codeIntel(project, body);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of codeIntelSummary(r)) console.log(l);
}

export async function cmdSettings(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.section === undefined && !body.addTag && !body.removeTag && !body.setLayer && !body.addSortingLayer && !body.collision && !body.buildScenes && !body.render && !body.quality && !body.graphics && !body.time && !body.player) {
    body.section = args._[1];
  }
  const r = await call(project, 'settings', { body, timeoutMs: 30000 });
  if (r.ok === false) setExitCode(1);
  if (!args.raw && r.ok === false) { console.log(`✘ ${r.error || r.message || 'settings failed'}`); return; }
  console.log(JSON.stringify(r, null, 2));
}

export async function cmdSpy(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.path === undefined) body.path = args._[1];
  const r = await call(project, 'spy', { body, timeoutMs: 30000 });
  if (r.ok === false) setExitCode(1);
  if (args.raw || !r.text) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text.trimEnd());
}

export async function cmdEditor(args) {
  const project = await resolveProject(args.game);
  const body = bodyFromArgs(args);
  if (args._[1] && body.action === undefined) body.action = args._[1];
  if (args._[2] && body.path === undefined && body.asset === undefined) {
    if (String(args._[2]).startsWith('Assets/')) body.asset = args._[2];
    else body.path = args._[2];
  }
  const r = await call(project, 'editor', { body, timeoutMs: 30000 });
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  if (r.ok === false) { console.log(`✘ ${r.error || r.message || 'editor command failed'}`); return; }
  const detail = [
    r.target && `${r.target}${r.type ? ` (${r.type})` : ''}`,
    r.group && `group "${r.group}"`,
    typeof r.framed === 'boolean' && (r.framed ? 'framed' : 'no active SceneView'),
    typeof r.scenesSaved === 'boolean' && (r.scenesSaved ? 'scenes saved' : 'no dirty scenes'),
    Array.isArray(r.reloadedScenes) && r.reloadedScenes.length && `reloaded ${r.reloadedScenes.join(', ')}`,
    Array.isArray(r.skippedDirty) && r.skippedDirty.length && `skipped dirty: ${r.skippedDirty.join(', ')}`,
  ].filter(Boolean).join(' · ');
  console.log(`✔ editor ${r.action || body.action || ''}${detail ? ` · ${detail}` : ''}`.trim());
}

export async function cmdRefs(args) {
  const { refs, refsSummary } = await import('../refs.mjs');
  const project = currentSession()?.root ?? (await resolveProject(args.game));
  const target = args._.slice(1).join(' ') || args.target;
  const r = refs(project, { target, mode: args.uses ? 'uses' : 'users', limit: Number(args.limit) || 100 });
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of refsSummary(r)) console.log(l);
}

export async function cmdOverview(args) {
  const { projectOverview } = await import('../overview.mjs');
  const project = currentSession()?.root ?? (await resolveProject(args.game));
  const st = await status(project, 1500).catch((e) => { debugSwallow('cli.overview.status', e); return null; });
  const text = projectOverview(project, { full: !!args.full, editorStatus: st });
  if (args.raw) { console.log(JSON.stringify({ ok: true, project, text }, null, 2)); return; }
  console.log(text);
}

export async function cmdDialog(args) {
  const { listDialogs, pressDialog, dialogText } = await import('../dialogs.mjs');
  const project = await resolveProject(args.game);
  const pids = unityPids(project);
  if (!pids.length) throw new Error('no Unity process has this project open');
  if (typeof args.press === 'string') {
    const r = await pressDialog(pids, args.press, { title: typeof args.title === 'string' ? args.title : undefined });
    console.log(r.ok ? `✔ pressed "${args.press}" · ${dialogText(r.dialog)}` : `✘ ${r.error}`);
    for (const d of r.dialogs || []) console.log('  ' + dialogText(d));
    if (!r.ok) setExitCode(1);
    return;
  }
  const ds = await listDialogs(pids, { includeProgress: true });
  console.log(ds.length ? `${ds.length} dialog(s) open:` : 'no dialog is open');
  for (const d of ds) console.log('  ' + dialogText(d));
}
