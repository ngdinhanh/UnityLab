// analyzers.mjs — chuẩn hóa chế độ phân tích tĩnh Microsoft.Unity.Analyzers, định dạng cảnh báo cho kết quả compile,
// kiểm tra --strict và gom thống kê theo mã luật cho usage.jsonl. Giữ một điểm gọi duy nhất từ compileSummary(r) để dễ gộp với các luồng khác.

import { callerEnv } from './reqctx.mjs';

const MAX_SHOWN_WARNINGS = 10;

export function resolveAnalyzeMode(opts = {}, env = undefined) {
  if (opts?.noAnalyze || opts?.['no-analyze'] || opts?.analyze === false) return 'none';
  if (opts?.analyze !== undefined && opts?.analyze !== null && opts?.analyze !== '') {
    if (opts.analyze === true) return 'bug';
    const m = String(opts.analyze).trim().toLowerCase();
    if (m === 'none' || m === 'off' || m === '0' || m === 'false') return 'none';
    if (m === 'bug' || m === 'default' || m === 'true' || m === '1') return 'bug';
    if (m === 'perf' || m === 'all') return 'perf';
    throw new Error(`invalid analyze mode "${opts.analyze}": expected "bug", "perf", or "none"`);
  }
  let rawEnv;
  if (env !== undefined) {
    rawEnv = env?.UNITYLAB_ANALYZE;
    if (rawEnv === undefined && env && typeof env === 'object') {
      const k = Object.keys(env).find((key) => key.toUpperCase() === 'UNITYLAB_ANALYZE');
      if (k) rawEnv = env[k];
    }
  } else {
    rawEnv = callerEnv('UNITYLAB_ANALYZE');
  }
  if (rawEnv !== undefined && rawEnv !== null && rawEnv !== '') {
    const em = String(rawEnv).trim().toLowerCase();
    if (em === '0' || em === 'false' || em === 'none' || em === 'off') return 'none';
    if (em === 'perf' || em === 'all') return 'perf';
    if (em === 'bug' || em === 'default' || em === '1' || em === 'true') return 'bug';
  }
  return 'bug';
}

export function normalizeAnalyzerWarnings(raw) {
  if (!Array.isArray(raw) || raw.length === 0) return [];
  return raw.map((w) => ({
    file: String(w?.file || ''),
    line: Number(w?.line) || 1,
    col: Number(w?.col) || 1,
    id: String(w?.id || ''),
    message: String(w?.message || ''),
    group: w?.group === 'perf' ? 'perf' : 'bug',
  }));
}

// Khi bật --strict / strict: true, cảnh báo nhóm bug trở thành lỗi làm lệnh thoát khác 0 (và chặn áp bản vá nóng).
export function checkStrictBugs(warnings, strict) {
  if (!strict || !Array.isArray(warnings) || warnings.length === 0) return { failed: false, errors: [] };
  const bugs = warnings.filter((w) => w.group === 'bug');
  if (bugs.length === 0) return { failed: false, errors: [] };
  return {
    failed: true,
    errors: bugs.map((w) => `${w.file}(${w.line},${w.col}): error ${w.id}: ${w.message} [bug, --strict]`),
  };
}

// Điểm định dạng duy nhất được gắn vào cuối compileSummary(r). Không có cảnh báo và không có ghi chú quá giờ -> trả mảng rỗng.
export function formatAnalyzerSummary(r) {
  const all = Array.isArray(r?.warnings) ? r.warnings : [];
  const list = r?.strictFailed ? all.filter((w) => w.group !== 'bug') : all;
  const out = [];
  for (const w of list.slice(0, MAX_SHOWN_WARNINGS)) {
    out.push(`  ${w.file}(${w.line},${w.col}): warning ${w.id}: ${w.message} [${w.group}]`);
  }
  if (list.length > MAX_SHOWN_WARNINGS) {
    out.push(`  ... +${list.length - MAX_SHOWN_WARNINGS} more warning(s)`);
  }
  if (r?.analyzeNote) {
    out.push(`  (${r.analyzeNote})`);
  }
  return out;
}

// Cộng dồn số cảnh báo theo mã luật (UNTxxxx) vào ngữ cảnh lệnh hiện tại để usage.jsonl ghi nhận một lần khi lệnh kết thúc.
export function recordAnalyzeUsage(ctx, warnings) {
  if (!ctx || !Array.isArray(warnings) || warnings.length === 0) return;
  const acc = (ctx.compileWarnings ||= {});
  for (const w of warnings) {
    if (w?.id) acc[w.id] = (acc[w.id] || 0) + 1;
  }
}
