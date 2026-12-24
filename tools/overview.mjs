// C2: tóm tắt project cho agent ở lượt đầu (≤ ~3 KB), đọc thẳng file trên đĩa, không cần Unity (bench C0: khám phá chiếm 37–51% số lượt).
// Gồm: tên / bản Unity, gói đáng chú ý + Input System, scene trong Build Settings + object gốc, assembly (runtime / editor / test) + số script,
// các lớp MonoBehaviour / ScriptableObject chính với vài hàm public, số test, trạng thái Editor nếu đang mở, và gợi ý cách làm một lượt.
// --full: không cắt danh sách.
import fs from 'node:fs';
import path from 'node:path';
import { debugSwallow } from './debug-log.mjs';

const SKIP_DIRS = new Set(['UnityLab', 'LabCode.PsdUiBridge', 'Plugins', 'TextMesh Pro', 'Samples', 'ThirdParty', 'Third Party', 'Editor Default Resources', 'StreamingAssets']);
const read = (f) => { try { return fs.readFileSync(f, 'utf8'); } catch (e) { debugSwallow('overview.read', e); return null; } };
const rel = (root, p) => path.relative(root, p).replace(/\\/g, '/');

function walk(dir, out, depth = 0, skipNames = SKIP_DIRS) {
  let entries;
  try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch (e) { debugSwallow('overview.readdir', e); return; }
  for (const e of entries) {
    if (e.name.startsWith('.') || e.name.endsWith('~')) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) { if (depth === 0 && skipNames.has(e.name)) continue; walk(p, out, depth + 1, skipNames); }
    else if (!/\.meta$/i.test(e.name)) out.push(p);
  }
}

// "project có những file nào": bench C9, 10 / 10 việc agent chạy Get-ChildItem -Recurse Assets ngay sau overview (kết quả bị cắt vì lẫn .meta và
// Assets/UnityLab). Project nhỏ: liệt kê hết theo thư mục; project lớn: đếm theo thư mục cấp một kèm đuôi file nhiều nhất.
const FILES_LISTED = 40;
function filesBlock(root, all, full) {
  if (!all.length) return ['files: none under Assets'];
  const note = 'without .meta, Assets/UnityLab and plugin folders';
  if (all.length <= FILES_LISTED || (full && all.length <= 400)) {
    const byDir = new Map();
    for (const f of all) { const d = rel(root, path.dirname(f)); if (!byDir.has(d)) byDir.set(d, []); byDir.get(d).push(path.basename(f)); }
    return [`files (${all.length}; ${note}):`, ...[...byDir.entries()].sort((a, b) => a[0].localeCompare(b[0])).map(([d, names]) => `  ${d}: ${names.sort().join(', ')}`)];
  }
  const byTop = new Map();
  for (const f of all) {
    const seg = rel(root, f).split('/');
    const top = seg.length > 2 ? seg.slice(0, 2).join('/') : 'Assets';
    if (!byTop.has(top)) byTop.set(top, new Map());
    const ext = path.extname(f).toLowerCase() || '(no ext)';
    byTop.get(top).set(ext, (byTop.get(top).get(ext) || 0) + 1);
  }
  const rows = [...byTop.entries()].map(([d, exts]) => ({ d, n: [...exts.values()].reduce((a, b) => a + b, 0), exts: [...exts.entries()].sort((a, b) => b[1] - a[1]) })).sort((a, b) => b.n - a.n);
  const shown = full ? rows : rows.slice(0, 10);
  return [`files (${all.length}; ${note}; by folder):`,
    ...shown.map((r) => `  ${r.d}: ${r.n} (${r.exts.slice(0, 3).map(([e, c]) => `${e} ${c}`).join(', ')}${r.exts.length > 3 ? ', …' : ''})`),
    ...(shown.length < rows.length ? [`  … +${rows.length - shown.length} more folders (overview --full)`] : [])];
}

// object gốc của một scene: Transform / RectTransform có m_Father {fileID: 0} -> tên GameObject của nó; prefab con gốc ghi kèm "(prefab)"
function sceneRoots(text) {
  const blocks = text.split(/\n(?=--- !u!)/);
  const goName = new Map();
  const rootGoIds = [];
  const prefabRoots = [];
  for (const b of blocks) {
    if (b.startsWith('--- !u!1 ')) {
      const h = /^--- !u!1 &(-?\d+)/.exec(b);
      if (!h) continue;
      const n = /\n\s*m_Name: (.*)/.exec(b);
      if (n) goName.set(h[1], n[1].trim());
    } else if (b.startsWith('--- !u!4 ') || b.startsWith('--- !u!224 ')) {
      if (/^--- !u!(?:4|224) &-?\d+ stripped/.test(b)) continue;
      if (!/\n\s*m_Father: \{fileID: 0\}/.test(b)) continue;
      const g = /\n\s*m_GameObject: \{fileID: (-?\d+)\}/.exec(b);
      if (g) rootGoIds.push(g[1]);
    } else if (b.startsWith('--- !u!1001 ')) {
      if (!/m_TransformParent: \{fileID: 0\}/.test(b)) continue;
      const n = /propertyPath: m_Name\s*\n\s*value: (.*)/.exec(b);
      prefabRoots.push((n ? n[1].trim() : 'prefab instance') + ' (prefab)');
    }
  }
  const roots = [];
  for (const id of rootGoIds) {
    const nm = goName.get(id);
    if (nm !== undefined) roots.push(nm);
  }
  for (const pr of prefabRoots) roots.push(pr);
  return roots;
}

export function projectOverview(project, { full = false, editorStatus = null } = {}) {
  const root = path.resolve(project);
  const lines = [];
  const lim = (arr, n) => (full ? arr : arr.slice(0, n));
  const more = (arr, n) => (!full && arr.length > n ? ` … +${arr.length - n} more (overview --full)` : '');

  const ver = /m_EditorVersion: (\S+)/.exec(read(path.join(root, 'ProjectSettings', 'ProjectVersion.txt')) || '')?.[1] || '?';
  const ps = read(path.join(root, 'ProjectSettings', 'ProjectSettings.asset')) || '';
  const product = /\n\s*productName: (.*)/.exec(ps)?.[1]?.trim() || path.basename(root);
  const inputHandler = /\n\s*activeInputHandler: (\d)/.exec(ps)?.[1];
  const colorSpace = /\n\s*m_ActiveColorSpace: (\d)/.exec(ps)?.[1] === '1' ? 'Linear' : 'Gamma';
  const gs = read(path.join(root, 'ProjectSettings', 'GraphicsSettings.asset')) || '';
  const es = read(path.join(root, 'ProjectSettings', 'EditorSettings.asset')) || '';
  const default2D = /\n\s*m_DefaultBehaviorMode: 1\b/.test(es);

  let deps = {};
  try { deps = JSON.parse(read(path.join(root, 'Packages', 'manifest.json')) || '{}').dependencies || {}; } catch (e) { debugSwallow('overview.manifest', e); }
  const rp = /m_CustomRenderPipeline: \{fileID: [1-9]/.test(gs)
    ? (deps['com.unity.render-pipelines.high-definition'] ? 'HDRP' : deps['com.unity.render-pipelines.universal'] ? 'URP' : 'Custom SRP')
    : 'Built-in';
  lines.push(`# ${product} · Unity ${ver} · ${rel(path.dirname(root), root)} · ${rp}/${colorSpace}${default2D ? '/2D' : ''}`);
  const pk = Object.keys(deps).filter((d) => !d.startsWith('com.unity.modules.') && !/^com\.unity\.(ide|collab|test-framework$|timeline$|visualscripting$|ugui$)/.test(d));
  const inputSys = deps['com.unity.inputsystem'] ? `Input System ${deps['com.unity.inputsystem']}` + (inputHandler === '2' ? ' + old Input (both)' : inputHandler === '1' ? ' only' : '') : 'old Input Manager (UnityEngine.Input)';
  lines.push(`input: ${inputSys} · packages (${pk.length}): ${lim(pk, 10).join(', ')}${more(pk, 10)}`);

  const tm = (read(path.join(root, 'ProjectSettings', 'TagManager.asset')) || '').replace(/\r\n/g, '\n');
  if (tm) {
    const tagSec = /(?:^|\n)[ \t]*tags:\n([\s\S]*?)(?=\n[ \t]*[a-zA-Z]|$)/.exec(tm)?.[1] || '';
    const customTags = [...tagSec.matchAll(/^[ \t]*-[ \t]+(.+)/gm)].map((m) => m[1].trim()).filter(Boolean);
    const layerSec = /(?:^|\n)[ \t]*layers:\n([\s\S]*?)(?=\n[ \t]*[a-zA-Z]|$)/.exec(tm)?.[1] || '';
    const customLayers = [];
    let li = 0;
    for (const m of layerSec.matchAll(/^[ \t]*-(.*)/gm)) {
      const nm = m[1].trim();
      if (li >= 6 && nm) customLayers.push(`${li}:${nm}`);
      li++;
    }
    if (customTags.length || customLayers.length) {
      const parts = [];
      if (customTags.length) parts.push(`tags: ${lim(customTags, 8).join(', ')}${more(customTags, 8)}`);
      if (customLayers.length) parts.push(`layers: ${lim(customLayers, 8).join(', ')}${more(customLayers, 8)}`);
      lines.push(parts.join(' · '));
    }
  }

  const ebs = read(path.join(root, 'ProjectSettings', 'EditorBuildSettings.asset')) || '';
  const scenes = [...ebs.matchAll(/- enabled: (\d)\s*\n\s*path: (.*)/g)].map((m) => ({ on: m[1] === '1', path: m[2].trim() }));
  const sceneTexts = new Map();
  const readScene = (p, cache = true) => {
    if (sceneTexts.has(p)) return sceneTexts.get(p);
    const t = read(path.join(root, p));
    if (cache) sceneTexts.set(p, t);
    return t;
  };
  if (scenes.length) {
    lines.push(`scenes in Build Settings (first = Play start):`);
    for (const s of lim(scenes, 6)) {
      const t = readScene(s.path);
      const roots = t ? sceneRoots(t) : [];
      lines.push(`  ${s.on ? '' : '(off) '}${s.path}: ${lim(roots, 12).join(', ')}${more(roots, 12)}`);
    }
    if (!full && scenes.length > 6) lines.push(`  … +${scenes.length - 6} more scenes`);
  } else lines.push('scenes in Build Settings: none (play needs a scene path)');

  const allFiles = [];
  walk(path.join(root, 'Assets'), allFiles);
  const files = allFiles.filter((f) => /\.(cs|asmdef)$/i.test(f));
  const asmdefs = files.filter((f) => f.endsWith('.asmdef')).map((f) => {
    let j = {}; try { j = JSON.parse((read(f) || '{}').replace(/^\uFEFF/, '')); } catch (e) { debugSwallow('overview.asmdef', e); }
    const refs = (j.references || []).join(' ');
    const test = /TestRunner|UNITY_INCLUDE_TESTS/.test(refs + ' ' + (j.defineConstraints || []).join(' ')) || (j.optionalUnityReferences || []).includes('TestAssemblies');
    const editor = (j.includePlatforms || []).length === 1 && j.includePlatforms[0] === 'Editor';
    return { name: j.name || path.basename(f, '.asmdef'), dir: path.dirname(f), test, editor };
  }).sort((a, b) => b.dir.length - a.dir.length);
  const asmByName = new Map(asmdefs.map((a) => [a.name, a]));
  const scripts = files.filter((f) => f.endsWith('.cs'));
  const asmOf = (f) => asmdefs.find((a) => f.startsWith(a.dir + path.sep))?.name || (/[\\/]Editor[\\/]/.test(f) ? 'Assembly-CSharp-Editor' : 'Assembly-CSharp');
  const counts = new Map();
  for (const f of scripts) counts.set(asmOf(f), (counts.get(asmOf(f)) || 0) + 1);
  const asmLine = [...counts.entries()].sort((a, b) => b[1] - a[1]).map(([n, c]) => {
    const a = asmByName.get(n);
    return `${n} ${c}${a?.test ? ' (tests)' : a?.editor || /Editor$/.test(n) ? ' (editor)' : ''}`;
  });
  lines.push(`assemblies (scripts): ${lim(asmLine, 8).join(' · ')}${more(asmLine, 8)}${scripts.length ? '' : 'none'}`);
  lines.push(...filesBlock(root, allFiles, full));

  // lớp chính: kế thừa MonoBehaviour / ScriptableObject (trực tiếp hoặc qua lớp khác trong project); bỏ Editor / test; lớp có mặt trong
  // scene của Build Settings (theo GUID script) đứng trước, rồi tới assembly runtime lớn nhất (thường là code game)
  const decl = [];
  let testCount = 0;
  for (const f of scripts) {
    const t = read(f) || '';
    testCount += (t.match(/\[(Test|UnityTest)\b/g) || []).length;
    const asm = asmOf(f);
    const a = asmByName.get(asm);
    const skip = a?.test || a?.editor || /Editor$/.test(asm) || /[\\/](Editor|Tests?)[\\/]/.test(f);
    const m = /\bclass\s+(\w+)(?:<[^>]+>)?\s*:\s*([\w.]+)/.exec(t);
    if (!m) continue;
    const pub = skip ? [] : [...t.matchAll(/\n\s*public\s+(?:static\s+|virtual\s+|override\s+|async\s+)*[\w<>\[\],.]+\s+(\w+)\s*\(/g)].map((x) => x[1]).filter((n) => !/^(Awake|Start|Update|OnEnable|OnDisable|OnDestroy|FixedUpdate|LateUpdate|OnValidate)$/.test(n));
    decl.push({ name: m[1], base: m[2].split('.').pop(), file: f, asm, skip, pub: [...new Set(pub)].slice(0, 4) });
  }
  const unityBase = new Set(['MonoBehaviour', 'ScriptableObject', 'NetworkBehaviour', 'StateMachineBehaviour', 'UIBehaviour']);
  const byName = new Map(decl.map((d) => [d.name, d]));
  const isUnity = (d, seen = new Set()) => { if (!d || seen.has(d.name)) return false; seen.add(d.name); return unityBase.has(d.base) || isUnity(byName.get(d.base), seen); };
  // GUID script dùng trong scene Build Settings (không giữ text các scene ngoài top 6 trong RAM)
  const usedGuids = new Set();
  for (const s of scenes) for (const g of (readScene(s.path, false) || '').matchAll(/m_Script: \{fileID: 11500000, guid: ([0-9a-f]{32})/g)) usedGuids.add(g[1]);
  const guidOf = (file) => /\nguid: ([0-9a-f]{32})/.exec('\n' + (read(file + '.meta') || ''))?.[1];
  const biggest = [...counts.entries()].filter(([n]) => { const a = asmByName.get(n); return !(a?.test || a?.editor) && !/Editor$/.test(n); }).sort((a, b) => b[1] - a[1])[0]?.[0];
  const classes = decl.filter((d) => !d.skip && isUnity(d)).map((d) => ({ ...d, inScene: usedGuids.has(guidOf(d.file)), main: d.asm === biggest }));
  classes.sort((a, b) => (b.inScene - a.inScene) || (b.main - a.main) || a.file.localeCompare(b.file));
  if (classes.length) {
    const nScene = classes.filter((c) => c.inScene).length;
    lines.push(`main classes (${classes.length}; ${nScene} used in the build scenes, listed first):`);
    for (const c of lim(classes, 16)) lines.push(`  ${c.name} : ${c.base} · ${rel(root, c.file)}${c.pub.length ? ' · ' + c.pub.join(', ') : ''}`);
    if (!full && classes.length > 16) lines.push(`  … +${classes.length - 16} more (overview --full)`);
  }
  const testAsm = asmdefs.filter((a) => a.test).map((a) => a.name);
  lines.push(`tests: ${testCount} in ${testAsm.length ? testAsm.join(', ') : 'no test assembly (test --init creates one)'}`);
  if (editorStatus) {
    const s = editorStatus;
    const errPreview = s.hasCompileErrors && Array.isArray(s.compileErrors) && s.compileErrors.length
      ? ` — ${s.compileErrors.slice(0, 2).join(' | ').slice(0, 180)}`
      : '';
    lines.push(`Editor: open (${s.batchMode ? 'headless' : 'GUI'}), ${s.isPlaying ? 'in Play' : 'edit mode'}, ${s.hasCompileErrors ? 'HAS COMPILE ERRORS (compile shows them)' + errPreview : 'compiles'}${s.activeScene ? ', scene ' + s.activeScene : ''}`);
  } else lines.push('Editor: not open (the first Unity command starts it headless)');
  lines.push('next: edit .cs + one scenario (play / wait / eval expect / shot) in the same message; scene changes: tree -> get -> set / edit (help edit)');
  return lines.join('\n');
}
