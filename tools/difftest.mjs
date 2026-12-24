// Thử vi sai cho vá nóng: mỗi ca là một đoạn code nhỏ (namespace riêng trong Assets/__DiffTest) + sửa đổi + đoạn đo (eval).
//   A: biên dịch đủ bản đầu -> chạy setup (đăng ký delegate, tạo object...) -> sửa -> compile (vá nóng) -> đo
//   B: biên dịch đủ bản sửa (mọi ca một lần) -> chạy setup lại -> đo
// A phải đúng bằng B: vá nóng chạy khác biên dịch đủ là lỗi (không bao giờ được báo "đã vá" mà chạy khác). Ca nào cũng ghi vá nóng hay
// biên dịch đủ (và lý do), để biết tỉ lệ vá nóng của bộ ca.
// Ca có play: 'during' (vào Play, setup, vá trong lúc Play, đo sau `frames` khung hình) hoặc 'after' (vá ở Edit mode, rồi vào Play, setup, đo).
import fs from 'node:fs';
import path from 'node:path';
import { compile, compileSummary, dataDir, evaluate, runCmd, status, sleep } from './client.mjs';

const DIR = '__DiffTest';

function writeCase(dir, files) {
  for (const [rel, text] of Object.entries(files)) {
    const f = path.join(dir, rel);
    fs.mkdirSync(path.dirname(f), { recursive: true });
    if (Buffer.isBuffer(text)) {
      try { if (fs.readFileSync(f).equals(text)) continue; } catch {}
      fs.writeFileSync(f, text);
      continue;
    }
    // nội dung y hệt: không ghi lại (asmdef ghi lại là "đổi cấu hình biên dịch" -> biên dịch đủ)
    try { if (fs.readFileSync(f, 'utf8') === text) continue; } catch {}
    fs.writeFileSync(f, text);
  }
}

// bản sửa của một ca: edits là { file: text | (text) => text }; editSteps là chuỗi nhiều lượt sửa [{ edits, after }]
function applyEdits(base, edits) {
  const out = {};
  for (const [rel, v1] of Object.entries(base)) {
    const e = edits?.[rel];
    out[rel] = e === undefined ? v1 : typeof e === 'function' ? e(v1) : e;
  }
  for (const [rel, e] of Object.entries(edits || {})) if (!(rel in out)) out[rel] = typeof e === 'function' ? e('') : e;
  return out;
}

function edited(c) {
  if (!c.editSteps) return applyEdits(c.files, c.edits);
  let cur = c.files;
  for (const st of c.editSteps) cur = applyEdits(cur, st.edits ?? st);
  return cur;
}

async function applyCaseEdits(project, dir, c, res) {
  if (!c.editSteps) {
    writeCase(dir, edited(c));
    const r = await compile(project, c.compile || {});
    Object.assign(res, { hot: !!(r.ok && r.hot), partial: !!r.partial, playRestarted: !!r.playRestarted, compileNote: r.note, deferred: r.partial?.deferred || [], reason: r.hotNote || (r.ok ? '' : compileSummary(r).join(' | ')), notes: r.hotWarnings || r.partial?.hotWarnings || [], methods: r.methods || r.partial?.methods || [] });
    return;
  }
  let cur = c.files, allHot = true;
  const notes = [], methods = [];
  for (let i = 0; i < c.editSteps.length; i++) {
    const st = c.editSteps[i];
    cur = applyEdits(cur, st.edits ?? st);
    writeCase(dir, cur);
    const r = await compile(project, c.compile || {});
    if (!(r.ok && r.hot)) {
      allHot = false;
      res.reason = res.reason || r.hotNote || (r.ok ? '' : compileSummary(r).join(' | '));
    }
    for (const n of r.hotWarnings || r.partial?.hotWarnings || []) notes.push(n);
    for (const m of r.methods || r.partial?.methods || []) methods.push(m);
    if (!r.ok) throw new Error('step compile: ' + compileSummary(r).join(' | '));
    if (!c.play && !r.hot) {
      if (c.setup) {
        const s0 = await steps(project, c.setup);
        if (s0) throw new Error('step setup after full compile: ' + s0);
      }
      for (let j = 0; j < i; j++) {
        if (c.editSteps[j].after) {
          const sj = await steps(project, c.editSteps[j].after);
          if (sj) throw new Error('step prior after full compile: ' + sj);
        }
      }
      res._reSetupDone = true;
    }
    if (st.after) {
      const sb = await steps(project, st.after);
      if (sb) throw new Error('step after: ' + sb);
    }
  }
  Object.assign(res, { hot: allHot, partial: false, playRestarted: false, deferred: [], reason: res.reason || '', notes, methods });
}

async function ev(project, code) {
  const r = await evaluate(project, code);
  if (!r.ok) return 'EVAL ERROR: ' + (r.error || '') + ' ' + (r.errors || []).join(' | ');
  return String(r.result);
}

// setup / after: một đoạn eval, hoặc mảng: chuỗi = eval, số = chờ (ms) cho các khung hình chạy
async function steps(project, list) {
  for (const st of [].concat(list ?? [])) {
    if (typeof st === 'number') { await sleep(st); continue; }
    const s = await ev(project, st);
    if (s.startsWith('EVAL ERROR')) return 'SETUP ' + s;
  }
  return null;
}

async function stopPlay(project) {
  if (!(await status(project, 5000))?.isPlaying) return;
  await runCmd(project, 'stop', {}).catch(() => {});
  for (let i = 0; i < 120 && (await status(project, 3000))?.isPlaying !== false; i++) await sleep(250);
}

async function measure(project, c, phase) {
  try {
    if (c.play) {
      const p = await runCmd(project, 'play', { scene: c.scene, fresh: !!c.fresh });
      if (p.ok === false) return 'PLAY ERROR: ' + (p.error || p.text);
    }
    if (!(c.play === 'during' && phase === 'hot')) {
      const s = await steps(project, c.setup);
      if (s) return s;
      if (phase === 'full' && c.editSteps) {
        for (const st of c.editSteps) {
          const sb = await steps(project, st.after);
          if (sb) return sb;
        }
      }
    }
    const s2 = await steps(project, c.after);
    if (s2) return s2;
    if (c.frames) await sleep(c.frames * 40 + 200);
    return await ev(project, c.probe);
  } finally {
    if (c.play) await stopPlay(project);
  }
}

// -> { results: [{ name, line, hot, reason, a, b, same, ms }], ms }
// ca cần package (requires: tên package) mà project không có (Library/PackageCache): bỏ qua, ghi lý do
function missing(project, c) {
  if (!c.requires) return null;
  let names = [];
  try { names = fs.readdirSync(path.join(project, 'Library', 'PackageCache')); } catch {}
  return names.some((n) => n === c.requires || n.startsWith(c.requires + '@')) ? null : `needs package ${c.requires}, which this project does not have`;
}

export async function diffTest(project, allCases, { log = () => {}, keep = false } = {}) {
  const t0 = Date.now();
  const skipped = allCases.filter((c) => missing(project, c)).map((c) => ({ name: c.name, line: c.line, skipped: missing(project, c), same: true }));
  for (const x of skipped) log(`  - ${x.name}: skipped (${x.skipped})`);
  const cases = allCases.filter((c) => !missing(project, c));
  const dir = path.join(project, 'Assets', DIR);
  const results = [];
  const clogPath = path.join(dataDir(project), 'compile-log.jsonl');
  const savedClog = !keep && fs.existsSync(clogPath) ? fs.readFileSync(clogPath) : null;
  fs.rmSync(dir, { recursive: true, force: true });
  try {
    // bản đầu của mọi ca, một lần biên dịch đủ
    for (const c of cases) writeCase(dir, c.files);
    let r0 = await compile(project, { hot: false, wait: true });
    if (!r0.ok) throw new Error('first version does not compile: ' + compileSummary(r0).join(' | '));
    for (const c of cases) {
      const res = { name: c.name, line: c.line, wantHot: c.wantHot !== false && !c.wantPartial, wantPartial: !!c.wantPartial, wantRestart: !!c.wantRestart };
      results.push(res);
      const t1 = Date.now();
      try {
        let a;
        if (c.play === 'during') {
          // vào Play, setup với code cũ, vá trong lúc Play, đo
          try {
            const p = await runCmd(project, 'play', { scene: c.scene, fresh: !!c.fresh });
            if (p.ok === false) throw new Error('play: ' + (p.error || p.text));
            const s = await steps(project, c.setup);
            if (s) throw new Error('setup: ' + s);
            await applyCaseEdits(project, dir, c, res);
            const s2 = await steps(project, c.after);
            if (s2) throw new Error('after: ' + s2);
            if (c.frames) await sleep(c.frames * 40 + 200);
            a = await ev(project, c.probe);
            if (c.hotCheck) res.check = await ev(project, c.hotCheck);
          } finally { await stopPlay(project); }
        } else {
          if (!c.play) { const s = await steps(project, c.setup); if (s) throw new Error('setup: ' + s); }
          await applyCaseEdits(project, dir, c, res);
          if (!c.play && !res.hot && c.setup && !res._reSetupDone) { const s = await steps(project, c.setup); if (s) throw new Error('setup after full compile: ' + s); }
          a = c.play ? await measure(project, c, 'hot') : await ev(project, c.probe);
          if (c.hotCheck && !c.play) res.check = await ev(project, c.hotCheck);
        }
        if (c.hotCheck) res.checkOk = c.hotExpect.test(res.check ?? '');
        if (c.wantReason) res.reasonOk = !res.hot && !res.partial && c.wantReason.test(res.reason ?? '');
        if (c.wantNote) res.noteOk = !!res.hot && (res.notes || []).some((n) => c.wantNote.test(n));
        res.a = a;
        // về bản đầu cho ca sau: xóa file mới do ca thử tạo thêm, ghi lại bản gốc; ca vừa biên dịch đủ thì phải biên dịch đủ lại
        for (const rel of Object.keys(edited(c))) {
          if (!(rel in c.files)) {
            const extra = path.join(dir, rel);
            fs.rmSync(extra, { force: true });
            fs.rmSync(extra + '.meta', { force: true });
          }
        }
        writeCase(dir, c.files);
        const back = await compile(project, { hot: res.hot, wait: true });
        if (!back.ok) throw new Error('reverting: ' + compileSummary(back).join(' | '));
      } catch (e) {
        res.error = e.message;
      }
      res.ms = Date.now() - t1;
      log(`  ${res.error ? '✘' : res.hot ? '◆' : res.partial ? '◇' : '·'} ${c.name}: ${res.error || (res.hot ? 'hot' : res.partial ? 'partial hot patch, deferred: ' + res.deferred.map((d) => d.what + (d.reason ? ' (' + d.reason + ')' : '')).join(', ') : 'full compile: ' + res.reason)}`);
    }
    // bản sửa của mọi ca, một lần biên dịch đủ, đo lại
    for (const c of cases) writeCase(dir, edited(c));
    const r2 = await compile(project, { hot: false, wait: true });
    if (!r2.ok) throw new Error('edited version does not compile: ' + compileSummary(r2).join(' | '));
    for (const c of cases) {
      const res = results.find((x) => x.name === c.name);
      if (res.error) continue;
      res.b = await measure(project, c, 'full');
      res.same = res.a === res.b;
      // khác biên dịch đủ nhưng kết quả vá có cảnh báo rõ đúng chỗ đó (ca khai báo diffOk): chấp nhận
      res.allowed = !res.same && !!c.diffOk && (res.notes || []).some((n) => c.diffOk.test(n));
    }
  } finally {
    if (!keep) {
      fs.rmSync(dir, { recursive: true, force: true });
      fs.rmSync(dir + '.meta', { force: true });
      await compile(project, { hot: false, wait: true }).catch(() => {});
      try {
        if (savedClog !== null) fs.writeFileSync(clogPath, savedClog);
        else fs.rmSync(clogPath, { force: true });
      } catch {}
    }
  }
  return { results: results.concat(skipped), ms: Date.now() - t0 };
}

// ca hỏng: lỗi, khác biên dịch đủ mà không cảnh báo, muốn vá nóng / áp một phần mà không được, hoặc sai lý do từ chối / thiếu ghi chú
export const bad = (x) => !!(x.error || (x.checkOk === false) || (x.reasonOk === false) || (x.noteOk === false) ||
  (!x.same && !x.allowed) || (x.wantHot && !x.hot) || (x.wantPartial && !x.partial) || (x.wantRestart && !x.playRestarted));

export function diffSummary(r) {
  const lines = [];
  for (const x of r.results) {
    const tag = x.skipped ? 'skipped: ' + x.skipped : x.error ? 'ERROR' : x.allowed ? 'different, with a clear warning' : !x.same ? 'DIFFERENT' : x.hot ? 'hot, same' : x.partial ? 'partial hot patch, same' : 'full compile, same';
    lines.push(`${bad(x) ? '✘' : '✔'} [${x.line ?? '-'}] ${x.name}: ${tag}${x.error ? ' · ' + x.error : ''}` +
      (!x.error && !x.same ? `\n      hot:  ${x.a}\n      full: ${x.b}` : '') +
      (!x.error && x.wantHot && !x.hot ? `\n      expected a hot patch, got a full compile: ${x.reason}` : '') +
      (!x.error && x.wantPartial && !x.partial ? `\n      expected a partial hot patch: ${x.reason}` : '') +
      (x.reasonOk === false ? `\n      expected full compile with matching reason, got: ${x.hot ? 'hot' : x.partial ? 'partial' : x.reason}` : '') +
      (x.noteOk === false ? `\n      expected matching hot-patch note, got: ${(x.notes || []).join(' | ')}` : '') +
      (x.checkOk === false ? `\n      check after the hot patch failed: ${x.check}` : ''));
    for (const n of x.notes || []) if (/OLD lambda|keep running|not hot|full compile/.test(n)) lines.push('      note: ' + n);
  }
  const nbad = r.results.filter(bad).length;
  lines.push(`${nbad ? '✘' : '✔'} ${r.results.length - nbad}/${r.results.length} cases ok · hot ${r.results.filter((x) => x.hot).length}/${r.results.length} · ${Math.round(r.ms / 1000)} s`);
  return lines;
}
