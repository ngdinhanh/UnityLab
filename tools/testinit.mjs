// testinit.mjs — thiết lập Unity Test Framework chuẩn cho game (`test --init` / MCP `unity_test {init: true}`):
// - Thêm `com.unity.test-framework` vào Packages/manifest.json nếu thiếu (CompileWatch tự Client.Resolve khi compile).
// - Tạo assembly test EditMode chuẩn (+ PlayMode nếu có --play) kèm một test mẫu chạy qua ngay.
// - Nếu code game chưa có .asmdef (nằm ở Assembly-CSharp): cảnh báo rõ và CHỈ tạo .asmdef cho game khi có --game-asmdef <thư mục>.
import fs from 'node:fs';
import path from 'node:path';
import { readJson, norm, isUnityProject, status, compile, compileSummary, runTests } from './client.mjs';
import { debugSwallow } from './debug-log.mjs';

const SKIP = new Set(['UnityLab', 'LabCode.PsdUiBridge', '__BridgeSelfTest']);

function unityVer(project) {
  try {
    const txt = fs.readFileSync(path.join(project, 'ProjectSettings', 'ProjectVersion.txt'), 'utf8');
    return txt.match(/m_EditorVersion:\s*(\S+)/)?.[1] || '6000.0.0f1';
  } catch (e) { debugSwallow('testinit:unity-ver', e); return '6000.0.0f1'; }
}

function sanitizeAsmName(raw, fallback = 'Game') {
  const cleaned = String(raw || '').replace(/[^A-Za-z0-9_.]+/g, '').replace(/^[0-9.]+|\.+$/g, '');
  return cleaned || fallback;
}

function uniqueName(base, taken) {
  if (!taken.has(base)) return base;
  for (let i = 2; ; i++) {
    const cand = `${base}${i}`;
    if (!taken.has(cand)) return cand;
  }
}

function relSlash(project, abs) {
  return path.relative(project, abs).split(path.sep).join('/');
}

function normalizeAssetsSubdir(project, input) {
  const clean = String(input).trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
  const rel = clean === 'Assets' || clean.startsWith('Assets/') ? clean : `Assets/${clean}`;
  const abs = norm(path.join(project, rel));
  const assetsAbs = norm(path.join(project, 'Assets'));
  if (abs !== assetsAbs && !abs.toLowerCase().startsWith(assetsAbs.toLowerCase() + path.sep)) {
    throw new Error(`--game-asmdef must be inside Assets/ (got "${input}")`);
  }
  if (/^Assets\/(UnityLab|LabCode\.PsdUiBridge)(\/|$)/i.test(rel)) {
    throw new Error(`Cannot place a game .asmdef inside bridge folder ${rel}`);
  }
  return { rel, abs };
}

// Quét Assets/ tìm toàn bộ .asmdef và các thư mục chứa script runtime chưa thuộc .asmdef nào (Assembly-CSharp)
function scanAssets(project, { includeSelfTest = false } = {}) {
  const assetsDir = path.join(project, 'Assets');
  const runtimeAsms = [];
  const editTestAsms = [];
  const playTestAsms = [];
  const allAsmNames = new Set();
  const looseScriptDirs = new Set();

  function walk(dir, inEditorFolder) {
    if (!fs.existsSync(dir)) return;
    let entries = [];
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch (e) { debugSwallow('testinit:readdir', e); return; }

    // Thư mục này có .asmdef không? Nếu có thì toàn bộ cây con thuộc về assembly đó.
    const asmFile = entries.find((e) => e.isFile() && e.name.toLowerCase().endsWith('.asmdef'));
    if (asmFile) {
      const full = path.join(dir, asmFile.name);
      const j = readJson(full, {});
      const name = j.name || path.basename(asmFile.name, '.asmdef');
      allAsmNames.add(name);
      const refs = j.references || [];
      const defs = j.defineConstraints || [];
      const inc = j.includePlatforms || [];
      const isTest = refs.includes('UnityEngine.TestRunner') || defs.includes('UNITY_INCLUDE_TESTS');
      const editorOnly = Array.isArray(inc) && inc.length === 1 && inc[0] === 'Editor';
      const info = { name, file: full, rel: relSlash(project, full), dir, dirRel: relSlash(project, dir), json: j };
      if (isTest) {
        if (editorOnly) editTestAsms.push(info);
        else playTestAsms.push(info);
      } else if (!editorOnly) {
        runtimeAsms.push(info);
      }
      return;
    }

    const hasCs = entries.some((e) => e.isFile() && e.name.toLowerCase().endsWith('.cs'));
    if (hasCs && !inEditorFolder) {
      looseScriptDirs.add(relSlash(project, dir));
    }

    for (const e of entries) {
      if (!e.isDirectory() || e.name.startsWith('.')) continue;
      if (dir === assetsDir && SKIP.has(e.name) && !(includeSelfTest && e.name === '__BridgeSelfTest')) continue;
      walk(path.join(dir, e.name), inEditorFolder || /^editor$/i.test(e.name));
    }
  }

  walk(assetsDir, false);
  return { runtimeAsms, editTestAsms, playTestAsms, allAsmNames, looseScriptDirs: [...looseScriptDirs].sort() };
}

function ensureTestPackage(project) {
  const file = path.join(project, 'Packages', 'manifest.json');
  if (!fs.existsSync(file)) return null;
  const text = fs.readFileSync(file, 'utf8');
  const m = JSON.parse(text.replace(/^\uFEFF/, ''));
  m.dependencies ??= {};
  if (m.dependencies['com.unity.test-framework']) {
    return { added: false, version: m.dependencies['com.unity.test-framework'] };
  }
  const lock = readJson(path.join(project, 'Packages', 'packages-lock.json'), {});
  const [maj] = unityVer(project).split('.').map((n) => parseInt(n, 10));
  const version = lock.dependencies?.['com.unity.test-framework']?.version || (maj >= 6000 ? '1.6.0' : '1.3.9');
  m.dependencies['com.unity.test-framework'] = version;
  const indent = /\n( +|\t)"/.exec(text)?.[1] || '  ';
  fs.writeFileSync(file, JSON.stringify(m, null, indent) + (text.endsWith('\n') ? '\n' : ''));
  return { added: true, version };
}

function hasCsFiles(dir) {
  if (!fs.existsSync(dir)) return false;
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    if (e.isFile() && e.name.toLowerCase().endsWith('.cs')) return true;
    if (e.isDirectory() && hasCsFiles(path.join(dir, e.name))) return true;
  }
  return false;
}

function addRefsToAsmdef(asmInfo, toAdd) {
  if (!toAdd.length) return false;
  const j = readJson(asmInfo.file, asmInfo.json || {});
  j.references = Array.isArray(j.references) ? [...j.references] : [];
  let changed = false;
  for (const r of toAdd) {
    if (!j.references.includes(r)) {
      j.references.unshift(r);
      changed = true;
    }
  }
  if (changed) fs.writeFileSync(asmInfo.file, JSON.stringify(j, null, 2) + '\n');
  return changed;
}

export async function initTests(project, { play = false, gameAsmdef, dir, runSample = true } = {}) {
  if (!isUnityProject(project)) throw new Error(`${project} is not a Unity project`);
  const inSelfTest = [gameAsmdef, dir].some((x) => typeof x === 'string' && /__BridgeSelfTest/.test(x));
  const pkg = ensureTestPackage(project);
  const manifest = readJson(path.join(project, 'Packages', 'manifest.json'), { dependencies: {} });
  const hasUgui = !!manifest.dependencies?.['com.unity.ugui'];

  let scan = scanAssets(project, { includeSelfTest: inSelfTest });
  const created = [];
  const updated = [];
  const warnings = [];
  let gameAsmInfo = null;

  // Chỉ tạo .asmdef cho code game khi người dùng / agent truyền rõ --game-asmdef <thư mục>
  if (gameAsmdef) {
    const target = normalizeAssetsSubdir(project, gameAsmdef);
    fs.mkdirSync(target.abs, { recursive: true });
    const existingFile = fs.readdirSync(target.abs).find((f) => f.toLowerCase().endsWith('.asmdef'));
    if (existingFile) {
      const full = path.join(target.abs, existingFile);
      const j = readJson(full, {});
      gameAsmInfo = { name: j.name || path.basename(existingFile, '.asmdef'), rel: relSlash(project, full), existed: true };
    } else {
      const leaf = path.basename(target.abs);
      const preferred = /^scripts?$|^assets$/i.test(leaf) ? 'Game' : sanitizeAsmName(leaf, 'Game');
      const asmName = uniqueName(preferred, scan.allAsmNames);
      const asmPath = path.join(target.abs, `${asmName}.asmdef`);
      const body = {
        name: asmName,
        references: hasUgui ? ['UnityEngine.UI'] : [],
        autoReferenced: true,
      };
      fs.writeFileSync(asmPath, JSON.stringify(body, null, 2) + '\n');
      const rel = relSlash(project, asmPath);
      created.push(rel);
      gameAsmInfo = { name: asmName, rel, existed: false };
    }
    scan = scanAssets(project, { includeSelfTest: inSelfTest });
  }

  // Cảnh báo rõ nếu có code game nằm ngoài .asmdef (Assembly-CSharp) hoặc chưa có game .asmdef nào
  if (scan.looseScriptDirs.length > 0) {
    const suggested = scan.looseScriptDirs[0];
    warnings.push(
      `Game scripts without an .asmdef were found in ${scan.looseScriptDirs.slice(0, 3).join(', ')}${scan.looseScriptDirs.length > 3 ? '…' : ''} (compiled into Assembly-CSharp). ` +
      `Unity test assemblies cannot reference Assembly-CSharp, so tests cannot access those classes yet. ` +
      `To create a game .asmdef there, run: node tools/unitylab.mjs test --init --game-asmdef ${suggested} (MCP: unity_test {init: true, gameAsmdef: "${suggested}"})`
    );
  } else if (scan.runtimeAsms.length === 0) {
    warnings.push(
      'No game .asmdef exists yet (scripts without an .asmdef compile into Assembly-CSharp, which test assemblies cannot reference). ' +
      'When you add game scripts, create a game .asmdef explicitly with: node tools/unitylab.mjs test --init --game-asmdef Assets/Scripts (MCP: unity_test {init: true, gameAsmdef: "Assets/Scripts"})'
    );
  }

  const explicitDir = dir ? normalizeAssetsSubdir(project, dir) : null;
  const refsForNewTest = gameAsmInfo
    ? [gameAsmInfo.name]
    : scan.runtimeAsms.map((a) => a.name);

  // 1. Assembly EditMode test
  let editAsm = explicitDir
    ? scan.editTestAsms.find((a) => norm(a.dir).toLowerCase() === explicitDir.abs.toLowerCase())
    : scan.editTestAsms[0];

  if (editAsm) {
    if (gameAsmInfo && addRefsToAsmdef(editAsm, [gameAsmInfo.name])) {
      updated.push(`${editAsm.rel} (+ref ${gameAsmInfo.name})`);
    }
    if (!hasCsFiles(editAsm.dir)) {
      const sampleFile = path.join(editAsm.dir, 'EditModeSampleTests.cs');
      fs.writeFileSync(sampleFile, sampleEditModeCs());
      created.push(relSlash(project, sampleFile));
    }
  } else {
    let editDirAbs;
    if (explicitDir) editDirAbs = explicitDir.abs;
    else {
      const cand = path.join(project, 'Assets', 'Tests');
      const occupied = fs.existsSync(cand) && fs.readdirSync(cand).some((f) => /\.(cs|asmdef)$/i.test(f));
      editDirAbs = occupied ? path.join(project, 'Assets', 'Tests', 'EditMode') : cand;
    }
    fs.mkdirSync(editDirAbs, { recursive: true });
    const base = gameAsmInfo ? `${gameAsmInfo.name}.Tests`
      : scan.runtimeAsms.length === 1 ? `${scan.runtimeAsms[0].name}.Tests` : 'Game.Tests';
    const editAsmName = uniqueName(sanitizeAsmName(base, 'Game.Tests'), scan.allAsmNames);
    scan.allAsmNames.add(editAsmName);
    const asmFile = path.join(editDirAbs, `${editAsmName}.asmdef`);
    const asmBody = {
      name: editAsmName,
      references: [...new Set([...refsForNewTest, 'UnityEngine.TestRunner', 'UnityEditor.TestRunner'])],
      includePlatforms: ['Editor'],
      overrideReferences: true,
      precompiledReferences: ['nunit.framework.dll'],
      autoReferenced: false,
      defineConstraints: ['UNITY_INCLUDE_TESTS'],
    };
    fs.writeFileSync(asmFile, JSON.stringify(asmBody, null, 2) + '\n');
    created.push(relSlash(project, asmFile));
    if (!hasCsFiles(editDirAbs)) {
      const sampleFile = path.join(editDirAbs, 'EditModeSampleTests.cs');
      fs.writeFileSync(sampleFile, sampleEditModeCs());
      created.push(relSlash(project, sampleFile));
    }
    editAsm = { name: editAsmName, file: asmFile, rel: relSlash(project, asmFile), dir: editDirAbs };
  }

  // 2. Assembly PlayMode test (khi có --play)
  let playAsm = null;
  if (play) {
    const playTargetDir = explicitDir ? path.join(explicitDir.abs, 'PlayMode') : path.join(project, 'Assets', 'Tests', 'PlayMode');
    playAsm = explicitDir
      ? scan.playTestAsms.find((a) => norm(a.dir).toLowerCase() === norm(playTargetDir).toLowerCase())
      : scan.playTestAsms[0];
    if (playAsm) {
      if (gameAsmInfo && addRefsToAsmdef(playAsm, [gameAsmInfo.name])) {
        updated.push(`${playAsm.rel} (+ref ${gameAsmInfo.name})`);
      }
      if (!hasCsFiles(playAsm.dir)) {
        const sampleFile = path.join(playAsm.dir, 'PlayModeSampleTests.cs');
        fs.writeFileSync(sampleFile, samplePlayModeCs());
        created.push(relSlash(project, sampleFile));
      }
    } else {
      fs.mkdirSync(playTargetDir, { recursive: true });
      const base = gameAsmInfo ? `${gameAsmInfo.name}.PlayTests`
        : scan.runtimeAsms.length === 1 ? `${scan.runtimeAsms[0].name}.PlayTests` : 'Game.PlayTests';
      const playAsmName = uniqueName(sanitizeAsmName(base, 'Game.PlayTests'), scan.allAsmNames);
      scan.allAsmNames.add(playAsmName);
      const asmFile = path.join(playTargetDir, `${playAsmName}.asmdef`);
      const asmBody = {
        name: playAsmName,
        references: [...new Set([...refsForNewTest, 'UnityEngine.TestRunner'])],
        includePlatforms: [],
        excludePlatforms: [],
        overrideReferences: true,
        precompiledReferences: ['nunit.framework.dll'],
        autoReferenced: false,
        defineConstraints: ['UNITY_INCLUDE_TESTS'],
      };
      fs.writeFileSync(asmFile, JSON.stringify(asmBody, null, 2) + '\n');
      created.push(relSlash(project, asmFile));
      if (!hasCsFiles(playTargetDir)) {
        const sampleFile = path.join(playTargetDir, 'PlayModeSampleTests.cs');
        fs.writeFileSync(sampleFile, samplePlayModeCs());
        created.push(relSlash(project, sampleFile));
      }
      playAsm = { name: playAsmName, file: asmFile, rel: relSlash(project, asmFile), dir: playTargetDir };
    }
  }

  // Nếu Editor đang mở: biên dịch đủ ngay (CompileWatch tự Client.Resolve nếu vừa thêm gói vào manifest.json) và chạy thử test mẫu
  let compiled = null;
  let sampleRun = null;
  const st = await status(project, 3000);
  if (st?.codeVersion) {
    if (pkg?.added || created.length || updated.length) {
      compiled = await compile(project, { hot: false, wait: true, timeoutMs: 300000 });
      if (!compiled.ok) {
        return {
          ok: false,
          init: true,
          error: 'Compile after test --init failed',
          errors: compiled.errors || [],
          package: pkg,
          created,
          updated,
          warnings,
        };
      }
    }
    if (runSample && !st.isPlaying && editAsm?.name) {
      sampleRun = await runTests(project, { mode: 'edit', assembly: editAsm.name, timeoutMs: 120000 });
    }
  }

  return {
    ok: sampleRun ? sampleRun.ok !== false && !(sampleRun.failed > 0) : true,
    init: true,
    package: pkg,
    editAssembly: editAsm ? { name: editAsm.name, path: editAsm.rel } : null,
    playAssembly: playAsm ? { name: playAsm.name, path: playAsm.rel } : null,
    gameAssembly: gameAsmInfo,
    created,
    updated,
    warnings,
    compiled: compiled ? { ms: compiled.ms } : null,
    sampleRun: sampleRun ? { total: sampleRun.total, passed: sampleRun.passed, failed: sampleRun.failed, ms: sampleRun.ms, error: sampleRun.error } : null,
  };
}

function sampleEditModeCs() {
  return [
    'using NUnit.Framework;',
    '',
    'public class EditModeSampleTests',
    '{',
    '    // EditMode tests run directly in the Editor without entering Play: Awake / Start / Update are NOT called automatically.',
    '    // Instantiate objects or plain C# classes, call Init / Tick methods directly, and destroy created GameObjects in [TearDown].',
    '    [Test]',
    '    public void SampleEditModePass()',
    '    {',
    '        Assert.AreEqual(2, 1 + 1);',
    '    }',
    '}',
    '',
  ].join('\n');
}

function samplePlayModeCs() {
  return [
    'using System.Collections;',
    'using NUnit.Framework;',
    'using UnityEngine.TestTools;',
    '',
    'public class PlayModeSampleTests',
    '{',
    '    [UnityTest]',
    '    public IEnumerator SamplePlayModePass()',
    '    {',
    '        yield return null;',
    '        Assert.Pass();',
    '    }',
    '}',
    '',
  ].join('\n');
}

export function initTestsSummary(r) {
  if (!r || r.ok === false) {
    const lines = [`✘ ${r?.error || r?.sampleRun?.error || 'test --init failed'}`];
    for (const e of r?.errors || []) lines.push('  ' + e);
    return lines;
  }
  const pkgNote = r.package?.added
    ? `added com.unity.test-framework@${r.package.version} to Packages/manifest.json`
    : `com.unity.test-framework@${r.package?.version || '?'} present`;
  const lines = [
    `✔ test --init ready · ${pkgNote}${r.compiled ? ` · compiled in ${r.compiled.ms} ms` : ''}` +
      (r.sampleRun && r.sampleRun.total !== undefined ? ` · verified EditMode (${r.sampleRun.passed}/${r.sampleRun.total} passed in ${r.sampleRun.ms} ms)` : ''),
  ];
  if (r.created?.length) lines.push(`  created: ${r.created.join(', ')}`);
  if (r.updated?.length) lines.push(`  updated: ${r.updated.join(', ')}`);
  if (r.editAssembly) lines.push(`  EditMode assembly: ${r.editAssembly.name} (${r.editAssembly.path})`);
  if (r.playAssembly) lines.push(`  PlayMode assembly: ${r.playAssembly.name} (${r.playAssembly.path})`);
  lines.push('  note: EditMode tests do not call Awake / Start / Update automatically — call Init / Tick methods directly (or use --play for PlayMode [UnityTest]).');
  for (const w of r.warnings || []) lines.push(`  ⚠ ${w}`);
  if (!r.sampleRun) lines.push('  Editor is closed: run "up" (or MCP unity_test) to compile and run tests.');
  return lines;
}
