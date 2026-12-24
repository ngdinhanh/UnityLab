// cliserve.mjs — long-lived per-project CLI daemon (`unitylab serve`) over Named Pipe with token auth & clean handshake.
import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnOutsideAsync } from './spawn-outside.mjs';
import { debugSwallow } from './debug-log.mjs';
import { reqStore, installConsoleRouter } from './reqctx.mjs';
import { codeStamp } from './code-stamp.mjs';
import { enableRefWatchers, stopRefWatchers } from './refcheck.mjs';
import { enableFsJournal, stopFsJournals } from './fs-journal.mjs';
import { unitylabHome, pidAlive } from './state-file.mjs';
import {
  serverKey, pipeNameFor, serverTokenFile, readServerToken, parseArgs, canUseServe,
} from './cli-common.mjs';

export { serverKey, pipeNameFor, readServerToken };

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const SERVERS_DIR = path.join(unitylabHome(), 'cli-servers');

function stateFileFor(id) {
  return path.join(SERVERS_DIR, `${id}.json`);
}

function tokensEqual(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || !a || !b) return false;
  const ba = Buffer.from(a, 'utf8');
  const bb = Buffer.from(b, 'utf8');
  return ba.length === bb.length && crypto.timingSafeEqual(ba, bb);
}

export function pruneStaleCliServers(dir = SERVERS_DIR, keepId = '') {
  let removed = 0;
  try {
    if (!fs.existsSync(dir)) return 0;
    const now = Date.now();
    for (const f of fs.readdirSync(dir)) {
      if (!f.endsWith('.json')) continue;
      const fid = f.slice(0, -5);
      if (fid === keepId) continue;
      const jsonPath = path.join(dir, f);
      let st;
      try { st = fs.statSync(jsonPath); } catch { continue; }
      if (now - st.mtimeMs < 10000) continue; // skip servers currently starting up
      let pid = 0;
      try { pid = Number(JSON.parse(fs.readFileSync(jsonPath, 'utf8'))?.pid) || 0; } catch { pid = 0; }
      if (pid > 0 && pidAlive(pid)) continue;
      try { fs.rmSync(jsonPath, { force: true }); removed++; } catch (e) { debugSwallow('cliserve.prune.json', e); }
      try { fs.rmSync(path.join(dir, `${fid}.tok`), { force: true }); } catch (e) { debugSwallow('cliserve.prune.tok', e); }
    }
  } catch (e) {
    debugSwallow('cliserve.prune', e);
  }
  return removed;
}

export function spawnCliServerInBackground(project, { idleMin } = {}) {
  if (process.env.UNITYLAB_NO_SERVE === '1') return Promise.resolve();
  try {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const argv = [cli, 'serve', '--daemon'];
    if (project) argv.push('--game', project);
    if (idleMin !== undefined) argv.push('--idle', String(idleMin));
    return spawnOutsideAsync(process.execPath, argv, { cwd: ROOT }).catch((e) => debugSwallow('cliserve.spawnBg', e));
  } catch (e) {
    debugSwallow('cliserve.spawnBg.sync', e);
    return Promise.resolve();
  }
}

function rpcOnce(pipe, payload, timeoutMs = 600) {
  return new Promise((resolve) => {
    const sock = net.connect(pipe);
    sock.setEncoding('utf8');
    let buf = '';
    let settled = false;
    const finish = (val) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try { sock.destroy(); } catch (e) { debugSwallow('cliserve.rpcOnce.destroy', e); }
      resolve(val);
    };
    const timer = setTimeout(() => finish(null), timeoutMs);
    sock.on('connect', () => {
      sock.write(JSON.stringify(payload) + '\n');
    });
    sock.on('data', (chunk) => {
      buf += chunk;
      const nl = buf.indexOf('\n');
      if (nl >= 0) {
        try { finish(JSON.parse(buf.slice(0, nl))); } catch (e) { debugSwallow('cliserve.rpcOnce.json', e); finish(null); }
      }
    });
    sock.on('error', (e) => { debugSwallow('cliserve.rpcOnce.err', e); finish(null); });
    sock.on('close', () => finish(null));
  });
}

export async function queryCliServer(project) {
  const id = serverKey(ROOT, project);
  const pipe = pipeNameFor(ROOT, project);
  const token = readServerToken(unitylabHome(), id);
  if (!token) return { running: false, pipe, project: project || null };
  const r = await rpcOnce(pipe, { ping: 1, token }, 600);
  return r && r.ok ? { running: true, pipe, ...r } : { running: false, pipe, project: project || null };
}

export async function stopCliServers({ project, all = false } = {}) {
  const home = unitylabHome();
  const targets = new Map();
  if (!all) {
    targets.set(serverKey(ROOT, project), { project: project || null, pipe: pipeNameFor(ROOT, project) });
  } else if (fs.existsSync(SERVERS_DIR)) {
    for (const f of fs.readdirSync(SERVERS_DIR).filter((x) => x.endsWith('.json'))) {
      try {
        const info = JSON.parse(fs.readFileSync(path.join(SERVERS_DIR, f), 'utf8'));
        if (info?.pipe) targets.set(f.slice(0, -5), { project: info.project || null, pipe: info.pipe, file: path.join(SERVERS_DIR, f) });
      } catch (e) {
        debugSwallow('cliserve.stopAll.read', e);
      }
    }
    targets.set(serverKey(ROOT, null), { project: null, pipe: pipeNameFor(ROOT, null) });
    if (project) targets.set(serverKey(ROOT, project), { project, pipe: pipeNameFor(ROOT, project) });
  }
  const stopped = [];
  for (const [id, t] of targets) {
    const token = readServerToken(home, id);
    const r = token ? await rpcOnce(t.pipe, { stop: 1, token }, 800) : null;
    if (r?.ok) stopped.push({ pid: r.pid, project: r.project ?? t.project });
    try { fs.rmSync(stateFileFor(id), { force: true }); } catch (e) { debugSwallow('cliserve.stopAll.rmState', e); }
    try { fs.rmSync(serverTokenFile(home, id), { force: true }); } catch (e) { debugSwallow('cliserve.stopAll.rmTok', e); }
  }
  return stopped;
}

export async function runCliServer({ project = null, idleMin } = {}) {
  installConsoleRouter();
  enableRefWatchers(true);
  enableFsJournal(true);
  const loadedStamp = codeStamp();
  const { runCli } = typeof globalThis.__ulLoadJsc === 'function' ? globalThis.__ulLoadJsc('cli-app') : await import('./cli-app.mjs');
  const { stopSessionWatchers, dropLabLeases } = await import('./lab.mjs');
  const home = unitylabHome();
  const id = serverKey(ROOT, project);
  const pipe = pipeNameFor(ROOT, project);
  const stateFile = stateFileFor(id);
  const tokenFile = serverTokenFile(home, id);
  const serverToken = crypto.randomBytes(24).toString('hex');
  const idleMs = Math.max(5000, (Number(idleMin) || Number(process.env.UNITYLAB_SERVE_IDLE_MIN) || 15) * 60000);
  const startedAt = new Date().toISOString();
  const startedMs = Date.now();

  if (process.platform !== 'win32') {
    const existingTok = readServerToken(home, id);
    const alive = existingTok ? await rpcOnce(pipe, { ping: 1, token: existingTok }, 250) : null;
    if (alive?.ok) return;
    try { fs.rmSync(pipe, { force: true }); } catch (e) { debugSwallow('cliserve.rmSock', e); }
  }

  let active = 0;
  let requests = 0;
  let closing = false;
  let shutDownDone = false;
  let idleTimer = null;

  const cleanupState = () => {
    try {
      const cur = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
      if (cur?.pid === process.pid) {
        fs.rmSync(stateFile, { force: true });
        try {
          if (readServerToken(home, id) === serverToken) fs.rmSync(tokenFile, { force: true });
        } catch (e) {
          debugSwallow('cliserve.cleanupToken', e);
        }
      }
    } catch (e) {
      if (e?.code !== 'ENOENT') debugSwallow('cliserve.cleanupState', e);
    }
  };

  const finishShutdown = () => {
    if (shutDownDone) return;
    shutDownDone = true;
    try { enableFsJournal(false); } catch (e) { debugSwallow('cliserve.shutdown.fsj', e); }
    try { stopFsJournals(); } catch (e) { debugSwallow('cliserve.shutdown.stopFsj', e); }
    try { enableRefWatchers(false); } catch (e) { debugSwallow('cliserve.shutdown.ref', e); }
    try { stopRefWatchers(); } catch (e) { debugSwallow('cliserve.shutdown.stopRef', e); }
    try { stopSessionWatchers(); } catch (e) { debugSwallow('cliserve.shutdown.sess', e); }
    try { dropLabLeases(); } catch (e) { debugSwallow('cliserve.shutdown.leases', e); }
    cleanupState();
    process.exit(0);
  };

  const shutdown = () => {
    if (closing) return;
    closing = true;
    clearTimeout(idleTimer);
    try { server.close(); } catch (e) { debugSwallow('cliserve.serverClose', e); }
    if (active === 0) finishShutdown();
  };

  const resetIdle = () => {
    clearTimeout(idleTimer);
    if (!closing && active === 0) {
      idleTimer = setTimeout(shutdown, idleMs);
      idleTimer.unref?.();
    }
  };

  // Write user-only token BEFORE server.listen(pipe) so connecting clients can authenticate immediately.
  try {
    fs.mkdirSync(SERVERS_DIR, { recursive: true, mode: 0o700 });
    fs.writeFileSync(tokenFile, serverToken, { encoding: 'utf8', mode: 0o600 });
  } catch (e) {
    debugSwallow('cliserve.writeToken', e);
  }

  const server = net.createServer((socket) => {
    socket.setEncoding('utf8');
    let buf = '';
    let stage = 'request'; // request -> go -> running
    let pending = null;
    let closedEarly = false;
    let goTimer = null;
    socket.on('error', (e) => debugSwallow('cliserve.socket', e));
    socket.on('close', () => {
      closedEarly = true;
      clearTimeout(goTimer);
      if (stage === 'go' && active === 0) resetIdle();
    });
    socket.on('data', (chunk) => {
      if (stage === 'running') return;
      buf += chunk;
      for (;;) {
        const nl = buf.indexOf('\n');
        if (nl < 0) return;
        const line = buf.slice(0, nl);
        buf = buf.slice(nl + 1);
        if (stage === 'request') {
          let req;
          try { req = JSON.parse(line); } catch (e) { debugSwallow('cliserve.parseReq', e); socket.destroy(); return; }
          if (!req || typeof req !== 'object') { socket.destroy(); return; }
          const r = onRequest(req);
          if (r === 'wait-go') {
            stage = 'go';
            pending = req;
            goTimer = setTimeout(() => { try { socket.destroy(); } catch (e) { debugSwallow('cliserve.goTimeout', e); } }, 5000);
            goTimer.unref?.();
            continue;
          }
          stage = 'running';
          return;
        }
        if (stage === 'go') {
          clearTimeout(goTimer);
          if (closing) {
            try { socket.end(JSON.stringify({ stale: 1, pid: process.pid, stamp: loadedStamp }) + '\n'); }
            catch (e) { debugSwallow('cliserve.goClosing', e); socket.destroy(); }
            return;
          }
          if (line.trim() !== 'go') { socket.destroy(); return; }
          stage = 'running';
          void runRequest(pending);
          return;
        }
      }
    });

    function onRequest(req) {
      if (!tokensEqual(req.token, serverToken)) {
        try {
          socket.end(JSON.stringify({ ok: false, error: 'unauthorized: invalid CLI server token' }) + '\n');
        } catch (e) {
          debugSwallow('cliserve.unauthEnd', e);
          socket.destroy();
        }
        return 'done';
      }

      if (req.ping) {
        socket.end(JSON.stringify({
          ok: true,
          pid: process.pid,
          project,
          startedAt,
          uptimeMs: Date.now() - startedMs,
          requests,
          active,
          idleMin: Math.round((idleMs / 60000) * 100) / 100,
          stamp: loadedStamp,
        }) + '\n');
        resetIdle();
        return 'done';
      }

      if (req.stamp && loadedStamp && req.stamp !== loadedStamp) {
        socket.end(JSON.stringify({ stale: 1, pid: process.pid, stamp: loadedStamp }) + '\n', () => shutdown());
        return 'done';
      }

      if (req.stop) {
        socket.end(JSON.stringify({ ok: true, pid: process.pid, project }) + '\n', () => shutdown());
        return 'done';
      }

      if (closing) {
        socket.end(JSON.stringify({ stale: 1, pid: process.pid, stamp: loadedStamp }) + '\n');
        return 'done';
      }

      const argv = Array.isArray(req.argv) ? req.argv : [];
      if (!canUseServe(parseArgs(argv))) {
        socket.end(JSON.stringify({ direct: 1 }) + '\n');
        resetIdle();
        return 'done';
      }

      clearTimeout(idleTimer);
      send({ ack: 1 });
      if (req.handshake) return 'wait-go';
      void runRequest(req);
      return 'running';
    }

    function send(obj) {
      if (!socket.destroyed && socket.writable) {
        try { socket.write(JSON.stringify(obj) + '\n'); } catch (e) { debugSwallow('cliserve.send', e); }
      }
    }

    async function runRequest(req) {
      if (closedEarly || socket.destroyed || closing) {
        if (closing && active === 0) finishShutdown();
        return;
      }
      active++;
      requests++;
      clearTimeout(idleTimer);
      const env = req.env && typeof req.env === 'object' ? req.env : {};
      const ctx = {
        remote: true,
        cwd: req.cwd || ROOT,
        env,
        pid: req.pid || process.pid,
        ppid: req.ppid || process.ppid,
        session: req.session || env.UNITYLAB_SESSION || null,
        stdin: req.stdin ?? '',
        isTTY: !!req.isTTY,
        exitCode: 0,
        capturedOut: [],
        resolvedProject: null,
        disconnected: false,
        onDisconnect: new Set(),
        writeStdout: (d) => send({ o: 1, d }),
        writeStderr: (d) => send({ o: 2, d }),
      };

      socket.on('close', () => {
        ctx.disconnected = true;
        for (const fn of ctx.onDisconnect) {
          try { fn(); } catch (e) { debugSwallow('cliserve.onDisconnect', e); }
        }
      });

      try {
        await reqStore.run(ctx, () => runCli(req.argv || []));
      } catch (e) {
        send({ o: 2, d: `✘ ${e?.message || e}\n` });
        ctx.exitCode = 1;
      } finally {
        send({ done: 1, code: ctx.exitCode || 0 });
        active--;
        if (closing && active === 0) {
          let exited = false;
          const doneExit = () => { if (exited) return; exited = true; finishShutdown(); };
          setTimeout(doneExit, 200).unref?.();
          try { socket.end(doneExit); } catch (e) { debugSwallow('cliserve.socketEnd', e); doneExit(); }
        } else {
          try { socket.end(); } catch (e) { debugSwallow('cliserve.socketEndNormal', e); }
          resetIdle();
        }
      }
    }
  });

  await new Promise((resolve, reject) => {
    server.once('error', (err) => {
      if (err?.code === 'EADDRINUSE' || err?.code === 'EACCES') resolve(false);
      else reject(err);
    });
    server.listen(pipe, () => resolve(true));
  }).then((listening) => {
    if (!listening) {
      cleanupState();
      process.exit(0);
    }
  });

  try {
    fs.mkdirSync(SERVERS_DIR, { recursive: true, mode: 0o700 });
    fs.writeFileSync(stateFile, JSON.stringify({ pid: process.pid, project, pipe, startedAt }, null, 2) + '\n');
    pruneStaleCliServers(SERVERS_DIR, id);
  } catch (e) {
    debugSwallow('cliserve.writeState', e);
  }

  for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
    try { process.once(sig, shutdown); } catch (e) { debugSwallow('cliserve.sig', e); }
  }
  resetIdle();
  await new Promise(() => {});
}
