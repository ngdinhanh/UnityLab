// Kiểm không cần Unity cho phần trợ giúp agent đọc (C11): help edit đủ mọi op của Edit.cs kèm tham số, ví dụ JSON parse được,
// help eval có mẫu PowerShell, và edit đọc được JSON từ stdin.
// Chạy: node tools/tests/test-help.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const CLI = path.join(ROOT, 'tools', 'unitylab.mjs');
const run = (args, input) => execFileSync(process.execPath, [CLI, ...args, '--no-serve'], { encoding: 'utf8', input, stdio: [input === undefined ? 'ignore' : 'pipe', 'pipe', 'pipe'] });
const results = [];
function runCase(name, fn) {
  try {
    const detail = fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}

const helpEdit = run(['help', 'edit']);

runCase('help edit lists every op that Edit.cs dispatches, each with its parameters', () => {
  const src = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Core', 'Edit.cs'), 'utf8');
  const ops = [...src.matchAll(/case "(\w+)": return \w+\(c, op\);/g)].map((m) => m[1]);
  assert.ok(ops.length >= 13, 'could not read the op list from Edit.cs');
  const missing = ops.filter((op) => !new RegExp(`^  ${op}\\s{2,}\\S`, 'm').test(helpEdit));
  assert.deepEqual(missing, [], 'ops missing from help edit (with parameters): ' + missing.join(', '));
  return `${ops.length} ops`;
});

runCase('help edit examples are valid JSON op arrays using known ops', () => {
  const src = fs.readFileSync(path.join(ROOT, 'unity-package', 'Editor', 'Core', 'Edit.cs'), 'utf8');
  const ops = new Set([...src.matchAll(/case "(\w+)": return \w+\(c, op\);/g)].map((m) => m[1]));
  const blocks = [];
  const lines = helpEdit.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    if (!/^\s+\[\{"op"/.test(lines[i])) continue;
    let text = lines[i].trim();
    while (!text.endsWith(']') && i + 1 < lines.length) text += lines[++i].trim();
    blocks.push(text);
  }
  assert.ok(blocks.length >= 3, `expected 3 examples, found ${blocks.length}`);
  for (const b of blocks) {
    const arr = JSON.parse(b);
    assert.ok(Array.isArray(arr) && arr.length > 0);
    for (const o of arr) assert.ok(ops.has(o.op), 'unknown op in example: ' + o.op);
  }
  return `${blocks.length} examples parse`;
});

runCase('help eval starts with the PowerShell here-string pattern', () => {
  const h = run(['help', 'eval']);
  const first = h.split(/\r?\n/).slice(0, 6).join('\n');
  assert.match(first, /@'/);
  assert.match(first, /'@ \| node tools\/unitylab\.mjs eval -/);
});

runCase('edit --file - reads ops from stdin (bad JSON fails before contacting Unity)', () => {
  const proj = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-help-'));
  fs.mkdirSync(path.join(proj, 'Assets'));
  fs.mkdirSync(path.join(proj, 'ProjectSettings'));
  fs.writeFileSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  let out = '';
  try { run(['edit', '--file', '-', '--game', proj], '[{"op": "create", '); } catch (e) { out = String(e.stdout || '') + String(e.stderr || ''); }
  fs.rmSync(proj, { recursive: true, force: true });
  assert.match(out, /JSON|Unexpected|Expected/i, 'expected a JSON parse error from stdin, got: ' + out.slice(0, 300));
});

const { watchDebounceMs, parseArgs } = await import('../cli-app.mjs');
runCase('watch: --quiet no longer changes the debounce; --debounce <ms> does', () => {
  assert.equal(watchDebounceMs(parseArgs(['watch', '--game', 'X', '--quiet'])), 30);
  assert.equal(watchDebounceMs(parseArgs(['watch', '--game', 'X'])), 30);
  assert.equal(watchDebounceMs(parseArgs(['watch', '--game', 'X', '--debounce', '250'])), 250);
  assert.equal(watchDebounceMs(parseArgs(['watch', '--game', 'X', '--debounce'])), 30);
  assert.match(run(['help', 'watch']), /--debounce <ms>/);
});

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} help tests failed` : `✔ ${results.length}/${results.length} help tests passed`);
process.exitCode = failed.length ? 1 : 0;
