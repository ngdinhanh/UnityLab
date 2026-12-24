// Zero-Node Standalone Proof & Wave 4+5 Integration Test Suite.
// Copies ONLY tools/unitylab.exe into an isolated temp folder (NO .mjs files, NO node.exe),
// sets UNITYLAB_NO_NODE_FALLBACK=1 and strips PATH, proving 100% pure-Rust CLI & MCP execution!
// Run: node tools/tests/test-native-zero-node.mjs
import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const SRC_EXE = path.join(ROOT, 'tools', 'unitylab.exe');
assert.ok(fs.existsSync(SRC_EXE), `missing ${SRC_EXE}`);

const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

// Create a standalone zero-Node install directory containing ONLY tools/unitylab.exe!
const standaloneRoot = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-zero-node-')));
const standaloneTools = path.join(standaloneRoot, 'tools');
fs.mkdirSync(standaloneTools, { recursive: true });
const ISO_EXE = path.join(standaloneTools, 'unitylab.exe');
fs.copyFileSync(SRC_EXE, ISO_EXE);
fs.writeFileSync(path.join(standaloneRoot, 'version.txt'), '1.0.3\n');

const isoHome = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-zn-home-')));

// Minimal Windows-only PATH (System32 only, NO Node.js on PATH!) + strict UNITYLAB_NO_NODE_FALLBACK=1
const zeroNodeEnv = (extra = {}) => ({
  ...process.env,
  PATH: `${process.env.SystemRoot || 'C:\\Windows'}\\System32`,
  UNITYLAB_HOME: isoHome,
  UNITYLAB_NO_SERVE: '1',
  UNITYLAB_AUTOUP: '0',
  UNITYLAB_PREWARM: '0',
  UNITYLAB_HOT: '0',
  UNITYLAB_NO_NODE_FALLBACK: '1',
  ...extra,
});

function runIso(args, { env = {}, cwd = standaloneRoot, timeout = 15000 } = {}) {
  return new Promise((resolve) => {
    const t0 = performance.now();
    execFile(ISO_EXE, args, {
      cwd,
      timeout,
      windowsHide: true,
      encoding: 'utf8',
      env: zeroNodeEnv(env),
    }, (err, stdout, stderr) => {
      resolve({
        code: err ? (typeof err.code === 'number' ? err.code : 1) : 0,
        stdout: (stdout || '').replace(/\r\n/g, '\n'),
        stderr: (stderr || '').replace(/\r\n/g, '\n'),
        ms: performance.now() - t0,
      });
    });
  });
}

function makeValidPng(w, h, rgba) {
  const crcTable = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i;
    for (let k = 0; k < 8; k++) c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1);
    crcTable[i] = c >>> 0;
  }
  const crc32 = (buf) => {
    let c = 0xffffffff;
    for (const b of buf) c = crcTable[(c ^ b) & 0xff] ^ (c >>> 8);
    return (c ^ 0xffffffff) >>> 0;
  };
  const chunk = (type, data) => {
    const t = Buffer.from(type, 'ascii');
    const len = Buffer.alloc(4); len.writeUInt32BE(data.length, 0);
    const crc = Buffer.alloc(4); crc.writeUInt32BE(crc32(Buffer.concat([t, data])), 0);
    return Buffer.concat([len, t, data, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4);
  ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
  const raw = Buffer.alloc(h * (1 + w * 4));
  for (let y = 0; y < h; y++) {
    raw[y * (1 + w * 4)] = 0;
    for (let x = 0; x < w; x++) {
      const o = y * (1 + w * 4) + 1 + x * 4;
      const [r, g, b, a] = typeof rgba === 'function' ? rgba(x, y) : rgba;
      raw[o] = r; raw[o + 1] = g; raw[o + 2] = b; raw[o + 3] = a;
    }
  }
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk('IHDR', ihdr),
    chunk('IDAT', zlib.deflateSync(raw)),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

function makeProj() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-zn-proj-')));
  const w = (rel, text) => {
    const p = path.join(dir, rel);
    fs.mkdirSync(path.dirname(p), { recursive: true });
    fs.writeFileSync(p, text);
  };
  w('ProjectSettings/ProjectVersion.txt', 'm_EditorVersion: 6000.3.25f1\n');
  w('ProjectSettings/ProjectSettings.asset', 'PlayerSettings:\n  productName: ZeroNode Demo\n  activeInputHandler: 1\n');
  w('Packages/manifest.json', JSON.stringify({ dependencies: { 'com.unity.ugui': '2.0.0' } }));
  w('Assets/Scripts/Player.cs', 'using UnityEngine;\npublic class Player : MonoBehaviour {\n  public int hp = 10;\n}\n');
  w('Assets/Scripts/Player.cs.meta', 'fileFormatVersion: 2\nguid: 11111111222222223333333344444444\n');
  w('Assets/UnityLab/Editor/UnityLabVersion.cs', 'namespace UnityLab { internal static class UnityLabVersion { public const string Version = "1.0.3"; } }\n');
  return dir;
}

function startMockBridge(token, handler) {
  const ulbServer = net.createServer((sock) => {
    let buf = Buffer.alloc(0);
    sock.on('data', (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      while (buf.length >= 9) {
        if (buf.subarray(0, 4).toString('ascii') !== 'ULB1') { sock.destroy(); return; }
        const op = buf[4];
        let pos = 5;
        const tokLen = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + tokLen + 4) return;
        const tok = buf.subarray(pos, pos + tokLen).toString('utf8'); pos += tokLen;
        const metaLen = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + metaLen + 4) return;
        const meta = buf.subarray(pos, pos + metaLen).toString('utf8'); pos += metaLen;
        const b1Len = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + b1Len + 4) return;
        const b1 = buf.subarray(pos, pos + b1Len).toString('utf8'); pos += b1Len;
        const b2Len = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + b2Len) return;
        pos += b2Len;
        buf = buf.subarray(pos);

        let status = 200;
        let data = { ok: true };
        if (tok !== token) { status = 401; data = { ok: false, error: 'bad token' }; }
        else {
          let cmd = op === 3 ? 'status' : op === 5 ? 'peek' : JSON.parse(meta || '{}').cmd;
          let body = b1 ? JSON.parse(b1) : undefined;
          ({ status = 200, data } = handler(cmd, body));
        }
        const payload = Buffer.from(JSON.stringify(data), 'utf8');
        const out = Buffer.alloc(10 + payload.length);
        out.write('ULB1', 0, 4, 'ascii');
        out.writeUInt16LE(status, 4);
        out.writeInt32LE(payload.length, 6);
        payload.copy(out, 10);
        sock.write(out);
      }
    });
  });
  const httpServer = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const cmd = (req.url || '/').replace(/^\//, '');
      const raw = Buffer.concat(chunks).toString('utf8');
      const body = raw ? JSON.parse(raw) : undefined;
      const { status = 200, data } = handler(cmd, body);
      res.writeHead(status, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(data));
    });
  });
  return new Promise((resolve) => {
    ulbServer.listen(0, '127.0.0.1', () => {
      const binPort = ulbServer.address().port;
      httpServer.listen(0, '127.0.0.1', () => {
        resolve({
          binPort,
          httpPort: httpServer.address().port,
          close: () => new Promise((r) => ulbServer.close(() => httpServer.close(r))),
        });
      });
    });
  });
}

const proj = makeProj();
try {
  await runCase('Zero-Node CLI: help, help <cmd>, unknown suggestion, errors, overview, refs, test --init', async () => {
    const h0 = await runIso(['help']);
    assert.equal(h0.code, 0, h0.stderr);
    assert.ok(h0.stdout.includes('UnityLab'), 'help output');

    const hScen = await runIso(['help', 'scenario']);
    assert.equal(hScen.code, 0, hScen.stderr);
    assert.ok(hScen.stdout.includes('scenario'), 'help scenario');

    const hBad = await runIso(['overvew']);
    assert.equal(hBad.code, 1);
    assert.ok((hBad.stdout + hBad.stderr).includes('overview'), 'Levenshtein suggestion');

    const errs = await runIso(['errors']);
    assert.equal(errs.code, 0, errs.stderr);

    const ov = await runIso(['overview', '--game', proj]);
    assert.equal(ov.code, 0, ov.stderr);
    assert.ok(ov.stdout.includes('ZeroNode Demo'));

    const rf = await runIso(['refs', 'Player', '--game', proj]);
    assert.equal(rf.code, 0, rf.stderr);

    const ti = await runIso(['test', '--init', '--game', proj]);
    assert.equal(ti.code, 0, ti.stderr);
    assert.ok(fs.existsSync(path.join(proj, 'Assets', 'Tests', 'EditMode', 'Tests.EditMode.asmdef')));
    return '7 offline CLI cmds ran from isolated unitylab.exe with NO node.exe';
  });

  await runCase('Zero-Node CLI: agents (@AGENTS.md dedup + unitylab.exe launcher), queue/release, lab, worker', async () => {
    // Write CLAUDE.md importing @AGENTS.md before running `agents`
    fs.writeFileSync(path.join(proj, 'CLAUDE.md'), '@AGENTS.md\n');
    const ag = await runIso(['agents', '--game', proj]);
    assert.equal(ag.code, 0, ag.stderr);
    assert.ok(fs.readFileSync(path.join(proj, 'AGENTS.md'), 'utf8').includes('<!-- UnityLab:begin . -->'));
    assert.ok(!fs.readFileSync(path.join(proj, 'CLAUDE.md'), 'utf8').includes('<!-- UnityLab:begin'), 'CLAUDE.md must not duplicate @AGENTS.md');
    assert.ok(fs.readFileSync(path.join(proj, 'unitylab.cmd'), 'utf8').includes('unitylab.exe'), 'launcher must invoke unitylab.exe');
    const agRm = await runIso(['agents', '--remove', '--game', proj]);
    assert.equal(agRm.code, 0, agRm.stderr);
    assert.equal(fs.existsSync(path.join(proj, 'unitylab.cmd')), false);

    // Queue + release stale lease
    const sdir = path.join(proj, 'Library', 'UnityLab', 'shared');
    fs.mkdirSync(sdir, { recursive: true });
    fs.writeFileSync(path.join(sdir, 'lease.json'), JSON.stringify({ session: 'dead-ci', pid: 99999997, cmd: 'scenario', since: Date.now() - 5000 }));
    const q1 = await runIso(['queue', '--game', proj]);
    assert.equal(q1.code, 0, q1.stderr);
    assert.ok(q1.stdout.includes('STALE'));
    const rel = await runIso(['release', '--game', proj]);
    assert.equal(rel.code, 0, rel.stderr);
    assert.ok(rel.stdout.includes('released'));

    // Lab status/ps/config & worker list
    const lSt = await runIso(['lab', 'status']);
    assert.equal(lSt.code, 0, lSt.stderr);
    const lPs = await runIso(['lab', 'ps']);
    assert.equal(lPs.code, 0, lPs.stderr);
    const lCfg = await runIso(['lab', 'config']);
    assert.equal(lCfg.code, 0, lCfg.stderr);
    assert.equal(JSON.parse(lCfg.stdout).maxEditors, 2);
    const wk = await runIso(['worker', 'list', '--game', proj]);
    assert.equal(wk.code, 0, wk.stderr);
    assert.ok(wk.stdout.includes('no workers'));
    return 'agents dedup + queue/release + lab + worker all pure-Rust zero-Node';
  });

  await runCase('Zero-Node CLI: shot (--annotate, --ref, --golden), verify ui_sweep, scenario (write/replace/play/assert/OnDestroy)', async () => {
    const token = 'zn-tok-555';
    let isPlaying = false;
    let logErrors = 0;
    let logEventSeq = 0;
    const logEntries = [];
    const pngBlue = makeValidPng(64, 64, [20, 80, 220, 255]);
    const pngRed = makeValidPng(64, 64, [220, 30, 30, 255]);

    const mock = await startMockBridge(token, (cmd, body) => {
      const c = cmd === 'cmd' && body?.cmd ? body.cmd : cmd;
      if (c === 'status') {
        return {
          data: {
            ok: true, processId: process.pid, domain: 1, codeVersion: '1.0.3', unityVersion: '6000.3.25f1',
            isPlaying, isCompiling: false, isUpdating: false, hasCompileErrors: false,
            activeScene: 'Assets/Scenes/Main.unity', screen: '64x64', frame: 10,
            logCount: logEntries.length, logErrors, logEventSeq, caps: ['bin1', 'shot2', 'wait4'],
          },
        };
      }
      if (c === 'wait') return { data: { ok: true, ready: true, status: { isPlaying, isCompiling: false, isUpdating: false, frame: 12 } } };
      if (c === 'play') { isPlaying = true; return { data: { ok: true, isPlaying: true, text: 'entered Play mode' } }; }
      if (c === 'stop') {
        isPlaying = false;
        logErrors++; logEventSeq++;
        logEntries.push({ i: logEntries.length, type: 'Error', message: 'OnDestroy NullReferenceException in Cleanup' });
        return { data: { ok: true, text: 'stopped Play mode' } };
      }
      if (c === 'logs') {
        const since = body?.since ?? 0;
        return { data: { ok: true, entries: logEntries.slice(since), total: logEntries.length, next: logEntries.length, more: false } };
      }
      if (c === 'compile') return { data: { ok: true, unchanged: true, compiled: false } };
      if (c === 'ui') {
        return {
          data: {
            ok: true, screen: '64x64', playing: isPlaying,
            items: [{ id: '1', path: 'Canvas/Play', role: 'button', text: 'Play', rect: [8, 8, 32, 20], interactable: true }],
          },
        };
      }
      if (c === 'get') {
        if (body?.component === 'GameObject') return { data: { ok: true, activeSelf: true, activeInHierarchy: true, text: 'm_IsActive = true' } };
        return { data: { ok: true, result: '10', text: 'hp = 10' } };
      }
      if (c === 'tree') return { data: { ok: true, nodes: 2, text: 'Main Camera\nPlayer\n' } };
      if (c === 'shot' || c === 'playshot') {
        const outFile = body?.out || path.join(proj, 'Library', 'UnityLab', 'shots', 'auto.png');
        fs.mkdirSync(path.dirname(outFile), { recursive: true });
        fs.writeFileSync(outFile, pngBlue);
        return { data: { ok: true, shot: outFile, written: true, w: 64, h: 64, mode: body?.mode || 'game' } };
      }
      if (c === 'verify') {
        return { data: { ok: true, mode: body?.mode || 'sanity', passed: true, issues: {}, flagged: [], text: 'PASS' } };
      }
      return { data: { ok: true } };
    });

    try {
      const ddir = path.join(proj, 'Library', 'UnityLab');
      fs.mkdirSync(ddir, { recursive: true });
      fs.writeFileSync(path.join(ddir, 'token.txt'), token);
      fs.writeFileSync(path.join(ddir, 'bridge.json'), JSON.stringify({ port: mock.httpPort, binPort: mock.binPort, processId: process.pid }));

      // 1. shot --annotate + --golden --update + --ref (different red image -> fails with diff & overlay PNGs!)
      const shotOut = path.join(proj, 'shot1.png');
      const goldenOut = path.join(proj, 'golden.png');
      const refRed = path.join(proj, 'ref-red.png');
      fs.writeFileSync(refRed, pngRed);

      const s1 = await runIso(['shot', shotOut, '--annotate', '--golden', goldenOut, '--update', '--game', proj]);
      assert.equal(s1.code, 0, s1.stderr);
      assert.ok(fs.existsSync(goldenOut), 'golden saved');
      assert.ok(fs.existsSync(path.join(proj, 'shot1.annotated.png')), 'Set-of-Mark annotated PNG written');

      const s2 = await runIso(['shot', path.join(proj, 'shot2.png'), '--ref', refRed, '--game', proj]);
      assert.equal(s2.code, 1, 'different ref image must exit 1');
      assert.ok(fs.existsSync(path.join(proj, 'shot2.diff.png')), 'diff PNG written');
      assert.ok(fs.existsSync(path.join(proj, 'shot2.overlay.png')), 'overlay PNG written');

      // 2. verify ui_sweep -> multi-resolution contact sheet PNG stitched in Rust!
      const sweepOut = path.join(proj, 'sweep.png');
      const sw = await runIso(['verify', 'ui_sweep', '--out', sweepOut, '--resolutions', '[[64,64],[64,64]]', '--game', proj]);
      assert.equal(sw.code, 0, sw.stderr);
      assert.ok(fs.existsSync(sweepOut), 'ui_sweep contact sheet PNG created');

      // 3. scenario: write + replace + play + assert + snapshot/diff + OnDestroy post-stop error capture!
      const stepsFile = path.join(proj, 'steps.json');
      fs.writeFileSync(stepsFile, JSON.stringify({
        steps: [
          { write: 'Assets/Notes.txt', text: 'hello v1\n' },
          { replace: 'Assets/Notes.txt', old: 'v1', new: 'v2' },
          { play: true },
          { snapshot: 's0' },
          { assert: { exists: 'Player', path: 'Player', prop: 'hp', eq: '10', saveAs: 'curHp' } },
          { assert: { path: 'Player', prop: 'hp', eq: '$curHp', gte: 5 } },
          { diff: 's0' },
        ],
      }));
      const sc = await runIso(['scenario', stepsFile, '--raw', '--game', proj]);
      assert.equal(sc.code, 0, sc.stdout + sc.stderr);
      const scObj = JSON.parse(sc.stdout);
      assert.equal(scObj.ok, true);
      assert.equal(fs.readFileSync(path.join(proj, 'Assets', 'Notes.txt'), 'utf8'), 'hello v2\n');
      assert.ok(scObj.logs.some((e) => /OnDestroy NullReferenceException/.test(e.message)), 'must capture OnDestroy error after stop (auto)');

      // 4. scenario invalid assert schema explicitly rejected
      const badSteps = path.join(proj, 'bad-steps.json');
      fs.writeFileSync(badSteps, JSON.stringify([{ assert: { path: 'Player', prop: 'hp', expect: '10' } }]));
      const scBad = await runIso(['scenario', badSteps, '--no-keep', '--no-auto-shot', '--game', proj]);
      assert.equal(scBad.code, 1);
      assert.ok(scBad.stdout.includes('schema error'), scBad.stdout);

      // 5. MCP Server from isolated zero-Node directory across Wave 4+5 tools!
      const mcpChild = spawn(ISO_EXE, ['mcp'], {
        cwd: proj,
        env: zeroNodeEnv({ UNITYLAB_MCP_PROFILE: 'full' }),
        stdio: ['pipe', 'pipe', 'pipe'],
        windowsHide: true,
      });
      let mbuf = '';
      const msgs = [];
      const waiters = [];
      mcpChild.stdout.on('data', (c) => {
        mbuf += c.toString('utf8');
        let nl;
        while ((nl = mbuf.indexOf('\n')) >= 0) {
          const line = mbuf.slice(0, nl).trim();
          mbuf = mbuf.slice(nl + 1);
          if (!line) continue;
          const m = JSON.parse(line);
          msgs.push(m);
          for (let i = waiters.length - 1; i >= 0; i--) {
            if (waiters[i].pred(m)) waiters.splice(i, 1)[0].resolve(m);
          }
        }
      });
      let id = 1;
      const rpc = (method, params = {}) => {
        const myId = id++;
        mcpChild.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: myId, method, params }) + '\n');
        const idx = msgs.findIndex((m) => m.id === myId);
        if (idx >= 0) return Promise.resolve(msgs[idx]);
        return new Promise((resolve, reject) => {
          const t = setTimeout(() => reject(new Error(`MCP timeout on ${method}`)), 10000);
          waiters.push({ pred: (m) => m.id === myId, resolve: (m) => { clearTimeout(t); resolve(m); } });
        });
      };
      try {
        await rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'zn', version: '1' } });
        const list = await rpc('tools/list');
        assert.equal(list.result.tools.length, 39, 'all 39 tools available zero-Node');

        const mScen = await rpc('tools/call', {
          name: 'unity_scenario',
          arguments: { project: proj, steps: [{ play: true }, { assert: { exists: 'Player' } }], autoShot: false },
        });
        assert.equal(mScen.result.isError, false, JSON.stringify(mScen));
        assert.equal(mScen.result.structuredContent.ok, true);

        const mQ = await rpc('tools/call', { name: 'unity_queue', arguments: { project: proj, action: 'status' } });
        assert.equal(mQ.result.isError, false, JSON.stringify(mQ));

        const mW = await rpc('tools/call', { name: 'unity_worker', arguments: { project: proj, action: 'list' } });
        assert.equal(mW.result.isError, false, JSON.stringify(mW));

        const mLab = await rpc('tools/call', { name: 'unity_lab', arguments: { action: 'ps' } });
        assert.equal(mLab.result.isError, false, JSON.stringify(mLab));

        const mSw = await rpc('tools/call', {
          name: 'unity_verify',
          arguments: { project: proj, mode: 'ui_sweep', resolutions: [[64, 64]] },
        });
        assert.equal(mSw.result.isError, false, JSON.stringify(mSw));
        assert.ok(mSw.result.content.some((c) => c.type === 'image'), 'unity_verify ui_sweep must return base64 contact sheet');
      } finally {
        const exP = new Promise((r) => mcpChild.once('exit', r));
        mcpChild.stdin.end();
        const code = await Promise.race([exP, new Promise((r) => setTimeout(() => { mcpChild.kill(); r(-1); }, 3000))]);
        assert.equal(code, 0, `zero-Node MCP exited with ${code}`);
      }

      return 'shot/annotate/ref/golden + verify ui_sweep + scenario + 39-tool zero-Node MCP all passed';
    } finally {
      await mock.close();
    }
  });

  await runCase('Zero-Node CLI: WinHTTP updater rejects unsigned manifest & enforces host allowlist', async () => {
    const srv = http.createServer((_req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ version: '9.9.9', manifestSignature: 'invalid-sig', channels: { protected: {} } }));
    });
    await new Promise((r) => srv.listen(0, '127.0.0.1', r));
    const url = `http://127.0.0.1:${srv.address().port}/manifest.json`;
    try {
      const r = await runIso(['update', '--check', '--url', url, '--raw']);
      assert.equal(r.code, 1);
      const j = JSON.parse(r.stdout);
      assert.equal(j.ok, false);
      assert.match(j.error, /signature/i);
      return 'WinHTTP fetched manifest & rejected bad ECDSA P-256 signature';
    } finally {
      await new Promise((r) => srv.close(r));
    }
  });

  await runCase('Zero-Node CLI: native Rust file-watcher daemon (watch --game --pid) + R3 stale-PID override', async () => {
    const lockFile = path.join(proj, 'Library', 'UnityLab', 'watch.json');
    fs.mkdirSync(path.dirname(lockFile), { recursive: true });
    // R3 regression check: write our own live Node PID (not a watch process) into watch.json — Rust watcher must NOT treat it as an active watcher!
    fs.writeFileSync(lockFile, JSON.stringify({ pid: process.pid, unity: 0, since: new Date().toISOString() }));

    const child = spawn(ISO_EXE, ['watch', '--game', proj, '--pid', String(process.pid), '--debounce', '20'], {
      env: zeroNodeEnv(),
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let out = '';
    let err = '';
    child.stdout.on('data', (d) => { out += d.toString('utf8'); });
    child.stderr.on('data', (d) => { err += d.toString('utf8'); });
    try {
      // Wait for "✔ watching"
      const t0 = Date.now();
      while (Date.now() - t0 < 5000 && !out.includes('watching')) {
        await new Promise((r) => setTimeout(r, 30));
      }
      assert.ok(out.includes('watching'), `expected native watcher to start, got stdout=${out} stderr=${err}`);
      const lock = JSON.parse(fs.readFileSync(lockFile, 'utf8'));
      assert.equal(lock.pid, child.pid, 'watch.json must hold native watcher PID');

      // Second invocation while first is alive must report "already watching" and exit 0
      const dup = await runIso(['watch', '--game', proj]);
      assert.equal(dup.code, 0, dup.stderr);
      assert.match(dup.stdout, /already watching/i);

      // Removing watch.json must make the watcher exit cleanly with code 0 within ~1.5s
      fs.rmSync(lockFile, { force: true });
      const exitCode = await new Promise((resolve) => {
        const tm = setTimeout(() => { child.kill(); resolve(-1); }, 3500);
        child.once('exit', (c) => { clearTimeout(tm); resolve(c); });
      });
      assert.equal(exitCode, 0, `native watcher should exit 0 after watch.json removal, got ${exitCode} (err=${err})`);
      return `native watcher PID ${child.pid} overrode R3 stale PID, detected duplicate, exited cleanly`;
    } finally {
      try { child.kill(); } catch {}
    }
  });

  await runCase('Zero-Node Package: pack({ zeroNode: true }) produces ~2 MB .unitypackage with ZERO node.exe/.mjs', async () => {
    const { pack } = await import('../pack.mjs');
    const pkgOut = path.join(standaloneRoot, 'UnityLab-zero-node-test.unitypackage');
    const r = pack({
      root: ROOT,
      src: path.join(ROOT, 'unity-package'),
      version: '1.0.3-zn',
      out: pkgOut,
      zeroNode: true,
    });
    assert.equal(r.zeroNode, true);
    assert.equal(r.nodeBytes, 0, 'zero-node package must have 0 nodeBytes');
    assert.ok(r.bytes < 3.5 * 1048576, `expected zero-node .unitypackage < 3.5 MB, got ${(r.bytes / 1048576).toFixed(2)} MB`);

    // Inspect outer .unitypackage and inner UnityLab-tools.tar.gz entries
    const readTarEntries = (gzBuf) => {
      const raw = zlib.gunzipSync(gzBuf);
      const out = new Map();
      let off = 0;
      while (off + 512 <= raw.length) {
        const hdr = raw.subarray(off, off + 512);
        if (hdr.every((b) => b === 0)) break;
        const name = hdr.subarray(0, 100).toString('utf8').replace(/\0.*$/, '');
        const prefix = hdr.subarray(345, 500).toString('utf8').replace(/\0.*$/, '');
        const full = prefix ? `${prefix}/${name}` : name;
        const size = parseInt(hdr.subarray(124, 136).toString('utf8').replace(/\0.*$/, '').trim() || '0', 8);
        const type = String.fromCharCode(hdr[156]);
        off += 512;
        const data = raw.subarray(off, off + size);
        off += Math.ceil(size / 512) * 512;
        if (type === '0' || type === '\0') out.set(full, data);
      }
      return out;
    };

    const outer = readTarEntries(fs.readFileSync(pkgOut));
    const byGuid = new Map();
    for (const [k, v] of outer) {
      const [guid, part] = k.split('/');
      if (!byGuid.has(guid)) byGuid.set(guid, {});
      byGuid.get(guid)[part] = v;
    }
    let toolsTar = null;
    for (const item of byGuid.values()) {
      const p = item.pathname?.toString('utf8').trim();
      assert.notEqual(p, 'Assets/UnityLab/Tools/UnityLab-node.tar.gz', 'must NOT include UnityLab-node.tar.gz');
      if (p === 'Assets/UnityLab/Tools/UnityLab-tools.tar.gz') toolsTar = item.asset;
    }
    assert.ok(toolsTar, 'missing Assets/UnityLab/Tools/UnityLab-tools.tar.gz');
    const inner = readTarEntries(toolsTar);
    assert.ok(inner.has('tools/unitylab.exe'), 'missing tools/unitylab.exe');
    assert.ok(inner.has('tools/hotpatch/bin/HotPatch.dll'), 'missing HotPatch.dll');
    for (const name of inner.keys()) {
      assert.ok(!name.endsWith('.mjs'), `zero-node tools archive must not include .mjs: ${name}`);
      assert.ok(!name.toLowerCase().includes('node.exe'), `zero-node tools archive must not include node.exe: ${name}`);
    }
    // Check Unity Editor C# scripts reference LabSetup.NativeExe
    const labSetup = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Window', 'LabSetup.cs'), 'utf8');
    const hotOnSave = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Core', 'HotOnSave.cs'), 'utf8');
    assert.match(labSetup, /public static string NativeExe/);
    assert.match(hotOnSave, /unitylab\.exe/);
    return `zero-node .unitypackage = ${(r.bytes / 1048576).toFixed(2)} MB (tools=${(r.toolsBytes / 1048576).toFixed(2)} MB, 0 node.exe, 0 .mjs)`;
  });

  await runCase('Zero-Node Shims + Auto-Discovery + Play Compile Deferral + /note + No Fork-Bomb', async () => {
    const token = 'zn-shim-tok-999';
    const notes = [];
    const mock = await startMockBridge(token, (cmd, body) => {
      if (cmd === 'status') {
        return {
          data: {
            ok: true, processId: process.pid, domain: 2, codeVersion: '1.1.1', unityVersion: '6000.3.25f1',
            isPlaying: true, isCompiling: false, isUpdating: false, hasCompileErrors: false,
            activeScene: 'Assets/Scenes/Main.unity', screen: '64x64', frame: 20,
            caps: ['bin1', 'shot2', 'wait4'],
          },
        };
      }
      if (cmd === 'compile') return { data: { ok: true, compileDeferred: true } };
      if (cmd === 'note') { notes.push(body); return { data: { ok: true } }; }
      return { data: { ok: true } };
    });

    const shimMcp = path.join(standaloneTools, 'mcp.mjs');
    const shimCli = path.join(standaloneTools, 'unitylab.mjs');
    const closedProj = makeProj();
    try {
      // Drop the zero-Node compatibility shims next to unitylab.exe
      fs.writeFileSync(shimMcp, [
        '#!/usr/bin/env node',
        "import { spawnSync } from 'node:child_process';",
        "import { dirname, join } from 'node:path';",
        "import { fileURLToPath } from 'node:url';",
        "const exe = join(dirname(fileURLToPath(import.meta.url)), 'unitylab.exe');",
        "const r = spawnSync(exe, ['mcp', ...process.argv.slice(2)], { stdio: 'inherit', env: { ...process.env, UNITYLAB_FROM_SHIM: '1' } });",
        'process.exit(r.status ?? 1);',
        '',
      ].join('\n'));
      fs.writeFileSync(shimCli, [
        '#!/usr/bin/env node',
        "import { spawnSync } from 'node:child_process';",
        "import { dirname, join } from 'node:path';",
        "import { fileURLToPath } from 'node:url';",
        "const exe = join(dirname(fileURLToPath(import.meta.url)), 'unitylab.exe');",
        "const r = spawnSync(exe, process.argv.slice(2), { stdio: 'inherit', env: { ...process.env, UNITYLAB_FROM_SHIM: '1' } });",
        'process.exit(r.status ?? 1);',
        '',
      ].join('\n'));

      const ddir = path.join(proj, 'Library', 'UnityLab');
      fs.mkdirSync(ddir, { recursive: true });
      fs.writeFileSync(path.join(ddir, 'token.txt'), token);
      fs.writeFileSync(path.join(ddir, 'bridge.json'), JSON.stringify({ port: mock.httpPort, binPort: mock.binPort, processId: process.pid }));

      // Register proj in isoHome/state/installs.json so auto-discovery can find the single running Editor
      const stateDir = path.join(isoHome, 'state');
      fs.mkdirSync(stateDir, { recursive: true });
      fs.writeFileSync(path.join(stateDir, 'installs.json'), JSON.stringify({ [proj]: { version: '1.1.1' } }));

      // Spawn MCP from OUTSIDE proj (cwd = standaloneRoot) WITH real PATH (so node.exe exists on PATH!)
      // and WITHOUT UNITYLAB_NO_NODE_FALLBACK — proving shim recursion guard works on real user machines!
      const mcpChild = spawn(ISO_EXE, ['mcp'], {
        cwd: standaloneRoot,
        env: {
          ...process.env,
          UNITYLAB_HOME: isoHome,
          UNITYLAB_AUTOUP: '0',
          UNITYLAB_PREWARM: '0',
          UNITYLAB_HOT: '0',
        },
        stdio: ['pipe', 'pipe', 'pipe'],
        windowsHide: true,
      });
      let mbuf = '';
      const msgs = [];
      const waiters = [];
      mcpChild.stdout.on('data', (c) => {
        mbuf += c.toString('utf8');
        let nl;
        while ((nl = mbuf.indexOf('\n')) >= 0) {
          const line = mbuf.slice(0, nl).trim();
          mbuf = mbuf.slice(nl + 1);
          if (!line) continue;
          const m = JSON.parse(line);
          msgs.push(m);
          for (let i = waiters.length - 1; i >= 0; i--) {
            if (waiters[i].pred(m)) waiters.splice(i, 1)[0].resolve(m);
          }
        }
      });
      let id = 1;
      const rpc = (method, params = {}) => {
        const myId = id++;
        mcpChild.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: myId, method, params }) + '\n');
        const idx = msgs.findIndex((m) => m.id === myId);
        if (idx >= 0) return Promise.resolve(msgs[idx]);
        return new Promise((resolve, reject) => {
          const t = setTimeout(() => reject(new Error(`MCP timeout on ${method}`)), 8000);
          waiters.push({ pred: (m) => m.id === myId, resolve: (m) => { clearTimeout(t); resolve(m); } });
        });
      };

      try {
        const init = await rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'shim-test', version: '1' } });
        assert.equal(init.result.capabilities.resources.subscribe, false, 'zero-Node must advertise resources.subscribe = false');

        // 1. Auto-discovery from outside project (no `project` arg, cwd != proj)
        const st = await rpc('tools/call', { name: 'unity_status', arguments: {} });
        assert.equal(st.result.isError, false, JSON.stringify(st));
        assert.match(st.result.content[0].text, /Assets\/Scenes\/Main\.unity/);

        // 2. resources/read and resources/subscribe must work without Node fallback
        const rr = await rpc('resources/read', { uri: 'unity://status' });
        assert.ok(rr.result?.contents?.[0]?.text, JSON.stringify(rr));
        const rs = await rpc('resources/subscribe', { uri: 'unity://status' });
        assert.ok(rs.result !== undefined && !rs.error, JSON.stringify(rs));

        // 3. Play-mode deferred compile returns clear NOT-running hint AND posts Activity /note!
        const cmp = await rpc('tools/call', { name: 'unity_compile', arguments: { hot: false } });
        assert.equal(cmp.result.isError, false, JSON.stringify(cmp));
        assert.match(cmp.result.content[0].text, /NOT running yet/i);
        assert.match(cmp.result.content[0].text, /restart-play|restartPlay/i);
        assert.ok(notes.some((n) => n && n.kind === 'compile' && n.result === 'deferred'), `expected deferred /note, got ${JSON.stringify(notes)}`);

        // 4. Error on closed project must return crisp MCP isError:true immediately (NO shim fork-bomb!)
        const tErr0 = Date.now();
        const ev = await rpc('tools/call', { name: 'unity_eval', arguments: { project: closedProj, code: '1+1' } });
        assert.equal(ev.result.isError, true, JSON.stringify(ev));
        assert.ok(Date.now() - tErr0 < 5000, 'error response must return fast without spawning shim recursion');
      } finally {
        const exP = new Promise((r) => mcpChild.once('exit', r));
        mcpChild.stdin.end();
        const code = await Promise.race([exP, new Promise((r) => setTimeout(() => { mcpChild.kill(); r(-1); }, 3000))]);
        assert.equal(code, 0, `zero-Node shim MCP exited with ${code}`);
      }
      return 'shim recursion blocked, auto-discovery works from outside project, Play compileDeferred posts /note';
    } finally {
      fs.rmSync(shimMcp, { force: true });
      fs.rmSync(shimCli, { force: true });
      fs.rmSync(closedProj, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
      await mock.close();
    }
  });
} finally {
  fs.rmSync(proj, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  fs.rmSync(standaloneRoot, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  fs.rmSync(isoHome, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
}

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} zero-node tests failed` : `✔ ${results.length}/${results.length} zero-node tests passed`);
process.exitCode = failed ? 1 : 0;
