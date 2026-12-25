// Kiểm không cần Unity cho B9: CLI server nhận lệnh mang dấu bản code khác thì trả "stale" và tự tắt; CLI mỏng chạy trực tiếp
// và mở server mới; ping có dấu bản code.
// Chạy: node tools/tests/test-serve.mjs
import fs from 'node:fs';
import os from 'node:os';
import net from 'node:net';
import path from 'node:path';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { pipeNameFor, queryCliServer, spawnCliServerInBackground, stopCliServers } from '../cliserve.mjs';
import { serverKey, readServerToken } from '../cli-common.mjs';
import { unitylabHome } from '../state-file.mjs';
import { codeStamp } from '../code-stamp.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const CLI = path.join(ROOT, 'tools', 'unitylab.mjs');
const EXE = path.join(ROOT, 'tools', 'unitylab.exe');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}

function rpc(pipe, payload, timeoutMs = 3000) {
  return new Promise((resolve) => {
    const sock = net.connect(pipe);
    let buf = '';
    const t = setTimeout(() => { sock.destroy(); resolve(null); }, timeoutMs);
    sock.on('connect', () => sock.write(JSON.stringify(payload) + '\n'));
    sock.on('data', (c) => { buf += c.toString('utf8'); });
    sock.on('close', () => { clearTimeout(t); try { resolve(JSON.parse(buf.split('\n')[0])); } catch { resolve(null); } });
    sock.on('error', () => { clearTimeout(t); resolve(null); });
  });
}
async function waitServer(project, pred, ms = 8000) {
  const t0 = Date.now();
  while (Date.now() - t0 < ms) {
    const st = await queryCliServer(project).catch(() => null);
    if (pred(st)) return st;
    await sleep(100);
  }
  return null;
}
const pidAlive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };

// server mở từ tiến trình có UNITYLAB_SESSION: biến này KHÔNG được lọt sang lệnh của người gọi khác (mục env leak)
process.env.UNITYLAB_SESSION = 'leaker-session';

// gửi một yêu cầu, đọc mọi dòng tới khi server đóng; opts.go: gửi "go" sau ack (handshake), opts.dropAfterAck: đóng ngay sau ack
function rpcLines(pipe, payload, { go = false, dropAfterAck = false, timeoutMs = 20000 } = {}) {
  return new Promise((resolve) => {
    const sock = net.connect(pipe);
    let buf = '';
    const lines = [];
    const done = () => { clearTimeout(t); resolve(lines); };
    const t = setTimeout(() => { sock.destroy(); }, timeoutMs);
    sock.on('connect', () => sock.write(JSON.stringify(payload) + '\n'));
    sock.on('data', (c) => {
      buf += c.toString('utf8');
      let nl;
      while ((nl = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, nl); buf = buf.slice(nl + 1);
        let m = null; try { m = JSON.parse(line); } catch { /* */ }
        if (!m) continue;
        lines.push(m);
        if (m.ack && dropAfterAck) { sock.destroy(); return; }
        if (m.ack && go) sock.write('go\n');
      }
    });
    sock.on('close', done);
    sock.on('error', () => {});
  });
}
const outText = (lines) => lines.filter((m) => m.o).map((m) => m.d).join('');

const proj = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-serve-'));
fs.mkdirSync(path.join(proj, 'Assets'));
fs.mkdirSync(path.join(proj, 'ProjectSettings'));
fs.writeFileSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');

try {
  await runCase('ping reports the code stamp the server loaded', async () => {
    spawnCliServerInBackground(proj);
    const st = await waitServer(proj, (s) => s?.ok);
    assert.ok(st, 'CLI server did not start');
    assert.equal(st.stamp, codeStamp());
    return `pid ${st.pid}`;
  });

  await runCase('request with a different code stamp gets "stale" and the old server exits', async () => {
    const st = await queryCliServer(proj);
    const token = readServerToken(unitylabHome(), serverKey(ROOT, proj));
    const r = await rpc(pipeNameFor(ROOT, proj), { token, argv: ['status', '--game', proj], cwd: ROOT, env: {}, stamp: 'not-the-loaded-code' });
    assert.equal(r?.stale, 1, 'expected { stale: 1 }, got ' + JSON.stringify(r));
    for (let i = 0; i < 50 && pidAlive(st.pid); i++) await sleep(100);
    assert.equal(pidAlive(st.pid), false, 'stale server did not exit');
    return `old pid ${st.pid} exited`;
  });

  await runCase('thin CLI still answers and a fresh server comes up', async () => {
    const out = execFileSync(process.execPath, [CLI, 'status', '--game', proj], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
    assert.match(out, /release|Editor|bridge|not installed|installed/i, 'unexpected status output: ' + out.slice(0, 200));
    const st = await waitServer(proj, (s) => s?.ok);
    assert.ok(st, 'no CLI server after the next command');
    assert.equal(st.stamp, codeStamp());
    return `new pid ${st.pid}`;
  });

  await runCase('unauthenticated pipe request is rejected and non-servable command gets { direct: 1 }', async () => {
    const pipe = pipeNameFor(ROOT, proj);
    const unauth = await rpc(pipe, { argv: ['help', 'status'], cwd: ROOT, env: {}, stamp: codeStamp() });
    assert.equal(unauth?.ok, false);
    assert.match(unauth?.error || '', /unauthorized/i);

    const badTok = await rpc(pipe, { token: 'wrong-token', argv: ['help', 'status'], cwd: ROOT, env: {}, stamp: codeStamp() });
    assert.equal(badTok?.ok, false);
    assert.match(badTok?.error || '', /unauthorized/i);

    const token = readServerToken(unitylabHome(), serverKey(ROOT, proj));
    const dir = await rpc(pipe, { token, argv: ['status', '--scan', proj], cwd: ROOT, env: {}, stamp: codeStamp() });
    assert.equal(dir?.direct, 1, 'expected { direct: 1 } for status --scan, got ' + JSON.stringify(dir));
    return 'unauth rejected + direct=1 verified';
  });

  await runCase('matching code stamp is served normally', async () => {
    const token = readServerToken(unitylabHome(), serverKey(ROOT, proj));
    const r = await rpc(pipeNameFor(ROOT, proj), { token, argv: ['help', 'status'], cwd: ROOT, env: {}, stamp: codeStamp() });
    assert.ok(!r?.stale, 'matching stamp must not be stale');
  });

  await runCase('handshake: a request whose client leaves before "go" is never run', async () => {
    const pipe = pipeNameFor(ROOT, proj);
    const token = readServerToken(unitylabHome(), serverKey(ROOT, proj));
    const before = (await queryCliServer(proj)).requests;
    const lines = await rpcLines(pipe, { token, argv: ['help', 'status'], cwd: ROOT, env: {}, stamp: codeStamp(), handshake: 1 }, { dropAfterAck: true });
    assert.ok(lines.some((m) => m.ack), 'no ack');
    await sleep(300);
    assert.equal((await queryCliServer(proj)).requests, before, 'server ran a request the client had abandoned');
    const ran = await rpcLines(pipe, { token, argv: ['help', 'status'], cwd: ROOT, env: {}, stamp: codeStamp(), handshake: 1 }, { go: true });
    assert.ok(ran.some((m) => m.done), 'request with "go" did not finish: ' + JSON.stringify(ran).slice(0, 200));
    assert.equal((await queryCliServer(proj)).requests, before + 1);
  });

  await runCase('env leak: the server\'s own UNITYLAB_SESSION never reaches another caller', async () => {
    const pipe = pipeNameFor(ROOT, proj);
    const token = readServerToken(unitylabHome(), serverKey(ROOT, proj));
    const ask = async (env) => {
      const lines = await rpcLines(pipe, { token, argv: ['queue', '--game', proj, '--raw'], cwd: ROOT, env, pid: process.pid, ppid: 4242, stamp: codeStamp(), handshake: 1 }, { go: true });
      const text = outText(lines);
      const j = JSON.parse(text.slice(text.indexOf('{'), text.lastIndexOf('}') + 1));
      return j.session;
    };
    const none = await ask({});
    assert.notEqual(none, 'leaker-session', 'caller without UNITYLAB_SESSION got the session of whoever started the server');
    assert.equal(none, 'ppid-4242');
    assert.equal(await ask({ UNITYLAB_SESSION: 'mine' }), 'mine');
    return `no session -> ${none}`;
  });

  await runCase('thin CLI forwards UNITYLAB_* / UNITY_* and goes through the server', async () => {
    const before = (await queryCliServer(proj)).requests;
    const env = { ...process.env, UNITYLAB_SESSION: 'thin-caller' };
    const out = execFileSync(process.execPath, [CLI, 'queue', '--game', proj, '--raw'], { encoding: 'utf8', env, stdio: ['ignore', 'pipe', 'pipe'] });
    const j = JSON.parse(out.slice(out.indexOf('{'), out.lastIndexOf('}') + 1));
    assert.equal(j.session, 'thin-caller');
    assert.equal((await queryCliServer(proj)).requests, before + 1, 'thin CLI did not use the server');
  });

  await runCase('unitylab.exe parity: --print-pipe, --print-stamp, --scan parsing, --argv-file, and pipe forwarding', async () => {
    if (process.platform !== 'win32') return 'skipped (win32 only)';
    assert.ok(fs.existsSync(EXE), `expected tools/unitylab.exe at ${EXE}`);
    const exeStamp = execFileSync(EXE, ['--print-stamp'], { encoding: 'utf8', cwd: ROOT, stdio: ['ignore', 'pipe', 'pipe'] }).trim();
    assert.equal(exeStamp, codeStamp(), 'unitylab.exe --print-stamp must match Node codeStamp()');

    const exePipeProj = execFileSync(EXE, ['--print-pipe', '--game', proj], { encoding: 'utf8', cwd: ROOT, stdio: ['ignore', 'pipe', 'pipe'] }).trim();
    assert.equal(exePipeProj, pipeNameFor(ROOT, proj), 'unitylab.exe --print-pipe --game must match pipeNameFor()');

    const exePipeScan = execFileSync(EXE, ['--print-pipe', '--scan', 'C:\\Proj', 'status'], { encoding: 'utf8', cwd: ROOT, stdio: ['ignore', 'pipe', 'pipe'] }).trim();
    assert.equal(exePipeScan, pipeNameFor(ROOT, null), '--scan C:\\Proj must not break positional command/pipe computation');

    // Native Rust execution via unitylab.exe + --argv-file (does not need cliserve)
    const nativeArgFile = path.join(proj, 'exe-native-args.bin');
    fs.writeFileSync(nativeArgFile, `queue\0--game\0${proj}\0--raw\0`, 'utf8');
    const nativeOut = execFileSync(EXE, ['--argv-file', nativeArgFile], {
      encoding: 'utf8',
      cwd: ROOT,
      env: { ...process.env, UNITYLAB_SESSION: 'exe-native' },
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    const jNative = JSON.parse(nativeOut.slice(nativeOut.indexOf('{'), nativeOut.lastIndexOf('}') + 1));
    assert.equal(jNative.session, 'exe-native');
    assert.equal(fs.existsSync(nativeArgFile), false, '--argv-file must be removed after native execution');

    // Pipe forwarding via unitylab.exe + --argv-file (with UNITYLAB_NO_NATIVE_CMDS=1 to exercise cliserve fallback)
    const before = (await queryCliServer(proj)).requests;
    const argFile = path.join(proj, 'exe-args.bin');
    fs.writeFileSync(argFile, `queue\0--game\0${proj}\0--raw\0`, 'utf8');
    const env = { ...process.env, UNITYLAB_SESSION: 'exe-caller', UNITYLAB_NO_NATIVE_CMDS: '1' };
    const exeOut = execFileSync(EXE, ['--argv-file', argFile], { encoding: 'utf8', cwd: ROOT, env, stdio: ['ignore', 'pipe', 'pipe'] });
    const j = JSON.parse(exeOut.slice(exeOut.indexOf('{'), exeOut.lastIndexOf('}') + 1));
    assert.equal(j.session, 'exe-caller');
    assert.equal((await queryCliServer(proj)).requests, before + 1, 'unitylab.exe --argv-file must forward through running CLI server');
    assert.equal(fs.existsSync(argFile), false, '--argv-file must be removed after forwarding');
    return `stamp=${exeStamp.slice(0, 8)}, native + pipe parity + --argv-file forwarded`;
  });
} finally {
  await stopCliServers({ project: proj }).catch(() => {});
  await sleep(200);
  fs.rmSync(proj, { recursive: true, force: true });
}

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} serve tests failed` : `✔ ${results.length}/${results.length} serve tests passed`);
process.exitCode = failed.length ? 1 : 0;
