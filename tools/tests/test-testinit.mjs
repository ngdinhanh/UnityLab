// Offline unit tests for tools/testinit.mjs
// Run: node tools/tests/test-testinit.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { initTests, initTestsSummary } from '../testinit.mjs';

const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

function makeProject({ withLooseScripts = false, withUgui = false } = {}) {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-testinit-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  const deps = withUgui ? { 'com.unity.ugui': '2.0.0' } : {};
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), JSON.stringify({ dependencies: deps }, null, 2) + '\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');
  if (withLooseScripts) {
    fs.writeFileSync(path.join(dir, 'Assets', 'Scripts', 'Player.cs'), 'public class Player {}\n', 'utf8');
  }
  return dir;
}

await runCase('scaffolds EditMode + PlayMode test assemblies, adds test-framework, and warns on loose scripts', async () => {
  const proj = makeProject({ withLooseScripts: true });
  try {
    const r = await initTests(proj, { play: true });
    assert.equal(r.ok, true);
    assert.equal(r.init, true);
    assert.equal(r.package.added, true);
    assert.equal(r.package.version, '1.6.0');

    // Warning emitted for loose scripts in Assembly-CSharp (no auto-created game .asmdef)
    assert.equal(r.gameAssembly, null);
    assert.ok(r.warnings.some((w) => w.includes('Assets/Scripts') && w.includes('Assembly-CSharp')));

    // EditMode & PlayMode assemblies + sample tests created
    const editAsm = JSON.parse(fs.readFileSync(path.join(proj, r.editAssembly.path), 'utf8'));
    assert.deepEqual(editAsm.includePlatforms, ['Editor']);
    assert.deepEqual(editAsm.defineConstraints, ['UNITY_INCLUDE_TESTS']);
    assert.ok(editAsm.references.includes('UnityEngine.TestRunner'));
    assert.ok(editAsm.references.includes('UnityEditor.TestRunner'));
    assert.ok(fs.existsSync(path.join(proj, 'Assets', 'Tests', 'EditModeSampleTests.cs')));

    const playAsm = JSON.parse(fs.readFileSync(path.join(proj, r.playAssembly.path), 'utf8'));
    assert.deepEqual(playAsm.includePlatforms, []);
    assert.deepEqual(playAsm.defineConstraints, ['UNITY_INCLUDE_TESTS']);
    assert.ok(fs.existsSync(path.join(proj, 'Assets', 'Tests', 'PlayMode', 'PlayModeSampleTests.cs')));

    const summary = initTestsSummary(r).join('\n');
    assert.match(summary, /test --init ready/);
    assert.match(summary, /Editor is closed/);
    return `${r.editAssembly.name} + ${r.playAssembly.name}`;
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

await runCase('explicit --game-asmdef creates game assembly with UnityEngine.UI when ugui present and wires test refs', async () => {
  const proj = makeProject({ withLooseScripts: true, withUgui: true });
  // Place an existing file in Assets/Tests so EditMode goes into Assets/Tests/EditMode and PlayMode into Assets/Tests/PlayMode
  fs.mkdirSync(path.join(proj, 'Assets', 'Tests'), { recursive: true });
  fs.writeFileSync(path.join(proj, 'Assets', 'Tests', 'Keep.cs'), '// existing\n', 'utf8');
  try {
    const r = await initTests(proj, { play: true, gameAsmdef: 'Assets/Scripts' });
    assert.equal(r.ok, true);
    assert.ok(r.gameAssembly);
    assert.equal(r.gameAssembly.name, 'Game');
    const gameAsm = JSON.parse(fs.readFileSync(path.join(proj, r.gameAssembly.rel), 'utf8'));
    assert.ok(gameAsm.references.includes('UnityEngine.UI'));

    const editAsm = JSON.parse(fs.readFileSync(path.join(proj, r.editAssembly.path), 'utf8'));
    assert.ok(editAsm.references.includes('Game'));
    const playAsm = JSON.parse(fs.readFileSync(path.join(proj, r.playAssembly.path), 'utf8'));
    assert.ok(playAsm.references.includes('Game'));

    // Re-running initTests is idempotent and preserves existing manifest version
    const r2 = await initTests(proj, { play: true });
    assert.equal(r2.package.added, false);
    assert.equal(r2.created.length, 0);
    return 'Game.asmdef wired & idempotent';
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

await runCase('rejects --game-asmdef outside Assets/ or inside Assets/UnityLab and non-Unity projects', async () => {
  const proj = makeProject();
  const nonProj = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-notproj-'));
  try {
    await assert.rejects(() => initTests(nonProj), /is not a Unity project/i);
    await assert.rejects(() => initTests(proj, { gameAsmdef: '../Outside' }), /must be inside Assets/i);
    await assert.rejects(() => initTests(proj, { gameAsmdef: 'Assets/UnityLab/Bad' }), /bridge folder/i);
    return 'invalid paths rejected';
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
    fs.rmSync(nonProj, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} testinit tests failed` : `✔ ${results.length}/${results.length} testinit tests passed`);
process.exitCode = failed ? 1 : 0;
