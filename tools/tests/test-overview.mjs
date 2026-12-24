// Kiểm không cần Unity cho C2 (overview): project giả có scene trong Build Settings, MonoBehaviour dùng trong scene, lớp Editor / test.
// Chạy: node tools/tests/test-overview.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { projectOverview } from '../overview.mjs';

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-overview-'));
const w = (rel, text) => { const p = path.join(root, rel); fs.mkdirSync(path.dirname(p), { recursive: true }); fs.writeFileSync(p, text); };
let fails = 0;
let total = 0;
try {
  w('ProjectSettings/ProjectVersion.txt', 'm_EditorVersion: 6000.3.25f1\n');
  w('ProjectSettings/ProjectSettings.asset', 'PlayerSettings:\n  productName: Dodge Demo\n  activeInputHandler: 1\n');
  w('ProjectSettings/TagManager.asset', 'TagManager:\r\n  serializedVersion: 3\r\n  tags:\r\n  - FirstTag\r\n  - BossTag\r\n  layers:\r\n  - Default\r\n  - TransparentFX\r\n  - Ignore Raycast\r\n  - \r\n  - Water\r\n  - UI\r\n  - LayerSix\r\n  - \r\n  - Player\r\n  m_SortingLayers:\r\n  - name: Default\r\n');
  w('Packages/manifest.json', JSON.stringify({ dependencies: { 'com.unity.inputsystem': '1.11.2', 'com.unity.modules.ui': '1.0.0', 'com.cysharp.unitask': '2.5.0' } }));
  w('ProjectSettings/EditorBuildSettings.asset', 'EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: 0\n');
  w('Assets/Scripts/Player.cs', 'using UnityEngine;\npublic class Player : MonoBehaviour {\n  public void Jump(float h) {}\n  void Update() {}\n}\n');
  w('Assets/Scripts/Player.cs.meta', 'fileFormatVersion: 2\nguid: aaaaaaaabbbbbbbbccccccccdddddddd\n');
  w('Assets/Scripts/Boss.cs', 'public class Boss : Enemy {\n  public void Rage() {}\n}\n');
  w('Assets/Scripts/Enemy.cs', 'using UnityEngine;\npublic class Enemy : MonoBehaviour {\n  public void Hit(int d) {}\n}\n');
  w('Assets/Scripts/Helpers.cs', 'public static class Helpers { public static int Twice(int x) => 2 * x; }\n');
  w('Assets/Editor/Tool.cs', 'using UnityEditor;\npublic class Tool : EditorWindow { public void Open() {} }\n');
  w('Assets/Tests/Tests.asmdef', JSON.stringify({ name: 'Game.Tests', references: ['UnityEngine.TestRunner', 'UnityEditor.TestRunner'], defineConstraints: ['UNITY_INCLUDE_TESTS'] }));
  w('Assets/Tests/PlayerTests.cs', 'using NUnit.Framework;\npublic class PlayerTests { [Test] public void A() {} [Test] public void B() {} }\n');
  w('Assets/UnityLab/Editor/BridgeServer.cs', 'public class BridgeServer : UnityEngine.MonoBehaviour {}\n');
  w('Assets/Scenes/Main.unity', [
    '%YAML 1.1', '--- !u!1 &100', 'GameObject:', '  m_Name: Main Camera', '--- !u!4 &101', 'Transform:', '  m_GameObject: {fileID: 100}', '  m_Father: {fileID: 0}',
    '--- !u!1 &200', 'GameObject:', '  m_Name: Player', '--- !u!4 &201', 'Transform:', '  m_GameObject: {fileID: 200}', '  m_Father: {fileID: 0}',
    '--- !u!114 &202', 'MonoBehaviour:', '  m_GameObject: {fileID: 200}', '  m_Script: {fileID: 11500000, guid: aaaaaaaabbbbbbbbccccccccdddddddd, type: 3}',
    '--- !u!1 &300', 'GameObject:', '  m_Name: Child', '--- !u!4 &301', 'Transform:', '  m_GameObject: {fileID: 300}', '  m_Father: {fileID: 201}', '',
  ].join('\n'));
  const text = projectOverview(root);
  const check = (name, fn) => { total++; try { fn(); console.log(`  ✔ ${name}`); } catch (e) { fails++; console.log(`  ✘ ${name} · ${e.message}\n${text}`); } };
  check('header, input system and packages', () => {
    assert.match(text, /# Dodge Demo · Unity 6000\.3\.25f1/);
    assert.match(text, /input: Input System 1\.11\.2 only/);
    assert.match(text, /com\.cysharp\.unitask/);
    assert.ok(!/com\.unity\.modules\.ui/.test(text), 'built-in modules must be hidden');
  });
  check('build scene with its root objects only (not children)', () => {
    assert.match(text, /Assets\/Scenes\/Main\.unity: Main Camera, Player/);
    assert.ok(!/Child/.test(text));
  });
  check('MonoBehaviours (also indirect) listed, the one used in the scene first; editor / test / bridge classes left out', () => {
    const cls = text.split('\n').filter((l) => /^ {2}\w+ : /.test(l));
    assert.match(cls[0] || '', /^ {2}Player : MonoBehaviour .*Jump/);
    assert.ok(cls.some((l) => /Boss : Enemy/.test(l)), 'indirect MonoBehaviour (Boss : Enemy) missing');
    for (const bad of ['Tool', 'PlayerTests', 'BridgeServer', 'Helpers']) assert.ok(!cls.some((l) => l.includes(bad + ' :')), bad + ' should not be listed');
  });
  check('files listed by folder (no .meta, no Assets/UnityLab), so the agent does not need to list the tree itself', () => {
    assert.match(text, /files \(8; /);
    assert.match(text, /\n {2}Assets\/Scripts: Boss\.cs, Enemy\.cs, Helpers\.cs, Player\.cs\n/);
    assert.match(text, /\n {2}Assets\/Tests: PlayerTests\.cs, Tests\.asmdef\n/);
    assert.match(text, /\n {2}Assets\/Scenes: Main\.unity\n/);
    assert.ok(!/\.cs\.meta|BridgeServer\.cs/.test(text), '.meta files and the tool folder must be left out');
  });
  check('tests counted in the test assembly; output stays small', () => {
    assert.match(text, /tests: 2 in Game\.Tests/);
    assert.ok(Buffer.byteLength(text) < 3500, 'too long: ' + Buffer.byteLength(text));
  });
  check('TagManager tags & exact custom layer indices (including layer 6 and CRLF)', () => {
    assert.match(text, /tags: FirstTag, BossTag/);
    assert.match(text, /layers: 6:LayerSix, 8:Player/);
  });
} finally {
  fs.rmSync(root, { recursive: true, force: true });
}
if (!total) fails = 1; // không ca nào chạy: lỗi, không phải qua
console.log(fails ? `✘ ${fails}/${total} overview checks failed` : `✔ ${total}/${total} overview checks passed`);
process.exitCode = fails ? 1 : 0;
