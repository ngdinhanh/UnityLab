import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import {
  ROOT, INSTALLS, PKG_SRC, RELEASES, CURRENT, BUILD_DIR, STATE_DIR, HISTORY, MARKER,
  writeJson, pkgVersion, isLink, retarget, currentVersion, releasesSorted, unityVersion,
  projectsFromArgs, sourceFor, syncCopy, gitHide, deploy, deployChannel, isRepoInstall, norm, readJson,
} from './cli-helpers.mjs';
import { workingProject, resolveProject, unityUp, unityDown } from '../client.mjs';
import { usageReport, usageSummary } from '../usage.mjs';
import { setExitCode, resolveFromCwd } from '../reqctx.mjs';
import { unitylabHome } from '../state-file.mjs';
import { queryCliServer, stopCliServers, runCliServer } from '../cliserve.mjs';
import { releaseDir, localReleases, pruneOldReleases } from '../releases.mjs';
import { HELP } from './help-text.mjs';

export function cmdMeta() {
  const created = [];
  const orphans = [];
  const guid = () => crypto.randomBytes(16).toString('hex');
  const importer = (file) => {
    if (file.endsWith('.cs')) return 'MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n';
    if (file.endsWith('.asmdef')) return 'AssemblyDefinitionImporter:\n  externalObjects: {}\n';
    if (path.basename(file) === 'package.json') return 'PackageManifestImporter:\n  externalObjects: {}\n';
    if (/\.(uss|uxml)$/i.test(file)) return 'ScriptedImporter:\n  internalIDToNameTable: []\n  externalObjects: {}\n  serializedVersion: 2\n';
    if (/\.(md|txt|json|xml)$/i.test(file)) return 'TextScriptImporter:\n  externalObjects: {}\n';
    return 'DefaultImporter:\n  externalObjects: {}\n';
  };
  const tail = '  userData: \n  assetBundleName: \n  assetBundleVariant: \n';
  const after = (file) => /\.uss$/i.test(file) ? '  script: {fileID: 12385, guid: 0000000000000000e000000000000000, type: 0}\n  disableValidation: 0\n'
    : /\.uxml$/i.test(file) ? '  script: {fileID: 13804, guid: 0000000000000000e000000000000000, type: 0}\n' : '';
  const walk = (dir) => {
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      if (e.name.startsWith('.')) continue;
      const p = path.join(dir, e.name);
      if (e.name.endsWith('.meta')) {
        if (!fs.existsSync(p.slice(0, -5))) orphans.push(path.relative(ROOT, p));
        continue;
      }
      if (!fs.existsSync(p + '.meta')) {
        const body = e.isDirectory()
          ? `fileFormatVersion: 2\nguid: ${guid()}\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n${tail}`
          : `fileFormatVersion: 2\nguid: ${guid()}\n${importer(p)}${tail}${after(p)}`;
        fs.writeFileSync(p + '.meta', body);
        created.push(path.relative(ROOT, p + '.meta'));
      }
      if (e.isDirectory()) walk(p);
    }
  };
  walk(PKG_SRC);
  console.log(created.length ? `Created ${created.length} .meta files:\n  ${created.join('\n  ')}` : 'All .meta files present.');
  if (orphans.length) console.log(`Orphan .meta files (should be deleted):\n  ${orphans.join('\n  ')}`);
}

function missingMetas() {
  const missing = [];
  const walk = (dir) => {
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      if (e.name.startsWith('.') || e.name.endsWith('.meta')) continue;
      const p = path.join(dir, e.name);
      if (!fs.existsSync(p + '.meta')) missing.push(path.relative(ROOT, p));
      if (e.isDirectory()) walk(p);
    }
  };
  walk(PKG_SRC);
  return missing;
}

function stampVersion(version) {
  const file = path.join(PKG_SRC, MARKER);
  const text = fs.readFileSync(file, 'utf8');
  const next = text.replace(/Version = "[^"]*"/, `Version = "${version}"`);
  if (next !== text) fs.writeFileSync(file, next);
}

async function rollbackTo(version, action) {
  const dest = releaseDir(ROOT, version);
  const from = currentVersion();
  retarget(CURRENT, dest);
  const history = readJson(HISTORY, []);
  history.push({ action, version, prev: from, at: new Date().toISOString() });
  writeJson(HISTORY, history);
  console.log(`✔ current → ${version}`);
  await deployChannel('current', version);
}

export async function cmdPublish(args = {}) {
  const version = pkgVersion();
  if (!version) throw new Error('Cannot read version from unity-package/package.json');
  const dest = path.join(RELEASES, version);
  if (fs.existsSync(dest)) throw new Error(`Version ${version} already exists. Bump "version" in unity-package/package.json before publishing.`);
  stampVersion(version);
  const missing = missingMetas();
  if (missing.length) throw new Error(`Missing .meta files (run: node tools/unitylab.mjs meta):\n  ${missing.join('\n  ')}`);

  fs.cpSync(PKG_SRC, dest, { recursive: true });
  const prev = currentVersion();
  retarget(CURRENT, dest);
  const history = readJson(HISTORY, []);
  history.push({ action: 'publish', version, prev, at: new Date().toISOString() });
  writeJson(HISTORY, history);
  console.log(`✔ Published ${version}${prev ? ` (previous: ${prev})` : ''}\nUpdating games on the current channel:`);

  const failures = await deployChannel('current', version);
  if (failures.length) {
    if (prev) {
      console.log(`\nErrors, rolling back to ${prev}...`);
      await rollbackTo(prev, 'auto-rollback');
    }
    setExitCode(1);
    return;
  }
  const pruned = pruneOldReleases(ROOT, version);
  if (pruned.length) console.log(`\nRemoved older releases from releases/ (kept in git tags, restored on demand): ${pruned.join(', ')}`);
  if (!args['no-pack']) {
    console.log('\nBuilding the .unitypackage for other machines:');
    try { await cmdPack({}); } catch (e) {
      console.log(`  ✖ ${e.message}\n  The release itself is done; build the package again with: node tools/unitylab.mjs pack`);
      setExitCode(1);
    }
  }
  console.log(`\nSave to GitHub:\n  git add -A && git commit -m "Release v${version}" && git tag v${version} && git push && git push origin v${version}`);
}

export async function cmdRollback(args) {
  if (args.to) return rollbackTo(args.to, 'rollback');
  const versions = releasesSorted();
  const idx = versions.indexOf(currentVersion());
  if (idx <= 0) throw new Error('No older version to roll back to.');
  return rollbackTo(versions[idx - 1], 'rollback');
}

export function cmdList() {
  const cur = currentVersion();
  const versions = releasesSorted();
  const local = new Set(localReleases(ROOT));
  console.log(versions.length ? versions.map((v) => `${v === cur ? '→' : ' '} ${v}${local.has(v) ? '' : '  (git tag)'}`).join('\n') : '(no releases yet)');
}

export async function cmdPack(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) {
    throw new Error("'pack' is not available in this build");
  }
  const dev = !!args.dev;
  const version = args.version ? String(args.version) : (dev ? `${pkgVersion()}-dev` : String(currentVersion() || pkgVersion()));
  const src = dev ? PKG_SRC : (version && fs.existsSync(releaseDir(ROOT, version)) ? releaseDir(ROOT, version) : PKG_SRC);
  if (!fs.existsSync(path.join(src, MARKER))) throw new Error(`${src} is not a valid UnityLab bridge source folder`);
  const slim = !!(args.slim || args['no-tools']);
  const zeroNode = !!(args['zero-node'] || process.env.UNITYLAB_PACK_ZERO_NODE === '1');
  const slimSuffix = slim ? '-slim' : '';
  const { pack } = await import('../pack.mjs');
  const out = args.out ? resolveFromCwd(args.out) : path.join(BUILD_DIR, `UnityLab-${version}${slimSuffix}.unitypackage`);
  const r = pack({ root: ROOT, src, version, out, slim, zeroNode, log: (m) => console.log('  ' + m) });
  const toolsDetail = r.slim
    ? `slim bridge-only · standalone tools ${r.standaloneToolsPath} (${(r.toolsBytes / 1048576).toFixed(1)} MB)`
    : `tools ${r.toolsFiles} files (${(r.toolsBytes / 1048576).toFixed(1)} MB${r.nodeBytes ? ` + node ${(r.nodeBytes / 1048576).toFixed(1)} MB` : r.zeroNode ? ' · zero-Node Rust' : ''})`;
  console.log(`✔ ${r.out}\n  ${r.assets} assets · ${toolsDetail} · whole package ${(r.bytes / 1048576).toFixed(1)} MB`);
  console.log('  Install: open your Unity project, double-click the .unitypackage, and click Import.');
}

export async function cmdUpdate(args) {
  const { checkForUpdate, downloadAndVerify, stageAndApplyUpdate, currentInstalledVersion } = await import('../updater.mjs');
  const homeDir = isRepoInstall() ? unitylabHome() : ROOT;
  const asJson = !!args.raw || !!args.json;
  const checkOnly = !!args.check;
  const downloadOnly = !!args.download;
  const channel = typeof args.channel === 'string' ? args.channel : 'release';

  if (isRepoInstall() && !checkOnly && !downloadOnly && !args.force) {
    const msg = 'This UnityLab runs from a development git repo; use git pull instead of self-update (or pass --check / --force).';
    if (asJson) console.log(JSON.stringify({ ok: false, error: msg }));
    else console.log(`· ${msg}`);
    return;
  }

  const curVer = isRepoInstall() ? pkgVersion() : currentInstalledVersion(homeDir);
  const info = await checkForUpdate({
    homeDir,
    currentVersion: curVer,
    channel,
    force: !!args.force || !checkOnly,
    manifestUrl: typeof args.url === 'string' ? args.url : null,
  });

  if (!info.ok) {
    if (asJson) console.log(JSON.stringify(info));
    else console.error(`✘ Update check failed: ${info.error}`);
    setExitCode(1);
    return;
  }
  if (!info.hasUpdate) {
    if (asJson) console.log(JSON.stringify(info));
    else console.log(`✔ UnityLab is up to date (v${info.current}${info.latest ? `, latest v${info.latest}` : ''})`);
    return;
  }
  if (checkOnly) {
    if (asJson) console.log(JSON.stringify(info));
    else {
      console.log(`⬆ Update available: v${info.current} → v${info.latest} (${(info.asset.size / 1048576).toFixed(1)} MB, ${info.kind})`);
      for (const n of info.notes || []) console.log(`  - ${n}`);
      if (info.manualRequired) console.log(`  Manual install required: ${info.pageUrl}`);
      else console.log('  Run: unitylab update');
    }
    return;
  }
  if (info.manualRequired) {
    const msg = `UnityLab v${info.latest} requires a manual reinstall from ${info.pageUrl}`;
    if (asJson) console.log(JSON.stringify({ ok: false, manualRequired: true, pageUrl: info.pageUrl, latest: info.latest, error: msg }));
    else console.error(`✘ ${msg}`);
    setExitCode(1);
    return;
  }

  if (!asJson) console.log(`Downloading UnityLab v${info.latest} (${(info.asset.size / 1048576).toFixed(1)} MB)…`);
  const dl = await downloadAndVerify(info);
  if (downloadOnly) {
    const out = { ok: true, current: info.current, latest: info.latest, downloaded: dl.filePath, sha256: dl.sha256, kind: dl.kind, reused: dl.reused, notes: info.notes };
    if (asJson) console.log(JSON.stringify(out));
    else console.log(`✔ Downloaded and verified v${dl.version} (${dl.filePath})`);
    return;
  }

  const project = typeof args.game === 'string' ? norm(args.game) : workingProject();
  if (!asJson) console.log(`Applying UnityLab v${dl.version}…`);
  const applied = await stageAndApplyUpdate({
    downloaded: dl,
    homeDir,
    project,
    allProjects: args.all !== false,
    forceGit: !!args['force-git'],
    noRefresh: !!args['no-refresh'],
    allowPlay: !!args['allow-play'],
  });
  if (asJson) {
    console.log(JSON.stringify(applied));
  } else {
    console.log(`✔ Updated UnityLab to v${applied.version} (${applied.homeUpdatedFiles} updated, ${applied.homePrunedFiles} removed)`);
    for (const p of applied.projects || []) {
      if (p.skipped) console.log(`  · ${p.project}: ${p.reason}`);
      else console.log(`  ✔ ${p.project}: ${p.updated} updated, ${p.pruned} removed${p.refreshed ? ' · Editor refreshed' : ''}${p.gitTracked ? ' · note: git-tracked' : ''}`);
    }
  }
}

export async function cmdRegister(args) {
  const { registerProjectInstall } = await import('../updater.mjs');
  const homeDir = isRepoInstall() ? unitylabHome() : ROOT;
  for (const project of projectsFromArgs(args)) {
    registerProjectInstall(project, homeDir);
    console.log(`✔ Registered ${project}`);
  }
}

export async function cmdGhRelease(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) {
    throw new Error("'gh-release' is not available in this build");
  }
  const { initReleaseKey, buildSignedReleaseArtifacts, publishGitHubRelease } = await import('../release.mjs');
  const ownerDir = typeof args['owner-dir'] === 'string' ? resolveFromCwd(args['owner-dir']) : undefined;
  if (args['init-key']) {
    const k = initReleaseKey(ownerDir, { force: !!args.force });
    console.log(`${k.alreadyExisted ? '✔ Release signing key exists' : '✔ Created ECDSA P-256 release signing key'}: ${k.keyFile}\n  fingerprint: ${k.fingerprint}\n  publicB64:   ${k.publicB64}`);
    return;
  }
  const dev = !!args.dev;
  const zeroNode = !!(args['zero-node'] || process.env.UNITYLAB_PACK_ZERO_NODE === '1');
  const version = args.version ? String(args.version) : (dev ? `${pkgVersion()}-dev` : String(currentVersion() || pkgVersion()));
  const src = dev ? PKG_SRC : (fs.existsSync(releaseDir(ROOT, version)) ? releaseDir(ROOT, version) : PKG_SRC);
  const pkgName = `UnityLab-${version}.unitypackage`;
  const pkgPath = args.out ? resolveFromCwd(args.out) : path.join(BUILD_DIR, pkgName);
  if (!fs.existsSync(pkgPath) || args.rebuild) {
    const { pack } = await import('../pack.mjs');
    pack({ root: ROOT, src, version, out: pkgPath, zeroNode, log: (m) => console.log('  ' + m) });
  }
  const artifacts = buildSignedReleaseArtifacts({
    protectedPackagePath: pkgPath,
    version,
    ownerDir,
    outDir: BUILD_DIR,
    repo: typeof args.repo === 'string' ? args.repo : undefined,
    requireLicense: false,
  });
  console.log(`✔ Signed release v${artifacts.version} (key ${artifacts.keyFingerprint})\n  manifest: ${artifacts.manifestPath}\n  update:   ${artifacts.updatePath} (${(artifacts.updateBytes / 1048576).toFixed(2)} MB)\n  full:     ${artifacts.fullPath} (${(artifacts.fullBytes / 1048576).toFixed(2)} MB)`);
  if (!args['dry-run']) {
    const token = process.env.GITHUB_TOKEN || process.env.GH_TOKEN;
    const url = await publishGitHubRelease({ repo: typeof args.repo === 'string' ? args.repo : undefined, token, artifacts, log: (m) => console.log('  ' + m) });
    console.log(`✔ Published: ${url}`);
  }
}

export async function cmdServe(args) {
  const proj = typeof args.game === 'string' ? norm(args.game) : workingProject();
  if (args.stop) {
    const stopped = await stopCliServers({ project: proj, all: !!args.all });
    if (args.raw) { console.log(JSON.stringify({ ok: true, stopped }, null, 2)); return; }
    if (!stopped.length) console.log('· no CLI server is running');
    else for (const s of stopped) console.log(`✔ stopped CLI server PID ${s.pid}${s.project ? ' · ' + s.project : ''}`);
    return;
  }
  if (args.status) {
    const st = await queryCliServer(proj);
    if (args.raw) { console.log(JSON.stringify(st, null, 2)); return; }
    if (!st.running) console.log(`· CLI server is not running${proj ? ' for ' + proj : ''}`);
    else console.log(`✔ CLI server PID ${st.pid}${st.project ? ' · ' + st.project : ''} · ${st.requests} request(s) · idle limit ${st.idleMin} min`);
    return;
  }
  const idleMin = args.idle !== undefined ? Number(args.idle) : undefined;
  await runCliServer({ project: proj, idleMin });
}

export async function cmdUsage(args) {
  const project = await resolveProject(args.game);
  const r = usageReport(project, { since: args.since, top: Number(args.top) || 15, reset: !!args.reset });
  if (args.raw) { console.log(JSON.stringify(r, null, 2)); return; }
  for (const l of usageSummary(r)) console.log(l);
}

export async function cmdErrors(args) {
  const { errorReport } = await import('../errlog.mjs');
  for (const l of errorReport({ top: Number(args.top) || 20, reset: !!args.reset })) console.log(l);
}

export async function cmdSelftest(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) {
    throw new Error("'selftest' is not available in this build");
  }
  const { runSelftest } = await import('../selftest.mjs');
  const { commandsMap, runCli } = await import('../cli-app.mjs');
  const commands = commandsMap ? await commandsMap() : {};
  return runSelftest(args, { PKG_SRC, STATE_DIR, writeJson, isLink, unityVersion, sourceFor, syncCopy, gitHide, deploy, HELP, commands, runCli });
}

export async function cmdSurvey(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'survey' is not available in this build");
  const installs = readJson(INSTALLS, {});
  const project = norm(args.game || '');
  if (!project) throw new Error('need --game <test copy of a game>');
  const testCopy = installs[project]?.channel === 'dev' || /[\\/]_(bench|parity)[\\/]/i.test(project);
  if (!testCopy && !args.force) throw new Error(`${project} is not a test copy (dev channel / _bench / _parity): survey edits its code (--force if you are sure)`);
  if (!args['no-sync']) syncCopy(project, PKG_SRC);
  const { survey, surveySummary } = await import('../survey.mjs');
  const up = await unityUp(project, { log: (m) => console.log('  ' + m) });
  try {
    const plan = typeof args['plan-in'] === 'string' ? JSON.parse(fs.readFileSync(args['plan-in'], 'utf8')) : null;
    const onPlan = typeof args['plan-out'] === 'string' ? (p) => fs.writeFileSync(args['plan-out'], JSON.stringify(p, null, 1)) : null;
    const r = await survey(project, {
      n: Number(args.n) || 100, seed: Number(args.seed) || 1, dirs: typeof args.dirs === 'string' ? args.dirs.split(',') : ['Assets'],
      diff: !args['no-diff'], plan, onPlan, log: (m) => console.log(m),
    });
    for (const l of surveySummary(r)) console.log(l);
    if (args.json) fs.writeFileSync(args.json, JSON.stringify(r, null, 2));
  } finally {
    if (up.started && !args['keep-up']) await unityDown(project);
  }
}

export async function cmdHrcompare(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'hrcompare' is not available in this build");
  const project = norm(args.game || '');
  if (!/[\\/]_(bench|parity)[\\/]/i.test(project)) throw new Error(`${project} is not a test copy (_bench / _parity): hrcompare edits its code`);
  if (!fs.existsSync(path.join(project, 'Packages', 'com.singularitygroup.hotreload'))) throw new Error(`${project} has no Hot Reload package (Packages/com.singularitygroup.hotreload)`);
  if (typeof args.plan !== 'string') throw new Error('need --plan <plan.json written by survey --plan-out>');
  const plan = JSON.parse(fs.readFileSync(args.plan, 'utf8'));
  const ref = typeof args.ref === 'string' ? JSON.parse(fs.readFileSync(args.ref, 'utf8')) : null;
  const { hrCompare, hrSummary } = await import('../hrcompare.mjs');
  const up = await unityUp(project, { log: (m) => console.log('  ' + m) });
  try {
    const r = await hrCompare(project, plan, { ref, log: (m) => console.log(m) });
    for (const l of hrSummary(r, ref)) console.log(l);
    if (args.json) fs.writeFileSync(args.json, JSON.stringify(r, null, 2));
  } finally {
    if (up.started && !args['keep-up']) await unityDown(project);
  }
}

export async function cmdReplay(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'replay' is not available in this build");
  const project = norm(args.game || '');
  if (!/[\\/]_(bench|parity)[\\/]/i.test(project) && !args.force) throw new Error(`${project} is not a test copy (_bench / _parity): replay rewrites its files`);
  if (typeof args.repo !== 'string') throw new Error('need --repo <git repo of the game> (read only)');
  if (!args['no-sync']) syncCopy(project, PKG_SRC);
  const { replay, replayOntoHead, replaySummary } = await import('../replay.mjs');
  const up = await unityUp(project, { log: (m) => console.log('  ' + m) });
  try {
    const r = await (args['onto-head'] ? replayOntoHead : replay)(project, args.repo, { n: Number(args.n) || 50, force: !!args.force, log: (m) => console.log(m) });
    for (const l of replaySummary(r)) console.log(l);
    if (args.json) fs.writeFileSync(args.json, JSON.stringify(r, null, 2));
  } finally {
    if (up.started && !args['keep-up']) await unityDown(project);
  }
}

export async function cmdStress(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'stress' is not available in this build");
  const installs = readJson(INSTALLS, {});
  const project = norm(args.game || '');
  if (installs[project]?.channel !== 'dev' && !/[\\/]_(bench|parity)[\\/]/i.test(project) && !args.force) throw new Error(`${project} is not a test copy`);
  if (!args['no-sync']) syncCopy(project, PKG_SRC);
  const { stress } = await import('../stress.mjs');
  const up = await unityUp(project, { log: (m) => console.log('  ' + m) });
  try {
    const r = await stress(project, { patches: Number(args.patches) || 100, reloads: Number(args.reloads) || 20, log: (m) => console.log(m) });
    console.log('memory (Unity working set): ' + r.mem.map((m) => `${m.at} ${m.mb} MB`).join(' · '));
    const bad = r.steps.filter((s) => !s.ok);
    console.log(`${bad.length ? '✘' : '✔'} ${r.steps.length - bad.length}/${r.steps.length} stress steps passed`);
    if (bad.length) setExitCode(1);
  } finally {
    if (up.started && !args['keep-up']) await unityDown(project);
  }
}

export async function cmdDifftest(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'difftest' is not available in this build");
  const installs = readJson(INSTALLS, {});
  const project = args.game ? norm(args.game) : Object.keys(installs).find((p) => installs[p].channel === 'dev');
  if (!project) throw new Error('need --game <test project> (or a project installed on the --dev channel)');
  if (installs[project]?.channel !== 'dev' && !args.force) throw new Error(`${project} is not a test project (dev channel): difftest edits code in it (--force if you are sure)`);
  const { CASES } = await import('../difftest-cases.mjs');
  const { diffTest, diffSummary, bad: diffBad } = await import('../difftest.mjs');
  const only = typeof args.only === 'string' ? new RegExp(args.only, 'i') : null;
  const cases = CASES.filter((c) => (!only || only.test(c.name)) && (args.line === undefined || String(c.line) === String(args.line)));
  if (!cases.length) throw new Error('no case matches');
  if (installs[project]?.channel === 'dev' && !args['no-sync']) syncCopy(project, PKG_SRC);
  const up = await unityUp(project, { log: (m) => console.log('  ' + m) });
  console.log(`difftest on ${project}: ${cases.length} case(s)`);
  try {
    const r = await diffTest(project, cases, { log: (m) => console.log(m), keep: !!args.keep });
    for (const l of diffSummary(r)) console.log(l);
    if (args.json) fs.writeFileSync(args.json, JSON.stringify(r, null, 2));
    if (r.results.some(diffBad)) setExitCode(1);
  } finally {
    if (up.started && !args['keep-up']) await unityDown(project);
  }
}

export async function cmdBench(args) {
  if (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) throw new Error("'bench' is not available in this build");
  const project = await resolveProject(args.game);
  const { bench, benchSummary } = await import('../bench.mjs');
  const only = typeof args.only === 'string' ? args.only.split(',').map((x) => x.trim()) : undefined;
  const r = await bench(project, { n: Number(args.n) || 5, only, asm: typeof args.asm === 'string' ? args.asm : undefined, keep: !!args.keep, log: (m) => console.log(m) });
  const dir = path.join(STATE_DIR, 'bench');
  fs.mkdirSync(dir, { recursive: true });
  const out = path.join(dir, `${path.basename(project)}-${r.at.replace(/[:.]/g, '-')}${args.tag ? '-' + args.tag : ''}.json`);
  fs.writeFileSync(out, JSON.stringify({ ...r, tag: args.tag || undefined }, null, 2));
  for (const l of benchSummary(r)) console.log(l);
  console.log('  saved: ' + out);
}
