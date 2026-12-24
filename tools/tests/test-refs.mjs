// Offline unit tests for tools/refs.mjs
// Run: node tools/tests/test-refs.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { buildIndex, refs, refsSummary } from '../refs.mjs';

const results = [];
function runCase(name, fn) {
  try {
    const detail = fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

function makeProject() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-refs-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scenes'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  return dir;
}

runCase('4 KB NUL binary sniff detects binary asset without reading past 4 KB', () => {
  const proj = makeProject();
  try {
    const targetGuid = 'abababababababababababababababab';
    const targetAsset = path.join(proj, 'Assets', 'Dummy.mat');
    fs.writeFileSync(targetAsset, 'mat', 'utf8');
    fs.writeFileSync(targetAsset + '.meta', `fileFormatVersion: 2\nguid: ${targetGuid}\n`, 'utf8');

    // Create a large 4 MB .asset file with a NUL byte in the first 4 KB, and targetGuid far past 4 KB
    const binAsset = path.join(proj, 'Assets', 'BigBinary.asset');
    const bigBuf = Buffer.alloc(4 * 1024 * 1024, 0x41);
    bigBuf[128] = 0; // NUL inside first 4 KB
    Buffer.from(`guid: ${targetGuid}`, 'ascii').copy(bigBuf, 1024 * 1024);
    fs.writeFileSync(binAsset, bigBuf);
    fs.writeFileSync(binAsset + '.meta', 'fileFormatVersion: 2\nguid: cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd\n', 'utf8');

    // Also spy on fs.readFileSync to prove BigBinary.asset is NEVER fully read
    const origReadFileSync = fs.readFileSync;
    const fullReads = [];
    fs.readFileSync = function (p, ...rest) {
      fullReads.push(String(p));
      return origReadFileSync.call(this, p, ...rest);
    };
    let idx;
    try {
      idx = buildIndex(proj, { cacheFile: path.join(proj, 'Library', 'UnityLab', 'refs-cache.json') });
    } finally {
      fs.readFileSync = origReadFileSync;
    }

    assert.equal(idx.files['Assets/BigBinary.asset']?.binary, true, 'BigBinary.asset should be flagged binary');
    assert.deepEqual(idx.files['Assets/BigBinary.asset']?.guids, {}, 'GUID past 4KB must not be scanned in binary file');
    assert.ok(!fullReads.some((p) => p.endsWith('BigBinary.asset')), 'fs.readFileSync must NOT read binary file past 4KB sniff');
    assert.ok(idx.stats.mb < 0.1, `expected <= 0.1 MB read, got ${idx.stats.mb} MB`);
    return `sniffed 4KB, read ${idx.stats.mb} MB total`;
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

runCase('matches precompiled DLL component GUIDs (Image, Button, TextMeshProUGUI) and holders', () => {
  const proj = makeProject();
  try {
    const spriteGuid = '11112222333344445555666677778888';
    const fontGuid = '9999aaaabbbbccccddddeeeeffff0000';
    const imageGuid = 'fe87c0e1cc204ed48ad3b37840f39efc';
    const tmpUguiGuid = 'f4688fdb7df04437aeb418b961361dc5';

    fs.mkdirSync(path.join(proj, 'Assets', 'UI'), { recursive: true });
    fs.writeFileSync(path.join(proj, 'Assets', 'UI', 'HeroIcon.png'), 'png', 'utf8');
    fs.writeFileSync(path.join(proj, 'Assets', 'UI', 'HeroIcon.png.meta'), `fileFormatVersion: 2\nguid: ${spriteGuid}\n`, 'utf8');
    fs.writeFileSync(path.join(proj, 'Assets', 'UI', 'MainFont.asset'), 'font', 'utf8');
    fs.writeFileSync(path.join(proj, 'Assets', 'UI', 'MainFont.asset.meta'), `fileFormatVersion: 2\nguid: ${fontGuid}\n`, 'utf8');

    fs.writeFileSync(path.join(proj, 'Assets', 'Scenes', 'HUD.unity'), `%YAML 1.1
--- !u!1 &10
GameObject:
  m_Name: PlayButton
--- !u!224 &11
RectTransform:
  m_GameObject: {fileID: 10}
  m_Father: {fileID: 0}
--- !u!114 &12
MonoBehaviour:
  m_GameObject: {fileID: 10}
  m_Script: {fileID: 11500000, guid: ${imageGuid}, type: 3}
  m_Sprite: {fileID: 21300000, guid: ${spriteGuid}, type: 3}
--- !u!1 &20
GameObject:
  m_Name: TitleLabel
--- !u!224 &21
RectTransform:
  m_GameObject: {fileID: 20}
  m_Father: {fileID: 11}
--- !u!114 &22
MonoBehaviour:
  m_GameObject: {fileID: 20}
  m_Script: {fileID: 11500000, guid: ${tmpUguiGuid}, type: 3}
  m_fontAsset: {fileID: 11400000, guid: ${fontGuid}, type: 2}
`, 'utf8');
    fs.writeFileSync(path.join(proj, 'Assets', 'Scenes', 'HUD.unity.meta'), 'fileFormatVersion: 2\nguid: eeeeeeeeffffffff0000000011111111\n', 'utf8');

    const cacheFile = path.join(proj, 'Library', 'UnityLab', 'refs-cache.json');
    const rSprite = refs(proj, { target: 'Assets/UI/HeroIcon.png', cacheFile });
    assert.equal(rSprite.total, 1);
    assert.ok(rSprite.items[0].objects.some((o) => o.includes('PlayButton (MonoBehaviour) [Image.m_Sprite]')),
      'Expected [Image.m_Sprite] holder, got: ' + JSON.stringify(rSprite.items[0].objects));

    const rTmp = refs(proj, { target: tmpUguiGuid, cacheFile });
    assert.equal(rTmp.total, 1);
    assert.ok(rTmp.items[0].objects.some((o) => o.includes('PlayButton/TitleLabel (MonoBehaviour)')),
      'Expected PlayButton/TitleLabel holder for TMP GUID, got: ' + JSON.stringify(rTmp.items[0].objects));

    const rFont = refs(proj, { target: 'Assets/UI/MainFont.asset', cacheFile });
    assert.ok(rFont.items[0].objects.some((o) => o.includes('[TextMeshProUGUI.m_fontAsset]')),
      'Expected [TextMeshProUGUI.m_fontAsset] holder, got: ' + JSON.stringify(rFont.items[0].objects));

    const summary = refsSummary(rFont).join('\n');
    assert.match(summary, /TextMeshProUGUI\.m_fontAsset/);
    return 'Image + TextMeshProUGUI DLL GUIDs matched';
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} refs tests failed` : `✔ ${results.length}/${results.length} refs tests passed`);
process.exitCode = failed ? 1 : 0;
