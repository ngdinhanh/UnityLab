// refs.mjs — chỉ mục tham chiếu GUID của project Unity, không cần mở Unity (thay cho grep "res://" của Godot).
// Unity nối asset bằng GUID trong .meta + YAML (scene, prefab, material, ScriptableObject, Animator...), grep tên file không thấy.
//   refs(project, { target, mode: 'users' | 'uses', limit })
//     target: "Assets/UI/btn.png" | GUID 32 ký tự | tên lớp script ("ShopUI": file ShopUI.cs)
//     users: file nào dùng target (scene / prefab: kèm tên GameObject giữ tham chiếu); uses: target dùng những asset nào.
// Cache ở <dataDir>/refs-cache.json (Library/UnityLab) theo giờ sửa + cỡ file: lần đầu quét cả Assets, sau đó chỉ đọc file đổi.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { dataDir } from './client.mjs';
import { debugSwallow } from './debug-log.mjs';

// asset dạng văn bản có thể chứa GUID (YAML của Unity, UI Toolkit, asmdef); file nhị phân (Force Binary) tự bỏ qua
const SCAN = new Set(['.unity', '.prefab', '.asset', '.mat', '.controller', '.overridecontroller', '.anim', '.playable', '.mask', '.spriteatlas',
  '.spriteatlasv2', '.lighting', '.physicmaterial', '.physicsmaterial2d', '.guiskin', '.fontsettings', '.rendertexture', '.mixer', '.shadervariants',
  '.terrainlayer', '.brush', '.signal', '.preset', '.uxml', '.uss', '.tss', '.asmdef', '.asmref', '.flare', '.cubemap', '.giparams',
  '.shadergraph', '.shadersubgraph', '.vfx']);
const GUID_RE = /(?:guid:\s*|guid=|GUID:)([0-9a-fA-F]{32})/g;
const CACHE_VERSION = 3;
const SNIFF_BYTES = 4096;
const SNIFF_BUF = Buffer.allocUnsafe(SNIFF_BYTES);

const BUILTIN_COMPONENT_GUIDS = {
  fe87c0e1cc204ed48ad3b37840f39efc: 'Image',
  '4e29b1a8efbd4b44bb3f3716e73f07ff': 'Button',
  '5f7201a12d95ffc409449d95f23cf332': 'Text',
  '1aa08ab6e0800fa44ae55d278d1423e3': 'ScrollRect',
  '31a19414c41e5ae4aae2af33fee712f6': 'Mask',
  '3312d7739989d2b4e91e6f49d60f11cf': 'RectMask2D',
  '306cc8c2b49d7114eaa3623786fc2126': 'HorizontalLayoutGroup',
  '59f8146938fff824cb5fd77236b75775': 'VerticalLayoutGroup',
  '8a8695521f0d02e499716fee06008813': 'GridLayoutGroup',
  '3245ec927659c4140ac4f8d174035188': 'ContentSizeFitter',
  '67db9e8f0e2ae9c40bc1e2b64352a6b4': 'Slider',
  '9085046f02f69544eb97fd06b6048fe2': 'Toggle',
  '0d0b652f32a2cc243917e4028fa0f046': 'Selectable',
  '76c392e42b5098c458856cdf6ecaaaa1': 'EventSystem',
  '4f231c4fb786f3946a6b90b886c48677': 'StandaloneInputModule',
  f4688fdb7df04437aeb418b961361dc5: 'TextMeshProUGUI',
  '9541d86e2fd84c1d9990edf0852d74ab': 'TextMeshPro',
  '1344c3c82d62a2a41a3576d8abb8e3ea': 'TMP_InputField',
  '7b743370ac3e4ec2a1668f5455a8ef8a': 'TMP_Dropdown',
};

const META_HEAD_BUF = Buffer.allocUnsafe(256);
function readMetaGuid(abs) {
  let head = '';
  let bytesRead = 0;
  let fd;
  try {
    fd = fs.openSync(abs, 'r');
    bytesRead = fs.readSync(fd, META_HEAD_BUF, 0, META_HEAD_BUF.length, 0);
    head = META_HEAD_BUF.toString('utf8', 0, bytesRead);
  } finally {
    if (fd !== undefined) { try { fs.closeSync(fd); } catch { /* */ } }
  }
  const m = /guid: ([0-9a-f]{32})/.exec(head);
  if (m) return m[1];
  if (bytesRead < META_HEAD_BUF.length) return null;
  return /guid: ([0-9a-f]{32})/.exec(fs.readFileSync(abs, 'utf8'))?.[1] || null;
}

const SKIP_REF_DIRS = new Set(['UnityLab', 'LabCode.PsdUiBridge']);

function walk(dir, out, depth = 0) {
  let entries;
  try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return; }
  for (const e of entries) {
    if (e.name.startsWith('.') || e.name.endsWith('~')) continue; // Unity bỏ qua thư mục ẩn / "Tên~"
    if (depth === 0 && SKIP_REF_DIRS.has(e.name)) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) walk(p, out, depth + 1);
    else {
      const lower = e.name.toLowerCase();
      if (lower.endsWith('.meta')) out.push({ abs: p, isMeta: true });
      else if (SCAN.has(path.extname(lower))) out.push({ abs: p, isMeta: false });
    }
  }
}

const rel = (project, p) => path.relative(project, p).split(path.sep).join('/');

// Đọc / cập nhật chỉ mục. -> { guidToPath: Map, pathToGuid: Map, files: { relPath: { guids: {guid: n}, objects?: ... } }, stats }
export function buildIndex(project, { cacheFile } = {}) {
  const t0 = Date.now();
  cacheFile = cacheFile || path.join(dataDir(project), 'refs-cache.json');
  let cache = null;
  try { cache = JSON.parse(fs.readFileSync(cacheFile, 'utf8')); } catch (e) { debugSwallow('refs:read-cache', e); }
  if (cache?.version !== CACHE_VERSION) cache = { version: CACHE_VERSION, metas: {}, files: {} };
  const all = [];
  walk(path.join(project, 'Assets'), all);
  if (fs.existsSync(path.join(project, 'Packages'))) walk(path.join(project, 'Packages'), all);
  const metas = {}, files = {};
  let readMeta = 0, readFiles = 0, bytes = 0;
  for (const { abs, isMeta } of all) {
    const r = rel(project, abs);
    let st;
    try { st = fs.statSync(abs); } catch { continue; }
    const stamp = `${st.mtimeMs}:${st.size}`;
    if (isMeta) {
      const old = cache.metas[r];
      if (old && old.stamp === stamp) { metas[r] = old; continue; }
      metas[r] = { stamp, guid: readMetaGuid(abs) };
      readMeta++;
      continue;
    }
    const old = cache.files[r];
    if (old && old.stamp === stamp) { files[r] = old; continue; }
    // Kiểm tối đa 4 KB đầu để nhận diện file nhị phân (NUL byte) TRƯỚC khi đọc cả file tới 200 MB vào RAM
    let fd;
    let sniffLen = 0;
    try {
      fd = fs.openSync(abs, 'r');
      sniffLen = fs.readSync(fd, SNIFF_BUF, 0, Math.min(SNIFF_BYTES, st.size), 0);
    } catch (e) {
      debugSwallow('refs:sniff-open', e);
      continue;
    } finally {
      if (fd !== undefined) { try { fs.closeSync(fd); } catch { /* */ } }
    }
    readFiles++;
    if (sniffLen > 0 && SNIFF_BUF.subarray(0, sniffLen).includes(0)) {
      bytes += sniffLen;
      files[r] = { stamp, binary: true, guids: {} };
      continue;
    }
    let text;
    if (st.size <= sniffLen) {
      bytes += sniffLen;
      text = SNIFF_BUF.toString('utf8', 0, sniffLen);
    } else {
      const buf = fs.readFileSync(abs);
      bytes += buf.length;
      text = buf.toString('utf8');
    }
    const guids = {};
    for (const m of text.matchAll(GUID_RE)) {
      const g = m[1].toLowerCase();
      guids[g] = (guids[g] || 0) + 1;
    }
    files[r] = { stamp, guids };
  }
  const changed = readMeta + readFiles > 0 || Object.keys(cache.metas).length !== Object.keys(metas).length || Object.keys(cache.files).length !== Object.keys(files).length;
  if (changed) {
    fs.mkdirSync(path.dirname(cacheFile), { recursive: true });
    const tmp = `${cacheFile}.${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify({ version: CACHE_VERSION, metas, files }));
    try { fs.renameSync(tmp, cacheFile); } catch {
      try { fs.writeFileSync(cacheFile, fs.readFileSync(tmp)); } finally { try { fs.unlinkSync(tmp); } catch { /* */ } }
    }
  }
  const guidToPath = new Map(), pathToGuid = new Map();
  for (const [m, v] of Object.entries(metas)) {
    if (!v.guid) continue;
    const asset = m.slice(0, -5);
    guidToPath.set(v.guid, asset);
    pathToGuid.set(asset.toLowerCase(), v.guid);
  }
  return { guidToPath, pathToGuid, files, stats: { ms: Date.now() - t0, metas: Object.keys(metas).length, files: Object.keys(files).length, readMeta, readFiles, mb: +(bytes / 1048576).toFixed(1) } };
}

// target -> { guid, path } (đường dẫn asset, GUID, hoặc tên lớp script = tên file .cs)
function resolveTarget(project, idx, target) {
  const t = String(target || '').trim().replace(/\\/g, '/');
  if (!t) throw new Error('target required: asset path "Assets/...", GUID, or script class name');
  if (/^[0-9a-f]{32}$/i.test(t)) {
    const low = t.toLowerCase();
    return { guid: low, path: idx.guidToPath.get(low) || null };
  }
  const asPath = t.startsWith('Assets/') || t.startsWith('Packages/') ? t : null;
  if (asPath) {
    const g = idx.pathToGuid.get(asPath.toLowerCase());
    if (!g) throw new Error(`${asPath} not found (or its .meta is missing)`);
    return { guid: g, path: idx.guidToPath.get(g) };
  }
  // tên lớp: file <tên>.cs (Unity chỉ ghép MonoBehaviour / ScriptableObject với file trùng tên)
  const hits = [...idx.guidToPath.entries()].filter(([, p]) => p.toLowerCase().endsWith('/' + t.toLowerCase() + '.cs'));
  if (hits.length === 1) return { guid: hits[0][0], path: hits[0][1] };
  if (hits.length > 1) throw new Error(`several ${t}.cs files: ${hits.map(([, p]) => p).join(', ')} (pass a path)`);
  // tên asset bất kỳ không đuôi
  const byName = [...idx.guidToPath.entries()].filter(([, p]) => path.posix.basename(p).replace(/\.[^.]+$/, '').toLowerCase() === t.toLowerCase());
  if (byName.length === 1) return { guid: byName[0][0], path: byName[0][1] };
  if (byName.length > 1) throw new Error(`name ${t} matches several assets: ${byName.slice(0, 10).map(([, p]) => p).join(', ')}${byName.length > 10 ? ' …' : ''} (pass a path)`);
  throw new Error(`asset / script ${t} not found`);
}

// Trong scene / prefab: tên GameObject giữ tham chiếu tới guid (đọc YAML: khối nào chứa guid -> m_GameObject -> m_Name)
const CLASS = { 1: 'GameObject', 4: 'Transform', 224: 'RectTransform', 114: 'MonoBehaviour', 1001: 'PrefabInstance', 23: 'MeshRenderer', 212: 'SpriteRenderer', 95: 'Animator', 82: 'AudioSource' };
function holders(abs, guid, guidToPath = null, max = 8) {
  let text;
  try { text = fs.readFileSync(abs, 'utf8'); } catch { return []; }
  const goNames = new Map();       // goFileID -> m_Name
  const trToGo = new Map();        // transformFileID -> goFileID
  const trParent = new Map();      // transformFileID -> parentTransformFileID
  const goToTr = new Map();        // goFileID -> transformFileID
  const hits = [];
  for (const part of text.split(/\n--- !u!/)) {
    const m = /^(\d+) &(-?\d+)/.exec(part);
    if (!m) continue;
    const cls = Number(m[1]);
    const id = m[2];
    if (cls === 1) {
      const nm = /m_Name: (.*)/.exec(part)?.[1]?.trim();
      if (nm !== undefined) goNames.set(id, nm);
    } else if (cls === 4 || cls === 224) {
      const goId = /m_GameObject: \{fileID: (-?\d+)\}/.exec(part)?.[1];
      const father = /m_Father: \{fileID: (-?\d+)\}/.exec(part)?.[1];
      if (goId) { trToGo.set(id, goId); goToTr.set(goId, id); }
      if (father && father !== '0') trParent.set(id, father);
    }
    if (part.includes(guid)) hits.push({ id, cls, body: part });
  }
  const fullPathOfGo = (goId) => {
    const segs = [];
    let curGo = goId;
    for (let guard = 0; curGo && guard < 24; guard++) {
      const nm = goNames.get(curGo);
      if (nm !== undefined) segs.push(nm);
      const tr = goToTr.get(curGo);
      const pTr = tr ? trParent.get(tr) : null;
      curGo = pTr ? trToGo.get(pTr) : null;
    }
    return segs.length ? segs.reverse().join('/') : (goNames.get(goId) ?? '?');
  };
  const out = [];
  for (const d of hits) {
    let who;
    if (d.cls === 1) who = fullPathOfGo(d.id);
    else if (d.cls === 1001) {
      const name = /propertyPath: m_Name\s+value: (.*)/.exec(d.body)?.[1]?.trim();
      who = `prefab instance${name ? ' ' + name : ''}`;
    } else {
      const go = /m_GameObject: \{fileID: (-?\d+)\}/.exec(d.body)?.[1];
      const name = go ? fullPathOfGo(go) : '?';
      let compLabel = CLASS[d.cls] ?? 'class ' + d.cls;
      let suffix = '';
      if (d.cls === 114) {
        const scGuid = /m_Script:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-f]{32})/i.exec(d.body)?.[1]?.toLowerCase();
        const scPath = scGuid && guidToPath ? guidToPath.get(scGuid) : null;
        const scName = scPath ? path.posix.basename(scPath, '.cs') : (scGuid ? (BUILTIN_COMPONENT_GUIDS[scGuid] || '') : '');
        const fieldM = new RegExp(`\\n\\s*([A-Za-z_]\\w*):\\s*\\{[^\\n}]*guid:\\s*${guid}`, 'i').exec(d.body);
        const fieldName = fieldM && fieldM[1] !== 'm_Script' ? fieldM[1] : '';
        if (fieldName) suffix = ` [${scName ? scName + '.' : ''}${fieldName}]`;
        else if (scName && scGuid !== guid) suffix = ` [${scName}]`;
      }
      who = `${name} (${compLabel})${suffix}`;
    }
    if (who && !out.includes(who)) out.push(who);
    if (out.length >= max) { out.push('…'); break; }
  }
  return out;
}

export function refs(project, { target, mode = 'users', limit = 100, cacheFile } = {}) {
  const idx = buildIndex(project, { cacheFile });
  const tgt = resolveTarget(project, idx, target);
  const res = { ok: true, target: tgt.path || tgt.guid, guid: tgt.guid, mode, index: idx.stats };
  if (mode === 'uses') {
    const f = idx.files[tgt.path];
    if (!f) throw new Error(`${tgt.path} is not a text asset that holds references (scene, prefab, material, .asset...)`);
    const allItems = Object.entries(f.guids).filter(([g]) => g !== tgt.guid)
      .map(([g, n]) => ({ path: idx.guidToPath.get(g) || null, guid: g, count: n }))
      .sort((a, b) => (a.path === null) - (b.path === null) || (a.path || '').localeCompare(b.path || ''));
    res.total = allItems.length;
    res.missing = allItems.filter((x) => !x.path).length; // GUID không có .meta trong Assets: asset của package / Unity, hoặc đã xóa
    res.items = allItems.slice(0, limit);
    return res;
  }
  const users = [];
  for (const [p, f] of Object.entries(idx.files)) {
    const n = f.guids[tgt.guid];
    if (!n || p === tgt.path) continue;
    users.push({ path: p, count: n });
  }
  users.sort((a, b) => a.path.localeCompare(b.path));
  res.total = users.length;
  res.items = users.slice(0, limit).map((u) => /\.(unity|prefab)$/i.test(u.path) ? { ...u, objects: holders(path.join(project, u.path), tgt.guid, idx.guidToPath) } : u);
  return res;
}

export function refsSummary(r) {
  const s = r.index;
  const totalUses = r.total ?? r.items.length;
  const head = r.mode === 'uses'
    ? `${r.target} uses ${totalUses} assets${totalUses > r.items.length ? ` (showing ${r.items.length})` : ''}${r.missing ? ` (${r.missing} GUIDs not in Assets: package / builtin / deleted)` : ''}`
    : `${r.total} files use ${r.target}${r.total > r.items.length ? ` (showing ${r.items.length})` : ''}`;
  const lines = [head];
  for (const it of r.items) {
    if (r.mode === 'uses') lines.push(`  ${it.path ?? '(missing) ' + it.guid}${it.count > 1 ? ` ×${it.count}` : ''}`);
    else lines.push(`  ${it.path}${it.count > 1 ? ` ×${it.count}` : ''}${it.objects?.length ? ' › ' + it.objects.join(', ') : ''}`);
  }
  lines.push(`-- index: ${s.files} files, ${s.metas} .meta; reread ${s.readFiles} files (${s.mb} MB) + ${s.readMeta} .meta; ${s.ms} ms`);
  return lines;
}
