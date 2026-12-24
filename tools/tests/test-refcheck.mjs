// Offline unit tests for tools/refcheck.mjs
// Run: node tools/tests/test-refcheck.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
  seedCompileRefs,
  checkCompileRefs,
  stopRefWatchers,
} from '../refcheck.mjs';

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
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-refcheck-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  return dir;
}

function writeScript(proj, rel, code, guid) {
  const abs = path.join(proj, rel);
  fs.mkdirSync(path.dirname(abs), { recursive: true });
  fs.writeFileSync(abs, code, 'utf8');
  fs.writeFileSync(abs + '.meta', `fileFormatVersion: 2\nguid: ${guid}\n`, 'utf8');
}

function writeAsset(proj, rel, yaml, guid) {
  const abs = path.join(proj, rel);
  fs.mkdirSync(path.dirname(abs), { recursive: true });
  fs.writeFileSync(abs, yaml, 'utf8');
  fs.writeFileSync(abs + '.meta', `fileFormatVersion: 2\nguid: ${guid}\n`, 'utf8');
}

const dataDirFn = (p) => path.join(p, 'Library', 'UnityLab');

runCase('allowedPrefabGuids.size === 0 skips PrefabInstance overrides (zero false positives)', () => {
  const proj = makeProject();
  try {
    const scriptGuid = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
    const otherPrefabGuid = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
    writeScript(proj, 'Assets/Scripts/Enemy.cs', `
using UnityEngine;
public class Enemy : MonoBehaviour {
  public int hp = 10;
  public int speed = 5;
}
`, scriptGuid);
    // Scene has a MonoBehaviour using Enemy (with speed, NOT hp), AND an unrelated PrefabInstance whose m_Modification overrides "hp"!
    writeAsset(proj, 'Assets/Scenes/Main.unity', `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Name: EnemyHolder
--- !u!114 &101
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_Script: {fileID: 11500000, guid: ${scriptGuid}, type: 3}
  speed: 5
--- !u!1001 &200
PrefabInstance:
  m_Modification:
    m_Modifications:
    - target: {fileID: 400, guid: ${otherPrefabGuid}, type: 3}
      propertyPath: hp
      value: 99
    m_RemovedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: ${otherPrefabGuid}, type: 3}
`, 'cccccccccccccccccccccccccccccccc');

    seedCompileRefs(proj, { dataDirFn });

    // Remove `hp` from Enemy.cs; no .prefab references Enemy, so relatedPrefabGuids is empty (size === 0).
    // The unrelated PrefabInstance override for `hp` must NOT produce a false-positive warning!
    writeScript(proj, 'Assets/Scripts/Enemy.cs', `
using UnityEngine;
public class Enemy : MonoBehaviour {
  public int speed = 5;
}
`, scriptGuid);
    const future = new Date(Date.now() + 5000);
    fs.utimesSync(path.join(proj, 'Assets/Scripts/Enemy.cs'), future, future);

    const res = checkCompileRefs(proj, { dataDirFn });
    assert.equal(res.warnings.length, 0, 'Expected zero false positives, got: ' + JSON.stringify(res.warnings));
  } finally {
    stopRefWatchers(proj);
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

runCase('.controller, .playable, and .preset references are detected on deleted script & removed preset field', () => {
  const proj = makeProject();
  try {
    const smbGuid = '11111111111111111111111111111111';
    const playGuid = '22222222222222222222222222222222';
    const presetTargetGuid = '33333333333333333333333333333333';

    writeScript(proj, 'Assets/Scripts/AttackSMB.cs', 'using UnityEngine;\npublic class AttackSMB : StateMachineBehaviour {}\n', smbGuid);
    writeScript(proj, 'Assets/Scripts/CutsceneTrack.cs', 'using UnityEngine;\npublic class CutsceneTrack : ScriptableObject {}\n', playGuid);
    writeScript(proj, 'Assets/Scripts/ConfigPresetTarget.cs', 'using UnityEngine;\npublic class ConfigPresetTarget : MonoBehaviour { public int jumpHeight = 3; }\n', presetTargetGuid);

    writeAsset(proj, 'Assets/Anim/Hero.controller', `%YAML 1.1
--- !u!114 &501
MonoBehaviour:
  m_Name: AttackState
  m_Script: {fileID: 11500000, guid: ${smbGuid}, type: 3}
`, '44444444444444444444444444444444');

    writeAsset(proj, 'Assets/Timelines/Intro.playable', `%YAML 1.1
--- !u!114 &601
MonoBehaviour:
  m_Name: IntroClip
  m_Script: {fileID: 11500000, guid: ${playGuid}, type: 3}
`, '55555555555555555555555555555555');

    writeAsset(proj, 'Assets/Presets/DefaultConfig.preset', `%YAML 1.1
--- !u!181963792 &701
Preset:
  m_Name: DefaultConfig
  m_TargetType:
    m_NativeTypeID: 114
    m_ManagedTypePPtr: {fileID: 11500000, guid: ${presetTargetGuid}, type: 3}
  m_Properties:
  - target: {fileID: 0}
    propertyPath: jumpHeight
    value: 7
`, '66666666666666666666666666666666');

    seedCompileRefs(proj, { dataDirFn });

    // Delete AttackSMB.cs and CutsceneTrack.cs; remove jumpHeight from ConfigPresetTarget.cs
    fs.rmSync(path.join(proj, 'Assets/Scripts/AttackSMB.cs'));
    fs.rmSync(path.join(proj, 'Assets/Scripts/CutsceneTrack.cs'));
    writeScript(proj, 'Assets/Scripts/ConfigPresetTarget.cs', 'using UnityEngine;\npublic class ConfigPresetTarget : MonoBehaviour { public int maxSpeed = 10; }\n', presetTargetGuid);
    const future = new Date(Date.now() + 5000);
    fs.utimesSync(path.join(proj, 'Assets/Scripts/ConfigPresetTarget.cs'), future, future);

    const res = checkCompileRefs(proj, { dataDirFn });
    assert.ok(res.structured.some((x) => x.kind === 'deletedScript' && x.file === 'Assets/Anim/Hero.controller'), 'Missing .controller detection: ' + JSON.stringify(res));
    assert.ok(res.structured.some((x) => x.kind === 'deletedScript' && x.file === 'Assets/Timelines/Intro.playable'), 'Missing .playable detection: ' + JSON.stringify(res));
    assert.ok(res.structured.some((x) => x.kind === 'removedSerializedField' && x.file === 'Assets/Presets/DefaultConfig.preset' && x.oldField === 'jumpHeight'), 'Missing .preset detection: ' + JSON.stringify(res));
    return '3/3 asset types detected';
  } finally {
    stopRefWatchers(proj);
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

runCase('[SerializeReference] and nested [Serializable] struct traversal detect removed fields', () => {
  const proj = makeProject();
  try {
    const ownerGuid = '77777777777777777777777777777777';
    const dataGuid = '88888888888888888888888888888888';

    writeScript(proj, 'Assets/Scripts/AbilityData.cs', `
using System;
[Serializable]
public struct NestedStats {
  public int baseDmg;
}
[Serializable]
public class FireAbility {
  public float radius;
}
`, dataGuid);

    writeScript(proj, 'Assets/Scripts/Caster.cs', `
using UnityEngine;
public class Caster : MonoBehaviour {
  public NestedStats stats;
  [SerializeReference]
  public FireAbility ability;
}
`, ownerGuid);

    writeAsset(proj, 'Assets/Scenes/Arena.unity', `%YAML 1.1
--- !u!1 &10
GameObject:
  m_Name: Mage
--- !u!114 &11
MonoBehaviour:
  m_GameObject: {fileID: 10}
  m_Script: {fileID: 11500000, guid: ${ownerGuid}, type: 3}
  stats:
    baseDmg: 25
  ability:
    rid: 1000
  references:
    version: 2
    RefIds:
    - rid: 1000
      type: {class: FireAbility, ns: , asm: Assembly-CSharp}
      data:
        radius: 4.5
`, '99999999999999999999999999999999');

    seedCompileRefs(proj, { dataDirFn });

    // Remove baseDmg from NestedStats and radius from FireAbility
    writeScript(proj, 'Assets/Scripts/AbilityData.cs', `
using System;
[Serializable]
public struct NestedStats {
  public int power;
}
[Serializable]
public class FireAbility {
  public float range;
}
`, dataGuid);
    const future = new Date(Date.now() + 5000);
    fs.utimesSync(path.join(proj, 'Assets/Scripts/AbilityData.cs'), future, future);

    const res = checkCompileRefs(proj, { dataDirFn });
    assert.ok(res.structured.some((x) => x.kind === 'removedSerializedField' && x.oldField === 'baseDmg' && x.file === 'Assets/Scenes/Arena.unity'), 'Missing nested struct warning: ' + JSON.stringify(res));
    assert.ok(res.structured.some((x) => x.kind === 'removedSerializedField' && x.oldField === 'radius' && x.file === 'Assets/Scenes/Arena.unity'), 'Missing [SerializeReference] warning: ' + JSON.stringify(res));
    return 'nested struct + [SerializeReference] verified';
  } finally {
    stopRefWatchers(proj);
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

runCase('bounded YAML LRU handles > 260 YAML files without error', () => {
  const proj = makeProject();
  try {
    const sGuid = '12121212121212121212121212121212';
    writeScript(proj, 'Assets/Scripts/ManyHolder.cs', 'using UnityEngine;\npublic class ManyHolder : MonoBehaviour { public int oldVal = 1; }\n', sGuid);
    const total = 270;
    for (let i = 0; i < total; i++) {
      const hex = i.toString(16).padStart(32, '0');
      writeAsset(proj, `Assets/Prefabs/Item_${i}.prefab`, `%YAML 1.1
--- !u!1 &1
GameObject:
  m_Name: Item_${i}
--- !u!114 &2
MonoBehaviour:
  m_GameObject: {fileID: 1}
  m_Script: {fileID: 11500000, guid: ${sGuid}, type: 3}
  oldVal: ${i}
`, hex);
    }

    seedCompileRefs(proj, { dataDirFn });

    writeScript(proj, 'Assets/Scripts/ManyHolder.cs', 'using UnityEngine;\npublic class ManyHolder : MonoBehaviour { public int newVal = 1; }\n', sGuid);
    const future = new Date(Date.now() + 5000);
    fs.utimesSync(path.join(proj, 'Assets/Scripts/ManyHolder.cs'), future, future);

    const res = checkCompileRefs(proj, { dataDirFn });
    const hits = res.structured.filter((x) => x.kind === 'removedSerializedField' && x.oldField === 'oldVal');
    assert.equal(hits.length, total, `expected ${total} prefab hits, got ${hits.length}`);
    return `${hits.length}/${total} prefabs checked under bounded LRU`;
  } finally {
    stopRefWatchers(proj);
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} refcheck tests failed` : `✔ ${results.length}/${results.length} refcheck tests passed`);
process.exitCode = failed ? 1 : 0;
