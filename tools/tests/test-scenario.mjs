// Offline unit tests for tools/client/scenario.mjs
// Run: node tools/tests/test-scenario.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { scenario } from '../client/scenario.mjs';
import { stopFsJournals } from '../fs-journal.mjs';
import { stopProjectHotPatchSync } from '../orphan-workers.mjs';

process.env.UNITYLAB_AUTOUP = '0';
process.env.UNITYLAB_HOT = '0';
process.env.UNITYLAB_PREWARM = '0';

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

function makeMockProjectAndBridge(handler) {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-scen-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');

  const server = http.createServer((req, res) => {
    let raw = '';
    req.on('data', (c) => { raw += c.toString('utf8'); });
    req.on('end', () => {
      const u = (req.url || '').split('?')[0];
      let body = {};
      try { body = raw ? JSON.parse(raw) : {}; } catch {}
      res.setHeader('Content-Type', 'application/json');
      const cmdUrl = u === '/cmd' && body?.cmd ? '/' + body.cmd : u;
      const out = handler(cmdUrl, body, req);
      res.statusCode = out?._status || 200;
      if (out && '_status' in out) delete out._status;
      res.end(JSON.stringify(out ?? { ok: true }));
    });
  });

  return new Promise((resolve) => {
    server.listen(0, '127.0.0.1', () => {
      const port = server.address().port;
      fs.writeFileSync(path.join(dir, 'Library', 'UnityLab', 'bridge.json'), JSON.stringify({ port, processId: process.pid, codeVersion: '1.0.2', version: '1.0.2' }), 'utf8');
      fs.writeFileSync(path.join(dir, 'Library', 'UnityLab', 'token.txt'), 'mock-tok\n', 'utf8');
      resolve({
        dir,
        close: () => { server.closeAllConnections?.(); return new Promise((r) => server.close(r)); },
      });
    });
  });
}

await runCase('re-captures sAfter / logs AFTER autoShot and stop (auto) to catch OnDestroy errors', async () => {
  let isPlaying = false;
  let logErrors = 0;
  let logEventSeq = 0;
  const logEntries = [];
  const callOrder = [];

  const getStatus = () => ({
    ok: true, processId: process.pid, codeVersion: '1.0.2', domain: 1,
    isCompiling: false, isUpdating: false, hasCompileErrors: false,
    isPlaying, logCount: logEntries.length, logErrors, logEventSeq,
    caps: ['wait4', 'hotpatch_bin'],
  });

  const mock = await makeMockProjectAndBridge((u, body) => {
    if (u === '/status') return getStatus();
    if (u === '/wait') return { ok: true, ready: true, status: getStatus() };
    if (u === '/play') {
      callOrder.push('play');
      isPlaying = true;
      return { ok: true, isPlaying: true };
    }
    if (u === '/playshot') {
      callOrder.push('playshot');
      return { ok: true, shot: 'shots/auto.png', w: 1280, h: 720, mode: 'game' };
    }
    if (u === '/stop') {
      callOrder.push('stop');
      isPlaying = false;
      // Simulate an error thrown inside MonoBehaviour.OnDestroy() when exiting Play!
      logErrors++;
      logEventSeq++;
      logEntries.push({ i: logEntries.length, type: 'Error', message: 'OnDestroy NullReferenceException in Cleanup' });
      return { ok: true };
    }
    if (u === '/logs') {
      callOrder.push('logs');
      const since = body.since ?? 0;
      return { ok: true, entries: logEntries.slice(since), total: logEntries.length, next: logEntries.length, more: false };
    }
    if (u === '/keeprunning') return { ok: true, restored: 0 };
    if (u === '/get') return { ok: true, result: '10', text: 'hp = 10' };
    return { ok: true };
  });

  try {
    const out = await scenario(mock.dir, [
      { play: true },
      { get: 'Player.hp' },
    ], { autoShot: true, keepPlaying: false, logs: 'error' });

    assert.equal(out.ok, true);
    assert.ok(callOrder.indexOf('stop') > callOrder.indexOf('playshot'), 'stop must run after autoShot: ' + JSON.stringify(callOrder));
    assert.ok(callOrder.lastIndexOf('logs') > callOrder.indexOf('stop'), 'final logs/sEnd check must run AFTER stop (auto): ' + JSON.stringify(callOrder));
    assert.equal(out.logsRead, true);
    assert.equal(out.logs.length, 1, 'OnDestroy error emitted during stop (auto) was hidden!');
    assert.match(out.logs[0].message, /OnDestroy NullReferenceException/);
    return 'caught OnDestroy error after stop (auto)';
  } finally {
    stopFsJournals();
    stopProjectHotPatchSync(mock.dir, 1000);
    await mock.close();
    fs.rmSync(mock.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('invalid assert keys with 0 checks fail with explicit schema error (no silent PASS)', async () => {
  let isPlaying = true;
  const st2 = () => ({
    ok: true, processId: process.pid, codeVersion: '1.0.2', domain: 1,
    isCompiling: false, isUpdating: false, hasCompileErrors: false,
    isPlaying, logCount: 0, logErrors: 0, logEventSeq: 0,
  });
  const mock = await makeMockProjectAndBridge((u) => {
    if (u === '/status') return st2();
    if (u === '/wait') return { ok: true, ready: true, status: st2() };
    if (u === '/play') { isPlaying = true; return { ok: true }; }
    if (u === '/stop') { isPlaying = false; return { ok: true }; }
    if (u === '/compile') return { ok: true, unchanged: true };
    if (u === '/get') return { ok: true, result: '10', text: 'hp = 10' };
    if (u === '/logs') return { ok: true, entries: [], total: 0, next: 0, more: false };
    if (u === '/keeprunning') return { ok: true, restored: 0 };
    return { ok: true };
  });

  try {
    // Case A: { path, prop, expect } (invalid operator "expect" instead of "eq")
    const out1 = await scenario(mock.dir, [
      { assert: { path: 'Player', prop: 'hp', expect: '10' } },
    ], { keepOnFail: false, autoShot: false });
    assert.equal(out1.ok, false, 'assert with "expect" silently passed!');
    const stepA1 = out1.steps.find((s) => s.action === 'assert') || out1.steps[0];
    assert.match(stepA1?.error || out1.error || '', /schema error|missing comparison operator|expect/i);

    // Case B: { count: 5 } (0 assertions checked)
    const out2 = await scenario(mock.dir, [
      { assert: { count: 5 } },
    ], { keepOnFail: false, autoShot: false });
    assert.equal(out2.ok, false, 'assert with 0 checks silently passed!');
    const stepA2 = out2.steps.find((s) => s.action === 'assert') || out2.steps[0];
    assert.match(stepA2?.error || out2.error || '', /schema error|valid/i);

    return '2 invalid assert schemas rejected explicitly';
  } finally {
    stopFsJournals();
    stopProjectHotPatchSync(mock.dir, 1000);
    await mock.close();
    fs.rmSync(mock.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('--continue (stopOnError: false) + --no-keep (keepOnFail: false) on pre-step compile fail', async () => {
  let isPlaying = true;
  let stopCalled = false;
  let getCalled = false;

  const st3 = () => ({
    ok: true, processId: process.pid, codeVersion: '1.0.2', domain: 1,
    isCompiling: false, isUpdating: false, hasCompileErrors: true,
    compileErrors: ['Assets/Scripts/Broken.cs(1,1): error CS1002: ; expected'],
    isPlaying, logCount: 0, logErrors: 0, logEventSeq: 0,
  });
  const mock = await makeMockProjectAndBridge((u) => {
    if (u === '/status') return st3();
    if (u === '/wait') return { ok: true, ready: true, status: st3() };
    if (u === '/compile') {
      return { ok: false, compiled: false, errors: ['Assets/Scripts/Broken.cs(1,1): error CS1002: ; expected'] };
    }
    if (u === '/get') {
      getCalled = true;
      return { ok: true, result: '42', text: 'hp = 42' };
    }
    if (u === '/stop') {
      stopCalled = true;
      isPlaying = false;
      return { ok: true, text: 'stopped' };
    }
    if (u === '/logs') return { ok: true, entries: [], total: 0, next: 0, more: false };
    if (u === '/keeprunning') return { ok: true, restored: 0 };
    return { ok: true };
  });

  try {
    // Write a .cs file so pre-step compile has changes / runs
    fs.writeFileSync(path.join(mock.dir, 'Assets', 'Scripts', 'Broken.cs'), 'class Broken { int x }', 'utf8');

    const out = await scenario(mock.dir, [
      { get: 'Player.hp' },
    ], { stopOnError: false, keepOnFail: false, autoShot: false, restartPlay: false });

    assert.equal(out.ok, false, 'overall scenario must be ok: false due to pre-step compile fail');
    assert.equal(getCalled, true, 'subsequent step must still execute under --continue (stopOnError: false)');
    assert.equal(stopCalled, true, '--no-keep (keepOnFail: false) must stop Play even after pre-step compile fail');
    assert.ok(out.steps.some((s) => s.action === 'stop (auto)' && s.ok), 'expected stop (auto) cleanup step');
    return 'continued past pre-step compile fail & cleaned up Play';
  } finally {
    stopFsJournals();
    stopProjectHotPatchSync(mock.dir, 1000);
    await mock.close();
    fs.rmSync(mock.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} scenario tests failed` : `✔ ${results.length}/${results.length} scenario tests passed`);
process.exitCode = failed ? 1 : 0;
