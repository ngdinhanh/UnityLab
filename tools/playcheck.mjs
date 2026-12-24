// playcheck.mjs — kiểm Play nhanh (không domain reload, FastPlay.cs) có cho cùng kết quả với Play có domain reload trên project này không.
// Play có reload (fresh) rồi Play nhanh, mỗi lần chạy tới cùng một mốc THỜI GIAN GAME (không phải số frame: frame đầu sau reload chậm hơn
// vì JIT còn nguội, so theo frame thì lệch giả), rồi so: GameObject (đếm theo scene / cha / tên), lỗi Console, field static của code game
// (giá trị, null, số phần tử). Khác nhau ở đây = Play nhanh chưa tương đương với project này: dùng play {fresh: true} cho phần đó, hoặc báo lỗi.
// Field static đổi theo thời gian (bộ đếm frame, Time.time) tự bỏ khi lệch ở cả hai lần Play cùng kiểu (chạy fresh hai lần để lọc).
import { runCmd, evaluate, call, status } from './client.mjs';

const objectsCode = `string.Join("\\n", Resources.FindObjectsOfTypeAll<GameObject>().Where(g => g.scene.IsValid() && g.hideFlags == HideFlags.None)
  .Select(g => g.scene.name + "/" + (g.transform.parent == null ? "" : g.transform.parent.name + "/") + g.name))`;

const staticsCode = `
var asmNames = new HashSet<string>(UnityEditor.Compilation.CompilationPipeline.GetAssemblies(UnityEditor.Compilation.AssembliesType.PlayerWithoutTestAssemblies)
  .Where(a => !a.name.StartsWith("UnityLab") && !(a.sourceFiles.Length > 0 && a.sourceFiles.All(f => f.StartsWith("Packages/")))).Select(a => a.name));
var types = new HashSet<Type>();
foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Where(x => asmNames.Contains(x.GetName().Name)))
{
  Type[] ts; try { ts = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
  foreach (var t in ts) { if (!t.ContainsGenericParameters) types.Add(t); for (var b = t.BaseType; b != null; b = b.BaseType) if (b.IsGenericType && !b.ContainsGenericParameters) types.Add(b); }
}
var sb = new System.Text.StringBuilder();
foreach (var t in types)
  foreach (var f in t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
  {
    if (f.IsLiteral) continue;
    string v;
    try
    {
      var o = f.GetValue(null);
      if (o == null) v = "null";
      else if (o is UnityEngine.Object uo) v = uo == null ? "destroyed" : "object";
      else if (o is string || o.GetType().IsPrimitive || o.GetType().IsEnum) v = o.ToString().Replace("\\\\", "\\\\\\\\").Replace("\\r", "\\\\r").Replace("\\n", "\\\\n");
      else if (o is System.Collections.ICollection c) v = "count " + c.Count;
      else if (o is Delegate d) v = "delegate x" + d.GetInvocationList().Length;
      else v = "set";
    }
    catch (Exception e) { v = "error " + e.GetType().Name; }
    sb.Append(t.FullName).Append('.').Append(f.Name).Append('=').Append(v).Append('\\n');
  }
return sb.ToString();`;

const toMap = (text, kv) => {
  const m = new Map();
  for (const l of (text || '').split('\n').filter(Boolean)) {
    if (kv) { const i = l.indexOf('='); if (i < 0) continue; m.set(l.slice(0, i), l.slice(i + 1)); }
    else m.set(l, (m.get(l) || 0) + 1);
  }
  return m;
};

async function run(project, { fresh, scene, seconds }) {
  const mark = await call(project, 'logs', { body: { limit: 1 }, timeoutMs: 10000 }).catch(() => null);
  const t0 = Date.now();
  const p = await runCmd(project, 'play', { fresh, ...(scene ? { scene } : {}) });
  if (p.ok === false) throw new Error(`play${fresh ? ' fresh' : ''}: ${p.error}`);
  const playMs = Date.now() - t0;
  for (let i = 0; i < 2400; i++) {
    const s = await status(project, 5000);
    if (!s) break;
    if (typeof s.gameTime === 'number') {
      if (!s.isPlaying || s.gameTime >= seconds) break;
    } else {
      const t = await evaluate(project, 'Time.time');
      if (!t.ok || Number(t.result) >= seconds) break;
    }
    await new Promise((r) => setTimeout(r, 200));
  }
  const objs = await evaluate(project, objectsCode);
  const stat = await evaluate(project, staticsCode);
  const logs = await call(project, 'logs', { body: { since: mark?.next, types: 'error', limit: 200 }, timeoutMs: 30000 }).catch(() => ({ entries: [] }));
  await runCmd(project, 'stop');
  if (!objs.ok || !stat.ok) throw new Error('reading state failed: ' + (objs.error || stat.error || '') + ' ' + [...(objs.errors || []), ...(stat.errors || [])].join(' | '));
  return {
    fresh, playMs, objects: toMap(objs.result, false), statics: toMap(stat.result, true),
    errors: toMap((logs.entries || []).map((e) => e.message.split('\n')[0].replace(/\d+/g, '#')).join('\n'), false),
    reset: p.staticsReset, notReset: p.staticsNotReset,
  };
}

function diffCounts(a, b, label) {
  const out = [];
  for (const k of new Set([...a.keys(), ...b.keys()])) {
    const x = a.get(k) || 0, y = b.get(k) || 0;
    if (x !== y) out.push(`${label} ${k}: reload ${x}, fast ${y}`);
  }
  return out;
}

// -> { ok, seconds, freshMs, fastMs, objects: [...], errors: [...], statics: [...], notReset }
export async function playcheck(project, { scene, seconds = 15 } = {}) {
  if ((await status(project, 5000))?.isPlaying) await runCmd(project, 'stop');
  const a = await run(project, { fresh: true, scene, seconds });
  const a2 = await run(project, { fresh: true, scene, seconds }); // lần reload thứ hai: lọc field đổi theo thời gian / lần chạy
  const b = await run(project, { fresh: false, scene, seconds });
  const noisy = new Set([...a.statics.keys()].filter((k) => a.statics.get(k) !== a2.statics.get(k)));
  const statics = [];
  for (const [k, v] of a.statics) if (!noisy.has(k) && b.statics.get(k) !== v) statics.push(`${k}: reload ${v}, fast ${b.statics.get(k)}`);
  const noisyObjects = new Set(diffCounts(a.objects, a2.objects, '').map((s) => s.slice(1, s.indexOf(': reload'))));
  const objects = diffCounts(a.objects, b.objects, 'object').filter((s) => !noisyObjects.has(s.slice(7, s.indexOf(': reload'))));
  const errors = diffCounts(a.errors, b.errors, 'error');
  return {
    ok: !objects.length && !errors.length && !statics.length, seconds, freshMs: a.playMs, fastMs: b.playMs,
    objectCount: [...b.objects.values()].reduce((p, c) => p + c, 0), staticCount: a.statics.size, ignoredStatics: noisy.size,
    objects, errors, statics, reset: b.reset, notReset: b.notReset,
  };
}

export function playcheckSummary(r) {
  const lines = [`${r.ok ? 'fast Play matches Play with domain reload' : 'fast Play DIFFERS from Play with domain reload'} at ${r.seconds} s of game time · ` +
    `enter Play ${r.fastMs} ms fast vs ${r.freshMs} ms with reload · ${r.objectCount} objects · ${r.staticCount} static fields compared (${r.ignoredStatics} change between runs anyway)`];
  for (const l of [...r.objects, ...r.errors, ...r.statics].slice(0, 40)) lines.push('  ' + l);
  if (r.notReset?.length) lines.push('  statics fast Play keeps from the last Play: ' + r.notReset.join(' · '));
  if (!r.ok) lines.push('  -> use play {fresh: true} when this difference matters, or reset that state in [RuntimeInitializeOnLoadMethod(SubsystemRegistration)]');
  return lines;
}
