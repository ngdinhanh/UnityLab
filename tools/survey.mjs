// Khảo sát vá nóng trên code thật của một game: chọn ngẫu nhiên N hàm (thân là khối { }), mỗi hàm sửa theo một kiểu thường gặp (xoay vòng):
//   stmt   chèn câu lệnh             const  chèn câu lệnh + đổi một hằng số nguyên trong thân
//   lambda lambda bắt biến cục bộ     field  thêm field vào kiểu chứa hàm (static / instance) rồi dùng
//   method thêm hàm mới vào kiểu rồi gọi   sig    thêm tham số tùy chọn vào chữ ký rồi dùng
// compile (vá nóng như agent), ghi vá nóng / áp một phần / biên dịch đủ + lý do + thời gian.
//
// Thử vi sai trên chính hàm thật: câu lệnh chèn vào đầu thân là một "chốt"
//   if (AppDomain.CurrentDomain.GetData("unitylab.survey") as string == "<id>") throw new OperationCanceledException("unitylab-survey:<id>:" + (<biểu thức>));
// <biểu thức> dùng đúng phần vừa sửa (lambda, field mới, hàm mới, tham số mới). Survey gọi hàm qua reflection (object chưa khởi tạo, đối số
// mặc định) khi đã đặt "unitylab.survey" = <id>: chốt ném ngay, thân thật của game không chạy; game gọi hàm đó thì chốt không kích hoạt.
// Vá nóng xong gọi một lần (A), biên dịch đủ cùng mã nguồn rồi gọi lại (B): A khác B là lỗi. Không gọi được an toàn (constructor, hàm
// generic / của kiểu generic / abstract, hàm cục bộ, async void, đổi chữ ký khi đang vá...) thì chỉ đo tỉ lệ, ghi lý do.
//
// Bộ sửa (file, vị trí, văn bản trước / sau) ghi ra được (planOut) để chạy lại y hệt ở nơi khác (bản chép có Hot Reload để so).
// Only run on a disposable test copy of a project, never on a production working copy.
import fs from 'node:fs';
import path from 'node:path';
import { compile, compileSummary, evaluate } from './client.mjs';

const SKIP_WORDS = new Set(['if', 'for', 'foreach', 'while', 'switch', 'using', 'lock', 'catch', 'fixed', 'new', 'typeof', 'nameof', 'sizeof', 'default',
  'checked', 'unchecked', 'return', 'when', 'is', 'as', 'await', 'throw', 'stackalloc', 'base', 'this', 'record']);
export const KINDS = ['stmt', 'const', 'lambda', 'field', 'method', 'sig'];

function walk(dir, out) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) { if (!/^(\.|~)|^(Plugins|ThirdParty|Editor Default Resources)$/i.test(e.name)) walk(p, out); }
    else if (e.name.endsWith('.cs')) out.push(p);
  }
  return out;
}

// ---------- đọc C# đủ để biết đâu là code (không phải chuỗi / chú thích), cặp ngoặc { }, kiểu và namespace bao quanh ----------

// -> Uint8Array: 1 = ký tự code, 0 = trong chuỗi / ký tự / chú thích / dòng chỉ thị tiền xử lý
export function codeMask(text) {
  const n = text.length, mask = new Uint8Array(n).fill(1);
  let i = 0;
  const off = (a, b) => mask.fill(0, a, Math.min(b, n));
  // chuỗi bắt đầu ở i (đã biết là chuỗi): trả vị trí sau dấu đóng
  function str(i) {
    let j = i, interp = false, verb = false;
    while (text[j] === '$' || text[j] === '@') { if (text[j] === '$') interp = true; else verb = true; j++; }
    j++; // dấu "
    while (j < n) {
      const c = text[j];
      if (!verb && c === '\\') { j += 2; continue; }
      if (c === '"') { if (verb && text[j + 1] === '"') { j += 2; continue; } return j + 1; }
      if (!verb && c === '\n') return j; // chuỗi hỏng: dừng ở cuối dòng
      if (interp && c === '{') {
        if (text[j + 1] === '{') { j += 2; continue; }
        // lỗ nội suy: code tới dấu } cân bằng (có thể chứa chuỗi lồng)
        let depth = 1; j++;
        while (j < n && depth > 0) {
          const d = text[j];
          if (d === '"' || ((d === '$' || d === '@') && /^[$@]{1,2}"/.test(text.slice(j, j + 3)))) { j = str(j); continue; }
          if (d === '\'') { j = chr(j); continue; }
          if (d === '{') depth++; else if (d === '}') depth--;
          j++;
        }
        continue;
      }
      if (interp && c === '}' && text[j + 1] === '}') { j += 2; continue; }
      j++;
    }
    return j;
  }
  function chr(i) {
    let j = i + 1;
    while (j < n && text[j] !== '\'' && text[j] !== '\n') j += text[j] === '\\' ? 2 : 1;
    return j + 1;
  }
  let lineStart = true;
  while (i < n) {
    const c = text[i];
    if (c === '\n') { lineStart = true; i++; continue; }
    if (lineStart && (c === ' ' || c === '\t' || c === '\r')) { i++; continue; }
    if (lineStart && c === '#') { const e = text.indexOf('\n', i); off(i, e < 0 ? n : e); i = e < 0 ? n : e; continue; }
    lineStart = false;
    if (c === '/' && text[i + 1] === '/') { const e = text.indexOf('\n', i); off(i, e < 0 ? n : e); i = e < 0 ? n : e; continue; }
    if (c === '/' && text[i + 1] === '*') { const e = text.indexOf('*/', i + 2); const end = e < 0 ? n : e + 2; off(i, end); i = end; continue; }
    if (c === '"' || ((c === '$' || c === '@') && /^[$@]{1,2}"/.test(text.slice(i, i + 3)))) { const e = str(i); off(i, e); i = e; continue; }
    if (c === '\'') { const e = chr(i); off(i, e); i = e; continue; }
    i++;
  }
  return mask;
}

// cặp ngoặc { } (chỉ ngoặc là code): -> { open: Map(vị trí "{" -> vị trí "}"), parent: Map(vị trí "{" -> vị trí "{" bao ngoài | -1) }
export function braces(text, mask) {
  const open = new Map(), parent = new Map(), stack = [];
  for (let i = 0; i < text.length; i++) {
    if (!mask[i]) continue;
    if (text[i] === '{') { parent.set(i, stack.length ? stack[stack.length - 1] : -1); stack.push(i); }
    else if (text[i] === '}' && stack.length) open.set(stack.pop(), i);
  }
  return { open, parent };
}

// phần đầu của khối mở ở "{" vị trí b: từ ; { } (là code) gần nhất phía trước tới b, đã bỏ chú thích / thuộc tính [..] ở đầu
function header(text, mask, b) {
  let i = b - 1;
  while (i >= 0 && !(mask[i] && (text[i] === ';' || text[i] === '{' || text[i] === '}'))) i--;
  let h = '';
  for (let j = i + 1; j < b; j++) h += mask[j] ? text[j] : ' ';
  return h.replace(/\s+/g, ' ').trim();
}

const TYPE_RE = /\b(class|struct|interface|record(?:\s+(?:class|struct))?)\s+([A-Za-z_]\w*)\s*(<[^{]*?>)?(?=[\s:({]|where|$)/;

// kiểu / namespace bao quanh khối mở ở b -> { types: [{ name, kind, generic, header, at }] (ngoài -> trong), ns, direct: khối cha là thân kiểu }
export function scope(text, mask, br, b) {
  const types = [];
  let ns = [];
  let p = br.parent.get(b), first = true, direct = false;
  while (p !== undefined && p >= 0) {
    const h = header(text, mask, p);
    const t = TYPE_RE.exec(h);
    const n = /\bnamespace\s+([\w.]+)\s*$/.exec(h);
    if (first) direct = !!t && !/\binterface\b/.test(t[1]);
    first = false;
    if (n) ns.unshift(n[1]);
    else if (t) types.unshift({ name: t[2], kind: t[1], generic: !!t[3], header: h, at: p });
    else if (types.length === 0 && !n) { /* khối lệnh / hàm bao ngoài: hàm cục bộ */ }
    p = br.parent.get(p);
  }
  // namespace khai báo kiểu file (namespace A.B;) ở cấp ngoài cùng
  const fileNs = /^\s*namespace\s+([\w.]+)\s*;/m.exec(text.replace(/\/\/[^\n]*/g, ''));
  if (fileNs && ns.length === 0) ns = [fileNs[1]];
  return { types, ns: ns.join('.'), direct };
}

// tách danh sách tham số ở cấp ngoài cùng (bỏ qua , trong < > ( ) [ ])
export function splitParams(s) {
  const out = [];
  let depth = 0, cur = '';
  for (const c of s) {
    if ('<([{'.includes(c)) depth++;
    else if ('>)]}'.includes(c)) depth--;
    if (c === ',' && depth === 0) { out.push(cur.trim()); cur = ''; continue; }
    cur += c;
  }
  if (cur.trim()) out.push(cur.trim());
  return out;
}

// vị trí chèn được trong một file: ngay sau "{" mở thân hàm / constructor / hàm cục bộ (không phải switch, object initializer)
export function candidates(text) {
  const out = [];
  const re = /\b([A-Za-z_]\w*)\s*(<[^<>;{}()]*>)?\s*\(([^()]|\([^()]*\))*\)\s*(:\s*(base|this)\s*\(([^()]|\([^()]*\))*\))?\s*(where\s[^{;]+)?\{/g;
  let m;
  while ((m = re.exec(text))) {
    if (SKIP_WORDS.has(m[1])) continue;
    const lineStart = text.lastIndexOf('\n', m.index) + 1;
    const before = text.slice(lineStart, m.index);
    if (/\bnew\b|=\s*$|\/\/|"|\[\s*$/.test(before) || /^\s*\*/.test(before)) continue;
    // khối /* */ chưa đóng phía trước
    const open = text.lastIndexOf('/*', m.index), close = text.lastIndexOf('*/', m.index);
    if (open > close) continue;
    const at = m.index + m[0].length;
    const p0 = m.index + m[0].indexOf('(', m[1].length + (m[2] ? m[2].length : 0));
    let depth = 0, p1 = p0;
    for (; p1 < text.length; p1++) { if (text[p1] === '(') depth++; else if (text[p1] === ')' && --depth === 0) break; }
    out.push({ at, line: text.slice(0, at).split('\n').length, name: m[1], generic: !!m[2], start: m.index, paramsAt: p0 + 1, paramsEnd: p1,
      params: text.slice(p0 + 1, p1), ctorInit: !!m[4] });
  }
  return out;
}

function rng(seed) {
  let s = seed >>> 0 || 1;
  return () => { s ^= s << 13; s ^= s >>> 17; s ^= s << 5; return (s >>> 0) / 4294967296; };
}

// ---------- dựng bản sửa cho một hàm ----------

// -> { edits: [{ at, del, ins }] (vị trí trong văn bản gốc), kind, expect, invoke: { type, method, params } | null, noInvoke: lý do }
export function planEdit(text, c, kind, id) {
  const mask = codeMask(text);
  if (!mask[c.at - 1]) return null; // dấu { nằm trong chuỗi / chú thích
  const br = braces(text, mask);
  const bodyEnd = br.open.get(c.at - 1);
  if (bodyEnd === undefined) return null;
  const sc = scope(text, mask, br, c.at - 1);
  const type = sc.types[sc.types.length - 1];
  const head = header(text, mask, c.at - 1);
  const ni = head.search(new RegExp('\\b' + c.name + '\\s*[<(]'));
  const mods = ni >= 0 ? head.slice(0, ni) : '';
  const isStatic = /\bstatic\b/.test(mods);
  const isCtor = !!type && c.name === type.name; // C# không cho thành viên trùng tên kiểu chứa nó: trùng tên là constructor
  const params = splitParams(c.params);
  const k = 100 + (id * 7) % 900;
  const edits = [];
  let expr, expect, pre = '';
  if ((kind === 'field' || kind === 'method') && (!type || !sc.direct)) kind = 'stmt'; // không có kiểu bao trực tiếp (hàm cục bộ...)
  if (kind === 'sig' && (!sc.direct || params.some((p) => /^\s*params\b|^\s*this\b|__arglist/.test(p)) || /\boverride\b/.test(mods) || isCtor && params.length === 0 && type?.kind.includes('struct'))) kind = 'stmt';
  switch (kind) {
    case 'stmt': expr = `"s" + ${k}`; expect = `s${k}`; break;
    case 'const': {
      // đổi hằng số nguyên đầu tiên trong thân (code, không phải nhãn case / chỉ số thuộc tính)
      let found = null;
      const body = text.slice(c.at, bodyEnd);
      const re = /(?<![\w.])(\d+)(?![\w.])/g;
      let m;
      while ((m = re.exec(body))) {
        const pos = c.at + m.index;
        if (!mask[pos]) continue;
        const left = text.slice(Math.max(c.at, pos - 12), pos);
        if (/\bcase\s+$|-\s*$|\[\s*$/.test(left)) continue;
        if (m[1].length > 6) continue;
        found = { at: pos, del: m[1].length, ins: String(Number(m[1]) + 1) };
        break;
      }
      if (found) edits.push(found); else kind = 'stmt';
      expr = `"c" + ${k}`; expect = `c${k}`;
      break;
    }
    case 'lambda': pre = `int __ulC${id} = ${k}; System.Func<int> __ulF${id} = () => __ulC${id} * 2; `; expr = `__ulF${id}()`; expect = String(k * 2); break;
    case 'field': {
      const inst = !isStatic && !isCtor && type.kind === 'class';
      edits.push({ at: type.at + 1, del: 0, ins: ` ${inst ? '' : 'static '}int __ulField${id};` });
      expr = `++__ulField${id}`; expect = '1';
      break;
    }
    case 'method':
      edits.push({ at: type.at + 1, del: 0, ins: ` static int __UlNew${id}(int x) { return x * 3 + ${k}; }` });
      expr = `__UlNew${id}(2)`; expect = String(6 + k);
      break;
    case 'sig':
      edits.push({ at: c.paramsEnd, del: 0, ins: `${params.length ? ', ' : ''}int __ulP${id} = ${k}` });
      expr = `__ulP${id}`; expect = String(k);
      break;
  }
  edits.push({ at: c.at, del: 0, ins: ` ${pre}if (System.AppDomain.CurrentDomain.GetData("unitylab.survey") as string == "${id}") throw new System.OperationCanceledException("unitylab-survey:${id}:" + (${expr})); ` });
  // gọi được an toàn không
  let noInvoke = null;
  if (!type) noInvoke = 'not in a type';
  else if (!sc.direct) noInvoke = 'local function / nested block';
  else if (isCtor && isStatic) noInvoke = 'static constructor';
  else if (isCtor || c.ctorInit) noInvoke = 'constructor (base constructor / field initializers would run)';
  else if (c.generic || sc.types.some((t) => t.generic)) noInvoke = 'generic';
  else if (!isStatic && /\babstract\b/.test(type.header) || type.kind.includes('interface')) noInvoke = 'abstract type';
  else if (/\basync\b/.test(mods) && /\bvoid\b/.test(mods)) noInvoke = 'async void';
  else if (/\basync\b/.test(mods) && !/\b(Task|ValueTask)\b/.test(mods)) noInvoke = 'async with a custom task type';
  else if (params.some((p) => /\*|\bSpan</.test(p) || /^\s*(ref\s+)?ReadOnlySpan</.test(p) || /__arglist/.test(p))) noInvoke = 'pointer / span parameter';
  else if (/\bextern\b/.test(mods)) noInvoke = 'extern';
  const fullType = (sc.ns ? sc.ns + '.' : '') + sc.types.map((t) => t.name).join('+');
  return {
    kind, expect, edits: edits.sort((a, b) => a.at - b.at),
    invoke: noInvoke ? null : { type: fullType, method: c.name, params: params.length + (kind === 'sig' ? 1 : 0), paramsBefore: params.length,
      paramTypes: [...params.map(paramTypeName), ...(kind === 'sig' ? ['Int32'] : [])] },
    noInvoke,
  };
}

// tên kiểu của một tham số theo cách reflection đặt tên (Type.Name, bỏ ref): "int x = 1" -> "Int32", "List<int> a" -> "List`1", "int[] a" -> "Int32[]"
const ALIAS = { int: 'Int32', uint: 'UInt32', long: 'Int64', ulong: 'UInt64', short: 'Int16', ushort: 'UInt16', byte: 'Byte', sbyte: 'SByte', float: 'Single',
  double: 'Double', decimal: 'Decimal', bool: 'Boolean', char: 'Char', string: 'String', object: 'Object' };
export function paramTypeName(p) {
  let t = p.replace(/\[[^\]]*\]\s*(?=\S+\s+\w)/g, ' ').replace(/=[\s\S]*$/, '').trim();
  t = t.replace(/^((ref|out|in|params|this|scoped|readonly)\s+)+/, '');
  const m = /^([\s\S]*?)\s*\b[A-Za-z_@]\w*\s*$/.exec(t);
  if (!m || !m[1]) return null;
  let type = m[1].replace(/\s+/g, '');
  let suffix = '';
  while (/\[,*\]$/.test(type)) { suffix = type.match(/\[,*\]$/)[0] + suffix; type = type.replace(/\[,*\]$/, ''); }
  if (type.endsWith('?')) return 'Nullable`1' + suffix;
  if (type.startsWith('(')) return null; // tuple
  const g = /^([\w.:]+)<([\s\S]*)>$/.exec(type);
  if (g) return g[1].split(/[.:]/).pop() + '`' + splitParams(g[2]).length + suffix;
  const base = type.split(/[.:]/).pop();
  return (ALIAS[base] || base) + suffix;
}

export function applyEdits(text, edits) {
  let out = text;
  for (const e of [...edits].sort((a, b) => b.at - a.at)) out = out.slice(0, e.at) + e.ins + out.slice(e.at + e.del);
  return out;
}

// đoạn eval gọi hàm qua reflection với chốt đã đặt -> "unitylab-survey:<id>:<giá trị>" | NOTYPE / NOMETHOD / NOHIT / EXC ...
export function probeCode(inv, id) {
  const q = (s) => JSON.stringify(s);
  return `var flags = System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
var ts = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).Select(a => { try { return a.GetType(${q(inv.type)}); } catch { return null; } }).Where(x => x != null).ToList();
if (ts.Count != 1) return "NOTYPE " + ts.Count;
var ms = ts[0].GetMethods(flags).Where(m => m.Name == ${q(inv.method)} && m.GetParameters().Length == ${inv.params} && !m.IsGenericMethodDefinition && !m.IsAbstract).ToList();
// overload cùng số tham số: lọc theo tên kiểu từng tham số (Type.Name như mã nguồn viết; "?" = không đọc được)
if (ms.Count > 1) { var want = new string[] { ${(inv.paramTypes || []).map((t) => q(t ?? '?')).join(', ')} }; ms = ms.Where(m => m.GetParameters().Select((p, i) => i >= want.Length || want[i] == "?" || (p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType).Name == want[i]).All(x => x)).ToList(); }
if (ms.Count != 1) return "NOMETHOD " + ms.Count;
var mi = ms[0];
if (!mi.IsStatic && (ts[0].IsAbstract || ts[0].IsInterface)) return "NOINST";
object self = mi.IsStatic ? null : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(ts[0]);
var args = mi.GetParameters().Select(p => {
  var pt = p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType;
  if (p.HasDefaultValue && !(p.DefaultValue is DBNull) && p.DefaultValue != System.Reflection.Missing.Value) return p.DefaultValue;
  return pt.IsValueType ? Activator.CreateInstance(pt) : null;
}).ToArray();
AppDomain.CurrentDomain.SetData("unitylab.survey", ${q(String(id))});
try {
  object r = mi.Invoke(self, args);
  if (r is System.Collections.IEnumerator en) en.MoveNext();
  else if (r is System.Collections.IEnumerable ea && !(r is string)) ea.GetEnumerator().MoveNext();
  else if (r is System.Threading.Tasks.Task task && task.Exception != null) throw task.Exception;
  return "NOHIT";
} catch (Exception ex) {
  while ((ex is System.Reflection.TargetInvocationException || ex is AggregateException) && ex.InnerException != null) ex = ex.InnerException;
  return ex is OperationCanceledException && ex.Message.StartsWith("unitylab-survey:") ? ex.Message : "EXC " + ex.GetType().Name + ": " + ex.Message;
} finally { AppDomain.CurrentDomain.SetData("unitylab.survey", null); }`;
}

async function probe(project, inv, id) {
  try {
    const r = await evaluate(project, probeCode(inv, id));
    if (!r.ok) return 'EVAL ERROR: ' + (r.error || (r.errors || []).join(' | ')).slice(0, 300);
    return String(r.result);
  } catch (e) { return 'EVAL ERROR: ' + e.message; }
}

// -> { results: [{ file, line, name, edit, kind: 'hot'|'partial'|'full'|'error'|'bad', reason, ms, diff: {hot, full, same} }], ms }
// plan: bộ sửa có sẵn (đọc từ planIn) thay vì chọn ngẫu nhiên; diff: thử vi sai (mặc định bật)
export async function survey(project, { n = 100, seed = 1, dirs = ['Assets'], log = () => {}, exclude = /[\\/](Tests?|UnityLab)[\\/]/i,
  diff = true, plan = null, onPlan = null } = {}) {
  const t0 = Date.now();
  let queue;
  let total = 0;
  if (plan) queue = plan.map((p) => ({ ...p, file: path.join(project, p.file) }));
  else {
    const files = dirs.flatMap((d) => fs.existsSync(path.join(project, d)) ? walk(path.join(project, d), []) : []).filter((f) => !exclude.test(f));
    const all = [];
    for (const f of files) {
      let text;
      try { text = fs.readFileSync(f, 'utf8'); } catch { continue; }
      for (const c of candidates(text)) all.push({ file: f, ...c });
    }
    total = all.length;
    const rand = rng(seed);
    const order = [];
    const used = new Set();
    while (used.size < all.length) {
      const i = Math.floor(rand() * all.length);
      if (used.has(i)) continue;
      used.add(i);
      order.push(all[i]);
    }
    queue = order;
  }
  const results = [];
  const done = [];
  const first = await compile(project, { hot: false, wait: true });
  if (!first.ok) throw new Error('the project does not compile before the survey: ' + compileSummary(first).join(' | '));
  let id = 0, valid = 0;
  for (const c of queue) {
    if (!plan && valid >= n) break;
    const rel = path.relative(project, c.file).replace(/\\/g, '/');
    const orig = fs.readFileSync(c.file, 'utf8');
    let p;
    if (plan) {
      if (orig !== undefined && c.sha && sha(orig) !== c.sha) { log(`  ! ${rel}: file differs from the plan, skipped`); continue; }
      p = c.edit;
      id = c.id;
    } else {
      id++;
      p = planEdit(orig, c, KINDS[id % KINDS.length], id);
      if (!p) continue;
    }
    const res = { id, file: rel, line: c.line, name: c.name, edit: p.kind };
    const t1 = Date.now();
    let fullDone = false;
    try {
      fs.writeFileSync(c.file, applyEdits(orig, p.edits));
      const r = await compile(project, {});
      res.ms = r.ms ?? Date.now() - t1;
      if (r.ok && r.hot) res.kind = 'hot';
      else if (r.partial) { res.kind = 'partial'; res.reason = (r.partial.deferred || []).map((d) => d.what + ': ' + d.reason).join(' | '); }
      else if (r.ok) { res.kind = 'full'; res.reason = r.hotNote || ''; }
      else { res.kind = /error CS/.test(compileSummary(r).join(' ')) ? 'bad' : 'error'; res.reason = compileSummary(r).join(' | ').slice(0, 400); }
      res.hotMs = r.hotMs ?? r.timings?.total;
      if (diff && res.kind !== 'bad' && res.kind !== 'error') {
        if (!p.invoke) res.diff = { skipped: p.noInvoke };
        else {
          const d = res.diff = {};
          // đổi chữ ký mà đang vá: hàm có chữ ký mới chỉ nằm trong bản vá, reflection trên kiểu gốc không thấy -> chỉ đo sau biên dịch đủ
          if (res.kind === 'hot' && p.kind !== 'sig') d.hot = await probe(project, p.invoke, id);
          // biên dịch đủ thật (kể cả khi lần trên đã chạy nền): chờ xong, lỗi thì không gọi (code cũ không có chốt sẽ chạy thân thật)
          const f = await compile(project, { hot: false, wait: true });
          fullDone = true;
          if (!f.ok) d.fullError = compileSummary(f).join(' | ').slice(0, 300);
          else d.full = await probe(project, p.invoke, id);
          const want = `unitylab-survey:${id}:${p.expect}`;
          d.expect = want;
          if (d.hot !== undefined) d.same = d.hot === d.full;
          d.harness = d.full === want; // false: chốt không tới được (bài thử không gọi đúng hàm) -> không tính là sai khác của vá nóng
        }
      }
    } catch (e) {
      res.kind = 'error'; res.reason = e.message;
    } finally {
      fs.writeFileSync(c.file, orig);
      // đã biên dịch đủ bản sửa: trả về cũng biên dịch đủ (mốc sạch cho hàm sau); chưa thì vá nóng về như agent
      const back = await compile(project, { hot: !fullDone && (res.kind === 'hot' || res.kind === 'bad'), wait: true }).catch((e) => ({ ok: false, error: e.message }));
      if (!back.ok) { const b2 = await compile(project, { hot: false, wait: true }).catch(() => null); if (!b2?.ok) res.revertFailed = true; }
    }
    results.push(res);
    if (res.kind !== 'bad') valid++;
    if (!plan) done.push({ id, file: rel, line: c.line, name: c.name, sha: sha(orig), edit: p });
    const dd = res.diff;
    const dtxt = !dd ? '' : dd.skipped ? `  [diff skipped: ${dd.skipped}]` : dd.same === false ? `  [DIFF hot=${dd.hot} full=${dd.full}]` :
      dd.harness === false ? `  [probe: ${dd.full}]` : dd.same ? '  [diff ok]' : '  [full ok]';
    log(`  ${res.kind === 'hot' ? '◆' : res.kind === 'partial' ? '◇' : res.kind === 'bad' ? '-' : '·'} ${rel}:${c.line} ${c.name} (${p.kind})  ${res.kind}${res.ms ? ' ' + res.ms + ' ms' : ''}${dtxt}${res.reason ? '  ' + res.reason.slice(0, 200) : ''}`);
    if (onPlan && !plan) onPlan(done);
    if (res.revertFailed) throw new Error(`could not get back to a compiling project after ${rel}:${c.line}`);
  }
  return { results, candidates: total || queue.length, ms: Date.now() - t0, plan: plan ? null : done };
}

function sha(s) {
  let h = 2166136261 >>> 0;
  for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
  return h.toString(16);
}

export function surveySummary(r) {
  const ok = r.results.filter((x) => x.kind !== 'bad');
  const count = (k) => ok.filter((x) => x.kind === k).length;
  const pct = (k) => ok.length ? Math.round((1000 * count(k)) / ok.length) / 10 : 0;
  const hotMs = ok.filter((x) => x.kind === 'hot').map((x) => x.ms).sort((a, b) => a - b);
  const med = hotMs.length ? hotMs[Math.floor(hotMs.length / 2)] : null;
  const lines = [`${ok.length} methods (of ${r.candidates} candidates; ${r.results.length - ok.length} edits did not compile and were skipped): ` +
    `hot ${count('hot')} (${pct('hot')}%) · partial ${count('partial')} · full compile ${count('full')} · errors ${count('error')} · median hot compile ${med} ms · ${Math.round(r.ms / 1000)} s`];
  const byKind = {};
  for (const x of ok) { const b = byKind[x.edit] ??= { n: 0, hot: 0 }; b.n++; if (x.kind === 'hot') b.hot++; }
  lines.push('  by edit: ' + Object.entries(byKind).map(([k, v]) => `${k} ${v.hot}/${v.n}`).join(' · '));
  const withDiff = ok.filter((x) => x.diff && !x.diff.skipped);
  const compared = withDiff.filter((x) => x.diff.same !== undefined);
  const differ = compared.filter((x) => !x.diff.same);
  const harness = withDiff.filter((x) => x.diff.harness === false);
  lines.push(`  differential: ${compared.length} hot patches compared with a full compile, ${differ.length} differ · ${withDiff.length - compared.length} checked after the full compile only · ` +
    `${ok.length - withDiff.length} not callable by the probe · ${harness.length} probe did not reach the method`);
  for (const x of differ) lines.push(`  DIFFERS ${x.file}:${x.line} ${x.name} (${x.edit}): hot=${x.diff.hot} full=${x.diff.full}`);
  const reasons = {};
  for (const x of ok.filter((x) => x.kind !== 'hot')) {
    const shape = (x.reason || '?').replace(/\S+\.cs\(\d+\)/g, '<file>').replace(/[A-Z]\w+(\.\w+)+(::\S+)?/g, '<name>').slice(0, 160);
    (reasons[shape] ??= []).push(`${x.file}:${x.line}`);
  }
  for (const [k, v] of Object.entries(reasons).sort((a, b) => b[1].length - a[1].length)) lines.push(`  ${v.length} × ${k}   e.g. ${v[0]}`);
  return lines;
}
