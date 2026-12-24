// Offline unit tests for tools/mcp.mjs (stdio, compact/full profiles, schemas, render, HTTP sessions, AbortController, TTL sweep)
// Run: node tools/tests/test-mcp.mjs
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { stopProjectHotPatchSync } from '../orphan-workers.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const MCP = path.join(ROOT, 'tools', 'mcp.mjs');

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

function spawnMcpStdio(extraEnv = {}, cwd = os.tmpdir()) {
  const env = {
    ...process.env,
    UNITYLAB_PREWARM: '0',
    UNITYLAB_AUTOUP: '0',
    UNITYLAB_HOME: fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-mcp-home-')),
    ...extraEnv,
  };
  const child = spawn(process.execPath, [MCP], { cwd, env, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
  let buf = '';
  const messages = [];
  const waiters = [];
  let stderr = '';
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

  const send = (obj) => child.stdin.write((typeof obj === 'string' ? obj : JSON.stringify(obj)) + '\n');
  const waitFor = (pred, timeoutMs = 8000) => {
    const hit = messages.find(pred);
    if (hit) return Promise.resolve(hit);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`MCP timeout; stderr=${stderr}`)), timeoutMs);
      waiters.push({ pred, resolve, timer });
    });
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
      }, 1500)),
    ]);
    fs.rmSync(env.UNITYLAB_HOME, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
    return code;
  };
  return { child, send, waitFor, messages, close, getStderr: () => stderr };
}

function validateStrictSchema(node, trail) {
  assert.ok(node && typeof node === 'object' && !Array.isArray(node), `schema at ${trail} must be an object`);
  const keys = Object.keys(node);
  assert.ok(keys.length > 0, `empty {} schema at ${trail}`);
  const hasType = typeof node.type === 'string' || Array.isArray(node.anyOf) || Array.isArray(node.oneOf) || Array.isArray(node.allOf) || Array.isArray(node.enum) || typeof node.$ref === 'string';
  assert.ok(hasType, `typeless schema at ${trail}: ${JSON.stringify(node)}`);
  if (node.properties && typeof node.properties === 'object') {
    for (const [k, v] of Object.entries(node.properties)) {
      validateStrictSchema(v, `${trail}.properties.${k}`);
    }
  }
  if (node.items) validateStrictSchema(node.items, `${trail}.items`);
  for (const kw of ['anyOf', 'oneOf', 'allOf']) {
    if (Array.isArray(node[kw])) {
      node[kw].forEach((sub, idx) => validateStrictSchema(sub, `${trail}.${kw}[${idx}]`));
    }
  }
}

await runCase('null\\n and []\\n return -32600 without crashing and exit 0 cleanly', async () => {
  const mcp = spawnMcpStdio();
  try {
    mcp.send('null');
    const r1 = await mcp.waitFor((m) => m.error?.code === -32600);
    assert.equal(r1.id, null);

    mcp.messages.length = 0;
    mcp.send('[]');
    const r2 = await mcp.waitFor((m) => m.error?.code === -32600);
    assert.equal(r2.id, null);

    mcp.send({ jsonrpc: '2.0', id: 1, method: 'ping' });
    const r3 = await mcp.waitFor((m) => m.id === 1);
    assert.deepEqual(r3.result, {});
  } finally {
    const code = await mcp.close();
    assert.equal(code, 0, `expected exit code 0, got ${code}`);
  }
});

await runCase('compact (22 tools <= 16 KB) vs full (39 tools), strict JSON Schema, and RQL fields filter', async () => {
  const mcpCompact = spawnMcpStdio({ UNITYLAB_MCP_PROFILE: 'compact' });
  let compactLen = 0;
  try {
    mcpCompact.send({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } } });
    await mcpCompact.waitFor((m) => m.id === 1);
    mcpCompact.send({ jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} });
    const listResp = await mcpCompact.waitFor((m) => m.id === 2);
    const tools = listResp.result?.tools || [];
    assert.equal(tools.length, 22, `expected 22 compact tools, got ${tools.length}`);
    compactLen = Buffer.byteLength(JSON.stringify(tools), 'utf8');
    assert.ok(compactLen <= 16 * 1024, `compact tools/list payload ${compactLen} B exceeds 16 KB`);
  } finally {
    await mcpCompact.close();
  }

  const mcpFull = spawnMcpStdio({ UNITYLAB_MCP_PROFILE: 'full' });
  try {
    mcpFull.send({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } } });
    await mcpFull.waitFor((m) => m.id === 1);
    mcpFull.send({ jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} });
    const listResp = await mcpFull.waitFor((m) => m.id === 2);
    const allTools = listResp.result?.tools || [];
    assert.equal(allTools.length, 39, `expected 39 full tools, got ${allTools.length}`);

    for (const t of allTools) {
      validateStrictSchema(t.inputSchema, t.name);
    }
    const uiTool = allTools.find((t) => t.name === 'unity_ui');
    const spTool = allTools.find((t) => t.name === 'unity_spatial');
    assert.equal(uiTool.inputSchema.properties.fields?.type, 'array');
    assert.equal(uiTool.inputSchema.properties.fields?.items?.type, 'string');
    assert.equal(spTool.inputSchema.properties.fields?.type, 'array');
    assert.equal(spTool.inputSchema.properties.fields?.items?.type, 'string');
    return `compact=${compactLen} B (22 tools), full=39 valid strict schemas`;
  } finally {
    await mcpFull.close();
  }
});

await runCase('unity_tools returns param signatures and emits notifications/tools/list_changed', async () => {
  const mcp = spawnMcpStdio({ UNITYLAB_MCP_PROFILE: 'compact' });
  try {
    mcp.send({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } } });
    await mcp.waitFor((m) => m.id === 1);

    mcp.send({ jsonrpc: '2.0', id: 2, method: 'tools/call', params: { name: 'unity_tools', arguments: { action: 'list' } } });
    const rList = await mcp.waitFor((m) => m.id === 2);
    const textList = rList.result?.content?.[0]?.text || '';
    assert.match(textList, /unity_profile\(/);
    assert.match(textList, /unity_spatial\(/);
    assert.match(textList, /unity_watch\(/);

    mcp.send({ jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'unity_tools', arguments: { action: 'enable', group: 'profiler_spatial' } } });
    const notif = await mcp.waitFor((m) => m.method === 'notifications/tools/list_changed');
    assert.ok(notif, 'expected notifications/tools/list_changed');
    const rEn = await mcp.waitFor((m) => m.id === 3);
    assert.equal(rEn.result?.isError, false);

    mcp.send({ jsonrpc: '2.0', id: 4, method: 'tools/list', params: {} });
    const listAfter = await mcp.waitFor((m) => m.id === 4);
    const names = (listAfter.result?.tools || []).map((t) => t.name);
    assert.equal(names.length, 24);
    assert.ok(names.includes('unity_profile') && names.includes('unity_spatial'));
    return 'signatures + notifications/tools/list_changed verified';
  } finally {
    await mcp.close();
  }
});

await runCase('render() keeps unity_compile warnings out of top-level and formats unity_input before r.text', async () => {
  const proj = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-mcp-render-')));
  fs.mkdirSync(path.join(proj, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(proj, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');

  let domain = 1;
  const st = () => ({
    ok: true, processId: process.pid, codeVersion: '1.0.2', domain,
    compileStarted: domain, compileFinished: domain, lastCompileMs: 12,
    isCompiling: false, isUpdating: false, hasCompileErrors: false, isPlaying: false,
  });
  const bridgeServer = http.createServer((req, res) => {
    let raw = '';
    req.on('data', (c) => { raw += c.toString('utf8'); });
    req.on('end', () => {
      const u = (req.url || '').split('?')[0];
      res.setHeader('Content-Type', 'application/json');
      if (u === '/status') {
        res.end(JSON.stringify(st()));
      } else if (u === '/wait') {
        res.end(JSON.stringify({ ok: true, ready: true, status: st() }));
      } else if (u === '/compile') {
        domain++;
        res.end(JSON.stringify({ ok: true, compiled: true, domain, isCompiling: false, errors: [] }));
      } else if (u === '/input') {
        res.end(JSON.stringify({ ok: true, action: 'tap', from: [640, 360], frames: 2, screen: '1280x720', hitFrom: 'Canvas/PlayBtn', text: 'RAW_TEXT_SHOULD_NOT_WIN' }));
      } else if (u === '/ui') {
        res.end(JSON.stringify({ ok: true, screen: '1280x720', playing: true, items: [{ id: 1, role: 'button', text: 'Play', extra: 'dropme' }] }));
      } else {
        res.end(JSON.stringify({ ok: true }));
      }
    });
  });
  await new Promise((r) => bridgeServer.listen(0, '127.0.0.1', r));
  const port = bridgeServer.address().port;
  fs.writeFileSync(path.join(proj, 'Library', 'UnityLab', 'bridge.json'), JSON.stringify({ port, processId: process.pid, codeVersion: '1.0.2', version: '1.0.2' }), 'utf8');
  fs.writeFileSync(path.join(proj, 'Library', 'UnityLab', 'token.txt'), 'tok\n', 'utf8');

  const mcp = spawnMcpStdio({}, os.tmpdir());
  try {
    mcp.send({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 't', version: '1' } } });
    await mcp.waitFor((m) => m.id === 1);

    // 1. unity_compile warnings must NOT be at top-level CallToolResult.warnings
    mcp.send({ jsonrpc: '2.0', id: 2, method: 'tools/call', params: { name: 'unity_compile', arguments: { project: proj, wait: true, hot: false } } });
    const compResp = await mcp.waitFor((m) => m.id === 2);
    assert.equal('warnings' in compResp.result, false, 'CallToolResult must NOT have top-level warnings property');
    assert.ok(compResp.result?._meta?.warnings !== undefined, 'expected _meta.warnings on unity_compile');

    // 2. unity_input must hit inputSummary before generic typeof r.text === 'string'
    mcp.send({ jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'unity_input', arguments: { project: proj, action: 'tap', at: 'Canvas/PlayBtn' } } });
    const inResp = await mcp.waitFor((m) => m.id === 3);
    const inText = inResp.result?.content?.[0]?.text || '';
    assert.notEqual(inText, 'RAW_TEXT_SHOULD_NOT_WIN', 'render() fell through to r.text before inputSummary!');
    assert.match(inText, /tapped|Canvas\/PlayBtn/i);

    // 3. RQL fields filtering on unity_ui
    mcp.send({ jsonrpc: '2.0', id: 4, method: 'tools/call', params: { name: 'unity_ui', arguments: { project: proj, fields: ['id', 'role'] } } });
    const uiResp = await mcp.waitFor((m) => m.id === 4);
    const uiJson = JSON.parse(uiResp.result?.content?.[0]?.text || '{}');
    assert.deepEqual(uiJson.items, [{ id: 1, role: 'button' }]);
    return 'compile _meta.warnings + inputSummary ordering + RQL fields verified';
  } finally {
    await mcp.close();
    stopProjectHotPatchSync(proj, 1000);
    bridgeServer.closeAllConnections?.();
    await new Promise((r) => bridgeServer.close(r));
    fs.rmSync(proj, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('--http per-session isolation, SSE routing, AbortController on DELETE, and idle TTL sweep', async () => {
  const srvTcp = net.createServer();
  await new Promise((r) => srvTcp.listen(0, '127.0.0.1', r));
  const httpPort = srvTcp.address().port;
  await new Promise((r) => srvTcp.close(r));

  // Mock slow Unity bridge for AbortController test
  let evalAbortedOrClosed = false;
  const proj = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-mcp-http-proj-')));
  fs.mkdirSync(path.join(proj, 'Assets'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(proj, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(proj, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');

  const slowBridge = http.createServer((req, res) => {
    const u = (req.url || '').split('?')[0];
    if (u === '/status') {
      res.setHeader('Content-Type', 'application/json');
      res.end(JSON.stringify({ ok: true, processId: process.pid, codeVersion: '1.0.2', domain: 1, isCompiling: false, isPlaying: false }));
      return;
    }
    if (u === '/ui') {
      // Hold response open until request closes or 5s
      const t = setTimeout(() => {
        if (!res.writableEnded) {
          res.setHeader('Content-Type', 'application/json');
          res.end(JSON.stringify({ ok: true, screen: '1280x720', playing: false, items: [] }));
        }
      }, 5000);
      req.on('close', () => { clearTimeout(t); evalAbortedOrClosed = true; });
      return;
    }
    res.setHeader('Content-Type', 'application/json');
    res.end(JSON.stringify({ ok: true }));
  });
  await new Promise((r) => slowBridge.listen(0, '127.0.0.1', r));
  fs.writeFileSync(path.join(proj, 'Library', 'UnityLab', 'bridge.json'), JSON.stringify({ port: slowBridge.address().port, processId: process.pid, codeVersion: '1.0.2', version: '1.0.2' }), 'utf8');
  fs.writeFileSync(path.join(proj, 'Library', 'UnityLab', 'token.txt'), 'tok\n', 'utf8');

  const mcpToken = 'test-mcp-http-token-123';
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-mcp-http-home-'));
  const child = spawn(process.execPath, [MCP, '--http', String(httpPort)], {
    cwd: os.tmpdir(),
    env: {
      ...process.env,
      UNITYLAB_PREWARM: '0',
      UNITYLAB_AUTOUP: '0',
      UNITYLAB_HOME: home,
      UNITYLAB_MCP_TOKEN: mcpToken,
      UNITYLAB_MCP_SESSION_TTL_MS: '1000',
      UNITYLAB_MCP_PROFILE: 'compact',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
    windowsHide: true,
  });
  let stderr = '';
  await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error('HTTP MCP did not start: ' + stderr)), 8000);
    child.stderr.on('data', (c) => {
      stderr += c.toString('utf8');
      if (stderr.includes('listening on')) { clearTimeout(t); resolve(); }
    });
    child.once('exit', (code) => { clearTimeout(t); reject(new Error(`HTTP MCP exited ${code}: ${stderr}`)); });
  });

  const baseUrl = `http://127.0.0.1:${httpPort}/mcp`;
  const postRpc = async (body, sid = null) => {
    const r = await fetch(baseUrl, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${mcpToken}`,
        ...(sid ? { 'Mcp-Session-Id': sid } : {}),
      },
      body: JSON.stringify(body),
    });
    const text = await r.text();
    let json = null;
    try { json = JSON.parse(text); } catch {}
    return { status: r.status, sid: r.headers.get('mcp-session-id'), json };
  };

  try {
    // Unauthorized rejected with 401
    const unauth = await fetch(baseUrl, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
    assert.equal(unauth.status, 401);

    // Initialize two independent HTTP sessions: sidA and sidB
    const initA = await postRpc({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'A', version: '1' } } });
    const initB = await postRpc({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'B', version: '1' } } });
    const sidA = initA.sid, sidB = initB.sid;
    assert.ok(sidA && sidB && sidA !== sidB, 'expected distinct HTTP session IDs');

    // Open SSE stream for sidA and sidB separately
    let sseAData = '';
    let sseBData = '';
    const sseReqA = http.get(baseUrl, { headers: { Authorization: `Bearer ${mcpToken}`, 'Mcp-Session-Id': sidA } }, (res) => {
      res.on('data', (c) => { sseAData += c.toString('utf8'); });
    });
    const sseReqB = http.get(baseUrl, { headers: { Authorization: `Bearer ${mcpToken}`, 'Mcp-Session-Id': sidB } }, (res) => {
      res.on('data', (c) => { sseBData += c.toString('utf8'); });
    });
    await new Promise((r) => setTimeout(r, 120));

    // Enable profiler_spatial ONLY on sidA -> SSE A receives list_changed, SSE B does NOT, sidB still sees 22 tools
    await postRpc({ jsonrpc: '2.0', id: 2, method: 'tools/call', params: { name: 'unity_tools', arguments: { action: 'enable', group: 'profiler_spatial' } } }, sidA);
    await new Promise((r) => setTimeout(r, 120));
    assert.ok(sseAData.includes('notifications/tools/list_changed'), 'SSE A did not receive list_changed');
    assert.equal(sseBData.includes('notifications/tools/list_changed'), false, 'SSE B leaked sidA notification!');

    const listA = await postRpc({ jsonrpc: '2.0', id: 3, method: 'tools/list', params: {} }, sidA);
    const listB = await postRpc({ jsonrpc: '2.0', id: 3, method: 'tools/list', params: {} }, sidB);
    assert.equal(listA.json.result.tools.length, 24);
    assert.equal(listB.json.result.tools.length, 22);

    sseReqA.destroy();
    sseReqB.destroy();

    // Start slow call on sidA and cancel via DELETE /mcp (AbortController)
    const slowPromise = postRpc({ jsonrpc: '2.0', id: 4, method: 'tools/call', params: { name: 'unity_ui', arguments: { project: proj } } }, sidA).catch(() => null);
    await new Promise((r) => setTimeout(r, 150));
    const delResp = await fetch(baseUrl, { method: 'DELETE', headers: { Authorization: `Bearer ${mcpToken}`, 'Mcp-Session-Id': sidA } });
    assert.equal(delResp.status, 200);
    await slowPromise;
    await new Promise((r) => setTimeout(r, 100));
    assert.equal(evalAbortedOrClosed, true, 'DELETE session did not abort in-flight request via AbortController');

    // Wait > 1000ms TTL sweep so sidB expires cleanly -> 404 Unknown Mcp-Session-Id
    await new Promise((r) => setTimeout(r, 1400));
    const afterTtl = await postRpc({ jsonrpc: '2.0', id: 5, method: 'ping' }, sidB);
    assert.equal(afterTtl.status, 404, `expected 404 after TTL sweep, got ${afterTtl.status}`);

    return 'per-session SSE, AbortController DELETE, and idle TTL sweep verified';
  } finally {
    const exitP = child.exitCode !== null ? Promise.resolve() : new Promise((r) => child.once('exit', r));
    try { child.kill(); } catch {}
    await Promise.race([exitP, new Promise((r) => setTimeout(r, 2000))]);
    stopProjectHotPatchSync(proj, 1000);
    slowBridge.closeAllConnections?.();
    await new Promise((r) => slowBridge.close(r));
    fs.rmSync(proj, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
    fs.rmSync(home, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} mcp tests failed` : `✔ ${results.length}/${results.length} mcp tests passed`);
process.exitCode = failed ? 1 : 0;
