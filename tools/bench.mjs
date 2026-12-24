// bench.mjs — đo các thao tác agent gọi thường xuyên trên một project thật, để so trước / sau mỗi cải tiến và so với web / Godot.
// Mỗi phép đo chạy n lần, trả trung vị + p90 + cách Unity xử lý (vá nóng / biên dịch đủ). Code đo nằm trong <thư mục>/__UnityLabBench
// (mặc định Assets/, --asm <tên asmdef>: cạnh asmdef đó để đo đúng assembly lớn của game), xóa sau khi đo (--keep để giữ).
//   status / eval        độ trễ một lệnh (trong tiến trình Node, không tính khởi động CLI)
//   hot                  sửa thân hàm -> compile -> eval thấy giá trị mới
//   field                thêm field static mới + dùng nó -> compile -> eval
//   ctor                 sửa thân constructor -> compile -> eval new X().v
//   signature            đổi chữ ký hàm (thêm / bỏ tham số) -> compile -> eval
//   newfile              thêm file .cs có class mới -> compile -> eval thấy kiểu mới
//   play / stop          vào Play (tới khi chạy hẳn) / thoát Play, scene nhỏ của bench
//   loop                 vòng đầu-cuối: sửa thân hàm -> scenario [compile, play, chờ 3 frame, eval expect, chụp 320x240, stop]
import fs from 'node:fs';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import { status, call, evaluate, compile, compileSummary, runCmd, scenario, scenarioSummary } from './client.mjs';

const ALL = ['status', 'eval', 'hot', 'field', 'ctor', 'signature', 'newfile', 'play', 'loop'];

function stats(xs) {
  const s = [...xs].sort((a, b) => a - b);
  const q = (p) => s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)];
  return { n: s.length, median: s.length ? (s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2) : null, p90: s.length ? q(0.9) : null, min: s[0], max: s[s.length - 1] };
}

// scene đang mở trong Editor: { dirty: [đường dẫn scene có thay đổi chưa lưu], setup: [{ path, loaded, active }] }
async function openScenesSetup(project) {
  const r = await evaluate(project, `
    var dirty = new System.Collections.Generic.List<string>();
    for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++) {
      var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
      if (s.isDirty) dirty.Add(string.IsNullOrEmpty(s.path) ? "(untitled scene)" : s.path);
    }
    var parts = new System.Collections.Generic.List<string>();
    foreach (var x in UnityEditor.SceneManagement.EditorSceneManager.GetSceneManagerSetup())
      parts.Add((x.isActive ? "1" : "0") + (x.isLoaded ? "1" : "0") + x.path);
    return string.Join("\\n", dirty) + "\\u0001" + string.Join("\\n", parts);`);
  if (!r.ok) throw new Error(`could not read the open scenes: ${r.error || (r.errors || []).join(' | ')}`);
  const [d = '', s = ''] = String(r.result ?? '').split('\u0001');
  return {
    dirty: d.split('\n').filter(Boolean),
    setup: s.split('\n').filter((l) => l.length > 2).map((l) => ({ active: l[0] === '1', loaded: l[1] === '1', path: l.slice(2) })),
  };
}

// C# mở lại bộ scene đã nhớ (scene chưa lưu bao giờ thì không mở lại được: bỏ); không còn scene nào thì mở scene trống
export function restoreScenesCode(setup) {
  const list = (setup || []).filter((x) => x.path);
  if (list.length && !list.some((x) => x.active && x.loaded)) {
    const first = list.find((x) => x.loaded) || list[0];
    first.active = true; first.loaded = true;
  }
  if (!list.length) return 'UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single); return "empty";';
  const items = list.map((x) => `new UnityEditor.SceneManagement.SceneSetup { path = ${JSON.stringify(x.path)}, isLoaded = ${x.loaded}, isActive = ${x.active} }`);
  return `UnityEditor.SceneManagement.EditorSceneManager.RestoreSceneManagerSetup(new[] { ${items.join(', ')} }); return "restored";`;
}

// tìm thư mục của asmdef theo tên assembly (bỏ qua Packages, UnityLab)
function findAsmdefDir(project, name) {
  const stack = [path.join(project, 'Assets')];
  while (stack.length) {
    const d = stack.pop();
    let entries;
    try { entries = fs.readdirSync(d, { withFileTypes: true }); } catch { continue; }
    for (const e of entries) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) { if (!/^(UnityLab|__UnityLabBench)$/.test(e.name)) stack.push(p); }
      else if (e.name.endsWith('.asmdef')) {
        try { if (JSON.parse(fs.readFileSync(p, 'utf8').replace(/^﻿/, '')).name === name) return d; } catch {}
      }
    }
  }
  throw new Error(`no .asmdef named "${name}" under Assets`);
}

const target = (v, sig, ctor, fields, ret) => `// UnityLab bench (deleted after the run)
namespace UnityLabBench
{
    public class BenchTarget : UnityEngine.MonoBehaviour
    {
${fields.map((f) => `        public static int ${f} = ${f.slice(1)};`).join('\n')}
        public int frames;
        void Update() { frames++; }
        public static int Version() { return ${ret || v}; }
        public static int Sig(${sig ? 'int a, int b = 0' : 'int a'}) { return a + 1; }
    }

    public class BenchPoco
    {
        public int v;
        public BenchPoco() { v = ${ctor}; }
    }
}
`;

export async function bench(project, { n = 5, only = ALL, asm, keep = false, log = () => {} } = {}) {
  const t00 = performance.now();
  const s0 = await status(project, 10000);
  if (!s0) throw new Error('Editor not answering: run up first');
  if (s0.isPlaying) throw new Error('Editor is in Play: stop first');
  const root = asm ? findAsmdefDir(project, asm) : path.join(project, 'Assets');
  const dir = path.join(root, '__UnityLabBench');
  const rel = (p) => path.relative(project, p).replace(/\\/g, '/');
  const scene = rel(path.join(dir, 'Bench.unity'));
  const file = path.join(dir, 'BenchTarget.cs');
  if (fs.existsSync(dir)) throw new Error(`${dir} already exists (an earlier bench did not clean up?): delete it and compile`);
  // bench mở scene riêng (NewScene Single không hỏi lưu): scene đang sửa dở thì từ chối; nhớ bộ scene đang mở để mở lại khi xong
  const scenes = await openScenesSetup(project);
  if (scenes.dirty.length) throw new Error(`unsaved changes in open scene(s): ${scenes.dirty.join(', ')}. Save or discard them in Unity before running bench (bench opens its own scene)`);
  const st = { v: 1, sig: false, ctor: 1, fields: [], ret: null };
  const write = () => fs.writeFileSync(file, target(st.v, st.sig, st.ctor, st.fields, st.ret));
  const out = { project, unity: s0.unityVersion, bridge: s0.codeVersion, codeOptimization: s0.codeOptimization, asm: asm || 'Assembly-CSharp', n, at: new Date().toISOString(), results: {}, notes: [] };
  const rec = (name, ms, mode) => { (out.results[name] ||= { samples: [], modes: {} }); out.results[name].samples.push(Math.round(ms)); if (mode) out.results[name].modes[mode] = (out.results[name].modes[mode] || 0) + 1; };
  const mode = (r) => (!r.ok ? 'error' : r.hot ? (r.patched || (r.methods || []).length ? 'hot' : 'nochange') : r.compiled ? 'full' : 'nochange');
  const ev = async (code, want) => {
    const r = await evaluate(project, code);
    if (!r.ok) throw new Error(`eval ${code}: ${r.error || ''} ${(r.errors || []).join(' | ')}`);
    if (want !== undefined && r.result !== String(want)) throw new Error(`eval ${code}: got ${r.result}, expected ${want} (new code not running?)`);
    return r.result;
  };
  // sửa file -> compile -> eval thấy giá trị mới; trả thời gian từ lúc ghi file tới lúc eval xác nhận
  const edit = async (name, change, check, want) => {
    change();
    const t = performance.now();
    write();
    const r = await compile(project);
    if (!r.ok) throw new Error(`${name}: ${compileSummary(r).join(' | ')}`);
    await ev(check, want);
    const ms = performance.now() - t;
    rec(name, ms, mode(r));
    log(`  ${name}: ${Math.round(ms)} ms (${mode(r)}${r.hotNote ? ': ' + r.hotNote.slice(0, 80) : ''})`);
    return r;
  };

  try {
    // chuẩn bị: thư mục + script + scene, biên dịch đủ một lần
    fs.mkdirSync(dir, { recursive: true });
    write();
    let t = performance.now();
    const c = await compile(project, { hot: false, wait: true }); // biên dịch thật: BenchTarget là MonoBehaviour gắn vào scene đã lưu
    if (!c.ok) throw new Error('setup compile: ' + compileSummary(c).join(' | '));
    await ev('UnityLabBench.BenchTarget.Version()', 1);
    out.setupMs = Math.round(performance.now() - t);
    log(`  setup (new folder + script, full compile): ${out.setupMs} ms`);
    await ev(`var s = UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects, UnityEditor.SceneManagement.NewSceneMode.Single);
new GameObject("Bench").AddComponent<UnityLabBench.BenchTarget>();
UnityEditor.SceneManagement.EditorSceneManager.SaveScene(s, "${scene}"); return s.path;`);

    if (only.includes('status')) {
      for (let i = 0; i < Math.max(20, n); i++) { t = performance.now(); await status(project, 5000); rec('status', performance.now() - t); }
    }
    if (only.includes('eval')) {
      await ev('1 + 1'); // lần đầu nạp HotPatch / Roslyn
      for (let i = 0; i < Math.max(10, n); i++) { t = performance.now(); await ev(`${i} + 1`, i + 1); rec('eval', performance.now() - t); }
    }
    if (only.includes('hot')) for (let i = 0; i < n; i++) await edit('hot', () => { st.v++; }, 'UnityLabBench.BenchTarget.Version()', st.v + 1);
    if (only.includes('field')) for (let i = 0; i < n; i++) {
      await edit('field', () => { st.ret = `f${100 + st.fields.length}`; st.fields.push(st.ret); }, 'UnityLabBench.BenchTarget.Version()', 100 + st.fields.length);
    }
    st.ret = null; st.v = 500;
    if (only.includes('ctor')) for (let i = 0; i < n; i++) await edit('ctor', () => { st.ctor++; }, 'new UnityLabBench.BenchPoco().v', st.ctor + 1);
    if (only.includes('signature')) for (let i = 0; i < n; i++) {
      await edit('signature', () => { st.sig = !st.sig; }, 'UnityLabBench.BenchTarget.Sig(1)', 2);
    }
    if (only.includes('newfile')) for (let i = 0; i < n; i++) {
      const f = path.join(dir, `BenchNew${i}.cs`);
      t = performance.now();
      fs.writeFileSync(f, `namespace UnityLabBench { public static class BenchNew${i} { public static int Id() => ${i + 1000}; } }\n`);
      const r = await compile(project);
      if (!r.ok) throw new Error('newfile: ' + compileSummary(r).join(' | '));
      await ev(`UnityLabBench.BenchNew${i}.Id()`, i + 1000);
      const ms = performance.now() - t;
      rec('newfile', ms, mode(r));
      log(`  newfile: ${Math.round(ms)} ms (${mode(r)})`);
    }
    if (only.includes('play')) for (let i = 0; i < n; i++) {
      t = performance.now();
      const p = await runCmd(project, 'play', { scene });
      if (p.ok === false) throw new Error('play: ' + (p.error || JSON.stringify(p)));
      rec('play', performance.now() - t);
      t = performance.now();
      const s = await runCmd(project, 'stop');
      if (s.ok === false) throw new Error('stop: ' + (s.error || JSON.stringify(s)));
      rec('stop', performance.now() - t);
      log(`  play ${out.results.play.samples.at(-1)} ms · stop ${out.results.stop.samples.at(-1)} ms`);
    }
    if (only.includes('loop')) for (let i = 0; i < n; i++) {
      st.v++;
      t = performance.now();
      write();
      const r = await scenario(project, ['compile', { play: scene }, { wait: { frames: 3 } },
        { eval: 'UnityLabBench.BenchTarget.Version()', expect: String(st.v) }, { shot: { w: 320, h: 240 } }, 'stop'], { logs: 'none' });
      const ms = performance.now() - t;
      if (!r.ok) throw new Error('loop: ' + scenarioSummary(r).join(' | '));
      rec('loop', ms, r.steps[0]?.text && /hot-patched/.test(r.steps[0].text) ? 'hot' : 'full');
      log(`  loop: ${Math.round(ms)} ms`);
    }
  } finally {
    if (!keep) {
      // thoát Play nếu còn, mở scene trống, xóa thư mục bench, biên dịch đủ để Unity bỏ kiểu của bench
      if ((await status(project, 5000))?.isPlaying) await runCmd(project, 'stop').catch(() => {});
      const restored = await evaluate(project, restoreScenesCode(scenes.setup)).catch((e) => ({ ok: false, error: e.message }));
      if (!restored?.ok) out.notes.push('could not reopen the scenes that were open before bench: ' + (restored?.error || (restored?.errors || []).join(' | ')));
      fs.rmSync(dir, { recursive: true, force: true });
      fs.rmSync(dir + '.meta', { force: true });
      const t = performance.now();
      const r = await compile(project, { hot: false }).catch((e) => ({ ok: false, errors: [e.message] }));
      out.cleanupMs = Math.round(performance.now() - t);
      if (!r.ok) out.notes.push('cleanup compile failed: ' + (r.errors || []).join(' | '));
    }
  }
  for (const [k, v] of Object.entries(out.results)) Object.assign(v, stats(v.samples));
  out.totalMs = Math.round(performance.now() - t00);
  return out;
}

export function benchSummary(r) {
  const lines = [`bench ${r.project} · Unity ${r.unity} · bridge ${r.bridge} · ${r.codeOptimization || '?'} · assembly ${r.asm} · n=${r.n} · ${Math.round(r.totalMs / 1000)} s`,
    `  setup (new script, full compile) ${r.setupMs} ms${r.cleanupMs ? ` · cleanup ${r.cleanupMs} ms` : ''}`,
    '  measure      median      p90      min      max   how'];
  const f = (x) => String(x ?? '-').padStart(8);
  for (const [k, v] of Object.entries(r.results)) {
    const how = Object.entries(v.modes || {}).map(([m, c]) => `${m}×${c}`).join(' ');
    lines.push(`  ${k.padEnd(10)} ${f(v.median)} ${f(v.p90)} ${f(v.min)} ${f(v.max)}   ${how}`);
  }
  for (const nt of r.notes || []) lines.push('  ! ' + nt);
  return lines;
}
