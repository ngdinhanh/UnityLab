// Kiểm không cần Unity cho bước sửa Packages/manifest.json của install (fixManifest).
// Chạy: node tools/tests/test-install.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { fixManifest } from '../cli-app.mjs';

const LEGACY_PKG = 'com.psassistant.ui';
const results = [];

function makeProject({ deps, lockDeps, unity = '6000.3.25f1' }) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-install-'));
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), `m_EditorVersion: ${unity}\n`);
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), JSON.stringify({ dependencies: deps }, null, 2) + '\n');
  if (lockDeps) fs.writeFileSync(path.join(dir, 'Packages', 'packages-lock.json'), JSON.stringify({ dependencies: lockDeps }, null, 2) + '\n');
  return dir;
}

function runCase(name, fn) {
  try {
    const detail = fn();
    results.push({ name, ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ name, ok: false });
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}

runCase('uGUI already pulled in by another package (packages-lock.json): manifest.json untouched', () => {
  const dir = makeProject({
    deps: { 'com.unity.textmeshpro': '3.0.6', 'com.unity.modules.ui': '1.0.0' },
    lockDeps: { 'com.unity.ugui': { version: '2.0.0', depth: 1, source: 'builtin' } },
  });
  const file = path.join(dir, 'Packages', 'manifest.json');
  const before = fs.readFileSync(file, 'utf8');
  const did = fixManifest(dir);
  assert.deepEqual(did, []);
  assert.equal(fs.readFileSync(file, 'utf8'), before, 'manifest.json was rewritten');
  fs.rmSync(dir, { recursive: true, force: true });
  return 'no change';
});

runCase('no uGUI anywhere: adds com.unity.ugui', () => {
  const dir = makeProject({ deps: { 'com.unity.modules.ui': '1.0.0' }, lockDeps: { 'com.unity.modules.ui': { version: '1.0.0' } } });
  const did = fixManifest(dir);
  const m = JSON.parse(fs.readFileSync(path.join(dir, 'Packages', 'manifest.json'), 'utf8'));
  assert.equal(m.dependencies['com.unity.ugui'], '2.0.0');
  assert.ok(did.some((d) => /added com\.unity\.ugui 2\.0\.0/.test(d)));
  fs.rmSync(dir, { recursive: true, force: true });
  return did.join('; ');
});

runCase('old package removed: keeps uGUI as a direct dependency at the locked version', () => {
  const dir = makeProject({
    deps: { [LEGACY_PKG]: 'file:../psd-ui-bridge', 'com.unity.modules.ui': '1.0.0' },
    lockDeps: { 'com.unity.ugui': { version: '2.0.0', depth: 1, source: 'builtin' } },
  });
  const did = fixManifest(dir);
  const m = JSON.parse(fs.readFileSync(path.join(dir, 'Packages', 'manifest.json'), 'utf8'));
  assert.equal(m.dependencies[LEGACY_PKG], undefined);
  assert.equal(m.dependencies['com.unity.ugui'], '2.0.0');
  fs.rmSync(dir, { recursive: true, force: true });
  return did.join('; ');
});

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} install tests failed` : `✔ ${results.length}/${results.length} install tests passed`);
process.exitCode = failed.length ? 1 : 0;
