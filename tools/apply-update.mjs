#!/usr/bin/env node
// apply-update.mjs — self-applying update installer shipped inside every UnityLab release archive.
// Runs from a verified staged directory in %TEMP%\UnityLab-update\<ver>\staged\ so newer versions can
// freely refactor internal file layouts, prune obsolete files, move locked Unity DLLs out to Temp/UnityLab-stale,
// and migrate configuration without relying on Unity's merge-only ImportPackage.
import fs from 'node:fs';
import os from 'node:os';
import net from 'node:net';
import path from 'node:path';
import http from 'node:http';
import zlib from 'node:zlib';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const RETRY_BUF = new Int32Array(new SharedArrayBuffer(4));
const sleepSync = (ms) => {
  try { Atomics.wait(RETRY_BUF, 0, 0, ms); } catch (e) { debugSwallow('apply-update.sleepSync', e); }
};
const norm = (p) => path.resolve(String(p)).replace(/[\\/]+$/, '');
const slash = (p) => String(p).replace(/\\/g, '/');

function debugSwallow(tag, err) {
  try {
    if (process.env.UNITYLAB_DEBUG !== '1') return;
    const label = tag ? String(tag) : 'swallow';
    let detail = '';
    if (err instanceof Error) {
      const code = err.code ? ` [${err.code}]` : '';
      detail = `${err.name || 'Error'}${code}: ${err.message || ''}`;
    } else if (err !== undefined && err !== null) {
      detail = String(err);
    }
    process.stderr.write(`[unitylab:debug] ${label}${detail ? ': ' + detail : ''}\n`);
  } catch {
    // never throw from debug logging
  }
}

function pidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e?.code === 'EPERM'; }
}

function waitPidsExitSync(pids, timeoutMs = 5000) {
  const unique = [...new Set((pids || []).map((n) => Number(n)).filter((n) => Number.isInteger(n) && n > 0))];
  if (!unique.length) return true;
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const alive = unique.filter((pid) => pidAlive(pid));
    if (!alive.length) return true;
    sleepSync(50);
  }
  return unique.every((pid) => !pidAlive(pid));
}

function retryFs(fn, tries = 16, delayMs = 200) {
  for (let i = 0; ; i++) {
    try { return fn(); }
    catch (e) {
      if (i >= tries - 1 || !['EPERM', 'EBUSY', 'EACCES', 'ENOTEMPTY'].includes(e.code)) throw e;
      sleepSync(delayMs);
    }
  }
}

function parseCliArgs(argv) {
  const out = { _: [] };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a.startsWith('--')) {
      const eq = a.indexOf('=');
      if (eq > 0) out[a.slice(2, eq)] = a.slice(eq + 1);
      else if (i + 1 < argv.length && !argv[i + 1].startsWith('--')) out[a.slice(2)] = argv[++i];
      else out[a.slice(2)] = true;
    } else out._.push(a);
  }
  return out;
}

function readJsonSafe(file, fallback = null) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')); }
  catch (e) { if (e?.code !== 'ENOENT') debugSwallow('apply-update.readJsonSafe', e); return fallback; }
}

function writeJsonAtomic(file, obj) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.${crypto.randomBytes(3).toString('hex')}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(obj, null, 2) + '\n', 'utf8');
  try {
    retryFs(() => fs.renameSync(tmp, file));
  } catch (e) {
    try { fs.rmSync(tmp, { force: true }); } catch (de) { debugSwallow('apply-update.writeJsonAtomic.rmTmp', de); }
    throw e;
  }
}

function updateJsonLocked(file, fn, fallback = {}) {
  const lock = file + '.lock';
  const token = crypto.randomBytes(6).toString('hex');
  const deadline = Date.now() + 20000;
  let acquired = false;
  for (let i = 0; ; i++) {
    try {
      const fd = fs.openSync(lock, 'wx');
      try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token })); }
      finally { fs.closeSync(fd); }
      acquired = true;
      break;
    } catch (e) {
      if (e?.code === 'ENOENT') {
        fs.mkdirSync(path.dirname(lock), { recursive: true });
        continue;
      }
      if (e?.code === 'EEXIST') {
        try {
          const raw = fs.readFileSync(lock, 'utf8');
          const holder = JSON.parse(raw);
          const age = Date.now() - fs.statSync(lock).mtimeMs;
          const dead = holder?.pid && holder.pid !== process.pid && !pidAlive(holder.pid);
          if (dead || age > 30000) {
            try { fs.unlinkSync(lock); } catch (ue) { debugSwallow('apply-update.updateJson.unlinkStale', ue); }
            continue;
          }
        } catch (re) { debugSwallow('apply-update.updateJson.readLock', re); }
      } else if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) {
        break;
      }
      if (Date.now() >= deadline) break;
      sleepSync(5 + Math.min(25, i * 2));
    }
  }
  try {
    const cur = readJsonSafe(file, structuredClone(fallback));
    const out = fn(cur);
    const next = out === undefined ? cur : out;
    writeJsonAtomic(file, next);
    return next;
  } finally {
    if (acquired) {
      try {
        const holder = JSON.parse(fs.readFileSync(lock, 'utf8'));
        if (holder?.token === token) fs.unlinkSync(lock);
      } catch (e) { debugSwallow('apply-update.updateJson.release', e); }
    }
  }
}

function httpJsonSimple(port, urlPath, { method = 'GET', headers = {}, body = null, timeoutMs = 2500 } = {}) {
  return new Promise((resolve) => {
    const payload = body !== null ? Buffer.from(typeof body === 'string' ? body : JSON.stringify(body), 'utf8') : null;
    const req = http.request({
      hostname: '127.0.0.1',
      port,
      path: urlPath.startsWith('/') ? urlPath : '/' + urlPath,
      method,
      headers: {
        ...(payload ? { 'Content-Type': 'application/json', 'Content-Length': payload.length } : {}),
        ...headers,
      },
      timeout: timeoutMs,
    }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        const raw = Buffer.concat(chunks).toString('utf8');
        let data = null;
        try { data = JSON.parse(raw); } catch (e) { debugSwallow('apply-update.httpJson.parse', e); data = { raw }; }
        resolve({ ok: res.statusCode >= 200 && res.statusCode < 300, status: res.statusCode, data });
      });
    });
    req.on('error', (e) => { debugSwallow('apply-update.httpJson.err', e); resolve({ ok: false, status: 0, data: null }); });
    req.on('timeout', () => {
      try { req.destroy(); } catch (e) { debugSwallow('apply-update.httpJson.destroy', e); }
      resolve({ ok: false, status: 0, data: null });
    });
    if (payload) req.write(payload);
    req.end();
  });
}

function pipeRpcOnce(pipe, payload, timeoutMs = 800) {
  return new Promise((resolve) => {
    const sock = net.connect(pipe);
    sock.setEncoding('utf8');
    let buf = '';
    let settled = false;
    const finish = (val) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try { sock.destroy(); } catch (e) { debugSwallow('apply-update.pipeRpc.destroy', e); }
      resolve(val);
    };
    const timer = setTimeout(() => finish(null), timeoutMs);
    sock.on('connect', () => {
      try { sock.write(JSON.stringify(payload) + '\n'); }
      catch (e) { debugSwallow('apply-update.pipeRpc.write', e); finish(null); }
    });
    sock.on('data', (chunk) => {
      buf += chunk;
      const nl = buf.indexOf('\n');
      if (nl >= 0) {
        try { finish(JSON.parse(buf.slice(0, nl))); }
        catch (e) { debugSwallow('apply-update.pipeRpc.json', e); finish(null); }
      }
    });
    sock.on('error', (e) => { debugSwallow('apply-update.pipeRpc.err', e); finish(null); });
    sock.on('close', () => finish(null));
  });
}

async function stopCliServersInHome(homeDir) {
  const serversDir = path.join(homeDir, 'cli-servers');
  if (!fs.existsSync(serversDir)) return [];
  const pids = [];
  let files = [];
  try { files = fs.readdirSync(serversDir).filter((x) => x.endsWith('.json')); }
  catch (e) { debugSwallow('apply-update.stopCliServers.readdir', e); return []; }
  for (const f of files) {
    const id = f.slice(0, -5);
    const stateFile = path.join(serversDir, f);
    const tokFile = path.join(serversDir, `${id}.tok`);
    const info = readJsonSafe(stateFile, null);
    let token = '';
    try { token = fs.readFileSync(tokFile, 'utf8').trim(); }
    catch (e) { if (e?.code !== 'ENOENT') debugSwallow('apply-update.stopCliServers.readTok', e); }
    if (info?.pipe && token) {
      const r = await pipeRpcOnce(info.pipe, { stop: 1, token }, 800);
      if (r?.ok && Number.isInteger(r.pid)) pids.push(r.pid);
    }
    if (Number.isInteger(info?.pid) && info.pid > 0) pids.push(info.pid);
    try { fs.rmSync(stateFile, { force: true }); } catch (e) { debugSwallow('apply-update.stopCliServers.rmState', e); }
    try { fs.rmSync(tokFile, { force: true }); } catch (e) { debugSwallow('apply-update.stopCliServers.rmTok', e); }
  }
  return [...new Set(pids)];
}

async function queryBridgeStatus(project) {
  const dir = path.join(project, 'Library', 'UnityLab');
  const info = readJsonSafe(path.join(dir, 'bridge.json'));
  if (!info?.port) return null;
  let token = '';
  try { token = fs.readFileSync(path.join(dir, 'token.txt'), 'utf8').trim(); }
  catch (e) { if (e?.code !== 'ENOENT') debugSwallow('apply-update.queryStatus.tok', e); }
  const r = await httpJsonSimple(info.port, '/status', {
    method: 'GET',
    headers: token ? { 'X-Bridge-Token': token } : {},
    timeoutMs: 2000,
  });
  return r.ok ? { ...r.data, _port: info.port, _token: token } : null;
}

async function stopProjectHotPatch(project) {
  const hp = readJsonSafe(path.join(project, 'Library', 'UnityLab', 'hotpatch.json'));
  if (!hp?.port) return { stopped: false, pid: 0 };
  const pid = Number(hp.pid) || 0;
  const r = await httpJsonSimple(hp.port, '/quit', {
    method: 'POST',
    headers: hp.token ? { 'X-HotPatch-Token': hp.token } : {},
    body: {},
    timeoutMs: 1500,
  });
  return { stopped: r.ok, pid };
}

async function notifyBridgeRefresh(project) {
  const st = await queryBridgeStatus(project);
  if (!st?._port) return false;
  const r = await httpJsonSimple(st._port, '/refresh', {
    method: 'POST',
    headers: st._token ? { 'X-Bridge-Token': st._token } : {},
    body: {},
    timeoutMs: 5000,
  });
  return r.ok;
}

function isUnityProjectDir(dir) {
  return fs.existsSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt')) && fs.existsSync(path.join(dir, 'Assets'));
}

function isBridgeGitTracked(project) {
  try {
    const out = execFileSync('git', ['-C', project, 'ls-files', '--', 'Assets/UnityLab'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
      timeout: 5000,
      windowsHide: true,
    }).trim();
    return out.length > 0;
  } catch (e) {
    debugSwallow('apply-update.isBridgeGitTracked', e);
    return false;
  }
}

function realNative(p) {
  try { return fs.realpathSync.native(p); }
  catch (e) { debugSwallow('apply-update.realNative', e); return path.resolve(p); }
}

function ensureGitExclude(project) {
  try {
    const out = execFileSync('git', ['-C', project, 'rev-parse', '--show-toplevel', '--git-common-dir'], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
      timeout: 5000,
      windowsHide: true,
    }).trim();
    const lines = out.split(/\r?\n/);
    if (lines.length < 2) return;
    const top = norm(lines[0]);
    const commonRaw = lines[1].trim();
    const commonDir = path.isAbsolute(commonRaw) ? norm(commonRaw) : norm(path.resolve(project, commonRaw));
    if (!commonDir) return;
    const excludeFile = path.join(commonDir, 'info', 'exclude');
    fs.mkdirSync(path.dirname(excludeFile), { recursive: true });
    let cur = fs.existsSync(excludeFile) ? fs.readFileSync(excludeFile, 'utf8') : '';
    const base = path.relative(realNative(top), realNative(project));
    const rel = (sub) => '/' + slash(base ? path.join(base, sub) : sub);
    const need = [
      `${rel('Assets/UnityLab')}/`,
      `${rel('Assets/UnityLab')}.meta`,
      `${rel('Temp/UnityLab')}/`,
      rel('unitylab.cmd'),
      rel('unitylab'),
    ];
    const existing = new Set(cur.split(/\r?\n/).map((l) => l.trim()));
    const toAdd = need.filter((line) => !existing.has(line) && !existing.has(line.replace(/^\//, '')));
    if (toAdd.length) {
      cur = (cur && !cur.endsWith('\n') ? cur + '\n' : cur) + toAdd.join('\n') + '\n';
      fs.writeFileSync(excludeFile, cur, 'utf8');
    }
  } catch (e) {
    debugSwallow('apply-update.ensureGitExclude', e);
  }
}

function sweepStaleInDir(rootDir, subDirs) {
  const sweepOne = (dir, recursive) => {
    if (!fs.existsSync(dir)) return;
    let entries;
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); }
    catch (e) { debugSwallow('apply-update.sweepStale.readdir', e); return; }
    for (const e of entries) {
      const full = path.join(dir, e.name);
      if (e.isDirectory()) {
        if (recursive) sweepOne(full, true);
      } else if (e.name.endsWith('.old-unitylab') || e.name.endsWith('.unitylab-tmp')) {
        try { fs.rmSync(full, { force: true }); }
        catch (re) { debugSwallow('apply-update.sweepStale.rm', re); }
      }
    }
  };
  sweepOne(rootDir, false);
  for (const s of subDirs) sweepOne(path.join(rootDir, s), true);
}

function sha256FileSync(filePath) {
  const hash = crypto.createHash('sha256');
  const buf = Buffer.allocUnsafe(65536);
  const fd = fs.openSync(filePath, 'r');
  try {
    for (;;) {
      const n = fs.readSync(fd, buf, 0, buf.length, null);
      if (n <= 0) break;
      hash.update(n === buf.length ? buf : buf.subarray(0, n));
    }
  } finally {
    fs.closeSync(fd);
  }
  return hash.digest('hex');
}

// Streams/copies file atomically by size + streaming SHA-256 (avoids loading 90MB node.exe into RAM).
function copyFileLockedSafe(srcPath, destPath, staleMover) {
  fs.mkdirSync(path.dirname(destPath), { recursive: true });
  const srcStat = fs.statSync(srcPath);
  if (fs.existsSync(destPath)) {
    try {
      const destStat = fs.statSync(destPath);
      if (destStat.size === srcStat.size && sha256FileSync(destPath) === sha256FileSync(srcPath)) {
        return false;
      }
    } catch (e) {
      debugSwallow('apply-update.copyFile.compare', e);
    }
  }
  const tmp = `${destPath}.${process.pid}.${crypto.randomBytes(3).toString('hex')}.unitylab-tmp`;
  fs.copyFileSync(srcPath, tmp);
  try {
    try {
      retryFs(() => fs.renameSync(tmp, destPath), 4, 80);
    } catch (e) {
      if (!fs.existsSync(destPath)) throw e;
      staleMover(destPath);
      retryFs(() => fs.renameSync(tmp, destPath), 8, 120);
    }
    return true;
  } catch (e) {
    try { if (fs.existsSync(tmp)) fs.rmSync(tmp, { force: true }); }
    catch (de) { debugSwallow('apply-update.copyFile.rmTmp', de); }
    throw e;
  }
}

// Writes small in-memory buffer atomically; if destination is locked, moves old file out first.
function writeFileLockedSafe(destPath, data, staleMover) {
  fs.mkdirSync(path.dirname(destPath), { recursive: true });
  if (fs.existsSync(destPath)) {
    try {
      const st = fs.statSync(destPath);
      if (st.size === data.length && fs.readFileSync(destPath).equals(data)) return false;
    } catch (e) {
      debugSwallow('apply-update.writeFile.compare', e);
    }
  }
  const tmp = `${destPath}.${process.pid}.${crypto.randomBytes(3).toString('hex')}.unitylab-tmp`;
  fs.writeFileSync(tmp, data);
  try {
    try {
      retryFs(() => fs.renameSync(tmp, destPath), 4, 80);
    } catch (e) {
      if (!fs.existsSync(destPath)) throw e;
      staleMover(destPath);
      retryFs(() => fs.renameSync(tmp, destPath), 8, 120);
    }
    return true;
  } catch (e) {
    try { if (fs.existsSync(tmp)) fs.rmSync(tmp, { force: true }); }
    catch (de) { debugSwallow('apply-update.writeFile.rmTmp', de); }
    throw e;
  }
}

function listFilesRel(baseDir) {
  const out = [];
  const walk = (dir, rel) => {
    if (!fs.existsSync(dir)) return;
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, e.name);
      const r = rel ? `${rel}/${e.name}` : e.name;
      if (e.isDirectory()) walk(full, r);
      else out.push(r);
    }
  };
  walk(baseDir, '');
  return out.sort();
}

function pruneEmptyDirs(dir, keepRoot = true) {
  if (!fs.existsSync(dir)) return;
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    if (e.isDirectory()) pruneEmptyDirs(path.join(dir, e.name), false);
  }
  if (!keepRoot) {
    try {
      if (fs.readdirSync(dir).length === 0) {
        fs.rmdirSync(dir);
        const meta = dir + '.meta';
        if (fs.existsSync(meta)) {
          try { fs.rmSync(meta, { force: true }); }
          catch (de) { debugSwallow('apply-update.pruneDir.rmMeta', de); }
        }
      }
    } catch (e) {
      debugSwallow('apply-update.pruneDir', e);
    }
  }
}

function removeOrMoveLocked(filePath, staleMover) {
  if (!fs.existsSync(filePath)) return false;
  try {
    fs.rmSync(filePath, { force: true });
    return true;
  } catch (e) {
    debugSwallow('apply-update.removeOrMoveLocked.rm', e);
    staleMover(filePath);
    return true;
  }
}

function parseLockHolderPid(raw) {
  const s = String(raw || '').trim();
  if (!s) return 0;
  try {
    const j = JSON.parse(s);
    if (Number.isInteger(j?.pid) && j.pid > 0) return j.pid;
  } catch (e) {
    debugSwallow('apply-update.parseLockPid', e);
  }
  const n = parseInt(s.split(/\r?\n/)[0], 10);
  return Number.isInteger(n) && n > 0 ? n : 0;
}

function acquireHomeLock(homeDir) {
  fs.mkdirSync(homeDir, { recursive: true });
  const lockFile = path.join(homeDir, '.installing.lock');
  const deadline = Date.now() + 60000;
  while (true) {
    try {
      const fd = fs.openSync(lockFile, 'wx');
      fs.writeSync(fd, `${process.pid}\n${Date.now()}\n`);
      return () => {
        try { fs.closeSync(fd); } catch (e) { debugSwallow('apply-update.homeLock.close', e); }
        try { fs.rmSync(lockFile, { force: true }); } catch (e) { debugSwallow('apply-update.homeLock.rm', e); }
      };
    } catch (e) {
      if (e?.code === 'EEXIST') {
        try {
          const raw = fs.readFileSync(lockFile, 'utf8');
          const holderPid = parseLockHolderPid(raw);
          const st = fs.statSync(lockFile);
          const dead = holderPid > 0 && holderPid !== process.pid && !pidAlive(holderPid);
          if (dead || (Date.now() - st.mtimeMs) > 5 * 60 * 1000) {
            fs.rmSync(lockFile, { force: true });
            continue;
          }
        } catch (re) {
          debugSwallow('apply-update.homeLock.inspect', re);
        }
      } else if (!['EACCES', 'EPERM', 'EBUSY'].includes(e?.code)) {
        throw e;
      }
      if (Date.now() >= deadline) break;
      sleepSync(150);
    }
  }
  throw new Error(`Another UnityLab install/update is currently writing to ${homeDir}`);
}

const safeVerTag = (v) => String(v || 'prev').trim().replace(/[^A-Za-z0-9._-]/g, '_') || 'prev';

function verifyJscContainer(filePath) {
  const buf = fs.readFileSync(filePath);
  if (buf.length < 40 || buf.subarray(0, 4).toString('ascii') !== 'ULBC') {
    throw new Error(`Corrupt .jsc container: ${path.basename(filePath)}`);
  }
  const ver = buf.readUInt32LE(4);
  if (ver !== 2 && ver !== 3) {
    throw new Error(`Unsupported .jsc version ${ver} in ${path.basename(filePath)}`);
  }
  const lenBuf = buf.subarray(8, 12);
  const iv12 = buf.subarray(12, 24);
  const tag16 = buf.subarray(24, 40);
  const domain = ver === 3 ? 'ul-bc-v3|' : 'ul-bc-v2|';
  const key = crypto.createHash('sha256')
    .update(Buffer.concat([Buffer.from(domain, 'utf8'), lenBuf, iv12]))
    .digest();
  const decipher = crypto.createDecipheriv('aes-256-gcm', key, iv12);
  decipher.setAuthTag(tag16);
  decipher.setAAD(lenBuf);
  const plain = Buffer.concat([decipher.update(buf.subarray(40)), decipher.final()]);
  if (ver === 3) {
    const raw = zlib.brotliDecompressSync(plain);
    if (!raw.length) throw new Error(`Empty compressed .jsc payload: ${path.basename(filePath)}`);
  }
}

function runHomeSmokeCheck(homeDir, stagedDir) {
  const applyOut = path.join(homeDir, 'tools', 'apply-update.mjs');
  if (!fs.existsSync(applyOut)) {
    throw new Error('Post-sync smoke check failed: tools/apply-update.mjs missing after sync');
  }
  const homeNodeExe = path.join(homeDir, 'node', 'node.exe');
  const hasHomeNode = fs.existsSync(homeNodeExe);
  const smokeNode = hasHomeNode ? homeNodeExe : process.execPath;

  if (hasHomeNode && fs.existsSync(path.join(stagedDir, 'node', 'node.exe'))) {
    const nv = execFileSync(homeNodeExe, ['--version'], { encoding: 'utf8', timeout: 10000, windowsHide: true }).trim();
    if (!/^v\d+\./.test(nv)) {
      throw new Error(`Post-sync smoke check failed: unexpected bundled node version "${nv}"`);
    }
  }

  const unitylabExe = path.join(homeDir, 'tools', 'unitylab.exe');
  if (fs.existsSync(unitylabExe)) {
    const exeHelp = execFileSync(unitylabExe, ['help'], {
      cwd: homeDir,
      env: { ...process.env, UNITYLAB_HOME: homeDir, UNITYLAB_NO_SERVE: '1', UNITYLAB_AUTOUP: '0' },
      encoding: 'utf8',
      timeout: 15000,
      windowsHide: true,
    });
    if (!exeHelp || !/UnityLab/i.test(exeHelp)) {
      throw new Error('Post-sync smoke check failed: unitylab.exe help produced empty output');
    }
  }

  const unitylabOut = path.join(homeDir, 'tools', 'unitylab.mjs');
  const bootOut = path.join(homeDir, 'tools', '_boot.mjs');
  if (fs.existsSync(unitylabOut)) {
    if (fs.existsSync(bootOut)) {
      const toolsDir = path.join(homeDir, 'tools');
      for (const f of fs.readdirSync(toolsDir)) {
        if (f.endsWith('.jsc')) verifyJscContainer(path.join(toolsDir, f));
      }
    }
    const helpOut = execFileSync(smokeNode, [unitylabOut, 'help'], {
      cwd: homeDir,
      env: { ...process.env, UNITYLAB_HOME: homeDir, UNITYLAB_NO_SERVE: '1', UNITYLAB_AUTOUP: '0' },
      encoding: 'utf8',
      timeout: 15000,
      windowsHide: true,
    });
    if (!helpOut || !/UnityLab/i.test(helpOut)) {
      throw new Error('Post-sync smoke check failed: unitylab.mjs help produced empty output');
    }
  }
}

function backupManagedHome(homeDir, rollbackDir, stagedHasNode = false) {
  fs.mkdirSync(rollbackDir, { recursive: true });
  const backupSubs = stagedHasNode ? ['tools', 'bridge', 'node'] : ['tools', 'bridge'];
  for (const sub of backupSubs) {
    const src = path.join(homeDir, sub);
    if (!fs.existsSync(src)) continue;
    for (const rel of listFilesRel(src)) {
      if (rel.endsWith('.old-unitylab') || rel.endsWith('.unitylab-tmp')) continue;
      if (`${sub}/${rel}`.toLowerCase().startsWith('tools/hotpatch/run/')) continue;
      const dst = path.join(rollbackDir, sub, rel);
      fs.mkdirSync(path.dirname(dst), { recursive: true });
      fs.copyFileSync(path.join(src, rel), dst);
    }
  }
  for (const rootFile of ['version.txt', '.install-ok']) {
    const p = path.join(homeDir, rootFile);
    if (fs.existsSync(p)) {
      fs.copyFileSync(p, path.join(rollbackDir, rootFile));
    }
  }
  if (!stagedHasNode) {
    const nodeDir = path.join(homeDir, 'node');
    if (fs.existsSync(nodeDir)) {
      for (const nf of ['version.txt', 'LICENSE.txt']) {
        const np = path.join(nodeDir, nf);
        if (fs.existsSync(np)) {
          const dst = path.join(rollbackDir, 'node', nf);
          fs.mkdirSync(path.dirname(dst), { recursive: true });
          fs.copyFileSync(np, dst);
        }
      }
    }
  }
}

function restoreManagedHomeFromRollback(homeDir, rollbackDir, movedRecords, staleMover, stagedHasNode = false) {
  const backupFiles = listFilesRel(rollbackDir);
  const backupSet = new Set(backupFiles.map((r) => r.toLowerCase()));
  for (const rel of backupFiles) {
    copyFileLockedSafe(path.join(rollbackDir, rel), path.join(homeDir, rel), staleMover);
  }
  const restoreSubs = stagedHasNode ? ['tools', 'bridge', 'node'] : ['tools', 'bridge'];
  for (const sub of restoreSubs) {
    const subDir = path.join(homeDir, sub);
    if (!fs.existsSync(subDir)) continue;
    for (const rel of listFilesRel(subDir)) {
      const fullRel = `${sub}/${rel}`;
      if (rel.endsWith('.old-unitylab') || rel.endsWith('.unitylab-tmp')) continue;
      if (fullRel.toLowerCase().startsWith('tools/hotpatch/run/')) continue;
      if (!backupSet.has(fullRel.toLowerCase())) {
        removeOrMoveLocked(path.join(homeDir, fullRel), staleMover);
      }
    }
    pruneEmptyDirs(subDir, true);
    if (stagedHasNode && sub === 'node' && !fs.existsSync(path.join(rollbackDir, 'node'))) {
      try {
        if (fs.readdirSync(subDir).length === 0) fs.rmdirSync(subDir);
      } catch (e) {
        debugSwallow('apply-update.rollback.rmEmptyNodeDir', e);
      }
    }
  }
  for (let i = movedRecords.length - 1; i >= 0; i--) {
    const rec = movedRecords[i];
    if (!fs.existsSync(rec.moved)) continue;
    const relOrig = slash(path.relative(homeDir, rec.orig)).toLowerCase();
    if (backupSet.has(relOrig)) {
      try { fs.rmSync(rec.moved, { force: true }); }
      catch (e) { debugSwallow('apply-update.rollback.rmSupersededMoved', e); }
      continue;
    }
    try {
      if (fs.existsSync(rec.orig)) staleMover(rec.orig);
      retryFs(() => fs.renameSync(rec.moved, rec.orig), 8, 120);
    } catch (e) {
      debugSwallow('apply-update.rollback.restoreMoved', e);
    }
  }
}

function recordVersionSnapshot(homeDir, version) {
  if (!version) return;
  try {
    const versionsRoot = path.join(homeDir, 'versions');
    const verDir = path.join(versionsRoot, safeVerTag(version));
    fs.mkdirSync(verDir, { recursive: true });
    for (const sub of ['tools', 'bridge']) {
      const src = path.join(homeDir, sub);
      if (!fs.existsSync(src)) continue;
      for (const rel of listFilesRel(src)) {
        if (rel.endsWith('.old-unitylab') || rel.endsWith('.unitylab-tmp')) continue;
        if (`${sub}/${rel}`.toLowerCase().startsWith('tools/hotpatch/run/')) continue;
        const dst = path.join(verDir, sub, rel);
        fs.mkdirSync(path.dirname(dst), { recursive: true });
        fs.copyFileSync(path.join(src, rel), dst);
      }
    }
    fs.writeFileSync(path.join(verDir, 'version.txt'), version + '\n', 'utf8');
    // Keep at most 2 recent version snapshots to bound disk usage
    const dirs = fs.readdirSync(versionsRoot, { withFileTypes: true })
      .filter((d) => d.isDirectory() && !d.name.startsWith('.'))
      .map((d) => ({ name: d.name, mtime: fs.statSync(path.join(versionsRoot, d.name)).mtimeMs }))
      .sort((a, b) => b.mtime - a.mtime);
    for (const old of dirs.slice(2)) {
      if (old.name === safeVerTag(version)) continue;
      fs.rmSync(path.join(versionsRoot, old.name), { recursive: true, force: true });
    }
  } catch (e) {
    debugSwallow('apply-update.recordVersionSnapshot', e);
  }
}

export function syncHomeFromStaged(stagedDir, homeDir) {
  const releaseLock = acquireHomeLock(homeDir);
  try {
    const installOkFile = path.join(homeDir, '.install-ok');
    try { fs.rmSync(installOkFile, { force: true }); }
    catch (e) { debugSwallow('apply-update.syncHome.rmInstallOk', e); }
    sweepStaleInDir(homeDir, ['tools', 'bridge', 'node', 'versions']);
    // Sweep abandoned rollback dirs from earlier interrupted runs
    try {
      for (const e of fs.readdirSync(homeDir, { withFileTypes: true })) {
        if (e.isDirectory() && e.name.startsWith('.rollback-')) {
          fs.rmSync(path.join(homeDir, e.name), { recursive: true, force: true });
        }
      }
    } catch (e) { debugSwallow('apply-update.syncHome.sweepRollback', e); }

    let oldVer = 'prev';
    try {
      const v = fs.readFileSync(path.join(homeDir, 'version.txt'), 'utf8').trim();
      if (v) oldVer = v;
    } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('apply-update.syncHome.readOldVer', e); }

    const stagedHasNode = fs.existsSync(path.join(stagedDir, 'node'));
    const rollbackDir = path.join(homeDir, `.rollback-${safeVerTag(oldVer)}-${process.pid}`);
    backupManagedHome(homeDir, rollbackDir, stagedHasNode);

    const movedRecords = [];
    const moveLockedHome = (p) => {
      const bak = `${p}.${Date.now()}.${crypto.randomBytes(2).toString('hex')}.old-unitylab`;
      retryFs(() => fs.renameSync(p, bak), 10, 120);
      movedRecords.push({ orig: p, moved: bak });
    };

    try {
      const stagedFiles = listFilesRel(stagedDir);
      const stagedSet = new Set(stagedFiles.map((r) => r.toLowerCase()));
      let updatedFiles = 0;
      let version = '';

      // Apply node/ first so bundled node.exe matches new .jsc V8 bytecode before .jsc replacement
      const orderedFiles = [...stagedFiles].sort((a, b) => {
        const aNode = a.toLowerCase().startsWith('node/') ? 0 : 1;
        const bNode = b.toLowerCase().startsWith('node/') ? 0 : 1;
        return aNode - bNode;
      });

      for (const rel of orderedFiles) {
        if (rel === 'version.txt') {
          version = fs.readFileSync(path.join(stagedDir, rel), 'utf8').trim();
          continue;
        }
        const srcPath = path.join(stagedDir, rel);
        const dest = path.join(homeDir, rel);
        if (copyFileLockedSafe(srcPath, dest, moveLockedHome)) updatedFiles++;
      }

      // Exact-sync prune strictly inside managed subtrees (tools/, bridge/, and node/ only if staged includes node/)
      // Never touches license.json, .clock, state/, workers/, spares/, locks/, cli-servers/, templates/, versions/
      const managedTrees = ['tools', 'bridge'];
      if (stagedHasNode) managedTrees.push('node');
      let prunedFiles = 0;
      for (const sub of managedTrees) {
        const subDir = path.join(homeDir, sub);
        if (!fs.existsSync(subDir)) continue;
        for (const rel of listFilesRel(subDir)) {
          const fullRel = `${sub}/${rel}`;
          if (rel.endsWith('.old-unitylab') || rel.endsWith('.unitylab-tmp')) continue;
          if (fullRel.toLowerCase().startsWith('tools/hotpatch/run/')) continue;
          if (!stagedSet.has(fullRel.toLowerCase())) {
            if (removeOrMoveLocked(path.join(homeDir, fullRel), moveLockedHome)) prunedFiles++;
          }
        }
        pruneEmptyDirs(subDir, true);
      }

      runHomeSmokeCheck(homeDir, stagedDir);

      if (version) {
        writeFileLockedSafe(path.join(homeDir, 'version.txt'), Buffer.from(version + '\n', 'utf8'), moveLockedHome);
      }
      writeFileLockedSafe(installOkFile, Buffer.from((version || '') + '\n', 'utf8'), moveLockedHome);
      recordVersionSnapshot(homeDir, version);
      return { version, updatedFiles, prunedFiles };
    } catch (syncErr) {
      try {
        restoreManagedHomeFromRollback(homeDir, rollbackDir, movedRecords, (p) => {
          const bak = `${p}.${Date.now()}.${crypto.randomBytes(2).toString('hex')}.old-unitylab`;
          retryFs(() => fs.renameSync(p, bak), 10, 120);
        }, stagedHasNode);
      } catch (rbErr) {
        debugSwallow('apply-update.syncHome.rollback', rbErr);
      }
      throw syncErr;
    } finally {
      try { fs.rmSync(rollbackDir, { recursive: true, force: true }); }
      catch (e) { debugSwallow('apply-update.syncHome.rmRollback', e); }
    }
  } finally {
    releaseLock();
  }
}

function hashPackageRelPath(rel) {
  const normRel = String(rel || '').replace(/\\/g, '/').trim().toLowerCase();
  return crypto.createHash('sha256').update('ul-s2|' + normRel, 'utf8').digest('hex').slice(0, 16);
}

function isSafeManifestRelPath(rel, isSourceFile) {
  if (!rel || typeof rel !== 'string') return false;
  const p = rel.trim();
  if (!p || p.includes('\\') || p.includes(':') || p.includes('\0') || p.startsWith('/') || p.includes('..')) return false;
  if (!p.startsWith('Editor/') && !p.startsWith('Runtime/')) return false;
  if (isSourceFile) return /\.(cs|asmdef|asmref)$/i.test(p);
  return p === 'Editor/UnityLab.Editor.dll' || p === 'Editor/UnityLab.Modules.pak' || p === 'Runtime/UnityLab.Runtime.dll';
}

function parsePackageModeFile(modeFilePath) {
  if (!fs.existsSync(modeFilePath)) return null;
  try {
    const raw = fs.readFileSync(modeFilePath, 'utf8').replace(/^\uFEFF/, '');
    const lines = raw.split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
    if (!lines.length) return null;
    const mode = lines[0].toLowerCase();
    if (mode !== 'protected' && mode !== 'source') return null;

    const sourcePaths = new Set();
    const sourceHashes = new Set();
    const bins = new Set();
    for (let i = 1; i < lines.length; i++) {
      const line = lines[i];
      if (line.startsWith('files-gz:')) {
        const gz = Buffer.from(line.slice('files-gz:'.length).trim(), 'base64');
        const txt = zlib.gunzipSync(gz, { maxOutputLength: 4 * 1024 * 1024 }).toString('utf8');
        for (const item of txt.split(/\r?\n/)) {
          const t = item.trim();
          if (isSafeManifestRelPath(t, true)) sourcePaths.add(t.toLowerCase());
        }
      } else if (line.startsWith('files-sha256-gz:')) {
        const gz = Buffer.from(line.slice('files-sha256-gz:'.length).trim(), 'base64');
        const txt = zlib.gunzipSync(gz, { maxOutputLength: 4 * 1024 * 1024 }).toString('utf8');
        for (const item of txt.split(/\r?\n/)) {
          const t = item.trim().toLowerCase();
          if (/^[0-9a-f]{16}$/.test(t)) sourceHashes.add(t);
        }
      } else if (line.startsWith('bins:')) {
        for (const item of line.slice('bins:'.length).split(',')) {
          const t = item.trim();
          if (isSafeManifestRelPath(t, false)) bins.add(t.toLowerCase());
        }
      }
    }
    if (bins.size === 0) {
      bins.add('editor/unitylab.editor.dll');
      bins.add('editor/unitylab.modules.pak');
      bins.add('runtime/unitylab.runtime.dll');
    }
    return {
      mode,
      hasManifest: sourcePaths.size > 0 || sourceHashes.size > 0,
      sourcePaths,
      sourceHashes,
      bins,
    };
  } catch (e) {
    debugSwallow('apply-update.parsePackageModeFile', e);
    return null;
  }
}

const KNOWN_UNITYLAB_STATIC_FILES = new Set([
  'version.txt',
  'package-mode.txt',
  'readme.md',
  'changelog.md',
  'eula.txt',
  'third-party-notices.txt',
  'editor/window/unitylabwindow.uss',
  'tools/unitylab-tools.tar.gz',
  'tools/unitylab-node.tar.gz',
]);

export function syncProjectBridge(project, bridgeSrcDir, homeDir, { activeProject = false, forceGit = false } = {}) {
  const proj = norm(project);
  if (!isUnityProjectDir(proj)) return { project: proj, ok: false, skipped: true, reason: 'not a Unity project' };
  const destRoot = path.join(proj, 'Assets', 'UnityLab');
  if (!fs.existsSync(destRoot)) return { project: proj, ok: false, skipped: true, reason: 'Assets/UnityLab not installed' };

  const gitTracked = isBridgeGitTracked(proj);
  if (gitTracked && !forceGit && !activeProject) {
    return { project: proj, ok: true, skipped: true, gitTracked: true, reason: 'skipped (Assets/UnityLab is tracked by git; pass --force-git to update)' };
  }

  const staleDir = path.join(proj, 'Temp', 'UnityLab-stale');
  const moveLockedToTemp = (p) => {
    fs.mkdirSync(staleDir, { recursive: true });
    const bak = path.join(staleDir, `${path.basename(p)}.${Date.now()}.${crypto.randomBytes(3).toString('hex')}.bak`);
    retryFs(() => fs.renameSync(p, bak), 12, 150);
  };

  // Sweep previously staled DLLs in Temp/UnityLab-stale if unlocked
  if (fs.existsSync(staleDir)) {
    for (const f of fs.readdirSync(staleDir)) {
      try { fs.rmSync(path.join(staleDir, f), { force: true }); }
      catch (e) { debugSwallow('apply-update.syncProject.sweepStale', e); }
    }
  }

  // Read existing package-mode.txt BEFORE overwriting so S2 pruning preserves custom user files inside Assets/UnityLab/.
  const oldManifest = parsePackageModeFile(path.join(destRoot, 'package-mode.txt'));
  const newManifest = parsePackageModeFile(path.join(bridgeSrcDir, 'package-mode.txt'));
  const hasS2Manifest = !!(oldManifest && oldManifest.hasManifest);

  const s2Paths = new Set();
  const s2Hashes = new Set();
  const s2Bins = new Set();
  for (const m of [oldManifest, newManifest]) {
    if (!m) continue;
    for (const p of m.sourcePaths) s2Paths.add(p);
    for (const h of m.sourceHashes) s2Hashes.add(h);
    for (const b of m.bins) s2Bins.add(b);
  }

  const srcFiles = listFilesRel(bridgeSrcDir);
  const srcSet = new Set(srcFiles.map((r) => r.toLowerCase()));
  let updated = 0;
  let pruned = 0;

  // 1. Write / replace every file from bridgeSrcDir (moving locked DLLs to Temp/UnityLab-stale first)
  for (const rel of srcFiles) {
    const srcPath = path.join(bridgeSrcDir, rel);
    const dest = path.join(destRoot, rel);
    if (copyFileLockedSafe(srcPath, dest, moveLockedToTemp)) updated++;
  }

  // 2. Prune obsolete UnityLab files (preserving .ignore and user custom scripts when package-mode.txt manifest is present)
  const existingFiles = listFilesRel(destRoot);
  const nonMeta = existingFiles.filter((r) => !r.endsWith('.meta'));
  const metas = existingFiles.filter((r) => r.endsWith('.meta'));
  const prunedAssetSet = new Set();

  const shouldPruneRel = (rel) => {
    const lower = rel.toLowerCase();
    if (srcSet.has(lower)) return false;
    if (!hasS2Manifest) return true; // legacy pre-S2 v0.9.9 install without package-mode.txt
    if (s2Paths.has(lower)) return true;
    if (s2Bins.has(lower)) return true;
    if (KNOWN_UNITYLAB_STATIC_FILES.has(lower)) return true;
    if (/\.(cs|asmdef|asmref)$/i.test(lower) && (lower.startsWith('editor/') || lower.startsWith('runtime/'))) {
      if (s2Hashes.has(hashPackageRelPath(rel))) return true;
    }
    return false;
  };

  for (const rel of nonMeta) {
    if (rel === '.ignore') continue;
    if (rel.endsWith('.unitylab-tmp')) {
      try { fs.rmSync(path.join(destRoot, rel), { force: true }); }
      catch (e) { debugSwallow('apply-update.syncProject.rmTmp', e); }
      continue;
    }
    if (shouldPruneRel(rel)) {
      if (removeOrMoveLocked(path.join(destRoot, rel), moveLockedToTemp)) {
        pruned++;
        prunedAssetSet.add(rel.toLowerCase());
      }
    }
  }

  // Delete .meta ONLY for files whose underlying asset was pruned (or legacy orphan UnityLab .meta when !hasS2Manifest)
  for (const relMeta of metas) {
    const lowerMeta = relMeta.toLowerCase();
    if (srcSet.has(lowerMeta)) continue;
    const baseRel = relMeta.slice(0, -5);
    const baseLower = baseRel.toLowerCase();
    const assetStillExists = fs.existsSync(path.join(destRoot, baseRel));
    if (assetStillExists) continue;
    if (!hasS2Manifest || prunedAssetSet.has(baseLower) || shouldPruneRel(baseRel)) {
      if (removeOrMoveLocked(path.join(destRoot, relMeta), moveLockedToTemp)) pruned++;
    }
  }
  pruneEmptyDirs(destRoot, true);

  // 3. Ensure .ignore and tools.json + git exclude (if not tracked)
  const ign = path.join(destRoot, '.ignore');
  if (!fs.existsSync(ign)) {
    try { fs.writeFileSync(ign, '# UnityLab tool folder\n*\n', 'utf8'); }
    catch (e) { debugSwallow('apply-update.syncProject.writeIgnore', e); }
  }
  if (!gitTracked) ensureGitExclude(proj);
  try {
    writeJsonAtomic(path.join(proj, 'Library', 'UnityLab', 'tools.json'), {
      root: norm(homeDir),
      cli: norm(path.join(homeDir, 'tools', 'unitylab.mjs')),
    });
  } catch (e) {
    debugSwallow('apply-update.syncProject.writeToolsJson', e);
  }

  return { project: proj, ok: true, skipped: false, gitTracked, updated, pruned };
}

function registerInInstalls(homeDir, project) {
  const installsPath = path.join(homeDir, 'state', 'installs.json');
  const key = norm(project);
  try {
    updateJsonLocked(installsPath, (cur) => {
      const existing = Object.keys(cur).find((k) => k.toLowerCase() === key.toLowerCase());
      const rec = existing ? cur[existing] : { channel: 'current' };
      if (existing && existing !== key) delete cur[existing];
      cur[key] = { ...rec, channel: rec.channel || 'current', updatedAt: new Date().toISOString() };
    }, {});
  } catch (e) {
    debugSwallow('apply-update.registerInInstalls', e);
  }
}

function readRegisteredProjects(homeDir) {
  const installs = readJsonSafe(path.join(homeDir, 'state', 'installs.json'), {}) || {};
  const out = [];
  for (const [proj, info] of Object.entries(installs)) {
    const ch = info?.channel || 'current';
    if (ch === 'dev' || ch.startsWith('pin:')) continue;
    if (fs.existsSync(proj) && isUnityProjectDir(proj)) out.push(norm(proj));
  }
  return out;
}

export async function applyStagedUpdate({
  stagedDir,
  homeDir,
  project = null,
  allProjects = false,
  forceGit = false,
  noRefresh = false,
  allowPlay = false,
}) {
  if (!stagedDir || !fs.existsSync(stagedDir)) throw new Error(`Staged update directory not found: ${stagedDir}`);
  if (!homeDir) throw new Error('Target UnityLab home directory (--home) is required');
  const absStaged = norm(stagedDir);
  const absHome = norm(homeDir);
  const absProj = project ? norm(project) : null;

  // 1. Collect all target projects FIRST
  const targetProjects = [];
  const seen = new Set();
  const addProj = (p) => {
    const n = norm(p);
    const k = n.toLowerCase();
    if (!seen.has(k)) { seen.add(k); targetProjects.push(n); }
  };
  if (absProj) addProj(absProj);
  if (allProjects) {
    for (const p of readRegisteredProjects(absHome)) addProj(p);
  }

  // 2. Pre-flight: NEVER mutate homeDir if ANY target project is currently in Play Mode (uses BridgeServer's `isPlaying`)
  if (!allowPlay && targetProjects.length > 0) {
    const statuses = await Promise.all(targetProjects.map(async (p) => ({
      project: p,
      st: await queryBridgeStatus(p).catch((e) => { debugSwallow('apply-update.preflightStatus', e); return null; }),
    })));
    const playingProjects = statuses.filter((x) => x.st?.isPlaying === true).map((x) => x.project);
    if (playingProjects.length > 0) {
      throw new Error(
        `Unity Editor is currently in Play Mode (${playingProjects.join(', ')}). Stop Play Mode first, then apply the update.`
      );
    }
  }

  // 3. Stop cliserve daemons and HotPatch daemons, then wait for PIDs to exit so DLLs/files are unlocked
  const cliPids = await stopCliServersInHome(absHome).catch((e) => { debugSwallow('apply-update.stopCliServers', e); return []; });
  const hpResults = await Promise.all(
    targetProjects.map((p) => stopProjectHotPatch(p).catch((e) => { debugSwallow('apply-update.stopHotPatch', e); return { stopped: false, pid: 0 }; }))
  );
  const hpPids = hpResults.map((r) => r.pid).filter((pid) => pid > 0);
  waitPidsExitSync([...cliPids, ...hpPids], 5000);

  // 4. Transactional exact-sync of %LOCALAPPDATA%\UnityLab (with conditional smoke check & auto-rollback)
  const homeResult = syncHomeFromStaged(absStaged, absHome);

  // 5. Exact-sync Assets/UnityLab in target projects (S2 manifest-safe)
  const bridgeDir = path.join(absHome, 'bridge');
  const projectResults = [];
  if (fs.existsSync(bridgeDir)) {
    for (const p of targetProjects) {
      const isActive = absProj !== null && p.toLowerCase() === absProj.toLowerCase();
      const res = syncProjectBridge(p, bridgeDir, absHome, { activeProject: isActive, forceGit });
      if (res.ok && !res.skipped) {
        registerInInstalls(absHome, p);
        if (!noRefresh) {
          res.refreshed = await notifyBridgeRefresh(p).catch((e) => { debugSwallow('apply-update.notifyRefresh', e); return false; });
        }
      }
      projectResults.push(res);
    }
  }

  return {
    ok: true,
    version: homeResult.version,
    home: absHome,
    homeUpdatedFiles: homeResult.updatedFiles,
    homePrunedFiles: homeResult.prunedFiles,
    projects: projectResults,
  };
}

async function main() {
  const args = parseCliArgs(process.argv.slice(2));
  const res = await applyStagedUpdate({
    stagedDir: args.staged,
    homeDir: args.home || process.env.UNITYLAB_HOME || path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'UnityLab'),
    project: typeof args.project === 'string' ? args.project : null,
    allProjects: !!args['all-projects'] || !!args.all,
    forceGit: !!args['force-git'],
    noRefresh: !!args['no-refresh'],
    allowPlay: !!args['allow-play'],
  });
  if (args.json) {
    process.stdout.write(JSON.stringify(res) + '\n');
  } else {
    console.log(`✔ Updated UnityLab tools to v${res.version} (${res.homeUpdatedFiles} updated, ${res.homePrunedFiles} removed)`);
    for (const p of res.projects) {
      if (p.skipped) console.log(`  · ${p.project}: ${p.reason}`);
      else console.log(`  ✔ ${p.project}: ${p.updated} updated, ${p.pruned} removed${p.refreshed ? ' · Editor refreshed' : ''}${p.gitTracked ? ' · note: git-tracked' : ''}`);
    }
  }
}

const normReal = (p) => {
  try { return fs.realpathSync(p).toLowerCase(); } catch { return path.resolve(p).toLowerCase(); }
};
const isMain = typeof __UNITYLAB_APPLY_MAIN__ !== 'undefined'
  ? __UNITYLAB_APPLY_MAIN__
  : (process.argv[1] && normReal(process.argv[1]) === normReal(fileURLToPath(import.meta.url)));
if (isMain) {
  main().catch((e) => {
    const asJson = process.argv.includes('--json');
    if (asJson) process.stdout.write(JSON.stringify({ ok: false, error: e.message }) + '\n');
    else process.stderr.write(`✘ Update apply failed: ${e.message}\n`);
    process.exit(1);
  });
}
