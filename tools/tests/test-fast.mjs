// F1: chạy mọi bài kiểm nhanh không cần Unity bằng một lệnh (npm test / node tools/tests/test-fast.mjs), vài phút thay vì selftest 17–30 phút.
// Bài cần daemon vá nóng đã build (tools/hotpatch/bin/HotPatch.dll, cần Roslyn đi kèm Unity) hoặc gói che mã trong build/ thì tự bỏ qua kèm lý do
// khi thiếu (máy CI không có Unity), hoặc khi cũ hơn mã nguồn (in đường dẫn + ngày; --allow-stale: vẫn chạy). --only <tên,...> chạy một phần
// (tên lạ: lỗi); --list in danh sách.
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const argv = process.argv.slice(2);
const allowStale = argv.includes('--allow-stale');
const pkgVer = JSON.parse(fs.readFileSync(path.join(ROOT, 'unity-package', 'package.json'), 'utf8')).version;

// file mới nhất (mtime) dưới các thư mục / file nguồn, bỏ bin / obj / node_modules -> { file, ms }
function newestSource(paths, { exts = null } = {}) {
  let best = { file: null, ms: 0 };
  const visit = (p) => {
    let st;
    try { st = fs.statSync(p); } catch { return; }
    if (st.isDirectory()) {
      for (const n of fs.readdirSync(p)) if (!/^(bin|obj|run|node_modules|\..*)$/i.test(n)) visit(path.join(p, n));
    } else if ((!exts || exts.test(p)) && st.mtimeMs > best.ms) best = { file: p, ms: st.mtimeMs };
  };
  for (const p of paths) visit(p);
  return best;
}
const fmtDate = (ms) => new Date(ms).toISOString().replace('T', ' ').slice(0, 19);
const rel = (p) => path.relative(ROOT, p);

// sản phẩm build có sẵn (không build lại ở đây): thiếu -> bỏ qua; cũ hơn nguồn -> bỏ qua kèm đường dẫn + ngày (--allow-stale: vẫn chạy)
function artifactNeed(file, sources, buildHint) {
  if (!fs.existsSync(file)) return { need: `needs ${rel(file)} (${buildHint})` };
  const at = fs.statSync(file).mtimeMs;
  const src = newestSource(sources.paths, sources);
  if (src.ms > at) {
    const why = `${rel(file)} (${fmtDate(at)}) is older than ${rel(src.file)} (${fmtDate(src.ms)}): rebuild it (${buildHint})`;
    return allowStale ? { warn: why } : { need: why + ', or pass --allow-stale' };
  }
  return {};
}
const hpSources = { paths: [path.join(ROOT, 'tools', 'hotpatch')], exts: /\.(cs|csproj|props|targets)$/i };
const daemon = artifactNeed(path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll'), hpSources,
  'dotnet build tools/hotpatch -o bin');
if (daemon.warn) console.log(`! stale (running anyway, --allow-stale): ${daemon.warn}`);

const isWin = process.platform === 'win32';
const winNeed = isWin ? null : 'Windows-only native test (win32)';

const hasUnity6 = (() => {
  if (!isWin) return false;
  const hub = 'C:\\Program Files\\Unity\\Hub\\Editor';
  if (!fs.existsSync(hub)) return false;
  return fs.readdirSync(hub).some((d) => /^6000\./.test(d) && fs.existsSync(path.join(hub, d, 'Editor', 'Data', 'DotNetSdkRoslyn', 'csc.dll')));
})();
const unity6Need = hasUnity6 ? null : 'needs a local Unity 6 Editor installation';

const SUITES = [
  { name: 'errcodes', file: 'test-errcodes.mjs' },
  { name: 'overview', file: 'test-overview.mjs' },
  { name: 'help', file: 'test-help.mjs' },
  { name: 'install', file: 'test-install.mjs' },
  { name: 'state-file', file: 'test-state-file.mjs' },
  { name: 'safety', file: 'test-safety.mjs', needs: winNeed },
  { name: 'orphan-workers', file: 'test-orphan-workers.mjs', needs: winNeed },
  { name: 'serve', file: 'test-serve.mjs' },
  { name: 'copied-project', file: 'test-copied-project.mjs', needs: daemon.need || null },
  { name: 'hot-token', file: 'test-hot-token.mjs', needs: daemon.need || null },
  { name: 'replace-guard', file: 'test-replace-guard.mjs' },
  { name: 'agent-docs', file: 'test-agent-docs.mjs' },
  { name: 'releases', file: 'test-releases.mjs' },
  { name: 'bg-compile', file: 'test-bg-compile.mjs', needs: daemon.need || null },
  { name: 'publish-wait', file: 'test-publish-wait.mjs' },
  { name: 'refcheck', file: 'test-refcheck.mjs' },
  { name: 'refs', file: 'test-refs.mjs' },
  { name: 'imagediff', file: 'test-imagediff.mjs' },
  { name: 'mcp', file: 'test-mcp.mjs' },
  { name: 'fs-journal', file: 'test-fs-journal.mjs', needs: winNeed },
  { name: 'scenario', file: 'test-scenario.mjs' },
  { name: 'lab-shared', file: 'test-lab-shared.mjs' },
  { name: 'worker', file: 'test-worker.mjs' },
  { name: 'testinit', file: 'test-testinit.mjs' },
  { name: 'contract', file: 'test-contract.mjs' },
  { name: 'rap-regressions', file: 'test-rap-regressions.mjs' },
  { name: 'review-fixes', file: 'test-review-fixes.mjs', needs: daemon.need || null },
  { name: 'opt-v2', file: 'test-opt-v2.mjs', needs: daemon.need || unity6Need || null },
  { name: 'native-cli', file: 'test-native-cli.mjs', needs: winNeed },
  { name: 'native-mcp', file: 'test-native-mcp.mjs', needs: winNeed },
  { name: 'native-zero-node', file: 'test-native-zero-node.mjs', needs: winNeed },
  { name: 'updater', file: 'test-updater.mjs' },
];

if (argv.includes('--list')) { for (const s of SUITES) console.log(`${s.name}${s.needs ? '  (skipped here: ' + s.needs + ')' : ''}`); process.exit(0); }
const oi = argv.indexOf('--only');
const only = oi >= 0 ? new Set(String(argv[oi + 1] || '').split(',').filter(Boolean)) : null;
if (oi >= 0) {
  const unknown = [...only].filter((n) => !SUITES.some((s) => s.name === n));
  if (!only.size || unknown.length) {
    console.error(`✘ --only: ${only.size ? 'unknown suite(s) ' + unknown.join(', ') : 'no suite named'}; known: ${SUITES.map((s) => s.name).join(', ')}`);
    process.exit(2);
  }
}

const t0 = Date.now();
const rows = [];
for (const s of SUITES) {
  if (only && !only.has(s.name)) continue;
  if (s.needs) { rows.push({ ...s, status: 'skipped', note: s.needs }); console.log(`· ${s.name}: skipped (${s.needs})`); continue; }
  const t = Date.now();
  const r = spawnSync(process.execPath, [path.join(ROOT, 'tools', 'tests', s.file), ...(s.args || [])], { cwd: ROOT, encoding: 'utf8', windowsHide: true, timeout: 900000, maxBuffer: 64 << 20 });
  const out = (r.stdout || '') + (r.stderr || '');
  const last = out.trim().split(/\r?\n/).filter((l) => /^[✔✘]/.test(l.trim())).pop() || out.trim().split(/\r?\n/).pop() || '';
  const ok = r.status === 0;
  rows.push({ ...s, status: ok ? 'passed' : 'failed', ms: Date.now() - t, last: last.trim() });
  console.log(`${ok ? '✔' : '✘'} ${s.name}: ${last.trim()} (${((Date.now() - t) / 1000).toFixed(1)} s)`);
  if (!ok) console.log(out.split(/\r?\n/).filter((l) => /✘|Error|assert/i.test(l)).slice(0, 12).map((l) => '    ' + l).join('\n'));
}
const failed = rows.filter((r) => r.status === 'failed');
const skipped = rows.filter((r) => r.status === 'skipped');
console.log(`${failed.length ? '✘' : '✔'} fast tests: ${rows.length - failed.length - skipped.length} passed, ${failed.length} failed, ${skipped.length} skipped · ${((Date.now() - t0) / 1000).toFixed(1)} s`);
process.exitCode = failed.length ? 1 : 0;
