// errlog.mjs — nhật ký lệnh AI gọi mà lỗi (MCP), để biết agent hay gọi sai chỗ nào mà sửa giao diện công cụ cho đúng chỗ đó.
// Ghi %LOCALAPPDATA%\UnityLab\tool-errors.jsonl (mỗi dòng một lần lỗi, quá 2 MB thì bắt đầu lại). `unitylab errors` gộp theo dạng lỗi.
import fs from 'node:fs';
import path from 'node:path';
import { unitylabHome } from './state-file.mjs';
import { debugSwallow } from './debug-log.mjs';

const HOME = unitylabHome();
const FILE = path.join(HOME, 'tool-errors.jsonl');

export function logToolError(tool, args, message) {
  try {
    fs.mkdirSync(HOME, { recursive: true });
    if (fs.existsSync(FILE) && fs.statSync(FILE).size > 2 * 1024 * 1024) fs.rmSync(FILE);
    const keys = Object.keys(args || {}).filter((k) => k !== 'project');
    fs.appendFileSync(FILE, JSON.stringify({ at: new Date().toISOString(), tool, keys, error: String(message).slice(0, 400) }) + '\n');
  } catch (e) { debugSwallow('errlog.write', e); }
}

// dạng lỗi: bỏ phần cụ thể (đường dẫn, chuỗi trong ngoặc, số) để gộp các lần cùng một kiểu sai
const shape = (s) => s.split(/\r?\n/)[0]
  .replace(/"[^"]*"/g, '"…"').replace(/'[^']*'/g, "'…'")
  .replace(/[A-Za-z]:[\\/][^\s,;)]*/g, '<path>').replace(/\bAssets\/[^\s,;)]*/g, '<asset>')
  .replace(/\b\d+(\.\d+)?\b/g, 'N').slice(0, 160);

export function errorReport({ top = 20, reset = false } = {}) {
  if (reset) { try { fs.rmSync(FILE); } catch (e) { debugSwallow('errlog.reset', e); } return ['reset']; }
  if (!fs.existsSync(FILE)) return ['no tool errors logged yet'];
  const rows = fs.readFileSync(FILE, 'utf8').split('\n').filter(Boolean).map((l) => { try { return JSON.parse(l); } catch { return null; } }).filter(Boolean);
  const groups = new Map();
  for (const r of rows) {
    const k = r.tool + ' · ' + shape(r.error);
    const g = groups.get(k) || { n: 0, last: r, keys: new Set() };
    g.n++; g.last = r; r.keys?.forEach((x) => g.keys.add(x));
    groups.set(k, g);
  }
  const lines = [`${rows.length} failed tool call(s) since ${rows[0]?.at ?? '?'}; most common:`];
  for (const [k, g] of [...groups].sort((a, b) => b[1].n - a[1].n).slice(0, top))
    lines.push(`  ${String(g.n).padStart(4)} × ${k}  (args: ${[...g.keys].join(', ') || '-'}; last ${g.last.at})`);
  return lines;
}
