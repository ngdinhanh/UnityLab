// formatters.mjs — pure text summaries, stack demangling, shell-quote repair and diff helpers.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { formatAnalyzerSummary } from '../analyzers.mjs';
import { describeError, errorNextLines } from '../errcodes.mjs';

function realNorm(p) {
  try { return fs.realpathSync.native(path.resolve(p)).replace(/[\\/]+$/, ''); }
  catch { return path.resolve(p).replace(/[\\/]+$/, ''); }
}

export const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;
export const short = (s, n = 600) => (s.length > n ? s.slice(0, n) + ` … (+${s.length - n} chars)` : s);
export const isTrue = (v) => /^\s*true\s*$/i.test(String(v));
export const addedMethods = (r) => (r.methods || []).filter((m) => m.startsWith('+ ') && !m.startsWith('+ field ') && !m.startsWith('+ type ')).length;

export function formatKeepDuration(ms) {
  if (ms >= 60000) {
    const m = ms / 60000;
    return `${Number.isInteger(m) ? m : +m.toFixed(2)} min`;
  }
  if (ms >= 1000) {
    const s = ms / 1000;
    return `${Number.isInteger(s) ? s : +s.toFixed(1)} s`;
  }
  return `${ms} ms`;
}

export const SCENARIO_ACTIONS = ['compile', 'reload', 'play', 'stop', 'wait', 'write', 'replace', 'watch', 'trace', 'click', 'buttons', 'eval', 'assert', 'snapshot', 'diff', 'shot', 'logs', 'gamesize', 'tree', 'get', 'set', 'edit', 'check', 'tap', 'drag', 'swipe', 'pinch', 'scroll', 'pointer', 'type', 'inputaction', 'gamepad', 'hit', 'time', 'menu', 'test', 'cmd', 'ui', 'profile', 'key', 'safearea'];

export function testSummary(r) {
  if (r.ok === false) return [`✘ ${r.error}`, ...(r.errors || []).map((e) => '  ' + e)];
  const [compHead, ...compRest] = r.compiled ? String(r.compiled).split('\n') : [];
  const lines = [
    ...(r.foreignCompileNote ? [`  note: ${r.foreignCompileNote}`] : []),
    ...(compHead ? [`✔ ${compHead}`, ...compRest] : []),
    `${r.failed || r.message ? '✘' : r.total ? '✔' : '·'} ${r.mode || ''} test: ${r.passed} passed · ${r.failed} failed · ` +
      `${r.skipped + r.inconclusive} skipped / inconclusive · total ${r.total} · ${r.ms} ms`,
  ];
  if (r.total === 0) {
    lines.push('  no test matches (tests must live in a test assembly referencing UnityEngine.TestRunner / nunit; run "node tools/unitylab.mjs test --init" or MCP unity_test {init: true} to set one up)');
  }
  if (r.message && !r.failed) lines.push('  ' + r.message); // lỗi cấp bộ; có test lỗi thì Unity chỉ ghi "One or more child tests had errors"
  for (const f of r.failures || []) {
    const msg = (f.message || '').split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
    lines.push(`  ✘ ${f.name}${msg.length ? ': ' + msg[0] : ''}`);
    lines.push(...msg.slice(1).map((l) => '      ' + l));
    if (f.stack) lines.push(...demangle(f.stack).split(/\r?\n/).filter(Boolean).slice(0, 4).map((l) => '      ' + l.trim()));
    if (f.output) lines.push(...f.output.split(/\r?\n/).filter(Boolean).slice(0, 5).map((l) => '      | ' + l));
  }
  for (const n of r.skippedTests || []) lines.push(`  - ${n}`);
  return lines;
}

export const EVAL_QUOTE_HINT =
  "hint: if the shell mangled quotes, pass C# safely: PowerShell/bash single quotes 'return \"hi\";', " +
  "PowerShell @' ... '@ | node tools/unitylab.mjs eval -, bash <<'EOF' | ... eval -, or cmd/any shell: eval --file snippet.cs";

// Shell (nhất là PowerShell gọi node eval "X(\"Assets/a.png\")") hay ăn dấu ", để lại \Assets/a.png\ hoặc \"Assets/a.png\" ngoài chuỗi -> CS1056.
// Quét ngoài chuỗi / ký tự / chú thích hợp lệ của C#; chuyển cặp \...\ trên cùng dòng và \" thành "...". Chỉ dùng khi Roslyn biên dịch được bản sửa.
export function repairShellQuotes(code) {
  if (typeof code !== 'string' || !code.includes('\\')) return null;
  let out = '';
  let i = 0;
  let pairs = 0;
  let escaped = 0;
  const n = code.length;
  while (i < n) {
    const c = code[i];
    if (c === '/' && code[i + 1] === '/') {
      const nl = code.indexOf('\n', i + 2);
      const end = nl < 0 ? n : nl + 1;
      out += code.slice(i, end);
      i = end;
      continue;
    }
    if (c === '/' && code[i + 1] === '*') {
      const end = code.indexOf('*/', i + 2);
      const stop = end < 0 ? n : end + 2;
      out += code.slice(i, stop);
      i = stop;
      continue;
    }
    if (c === '@' && code[i + 1] === '"') {
      out += '@"';
      i += 2;
      while (i < n) {
        if (code[i] === '"' && code[i + 1] === '"') { out += '""'; i += 2; continue; }
        out += code[i];
        if (code[i++] === '"') break;
      }
      continue;
    }
    if (c === '"' && code[i + 1] === '"' && code[i + 2] === '"') {
      let q = 3;
      while (code[i + q] === '"') q++;
      const fence = '"'.repeat(q);
      const end = code.indexOf(fence, i + q);
      const stop = end < 0 ? n : end + q;
      out += code.slice(i, stop);
      i = stop;
      continue;
    }
    if (c === '"') {
      out += '"';
      i++;
      while (i < n) {
        const sc = code[i];
        out += sc;
        i++;
        if (sc === '\\' && i < n) { out += code[i++]; continue; }
        if (sc === '"' || sc === '\r' || sc === '\n') break;
      }
      continue;
    }
    if (c === "'") {
      out += "'";
      i++;
      while (i < n) {
        const sc = code[i];
        out += sc;
        i++;
        if (sc === '\\' && i < n) { out += code[i++]; continue; }
        if (sc === "'" || sc === '\r' || sc === '\n') break;
      }
      continue;
    }
    if (c === '\\' && code[i + 1] === '"') {
      let j = i + 2;
      let inner = '';
      let closed = false;
      while (j < n && code[j] !== '\r' && code[j] !== '\n') {
        if (code[j] === '\\') {
          let bs = 1;
          while (code[j + bs] === '\\') bs++;
          if (code[j + bs] === '"') {
            if (bs === 1) { closed = true; j += 2; break; }
            if (bs === 3) { inner += '\\"'; j += 4; continue; }
            inner += '\\'.repeat(bs % 2 === 0 ? bs : bs - 1);
            closed = true;
            j += bs + 1;
            break;
          }
          inner += '\\'.repeat(bs);
          j += bs;
          continue;
        }
        inner += code[j++];
      }
      if (closed) {
        out += '"' + inner + '"';
        i = j;
        escaped++;
        continue;
      }
      out += '"';
      i += 2;
      escaped++;
      while (i < n) {
        const sc = code[i];
        out += sc;
        i++;
        if (sc === '\\' && i < n) { out += code[i++]; continue; }
        if (sc === '"' || sc === '\r' || sc === '\n') break;
      }
      continue;
    }
    if (c === '\\') {
      let j = i + 1;
      let closed = -1;
      while (j < n && code[j] !== '\r' && code[j] !== '\n') {
        if (code[j] === '\\') {
          if (code[j + 1] === '\\') { j += 2; continue; }
          closed = j;
          break;
        }
        j++;
      }
      if (closed >= 0) {
        out += '"' + code.slice(i + 1, closed) + '"';
        i = closed + 1;
        pairs++;
        continue;
      }
    }
    out += c;
    i++;
  }
  if (!pairs && !escaped) return null;
  const ways = [
    pairs ? `${pairs} \\...\\ pair${pairs > 1 ? 's' : ''} -> "..."` : '',
    escaped ? `${escaped} \\" -> "` : '',
  ].filter(Boolean).join(', ');
  const oneLine = out.replace(/\s*\r?\n\s*/g, ' ').trim();
  return {
    code: out,
    pairs,
    escaped,
    note: `note: re-read shell-mangled quotes (${ways}); ran: ${oneLine}`,
  };
}

// Xuống dòng THẬT nằm trong chuỗi / ký tự C# thường ("a<LF>b", '<LF>'): luôn là lỗi C# (CS1010 "Newline in constant"). Gặp khi eval nằm trong
// JSON (scenario --steps / file): "\n" của JSON thành ký tự xuống dòng trước khi tới C#. Đổi lại thành \n / \r ngay trong chuỗi đó; chuỗi
// @"..." (cho phép xuống dòng), chú thích và phần {biểu thức} của $"..." giữ nguyên. -> { code, n } | null (không có gì để đổi)
export function escapeLiteralNewlines(code) {
  let out = '';
  let i = 0;
  let n = 0;
  const len = code.length;
  const copyTo = (j) => { out += code.slice(i, j); i = j; };
  while (i < len) {
    const c = code[i];
    const d = code[i + 1];
    if (c === '/' && d === '/') { const j = code.indexOf('\n', i); copyTo(j < 0 ? len : j); continue; }
    if (c === '/' && d === '*') { const j = code.indexOf('*/', i + 2); copyTo(j < 0 ? len : j + 2); continue; }
    // C# 11 raw string literals ("""...""", $"""...""", $$""""...""""): cho phép xuống dòng nguyên bản, chép nguyên
    let rStart = i;
    while (rStart < len && code[rStart] === '$') rStart++;
    if (rStart + 2 < len && code[rStart] === '"' && code[rStart + 1] === '"' && code[rStart + 2] === '"') {
      let qCount = 0;
      while (rStart + qCount < len && code[rStart + qCount] === '"') qCount++;
      const delim = '"'.repeat(qCount);
      const endIdx = code.indexOf(delim, rStart + qCount);
      copyTo(endIdx < 0 ? len : endIdx + qCount);
      continue;
    }
    // @"..." / $@"..." / @$"...": cho phép xuống dòng, "" là dấu nháy
    const verb = c === '@' && d === '"' ? 2 : ((c === '$' && d === '@') || (c === '@' && d === '$')) && code[i + 2] === '"' ? 3 : 0;
    if (verb) {
      let j = i + verb;
      while (j < len) { if (code[j] === '"') { if (code[j + 1] === '"') { j += 2; continue; } j++; break; } j++; }
      copyTo(j);
      continue;
    }
    const interp = c === '$' && d === '"';
    if (c === '"' || c === "'" || interp) {
      const q = interp ? '"' : c;
      out += code.slice(i, i + (interp ? 2 : 1));
      let j = i + (interp ? 2 : 1);
      let depth = 0;
      while (j < len) {
        const ch = code[j];
        if (depth === 0) {
          if (ch === '\\') { out += code.slice(j, j + 2); j += 2; continue; }
          if (ch === q) { out += ch; j++; break; }
          if (interp && ch === '{') { if (code[j + 1] === '{') { out += '{{'; j += 2; continue; } depth = 1; out += ch; j++; continue; }
          if (ch === '\n') { out += '\\n'; n++; j++; continue; }
          if (ch === '\r') { out += '\\r'; n++; j++; continue; }
          out += ch; j++;
        } else {
          // phần biểu thức của $"...{x}...": chép nguyên (kể cả verbatim @"..." và chuỗi lồng nhiều dòng)
          if (ch === '{') depth++;
          else if (ch === '}') depth--;
          else if ((ch === '@' && code[j + 1] === '"') || (((ch === '$' && code[j + 1] === '@') || (ch === '@' && code[j + 1] === '$')) && code[j + 2] === '"')) {
            const k0 = j;
            j += ch === '@' && code[j + 1] === '"' ? 2 : 3;
            while (j < len) { if (code[j] === '"') { if (code[j + 1] === '"') { j += 2; continue; } j++; break; } j++; }
            out += code.slice(k0, j);
            continue;
          } else if (ch === '"' || ch === "'") {
            const k0 = j;
            j++;
            while (j < len && code[j] !== ch) j += code[j] === '\\' ? 2 : 1;
            out += code.slice(k0, Math.min(len, j + 1));
            if (j < len) j++;
            continue;
          }
          out += ch; j++;
        }
      }
      i = j;
      continue;
    }
    out += c;
    i++;
  }
  return n ? { code: out, n } : null;
}

export function watchSummary(r) {
  if (r.ok === false) {
    return [`✘ ${demangle(r.error || 'watch failed')}`, ...(r.errors || []).map((e) => '  ' + e)];
  }
  const lines = [];
  if (r.repairNote) lines.push(`  ${r.repairNote}`);
  const fpsNote = r.fixedFps > 0 ? `, fixed ${r.fixedFps} fps` : '';
  const untilNote = r.until !== undefined
    ? r.untilHit
      ? ` · until true at step ${r.hitStep} (frame ${r.hitFrame}, t=${r.hitTime}s)`
      : ` · until not reached`
    : '';
  const pauseNote = r.paused ? ' · PAUSED' : '';
  lines.push(
    `✔ watch: ${r.frames} frame(s) (${r.startFrame}->${r.endFrame}, +${r.elapsedSeconds}s${fpsNote}) · ` +
      `${r.samples} sample(s)${r.every > 1 ? ` (every ${r.every})` : ''} · ${(r.rows || []).length} changed row(s)${untilNote}${pauseNote} · ` +
      `${r.ms ?? 0} ms${r.compileMs !== undefined ? ` (compile ${r.compileMs} ms)` : ''}`
  );
  for (const s of r.summary || []) {
    const mm = s.min !== null && s.min !== undefined ? ` · min ${s.min} · max ${s.max}` : '';
    const er = s.errors ? ` · ${s.errors} error(s)` : '';
    lines.push(`  ${s.expr}: first ${s.first ?? 'n/a'} -> last ${s.last ?? 'n/a'}${mm} · ${s.changes} change(s)${er}`);
  }
  const exprs = r.exprs || [];
  const rows = r.rows || [];
  if (rows.length && exprs.length) {
    const headers = ['step', 'frame', 't(s)', ...exprs.map((e) => (e.length > 28 ? e.slice(0, 25) + '...' : e))];
    const matrix = rows.map((row) => [
      String(row.step),
      String(row.frame),
      String(row.t),
      ...(row.values || []).map((v) => String(v)),
    ]);
    const widths = headers.map((h, col) => Math.min(36, Math.max(h.length, ...matrix.map((m) => (m[col] || '').length))));
    const fmtRow = (cells) =>
      cells
        .map((c, col) => (col < 3 ? String(c).padStart(widths[col]) : String(c).padEnd(widths[col])))
        .join(' | ');
    lines.push('  ' + fmtRow(headers));
    for (const m of matrix) lines.push('  ' + fmtRow(m));
    if (r.droppedRows) lines.push(`  … (+${r.droppedRows} more changed rows omitted)`);
  }
  if (r.exceptions?.length) {
    // gộp các khung liên tiếp bị cùng một ngoại lệ để bảng gọn
    const grouped = [];
    for (const ex of r.exceptions) {
      const prev = grouped[grouped.length - 1];
      if (prev && prev.expr === ex.expr && prev.error === ex.error && ex.frame === prev.endFrame + 1) {
        prev.endFrame = ex.frame;
        prev.count++;
      } else {
        grouped.push({ startFrame: ex.frame, endFrame: ex.frame, step: ex.step, expr: ex.expr, error: ex.error, count: 1 });
      }
    }
    lines.push(`  exceptions (${r.totalExceptions || r.exceptions.length}):`);
    for (const g of grouped.slice(0, 15)) {
      const where = g.count > 1 ? `frames ${g.startFrame}..${g.endFrame} (${g.count}x)` : `frame ${g.startFrame} (+${g.step})`;
      lines.push(`    ${where} · ${g.expr}: ${g.error}`);
    }
    if (grouped.length > 15) lines.push(`    … (+${grouped.length - 15} more exception groups)`);
  }
  return lines;
}

export function traceSummary(r) {
  if (r.ok === false) {
    return [`✘ ${demangle(r.error || 'trace failed')}`, ...(r.errors || []).map((e) => '  ' + e)];
  }
  const win = r.frames
    ? ` in ${r.frames} frame(s) (${r.startFrame}->${r.endFrame}, +${r.elapsedSeconds}s)`
    : ` (+${r.elapsedSeconds ?? 0}s)`;
  const exc = r.exceptions ? ` · ${r.exceptions} exception(s)` : '';
  const rest = r.restored ? ' · restored' : '';
  const lines = [
    `✔ trace ${r.method}${r.file ? ` (${r.file})` : ''}: ${r.totalCalls} call(s)${win} · stopped by ${r.stoppedBy}${exc}${rest} · ${r.ms ?? 0} ms (patch ${r.patchMs ?? 0} ms, untrace ${r.untraceMs ?? 0} ms)`,
  ];
  const tm = r.timing;
  if (r.totalCalls > 0 && tm && tm.avgMs !== undefined) {
    lines.push(
      `  timing: avg ${tm.avgMs} ms · p50 ${tm.p50Ms} ms · p95 ${tm.p95Ms} ms · max ${tm.maxMs} ms · total ${tm.totalMs} ms`
    );
  }
  const entries = r.entries || [];
  for (const e of entries) {
    const parts = [`#${e.call} frame ${e.frame} (+${e.step}, ${e.t}s)`, `${e.ms} ms`];
    if (Array.isArray(e.args)) parts.push(`args(${e.args.join(', ')})`);
    if (e.expr !== undefined) parts.push(`expr=${e.expr}`);
    let line = '  ' + parts.join(' · ');
    if (e.exception !== undefined) line += ` · THREW ${e.exception}`;
    else if (e.return !== undefined) line += ` -> ${e.return}`;
    lines.push(line);
  }
  if (r.totalCalls > entries.length) {
    lines.push(`  … (+${r.totalCalls - entries.length} more call(s) not shown; pass max: N to capture more)`);
  }
  return lines;
}

export function inputSummary(r) {
  if (r.ok === false) return [`✘ ${r.error}`];
  if (r.action === 'type' || r.action === 'inputaction' || r.action === 'gamepad') return [r.text || `${r.action}: ok`];
  if (r.kind === 'fake') return [`${r.action}: ${r.text}${r.redirected?.length ? ` · faking ${r.redirected.join(', ')}` : ''}${r.safeArea ? ` · safe area ${r.safeArea}` : ''}`];
  const xy = (p) => (p ? `(${Math.round(p[0])}, ${Math.round(p[1])})` : '');
  const moved = r.to && (r.to[0] !== r.from[0] || r.to[1] !== r.from[1]);
  return [`${r.action} ${xy(r.from)}${moved ? ' -> ' + xy(r.to) : ''} · ${plural(r.frames, 'frame')} · screen ${r.screen}`,
    `  under start point: ${r.hitFrom}${r.hitTo ? ` · end point: ${r.hitTo}` : ''}`];
}

export function hitSummary(r) {
  if (r.ok === false) return [`✘ ${r.error}`];
  if (r.mode === 'whyNoCollision') {
    if (typeof r.text === 'string' && r.text) return r.text.split('\n');
    const lines = [`whyNoCollision [${r.dimension || '?'}]: ${r.a?.path || '?'} <-> ${r.b?.path || '?'} · canCollide=${!!r.canCollide} · canTrigger=${!!r.canTrigger}`];
    for (const reason of r.reasons || []) lines.push(`  - ${reason}`);
    return lines;
  }
  if (r.mode === 'spatial') {
    const orig = Array.isArray(r.origin) ? `[${r.origin.join(', ')}]` : '?';
    const parts = [`physics ${r.kind || ''} ${r.query || 'query'} at ${orig}`];
    if (Array.isArray(r.dir)) parts.push(`dir [${r.dir.join(', ')}]`);
    if (r.radius !== undefined) parts.push(`radius ${r.radius}`);
    if (r.maxDist !== undefined) parts.push(`maxDist ${r.maxDist}`);
    const phys = r.physicsHits || [];
    const lines = [`${parts.join(' · ')} (${phys.length} hit${phys.length === 1 ? '' : 's'})`];
    for (const p of phys.slice(0, 20)) {
      const extra = [p.collider, p.layer ? `layer ${p.layer}` : '', p.isTrigger ? 'trigger' : '', p.distance !== undefined ? `dist ${p.distance}` : ''].filter(Boolean).join(', ');
      lines.push(`  [${p.kind}] ${p.path} (${extra})`);
    }
    return lines;
  }
  const pt = Array.isArray(r.point) ? `(${r.point[0]}, ${r.point[1]})` : '';
  const lines = [`hit at ${pt} · screen ${r.screen || '?'}${r.target ? ` · target ${r.target}` : ''}`];
  if (r.targetDiagnosis) lines.push(`  diagnosis: ${r.targetDiagnosis}`);
  const uiHits = r.uiHits || [];
  if (uiHits.length) {
    lines.push(`  UI raycast stack (${uiHits.length}):`);
    for (const h of uiHits.slice(0, 12)) {
      const meta = h.backend === 'uitoolkit'
        ? `[UI Toolkit${h.pickingMode ? ', ' + h.pickingMode : ''}]`
        : `[order ${h.sortingOrder}, depth ${h.depth}${h.raycastTarget ? ', raycastTarget' : ''}${h.canvas ? ', canvas ' + h.canvas : ''}]`;
      lines.push(`    #${h.rank} ${h.path}  ${meta}`);
    }
  } else {
    lines.push(`  UI raycast stack: (empty${r.hasEventSystem === false ? ' — no EventSystem.current' : ''})`);
  }
  const phys = r.physicsHits || [];
  if (phys.length) {
    lines.push(`  Physics raycast hits (${phys.length}):`);
    for (const p of phys.slice(0, 10)) {
      lines.push(`    [${p.kind}] ${p.path} (${p.collider}, dist ${p.distance})`);
    }
  }
  return lines;
}

export function shotSummary(r) {
  if (r.ok === false) return [`✘ ${r.error}`];
  const lines = [r.text || `captured ${r.shot} (${r.w}x${r.h})`];
  if (Array.isArray(r.files) && r.files.length > 1) {
    lines.push('  angles: ' + r.files.map((f) => `${f.angle}=${f.file}`).join(' · '));
  }
  if (r.annotationWarning) lines.push(`  ⚠ ${r.annotationWarning}`);
  if (r.annotated && Array.isArray(r.annotationLegend)) {
    lines.push(`  Set-of-Mark (${r.annotationLegend.length} labels on ${r.annotated}):`);
    for (const it of r.annotationLegend) {
      const st = it.covered ? `COVERED by ${it.covered}` : it.interactable ? 'ok' : it.role === 'text' ? 'text' : 'disabled';
      lines.push(`    #${it.id} [${it.role}]${it.text ? ` "${it.text}"` : ''} · ${it.path} (${st})`);
    }
  }
  return lines;
}

export const timeSummary = (r) => r.ok === false ? [`✘ ${r.error}`]
  : [`frame ${r.frameAfter ?? r.frame} · ${r.paused ? 'paused' : 'running'} · timeScale ${r.timeScale}` +
    (r.gameTime !== undefined ? ` · game time ${Math.round(r.gameTime * 100) / 100} s` : '') +
    (r.fixedFps ? ` · fixed ${r.fixedFps} fps` + (r.held ? ' · held: the game stands still between commands and advances exactly the frames asked (scenario wait {seconds | frames}, input steps; time {advance: n}); hold: false lets it run'
      : ' (every frame is 1/' + r.fixedFps + ' s; NOT held: the game keeps running between commands, faster than real time when headless; time {fixed, hold: true} to step exactly)') : '')];

export const uiLine = (x) => `#${x.id} ${x.role}${x.text ? ` "${x.text}"` : ''} @${x.rect[0]},${x.rect[1]} ${x.rect[2]}x${x.rect[3]} ${x.path}` +
  (x.backend === 'uitoolkit' ? ' [UI Toolkit]' : '') +
  (x.off ? ' (hidden)' : '') + (x.offscreen ? ' (OFFSCREEN)' : '') + (x.interactable === false && x.role !== 'text' ? ' (not clickable)' : '') +
  (x.covered ? ` (COVERED by ${x.covered})` : '');

// changes: chỉ in phần khác lần chụp trước (gọn khi đã có ảnh chụp đầu)
export function uiSummary(r, { changes = false, max = 200 } = {}) {
  if (r.ok === false) return [`✘ ${r.error}`];
  const lines = [`screen ${r.screen} · ${r.items.length} UI element(s)${r.playing ? '' : ' (not in Play: layout of the saved scene)'}${r.truncated ? ' (truncated: pass root / max)' : ''} · tap one with input tap {at: "#id"}`];
  const d = r.diff;
  if (d) {
    const n = d.added.length + d.removed.length + d.changed.length;
    lines.push(n ? `changed since the previous ui call: ${d.added.length} added, ${d.removed.length} removed, ${d.changed.length} changed` : 'no change since the previous ui call');
    for (const x of d.added.slice(0, 30)) lines.push('  + ' + uiLine(x));
    for (const x of d.removed.slice(0, 30)) lines.push(`  - #${x.id} ${x.role}${x.text ? ` "${x.text}"` : ''} ${x.path}`);
    for (const x of d.changed.slice(0, 30)) lines.push(`  ~ #${x.id} ${x.path}: ${x.what.join(', ')}`);
    if (changes) return lines;
  }
  for (const x of r.items.slice(0, max)) lines.push(uiLine(x));
  if (r.items.length > max) lines.push(`  … +${r.items.length - max} more`);
  return lines;
}

export function profileSummary(r) {
  if (r.ok === false) return [`✘ ${r.error}`];
  const f = r.frameMs;
  const lines = [`${r.frames} frames${f ? ` · ${r.frameSource ? 'frame' : 'main thread'} ${f.avg} ms avg, p50 ${f.p50}, p95 ${f.p95}, max ${f.max}${r.frameSource ? ` (${r.frameSource})` : ''}` : ' · (no frame timing)'}`];
  if (r.gcBytes) lines.push(`  GC alloc ${Math.round(r.gcBytes.total / 1024)} KB total, ${r.gcBytes.perFrame} B/frame avg, ${r.gcBytes.framesWithAlloc}/${r.frames} frames allocate`);
  if (r.memory) lines.push(`  memory: allocated ${r.memory.totalAllocatedMB} MB, reserved ${r.memory.totalReservedMB} MB, mono ${r.memory.monoUsedMB}/${r.memory.monoHeapMB} MB`);
  if (r.render) lines.push(`  render: ${Object.entries(r.render).map(([k, v]) => `${k} ${v}`).join(', ')} (avg per frame)`);
  if (r.top?.length) lines.push('  top: ' + r.top.map((t) => `${t.name} ${t.msPerFrame} ms (${t.share})`).join(' · '));
  if (r.worst?.length) lines.push('  worst: ' + r.worst.join(' · '));
  return lines;
}

export function checkSummary(r) {
  if (r.ok === false) return [`✘ ${r.error || r.message || 'check failed'}`];
  if (typeof r.text === 'string' && r.text.trim()) return r.text.split(/\r?\n/);
  return [`0 wiring issues (${r.ms ?? 0} ms)`];
}

// Kết quả set (Core/Inspector.cs, Assets.cs) kèm cảnh báo tham chiếu mới nếu có
export function setSummary(r) {
  if (r.ok === false) {
    const lines = [`✘ ${r.error}`];
    if (r.warnings?.lines?.length) lines.push(...r.warnings.lines.map((w) => '  ' + w));
    if (r.rolledBack) lines.push('  rolled back, nothing saved');
    return lines;
  }
  const warnLines = r.warnings?.lines?.length ? r.warnings.lines : [];
  return [...(r.changes || []), ...warnLines, r.saved].filter(Boolean);
}

export function lineCount(s) { return s === '' ? 0 : String(s).split('\n').length; }
export function changedLinesSummary(before, after) {
  const a = before.split('\n'), b = after.split('\n');
  let head = 0;
  while (head < a.length && head < b.length && a[head] === b[head]) head++;
  let tail = 0;
  while (tail < a.length - head && tail < b.length - head && a[a.length - 1 - tail] === b[b.length - 1 - tail]) tail++;
  const oldN = a.length - head - tail, newN = b.length - head - tail;
  return `lines ${head + 1}-${head + Math.max(oldN, newN, 1)} changed (${oldN} -> ${newN} line(s), ${a.length} -> ${b.length} total)`;
}

export function editSummary(r) {
  if (r.ok === false) {
    const lines = [`✘ ${r.error}`];
    if (r.warnings?.lines?.length) lines.push(...r.warnings.lines.map((w) => '  ' + w));
    if (r.done?.length) lines.push(`  earlier steps${r.rolledBack ? ' (rolled back, nothing saved)' : ''}:`, ...r.done.map((d) => '    ' + d));
    else if (r.rolledBack) lines.push('  nothing changed');
    if (r.note) lines.push('  ' + r.note);
    return lines;
  }
  const warnLines = r.warnings?.lines?.length ? r.warnings.lines : [];
  return [r.autoCompiled && 'note: ' + r.autoCompiled.note, ...(r.changes || []), ...warnLines, r.saved].filter(Boolean);
}

export function emptyLogsNote(r, { types, since, filter } = {}) {
  const total = r?.total ?? 0;
  if (total > 0) {
    const parts = [];
    if (since !== undefined && since !== null && Number(since) >= 0) parts.push(`since=${since}`);
    if (types && types !== 'error,warning,log') parts.push(`types=${types}`);
    if (filter) parts.push(`filter="${filter}"`);
    return `${total} entries exist in Console, but none matched${parts.length ? ' (' + parts.join(', ') + ')' : ''}`;
  }
  return '0 entries (Console is empty)';
}

export function fileSha(text) { return crypto.createHash('sha1').update(text, 'utf8').digest('hex'); }
export function shaMismatch(content, ifSha, rel) {
  if (ifSha === undefined || ifSha === null || ifSha === '') return null;
  const want = String(ifSha).trim().toLowerCase();
  if (!/^[0-9a-f]{7,40}$/.test(want)) return `ifSha must be 7-40 hex characters of the file's sha1 (got "${ifSha}")`;
  if (content === null) return `${rel} does not exist but ifSha was given (file was not written)`;
  const have = fileSha(content);
  return have.startsWith(want) ? null : `${rel} changed since ifSha ${want.slice(0, 8)} (now sha ${have.slice(0, 8)}): read it again; file was not modified`;
}

// C6: "old" không khớp -> chỉ chỗ gần nhất để agent sửa ngay, khỏi đọc lại cả file: khớp nếu bỏ qua thụt lề / khoảng trắng cuối dòng,
// hoặc dòng giống dòng đầu của "old" nhất
export function replaceMissHint(content, oldStr) {
  const lines = content.split(/\r?\n/);
  const want = oldStr.split(/\r?\n/);
  while (want.length > 1 && !want[want.length - 1].trim()) want.pop();
  const norm = (s) => s.trim().replace(/\s+/g, ' ');
  const wantN = want.map(norm);
  // khớp cả khối khi bỏ qua khoảng trắng (dòng đầu / cuối của "old" có thể là một phần của dòng)
  for (let i = 0; i + want.length <= lines.length; i++) {
    let ok = true;
    for (let k = 0; k < want.length && ok; k++) {
      const l = norm(lines[i + k]), w = wantN[k];
      ok = want.length === 1 ? l.includes(w) : k === 0 ? l.endsWith(w) : k === want.length - 1 ? l.startsWith(w) : l === w;
    }
    if (ok && wantN.some(Boolean)) return `it matches at line ${i + 1} if whitespace / indentation is ignored: copy "old" exactly from there`;
  }
  const first = wantN.find(Boolean);
  if (!first || lines.length > 20000) return null;
  let best = null;
  for (let i = 0; i < lines.length; i++) {
    const l = norm(lines[i]);
    if (!l || l.length > 400) continue;
    const r = similarity(l, first.slice(0, 400));
    if (!best || r > best.r) best = { i, r, text: lines[i].trim() };
  }
  if (!best || best.r < 0.5) return null;
  const t = best.text.length > 160 ? best.text.slice(0, 160) + '…' : best.text;
  return `closest line ${best.i + 1} (${Math.round(best.r * 100)}% similar to the first line of "old"): ${t}`;
}
// 1 - khoảng cách Levenshtein / độ dài lớn hơn
function similarity(a, b) {
  if (a === b) return 1;
  const n = a.length, m = b.length;
  if (!n || !m) return 0;
  let prev = new Array(m + 1), cur = new Array(m + 1);
  for (let j = 0; j <= m; j++) prev[j] = j;
  for (let i = 1; i <= n; i++) {
    cur[0] = i;
    for (let j = 1; j <= m; j++) cur[j] = Math.min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
    [prev, cur] = [cur, prev];
  }
  return 1 - prev[m] / Math.max(n, m);
}

export function countOccurrences(haystack, needle) {
  let count = 0, pos = 0;
  while (true) {
    const idx = haystack.indexOf(needle, pos);
    if (idx === -1) break;
    count++;
    pos = idx + needle.length;
  }
  return count;
}

export function scenarioSummary(r) {
  const passed = r.steps.filter((s) => s.ok).length;
  if (!r.ok) {
    const bad = r.steps.find((s) => !s.ok);
    if (!bad) {
      const lines = [`✘ scenario failed: ${r.error || 'unknown error'} · ${r.ms} ms`];
      if (r.foreignCompileNote) lines.push(`  note: ${r.foreignCompileNote}`);
      return lines;
    }
    const totalUser = r.totalSteps || r.steps.filter((s) => !s.auto).length || r.steps.length;
    const stepLabel = bad.auto ? (bad.i > 0 ? `${bad.action} after step ${bad.i}/${totalUser}` : `pre-step ${bad.action}`) : `step ${bad.i}/${totalUser} (${bad.action})`;
    const errLines = bad.error ? String(bad.error).split(/\r?\n/) : [];
    const textLines = bad.text ? String(bad.text).split(/\r?\n/) : [];
    const why = (errLines[0] || textLines[0] || 'failed').trim();
    const lines = [`✘ scenario failed at ${stepLabel}: ${why} · ${r.ms} ms`];
    const errInfo = describeError(why, { cmd: 'scenario' });
    if (errInfo) lines.push(...errorNextLines(errInfo));
    if (r.foreignCompileNote) lines.push(`  note: ${r.foreignCompileNote}`);
    for (const n of r.notes || []) lines.push(`  note: ${n}`);
    for (const l of errLines.slice(1)) if (l.trim()) lines.push('  ' + l);
    if (textLines.length) {
      const restText = errLines.length ? textLines : textLines.slice(1);
      for (const l of restText) if (l.trim() && l.trim() !== why) lines.push('  ' + l);
    }
    for (const extra of r.steps.filter((s) => !s.ok && s !== bad)) {
      const extraWhy = (extra.error || extra.text || 'failed').split(/\r?\n/);
      lines.push(`  also failed at step ${extra.i} (${extra.action}): ${extraWhy[0]}`);
      for (const l of extraWhy.slice(1)) if (l.trim()) lines.push('    ' + l);
    }
    if (r.logsRead === false) {
      lines.push(`  ⚠ Console (${r.logsTypes || 'error'}) could not be read: ${r.logsError || 'unknown error'} — Console errors could not be verified`);
    } else if (r.logs?.length) {
      lines.push(`  Console (${plural(r.logs.length, 'line')} since start):`);
      for (const e of r.logs) {
        lines.push(`    ${e.type}: ${demangle(short(e.message, 500))}${e.file ? `  (${e.file}${e.line ? ':' + e.line : ''})` : ''}`);
        if (e.stack && /^(exception|error|assert)$/i.test(e.type)) {
          const stLines = readableStack(r.project, e.stack).split(/\r?\n/).filter((x) => x.trim()).slice(0, 6);
          for (const sl of stLines) lines.push('      ' + sl);
        }
      }
    }
    if (r.failShot?.shot) {
      lines.push(`  Failure shot: ${r.failShot.shot}${r.failShot.w && r.failShot.h ? ` (${r.failShot.w}x${r.failShot.h})` : ''}`);
    }
    if (r.flightRecorder?.text) {
      const frLines = String(r.flightRecorder.text).split(/\r?\n/).filter((l) => l.trim()).slice(0, 14);
      lines.push(`  FlightRecorder${r.flightRecorder.hasCrashSnapshot ? ' (crash snapshot)' : ''}:`);
      for (const fl of frLines) lines.push(`    ${fl}`);
    }
    if (r.playKept && r.resumeCmd) {
      const ttlNote = r.keepTimeoutMs
        ? ` (auto-exits after ${formatKeepDuration(r.keepTimeoutMs)} without UnityLab commands; --no-keep to stop on failure)`
        : ' (--no-keep to stop on failure)';
      lines.push(`  Play mode kept open${ttlNote} — fix and resume without re-entering Play: ${r.resumeCmd}  (MCP: unity_scenario { ..., from: ${r.failedStep || bad.i} })`);
    }
    lines.push(`Steps (${passed}/${r.steps.length} passed):`);
    if (r.from > 1) lines.push(`  ↷ steps 1..${r.from - 1} skipped (--from ${r.from})`);
    for (const s of r.steps) {
      if (s.ok) {
        const one = s.text ? ' · ' + short(s.text.split(/\r?\n/)[0].trim(), 90) : '';
        lines.push(`  ✔ ${s.i}. ${s.action} · ${s.ms} ms${one}`);
      } else {
        const oneErr = (s.error || s.text || 'failed').split(/\r?\n/)[0].trim();
        lines.push(`  ✘ ${s.i}. ${s.action} · ${s.ms} ms · ${oneErr}`);
      }
    }
    return lines;
  }

  const fromNote = r.from > 1 ? ` (resumed from step ${r.from})` : '';
  const lines = [
    `✔ scenario: ${passed}/${r.steps.length} steps passed${fromNote} · ${r.ms} ms`,
    ...(r.foreignCompileNote ? [`  note: ${r.foreignCompileNote}`] : []),
    ...(r.notes || []).map((n) => `  note: ${n}`),
  ];
  for (const s of r.steps) {
    lines.push(`✔ ${s.i}. ${s.action} · ${s.ms} ms`);
    if (s.text) lines.push(...s.text.split(/\r?\n/).map((l) => '    ' + l));
  }
  if (r.logsRead === false) {
    lines.push(`⚠ Console (${r.logsTypes || 'error'}) could not be read: ${r.logsError || 'unknown error'} — Console errors could not be verified`);
  } else if (r.logs?.length) {
    lines.push(`Console (${plural(r.logs.length, 'line')} since start):`);
    for (const e of r.logs) lines.push(`  ${e.type}: ${demangle(short(e.message, 300))}${e.file ? `  (${e.file}${e.line ? ':' + e.line : ''})` : ''}`);
  } else if (r.logsRead === true) {
    const what = r.logsTypes === 'error' ? 'Console errors' : `Console entries (${r.logsTypes})`;
    lines.push(`Console: no ${what} since start${r.logsTotal > 0 ? ` (${r.logsTotal} earlier/other entries exist in Console, none matched)` : ''}`);
  }
  return lines;
}

// ---------- đọc lỗi dễ hơn cho AI ----------

// Tên trong stack trace của code đã vá nóng: hàm thay thế nằm trong class phụ (__HotPatch3_0_Player.__hr3_0_Update (Ns.Player @this)),
// lambda trong đó là <__hr3_0_Update>b__0_0, hàm keo base.X() là __hrb3_0. Đưa về tên gốc kèm dấu [hot-patched] để AI khỏi tìm một hàm
// không có trong mã nguồn. Dòng / file đã đúng (bản vá giữ #line của file gốc).
export function demangle(text) {
  if (typeof text !== 'string' || !text.includes('__h')) return text;
  return text
    .replace(/<__hr\d+_\d+_([A-Za-z_][\w`]*)>/g, '<$1>')
    .replace(/__HotPatch\d+_\d+_([A-Za-z_][\w`]*)/g, '$1')
    .replace(/\b__hrb\d+_\d+\b/g, 'base-call')
    .replace(/\.__hr\d+_\d+__ctor\b/g, '..ctor[hot-patched]') // constructor đã vá: Mono in constructor là "Kiểu..ctor"
    .replace(/\b__hr\d+_\d+_([A-Za-z_][\w`]*)/g, '$1[hot-patched]')
    .replace(/\(([\w.+]+) @?this(?:, )?/g, '('); // tham số đầu "Ns.Player @this" (Unity) / "Ns.Player this" (Mono) của hàm thay thế
}

// Vài dòng code quanh chỗ lỗi (file(dòng,cột) của lỗi biên dịch, "(at file:dòng)" / "in file:dòng" của stack trace) để AI khỏi mở file.
// Chỉ file trong project. -> mảng dòng "      12 > code" (dòng lỗi có dấu >), rỗng nếu không đọc được
const fileLines = new Map();
export function codeContext(project, text, radius = 2) {
  if (!project || typeof text !== 'string') return [];
  const m =
    text.match(/(?:^|[\s"'])((?:[A-Za-z]:[\\/]|Assets[\\/]|Packages[\\/])[^()\r\n"']*?\.cs)\((\d+),(\d+)\)/) ||
    text.match(/((?:[A-Za-z]:)?[^\s():"']+\.cs)\((\d+),(\d+)\)/) ||
    text.match(/(?:\(at |\bin )((?:[A-Za-z]:)?[^:\r\n"']+?\.cs):(\d+)/);
  if (!m) return [];
  const file = path.isAbsolute(m[1]) ? m[1] : path.join(project, m[1]);
  const projReal = realNorm(project).toLowerCase();
  const fileReal = realNorm(file).toLowerCase();
  if (fileReal !== projReal && !fileReal.startsWith(projReal + path.sep)) return [];
  let mtimeMs = 0;
  try { mtimeMs = fs.statSync(file).mtimeMs; } catch { return []; }
  const cached = fileLines.get(file);
  let lines;
  if (cached && cached.mtimeMs === mtimeMs) {
    lines = cached.lines;
  } else {
    try { lines = fs.readFileSync(file, 'utf8').split(/\r?\n/); } catch { return []; }
    if (fileLines.size >= 50) fileLines.clear();
    fileLines.set(file, { mtimeMs, lines });
  }
  const at = Number(m[2]);
  const col = m[3] ? Number(m[3]) : 0;
  const out = [];
  const lo = Math.max(1, at - radius);
  const hi = Math.min(lines.length, at + radius);
  // Nếu dòng lỗi nằm sâu trong hàm, tìm dòng khai báo hàm/lớp bao ngoài để cung cấp thêm ngữ cảnh
  for (let k = lo - 1; k >= Math.max(1, at - 60); k--) {
    const ln = lines[k - 1];
    if (/^\s*(?:public|private|protected|internal|static|virtual|override|async|sealed|abstract|partial)\b.*(?:\(|class\s+|struct\s+)/.test(ln) && !/;\s*$/.test(ln)) {
      out.push(`      ${String(k).padStart(4)} : ${ln.replace(/\t/g, '    ').slice(0, 160)}`);
      break;
    }
  }
  for (let n = lo; n <= hi; n++) {
    const rawLine = lines[n - 1];
    const expanded = rawLine.replace(/\t/g, '    ').slice(0, 160);
    out.push(`      ${String(n).padStart(4)} ${n === at ? '>' : '|'} ${expanded}`);
    if (n === at && col > 0 && col <= rawLine.length + 1) {
      const prefix = rawLine.slice(0, col - 1).replace(/\t/g, '    ');
      if (prefix.length < 156) out.push(`             ${' '.repeat(prefix.length)}^`);
    }
  }
  return out;
}

// Stack trace của một mục Console / exception: tên đã vá về tên gốc + vài dòng code ở khung đầu tiên nằm trong project
export function readableStack(project, stack) {
  if (!stack) return stack;
  const lines = demangle(stack).split(/\r?\n/);
  const first = lines.findIndex((l) => codeContext(project, l, 0).length > 0);
  if (first >= 0) lines.splice(first + 1, 0, ...codeContext(project, lines[first], 1));
  return lines.join('\n');
}

// kết quả theo từng hàm (daemon Results.cs): trạng thái + lưu ý gắn đúng hàm đó. Lưu ý vòng đời chỉ khi đang Play (Edit mode: lần Play sau
// chạy bản mới từ đầu)
function resultLines(results, playing) {
  const out = ['  changes:'];
  const width = Math.max(...results.map((m) => m.status.length));
  for (const m of results.slice(0, 30)) {
    const notes = [...(m.notes || [])];
    if (playing && m.lifecycle) notes.unshift('Unity already called it on the objects that exist now; they keep that result, objects created later / the next Play run the new code');
    if (playing && m.coroutine) notes.unshift('coroutines / async calls already running keep the old code; the next call runs the new code');
    out.push(`    ${m.status.padEnd(width)}  ${m.name}${notes.length ? ' — ' + notes.join('; ') : ''}`);
  }
  if (results.length > 30) out.push(`    ... and ${results.length - 30} more`);
  return out;
}

export function compileSummary(r) {
  fileLines.clear(); // file vừa sửa: đọc lại
  let head;
  const anyPatched = !!(r.partial && ((r.partial.patched || 0) > 0 || addedMethods(r.partial) > 0 ||
    (r.partial.methods || []).some((m) => m.startsWith('+ field ') || m.startsWith('+ type '))));
  if (r.paused) {
    head = 'PAUSED (AI commands paused by user)';
  } else if (r.stalled) {
    head = 'COMPILE STALLED';
  } else if (r.needsFullCompile) {
    head = r.needsReload ? 'DOMAIN RELOAD NEEDED (stop Play first)' : 'FULL COMPILE NEEDED (cannot hot-patch into open Play)';
  } else if (r.deferred) {
    head = 'compile-checked, no errors · this change needs a full compile, which the shared lab Editor does not run for one worktree session: ' +
      'the lab keeps running your last hot-patched code (behavior of this change is checked after merging + node tools/unitylab.mjs lab sync)';
  } else if (r.hot) {
    const fields = (r.methods || []).filter((m) => m.startsWith('+ field ')).length;
    const types = (r.methods || []).filter((m) => m.startsWith('+ type ')).length;
    const removedN = (r.methods || []).filter((m) => m.startsWith('- method ')).length;
    const declN = (r.methods || []).filter((m) => m.startsWith('~ ')).length;
    const addedN = addedMethods(r); // hàm mới: không có hàm gốc để áp nên không nằm trong r.patched
    const parts = [];
    if (r.patched) parts.push(plural(r.patched, 'method'));
    if (addedN) parts.push(plural(addedN, 'new method'));
    if (declN && !r.patched && !addedN) parts.push(plural(declN, 'declaration'));
    else if (declN) parts.push(plural(declN, 'declaration change'));
    if (fields) parts.push(plural(fields, 'new field'));
    if (types) parts.push(plural(types, 'new type'));
    const done = parts.length || removedN
      ? (parts.length ? `hot-patched ${parts.join(', ')}` : 'hot-patched') + (removedN ? `, removed ${plural(removedN, 'method')}` : '') +
        (r.restored ? `, restored ${plural(r.restored, 'method')} to original` : '')
      : `restored ${plural(r.restored, 'method')} to original (code edited back)`;
    const compileErrLabel = r.foreignCompile?.allForeign ? 'COMPILE ERROR (not from your changes)' : 'COMPILE ERROR';
    head = !r.ok ? compileErrLabel
      : parts.length || removedN ? `${done}: new code runs now, no recompile` : r.restored ? `${done}: the compiled code runs again` : 'no code changes';
  } else {
    const compileErrLabel = r.foreignCompile?.allForeign ? 'COMPILE ERROR (not from your changes)' : 'COMPILE ERROR';
    head = !r.ok ? compileErrLabel
      : r.background && r.waitedMs === undefined
        ? `full compile started in the background (Unity compiles + reloads code${r.expectMs ? `, ~${Math.round(r.expectMs / 100) / 10} s here` : ''}); the next command waits for it and reports compile errors the quick check missed`
      : r.compileDeferred && !r.compiled ? 'compile deferred until Play stops (old code still runs; stop Play or pass restartPlay: true)'
      : !r.compiled ? 'no code changes' : `${r.background ? 'background ' : ''}full compile done${r.reloaded ? ', new code loaded' : ''}`;
    // áp một phần: phần vá được đã chạy, phần còn lại theo biên dịch đủ ở trên (hoặc chờ thoát Play)
    if (anyPatched && r.ok !== false) head = `partial hot patch: ${plural(r.partial.patched, 'method')} run the new code now; ` +
      (r.compileDeferred ? 'the rest compiles when Play stops' : r.playRestarted ? 'the rest: ' + head : r.compiled ? 'the rest: ' + head : 'the rest needs a full compile');
  }
  const csWarnings = typeof r.compileWarnings === 'number' ? r.compileWarnings : (typeof r.warnings === 'number' ? r.warnings : 0);
  const lines = [`${head} · ${r.ms} ms${r.compileMs ? ` (Unity compile ${r.compileMs} ms)` : ''}${csWarnings ? ` · ${plural(csWarnings, 'warning')}` : ''}`];
  const clones = r.clones || r.partial?.clones;
  if (clones?.length) {
    const bad = clones.filter((c) => c.ok === false || c.failed?.length);
    lines.push(`  Multiplayer Play Mode: also applied in ${plural(clones.length - bad.length, 'clone')}${bad.length ? ` · NOT applied in ${bad.map((c) => `${c.clone} (${c.error || (c.failed || []).join(' | ')})`).join(', ')}` : ''}`);
  }
  if (r.reload?.ms) lines.push(`  domain reload ${r.reload.ms} ms${r.reload.top?.length ? ' (' + r.reload.top.join(', ') + ')' : ''}`);
  if (r.reload?.slowInit?.length) lines.push('  slow init callbacks: ' + r.reload.slowInit.map((x) => `${x.name} ${x.ms} ms`).join(', '));
  if (r.reload?.slowPost?.length) lines.push('  slow postprocessors: ' + r.reload.slowPost.map((x) => `${x.name} ${x.ms} ms${x.calls > 1 ? ` (${x.calls}x)` : ''}`).join(', '));
  if (r.reload?.initAssemblies?.length && (r.reload.ms >= 1500 || (r.reload.top || []).some((t) => /InitializeOnLoad/i.test(t)))) {
    lines.push('  [InitializeOnLoad] hooks: ' + r.reload.initAssemblies.map((x) => `${x.assembly} (${x.count})`).join(', '));
  }
  const results = r.results || r.partial?.results;
  if (results?.length) lines.push(...resultLines(results, r.isPlaying));
  else if (r.methods?.length) lines.push('  methods: ' + r.methods.join(', '));
  if (r.newTypes?.length) lines.push(`  new types ${r.newTypes.join(', ')} run from a hot patch until Unity compiles them for real: scenes / prefabs that use them can't be saved until then (unity_compile {hot: false, wait: true})`);
  // 5 lỗi đầu kèm dòng code quanh đó (r.project do compile() gắn vào)
  (r.errors || []).forEach((e, i) => { lines.push('  ' + e); if (i < 5) lines.push(...codeContext(r.project, e)); });
  if (r.stalled && r.diag?.logTail?.length) {
    lines.push('  Unity log tail:');
    for (const l of r.diag.logTail) lines.push('    | ' + l);
  }
  if (r.checked) lines.push(r.isPlaying
    ? '  (quick check in the daemon, Unity has not compiled; to compile in Unity during Play mode, pass --restart-play / restartPlay: true or stop Play first)'
    : '  (quick check in the daemon, Unity has not compiled; if you suspect a false error, compile without hot reload: --no-hot / hot: false)');
  if (r.snapshotError) lines.push('  (could not take the hot reload baseline: ' + r.snapshotError + '; the next edit may need a full compile)');
  for (const w of r.hotWarnings || []) if (!results || !w.startsWith('lambdas patched in place') && !results.some((m) => w.startsWith(m.name + ':') || w.startsWith('new ') && (m.notes || []).some((n) => w.endsWith(n)))) lines.push('  ' + w);
  if (r.partial) {
    // áp một phần: cái gì đã chạy ngay, cái gì chờ biên dịch đủ (từng thay đổi + lý do: trong danh sách theo hàm ở trên)
    const p = r.partial;
    if (anyPatched) lines.push(`  partial hot patch: ${plural(p.patched, 'method')} patched first (new code ran right away); the changes marked "deferred" wait for this full compile`);
    if (!p.results) for (const d of p.deferred || []) lines.push(`  waits for the full compile: ${d.what} (${d.reason})`);
    for (const w of p.hotWarnings || []) if (!p.results || !p.results.some((m) => w.startsWith(m.name)) && !w.startsWith('lambdas patched in place')) lines.push('  ' + w);
  }
  if (r.hotNote && !r.partial) lines.push('  (full compile because: ' + r.hotNote + ')');
  if (r.note) lines.push('  ' + r.note);
  if (r.retried) lines.push('  ' + r.retried);
  if (r.timeout) lines.push('  timed out, Editor still busy');
  lines.push(...formatAnalyzerSummary(r));
  if (r.reimportedScripts?.length) lines.push(`  re-imported ${r.reimportedScripts.length} script(s) Unity had not loaded: ${r.reimportedScripts.join(', ')}`);
  lines.push(...assetLines(r.assets));
  if (r.refWarnings?.length) {
    for (const w of r.refWarnings) lines.push('  ⚠ ' + w);
  }
  return lines;
}

export function assetLines(a, indent = '  ') {
  if (!a) return [];
  if (a.ok === false) return [`${indent}assets: ${a.error || 'assetsync failed'} (this bridge may be too old: sync)`];
  const out = [];
  if (a.hotAssets?.length) out.push(`${indent}hot assets (in-memory during Play): ${a.hotAssets.slice(0, 6).join(', ')}${a.hotAssets.length > 6 ? ' …' : ''}`);
  if (a.imported?.length) out.push(`${indent}assets: imported ${plural(a.imported.length, 'changed file')}: ${a.imported.slice(0, 6).join(', ')}${a.imported.length > 6 ? ' …' : ''}`);
  if (a.reloadedScenes?.length) out.push(`${indent}scenes: reloaded ${plural(a.reloadedScenes.length, 'open scene')}: ${a.reloadedScenes.slice(0, 6).join(', ')}${a.reloadedScenes.length > 6 ? ' …' : ''}`);
  for (const p of a.prefabs || []) {
    // không có instance đang chạy (linked trong scene hoặc "Tên(Clone)"): không có gì để báo
    if (!p.instances) continue;
    out.push(`${indent}prefab ${p.path}: ${plural(p.instances, 'live instance')}, added ${plural(p.addedNodes, 'new node')}${p.wiredFields ? `, wired ${plural(p.wiredFields, 'empty field')} to them` : ''}; values changed on existing nodes are not copied to live objects`);
  }
  for (const n of a.notes || []) out.push(`${indent}${n}`);
  for (const s of a.stale || []) out.push(`${indent}⚠ not hot-loaded: ${s.what} (${s.why}; ${plural(s.live, 'live object')}): re-enter Play to see it (scenario does this by itself; compile --restart-play)`);
  return out;
}

export function reloadSummary(r) {
  if (r.ok === false) return [`✘ reload: ${r.error}`];
  const sceneTag = r.reloadedScenes?.length ? ` · ${plural(r.reloadedScenes.length, 'scene')} reloaded` : '';
  const lines = [`✔ reload · ${r.ms} ms${r.imported?.length ? '' : ' · no changed asset files'}${sceneTag}${r.spine ? ` · Spine: ${plural(r.spine.skeletons || 0, 'skeleton')} rebuilt` : ''}`];
  return [...lines, ...assetLines(r)];
}

export const staleLive = (r) => [...(r?.lifecycle || []), ...(r?.partial?.lifecycle || [])].filter((x) => x.action === 'stale' && x.live > 0);

export function lockedCopyOnly(errors) {
  return Array.isArray(errors) && errors.length > 0
    && errors.every((e) => /(Copying the file failed|being used by another process|cannot access the file because)/i.test(String(e)));
}

export function codeIntelSummary(r) {
  if (!r || r.ok === false) return [`✘ ${r?.error || 'code query failed'}`];
  const lines = [];
  if (r.action === 'sym') {
    lines.push(`sym "${r.query || ''}" -> ${r.count} match(es) (${r.ms ?? r.totalMs} ms)`);
    for (const s of r.symbols || []) {
      const loc = s.locations?.[0] ? `${s.locations[0].file}:${s.locations[0].line}${s.locations[0].generated ? ' [gen]' : ''}` : '?';
      lines.push(`  [${s.kind}] ${s.signature}  (${s.assembly} @ ${loc})${s.isBurst ? ' [Burst]' : ''}`);
      if (s.doc) lines.push(`    doc: ${s.doc}`);
      if (s.baseType || s.interfaces?.length) lines.push(`    inherits: ${[s.baseType, ...(s.interfaces || [])].filter(Boolean).join(', ')}`);
      if (s.derived?.length) lines.push(`    derived (${s.derived.length}): ${s.derived.slice(0, 8).map((d) => d.name).join(', ')}`);
      if (s.overrides?.length) lines.push(`    overrides (${s.overrides.length}): ${s.overrides.slice(0, 8).map((o) => o.name).join(', ')}`);
    }
    return lines;
  }
  if (r.action === 'xref') {
    const sym = r.symbol || {};
    lines.push(`xref ${sym.fullName || ''} (${r.total || 0} C# ref(s)${r.yamlUsers?.length ? `, ${r.yamlUsers.length} YAML asset(s)` : ''}, ${r.ms ?? r.totalMs} ms)`);
    for (const ref of (r.references || []).slice(0, 40)) {
      lines.push(`  [${ref.kind}] ${ref.file}:${ref.line} (${ref.enclosing})  ${ref.snippet}`);
    }
    for (const sc of r.stringCalls || []) {
      lines.push(`  [string:${sc.call}] ${sc.file}:${sc.line} (${sc.enclosing})  ${sc.snippet}`);
    }
    if (r.yamlUsers?.length) {
      lines.push(`  Unity YAML users (${r.yamlUsers.length}): ${r.yamlUsers.slice(0, 10).map((u) => u.asset).join(', ')}`);
    }
    return lines;
  }
  if (r.action === 'map' || r.action === 'unitymap') {
    const mb = r.monoBehaviours || [], so = r.scriptableObjects || [], ed = r.editors || [], ih = r.initHooks || [], bt = r.burstTypes || [];
    lines.push(`unitymap: ${mb.length} MonoBehaviour, ${so.length} ScriptableObject${ed.length ? `, ${ed.length} Editor` : ''}${bt.length ? `, ${bt.length} Burst/Job` : ''}${ih.length ? `, ${ih.length} InitHook` : ''} (${r.ms ?? r.totalMs} ms)`);
    for (const t of mb.slice(0, 30)) {
      const msgs = t.messages?.length ? ` [${t.messages.join(', ')}]` : '';
      const ord = t.executionOrder !== undefined && t.executionOrder !== null ? ` order=${t.executionOrder}` : '';
      lines.push(`  MB ${t.fullName}${ord}${msgs}  (${t.file}:${t.line})`);
    }
    for (const t of so.slice(0, 15)) lines.push(`  SO ${t.fullName}  (${t.file}:${t.line})`);
    for (const b of bt.slice(0, 15)) lines.push(`  Burst ${b.name} (${(b.methods || []).join(', ')})  (${b.file}:${b.line})`);
    for (const h of ih.slice(0, 10)) lines.push(`  Init [${h.attr}] ${h.type}.${h.method}  (${h.file}:${h.line})`);
    return lines;
  }
  if (r.action === 'impact') {
    if (r.symbol) {
      lines.push(`impact ${r.symbol} [${r.kind}] -> ${r.hotPatchPrediction} (${r.ms ?? r.totalMs} ms)`);
      lines.push(`  reason: ${r.hotPatchReason}`);
      for (const rk of r.risks || []) lines.push(`  risk: ${rk}`);
      if (r.xref?.total !== undefined) lines.push(`  C# references: ${r.xref.total}${r.yamlUsers?.length ? ` · YAML users: ${r.yamlUsers.length}` : ''}`);
    } else {
      lines.push(`impact: ${(r.changedFiles || []).length} modified file(s) (${r.ms ?? r.totalMs} ms)`);
      for (const f of r.changedFiles || []) lines.push(`  ${f.file} (${f.assembly}): ${f.hotPatchPrediction}`);
    }
    return lines;
  }
  if (r.action === 'audit') {
    lines.push(`audit (${r.mode || 'perf'}): ${r.count || 0} finding(s)${r.timedOut ? ' [timed out]' : ''} (${r.ms ?? r.totalMs} ms)`);
    for (const f of (r.findings || []).slice(0, 50)) {
      lines.push(`  [${f.id}/${f.group}] ${f.file}:${f.line}  ${f.message}`);
    }
    return lines;
  }
  return [JSON.stringify(r, null, 2)];
}
