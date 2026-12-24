import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { ROOT, INSTALLS, sleep, readJson, norm, isUnityProject, isRepoInstall } from '../client/session-context.mjs';
import { call, status } from '../client/bridge-rpc.mjs';
import { unityRunning } from '../client/bridge-discovery.mjs';
export { ROOT, INSTALLS, sleep, readJson, norm, isUnityProject, isRepoInstall };
import { writeJsonAtomic } from '../state-file.mjs';
import { writeAgentDocs, LAUNCHERS, real } from '../agent-docs.mjs';
import { releaseDir, allReleases } from '../releases.mjs';
import { reqCtx } from '../reqctx.mjs';
import { debugSwallow } from '../debug-log.mjs';

export const PKG_SRC = path.join(ROOT, 'unity-package');
export const RELEASES = path.join(ROOT, 'releases');
export const CURRENT = path.join(ROOT, 'current');
export const BUILD_DIR = path.join(ROOT, 'build');
export const STATE_DIR = path.join(ROOT, 'state');
export const HISTORY = path.join(STATE_DIR, 'history.json');
export const ASSEMBLY = 'UnityLab.Editor';
export const INSTALL_NAME = 'UnityLab';
export const MARKER = path.join('Editor', 'UnityLabVersion.cs');
export const PROT_MARKER = path.join('Editor', 'UnityLab.Editor.dll');
export const IS_PACKAGED_BUILD = (typeof __UNITYLAB_PACKAGED__ !== 'undefined' && __UNITYLAB_PACKAGED__) || !isRepoInstall();
export const INTERNAL_COMMANDS = new Set([
  'selftest', 'difftest', 'survey', 'hrcompare', 'replay', 'stress', 'bench',
  'publish', 'rollback', 'list', 'meta', 'pack', 'gh-release',
]);

const OLD_INSTALL_NAME = 'LabCode.PsdUiBridge';
const OLD_MARKER = path.join('Editor', 'BridgeVersionInfo.cs');
const OLD_MARK = '# psd-ui-bridge (cục bộ)';
const NOT_COPIED = new Set(['package.json', 'package.json.meta']);
const LEGACY_PKG = 'com.psassistant.ui';
export const MIN_UNITY = [2021, 3];
const SKIP_DIRS = new Set(['Library', 'Temp', 'Logs', 'obj', 'Build', 'Builds', 'node_modules', '.git', '.vs', '.idea', 'UserSettings']);
const MARK = '# UnityLab (cục bộ)';

export function writeJson(file, value) {
  writeJsonAtomic(file, value);
}

export const pkgVersion = () => readJson(path.join(PKG_SRC, 'package.json'), {}).version;

export function isLink(p) {
  try { return fs.lstatSync(p).isSymbolicLink(); } catch (e) { debugSwallow('cli.isLink', e); return false; }
}

export function removeLink(p) {
  if (!isLink(p)) throw new Error(`${p} is not a junction, not removing it.`);
  fs.unlinkSync(p);
}

export function retarget(link, target) {
  if (isLink(link)) removeLink(link);
  else if (fs.existsSync(link)) throw new Error(`${link} is a real folder, leaving it alone.`);
  fs.symlinkSync(norm(target), link, 'junction');
}

export const currentVersion = () => (isLink(CURRENT) ? path.basename(fs.realpathSync(CURRENT)) : null);
export const releasesSorted = () => allReleases(ROOT);

export function unityVersion(dir) {
  const txt = fs.readFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'utf8');
  return txt.match(/m_EditorVersion:\s*(\S+)/)?.[1] ?? 'unknown';
}

export function unityVersionOk(v) {
  const [maj, min] = v.split('.').map((n) => parseInt(n, 10));
  return maj > MIN_UNITY[0] || (maj === MIN_UNITY[0] && min >= MIN_UNITY[1]);
}

export function findProjects(dir, depth = 4, out = []) {
  if (isUnityProject(dir)) { out.push(norm(dir)); return out; }
  if (depth === 0) return out;
  let entries = [];
  try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch (e) { debugSwallow('cli.findProjects', e); return out; }
  for (const e of entries) {
    if (!e.isDirectory() || SKIP_DIRS.has(e.name) || e.name.startsWith('.') || e.name.startsWith('$')) continue;
    findProjects(path.join(dir, e.name), depth - 1, out);
  }
  return out;
}

export function projectsFromArgs(args, { fallbackToInstalled = false } = {}) {
  if (args.game) {
    const p = norm(args.game);
    if (!isUnityProject(p)) throw new Error(`${p} is not a Unity project (missing ProjectSettings/ProjectVersion.txt or Assets/).`);
    return [p];
  }
  if (args.scan) return findProjects(norm(args.scan));
  if (fallbackToInstalled) return Object.keys(readJson(INSTALLS, {}));
  throw new Error('Need --game <project> or --scan <dir>.');
}

export const installDirOf = (project) => path.join(project, 'Assets', INSTALL_NAME);

export function hasBridgeMarker(dir) {
  return fs.existsSync(path.join(dir, MARKER)) || fs.existsSync(path.join(dir, PROT_MARKER));
}

export function installedVersion(project) {
  const dest = installDirOf(project);
  try {
    const v = fs.readFileSync(path.join(dest, MARKER), 'utf8').match(/Version = "([^"]*)"/)?.[1];
    if (v) return v;
  } catch (e) { debugSwallow('cli.installedVersion.cs', e); }
  try {
    const v = fs.readFileSync(path.join(dest, 'version.txt'), 'utf8').trim();
    if (v) return v;
  } catch (e) { debugSwallow('cli.installedVersion.txt', e); }
  if (fs.existsSync(path.join(dest, PROT_MARKER))) {
    try {
      const v = fs.readFileSync(path.join(ROOT, 'version.txt'), 'utf8').trim();
      if (v) return v;
    } catch (e) { debugSwallow('cli.installedVersion.rootTxt', e); }
    return pkgVersion() || '?';
  }
  try {
    return fs.readFileSync(path.join(project, 'Assets', OLD_INSTALL_NAME, OLD_MARKER), 'utf8').match(/Version = "([^"]*)"/)?.[1] ?? '?';
  } catch (e) { debugSwallow('cli.installedVersion.legacy', e); return null; }
}

export function sourceFor(channel) {
  if (!isRepoInstall()) {
    const packagedBridge = path.join(ROOT, 'bridge');
    if (fs.existsSync(packagedBridge)) return packagedBridge;
    throw new Error('Bridge files not found in this UnityLab installation. Import the UnityLab .unitypackage in Unity instead.');
  }
  if (channel === 'dev') return PKG_SRC;
  if (channel.startsWith('pin:')) return releaseDir(ROOT, channel.slice(4));
  if (!isLink(CURRENT)) throw new Error('No release yet. Run: node tools/unitylab.mjs publish');
  return fs.realpathSync(CURRENT);
}

export function syncCopy(project, src) {
  placeCopy(project, src);
  migrateOld(project);
  gitHide(project);
  try { writeJson(path.join(project, 'Library', 'UnityLab', 'tools.json'), { root: norm(ROOT), cli: norm(path.join(ROOT, 'tools', 'unitylab.mjs')) }); } catch (e) { debugSwallow('cli.syncCopy.toolsJson', e); }
  try { writeAgentDocs(project, path.join(ROOT, 'tools', 'unitylab.mjs'), { refreshOnly: true }); } catch (e) { debugSwallow('cli.syncCopy.agentDocs', e); }
}

export function pruneExtraFiles(srcDir, dstDir) {
  if (!fs.existsSync(dstDir)) return;
  for (const name of fs.readdirSync(dstDir)) {
    const sp = path.join(srcDir, name);
    const dp = path.join(dstDir, name);
    if (!fs.existsSync(sp)) {
      try { fs.rmSync(dp, { recursive: true, force: true }); } catch (e) { debugSwallow('cli.pruneExtraFiles', e); }
    } else if (fs.statSync(sp).isDirectory() && fs.statSync(dp).isDirectory()) {
      pruneExtraFiles(sp, dp);
    }
  }
}

export function placeCopy(project, src) {
  if (!hasBridgeMarker(src)) throw new Error(`${src} has no ${MARKER}`);
  const dest = installDirOf(project);
  const tmpRoot = path.join(project, 'Temp', 'UnityLab');
  const stamp = `${Date.now().toString(36)}-${crypto.randomBytes(3).toString('hex')}`;
  const staging = path.join(tmpRoot, `new-${stamp}`);
  const srcRoot = norm(src);
  fs.mkdirSync(tmpRoot, { recursive: true });
  fs.cpSync(srcRoot, staging, {
    recursive: true,
    filter: (s) => !(norm(path.dirname(s)) === srcRoot && NOT_COPIED.has(path.basename(s))),
  });

  if (isLink(dest)) removeLink(dest);
  let moved = null;
  if (fs.existsSync(dest)) {
    if (!hasBridgeMarker(dest)) throw new Error(`${dest} is not a bridge install, leaving it alone.`);
    try {
      retryFs(() => fs.renameSync(dest, path.join(tmpRoot, `old-${stamp}`)));
      moved = path.join(tmpRoot, `old-${stamp}`);
    } catch (e) {
      debugSwallow('cli.placeCopy.renameOld', e);
      fs.cpSync(staging, dest, { recursive: true, force: true });
      pruneExtraFiles(staging, dest);
      fs.rmSync(staging, { recursive: true, force: true });
      return;
    }
  }
  try {
    retryFs(() => fs.renameSync(staging, dest));
  } catch (e) {
    try {
      fs.cpSync(staging, dest, { recursive: true, force: true });
      pruneExtraFiles(staging, dest);
    } catch (e2) {
      if (moved) {
        try { fs.rmSync(dest, { recursive: true, force: true }); } catch (e3) { debugSwallow('cli.placeCopy.rollbackRm', e3); }
        retryFs(() => fs.renameSync(moved, dest));
      }
      throw new Error(`could not put the new version in ${dest} (${e.code} / ${e2.code}); old version restored`);
    }
  }
  for (const e of fs.readdirSync(tmpRoot)) {
    if (e.startsWith('old-') || e.startsWith('new-')) {
      try { fs.rmSync(path.join(tmpRoot, e), { recursive: true, force: true }); } catch (err) { debugSwallow('cli.placeCopy.cleanup', err); }
    }
  }
}

const RETRY_SLEEP_BUF = new Int32Array(new SharedArrayBuffer(4));

export function retryFs(fn, tries = 20) {
  for (let i = 0; ; i++) {
    try { return fn(); }
    catch (e) {
      if (i >= tries - 1 || !['EPERM', 'EBUSY', 'EACCES', 'ENOTEMPTY'].includes(e.code)) throw e;
      Atomics.wait(RETRY_SLEEP_BUF, 0, 0, 250);
    }
  }
}

export function removeInstall(project) {
  const dest = installDirOf(project);
  if (isLink(dest)) removeLink(dest);
  else if (fs.existsSync(dest)) {
    if (!hasBridgeMarker(dest)) throw new Error(`${dest} is not a bridge install, not deleting it.`);
    fs.rmSync(dest, { recursive: true });
  }
  if (fs.existsSync(dest + '.meta')) fs.unlinkSync(dest + '.meta');
  migrateOld(project);
}

export function migrateOld(project) {
  const old = path.join(project, 'Assets', OLD_INSTALL_NAME);
  if (fs.existsSync(old)) {
    if (!fs.existsSync(path.join(old, OLD_MARKER)) && !fs.existsSync(path.join(old, MARKER))) throw new Error(`${old} is not a bridge install, leaving it alone.`);
    const tmp = path.join(project, 'Temp', 'UnityLab', `old-${Date.now().toString(36)}-legacy`);
    fs.mkdirSync(path.dirname(tmp), { recursive: true });
    retryFs(() => fs.renameSync(old, tmp));
    try { fs.rmSync(tmp, { recursive: true, force: true }); } catch (e) { debugSwallow('cli.migrateOld.rm', e); }
    console.log(`    removed old version ${OLD_INSTALL_NAME} (renamed to ${INSTALL_NAME})`);
  }
  if (fs.existsSync(old + '.meta')) fs.unlinkSync(old + '.meta');
  const gi = gitInfo(project);
  if (!gi) return;
  const file = path.join(gi.common, 'info', 'exclude');
  if (!fs.existsSync(file)) return;
  const rel = (p) => '/' + path.relative(gi.top, p).split(path.sep).join('/');
  const drop = new Set([OLD_MARK, `${rel(old)}/`, `${rel(old)}.meta`, `${rel(path.join(project, 'Temp', 'PsdUiBridge'))}/`]);
  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
  const kept = lines.filter((l) => !drop.has(l));
  if (kept.length !== lines.length) fs.writeFileSync(file, kept.join('\n'));
}

export function gitInfo(project) {
  try {
    const out = execFileSync('git', ['-C', project, 'rev-parse', '--show-toplevel', '--git-common-dir'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    const [top, common] = out.trim().split(/\r?\n/);
    return { top: norm(top), common: norm(path.resolve(project, common)) };
  } catch (e) { debugSwallow('cli.gitInfo', e); return null; }
}

function excludeLines(project, gi) {
  const base = path.relative(real(gi.top), real(project));
  const rel = (p) => '/' + path.join(base, path.relative(project, p)).split(path.sep).join('/');
  const dir = installDirOf(project);
  return [`${rel(dir)}/`, `${rel(dir)}.meta`, `${rel(path.join(project, 'Temp', 'UnityLab'))}/`, ...LAUNCHERS.map((n) => rel(path.join(project, n)))];
}

export function gitHide(project, { onlyLaunchers = false } = {}) {
  const gi = gitInfo(project);
  if (!gi) return 'not a git repo';
  const file = path.join(gi.common, 'info', 'exclude');
  let text = fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '';
  const have = new Set(text.split(/\r?\n/));
  const want = excludeLines(project, gi);
  const add = (onlyLaunchers ? want.slice(-LAUNCHERS.length) : want).filter((l) => !have.has(l));
  if (add.length) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    text += `${text && !text.endsWith('\n') ? '\n' : ''}${MARK}\n${add.join('\n')}\n`;
    fs.writeFileSync(file, text);
  }
  return 'hidden from git (.git/info/exclude)';
}

export function gitUnhide(project) {
  const gi = gitInfo(project);
  if (!gi) return;
  const file = path.join(gi.common, 'info', 'exclude');
  if (!fs.existsSync(file)) return;
  const drop = new Set(excludeLines(project, gi));
  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/).filter((l) => !drop.has(l));
  const cleaned = lines.filter((l, i) => !(l === MARK && (i + 1 >= lines.length || lines[i + 1] === MARK || lines[i + 1] === '')));
  fs.writeFileSync(file, cleaned.join('\n'));
}

export const online = (project) => status(project, 3000);

export async function waitReady(project, { wantVersion, timeoutMs = 120000, busyMs = 15 * 60000, label = '' } = {}) {
  const t0 = Date.now();
  let last = null;
  let lastLog = t0;
  let waiting = 'waiting';
  for (;;) {
    const s = await status(project, 10000);
    let busy = true;
    if (s) {
      last = s;
      busy = !!(s.isCompiling || s.isUpdating);
      const ours = (s.compileErrors || []).filter((e) => e.startsWith(ASSEMBLY + ':'));
      if (!busy) {
        if ((!wantVersion || s.codeVersion === wantVersion) && !ours.length) return { ok: true, status: s };
        if (ours.length && (!wantVersion || s.codeVersion !== wantVersion)) {
          return { ok: false, reason: 'bridge failed to compile, Editor still runs the old version', errors: ours, status: s };
        }
        if (s.isPlaying && wantVersion) {
          return {
            ok: false, unverified: true, deferred: true, status: s,
            reason: `in Play mode: Unity compiles ${wantVersion} when Play stops (the Editor runs ${s.codeVersion} until then)`,
          };
        }
      }
      waiting = s.isCompiling ? 'compiling' : s.isUpdating ? 'importing assets' : 'waiting for the new version';
    } else {
      if (!unityRunning(project)) return { ok: false, unverified: true, reason: 'the Editor closed while updating; it compiles the new version when opened', status: last };
      waiting = 'reloading scripts / not answering';
    }
    const waited = Date.now() - t0;
    if (waited >= (busy ? busyMs : timeoutMs)) break;
    if (Date.now() - lastLog >= 30000) {
      lastLog = Date.now();
      console.log(`    … ${label || project}: ${waiting} (${Math.round(waited / 1000)} s)`);
    }
    await sleep(1500);
  }
  const reason = last?.hasCompileErrors ? 'project has other compile errors, cannot verify'
    : `timed out after ${Math.round((Date.now() - t0) / 1000)} s (${waiting})`;
  return { ok: false, unverified: true, reason, status: last };
}

export function fixManifest(project) {
  const file = path.join(project, 'Packages', 'manifest.json');
  if (!fs.existsSync(file)) return [];
  const text = fs.readFileSync(file, 'utf8');
  const m = JSON.parse(text.replace(/^\uFEFF/, ''));
  m.dependencies ??= {};
  const did = [];
  if (m.dependencies[LEGACY_PKG]) {
    delete m.dependencies[LEGACY_PKG];
    did.push(`removed old package ${LEGACY_PKG} (the bridge already contains that code)`);
  }
  const lock = readJson(path.join(project, 'Packages', 'packages-lock.json'), {});
  const removedLegacy = did.length > 0;
  if (!m.dependencies['com.unity.ugui'] && (removedLegacy || !lock.dependencies?.['com.unity.ugui'])) {
    const [maj, min] = unityVersion(project).split('.').map((n) => parseInt(n, 10));
    const v = lock.dependencies?.['com.unity.ugui']?.version || (maj > 2023 || (maj === 2023 && min >= 2) ? '2.0.0' : '1.0.0');
    m.dependencies['com.unity.ugui'] = v;
    did.push(`added com.unity.ugui ${v} (the bridge needs uGUI + TextMeshPro)`);
  }
  if (!did.length) return did;
  const indent = /\n( +|\t)"/.exec(text)?.[1] || '  ';
  fs.writeFileSync(file, JSON.stringify(m, null, indent) + (text.endsWith('\n') ? '\n' : ''));
  return did;
}

export async function deploy(project, src, wantVersion) {
  for (const d of fixManifest(project)) console.log(`    Packages/manifest.json: ${d}`);
  syncCopy(project, src);
  if (!(await online(project))) {
    if (!unityRunning(project)) return { ok: true, note: 'copied; Editor is closed, will compile when opened' };
    console.log(`    … ${project}: Editor is open but not answering, waiting`);
    const answered = await waitReady(project, { label: project });
    if (!answered.status && !unityRunning(project)) return { ok: true, note: 'copied; Editor closed, will compile when opened' };
    if (!answered.status) return { ok: false, unverified: true, reason: `copied; the Editor did not answer (${answered.reason}), it compiles the new version when it answers` };
  }
  await call(project, 'refresh', { method: 'POST', timeoutMs: 130000 }).catch((e) => debugSwallow('cli.deploy.refresh', e));
  const r = await waitReady(project, { wantVersion, label: project });
  return r.ok ? { ok: true, note: `Editor running ${r.status.codeVersion}` } : r;
}

export async function deployChannel(channel, wantVersion) {
  const installs = readJson(INSTALLS, {});
  const failures = [];
  for (const [project, info] of Object.entries(installs)) {
    if (info.channel !== channel) continue;
    if (!fs.existsSync(project)) { console.log(`  · ${project}: no longer on disk, skipped`); continue; }
    const r = await deploy(project, sourceFor(channel), wantVersion).catch((e) => ({ ok: false, reason: e.message }));
    if (r.ok) console.log(`  ✔ ${project}: ${r.note}`);
    else if (r.deferred) console.log(`  … ${project}: copied; ${r.reason}`);
    else if (r.unverified) console.log(`  ? ${project}: ${r.reason}`);
    else { console.log(`  ✘ ${project}: ${r.reason}\n      ${(r.errors || []).join('\n      ')}`); failures.push(project); }
  }
  return failures;
}

export function versionOfSource(src) {
  if (isRepoInstall()) return path.basename(src);
  try { return fs.readFileSync(path.join(src, 'version.txt'), 'utf8').trim() || null; } catch (e) { debugSwallow('cli.versionOfSource', e); return null; }
}

export const isFrameWatchArgs = (args) =>
  !args.pid &&
  !args['on-save'] &&
  (args._.length > 1 ||
    args.exprs !== undefined ||
    args.expr !== undefined ||
    args.until !== undefined ||
    args.frames !== undefined ||
    args.seconds !== undefined);

export function watchDebounceMs(args) {
  const n = Number(args?.debounce);
  return Number.isFinite(n) && n >= 0 && args?.debounce !== true && args?.debounce !== '' ? n : 30;
}

export async function readStdin(cmd) {
  const ctx = reqCtx();
  if (ctx && Object.prototype.hasOwnProperty.call(ctx, 'isTTY')) {
    if (ctx.isTTY) {
      throw new Error(
        `${cmd} - reads from stdin, but stdin is a terminal. Pipe input (PowerShell: @' ... '@ | node tools/unitylab.mjs ${cmd} -, bash: <<'EOF') or pass --file.`
      );
    }
    return String(ctx.stdin ?? '').replace(/^\uFEFF/, '');
  }
  if (process.stdin.isTTY) {
    throw new Error(
      `${cmd} - reads from stdin, but stdin is a terminal. Pipe input (PowerShell: @' ... '@ | node tools/unitylab.mjs ${cmd} -, bash: <<'EOF') or pass --file.`
    );
  }
  const chunks = [];
  for await (const c of process.stdin) chunks.push(typeof c === 'string' ? Buffer.from(c) : c);
  return Buffer.concat(chunks).toString('utf8').replace(/^\uFEFF/, '');
}

export function bodyFromArgs(args) {
  const body = {};
  for (const [k, v] of Object.entries(args)) {
    if (k === '_' || k === 'game' || k === 'raw' || k === 'json' || k === 'no-serve' || k === 'as' || k === 'no-wait' || k === 'quiet') continue;
    if (typeof v !== 'string') { body[k] = v; continue; }
    try { body[k] = /^\s*([[{"]|-?\d|true\b|false\b|null\b)/.test(v) ? JSON.parse(v) : v; } catch (e) { debugSwallow('cli.bodyFromArgs', e); body[k] = v; }
  }
  return typeof args.json === 'string' ? { ...body, ...JSON.parse(args.json) } : body;
}
