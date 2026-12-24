// Kiểm thử không cần Unity cho 8 tối ưu v2:
//   - ULB1 v2 op=6 (hotpatch_batch): đa assembly + NewTypes + Messages trong 1 khung nhị phân không Base64
//   - Chồng lấp fastAnalyzeTasks với ULB1 push (vẫn trả đủ cảnh báo UNT0008)
//   - Release inline caller repatch: tự vá kèm caller trực tiếp (2 vòng) và từ chối an toàn với lambda caller
//   - Bộ đo reload profile (Editor.log + last-reload-profile.json) và hiển thị hotAssets trong formatters
import assert from 'node:assert/strict';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { lastReloadProfile } from '../client/compile-flow.mjs';
import { compileSummary } from '../client/formatters.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const HOT_DLL = path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll');
assert.ok(fs.existsSync(HOT_DLL), 'HotPatch.dll missing; build tools/hotpatch first');

function findUnity6Data() {
  const hub = 'C:\\Program Files\\Unity\\Hub\\Editor';
  if (!fs.existsSync(hub)) return null;
  const dirs = fs.readdirSync(hub).filter((d) => /^6000\./.test(d)).sort().reverse();
  for (const d of dirs) {
    const ed = path.join(hub, d, 'Editor', 'Data');
    if (fs.existsSync(path.join(ed, 'DotNetSdkRoslyn', 'csc.dll'))) return ed;
  }
  return null;
}

const ed = findUnity6Data();
assert.ok(ed, 'Unity 6 installation not found for test-opt-v2');
const csc = path.join(ed, 'DotNetSdkRoslyn', 'csc.dll');
const ns = path.join(ed, 'NetStandard', 'ref', '2.1.0', 'netstandard.dll');
const ueCore = path.join(ed, 'Managed', 'UnityEngine', 'UnityEngine.CoreModule.dll');
const ueEd = path.join(ed, 'Managed', 'UnityEngine', 'UnityEditor.CoreModule.dll');
const shims = fs.readdirSync(path.join(ed, 'NetStandard', 'compat', '2.1.0', 'shims', 'netstandard'))
  .filter((f) => f.endsWith('.dll'))
  .map((f) => path.join(ed, 'NetStandard', 'compat', '2.1.0', 'shims', 'netstandard', f));

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-opt-v2-'));

function compileDll(name, files, outDll, extraRefs = [], optimize = false) {
  const rsp = path.join(tmp, name + '.rsp');
  const lines = [
    '-target:library', '-nologo', '-langversion:9.0', '-nostdlib+',
    optimize ? '-optimize+' : '-debug:portable',
    `-out:"${outDll}"`,
    `-r:"${ns}"`, `-r:"${ueCore}"`, `-r:"${ueEd}"`,
    ...shims.map((s) => `-r:"${s}"`),
    ...extraRefs.map((r) => `-r:"${r}"`),
    ...files.map((f) => `"${f}"`),
  ];
  fs.writeFileSync(rsp, lines.join('\n'), 'utf8');
  const r = spawnSync('dotnet', [csc, '@' + rsp], { encoding: 'utf8', windowsHide: true });
  if (r.status !== 0) throw new Error(`csc ${name} failed:\n${r.stdout}\n${r.stderr}`);
}

const proj = path.join(tmp, 'Proj');
const assetsA = path.join(proj, 'Assets', 'AsmA');
const assetsB = path.join(proj, 'Assets', 'AsmB');
const scriptAsms = path.join(proj, 'Library', 'ScriptAssemblies');
const labDir = path.join(proj, 'Library', 'UnityLab');
fs.mkdirSync(assetsA, { recursive: true });
fs.mkdirSync(assetsB, { recursive: true });
fs.mkdirSync(scriptAsms, { recursive: true });
fs.mkdirSync(labDir, { recursive: true });

fs.writeFileSync(path.join(assetsA, 'AsmA.asmdef'), JSON.stringify({ name: 'AsmA' }));
fs.writeFileSync(path.join(assetsB, 'AsmB.asmdef'), JSON.stringify({ name: 'AsmB', references: ['AsmA'] }));

const fileA = path.join(assetsA, 'Alpha.cs');
const fileB = path.join(assetsB, 'Beta.cs');
const srcA0 = `using System;
using UnityEngine;
namespace TestNs {
  public class Alpha : MonoBehaviour {
    public UnityEngine.Object target;
    public static int TinyAdd(int x) { return x + 1; }
    public static int CallTiny(int x) { return TinyAdd(x) * 2 + 100 + x * 3 + x * 4 + x * 5; }
    public static int TinyWithLambda(int x) { return x + 2; }
    public static Func<int, int> MakeLam() { return v => TinyWithLambda(v) + 1; }
    public string CheckObj() { return target != null ? target.ToString() : ""; }
  }
}`;
const srcB0 = `namespace TestNs {
  public class Beta {
    public static int Compute(int x) { return Alpha.CallTiny(x) + 5; }
  }
}`;
fs.writeFileSync(fileA, srcA0);
fs.writeFileSync(fileB, srcB0);

const dllA = path.join(scriptAsms, 'AsmA.dll');
const dllB = path.join(scriptAsms, 'AsmB.dll');
compileDll('AsmA', [fileA], dllA, [], true);
compileDll('AsmB', [fileB], dllB, [dllA], true);

const receivedFrames = [];
let ulbHandler = null;
const tok = '0123456789abcdef0123456789abcdef';
const tcpSrv = net.createServer((sock) => {
  sock.on('error', () => {});
  let buf = Buffer.alloc(0);
  sock.on('data', (chunk) => {
    buf = Buffer.concat([buf, chunk]);
    while (buf.length >= 9) {
      if (buf.subarray(0, 4).toString('ascii') !== 'ULB1') { sock.destroy(); return; }
      let pos = 4;
      const op = buf[pos++];
      if (buf.length < pos + 4) return;
      const tokLen = buf.readInt32LE(pos); pos += 4;
      if (buf.length < pos + tokLen + 4) return;
      const gotTok = buf.subarray(pos, pos + tokLen).toString('utf8'); pos += tokLen;
      const metaLen = buf.readInt32LE(pos); pos += 4;
      if (buf.length < pos + metaLen + 4) return;
      const metaRaw = buf.subarray(pos, pos + metaLen).toString('utf8'); pos += metaLen;
      const b1Len = buf.readInt32LE(pos); pos += 4;
      if (buf.length < pos + b1Len + 4) return;
      const b1 = Buffer.from(buf.subarray(pos, pos + b1Len)); pos += b1Len;
      const b2Len = buf.readInt32LE(pos); pos += 4;
      if (buf.length < pos + b2Len) return;
      const b2 = Buffer.from(buf.subarray(pos, pos + b2Len)); pos += b2Len;
      buf = buf.subarray(pos);
      assert.equal(gotTok, tok);
      const meta = JSON.parse(metaRaw);
      const frame = { op, meta, b1, b2 };
      receivedFrames.push(frame);
      const replyObj = ulbHandler
        ? ulbHandler(frame)
        : { ok: true, ms: 3, methods: (meta.patches || []).flatMap((p) => (p.methods || []).map((m) => ({ name: m.name, ok: true }))), restored: 0 };
      const rBytes = Buffer.from(JSON.stringify(replyObj), 'utf8');
      const rh = Buffer.alloc(10);
      rh.write('ULB1', 0, 'ascii');
      rh.writeUInt16LE(200, 4);
      rh.writeInt32LE(rBytes.length, 6);
      sock.write(Buffer.concat([rh, rBytes]));
    }
  });
});
await new Promise((res) => tcpSrv.listen(0, '127.0.0.1', res));
const binPort = tcpSrv.address().port;
fs.writeFileSync(path.join(labDir, 'bridge.json'), JSON.stringify({ port: 1, binPort, binVer: 2, processId: process.pid, paused: false }));
fs.writeFileSync(path.join(labDir, 'token.txt'), tok);

const hp = spawn('dotnet', [HOT_DLL, 'serve', '--project', proj, '--idle', '2'], { stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
let hpInfo = null;
for (let i = 0; i < 120; i++) {
  const f = path.join(labDir, 'hotpatch.json');
  if (fs.existsSync(f)) { try { hpInfo = JSON.parse(fs.readFileSync(f, 'utf8')); break; } catch {} }
  await new Promise((r) => setTimeout(r, 50));
}
assert.ok(hpInfo?.port > 0, 'HotPatch daemon failed to start');

async function post(ep, body) {
  const res = await fetch(`http://127.0.0.1:${hpInfo.port}/${ep}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-HotPatch-Token': hpInfo.token },
    body: JSON.stringify(body),
  });
  return res.json();
}

const commonRefs = [ns, ueCore, ueEd, ...shims];
const makeCtx = (codeOpt, domain) => ({
  project: proj.replace(/\\/g, '/'),
  domain,
  codeOptimization: codeOpt,
  supported: true,
  inlineCheck: true,
  hotFields: false,
  newTypes: true,
  hotRef: true,
  crossAsm: true,
  coroutineMessages: true,
  swapAbi: true,
  assemblies: [
    { name: 'AsmA', output: dllA.replace(/\\/g, '/'), sources: [fileA.replace(/\\/g, '/')], defines: [], references: commonRefs.map((x) => x.replace(/\\/g, '/')), stamp: String(fs.statSync(dllA).mtimeMs), asmDef: path.join(assetsA, 'AsmA.asmdef').replace(/\\/g, '/'), analyzers: [], loaded: true },
    { name: 'AsmB', output: dllB.replace(/\\/g, '/'), sources: [fileB.replace(/\\/g, '/')], defines: [], references: [...commonRefs, dllA].map((x) => x.replace(/\\/g, '/')), stamp: String(fs.statSync(dllB).mtimeMs), asmDef: path.join(assetsB, 'AsmB.asmdef').replace(/\\/g, '/'), analyzers: [], loaded: true },
  ],
});

let passed = 0;
async function runCase(name, fn) {
  await fn();
  passed++;
  console.log(`  ok: ${name}`);
}

try {
  const snap = await post('snapshot', { domain: 1000001, ctx: makeCtx('Debug', 1000001) });
  assert.equal(snap.ok, true, 'snapshot failed: ' + JSON.stringify(snap));

  await runCase('overlapped fastAnalyzeTasks + ULB1v2 op=6 still returns UNT0008', async () => {
    fs.writeFileSync(fileA, srcA0.replace('return target != null ? target.ToString() : "";', 'return target?.ToString() ?? "";'));
    receivedFrames.length = 0;
    const r = await post('patch', { domain: 1000001, push: true, messages: true, analyze: 'bug' });
    assert.equal(r.status, 'applied', JSON.stringify(r));
    assert.equal(receivedFrames.length, 1);
    assert.equal(receivedFrames[0].op, 6);
    assert.ok((r.analyzerWarnings || []).some((w) => w.id === 'UNT0008'), 'missing UNT0008: ' + JSON.stringify(r.analyzerWarnings));
  });

  await runCase('ULB1v2 op=6 batches multi-assembly + NewTypes + Messages without Base64', async () => {
    const fileNew = path.join(assetsA, 'FreshHelper.cs');
    fs.writeFileSync(fileNew, 'namespace TestNs { public static class FreshHelper { public static int K() => 42; } }');
    fs.writeFileSync(
      fileA,
      srcA0
        .replace('return x + 1;', 'return x + FreshHelper.K();')
        .replace('public string CheckObj()', 'void Update() { int z = FreshHelper.K(); }\n    public string CheckObj()')
    );
    fs.writeFileSync(fileB, srcB0.replace('+ 5;', '+ 99;'));
    receivedFrames.length = 0;
    const r = await post('patch', { domain: 1000001, push: true, messages: true, analyze: 'none' });
    assert.equal(r.status, 'applied', JSON.stringify(r));
    assert.equal(receivedFrames.length, 1);
    const f = receivedFrames[0];
    assert.equal(f.op, 6);
    assert.equal(f.meta.patches.length, 2);
    assert.equal(f.meta.newTypes.length, 1);
    assert.equal(f.meta.hasMessages, true);
    assert.equal(f.meta.messages?.length, 1);
    assert.equal(f.meta.messages[0].message, 'Update');
    for (const item of [...f.meta.newTypes, ...f.meta.patches]) {
      assert.ok(item.dllLen > 100);
      assert.equal(f.b1.subarray(item.dllOff, item.dllOff + 2).toString('ascii'), 'MZ');
      assert.ok(item.pdbLen > 50);
      assert.equal(f.b2.subarray(item.pdbOff, item.pdbOff + 4).toString('ascii'), 'BSJB');
    }
    assert.ok(r.newTypes?.length === 1 && !r.newTypes[0].dll);
    fs.rmSync(fileNew, { force: true });
  });

  await runCase('Release inline caller repatch patches TinyAdd + CallTiny automatically in 2 rounds', async () => {
    fs.writeFileSync(fileA, srcA0);
    fs.writeFileSync(fileB, srcB0);
    const snapRel = await post('snapshot', { domain: 1000002, ctx: makeCtx('Release', 1000002) });
    assert.equal(snapRel.ok, true);
    fs.writeFileSync(fileA, srcA0.replace('return x + 1;', 'return x + 77;'));
    receivedFrames.length = 0;
    let round = 0;
    ulbHandler = (frame) => {
      round++;
      if (round === 1) {
        const m0 = frame.meta.patches[0].methods[0];
        assert.ok(m0.checkInline, 'Round 1 TinyAdd must carry checkInline');
        return {
          ok: false, ms: 2, inlinedCanRetry: true,
          methods: [{ name: m0.name, ok: false, inlined: true, assembly: frame.meta.patches[0].assembly, token: m0.token, error: 'inlined' }],
        };
      }
      return { ok: true, ms: 3, methods: frame.meta.patches.flatMap((p) => p.methods.map((m) => ({ name: m.name, ok: true }))), restored: 0 };
    };
    const r = await post('patch', { domain: 1000002, push: true, analyze: 'none' });
    assert.equal(r.status, 'applied', JSON.stringify(r));
    assert.equal(receivedFrames.length, 2);
    const r2Methods = receivedFrames[1].meta.patches.flatMap((p) => p.methods);
    assert.equal(r2Methods.length, 2, JSON.stringify(r2Methods.map((m) => m.name)));
    assert.ok(r2Methods.some((m) => m.name.endsWith('::TinyAdd') && !m.checkInline));
    assert.ok(r2Methods.some((m) => m.name.endsWith('::CallTiny')));
    assert.ok((r.notes || []).some((n) => n.includes('re-patched 1 direct caller(s)')));
  });

  await runCase('Release inline caller repatch refuses lambda caller safely -> fallback', async () => {
    fs.writeFileSync(fileA, srcA0.replace('return x + 2;', 'return x + 88;'));
    receivedFrames.length = 0;
    ulbHandler = (frame) => {
      const m0 = frame.meta.patches[0].methods[0];
      return {
        ok: false, ms: 2, inlinedCanRetry: true,
        methods: [{ name: m0.name, ok: false, inlined: true, assembly: frame.meta.patches[0].assembly, token: m0.token, error: 'inlined' }],
      };
    };
    const r = await post('patch', { domain: 1000002, push: true, analyze: 'none' });
    assert.equal(r.status, 'fallback', JSON.stringify(r));
    assert.match(r.reason, /compiler-generated/i);
  });

  await runCase('lastReloadProfile merges Editor.log + ReloadProfiler JSON and formats compileSummary + hotAssets', async () => {
    const nowMs = Date.now();
    fs.writeFileSync(path.join(labDir, 'unity-batch.log'),
      'Domain Reload Profiling: 5720ms\n\tProcessInitializeOnLoadAttributes (2310ms)\n\tLoadAssemblies (890ms)\n');
    fs.writeFileSync(path.join(labDir, 'last-reload-profile.json'), JSON.stringify({
      ok: true, atUtcMs: nowMs, afterReloadMs: 5700, postprocessTotalMs: 420,
      slowInitCallbacks: [{ name: 'Odin.Init', ms: 610, calls: 1 }],
      slowPostprocessors: [{ name: 'SpinePost.OnPostprocessAllAssets', ms: 340, calls: 2 }],
      initOnLoadAssemblies: [{ assembly: 'Assembly-CSharp-Editor', count: 31 }],
    }));
    const rp = lastReloadProfile(proj, { batchMode: true, since: nowMs - 1000 });
    assert.equal(rp.ms, 5720);
    assert.equal(rp.slowInit[0].name, 'Odin.Init');
    assert.equal(rp.slowPost[0].name, 'SpinePost.OnPostprocessAllAssets');
    const sum = compileSummary({
      ok: true, compiled: true, reloaded: true, ms: 6100, reload: rp,
      assets: { hotAssets: ['Assets/ui.png'], imported: ['Assets/ui.png'] },
    }).join('\n');
    assert.match(sum, /domain reload 5720 ms/);
    assert.match(sum, /slow init callbacks: Odin\.Init 610 ms/);
    assert.match(sum, /slow postprocessors: SpinePost\.OnPostprocessAllAssets 340 ms \(2x\)/);
    assert.match(sum, /\[InitializeOnLoad\] hooks: Assembly-CSharp-Editor \(31\)/);
    assert.match(sum, /hot assets \(in-memory during Play\): Assets\/ui\.png/);
  });

  await post('quit', {}).catch(() => {});
  console.log(`✔ ${passed}/${passed} opt-v2 tests passed`);
} finally {
  tcpSrv.close();
  try { hp.kill(); } catch {}
  await new Promise((r) => setTimeout(r, 200));
  try { fs.rmSync(tmp, { recursive: true, force: true }); } catch {}
}
