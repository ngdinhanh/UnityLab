// usage.mjs — nhật ký dùng thật theo từng project (Library/UnityLab/usage.jsonl) để đo độ chính xác và thời gian chờ của CLI + MCP.
// Mỗi lệnh ghi 1 dòng JSON (at, via, cmd, ms, ok, error ≤ 200 ký tự), KHÔNG bao giờ ghi nội dung mã hay tham số. Ghi bất đồng bộ (< 1 ms).
import fs from 'node:fs';
import path from 'node:path';
import { dataDir, shotDir } from './client/session-context.mjs';
import { debugSwallow } from './debug-log.mjs';

const validProjects = new Map(); // project -> boolean
const ensuredDirs = new Set();

export const LOG_MAX_BYTES = 10 * 1024 * 1024;
export const LOG_MAX_BACKUPS = 3;
export const SHOT_MAX_FILES = 200;
export const SHOT_MAX_AGE_MS = 7 * 24 * 60 * 60 * 1000;

function isValidProject(project) {
  if (!project || typeof project !== 'string') return false;
  if (validProjects.has(project)) return validProjects.get(project);
  const ok = fs.existsSync(path.join(project, 'ProjectSettings', 'ProjectVersion.txt'));
  validProjects.set(project, ok);
  return ok;
}

export function usageFile(project) {
  return path.join(dataDir(project), 'usage.jsonl');
}

export function rotateLogSync(file, maxBytes = LOG_MAX_BYTES, maxBackups = LOG_MAX_BACKUPS) {
  try {
    const st = fs.statSync(file);
    if (st.size < maxBytes) return false;
    for (let i = maxBackups; i >= 1; i--) {
      const dst = `${file}.${i}`;
      const src = i === 1 ? file : `${file}.${i - 1}`;
      if (!fs.existsSync(src)) continue;
      try { fs.rmSync(dst, { force: true }); } catch (e) { debugSwallow('usage.rotateLogSync.rm', e); }
      try { fs.renameSync(src, dst); } catch (e) { debugSwallow('usage.rotateLogSync.rename', e); }
    }
    return true;
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('usage.rotateLogSync', e);
    return false;
  }
}

export async function rotateLogAsync(file, maxBytes = LOG_MAX_BYTES, maxBackups = LOG_MAX_BACKUPS) {
  try {
    const st = await fs.promises.stat(file);
    if (st.size < maxBytes) return false;
    for (let i = maxBackups; i >= 1; i--) {
      const dst = `${file}.${i}`;
      const src = i === 1 ? file : `${file}.${i - 1}`;
      try { await fs.promises.rm(dst, { force: true }); } catch (e) { debugSwallow('usage.rotateLogAsync.rm', e); }
      try { await fs.promises.rename(src, dst); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('usage.rotateLogAsync.rename', e); }
    }
    return true;
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('usage.rotateLogAsync', e);
    return false;
  }
}

const lastShotPruneAt = new Map();
export function pruneShots(project, { maxFiles = SHOT_MAX_FILES, maxAgeMs = SHOT_MAX_AGE_MS, force = false } = {}) {
  try {
    if (!project) return 0;
    const now = Date.now();
    const prev = lastShotPruneAt.get(project) || 0;
    if (!force && now - prev < 60_000) return 0;
    lastShotPruneAt.set(project, now);
    const dir = shotDir(project);
    if (!fs.existsSync(dir)) return 0;
    const entries = fs.readdirSync(dir, { withFileTypes: true });
    const files = [];
    for (const ent of entries) {
      if (!ent.isFile()) continue;
      const full = path.join(dir, ent.name);
      try {
        const st = fs.statSync(full);
        files.push({ full, mtimeMs: st.mtimeMs });
      } catch (e) {
        if (e?.code !== 'ENOENT') debugSwallow('usage.pruneShots.stat', e);
      }
    }
    files.sort((a, b) => b.mtimeMs - a.mtimeMs);
    let removed = 0;
    for (let i = 0; i < files.length; i++) {
      const f = files[i];
      if (i >= maxFiles || (now - f.mtimeMs) > maxAgeMs) {
        try {
          fs.unlinkSync(f.full);
          removed++;
        } catch (e) {
          if (e?.code !== 'ENOENT') debugSwallow('usage.pruneShots.unlink', e);
        }
      }
    }
    return removed;
  } catch (e) {
    debugSwallow('usage.pruneShots', e);
    return 0;
  }
}

// Lấy 1 dòng lỗi giàu thông tin nhất (ưu tiên mã lỗi CSxxxx hoặc bước scenario lỗi thay vì tiêu đề chung "compile error"),
// cắt ≤ 200 ký tự và xóa mọi mẩu mã nguồn có thể lọt vào thông báo lỗi (như `ran: ...` hoặc biểu thức `until`).
export function sanitizeUsageError(raw) {
  if (!raw) return '';
  const text = String(raw).trim();
  if (!text) return '';

  const clean = (l) =>
    String(l || '')
      .replace(/^[✘✖]\s*/, '')
      .replace(/^ERROR:\s*/i, '')
      .replace(/^Error:\s*/i, '')
      .replace(/\s*;?\s*ran:\s*.*$/i, '')
      .replace(/(\bpassed,\s*).+?(\s+still not true\b)/i, '$1<until>$2')
      .replace(/\s+/g, ' ')
      .trim();

  // Nếu stdout là JSON lỗi (vd. lệnh --raw hoặc call), trích thẳng trường error / message thay vì cắt lấy dòng đầu "{"
  if (text.startsWith('{')) {
    try {
      const obj = JSON.parse(text);
      const fromJson = obj?.error || obj?.message || (Array.isArray(obj?.errors) ? obj.errors[0] : null) || obj?.stallReason;
      if (fromJson) {
        const picked = clean(String(fromJson).split(/\r?\n/).find((l) => l.trim()) || fromJson);
        return picked.length > 200 ? picked.slice(0, 197) + '...' : picked;
      }
    } catch { /* fall through to line-based extraction */ }
  }

  const lines = text
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter(Boolean);
  if (!lines.length) return '';

  const bodyLines = lines.filter((l) => !/^(?:note|log|hint):/i.test(l));
  const pool = bodyLines.length ? bodyLines : lines;

  let picked = clean(pool[0]);
  if (/^(compile(?:\s+error|\s+stalled|\s+failed.*)?(?:\s*\([^)]*\))?(?:\s*[·•].*)?|scenario:\s*\d+\/\d+\s+steps\s+passed.*)$/i.test(picked)) {
    const csLine = pool.find((l) => /\berror\s+[A-Z]{2,3}\d{4}\b/.test(l));
    const stepLine = pool.find((l) => /^[✘✖]\s*\d+\.\s+\w+/.test(l));
    if (csLine) picked = clean(csLine);
    else if (stepLine) picked = clean(stepLine);
    else if (pool[1]) picked = clean(pool[1]);
  }
  return picked.length > 200 ? picked.slice(0, 197) + '...' : picked;
}

function sanitizeUsageWarnings(warnings) {
  if (!warnings || typeof warnings !== 'object' || Array.isArray(warnings)) return null;
  let out = null;
  for (const [k, v] of Object.entries(warnings)) {
    if (!/^[A-Z]{2,5}\d{3,5}$/.test(k)) continue;
    const n = Math.max(0, Math.round(Number(v) || 0));
    if (n > 0) {
      out ||= {};
      out[k] = n;
    }
  }
  return out;
}

// Ghi bất đồng bộ (fire-and-forget) vào Library/UnityLab/usage.jsonl; trả Promise để caller cần chờ lúc thoát vẫn chờ được.
export function logUsage(project, { via, cmd, ms, ok, error, warnings }) {
  try {
    if (!cmd || !isValidProject(project)) return Promise.resolve(false);
    const file = usageFile(project);
    const dir = path.dirname(file);
    const err = ok ? '' : sanitizeUsageError(error);
    const warns = sanitizeUsageWarnings(warnings);
    const row = {
      at: new Date().toISOString(),
      via: via === 'mcp' ? 'mcp' : 'cli',
      cmd: String(cmd),
      ms: Math.max(0, Math.round(Number(ms) || 0)),
      ok: !!ok,
      ...(warns ? { warnings: warns } : {}),
      ...(err ? { error: err } : {}),
    };
    const line = JSON.stringify(row) + '\n';
    const appendWithEnsure = () =>
      fs.promises
        .mkdir(dir, { recursive: true })
        .then(() => {
          ensuredDirs.add(dir);
          return rotateLogAsync(file);
        })
        .then(() => fs.promises.appendFile(file, line, 'utf8'))
        .then(() => {
          if (cmd === 'shot' || cmd === 'scenario' || cmd === 'verify') pruneShots(project);
          return true;
        }, (e) => {
          debugSwallow('usage.logUsage.mkdirAppend', e);
          return false;
        });

    if (ensuredDirs.has(dir)) {
      return rotateLogAsync(file)
        .then(() => fs.promises.appendFile(file, line, 'utf8'))
        .then(() => {
          if (cmd === 'shot' || cmd === 'scenario' || cmd === 'verify') pruneShots(project);
          return true;
        }, (e) => {
          if (e?.code === 'ENOENT') {
            ensuredDirs.delete(dir);
            return appendWithEnsure();
          }
          debugSwallow('usage.logUsage.append', e);
          return false;
        });
    }
    return appendWithEnsure();
  } catch (e) {
    debugSwallow('usage.logUsage', e);
    return Promise.resolve(false);
  }
}

const KEEP_WORDS = new Set([
  'Unity', 'Burst', 'Release', 'Debug', 'IL', 'JIT', 'PDB', 'Inspector', 'Play', 'EditMode', 'PlayMode',
  'MonoBehaviour', 'ScriptableObject', 'Editor', 'HotPatch', 'HTTP', 'JSON', 'CLI', 'MCP', 'UTF', 'BOM',
  'True', 'False', 'Error', 'Hint', 'Console', 'GameObject', 'Transform', 'Component', 'Scene', 'Prefab',
]);

// Gom dạng lỗi tương tự Stats.Shape của hotstats: giữ mã CSxxxx, tên Exception và từ tiếng Anh thường, chuẩn hóa file / đường dẫn / chuỗi / CamelCase / số.
export function shapeUsageError(reason) {
  if (!reason) return '(unknown error)';
  let s = String(reason).split(/\r?\n/)[0].trim();
  s = s.replace(/(?:[A-Za-z]:)?[\w./\\ -]*?[\w-]+\.(?:cs|asmdef|asmref|rsp|json|unity|prefab|png|asset|mat)(?:\(\d+(?:,\d+)?\))?/g, '<file>');
  s = s.replace(/[A-Za-z]:[\\/][^\s,;)]*/g, '<path>');
  s = s.replace(/\bAssets\/[^\s,;)]*/g, '<asset>');
  s = s.replace(/"[^"]*"/g, '"…"').replace(/'[^']*'/g, "'…'");
  s = s.replace(/[\w.+`<>]+::[\w.`<>]+/g, '<member>');
  s = s.replace(/\b(field|method|property|event|delegate|constructor|function|const|accessor|type|class|struct|enum|name)\s+(?!<)[A-Za-z_][\w`]*/g, '$1 <name>');
  s = s.replace(/\b[A-Za-z_][\w`]*(?:\.[A-Za-z_][\w`]*)+\b/g, '<type>');
  s = s.replace(/\b(?:[A-Z][a-z0-9]+){2,}[\w`]*\b/g, (m) => {
    if (/Exception$/.test(m) || KEEP_WORDS.has(m)) return m;
    return '<id>';
  });
  s = s.replace(/\b\d+(?:\.\d+)?\b/g, 'N');
  return s.length > 200 ? s.slice(0, 197) + '...' : s;
}

export function parseSince(since) {
  if (since === undefined || since === null || since === '' || since === false) return null;
  const raw = String(since).trim();
  if (raw.toLowerCase() === 'today') {
    const d = new Date();
    d.setHours(0, 0, 0, 0);
    return d.getTime();
  }
  const m = raw.match(/^(\d+(?:\.\d+)?)\s*(ms|s|m|min|h|hr|d|w)$/i);
  if (m) {
    const val = Number(m[1]);
    const unit = m[2].toLowerCase();
    const mult =
      unit === 'ms' ? 1 :
      unit === 's' ? 1000 :
      unit === 'm' || unit === 'min' ? 60_000 :
      unit === 'h' || unit === 'hr' ? 3_600_000 :
      unit === 'd' ? 86_400_000 : 604_800_000;
    return Date.now() - Math.round(val * mult);
  }
  const ts = Date.parse(raw);
  if (!Number.isNaN(ts)) return ts;
  throw new Error(`invalid --since "${raw}": pass an ISO date/time (e.g. 2026-11-15 or 2026-11-15T10:00:00) or duration (30m, 2h, 7d, today)`);
}

export function usageReport(project, { since, top = 15, reset = false } = {}) {
  const file = usageFile(project);
  if (reset) {
    fs.rmSync(file, { force: true });
    for (let i = 1; i <= LOG_MAX_BACKUPS; i++) {
      try { fs.rmSync(`${file}.${i}`, { force: true }); } catch (e) { debugSwallow('usage.usageReport.reset', e); }
    }
    return { ok: true, reset: true, file };
  }
  const sinceMs = parseSince(since);
  if (!fs.existsSync(file)) {
    return {
      ok: true,
      file,
      since: sinceMs ? new Date(sinceMs).toISOString() : null,
      from: null,
      to: null,
      total: 0,
      via: { cli: 0, mcp: 0 },
      errors: 0,
      errorRate: 0,
      totalWaitMs: 0,
      longest: null,
      commands: [],
      errorShapes: [],
      warningsTotal: 0,
      warningsByRule: {},
    };
  }

  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
  const via = { cli: 0, mcp: 0 };
  const byCmd = new Map();
  const shapes = new Map();
  const warningsByRule = {};
  let warningsTotal = 0;
  let total = 0;
  let errors = 0;
  let totalWaitMs = 0;
  let longest = null;
  let from = null;
  let to = null;

  for (const line of lines) {
    if (!line) continue;
    let r;
    try { r = JSON.parse(line); } catch (e) { debugSwallow('usage.usageReport.parseLine', e); continue; }
    if (!r || typeof r.cmd !== 'string') continue;
    const t = r.at ? Date.parse(r.at) : NaN;
    if (sinceMs !== null && (!Number.isFinite(t) || t < sinceMs)) continue;

    const ms = Math.max(0, Number(r.ms) || 0);
    const ok = r.ok !== false;
    const ch = r.via === 'mcp' ? 'mcp' : 'cli';
    total++;
    via[ch] = (via[ch] || 0) + 1;
    totalWaitMs += ms;
    if (!from) from = r.at || null;
    if (r.at) to = r.at;
    if (!longest || ms > longest.ms) {
      longest = { ms, cmd: r.cmd, via: ch, at: r.at || null, ok };
    }

    let c = byCmd.get(r.cmd);
    if (!c) {
      c = { cmd: r.cmd, calls: 0, cli: 0, mcp: 0, errors: 0, waitMs: 0, maxMs: 0 };
      byCmd.set(r.cmd, c);
    }
    c.calls++;
    c[ch]++;
    c.waitMs += ms;
    if (ms > c.maxMs) c.maxMs = ms;

    if (r.warnings && typeof r.warnings === 'object' && !Array.isArray(r.warnings)) {
      for (const [ruleId, cnt] of Object.entries(r.warnings)) {
        const n = Math.max(0, Math.round(Number(cnt) || 0));
        if (n > 0 && /^[A-Z]{2,5}\d{3,5}$/.test(ruleId)) {
          warningsTotal += n;
          warningsByRule[ruleId] = (warningsByRule[ruleId] || 0) + n;
        }
      }
    }

    if (!ok) {
      errors++;
      c.errors++;
      const errText = sanitizeUsageError(r.error || 'failed');
      const key = `${r.cmd} · ${shapeUsageError(errText)}`;
      let g = shapes.get(key);
      if (!g) {
        g = { shape: key, cmd: r.cmd, count: 0, example: errText, last: r.at || null };
        shapes.set(key, g);
      }
      g.count++;
      if (r.at) g.last = r.at;
    }
  }

  const commands = [...byCmd.values()]
    .map((c) => ({
      ...c,
      errorRate: c.calls ? Number(((100 * c.errors) / c.calls).toFixed(1)) : 0,
      avgMs: c.calls ? Math.round(c.waitMs / c.calls) : 0,
    }))
    .sort((a, b) => b.calls - a.calls || b.waitMs - a.waitMs);

  const errorShapes = [...shapes.values()]
    .sort((a, b) => b.count - a.count)
    .slice(0, Math.max(1, Number(top) || 15));

  return {
    ok: true,
    file,
    since: sinceMs ? new Date(sinceMs).toISOString() : from,
    from,
    to,
    total,
    via,
    errors,
    errorRate: total ? Number(((100 * errors) / total).toFixed(1)) : 0,
    totalWaitMs,
    longest,
    commands,
    errorShapes,
    warningsTotal,
    warningsByRule,
  };
}

const fmtWait = (ms) => (ms >= 1000 ? `${(ms / 1000).toFixed(2)} s (${ms} ms)` : `${ms} ms`);

export function usageSummary(r) {
  if (r.reset) return ['✔ usage log cleared'];
  if (!r.total) {
    return [r.since ? `no usage entries since ${r.since}` : 'no usage entries yet (they are recorded automatically on CLI and MCP calls)'];
  }
  const longestText = r.longest
    ? `${fmtWait(r.longest.ms)} (${r.longest.cmd} via ${r.longest.via}${r.longest.ok ? '' : ', failed'}${r.longest.at ? ' at ' + r.longest.at : ''})`
    : '-';
  const lines = [
    `usage since ${r.since || r.from || '?'}: ${r.total} calls (cli ${r.via.cli}, mcp ${r.via.mcp}) · ` +
      `${r.errors} error${r.errors === 1 ? '' : 's'} (${r.errorRate}%) · total wait ${fmtWait(r.totalWaitMs)} · longest ${longestText}`,
    'by command:',
  ];
  const padCmd = Math.max(8, ...r.commands.map((c) => c.cmd.length));
  for (const c of r.commands) {
    lines.push(
      `  ${String(c.calls).padStart(5)} × ${c.cmd.padEnd(padCmd)}  ` +
        `${c.errors} err (${c.errorRate}%) · wait ${fmtWait(c.waitMs)} · avg ${c.avgMs} ms · max ${c.maxMs} ms`
    );
  }
  if (r.errorShapes.length) {
    lines.push('most common error shapes:');
    for (const g of r.errorShapes) {
      lines.push(`  ${String(g.count).padStart(5)} × ${g.shape}\n          e.g. ${g.example}`);
    }
  }
  if (r.warningsTotal > 0) {
    const topRules = Object.entries(r.warningsByRule || {})
      .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
      .map(([k, v]) => `${k}×${v}`)
      .join(', ');
    lines.push(`analyzer warnings: ${r.warningsTotal} (${topRules})`);
  }
  return lines;
}
