#!/usr/bin/env node
// unitylab.mjs — thin CLI launcher: forwards eligible commands to per-project `cliserve` over Named Pipe
// (with token auth + stamp validation), or spawns server in background and runs directly.
import * as nodeModule from 'node:module';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { debugSwallow } from './debug-log.mjs';
import { codeStamp } from './code-stamp.mjs';
import {
  parseArgs, pipeNameFor, readServerToken, forwardedEnv, canUseServe,
  SERVE_CMDS, DIRECT_ONLY_CMDS, IDEMPOTENT_CMDS,
} from './cli-common.mjs';

try { nodeModule.enableCompileCache?.(); } catch (e) { debugSwallow('unitylab.compileCache', e); }

if (process.argv[2] === '--argv-file' && process.argv[3]) {
  const f = process.argv[3];
  const parts = fs.readFileSync(f, 'utf8').split('\0');
  if (parts.at(-1) === '') parts.pop();
  try { fs.rmSync(f, { force: true }); } catch (e) { debugSwallow('unitylab.rmArgvFile', e); }
  process.argv.splice(2, 2, ...parts);
}

const SELF = fileURLToPath(import.meta.url);
const ROOT = path.resolve(path.dirname(SELF), '..');

const ACK_TIMEOUT_MS = Math.max(200, Number(process.env.UNITYLAB_SERVE_ACK_MS) || 5000);

const cleanPath = (cwd, p) => path.resolve(cwd, String(p).replace(/^\\\\\?\\/, '')).replace(/[\\/]+$/, '');
const isUnityProj = (d) =>
  fs.existsSync(path.join(d, 'ProjectSettings', 'ProjectVersion.txt')) && fs.existsSync(path.join(d, 'Assets'));

function findUpUnity(dir) {
  for (let d = cleanPath(dir, dir); ; d = path.dirname(d)) {
    if (isUnityProj(d)) return d;
    if (path.dirname(d) === d) return null;
  }
}

function targetProjectForServe(args, cwd) {
  if (typeof args.game === 'string') {
    const p = cleanPath(cwd, args.game);
    return isUnityProj(p) ? p : null;
  }
  if (process.env.UNITY_PROJECT) {
    const p = cleanPath(cwd, process.env.UNITY_PROJECT);
    if (isUnityProj(p)) return p;
  }
  return findUpUnity(cwd);
}

const pipeFor = (project) => pipeNameFor(ROOT, project);

const pendingBgSpawns = [];
function spawnServerBg(project) {
  const a = [SELF, 'serve', '--daemon'];
  if (project) a.push('--game', project);
  const p = import('./spawn-outside.mjs')
    .then(({ spawnOutsideAsync }) => spawnOutsideAsync(process.execPath, a, { cwd: ROOT }))
    .catch((e) => debugSwallow('unitylab.spawnServerBg', e));
  pendingBgSpawns.push(p);
  return p;
}

function needsStdin(cmd, args) {
  const pos = args._.slice(1);
  if (cmd === 'eval') return args.file === '-' || (args.file === undefined && pos.length === 1 && pos[0] === '-');
  if (cmd === 'edit') return args.file === '-' || args.ops === '-';
  if (cmd === 'scenario') return args.file === '-' || args.steps === '-' || (args.file === undefined && args.steps === undefined && pos.length === 1 && pos[0] === '-');
  return false;
}

async function drainStdin() {
  const chunks = [];
  for await (const c of process.stdin) chunks.push(typeof c === 'string' ? Buffer.from(c) : c);
  return Buffer.concat(chunks).toString('utf8');
}

function tryForward(argv, args, project) {
  const token = readServerToken(ROOT, project);
  if (!token) {
    const cmd = args._[0];
    if (project || (cmd && SERVE_CMDS.has(cmd) && cmd !== 'help' && !args.help)) spawnServerBg(project);
    return Promise.resolve({ handled: false });
  }
  const pipe = pipeFor(project);
  const cmd = args._[0];
  let preReadStdin;
  return new Promise((resolve) => {
    const sock = net.connect(pipe);
    sock.setEncoding('utf8');
    let buf = '';
    let acked = false;
    let wroteOutput = false;
    let done = false;
    let doneCode = 0;
    let finished = false;
    const finish = (val) => {
      if (finished) return;
      finished = true;
      clearTimeout(connTimer);
      clearTimeout(ackTimer);
      try { sock.destroy(); } catch (e) { debugSwallow('unitylab.tryForward.destroy', e); }
      resolve(val);
    };
    let ackTimer = null;
    const connTimer = setTimeout(() => finish({ handled: false, preReadStdin }), 250);

    sock.on('connect', async () => {
      clearTimeout(connTimer);
      try {
        if (needsStdin(cmd, args) && !process.stdin.isTTY) preReadStdin = await drainStdin();
        if (finished) return;
        sock.write(JSON.stringify({
          argv,
          cwd: process.cwd(),
          env: forwardedEnv(),
          stdin: preReadStdin ?? '',
          isTTY: !!process.stdin.isTTY,
          pid: process.pid,
          ppid: process.ppid,
          stamp: codeStamp(),
          token,
          handshake: 1,
        }) + '\n');
        ackTimer = setTimeout(() => finish({ handled: false, preReadStdin }), ACK_TIMEOUT_MS);
      } catch (e) {
        debugSwallow('unitylab.tryForward.connect', e);
        finish({ handled: false, preReadStdin });
      }
    });

    sock.on('data', (chunk) => {
      buf += chunk;
      let nl;
      while ((nl = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, nl);
        buf = buf.slice(nl + 1);
        if (!line) continue;
        let msg;
        try { msg = JSON.parse(line); } catch (e) { debugSwallow('unitylab.tryForward.json', e); continue; }
        if (msg.stale) {
          finish({ handled: false, preReadStdin });
          setTimeout(() => spawnServerBg(project), 150);
          return;
        }
        if (msg.direct) {
          finish({ handled: false, preReadStdin });
          return;
        }
        if (msg.ok === false && msg.error && !acked) {
          finish({ handled: false, preReadStdin });
          return;
        }
        if (msg.ack) {
          if (acked) continue;
          acked = true;
          clearTimeout(ackTimer);
          try { sock.write('go\n'); } catch (e) { debugSwallow('unitylab.tryForward.go', e); }
        }
        else if (msg.o === 1 && msg.d) { wroteOutput = true; process.stdout.write(msg.d); }
        else if (msg.o === 2 && msg.d) { wroteOutput = true; process.stderr.write(msg.d); }
        else if (msg.done) {
          done = true;
          doneCode = msg.code || 0;
          process.exitCode = doneCode;
          finish({ handled: true });
          return;
        }
      }
    });

    const onDisconnect = () => {
      if (done || finished) return;
      if (project || (cmd && SERVE_CMDS.has(cmd) && cmd !== 'help' && !args.help)) spawnServerBg(project);
      if (!acked || (!wroteOutput && (IDEMPOTENT_CMDS.has(cmd) || args.help || !cmd || (!SERVE_CMDS.has(cmd) && !DIRECT_ONLY_CMDS.has(cmd))))) {
        finish({ handled: false, preReadStdin });
      } else {
        process.stderr.write('✘ CLI server disconnected mid-command; restarted in background\n');
        process.exitCode = 1;
        finish({ handled: true });
      }
    };
    sock.on('error', onDisconnect);
    sock.on('close', onDisconnect);
  });
}

const argv = process.argv.slice(2);
const thinArgs = parseArgs(argv);

async function main() {
  try {
    let forwarded = { handled: false };
    if (canUseServe(thinArgs)) {
      const proj = targetProjectForServe(thinArgs, process.cwd());
      forwarded = await tryForward(argv, thinArgs, proj);
    }
    if (!forwarded.handled) {
      const mod = typeof globalThis.__ulLoadJsc === 'function'
        ? globalThis.__ulLoadJsc('cli-app')
        : await import('./cli-app.mjs');
      await mod.runCli(argv, forwarded.preReadStdin !== undefined ? { preReadStdin: forwarded.preReadStdin } : {});
    }
  } finally {
    if (pendingBgSpawns.length) await Promise.allSettled(pendingBgSpawns);
  }
}

main().catch((err) => {
  process.stderr.write(`✘ ${err?.message || err}\n`);
  process.exitCode = 1;
});
