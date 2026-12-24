// So với Hot Reload for Unity (Singularity Group) trên CÙNG bộ sửa của survey (survey --plan-out): chạy lại từng bản sửa trên một bản chép
// của game có cài Hot Reload (vd. C:\Projects\SampleGame), đọc kết quả của Hot Reload trong log của nó
// (Library/com.singularitygroup.hotreload/logs/log<ngày>.txt: "Hot Reloading <hàm> in <file>", "[WRN] errors: ... requires recompiling",
// "Scripts have compile errors"), rồi gọi chốt của survey (cùng đoạn eval) để xem code Hot Reload báo đã vá có thật chạy đúng mã nguồn mới
// không. Giá trị đúng là giá trị sau biên dịch đủ (survey đã đo ở bản chép UnityLab, và chốt tính từ chính mã nguồn: biết trước).
// Bridge UnityLab trong bản chép này chỉ dùng cho eval / status: HotPatch tự nhường khi thấy gói Hot Reload (không vá gì).
// Sau mỗi bản sửa Hot Reload không vá được (hoặc trả về không vá được), Unity biên dịch đủ một lần để lần sau bắt đầu sạch như survey.
import fs from 'node:fs';
import path from 'node:path';
import { evaluate, status, sleep } from './client.mjs';
import { applyEdits, probeCode } from './survey.mjs';

function logFile(project) {
  const dir = path.join(project, 'Library', 'com.singularitygroup.hotreload', 'logs');
  if (!fs.existsSync(dir)) return null;
  const files = fs.readdirSync(dir).filter((f) => /^log\d+\.txt$/.test(f)).sort();
  return files.length ? path.join(dir, files[files.length - 1]) : null;
}

class LogTail {
  constructor(project) { this.project = project; this.mark(); }
  mark() { this.file = logFile(this.project); this.pos = this.file ? fs.statSync(this.file).size : 0; }
  read() {
    const f = logFile(this.project);
    if (!f) return '';
    if (f !== this.file) { this.file = f; this.pos = 0; } // sang ngày mới
    const size = fs.statSync(f).size;
    if (size <= this.pos) return '';
    const fd = fs.openSync(f, 'r');
    const buf = Buffer.alloc(size - this.pos);
    fs.readSync(fd, buf, 0, buf.length, this.pos);
    fs.closeSync(fd);
    this.pos = size;
    return buf.toString('utf8');
  }
}

// chờ kết quả của Hot Reload cho file vừa ghi -> { kind: 'hot'|'full'|'bad'|'none', reason, ms }
async function hrResult(tail, file, { timeoutMs = 90000 } = {}) {
  const base = path.basename(file);
  const t0 = Date.now();
  let text = '';
  while (Date.now() - t0 < timeoutMs) {
    await sleep(150);
    text += tail.read();
    const err = /\[WRN\] errors: ([\s\S]*?)(?=\n\d{4}-\d\d-\d\d |\s*$)/.exec(text);
    if (err) return { kind: 'full', reason: err[1].replace(/\s+/g, ' ').trim().slice(0, 300), ms: Date.now() - t0 };
    if (/Scripts have compile errors|Error in Step/.test(text)) return { kind: 'bad', reason: (/(Scripts have compile errors|Error in Step)[^\n]*/.exec(text) || [''])[0].slice(0, 300), ms: Date.now() - t0 };
    const cant = /Some of the recent file changes could not be applied:([\s\S]*?)(?=\n\d{4}-\d\d-\d\d |\s*$)/.exec(text);
    if (cant && new RegExp(base.replace(/\./g, '\\.')).test(cant[1])) return { kind: 'full', reason: cant[1].replace(/\s+/g, ' ').trim().slice(0, 300), ms: Date.now() - t0 };
    const hot = new RegExp(`Hot Reloading (.*) in ${base.replace(/\./g, '\\.')}`).exec(text);
    if (hot) return { kind: 'hot', reason: hot[1], ms: Date.now() - t0 };
  }
  return { kind: 'none', reason: 'no Hot Reload result in the log after ' + Math.round(timeoutMs / 1000) + ' s', ms: Date.now() - t0, log: text.slice(-600) };
}

async function ev(project, code) {
  try {
    const r = await evaluate(project, code);
    return r.ok ? String(r.result) : 'EVAL ERROR: ' + (r.error || (r.errors || []).join(' | ')).slice(0, 300);
  } catch (e) { return 'EVAL ERROR: ' + e.message; }
}

// biên dịch đủ (Hot Reload tắt Auto Refresh của Unity khi server chạy): Refresh + yêu cầu biên dịch, chờ domain mới
async function fullCompile(project) {
  const s0 = await status(project, 10000);
  await ev(project, 'UnityEditor.AssetDatabase.Refresh(); UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(); return "ok";');
  const t0 = Date.now();
  while (Date.now() - t0 < 300000) {
    await sleep(500);
    const s = await status(project, 5000);
    if (s && !s.isCompiling && !s.isUpdating && (s.domain !== s0?.domain || s.processId !== s0?.processId)) return true;
  }
  return false;
}

export async function hrServer(project) {
  const healthy = 'var t = Type.GetType("SingularityGroup.HotReload.Editor.ServerHealthCheck, SingularityGroup.HotReload.Editor"); ' +
    'var i = t?.GetProperty("I", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(null); ' +
    'return i == null ? "no-hr" : i.GetType().GetProperty("IsServerHealthy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(i).ToString();';
  let h = await ev(project, healthy);
  if (h === 'True') return h;
  await ev(project, 'SingularityGroup.HotReload.Editor.Cli.HotReloadCli.StartAsync(); return "started";');
  const t0 = Date.now();
  while (Date.now() - t0 < 180000 && h !== 'True') { await sleep(2000); h = await ev(project, healthy); }
  return h;
}

// plan: mảng của survey --plan-out; ref: kết quả survey (--json) của UnityLab trên cùng plan để in bảng so
export async function hrCompare(project, plan, { log = () => {}, ref = null } = {}) {
  const t0 = Date.now();
  const server = await hrServer(project);
  if (server !== 'True') throw new Error('the Hot Reload server is not running in ' + project + ': ' + server);
  const tail = new LogTail(project);
  const results = [];
  for (const c of plan) {
    const file = path.join(project, c.file);
    const orig = fs.readFileSync(file, 'utf8');
    const p = c.edit;
    const res = { id: c.id, file: c.file, line: c.line, name: c.name, edit: p.kind };
    let r = { kind: 'bad' };
    let restored = false;
    try {
      tail.mark();
      fs.writeFileSync(file, applyEdits(orig, p.edits));
      r = await hrResult(tail, file);
      Object.assign(res, { kind: r.kind, reason: r.reason, ms: r.ms });
      if (r.kind === 'hot' && p.invoke && p.kind !== 'sig') {
        await sleep(300); // Unity nhận bản vá qua long-poll ở nhịp kế tiếp
        res.probe = await ev(project, probeCode(p.invoke, c.id));
        res.expect = `unitylab-survey:${c.id}:${p.expect}`;
        res.same = res.probe === res.expect;
      }
      tail.mark();
      fs.writeFileSync(file, orig);
      restored = true;
      const back = await hrResult(tail, file, { timeoutMs: 30000 });
      if (r.kind !== 'hot' || back.kind !== 'hot') res.recompiled = await fullCompile(project);
    } finally {
      // lỗi giữa chừng (eval, đọc log...): không để file của bản chép ở bản đã sửa
      if (!restored) { try { fs.writeFileSync(file, orig); } catch { /* */ } }
    }
    results.push(res);
    const u = ref?.results?.find((x) => x.id === c.id);
    log(`  ${res.kind === 'hot' ? '◆' : res.kind === 'bad' ? '-' : '·'} ${c.file}:${c.line} ${c.name} (${p.kind})  HR ${res.kind}${res.ms ? ' ' + res.ms + ' ms' : ''}` +
      `${res.same === false ? `  [HR WRONG: ${res.probe}]` : res.same ? '  [ok]' : ''}${u ? '  UnityLab ' + u.kind : ''}${res.reason && res.kind !== 'hot' ? '  ' + res.reason.slice(0, 160) : ''}`);
  }
  return { results, ms: Date.now() - t0 };
}

export function hrSummary(r, ref) {
  const ok = r.results.filter((x) => x.kind !== 'bad');
  const n = (k) => ok.filter((x) => x.kind === k).length;
  const wrong = ok.filter((x) => x.same === false);
  const lines = [`Hot Reload: ${ok.length} edits · hot ${n('hot')} (${ok.length ? Math.round(1000 * n('hot') / ok.length) / 10 : 0}%) · needs recompile ${n('full')} · no result ${n('none')} · ` +
    `${ok.filter((x) => x.same !== undefined).length} hot patches probed, ${wrong.length} ran code different from a full compile`];
  for (const x of wrong) lines.push(`  WRONG ${x.file}:${x.line} ${x.name} (${x.edit}): ${x.probe} (want ${x.expect})`);
  if (ref) {
    const both = ok.map((x) => ({ hr: x, ul: ref.results.find((y) => y.id === x.id) })).filter((b) => b.ul && b.ul.kind !== 'bad');
    const ulHot = both.filter((b) => b.ul.kind === 'hot').length, hrHot = both.filter((b) => b.hr.kind === 'hot' && b.hr.same !== false).length;
    lines.push(`same ${both.length} edits: UnityLab hot ${ulHot} · Hot Reload hot and correct ${hrHot}`);
    for (const b of both.filter((b) => b.ul.kind !== 'hot')) lines.push(`  UnityLab ${b.ul.kind}, Hot Reload ${b.hr.kind}${b.hr.same === false ? ' (WRONG)' : ''}: ${b.hr.file}:${b.hr.line} ${b.hr.name} (${b.hr.edit}) — ${(b.ul.reason || '').slice(0, 160)}`);
    for (const b of both.filter((b) => b.ul.kind === 'hot' && b.hr.kind !== 'hot')) lines.push(`  only UnityLab hot: ${b.hr.file}:${b.hr.line} ${b.hr.name} (${b.hr.edit}) — HR: ${(b.hr.reason || '').slice(0, 160)}`);
  }
  return lines;
}
