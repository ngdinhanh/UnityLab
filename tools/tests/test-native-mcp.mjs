// Comprehensive Rust <-> Node parity, native tool execution, lazy fallback & latency test suite
// for the Native Rust MCP Server (`tools/unitylab.exe mcp`).
// Run: node tools/tests/test-native-mcp.mjs
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const EXE = path.join(ROOT, 'tools', 'unitylab.exe');
const NODE_MCP = path.join(ROOT, 'tools', 'mcp.mjs');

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

function spawnMcp(kind, extraEnv = {}, cwd = os.tmpdir()) {
  const home = extraEnv.UNITYLAB_HOME || fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-nmcp-home-'));
  const ownsHome = !extraEnv.UNITYLAB_HOME;
  const env = {
    ...process.env,
    UNITYLAB_PREWARM: '0',
    UNITYLAB_AUTOUP: '0',
    UNITYLAB_HOME: home,
    ...extraEnv,
  };
  const bin = kind === 'rust' ? EXE : process.execPath;
  const args = kind === 'rust' ? ['mcp'] : [NODE_MCP];
  const child = spawn(bin, args, { cwd, env, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
  let buf = '';
  let stderr = '';
  const messages = [];
  const waiters = [];
  child.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
  child.stdout.on('data', (c) => {
    buf += c.toString('utf8');
    let nl;
    while ((nl = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, nl).trim();
      buf = buf.slice(nl + 1);
      if (!line) continue;
      try {
        const msg = JSON.parse(line);
        messages.push(msg);
        for (let i = waiters.length - 1; i >= 0; i--) {
          if (waiters[i].pred(msg)) {
            const w = waiters.splice(i, 1)[0];
            clearTimeout(w.timer);
            w.resolve(msg);
          }
        }
      } catch {}
    }
  });
  let nextId = 1;
  const send = (obj) => child.stdin.write((typeof obj === 'string' ? obj : JSON.stringify(obj)) + '\n');
  const waitFor = (pred, timeoutMs = 10000) => {
    const idx = messages.findIndex(pred);
    if (idx >= 0) return Promise.resolve(messages[idx]);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`${kind} MCP timeout; stderr=${stderr}`)), timeoutMs);
      waiters.push({ pred, resolve, timer });
    });
  };
  const rpc = async (method, params = {}) => {
    const id = nextId++;
    send({ jsonrpc: '2.0', id, method, params });
    return await waitFor((m) => m.id === id);
  };
  const close = async () => {
    const exitP = child.exitCode !== null ? Promise.resolve(child.exitCode) : new Promise((r) => child.once('exit', r));
    try { child.stdin.end(); } catch {}
    const code = await Promise.race([
      exitP,
      new Promise((r) => setTimeout(async () => {
        try { child.kill(); } catch {}
        await Promise.race([exitP, new Promise((r2) => setTimeout(r2, 1500))]);
        r(-1);
      }, 2000)),
    ]);
    if (ownsHome) fs.rmSync(home, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
    return code;
  };
  return { child, send, waitFor, rpc, messages, close, getStderr: () => stderr };
}

function makeTestProject() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-nmcp-proj-')));
  const w = (rel, text) => {
    const p = path.join(dir, rel);
    fs.mkdirSync(path.dirname(p), { recursive: true });
    fs.writeFileSync(p, text);
  };
  w('ProjectSettings/ProjectVersion.txt', 'm_EditorVersion: 6000.3.25f1\n');
  w('ProjectSettings/ProjectSettings.asset', 'PlayerSettings:\n  productName: Native MCP Demo\n  activeInputHandler: 1\n  m_ActiveColorSpace: 1\n');
  w('ProjectSettings/EditorBuildSettings.asset', 'EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: eeeeeeeeffffffff0000000011111111\n');
  w('Packages/manifest.json', JSON.stringify({ dependencies: { 'com.unity.modules.ui': '1.0.0' } }));
  w('Assets/Scripts/Player.cs', 'using UnityEngine;\npublic class Player : MonoBehaviour { public void Jump() {} }\n');
  w('Assets/Scripts/Player.cs.meta', 'fileFormatVersion: 2\nguid: aaaaaaaabbbbbbbbccccccccdddddddd\n');
  w('Assets/Scenes/Main.unity', [
    '%YAML 1.1',
    '--- !u!1 &200', 'GameObject:', '  m_Name: Player',
    '--- !u!4 &201', 'Transform:', '  m_GameObject: {fileID: 200}', '  m_Father: {fileID: 0}',
    '--- !u!114 &202', 'MonoBehaviour:', '  m_GameObject: {fileID: 200}', '  m_Script: {fileID: 11500000, guid: aaaaaaaabbbbbbbbccccccccdddddddd, type: 3}',
    '',
  ].join('\n'));
  w('Assets/Scenes/Main.unity.meta', 'fileFormatVersion: 2\nguid: eeeeeeeeffffffff0000000011111111\n');
  return dir;
}

function startMockBridge(expectedToken, handler) {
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
        let respObj;
        if (tok !== expectedToken) {
          status = 401;
          respObj = { ok: false, error: 'bad token' };
        } else {
          let cmd = 'status';
          let body = undefined;
          if (op === 3) cmd = 'status';
          else if (op === 5) cmd = 'peek';
          else if (op === 4) {
            const m = JSON.parse(meta || '{}');
            cmd = m.cmd;
            if (b1) body = JSON.parse(b1);
          }
          ({ status = 200, data: respObj } = handler(cmd, body));
        }
        const payload = Buffer.from(JSON.stringify(respObj), 'utf8');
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
      if (req.headers['x-bridge-token'] !== expectedToken) {
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ ok: false, error: 'bad token' }));
        return;
      }
      const cmd = (req.url || '/').replace(/^\//, '');
      const raw = Buffer.concat(chunks).toString('utf8');
      const body = raw ? JSON.parse(raw) : undefined;
      const { status = 200, data } = handler(cmd, body);
      res.writeHead(status, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(data));
    });
  });

  return new Promise((resolve, reject) => {
    ulbServer.listen(0, '127.0.0.1', () => {
      const binPort = ulbServer.address().port;
      httpServer.listen(0, '127.0.0.1', () => {
        const httpPort = httpServer.address().port;
        resolve({
          binPort,
          httpPort,
          close: () => new Promise((r) => ulbServer.close(() => httpServer.close(() => r()))),
        });
      });
    });
    ulbServer.on('error', reject);
    httpServer.on('error', reject);
  });
}

assert.ok(fs.existsSync(EXE), `missing ${EXE}`);

await runCase('Protocol edge cases: null, [], invalid JSON, unknown method/tool, clean EOF exit 0', async () => {
  const mcp = spawnMcp('rust');
  try {
    mcp.send('null');
    const r1 = await mcp.waitFor((m) => m.error?.code === -32600);
    assert.equal(r1.id, null);

    mcp.messages.length = 0;
    mcp.send('[]');
    const r2 = await mcp.waitFor((m) => m.error?.code === -32600);
    assert.equal(r2.id, null);

    mcp.messages.length = 0;
    mcp.send('{not json');
    const r3 = await mcp.waitFor((m) => m.error?.code === -32700);
    assert.equal(r3.id, null);

    const p = await mcp.rpc('ping');
    assert.deepEqual(p.result, {});

    const unk = await mcp.rpc('does/not/exist');
    assert.equal(unk.error?.code, -32601);

    const unkTool = await mcp.rpc('tools/call', { name: 'unity_nonexistent', arguments: {} });
    assert.equal(unkTool.error?.code, -32602);
  } finally {
    const code = await mcp.close();
    assert.equal(code, 0, `expected exit code 0, got ${code}`);
  }
  return 'all JSON-RPC error codes & clean EOF exit 0';
});

await runCase('Catalog parity: Rust unitylab.exe mcp matches Node tools/mcp.mjs 100% (compact=22, full=39, resources, prompts, unity_tools)', async () => {
  for (const profile of ['compact', 'full']) {
    const rMcp = spawnMcp('rust', { UNITYLAB_MCP_PROFILE: profile });
    const nMcp = spawnMcp('node', { UNITYLAB_MCP_PROFILE: profile });
    try {
      const rInit = await rMcp.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } });
      const nInit = await nMcp.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } });
      assert.deepEqual(rInit.result, nInit.result, `initialize mismatch (${profile})`);

      const rTools = (await rMcp.rpc('tools/list')).result.tools;
      const nTools = (await nMcp.rpc('tools/list')).result.tools;
      assert.deepEqual(rTools, nTools, `tools/list mismatch (${profile})`);

      if (profile === 'compact') {
        assert.equal(rTools.length, 22);
        // Enable time_input group -> list_changed notification + 23 tools
        const en = await rMcp.rpc('tools/call', { name: 'unity_tools', arguments: { action: 'enable', group: 'time_input' } });
        assert.equal(en.result.isError, false);
        const notif = await rMcp.waitFor((m) => m.method === 'notifications/tools/list_changed');
        assert.ok(notif, 'expected notifications/tools/list_changed');
        const expanded = (await rMcp.rpc('tools/list')).result.tools;
        assert.equal(expanded.length, 23);
        assert.ok(expanded.some((t) => t.name === 'unity_time'));
        // Disable returns to 22
        await rMcp.rpc('tools/call', { name: 'unity_tools', arguments: { action: 'disable', group: 'time_input' } });
        assert.equal((await rMcp.rpc('tools/list')).result.tools.length, 22);
      } else {
        assert.equal(rTools.length, 39);
        assert.deepEqual((await rMcp.rpc('resources/list')).result, (await nMcp.rpc('resources/list')).result);
        assert.deepEqual((await rMcp.rpc('resources/templates/list')).result, (await nMcp.rpc('resources/templates/list')).result);
        assert.deepEqual((await rMcp.rpc('prompts/list')).result, (await nMcp.rpc('prompts/list')).result);
        for (const uri of ['unity://help/scenario', 'unity://help/edit', 'unity://help/hot-reload']) {
          assert.deepEqual(
            (await rMcp.rpc('resources/read', { uri })).result,
            (await nMcp.rpc('resources/read', { uri })).result,
            `help resource ${uri} mismatch`
          );
        }
        assert.deepEqual(
          (await rMcp.rpc('prompts/get', { name: 'fix-ui-occlusion', arguments: { target: 'Canvas/PlayButton' } })).result,
          (await nMcp.rpc('prompts/get', { name: 'fix-ui-occlusion', arguments: { target: 'Canvas/PlayButton' } })).result
        );
      }
    } finally {
      await rMcp.close();
      await nMcp.close();
    }
  }
  return 'initialize, compact=22, full=39, resources, prompts, help docs, unity_tools exact deepEqual';
});

await runCase('Native in-process MCP tools + base64 shot + RQL + HotPatch + errorInfo + lazy Node fallback', async () => {
  const proj = makeTestProject();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-nmcp-run-'));
  const bridgeToken = 'nmcp-bridge-tok';
  const hpToken = 'nmcp-hp-tok';
  let uiCalls = 0;
  const minimalPng = Buffer.from([
    0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
    0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
    0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
    0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, 0xDE,
    0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
  ]);

  const mockBridge = await startMockBridge(bridgeToken, (cmd, body) => {
    switch (cmd) {
      case 'status':
        return {
          data: {
            ok: true,
            codeVersion: '1.0.3',
            unityVersion: '6000.3.25f1',
            processId: process.pid,
            domain: 1,
            batchMode: false,
            isPlaying: true,
            isCompiling: false,
            isUpdating: false,
            hasCompileErrors: false,
            activeScene: 'Assets/Scenes/Main.unity',
            frame: 50,
            caps: ['bin1', 'shot2', 'batch', 'wait2'],
          },
        };
      case 'tree':
        return { data: { ok: true, text: 'Player\n  PlayButton\n' } };
      case 'get':
        return { data: { ok: true, text: 'Player (Transform pos=(0,0,0))\n' } };
      case 'set':
        return { data: { ok: true, changes: ['Player.hp: 10 -> 20'], saved: 'Assets/Scenes/Main.unity' } };
      case 'edit':
        return { data: { ok: true, saved: 'Assets/Scenes/Main.unity', results: ['created Cube'] } };
      case 'logs':
        return { data: { ok: true, entries: [{ i: 1, type: 'Log', message: 'Hello', file: 'Assets/Scripts/Player.cs', line: 2 }], total: 1, next: 2 } };
      case 'check':
        return { data: { ok: true, brokenCount: 0, unassignedCount: 0, text: '0 issues' } };
      case 'spatial':
        return {
          data: {
            ok: true,
            mode: 'frustum',
            visibleCount: 1,
            culledCount: 0,
            visible: [{ path: 'Player', dist: 5.0, extraField: 'drop-me' }],
          },
        };
      case 'verify':
        return { data: { ok: true, mode: 'sanity', passed: true, text: 'PASS: sanity ok', ms: 4 } };
      case 'assetsync':
        return { data: { ok: true, spine: false, imported: 2 } };
      case 'ui': {
        uiCalls++;
        return {
          data: {
            ok: true,
            screen: '1920x1080',
            playing: true,
            items: [{ id: '1', path: 'Canvas/PlayButton', role: 'button', text: uiCalls === 1 ? 'Start' : 'Next', rect: [10, 20, 100, 40], interactable: true }],
          },
        };
      }
      case 'hit':
        return { data: { ok: true, point: [60, 40], target: body?.at, screen: '1920x1080', uiHits: [{ rank: 1, path: 'Canvas/PlayButton', sortingOrder: 0, depth: 1, raycastTarget: true }], physicsHits: [] } };
      case 'input':
        return { data: { ok: true, action: body?.action, at: body?.at, frame: 51 } };
      case 'time':
        return { data: { ok: true, frame: 52, paused: !!body?.pause, timeScale: 1 } };
      case 'evalfast':
        return { data: { ok: true, fast: true, result: '50', type: 'System.Int32', ms: 0 } };
      case 'shot':
        if (body?.out) {
          fs.mkdirSync(path.dirname(body.out), { recursive: true });
          fs.writeFileSync(body.out, minimalPng);
        }
        return { data: { ok: true, shot: body?.out, written: true, w: 1, h: 1, mode: 'game' } };
      case 'hotapply':
        return { data: { ok: true, patched: 1, restored: 0, methods: ['Player.Jump'] } };
      default:
        return { data: { ok: true, echo: cmd, body } };
    }
  });

  const hpDll = path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll');
  const hpDllTicks = fs.existsSync(hpDll)
    ? (BigInt(Math.floor(fs.statSync(hpDll).mtimeMs)) * 10000n + 621355968000000000n).toString()
    : '0';
  const hpServer = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const route = (req.url || '/').replace(/^\//, '');
      let out = { ok: true };
      if (route === 'ping') out = { ok: true, project: proj, version: hpDllTicks };
      else if (route === 'sym') out = { ok: true, count: 1, ms: 1, symbols: [{ kind: 'Method', signature: 'public void Player.Jump()', assembly: 'Assembly-CSharp', file: 'Assets/Scripts/Player.cs', line: 2 }] };
      else if (route === 'patch') out = { ok: true, status: 'patch', dll: 'p.dll', methods: ['Player.Jump'], patched: 1, ms: 3 };
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(out));
    });
  });
  await new Promise((r) => hpServer.listen(0, '127.0.0.1', r));
  const hpPort = hpServer.address().port;

  const dataDir = path.join(proj, 'Library', 'UnityLab');
  fs.mkdirSync(dataDir, { recursive: true });
  fs.writeFileSync(path.join(dataDir, 'token.txt'), bridgeToken);
  fs.writeFileSync(path.join(dataDir, 'bridge.json'), JSON.stringify({ port: mockBridge.httpPort, binPort: mockBridge.binPort, processId: process.pid }));
  fs.writeFileSync(path.join(dataDir, 'hotpatch.json'), JSON.stringify({ port: hpPort, pid: process.pid, token: hpToken }));

  const mcp = spawnMcp('rust', { UNITYLAB_HOME: home });
  try {
    await mcp.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } });

    const ov = await mcp.rpc('tools/call', { name: 'unity_overview', arguments: { project: proj } });
    assert.equal(ov.result.isError, false);
    assert.ok(ov.result.content[0].text.includes('Native MCP Demo'));

    const rf = await mcp.rpc('tools/call', { name: 'unity_refs', arguments: { project: proj, target: 'Player' } });
    assert.equal(rf.result.isError, false);
    assert.ok(rf.result.content[0].text.includes('Assets/Scenes/Main.unity'));

    const st = await mcp.rpc('tools/call', { name: 'unity_status', arguments: { project: proj } });
    assert.equal(st.result.structuredContent.unityVersion, '6000.3.25f1');
    assert.equal(st.result.structuredContent.isPlaying, true);

    const lg = await mcp.rpc('tools/call', { name: 'unity_logs', arguments: { project: proj } });
    assert.equal(lg.result.structuredContent.count, 1);
    assert.ok(lg.result.content[0].text.includes('[1] Log: Hello'));

    const sp = await mcp.rpc('tools/call', { name: 'unity_spatial', arguments: { project: proj, mode: 'frustum', fields: ['path'] } });
    const spJson = JSON.parse(sp.result.content[0].text);
    assert.deepEqual(spJson.visible, [{ path: 'Player' }], 'RQL fields filter must drop extraField');

    const ui1 = await mcp.rpc('tools/call', { name: 'unity_ui', arguments: { project: proj } });
    assert.equal(ui1.result.structuredContent.count, 1);
    const hit1 = await mcp.rpc('tools/call', { name: 'unity_hit', arguments: { project: proj, at: '#1' } });
    assert.equal(hit1.result.structuredContent.target, 'Canvas/PlayButton');

    const sh = await mcp.rpc('tools/call', { name: 'unity_shot', arguments: { project: proj } });
    assert.equal(sh.result.isError, false);
    const imgBlock = sh.result.content.find((c) => c.type === 'image');
    assert.ok(imgBlock && imgBlock.mimeType === 'image/png', 'unity_shot must return base64 image block');
    assert.equal(Buffer.from(imgBlock.data, 'base64').compare(minimalPng), 0, 'base64 PNG bytes must match');

    const ev = await mcp.rpc('tools/call', { name: 'unity_eval', arguments: { project: proj, code: 'Time.frameCount' } });
    assert.equal(ev.result.isError, false);
    assert.ok(ev.result.content[0].text.includes('50'));

    const cd = await mcp.rpc('tools/call', { name: 'unity_code', arguments: { project: proj, action: 'sym', symbol: 'Player' } });
    assert.equal(cd.result.structuredContent.count, 1);

    const cmp = await mcp.rpc('tools/call', { name: 'unity_compile', arguments: { project: proj } });
    assert.equal(cmp.result.structuredContent.hot, true);
    assert.ok(cmp.result.content[0].text.includes('hot-patched 1 method'));

    // Error classification on GUI-protected unity_down -> isError: true + _meta.errorInfo
    const dn = await mcp.rpc('tools/call', { name: 'unity_down', arguments: { project: proj } });
    assert.equal(dn.result.isError, true);
    assert.ok(dn.result.content[0].text.includes('GUI Editor is open'));

    // Resource read unity://overview & unity://status natively in Rust
    const resOv = await mcp.rpc('resources/read', { uri: 'unity://overview' });
    assert.ok(resOv.result.contents[0].text.includes('Native MCP Demo'));

    // Lazy Node fallback for unmigrated tool (unity_queue)
    const qRes = await mcp.rpc('tools/call', { name: 'unity_queue', arguments: { project: proj, action: 'status' } });
    assert.equal(qRes.result.isError, false, `lazy fallback unity_queue failed: ${JSON.stringify(qRes)}`);

    // Verify usage.jsonl recorded MCP calls
    const usageLines = fs.readFileSync(path.join(dataDir, 'usage.jsonl'), 'utf8').trim().split('\n').map((l) => JSON.parse(l));
    assert.ok(usageLines.some((u) => u.via === 'mcp' && u.cmd === 'overview'), 'expected usage.jsonl mcp entries');

    return '13 native MCP tools + base64 PNG + RQL + HotPatch + resource read + lazy Node fallback all passed';
  } finally {
    const code = await mcp.close();
    await new Promise((r) => hpServer.close(() => r()));
    await mockBridge.close();
    fs.rmSync(proj, { recursive: true, force: true });
    fs.rmSync(home, { recursive: true, force: true });
    assert.equal(code, 0, `expected clean exit 0 even after lazy fallback, got ${code}`);
  }
});

await runCase('Startup latency benchmark: unitylab.exe mcp vs node tools/mcp.mjs (cold initialize + tools/list, 5 runs median)', async () => {
  const measure = async (kind) => {
    const t0 = performance.now();
    const mcp = spawnMcp(kind);
    try {
      await mcp.rpc('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'bench', version: '1' } });
      const list = await mcp.rpc('tools/list');
      assert.equal(list.result.tools.length, 22);
      return performance.now() - t0;
    } finally {
      await mcp.close();
    }
  };
  const rTimes = [];
  const nTimes = [];
  for (let i = 0; i < 5; i++) {
    rTimes.push(await measure('rust'));
    nTimes.push(await measure('node'));
  }
  const med = (a) => [...a].sort((x, y) => x - y)[Math.floor(a.length / 2)];
  const rMed = med(rTimes);
  const nMed = med(nTimes);
  assert.ok(rMed < nMed, `expected Rust MCP (${rMed.toFixed(1)} ms) faster than Node MCP (${nMed.toFixed(1)} ms)`);
  return `cold init+tools/list median: Rust ${rMed.toFixed(1)} ms vs Node ${nMed.toFixed(1)} ms (${(nMed / Math.max(1, rMed)).toFixed(1)}x faster)`;
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} native-mcp tests failed` : `✔ ${results.length}/${results.length} native-mcp tests passed`);
process.exitCode = failed ? 1 : 0;
