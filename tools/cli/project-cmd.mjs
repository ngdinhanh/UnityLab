import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import {
  ROOT, INSTALLS, PKG_SRC, MIN_UNITY, sleep, readJson, norm, isUnityProject, isRepoInstall,
  pkgVersion, currentVersion, unityVersion, unityVersionOk, projectsFromArgs, installDirOf,
  installedVersion, sourceFor, syncCopy, removeInstall, gitHide, gitUnhide, waitReady, deploy, versionOfSource,
} from './cli-helpers.mjs';
import {
  call, status, resolveProject, compile, compileSummary, unityUp, unityDown, evaluate,
  unityRunning, workingProject, installDir, dataDir, sharedQueueStatus, sharedRelease,
} from '../client.mjs';
import { activeCompileErrors, classifyCompileErrors } from '../shared.mjs';
import { setExitCode, resolveFromCwd } from '../reqctx.mjs';
import { spawnCliServerInBackground } from '../cliserve.mjs';
import { stopRefWatchers } from '../refcheck.mjs';
import {
  sessionFor, labOf, saveLab, labEntryOfLab, gitInfo as repoInfo, git, labReport, listProcesses, listOrphanManagedImportWorkers,
  labConfig, setLabConfig, canAutoOpenSpare, holdLab, letGoLab, restoreLab, labSessions,
  readOpenSpares, updateOpenSpares, stopProjectImportWorkers, removeManagedDirSync,
} from '../lab.mjs';
import { pidAlive as isPidAliveNow, killVerified, hotPatchExpect, strandedClaimedSpares } from '../orphan-workers.mjs';
import { updateJson, unitylabHome } from '../state-file.mjs';
import { writeAgentDocs, removeAgentDocs } from '../agent-docs.mjs';
import { debugSwallow } from '../debug-log.mjs';

export async function cmdInstall(args) {
  if (args['non-interactive'] || args['no-prompt']) {
    process.env.UNITYLAB_NONINTERACTIVE = '1';
  }
  const projects = projectsFromArgs(args);
  if (!projects.length) throw new Error('No Unity project found.');
  const channel = args.dev ? 'dev' : args.pin ? `pin:${args.pin}` : 'current';
  const src = sourceFor(channel);
  if (!fs.existsSync(src)) throw new Error(`${src} does not exist.`);
  const want = channel === 'dev' ? null : versionOfSource(src);

  for (const project of projects) {
    const v = unityVersion(project);
    try {
      if (!unityVersionOk(v)) throw new Error(`Unity ${v} is older than ${MIN_UNITY.join('.')}`);
      const gitNote = gitHide(project);
      const r = await deploy(project, src, want);
      updateJson(INSTALLS, (cur) => { cur[project] = { channel, installedAt: new Date().toISOString() }; }, {});
      if (!r.ok && !r.unverified) setExitCode(1);
      console.log(`${r.ok ? '✔' : r.unverified ? '?' : '✘'} ${project}\n    Unity ${v} · ${channel} · ${gitNote} · ${r.ok ? r.note : r.reason}`);
      if (!args['no-agent-docs']) {
        try {
          const d = writeAgentDocs(project, path.join(ROOT, 'tools', 'unitylab.mjs'));
          console.log(`    AI agents: ${d.changed.filter((c) => /\.md$/.test(c)).length ? 'UnityLab section in ' + d.changed.filter((c) => /\.md$/.test(c)).join(', ') + ' at ' + d.root : 'AGENTS.md / CLAUDE.md already up to date'} · launcher ${d.launchers.join(', ')} (hidden from git)`);
        } catch (e) { console.log(`    AI agents: could not write the agent instructions: ${e.message}`); }
      }
    } catch (e) {
      setExitCode(1);
      console.log(`✘ ${project}\n    ${e.message}`);
    }
  }
}

export async function cmdSync(args) {
  const installs = readJson(INSTALLS, {});
  const projects = args.game || args.scan ? projectsFromArgs(args) : Object.keys(installs);
  for (const project of projects) {
    const info = installs[project];
    if (!info) { console.log(`· ${project}: not installed, skipped`); continue; }
    const src = sourceFor(info.channel);
    const r = await deploy(project, src, info.channel === 'dev' ? null : versionOfSource(src));
    if (!r.ok && !r.unverified) setExitCode(1);
    console.log(`${r.ok ? '✔' : r.unverified ? '?' : '✘'} ${project}: ${r.ok ? r.note : r.reason}`);
  }
}

export function cmdAgents(args) {
  const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
  for (const project of projectsFromArgs(args)) {
    if (args.remove) {
      const rm = removeAgentDocs(project);
      console.log(`✔ ${project}: ${rm.length ? 'removed UnityLab from ' + rm.join(', ') : 'nothing to remove'}`);
      continue;
    }
    gitHide(project, { onlyLaunchers: true });
    const ign = path.join(installDirOf(project), '.ignore');
    if (fs.existsSync(installDirOf(project)) && !fs.existsSync(ign)) {
      try { fs.writeFileSync(ign, '# UnityLab: tool folder, not game code. Search tools that honor .ignore (ripgrep, fd) skip it.\n# Use the CLI help instead of reading these sources: node <UnityLab>/tools/unitylab.mjs help <command>\n*\n'); } catch (e) { debugSwallow('cli.agents.ignore', e); }
    }
    const d = writeAgentDocs(project, cli, { refreshOnly: !!args['refresh-only'] });
    if (!d) { console.log(`· ${project}: agent instructions were never written here (refresh only), skipped`); continue; }
    const md = d.changed.filter((c) => /\.md$/.test(c));
    console.log(`✔ ${project}\n    AI agents: ${md.length ? 'UnityLab section in ' + md.join(', ') + ' at ' + d.root : 'AGENTS.md / CLAUDE.md already up to date'} · launcher ${d.launchers.join(', ')} (hidden from git)`);
  }
}

export function cmdUninstall(args) {
  for (const project of projectsFromArgs(args)) {
    stopRefWatchers(project);
    try { const rm = removeAgentDocs(project); if (rm.length) console.log(`  AI agents: removed UnityLab from ${rm.join(', ')}`); } catch (e) { debugSwallow('cli.uninstall.agentDocs', e); }
    removeInstall(project);
    gitUnhide(project);
    updateJson(INSTALLS, (cur) => { delete cur[project]; }, {});
    console.log(`✔ Removed from ${project} (an open Editor drops the bridge on its next refresh)`);
  }
}

export async function cmdStatus(args) {
  let projects = projectsFromArgs(args, { fallbackToInstalled: true });
  if (!projects.length) {
    const wp = workingProject();
    if (wp) projects = [wp];
  }
  const installs = readJson(INSTALLS, {});
  if (isRepoInstall()) {
    const cur = currentVersion();
    console.log(`Current release: ${cur ?? '(none yet)'}\n`);
  } else {
    let toolVer = '';
    try { toolVer = fs.readFileSync(path.join(ROOT, 'version.txt'), 'utf8').trim(); } catch (e) { debugSwallow('cli.status.versionTxt', e); toolVer = pkgVersion() || ''; }
    console.log(`UnityLab tools: ${toolVer || 'installed'} (${ROOT})\n`);
  }
  const cur = isRepoInstall() ? currentVersion() : null;
  const rows = await Promise.all(projects.map(async (project) => {
    const ver = installedVersion(project);
    const s = ver ? await status(project, 3000) : null;
    return { project, ver, s };
  }));
  for (const { project, ver, s } of rows) {
    const channel = installs[project]?.channel ?? (ver ? (isRepoInstall() ? '?' : 'package') : null);
    let state = 'not installed';
    if (ver && !s) state = 'Editor closed or busy';
    let foreignNote = '';
    if (ver) {
      const errs = activeCompileErrors(dataDir, project, s);
      if (errs.length) {
        const cls = classifyCompileErrors(dataDir, project, errs);
        if (cls.anyForeign) foreignNote = `\n    note: ${cls.summaryNote}`;
      }
    }
    if (s) {
      const idleSuffix = s.batchMode && Number(s.idleDownMin) > 0
        ? `, auto-down ${Math.ceil(Math.max(0, Number(s.idleRemainingSec ?? s.idleDownMin * 60)) / 60)}m`
        : '';
      state = `Editor open (PID ${s.processId}${s.batchMode ? `, batchmode${idleSuffix}` : ''}) · running code ${s.codeVersion}` +
        (s.paused ? ' · PAUSED (AI commands paused by user)' : '') +
        (s.isCompiling ? ' · compiling' : '') + (s.hasCompileErrors ? (foreignNote ? ' · HAS COMPILE ERRORS (not from your changes)' : ' · HAS COMPILE ERRORS') : '');
    }
    const stale = channel === 'current' && cur && ver !== cur ? ` (outdated, run sync to update to ${cur})` : '';
    console.log(`${project}\n    ${ver ? `${channel} · copied ${ver}${stale}` : '-'} · ${state}${foreignNote}`);
  }
}

export async function cmdWait(args) {
  const project = await resolveProject(args.game);
  const timeoutMs = parseInt(args.timeout ?? '300', 10) * 1000;
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs && !(await status(project, 3000))) await sleep(2000);
  const left = Math.max(1000, timeoutMs - (Date.now() - t0));
  const r = await waitReady(project, { timeoutMs: left, busyMs: left });
  if (!r.ok) throw new Error(`Editor not ready: ${r.reason}`);
  console.log(`✔ Editor ready · bridge ${r.status.codeVersion} · Unity ${r.status.unityVersion}`);
}

export async function cmdCall(args) {
  const project = await resolveProject(args.game);
  const cmd = args._[1];
  if (!cmd) throw new Error('Need a command name, e.g.: call status [--game <project>]');
  const body = typeof args.json === 'string' ? JSON.parse(args.json) : undefined;
  const res = await call(project, cmd, { method: cmd === 'status' ? 'GET' : 'POST', timeoutMs: 610000, body });
  if (res?.ok === false) setExitCode(1);
  console.log(JSON.stringify(res, null, 2));
}

export async function cmdNew(args) {
  const { newProject, newSummary, prepareSpare } = await import('../newproject.mjs');
  const log = args.raw ? undefined : (m) => console.log('  ' + m);
  if (args['prepare-spare']) {
    const ver = typeof args['prepare-spare'] === 'string' ? args['prepare-spare'] : undefined;
    const r = await prepareSpare(ver, {
      dev: !!args.dev,
      pin: args.pin,
      warm: args.warm !== 'false',
      open: !!(args.open || args['keep-open-spare']),
      autoOpen: !!args['auto-open'],
      fullPackages: !!args['full-packages'],
      log,
    });
    if (r?.ok === false) setExitCode(1);
    if (args.raw) console.log(JSON.stringify(r, null, 2));
    return;
  }
  const folder = args._[1] || args.game;
  const keepOpenSpare = args['keep-open-spare'] ? true : args['no-open-spare'] ? false : undefined;
  const r = await newProject(folder, {
    name: typeof args.name === 'string' ? args.name : undefined,
    unity: typeof args.unity === 'string' ? args.unity : undefined,
    dev: !!args.dev,
    pin: typeof args.pin === 'string' ? args.pin : undefined,
    up: !args['no-up'],
    fullPackages: !!args['full-packages'],
    keepOpenSpare,
    useOpenSpare: !args['no-open-spare'],
    prepareSpareBg: !args['no-spare'],
    rebuildTemplate: !!args['rebuild-template'],
    timeoutMs: parseInt(args.timeout ?? '600', 10) * 1000,
    log,
  });
  if (r?.ok === false) setExitCode(1);
  if (r.ok && r.project && !args['no-serve']) spawnCliServerInBackground(r.project);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of newSummary(r)) console.log(l);
}

export async function cmdUp(args) {
  const project = await resolveProject(args.game);
  const idleMin = args.idle !== undefined ? Number(args.idle) : undefined;
  const r = await unityUp(project, {
    timeoutMs: parseInt(args.timeout ?? '600', 10) * 1000,
    log: (m) => console.log('  ' + m),
    release: !!args.release,
    ...(idleMin !== undefined && Number.isFinite(idleMin) ? { idleMin } : {}),
  });
  if (!args['no-serve']) spawnCliServerInBackground(project);
  const s = r.status;
  const idleNote = s.batchMode && Number(s.idleDownMin) > 0 ? ` · auto-down ${s.idleDownMin}m` : '';
  console.log(`✔ ${r.started ? 'started' : 'already running'} · bridge ${s.codeVersion} · Unity ${s.unityVersion}${s.batchMode ? ' · headless' : ' · with UI'}${idleNote}${s.codeOptimization ? ' · ' + s.codeOptimization : ''} · ${Math.round(r.ms / 1000)} s`);
}

export async function cmdDown(args) {
  const project = await resolveProject(args.game);
  const r = await unityDown(project, { ifHeadless: !!args['if-headless'] });
  const wantReplenish = !args['no-open-spare'] && (
    args['keep-open-spare'] ||
    labConfig().openSpare === true ||
    (r.finalized && canAutoOpenSpare())
  );
  if (r.ok && wantReplenish && isUnityProject(project)) {
    const { spawnSpareInBackground } = await import('../newproject.mjs');
    const ch = readJson(INSTALLS, {})[project]?.channel;
    spawnSpareInBackground(unityVersion(project), {
      dev: ch === 'dev',
      pin: ch?.startsWith('pin:') ? ch.slice(4) : undefined,
      open: true,
      autoOpen: !args['keep-open-spare'] && labConfig().openSpare !== true,
    });
  }
  if (!r.ok) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(`${r.ok ? '✔' : '✘'} ${r.note}`);
}

export async function cmdWorker(args) {
  const { workerUp, workerDown, workerRemove, workerList, workerSummary, sourceOf } = await import('../worker.mjs');
  const source = sourceOf(await resolveProject(args.game));
  const action = args._[1] || 'list';
  const name = typeof args.name === 'string' ? args.name : 'w1';
  let r;
  if (action === 'up') r = { source, ...(await workerUp(source, name, { importFresh: !!args.import, timeoutMs: parseInt(args.timeout ?? '600', 10) * 1000, log: (m) => console.log('  ' + m) })) };
  else if (action === 'down') r = await workerDown(source, name);
  else if (action === 'rm') r = await workerRemove(source, name);
  else if (action === 'list') r = { source, workers: await workerList(source) };
  else throw new Error(`unknown action "${action}": worker up | down | list | rm`);
  if (r.ok === false) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  const [head, ...rest] = workerSummary(r);
  console.log(`${r.ok === false ? '✘' : '✔'} ${head}`);
  for (const l of rest) console.log(l);
}

function labMain(args) {
  const p = args.game ? norm(args.game) : workingProject();
  if (!p) throw new Error('Need --game <main project> (or run inside the game folder)');
  const s = sessionFor(p);
  if (s) return s.noLab ? s.main : s.entry.main;
  return labEntryOfLab(p)?.main ?? p;
}

export async function cmdLab(args) {
  const action = args._[1] || 'status';
  if (action === 'status') { for (const l of await labReport()) console.log(l); return; }
  if (action === 'ps') {
    const list = listProcesses();
    const orphans = listOrphanManagedImportWorkers();
    if (!list.length && !orphans.length) console.log('no headless Unity started by UnityLab is running');
    for (const x of list) console.log(`PID ${x.pid} · ${x.role} · ${x.project}${x.session ? ' · session ' + x.session : ''} · ${x.mb ?? '?'} MB · since ${x.started}`);
    for (const w of orphans) console.log(`PID ${w.pid} · ${w.role} (${w.workerName}, parent PID ${w.ppid} ${w.reason === 'parent-pid-reused' ? 'reused' : 'exited'}) · ${w.project} · ${w.mb ?? '?'} MB`);
    for (const s of strandedClaimedSpares(path.join(unitylabHome(), 'spares'))) {
      console.log(`⚠ kept ${s.dir}: it holds the files of ${s.project || 'a project'} (handed over ${s.at || '?'}), but that path no longer points to it (renamed or moved before "down"?). UnityLab never deletes it: move it back to ${s.project || 'the project path'} or delete it by hand`);
    }
    console.log(`limit: ${labConfig().maxEditors} headless Editors (lab config --max N)`);
    return;
  }
  if (action === 'config') {
    const patch = {};
    if (args.max !== undefined) patch.maxEditors = parseInt(args.max, 10);
    if (args['open-spare'] !== undefined) {
      const v = String(args['open-spare']).toLowerCase();
      patch.openSpare = v === 'auto' ? 'auto' : (args['open-spare'] === true || v === 'true' || v === '1');
    }
    const c = Object.keys(patch).length ? setLabConfig(patch) : labConfig();
    console.log(JSON.stringify(c, null, 2));
    return;
  }
  if (action === 'kill') {
    const which = args._[2];
    if (!which) throw new Error('lab kill <pid> | lab kill all');
    const list = listProcesses({ ram: false }).filter((x) => which === 'all' || String(x.pid) === String(which));
    const orphans = listOrphanManagedImportWorkers({ ram: false }).filter((w) => which === 'all' || String(w.pid) === String(which));
    if (!list.length && !orphans.length) throw new Error(`no headless Unity started by UnityLab with PID ${which} (lab ps)`);
    const stoppedProjects = new Set();
    for (const x of list) {
      stoppedProjects.add(norm(x.project).toLowerCase());
      const r = await unityDown(x.project).catch((e) => ({ ok: false, note: e.message }));
      if (!r.ok) {
        try {
          const kv = killVerified([x], { name: 'Unity.exe', project: x.project });
          if (!kv.killed.length) throw new Error(kv.skipped[0]?.reason || 'not the Unity process recorded for this project');
          stopProjectImportWorkers(x.project, { stoppedEditorPids: [x.pid] });
          let note = 'killed (did not answer quit)';
          if (path.basename(x.project).toLowerCase().startsWith('open-') && fs.existsSync(x.project)) {
            const rm = removeManagedDirSync(x.project, { stoppedEditorPids: [x.pid] });
            if (!rm.ok) note += ` · warning: ${rm.error}`;
          }
          r.note = note;
          r.ok = true;
        } catch (e) { debugSwallow('cli.lab.kill', e); }
      } else if (x.role === 'spare' && path.basename(x.project).toLowerCase().startsWith('open-') && fs.existsSync(x.project)) {
        const rm = removeManagedDirSync(x.project, { stoppedEditorPids: [x.pid] });
        updateOpenSpares((st) => {
          for (const [ver, info] of Object.entries(st.idle)) {
            if (info?.pid === x.pid || norm(info?.realPath || '').toLowerCase() === norm(x.project).toLowerCase()) delete st.idle[ver];
          }
        });
        if (!rm.ok) r.note += ` · warning: ${rm.error}`;
      }
      if (!r.ok) setExitCode(1);
      console.log(`${r.ok ? '✔' : '✘'} PID ${x.pid} ${x.role} ${x.project}: ${r.note}`);
    }
    for (const w of orphans) {
      if (stoppedProjects.has(norm(w.project).toLowerCase()) && !isPidAliveNow(w.pid)) continue;
      stopProjectImportWorkers(w.project);
      const ok = !isPidAliveNow(w.pid);
      let note = ok ? 'orphan import worker stopped' : `orphan import worker could not be stopped (PID ${w.pid})`;
      if (ok && path.basename(w.project).toLowerCase().startsWith('open-') && fs.existsSync(w.project)) {
        const st = readOpenSpares();
        const inUse = Object.values(st.idle).some((i) => norm(i?.realPath || '').toLowerCase() === norm(w.project).toLowerCase() && isPidAliveNow(i?.pid)) ||
          Object.values(st.junctions).some((j) => norm(j?.realPath || '').toLowerCase() === norm(w.project).toLowerCase() && (isPidAliveNow(j?.pid) || fs.existsSync(j?.project || '')));
        if (!inUse) {
          const rm = removeManagedDirSync(w.project);
          if (!rm.ok) note += ` · warning: ${rm.error}`;
          else note += ` · removed orphan folder ${w.project}`;
        }
      }
      if (!ok) setExitCode(1);
      console.log(`${ok ? '✔' : '✘'} PID ${w.pid} ${w.role} ${w.project}: ${note}`);
    }
    return;
  }
  const main = labMain(args);
  if (action === 'create') return labCreate(main, args);
  const e = labOf(main);
  if (!e) throw new Error(`${main} has no lab yet: node tools/unitylab.mjs lab create --game "${main}"`);
  if (action === 'up') {
    const r = await unityUp(e.lab, { timeoutMs: parseInt(args.timeout ?? '1200', 10) * 1000, log: (m) => console.log('  ' + m) });
    console.log(`✔ lab ${r.started ? 'started' : 'already running'} · ${e.lab} · bridge ${r.status.codeVersion} · ${Math.round(r.ms / 1000)} s`);
    await labRecompile(e.lab, e.labTop);
  } else if (action === 'down') {
    const r = await unityDown(e.lab);
    if (!r.ok) setExitCode(1);
    console.log(`${r.ok ? '✔' : '✘'} ${r.note}`);
  } else if (action === 'sync') await labSync(e, args);
  else if (action === 'new') await labNew(e, args._[2], args);
  else if (action === 'done') {
    const dir = args._[2] ? norm(args._[2]) : null;
    const dirL = dir ? dir.toLowerCase() : '';
    const x = labSessions(e).find((s) => {
      if (!dirL) return false;
      const rootL = norm(s.root).toLowerCase();
      return rootL === dirL || rootL.startsWith(dirL + path.sep);
    });
    if (!x) throw new Error(`lab done <worktree folder>: not a session of this lab (lab sessions)`);
    const data = path.join(e.lab, 'Library', 'UnityLab', 'lab', 'sessions', x.id);
    const st = readJson(path.join(data, 'hotpatch.json'), null);
    if (st?.pid) { killVerified([st], hotPatchExpect(data), { tree: false }); await sleep(500); }
    stopRefWatchers(x.root);
    stopRefWatchers(x.top);
    git(e.top, ['worktree', 'remove', ...(args.force ? ['--force'] : []), x.top]);
    fs.rmSync(data, { recursive: true, force: true });
    console.log(`✔ removed worktree ${x.top} and session ${x.id}${args.force ? '' : ' (refused if it had uncommitted changes: --force to discard them)'}`);
  } else if (action === 'sessions') {
    for (const x of labSessions(e)) {
      if (args.prune && !x.exists) { fs.rmSync(path.join(e.lab, 'Library', 'UnityLab', 'lab', 'sessions', x.id), { recursive: true, force: true }); console.log(`  removed ${x.id} (${x.root} is gone)`); continue; }
      console.log(`${x.id} · ${x.root}${x.exists ? '' : ' (gone)'} · last compile ${x.last ?? '-'} · used ${x.lastUsed}`);
    }
  } else throw new Error(`unknown action "${action}": lab create | up | down | status | ps | kill | sync | sessions | config`);
}

async function labCreate(main, args) {
  if (labOf(main)) throw new Error(`${main} already has a lab: ${labOf(main).lab}`);
  if (!installDir(main)) throw new Error(`the bridge is not installed in ${main}: node tools/unitylab.mjs install --game "${main}"`);
  const g = repoInfo(main);
  if (!g) throw new Error(`${main} is not in a git repository: worktree sessions need git`);
  if (g.linked) throw new Error(`${main} is itself a linked worktree: create the lab from the main checkout`);
  const sub = path.relative(g.top, main).split(path.sep).join('/');
  const labTop = typeof args.path === 'string' ? norm(args.path) : g.top + '-lab';
  if (fs.existsSync(labTop)) throw new Error(`${labTop} already exists: pass --path <new folder>`);
  const libSrc = path.join(main, 'Library');
  const copyLib = !args.import && fs.existsSync(libSrc);
  if (copyLib && unityRunning(main)) throw new Error(`the Editor of ${main} is open: close it so its Library can be copied, or pass --import (slow on big games)`);
  const base = git(main, ['rev-parse', 'HEAD']).trim();
  const t0 = Date.now();
  console.log(`  git worktree ${labTop} at ${base.slice(0, 9)} (detached)`);
  git(g.top, ['worktree', 'add', '--detach', labTop, base]);
  const lab = norm(path.join(labTop, sub));
  if (copyLib) {
    const t1 = Date.now();
    console.log(`  copying Library (${libSrc}) ...`);
    try {
      execFileSync('robocopy', [libSrc, path.join(lab, 'Library'), '/E', '/MT:16', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/XD', path.join(libSrc, 'UnityLab'), path.join(libSrc, 'PsdUiBridge')], { stdio: 'ignore', windowsHide: true });
    } catch (e) { if (!(e.status < 8)) throw new Error(`robocopy failed (exit ${e.status})`); }
    console.log(`  Library copied in ${Math.round((Date.now() - t1) / 1000)} s`);
  }
  const installs = readJson(INSTALLS, {});
  const channel = args.dev ? 'dev' : installs[main]?.channel ?? 'current';
  const r = await deploy(lab, sourceFor(channel), channel === 'dev' ? null : path.basename(sourceFor(channel)));
  updateJson(INSTALLS, (cur) => { cur[lab] = { channel, lab: true, installedAt: new Date().toISOString() }; }, {});
  saveLab({ main, lab, top: g.top, labTop, common: g.common, sub, base, created: new Date().toISOString() });
  console.log(`  bridge ${channel}: ${r.note || r.reason}`);
  if (!args['no-up']) {
    const u = await unityUp(lab, { timeoutMs: parseInt(args.timeout ?? '3600', 10) * 1000, log: (m) => console.log('  ' + m) });
    console.log(`  lab Editor ready in ${Math.round(u.ms / 1000)} s`);
    await labRecompile(lab, labTop);
  }
  console.log(`✔ lab for ${main}: ${lab} (${Math.round((Date.now() - t0) / 1000)} s). Every git worktree of this repo now uses it.`);
}

async function labNew(e, name, args) {
  if (!name) throw new Error('lab new <name>: name of the session worktree');
  const dir = typeof args.path === 'string' ? norm(args.path) : `${e.top}-${name}`;
  if (fs.existsSync(dir)) throw new Error(`${dir} already exists`);
  const t0 = Date.now();
  const codeOnly = !!args['code-only'];
  git(e.top, ['worktree', 'add', ...(typeof args.branch === 'string' ? ['-b', args.branch] : ['--detach']), ...(codeOnly ? ['--no-checkout'] : []), dir, e.base]);
  if (codeOnly) {
    const sub = e.sub ? '/' + e.sub : '';
    const patterns = ['/*', `!/*/`, `${sub}/Packages/`, `${sub}/ProjectSettings/`, '*.cs', '*.asmdef', '*.asmref', '*.rsp', 'csc.rsp'];
    git(dir, ['sparse-checkout', 'set', '--no-cone', '--stdin'], { input: patterns.join('\n') + '\n' });
    git(dir, ['read-tree', '-mu', 'HEAD']);
  }
  const s = sessionFor(path.join(dir, e.sub));
  console.log(`✔ ${dir}${codeOnly ? ' (code only)' : ''} at ${e.base.slice(0, 9)} in ${Math.round((Date.now() - t0) / 1000)} s · session ${s?.id ?? '?'}: ` +
    `run the AI in ${path.join(dir, e.sub)}; its Unity commands go to the lab`);
}

async function labRecompile(lab, labTop) {
  const asmDir = path.join(lab, 'Library', 'ScriptAssemblies');
  if (!fs.existsSync(asmDir)) return;
  const pdbs = fs.readdirSync(asmDir)
    .filter((f) => f.endsWith('.pdb') && !/^(UnityLab\.|Unity\.|UnityEngine\.|UnityEditor\.)/i.test(f));
  if (!pdbs.length) return;
  const needle = Buffer.from(path.basename(labTop));
  const anyMatchesLab = pdbs.some((f) => {
    try { return fs.readFileSync(path.join(asmDir, f)).includes(needle); } catch (e) { debugSwallow('cli.labRecompile.pdb', e); return false; }
  });
  if (anyMatchesLab) return;
  const t0 = Date.now();
  console.log('  Library came with DLLs compiled from the main checkout: clean recompile in the lab ...');
  await evaluate(lab, 'UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(UnityEditor.Compilation.RequestScriptCompilationOptions.CleanBuildCache); return 0;').catch((e) => debugSwallow('cli.labRecompile.req', e));
  await sleep(2000);
  const r = await compile(lab, { hot: false, wait: true, timeoutMs: 1800000 });
  if (!r.ok) setExitCode(1);
  console.log(`  ${r.ok ? '✔' : '✘'} recompiled in ${Math.round((Date.now() - t0) / 1000)} s${r.ok ? '' : ': ' + (r.errors || []).slice(0, 3).join(' | ')}`);
}

async function labSync(e, args) {
  const target = typeof args.commit === 'string' ? git(e.main, ['rev-parse', args.commit]).trim() : git(e.main, ['rev-parse', 'HEAD']).trim();
  if (target === e.base) { console.log(`· lab already at ${target.slice(0, 9)}`); return; }
  const t0 = Date.now();
  const hold = await holdLab(e, 'sync');
  try {
    const n = restoreLab(e);
    git(e.labTop, ['checkout', '--detach', target]);
    saveLab({ ...e, base: target });
    console.log(`  checked out ${target.slice(0, 9)}${n ? ` (restored ${n} asset file(s) of a session)` : ''}, Unity compiling ...`);
    const r = await compile(e.lab, { hot: false, wait: true, timeoutMs: 1800000 });
    if (!r.ok) setExitCode(1);
    const [head, ...rest] = compileSummary(r);
    console.log(`  ${r.ok ? '✔' : '✘'} ${head}`);
    for (const l of rest) console.log('  ' + l);
  } finally { await letGoLab(hold); }
  console.log(`✔ lab at ${target.slice(0, 9)} (${Math.round((Date.now() - t0) / 1000)} s); sessions compute their patches against it from now on`);
}

export async function cmdImport(args) {
  const [project] = projectsFromArgs(args);
  if (typeof args.folder !== 'string') throw new Error('Need --folder <folder with *.layout.txt>');
  const body = { cmd: 'import', folder: norm(args.folder), select: '0' };
  if (typeof args.out === 'string') body.outRoot = args.out;
  if (typeof args.shot === 'string') body.shot = resolveFromCwd(args.shot);
  const t0 = Date.now();
  const r = await call(project, 'cmd', { body, timeoutMs: 610000 });
  const wall = Date.now() - t0;
  if (!r.ok) setExitCode(1);
  if (args.raw) { console.log(JSON.stringify({ ...r, wallMs: wall }, null, 2)); return; }
  if (!r.ok) throw new Error(`Build failed: ${r.error}`);
  const t = r.timings || {};
  const phases = Object.entries(t).filter(([k]) => k !== 'start').map(([k, v]) => `${k} ${v}`).join(' · ');
  console.log(`✔ ${r.prefab} · ${r.nodes} nodes · ${r.sprites} images (${r.written} written, ${r.reimported} reimported) · ${r.texts} texts`);
  console.log(`  Unity ${r.ms} ms (${phases}) · full round trip ${wall} ms${r.shot ? ` · screenshot ${r.shot}` : ''}${r.shotError ? ` · screenshot error: ${r.shotError}` : ''}`);
  if (r.warnings?.length) console.log(`  ${r.warnings.length} warnings: ${r.warnings.slice(0, 3).join(' | ')}${r.warnings.length > 3 ? ' …' : ''}`);
}

export async function cmdQueue(args) {
  const project = await resolveProject(args.game);
  const r = await sharedQueueStatus(project);
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  console.log(r.text);
}

export async function cmdRelease(args) {
  const project = await resolveProject(args.game);
  const force = !!args.force;
  const r = await sharedRelease(project, { force });
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  if (r.releasedLease) {
    console.log(`✔ released ${r.releasedLease.reason} lease held by ${r.releasedLease.session} (PID ${r.releasedLease.pid}, ${r.releasedLease.cmd})`);
  } else if (r.activeHolder && !force) {
    console.log(`· active lease held by ${r.activeHolder.session} (PID ${r.activeHolder.pid}, ${r.activeHolder.cmd}) is still alive — pass --force to break it`);
  } else {
    console.log('· no stale lease to release');
  }
  if (r.prunedTickets.length) {
    console.log(`  cleaned ${r.prunedTickets.length} stale queue ticket(s)`);
  }
}
