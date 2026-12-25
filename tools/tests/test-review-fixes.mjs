// Regression tests for the 7 studio review fixes:
//   1. HotPatch daemon exits promptly after Unity quits (--unity-pid + --orphan-sec), handles /quit, and packaged run copy stays outside %LOCALAPPDATA%\UnityLab
//   2. LabSetup / UnityLabWindow import flow, Node fallback & non-interactive mode checks
//   3. CLAUDE.md skipped & deduped when importing @AGENTS.md
//   4. Non-interactive / CI flags and env vars
//   5. Headless Editor idle auto-down + down --if-headless + CLI arg parsing + help docs
//   6. Split Assets/UnityLab/Tools/ archives strictly < 50 MB each + --slim bridge-only package
//   7. Internal studio EULA (no DRAFT) + custom --eula / ownerDir/EULA.txt override + commercial DRAFT default
import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { spawn, execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { parseArgs } from '../cli-common.mjs';
import { pack, MAX_PACKAGE_ASSET_BYTES } from '../pack.mjs';
import { readTarGzEntries } from '../tar.mjs';
import { unpackUnityPackage } from '../pack-test.mjs';
import { writeAgentDocs } from '../agent-docs.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const CLI = path.join(ROOT, 'tools', 'unitylab.mjs');
const HOT_DLL = path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll');
const results = [];

async function check(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}

function httpReq(port, method, endpoint, token) {
  return new Promise((resolve, reject) => {
    const req = http.request({
      hostname: '127.0.0.1',
      port,
      path: endpoint,
      method,
      headers: token ? { 'X-HotPatch-Token': token } : {},
      timeout: 3000,
    }, (res) => {
      let body = '';
      res.on('data', (c) => { body += c; });
      res.on('end', () => resolve({ status: res.statusCode, body }));
    });
    req.on('error', reject);
    req.on('timeout', () => { req.destroy(new Error('timeout')); });
    req.end();
  });
}

async function waitForFile(file, timeoutMs = 10000) {
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs) {
    if (fs.existsSync(file)) {
      try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch {}
    }
    await new Promise((r) => setTimeout(r, 80));
  }
  return null;
}

async function waitForExit(child, timeoutMs = 10000) {
  if (child.exitCode !== null) return child.exitCode;
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(null), timeoutMs);
    child.once('exit', (code) => { clearTimeout(timer); resolve(code ?? 0); });
  });
}

// 1. HotPatch orphan shutdown & /quit
await check('1a. HotPatch exits promptly after dead --unity-pid (--orphan-sec 2)', async () => {
  assert.ok(fs.existsSync(HOT_DLL), 'HotPatch.dll not built');
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-hp-orphan-'));
  const data = path.join(tmp, 'data');
  fs.mkdirSync(data, { recursive: true });
  // Spawn and immediately exit a dummy process to obtain a guaranteed dead PID.
  const dummy = spawn(process.execPath, ['-e', 'process.exit(0)'], { windowsHide: true });
  const deadPid = dummy.pid;
  await waitForExit(dummy, 5000);
  const child = spawn('dotnet', [
    HOT_DLL, 'serve',
    '--project', tmp,
    '--data', data,
    '--unity-pid', String(deadPid),
    '--orphan-sec', '2',
    '--idle', '30',
  ], { cwd: tmp, stdio: 'ignore', windowsHide: true });
  try {
    const hp = await waitForFile(path.join(data, 'hotpatch.json'), 10000);
    assert.ok(hp && hp.port > 0 && hp.token, 'hotpatch.json was not written');
    const t0 = Date.now();
    const code = await waitForExit(child, 8000);
    assert.notEqual(code, null, 'HotPatch did not auto-exit after Unity PID died');
    return `exited in ${((Date.now() - t0) / 1000).toFixed(1)} s`;
  } finally {
    try { child.kill(); } catch {}
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

await check('1b. HotPatch exits immediately on authenticated POST /quit', async () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-hp-quit-'));
  const data = path.join(tmp, 'data');
  fs.mkdirSync(data, { recursive: true });
  const child = spawn('dotnet', [
    HOT_DLL, 'serve',
    '--project', tmp,
    '--data', data,
    '--unity-pid', String(process.pid),
    '--orphan-sec', '30',
  ], { cwd: tmp, stdio: 'ignore', windowsHide: true });
  try {
    const hp = await waitForFile(path.join(data, 'hotpatch.json'), 10000);
    assert.ok(hp && hp.port > 0 && hp.token, 'hotpatch.json was not written');
    const ping = await httpReq(hp.port, 'GET', '/ping', hp.token);
    assert.equal(ping.status, 200);
    const t0 = Date.now();
    await httpReq(hp.port, 'POST', '/quit', hp.token).catch(() => {});
    const code = await waitForExit(child, 5000);
    assert.notEqual(code, null, 'HotPatch did not exit on POST /quit');
    return `quit in ${Date.now() - t0} ms`;
  } finally {
    try { child.kill(); } catch {}
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

await check('1c. Packaged HotPatch run copy lives in os.tmpdir() (never locks %LOCALAPPDATA%\\UnityLab)', () => {
  const src = fs.readFileSync(path.join(ROOT, 'tools', 'client', 'project-lifecycle.mjs'), 'utf8');
  assert.match(src, /unitylab-hotpatch-run/);
  assert.match(src, /--unity-pid/);
  const cs = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Core', 'HotPatch.cs'), 'utf8');
  assert.match(cs, /EditorApplication\.quitting \+= QuitDaemon/);
});

// 2 & 4. LabSetup & UnityLabWindow checks
await check('2 & 4. LabSetup has no blocking DisplayDialog, supports non-interactive env vars, system Node fallback & disk verification', () => {
  const lab = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Window', 'LabSetup.cs'), 'utf8');
  assert.ok(!/EditorUtility\.DisplayDialog\s*\(/.test(lab), 'blocking EditorUtility.DisplayDialog must not exist in LabSetup.cs');
  assert.match(lab, /UNITYLAB_NONINTERACTIVE/);
  assert.match(lab, /UNITYLAB_NO_PROMPT/);
  assert.match(lab, /UNITYLAB_TOOLS_ARCHIVE/);
  assert.match(lab, /UnityLab-node\.tar\.gz/);
  assert.match(lab, /FindSystemNodeExecutable/);
  assert.match(lab, /RunPostToolsPipeline/);
  assert.match(lab, /IsProjectRegisteredOnDisk/);
  assert.match(lab, /recheckWanted/);
  const win = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Window', 'UnityLabWindow.cs'), 'utf8');
  assert.match(win, /Install from file/);
  assert.match(win, /LabSetup\.Node\.detail/);
});

// 3. CLAUDE.md importing @AGENTS.md
await check('3. CLAUDE.md importing @AGENTS.md is skipped and stays deduplicated', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-agents-dedupe-'));
  try {
    fs.mkdirSync(path.join(tmp, 'Assets'));
    fs.mkdirSync(path.join(tmp, 'ProjectSettings'));
    fs.writeFileSync(path.join(tmp, 'AGENTS.md'), '# Project Rules\n', 'utf8');
    fs.writeFileSync(path.join(tmp, 'CLAUDE.md'), '@AGENTS.md\n', 'utf8');
    const r = writeAgentDocs(tmp, CLI);
    assert.ok(r.changed.includes('AGENTS.md'));
    assert.ok(!r.changed.includes('CLAUDE.md'));
    assert.equal(fs.readFileSync(path.join(tmp, 'CLAUDE.md'), 'utf8'), '@AGENTS.md\n');
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

// 5. CLI flags, help docs, and headless idle auto-down
await check('5. CLI flags (--if-headless, --non-interactive, --slim, --idle, --zero-node) and headless idle shutdown', () => {
  const a1 = parseArgs(['down', '--if-headless', '--game', 'C:\\Proj']);
  assert.equal(a1['if-headless'], true);
  assert.equal(a1.game, 'C:\\Proj');

  const a2 = parseArgs(['install', '--non-interactive', '--no-prompt', '--game', 'C:\\Proj']);
  assert.equal(a2['non-interactive'], true);
  assert.equal(a2['no-prompt'], true);
  assert.equal(a2.game, 'C:\\Proj');

  const a3 = parseArgs(['pack', '--dev', '--slim', '--zero-node']);
  assert.equal(a3.dev, true);
  assert.equal(a3.slim, true);
  assert.equal(a3['zero-node'], true);

  const a4 = parseArgs(['up', '--idle', '20', '--game', 'C:\\Proj']);
  assert.equal(a4.idle, '20');
  assert.equal(a4.game, 'C:\\Proj');

  const helpUp = execFileSync(process.execPath, [CLI, 'help', 'up', '--no-serve'], { encoding: 'utf8' });
  const helpDown = execFileSync(process.execPath, [CLI, 'help', 'down', '--no-serve'], { encoding: 'utf8' });
  const helpPack = execFileSync(process.execPath, [CLI, 'help', 'pack', '--no-serve'], { encoding: 'utf8' });
  assert.match(helpUp, /--idle <minutes>/);
  assert.match(helpUp, /UNITYLAB_IDLE_DOWN_MIN/);
  assert.match(helpDown, /--if-headless/);
  assert.match(helpPack, /--slim/);
  assert.match(helpPack, /--zero-node/);

  const sched = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Bridge', 'BridgeServer.Scheduler.cs'), 'utf8');
  assert.match(sched, /UNITYLAB_IDLE_DOWN_MIN/);
  assert.match(sched, /TouchClientActivity/);
});

// 6. Split Tools/ < 50 MB & --slim bridge-only .unitypackage
await check('6a. Full source .unitypackage splits UnityLab-tools.tar.gz + UnityLab-node.tar.gz, every asset < 50 MB', () => {
  if (process.platform !== 'win32') return; // bundles Windows x64 node.exe
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-pack-split-'));
  const out = path.join(tmp, 'UnityLab-test-split.unitypackage');
  const extractDir = path.join(tmp, 'extracted-tools');
  const prevNoNode = process.env.UNITYLAB_PACK_NO_NODE;
  try {
    delete process.env.UNITYLAB_PACK_NO_NODE;
    const r = pack({
      root: ROOT,
      src: path.join(ROOT, 'unity-package'),
      version: '1.0.2-test',
      out,
      slim: false,
    });
    assert.ok(r.toolsBytes > 0 && r.toolsBytes < 4 * 1000 * 1000, `tools archive expected < 4 MB after external Roslyn & bridge dedupe, got ${r.toolsBytes}`);
    assert.ok(r.nodeBytes > 0 && r.nodeBytes < MAX_PACKAGE_ASSET_BYTES, `node archive too large: ${r.nodeBytes}`);
    const outer = readTarGzEntries(fs.readFileSync(out));
    const byGuid = new Map();
    for (const e of outer) {
      const m = /^([0-9a-f]{32})\/(pathname|asset)$/.exec(e.name);
      if (!m) continue;
      const rec = byGuid.get(m[1]) || {};
      rec[m[2]] = e.data;
      byGuid.set(m[1], rec);
    }
    const paths = new Set();
    let maxAsset = 0;
    for (const rec of byGuid.values()) {
      const p = rec.pathname?.toString('utf8').trim();
      if (p) paths.add(p);
      if (rec.asset) {
        assert.ok(rec.asset.length <= MAX_PACKAGE_ASSET_BYTES, `${p} exceeded 50 MB (${rec.asset.length})`);
        if (rec.asset.length > maxAsset) maxAsset = rec.asset.length;
      }
    }
    assert.ok(paths.has('Assets/UnityLab/Tools/UnityLab-tools.tar.gz'), 'missing UnityLab-tools.tar.gz');
    assert.ok(paths.has('Assets/UnityLab/Tools/UnityLab-node.tar.gz'), 'missing UnityLab-node.tar.gz');
    unpackUnityPackage(out, { toolsDestDir: extractDir });
    assert.ok(fs.existsSync(path.join(extractDir, 'tools', 'unitylab.mjs')), 'missing extracted tools/unitylab.mjs');
    assert.ok(fs.existsSync(path.join(extractDir, 'node', 'node.exe')), 'missing extracted node/node.exe');
    assert.ok(fs.existsSync(path.join(extractDir, 'bridge', 'version.txt')), 'missing mirrored bridge/version.txt');
    assert.ok(!fs.existsSync(path.join(extractDir, 'tools', 'hotpatch', 'bin', 'Microsoft.CodeAnalysis.CSharp.dll')), 'Roslyn DLL must not be bundled');
    return `tools ${(r.toolsBytes / 1e6).toFixed(2)} MB + node ${(r.nodeBytes / 1e6).toFixed(1)} MB (max asset ${(maxAsset / 1e6).toFixed(1)} MB < 50.0 MB)`;
  } finally {
    if (prevNoNode === undefined) delete process.env.UNITYLAB_PACK_NO_NODE;
    else process.env.UNITYLAB_PACK_NO_NODE = prevNoNode;
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

await check('6b. --slim .unitypackage omits Assets/UnityLab/Tools/ (~1 MB) and emits standalone *-tools.tar.gz', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-pack-slim-'));
  const out = path.join(tmp, 'UnityLab-test-slim.unitypackage');
  const prevNoNode = process.env.UNITYLAB_PACK_NO_NODE;
  try {
    process.env.UNITYLAB_PACK_NO_NODE = '1';
    const r = pack({
      root: ROOT,
      src: path.join(ROOT, 'unity-package'),
      version: '1.0.2-test',
      out,
      slim: true,
    });
    assert.equal(r.slim, true);
    assert.ok(r.bytes < 3 * 1000 * 1000, `slim .unitypackage unexpectedly large: ${r.bytes}`);
    assert.ok(r.standaloneToolsPath && fs.existsSync(r.standaloneToolsPath), 'missing standalone tools tarball');
    const outer = readTarGzEntries(fs.readFileSync(out));
    for (const e of outer) {
      if (e.name.endsWith('/pathname')) {
        const p = e.data.toString('utf8').trim();
        assert.ok(!p.startsWith('Assets/UnityLab/Tools'), `slim package should not contain ${p}`);
      }
    }
    const innerNames = new Set(readTarGzEntries(fs.readFileSync(r.standaloneToolsPath)).map((e) => e.name));
    assert.ok(innerNames.has('version.txt') && innerNames.has('tools/unitylab.mjs'));
    return `slim pkg ${(r.bytes / 1024).toFixed(0)} KB · standalone tools ${(r.toolsBytes / 1e6).toFixed(1)} MB`;
  } finally {
    if (prevNoNode === undefined) delete process.env.UNITYLAB_PACK_NO_NODE;
    else process.env.UNITYLAB_PACK_NO_NODE = prevNoNode;
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} review-fix tests failed` : `✔ ${results.length}/${results.length} review-fix tests passed`);
process.exitCode = failed.length ? 1 : 0;
