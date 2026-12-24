// newproject.mjs — tạo game Unity mới từ project mẫu đã làm ấm (%LOCALAPPDATA%\UnityLab\templates\<UnityVersion>)
// và bản dự phòng (spares\<UnityVersion>, đã mở Unity 1 lần để Windows Defender / Bee ổn định file trên ổ đĩa).
// Lần đầu cho mỗi bản Unity dựng mẫu (~60 s); các lần sau đổi tên bản dự phòng + mở (~11–14 s) rồi dựng lại bản dự phòng ở nền.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawnSync, execFileSync } from 'node:child_process';
import { ROOT, INSTALLS, readJson, norm, isUnityProject, call, status, unityUp, unityDown, evaluate, hotWarm, hotPost, rememberHotToken, kickBackgroundWarm } from './client.mjs';
import { listProcesses, labConfig, canAutoOpenSpare, MIN_OPEN_SPARE_FREE_BYTES, readOpenSpares, updateOpenSpares, claimProcess } from './lab.mjs';
import { updateJson, evictStale } from './state-file.mjs';
import { spawnOutsideAsync } from './spawn-outside.mjs';
import { releaseDir } from './releases.mjs';
import { writeAgentDocs, LAUNCHERS, real } from './agent-docs.mjs';
import { stopRefWatchers } from './refcheck.mjs';
import { removeManagedDirSync, findOrphanWorkersUnderRoots, stopProjectImportWorkers, queryUnityProcesses, killVerified, hotPatchExpect, writeOwnerMark, isClaimedDir, readOwnerMark, OWNER_FILE } from './orphan-workers.mjs';
import { debugSwallow } from './debug-log.mjs';

const TEMPLATE_SCHEMA = 2;
const MIN_UNITY = [2021, 3];
const NOT_COPIED = new Set(['package.json', 'package.json.meta', 'Tools', 'Tools.meta']);
const MARKER = path.join('Editor', 'UnityLabVersion.cs');
const PROTECTED_DLL = path.join('Editor', 'UnityLab.Editor.dll');
const RUNTIME_FILES = ['port.json', 'bridge.json', 'token.txt', 'hotpatch.json', 'hotpatch.lock', 'hotpatch.log', 'watch.json', 'unity-batch.log', 'spare-warming.flag', 'project-path.txt', 'bg-compile.json'];
const RUNTIME_DIRS = ['hotpatch-base'];

// 15 gói/module cốt lõi giữ trong manifest.json (Unity đăng ký tổng 17 gói tính cả phụ thuộc bắc cầu; Unity < 2023.2 giữ thêm textmeshpro):
// hạ từ 40 gói đăng ký mặc định xuống 17 gói, tiết kiệm ~0,6–0,9 s mỗi lần mở Editor mà vẫn đủ 2D / 3D / UI / Test / bridge.
export const TRIMMED_TEMPLATE_PACKAGES = [
  'com.unity.ugui',
  'com.unity.test-framework',
  'com.unity.modules.animation',
  'com.unity.modules.audio',
  'com.unity.modules.imageconversion',
  'com.unity.modules.imgui',
  'com.unity.modules.jsonserialize',
  'com.unity.modules.particlesystem',
  'com.unity.modules.physics',
  'com.unity.modules.physics2d',
  'com.unity.modules.screencapture',
  'com.unity.modules.tilemap',
  'com.unity.modules.ui',
  'com.unity.modules.uielements',
  'com.unity.modules.unitywebrequest',
];

const templateVariantKey = (unityVer, fullPackages = false, isProtected = false) => {
  const base = fullPackages ? `${unityVer}-full` : `${unityVer}-s${TEMPLATE_SCHEMA}`;
  return isProtected ? `${base}-prot` : base;
};

const now = () => Number(process.hrtime.bigint()) / 1e6;
const localBase = () => process.env.UNITYLAB_HOME || path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'UnityLab');
export const templatesRoot = () => path.join(localBase(), 'templates');
export const sparesRoot = () => path.join(localBase(), 'spares');

function writeJson(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, JSON.stringify(value, null, 2) + '\n');
}

function isLink(p) {
  try { return fs.lstatSync(p).isSymbolicLink(); } catch { return false; }
}

function pidAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

function unityVersionOk(v) {
  const [maj, min] = String(v).split('.').map((n) => parseInt(n, 10));
  return maj > MIN_UNITY[0] || (maj === MIN_UNITY[0] && min >= MIN_UNITY[1]);
}

// Dò Unity.exe và phiên bản khi chưa có project (ưu tiên tham số --unity -> UNITY_EXE -> bản mới nhất trong Unity Hub)
export function findUnityEditor(preferred) {
  const minStr = `${MIN_UNITY[0]}.${MIN_UNITY[1]}`;
  if (preferred && fs.existsSync(preferred) && /\.exe$/i.test(preferred)) {
    const exe = norm(preferred);
    const ver = path.basename(path.dirname(path.dirname(exe)));
    if (/^\d+\.\d+/.test(ver) && !unityVersionOk(ver)) {
      throw new Error(`Unity ${ver} is not supported (minimum required: Unity ${minStr})`);
    }
    return { exe, version: /^\d+\.\d+/.test(ver) ? ver : 'unknown' };
  }
  if (preferred && /^\d+\.\d+/.test(preferred) && !unityVersionOk(preferred)) {
    throw new Error(`Unity ${preferred} is not supported (minimum required: Unity ${minStr})`);
  }
  if (!preferred && process.env.UNITY_EXE && fs.existsSync(process.env.UNITY_EXE)) {
    const exe = norm(process.env.UNITY_EXE);
    const ver = path.basename(path.dirname(path.dirname(exe)));
    if (!/^\d+\.\d+/.test(ver) || unityVersionOk(ver)) {
      return { exe, version: /^\d+\.\d+/.test(ver) ? ver : 'unknown' };
    }
  }
  const hub = path.join(process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming'), 'UnityHub');
  const roots = [];
  const secondary = readJson(path.join(hub, 'secondaryInstallPath.json'), '');
  if (typeof secondary === 'string' && secondary) roots.push(secondary);
  roots.push('C:\\Program Files\\Unity\\Hub\\Editor');

  const found = new Map();
  for (const r of roots) {
    if (!fs.existsSync(r)) continue;
    for (const e of fs.readdirSync(r, { withFileTypes: true })) {
      if (!e.isDirectory() || !/^\d+\.\d+\./.test(e.name) || !unityVersionOk(e.name)) continue;
      const exe = path.join(r, e.name, 'Editor', 'Unity.exe');
      if (fs.existsSync(exe) && !found.has(e.name)) found.set(e.name, exe);
    }
  }
  for (const e of readJson(path.join(hub, 'editors-v2.json'), {}).data || []) {
    if (!e.version || !unityVersionOk(e.version) || found.has(e.version)) continue;
    const loc = [].concat(e.location || [])[0];
    if (loc && fs.existsSync(loc)) found.set(e.version, loc);
  }
  if (preferred) {
    const exe = found.get(preferred);
    if (!exe) throw new Error(`Unity ${preferred} not found (installed: ${[...found.keys()].join(', ') || 'none'})`);
    return { exe, version: preferred };
  }
  const versions = [...found.keys()].sort((a, b) => a.localeCompare(b, undefined, { numeric: true }));
  if (!versions.length) {
    const minStr = `${MIN_UNITY[0]}.${MIN_UNITY[1]}`;
    throw new Error(`No Unity Editor (>= ${minStr}) found. Install Unity via Unity Hub, pass --unity <version|Unity.exe>, or set UNITY_EXE.`);
  }
  const best = versions[versions.length - 1];
  return { exe: found.get(best), version: best };
}

function hasBridgeFiles(dir) {
  return !!dir && (fs.existsSync(path.join(dir, MARKER)) || fs.existsSync(path.join(dir, PROTECTED_DLL)));
}

function isProtectedBridgeDir(dir) {
  return !!dir && fs.existsSync(path.join(dir, PROTECTED_DLL)) && !fs.existsSync(path.join(dir, MARKER));
}

function readBridgeVer(dir) {
  const cs = path.join(dir, MARKER);
  if (fs.existsSync(cs)) return fs.readFileSync(cs, 'utf8').match(/Version = "([^"]*)"/)?.[1] || '?';
  for (const f of [path.join(dir, 'version.txt'), path.join(ROOT, 'version.txt')]) {
    if (fs.existsSync(f)) return fs.readFileSync(f, 'utf8').trim() || '?';
  }
  return readJson(path.join(ROOT, 'unity-package', 'package.json'), {}).version || '?';
}

function findCallerProjectBridge() {
  const candidates = [];
  if (process.env.UNITY_PROJECT) candidates.push(norm(process.env.UNITY_PROJECT));
  for (let d = norm(process.cwd()); ; d = path.dirname(d)) {
    if (isUnityProject(d)) { candidates.push(d); break; }
    if (path.dirname(d) === d) break;
  }
  for (const proj of candidates) {
    const ul = path.join(proj, 'Assets', 'UnityLab');
    if (hasBridgeFiles(ul)) return ul;
  }
  return null;
}

// Nguồn cài bridge (repo: unity-package / current / releases; gói công cụ: bridge/ đi kèm hoặc Assets/UnityLab của project đang gọi)
export function resolveBridge({ dev = false, pin, bridgeDir = null } = {}) {
  const pkgSrc = path.join(ROOT, 'unity-package');
  const curLink = path.join(ROOT, 'current');
  const relDir = path.join(ROOT, 'releases');
  const bundledBridge = path.join(ROOT, 'bridge');
  let src = null, channel = 'package';
  if (bridgeDir && hasBridgeFiles(bridgeDir)) {
    src = bridgeDir;
    channel = isProtectedBridgeDir(src) ? 'protected' : 'custom';
  } else if (dev && hasBridgeFiles(pkgSrc)) {
    src = pkgSrc;
    channel = 'dev';
  } else if (pin) {
    try { src = releaseDir(ROOT, pin); } catch { src = path.join(relDir, pin); } // bản cũ: lấy lại từ tag git
    channel = `pin:${pin}`;
  } else if (isLink(curLink) && hasBridgeFiles(fs.realpathSync(curLink))) {
    src = fs.realpathSync(curLink);
    channel = 'current';
  } else {
    const rels = fs.existsSync(relDir) ? fs.readdirSync(relDir).filter((v) => /^\d+\.\d+\.\d+/.test(v)).sort((a, b) => a.localeCompare(b, undefined, { numeric: true })) : [];
    const latestRel = rels.length ? path.join(relDir, rels[rels.length - 1]) : null;
    if (latestRel && hasBridgeFiles(latestRel)) {
      src = latestRel;
      channel = 'current';
    } else if (hasBridgeFiles(pkgSrc)) {
      src = pkgSrc;
      channel = 'dev';
    } else if (hasBridgeFiles(bundledBridge)) {
      src = bundledBridge;
      channel = isProtectedBridgeDir(bundledBridge) ? 'package-protected' : 'package';
    } else {
      const fromProj = findCallerProjectBridge();
      if (fromProj) {
        src = fromProj;
        channel = isProtectedBridgeDir(fromProj) ? 'package-protected' : 'package';
      }
    }
  }
  if (!src || !hasBridgeFiles(src)) {
    throw new Error(`Bridge files not found (checked ${bundledBridge} and ${pkgSrc}). Reinstall UnityLab tools from the UnityLab window in Unity.`);
  }
  const prot = isProtectedBridgeDir(src);
  const hash = bridgeFingerprint(src);
  const ver = readBridgeVer(src);
  return { src: norm(src), channel, hash, version: ver, protected: prot };
}

function bridgeFingerprint(src) {
  const h = crypto.createHash('sha1');
  const walk = (dir, rel) => {
    for (const name of fs.readdirSync(dir).sort()) {
      if (!rel && NOT_COPIED.has(name)) continue;
      const full = path.join(dir, name);
      const r = rel ? `${rel}/${name}` : name;
      const st = fs.statSync(full);
      if (st.isDirectory()) walk(full, r);
      else {
        h.update(`${r}:${st.size}:`);
        h.update(fs.readFileSync(full));
      }
    }
  };
  walk(src, '');
  return h.digest('hex').slice(0, 16);
}

function placeBridge(project, src) {
  const dest = path.join(project, 'Assets', 'UnityLab');
  fs.rmSync(dest, { recursive: true, force: true });
  const srcRoot = norm(src);
  fs.cpSync(srcRoot, dest, {
    recursive: true,
    filter: (s) => !(norm(path.dirname(s)) === srcRoot && NOT_COPIED.has(path.basename(s))),
  });
}

function ensurePackagesInManifest(project, unityVer, { fullPackages = false } = {}) {
  const file = path.join(project, 'Packages', 'manifest.json');
  const m = readJson(file, { dependencies: {} });
  m.dependencies ??= {};
  const [maj, min] = String(unityVer).split('.').map((n) => parseInt(n, 10));
  const needsSeparateTmp = maj < 2023 || (maj === 2023 && min < 2);
  if (!m.dependencies['com.unity.ugui']) {
    m.dependencies['com.unity.ugui'] = needsSeparateTmp ? '1.0.0' : '2.0.0';
  }
  if (!m.dependencies['com.unity.test-framework']) {
    m.dependencies['com.unity.test-framework'] = maj >= 6000 ? '1.6.0' : '1.3.9';
  }
  if (needsSeparateTmp && !m.dependencies['com.unity.textmeshpro']) {
    m.dependencies['com.unity.textmeshpro'] = '3.0.6';
  }
  if (!fullPackages) {
    const keep = new Set(TRIMMED_TEMPLATE_PACKAGES);
    if (needsSeparateTmp) keep.add('com.unity.textmeshpro');
    for (const k of Object.keys(m.dependencies)) {
      if (!keep.has(k)) delete m.dependencies[k];
    }
    fs.rmSync(path.join(project, 'Packages', 'packages-lock.json'), { force: true });
    // Khi bỏ com.unity.inputsystem, chuyển activeInputHandler về 0 (Input Manager cũ) để StandaloneInputModule / Input chạy không lỗi
    const psFile = path.join(project, 'ProjectSettings', 'ProjectSettings.asset');
    if (fs.existsSync(psFile)) {
      const txt = fs.readFileSync(psFile, 'utf8');
      const next = txt.replace(/^(\s*activeInputHandler:\s*)[12]\s*$/m, '$10');
      if (next !== txt) fs.writeFileSync(psFile, next);
    }
  }
  fs.writeFileSync(file, JSON.stringify(m, null, 2) + '\n');
}

function cleanRuntimeFiles(project) {
  for (const f of RUNTIME_FILES) fs.rmSync(path.join(project, 'Library', 'UnityLab', f), { force: true });
  for (const d of RUNTIME_DIRS) fs.rmSync(path.join(project, 'Library', 'UnityLab', d), { recursive: true, force: true });
  fs.rmSync(path.join(project, 'Library', 'ilpp.pid'), { force: true });
  fs.rmSync(path.join(project, 'Library', 'SourceAssetDB-lock'), { force: true });
  fs.rmSync(path.join(project, 'Library', 'ArtifactDB-lock'), { force: true });
  fs.rmSync(path.join(project, 'Temp'), { recursive: true, force: true });
  fs.rmSync(path.join(project, 'Logs'), { recursive: true, force: true });
}

// Chép nhanh thư mục mẫu bằng robocopy đa luồng (/MT:16), bỏ file khóa / tạm (chỉ loại trừ đúng thư mục gốc, không ảnh hưởng Assets/**/Temp)
function copyProjectDir(src, dst) {
  fs.mkdirSync(dst, { recursive: true });
  const xd = [
    path.join(src, 'Temp'),
    path.join(src, 'Logs'),
    ...RUNTIME_DIRS.map((d) => path.join(src, 'Library', 'UnityLab', d)),
  ];
  const xf = [...RUNTIME_FILES, 'ilpp.pid', 'SourceAssetDB-lock', 'ArtifactDB-lock'];
  const r = spawnSync('robocopy', [src, dst, '/E', '/MT:16', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS', '/NP', '/XD', ...xd, '/XF', ...xf], {
    stdio: 'ignore', windowsHide: true,
  });
  if (r.error || (typeof r.status === 'number' && r.status >= 8)) {
    const skipDirs = new Set(xd.map((p) => norm(p).toLowerCase()));
    const skipFiles = new Set(xf.map((f) => f.toLowerCase()));
    fs.cpSync(src, dst, {
      recursive: true,
      filter: (s) => {
        const ns = norm(s).toLowerCase();
        if (skipDirs.has(ns)) return false;
        if (skipFiles.has(path.basename(ns))) return false;
        return true;
      },
    });
    cleanRuntimeFiles(dst);
  }
}

const metaPath = (dir) => path.join(dir, 'Library', 'UnityLab', 'template-meta.json');

export function templateValid(dir, { fullPackages, isProtected } = {}) {
  if (!isUnityProject(dir)) return false;
  const meta = readJson(metaPath(dir), null);
  const hasEditorAsm = fs.existsSync(path.join(dir, 'Library', 'ScriptAssemblies', 'UnityLab.Editor.dll')) ||
    fs.existsSync(path.join(dir, 'Assets', 'UnityLab', 'Editor', 'UnityLab.Editor.dll'));
  return !!(meta && meta.schema === TEMPLATE_SCHEMA &&
    (fullPackages === undefined || !!meta.fullPackages === !!fullPackages) &&
    (isProtected === undefined || !!meta.protected === !!isProtected) &&
    fs.existsSync(path.join(dir, 'Assets', 'Scenes', 'Main.unity')) &&
    fs.existsSync(path.join(dir, 'Assets', 'Scripts', 'Game.asmdef')) &&
    fs.existsSync(path.join(dir, 'Assets', 'Tests', 'Game.Tests.asmdef')) &&
    hasEditorAsm);
}

// Dựng project mẫu ấm một lần cho mỗi bản Unity (tách riêng bản gọn mặc định, --full-packages, và bản DLL che mã)
export async function ensureTemplate(unity, bridge, { rebuild = false, fullPackages = false, log } = {}) {
  const isProtected = !!bridge.protected;
  if (isProtected) {
    const [maj] = String(unity.version).split('.').map((n) => parseInt(n, 10));
    if (!(maj >= 6000)) {
      throw new Error(`Unity ${unity.version} is older than 6000.0 (the precompiled UnityLab package requires Unity 6 or newer)`);
    }
  }
  const vKey = templateVariantKey(unity.version, fullPackages, isProtected);
  const tmplDir = path.join(templatesRoot(), vKey);
  if (!rebuild && templateValid(tmplDir, { fullPackages, isProtected })) return { tmplDir, built: false, ms: 0 };

  fs.mkdirSync(templatesRoot(), { recursive: true });
  const tmplLock = path.join(templatesRoot(), `${vKey}.lock`);
  const tLockStart = Date.now();
  let tmplToken = acquireSpareLock(tmplLock, 900000);
  while (!tmplToken) {
    if (!rebuild && templateValid(tmplDir, { fullPackages, isProtected })) return { tmplDir, built: false, ms: 0 };
    if (Date.now() - tLockStart > 900000) throw new Error(`Timed out waiting for another process to finish building template ${vKey}`);
    await new Promise((r) => setTimeout(r, 400));
    tmplToken = acquireSpareLock(tmplLock, 900000);
  }
  try {
  if (!rebuild && templateValid(tmplDir, { fullPackages, isProtected })) return { tmplDir, built: false, ms: 0 };

  const t0 = now();
  log?.(`Building warm template for Unity ${unity.version}${fullPackages ? ' (full packages)' : ''} at ${tmplDir} (one-time per Unity version, takes ~60 s; reused by future 'new' calls)...`);
  const staging = path.join(templatesRoot(), `${vKey}-building`);
  const staleHp = readJson(path.join(staging, 'Library', 'UnityLab', 'hotpatch.json'), null);
  if (staleHp?.pid && pidAlive(staleHp.pid)) {
    killVerified([staleHp], hotPatchExpect(path.join(staging, 'Library', 'UnityLab')), { tree: false });
    for (let i = 0; i < 20 && pidAlive(staleHp.pid); i++) await new Promise((r) => setTimeout(r, 50));
  }
  stopRefWatchers(staging);
  fs.rmSync(staging, { recursive: true, force: true });
  fs.mkdirSync(templatesRoot(), { recursive: true });

  const createLog = path.join(templatesRoot(), `create-${vKey}.log`);
  const cr = spawnSync(unity.exe, ['-batchmode', '-nographics', '-createProject', staging, '-quit', '-logFile', createLog], {
    timeout: 900000, windowsHide: true,
  });
  if (cr.status !== 0 || !isUnityProject(staging)) {
    throw new Error(`Unity -createProject failed (exit ${cr.status}); see ${createLog}`);
  }

  ensurePackagesInManifest(staging, unity.version, { fullPackages });
  placeBridge(staging, bridge.src);

  // Game.asmdef + file giữ chỗ để Unity biên dịch sẵn Game.dll trong Library/ScriptAssemblies
  fs.mkdirSync(path.join(staging, 'Assets', 'Scripts'), { recursive: true });
  fs.writeFileSync(path.join(staging, 'Assets', 'Scripts', 'Game.asmdef'), JSON.stringify({
    name: 'Game',
    references: ['UnityEngine.UI'],
    autoReferenced: true,
  }, null, 2) + '\n');
  fs.writeFileSync(path.join(staging, 'Assets', 'Scripts', 'AssemblyInfo.cs'),
    '// Scripts in Assets/Scripts belong to the Game assembly (Assets/Scripts/Game.asmdef).\n');

  // Game.Tests.asmdef (EditMode, tham chiếu Game) + một test mẫu qua ngay
  fs.mkdirSync(path.join(staging, 'Assets', 'Tests'), { recursive: true });
  fs.writeFileSync(path.join(staging, 'Assets', 'Tests', 'Game.Tests.asmdef'), JSON.stringify({
    name: 'Game.Tests',
    references: ['Game', 'UnityEngine.TestRunner', 'UnityEditor.TestRunner'],
    includePlatforms: ['Editor'],
    overrideReferences: true,
    precompiledReferences: ['nunit.framework.dll'],
    autoReferenced: false,
    defineConstraints: ['UNITY_INCLUDE_TESTS'],
  }, null, 2) + '\n');
  fs.writeFileSync(path.join(staging, 'Assets', 'Tests', 'GameTests.cs'),
    'using NUnit.Framework;\n\npublic class GameTests\n{\n    [Test]\n    public void SamplePasses()\n    {\n        Assert.Pass();\n    }\n}\n');

  // Mở Unity ở chế độ Debug (như unityUp thường) để biên dịch toàn bộ package + bridge + Game + Game.Tests và tạo Main.unity
  try {
    await unityUp(staging, { timeoutMs: 600000, log, prewarmDaemon: false, backgroundWarm: false });
    const ev = await evaluate(staging, `
      var scene = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
        UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects,
        UnityEditor.SceneManagement.NewSceneMode.Single);
      System.IO.Directory.CreateDirectory("Assets/Scenes");
      UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, "Assets/Scenes/Main.unity");
      UnityEditor.EditorBuildSettings.scenes = new[] { new UnityEditor.EditorBuildSettingsScene("Assets/Scenes/Main.unity", true) };
      UnityEditor.AssetDatabase.SaveAssets();
      return "ok";
    `);
    if (!ev.ok) throw new Error(`Failed to create Main.unity in template: ${ev.error || (ev.errors || []).join(' | ')}`);
  } finally {
    await unityDown(staging);
  }

  cleanRuntimeFiles(staging);
  writeJson(metaPath(staging), {
    schema: TEMPLATE_SCHEMA,
    unityVersion: unity.version,
    fullPackages: !!fullPackages,
    protected: !!bridge.protected,
    bridgeHash: bridge.hash,
    preOpened: true,
    builtAt: new Date().toISOString(),
  });

  stopRefWatchers(tmplDir);
  stopRefWatchers(staging);
  fs.rmSync(tmplDir, { recursive: true, force: true });
  fs.renameSync(staging, tmplDir);
  fs.rmSync(createLog, { force: true });
  const oldSpare = path.join(sparesRoot(), vKey);
  stopRefWatchers(oldSpare);
  fs.rmSync(oldSpare, { recursive: true, force: true });
  return { tmplDir, built: true, ms: Math.round(now() - t0) };
  } finally {
    releaseSpareLock(tmplLock, tmplToken);
  }
}

function setProductName(project, name) {
  const file = path.join(project, 'ProjectSettings', 'ProjectSettings.asset');
  if (!fs.existsSync(file)) return;
  const safe = /^[A-Za-z0-9 _.-]+$/.test(name) ? name : JSON.stringify(name);
  const txt = fs.readFileSync(file, 'utf8');
  const next = txt.replace(/^(\s*productName:\s*).*$/m, `$1${safe}`);
  if (next !== txt) fs.writeFileSync(file, next);
}

function gitHideInstall(project) {
  try {
    const out = execFileSync('git', ['-C', project, 'rev-parse', '--show-toplevel', '--git-common-dir'], {
      encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true,
    });
    const [top, common] = out.trim().split(/\r?\n/);
    const topN = norm(top), commonN = norm(path.resolve(project, common));
    const exFile = path.join(commonN, 'info', 'exclude');
    const base = path.relative(real(topN), real(project)); // đường dẫn thật: tên 8.3 / hoa thường khác git
    const rel = (p) => '/' + path.join(base, path.relative(project, p)).split(path.sep).join('/');
    const dir = path.join(project, 'Assets', 'UnityLab');
    const lines = [`${rel(dir)}/`, `${rel(dir)}.meta`, `${rel(path.join(project, 'Temp', 'UnityLab'))}/`, ...LAUNCHERS.map((n) => rel(path.join(project, n)))];
    let text = fs.existsSync(exFile) ? fs.readFileSync(exFile, 'utf8') : '';
    const have = new Set(text.split(/\r?\n/));
    const add = lines.filter((l) => !have.has(l));
    if (add.length) {
      fs.mkdirSync(path.dirname(exFile), { recursive: true });
      text += `${text && !text.endsWith('\n') ? '\n' : ''}# UnityLab (cục bộ)\n${add.join('\n')}\n`;
      fs.writeFileSync(exFile, text);
    }
  } catch (e) { debugSwallow('newproject:git-hide', e); }
}

function lockActive(lockFile, ownToken = null) {
  const info = readJson(lockFile, null);
  if (!info) return fs.existsSync(lockFile);
  if (ownToken && info.token === ownToken) return false;
  return !!(info.pid && pidAlive(info.pid));
}

function acquireSpareLock(lockFile, maxAgeMs = 300000) {
  const token = crypto.randomBytes(6).toString('hex');
  for (let attempt = 0; attempt < 6; attempt++) {
    try {
      const fd = fs.openSync(lockFile, 'wx');
      try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, token, at: new Date().toISOString() }, null, 2) + '\n'); }
      finally { fs.closeSync(fd); }
      return token;
    } catch (e) {
      if (e?.code === 'ENOENT') { fs.mkdirSync(path.dirname(lockFile), { recursive: true }); continue; }
      if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) continue;
      if (e?.code !== 'EEXIST') throw e;
      let raw = null;
      try { raw = fs.readFileSync(lockFile, 'utf8'); } catch { continue; }
      let info = null;
      try { info = JSON.parse(raw); } catch (err) { debugSwallow('newproject:parse-lock', err); }
      let age = 0;
      try { age = Date.now() - fs.statSync(lockFile).mtimeMs; } catch { continue; }
      if (info?.pid && pidAlive(info.pid) && age <= maxAgeMs) return null;
      if (!info && age <= 2000) return null;
      if (!evictStale(lockFile, raw)) continue;
    }
  }
  return null;
}

function releaseSpareLock(lockFile, token) {
  if (!token) return;
  try {
    const raw = fs.readFileSync(lockFile, 'utf8');
    if (JSON.parse(raw)?.token === token) evictStale(lockFile, raw);
  } catch (e) { debugSwallow('newproject:release-lock', e); }
}

export function pruneOrphanOpenSpares(unityVersion, { log } = {}) {
  const root = sparesRoot();
  if (!fs.existsSync(root)) return { removed: [], stoppedWorkers: [], failed: [], kept: [] };
  const st = readOpenSpares();
  const active = new Set();
  for (const info of Object.values(st.idle)) {
    if (info?.realPath && pidAlive(info.pid)) active.add(norm(info.realPath).toLowerCase());
  }
  for (const j of Object.values(st.junctions)) {
    if (j?.realPath && (pidAlive(j.pid) || fs.existsSync(j.project))) active.add(norm(j.realPath).toLowerCase());
  }

  const snap = queryUnityProcesses();
  if (snap === null) return { removed: [], stoppedWorkers: [], failed: [], kept: [] };
  const stoppedWorkers = new Set();
  const removed = [];
  const failed = [];
  const kept = [];

  // Dừng cả các AssetImportWorker mồ côi trỏ vào spares\open-* dù thư mục đã xóa dở từ trước
  for (const ow of findOrphanWorkersUnderRoots([root], { snapshot: snap })) {
    const base = path.basename(ow.project).toLowerCase();
    if (!base.startsWith('open-')) continue;
    if (active.has(norm(ow.project).toLowerCase())) continue;
    const sw = stopProjectImportWorkers(ow.project, { snapshot: snap });
    for (const id of sw.stopped) stoppedWorkers.add(id);
  }

  for (const e of fs.readdirSync(root, { withFileTypes: true })) {
    if (!e.isDirectory() || !e.name.toLowerCase().startsWith('open-')) continue;
    const full = norm(path.join(root, e.name));
    if (active.has(full.toLowerCase())) continue;
    const flag = readJson(path.join(full, 'Library', 'UnityLab', 'spare-warming.flag'), null);
    if (flag && !flag.warmingDone && flag.pid && flag.pid !== process.pid && pidAlive(flag.pid)) continue;
    const br = readJson(path.join(full, 'Library', 'UnityLab', 'bridge.json'), null);
    if (br?.processId && pidAlive(br.processId)) continue;
    // B1: đã giao cho một project thì không bao giờ tự xóa (sổ mất / thư mục game đổi tên trước down): chỉ báo
    if (isClaimedDir(full)) {
      const m = readOwnerMark(full);
      kept.push({ dir: full, project: m?.project || null });
      continue;
    }
    const rm = removeManagedDirSync(full, { snapshot: snap });
    for (const id of rm.stoppedWorkers) stoppedWorkers.add(id);
    if (rm.ok) {
      removed.push(full);
    } else {
      failed.push(rm);
      if (log) log(`warning: ${rm.error}`);
      else process.stderr.write(`warning: ${rm.error}\n`);
    }
  }
  return { removed, stoppedWorkers: [...stoppedWorkers], failed, kept };
}

// Chuẩn bị bản dự phòng (spare) cho lần new kế tiếp:
// 1. Chép nhanh bằng robocopy vào spares/<ver> ngay (0 tiến trình Unity, ~2.7 s).
// 2. Nếu warm && !open và còn slot trống: mở Unity 1 lần trên bản nháp rồi đóng và tráo sang spares/<ver> (new đổi tên mở mất ~11–12 s).
// 3. Nếu open (--keep-open-spare / --open) và còn slot trống: giữ 1 spare ĐANG MỞ SẴN (spares/open-<ver>-<id>) để lần new kế tiếp gắn junction trả về ~0.2–1 s.
export async function prepareSpare(unityVersion, { dev = false, pin, bridgeDir = null, warm = true, open = false, autoOpen = false, fullPackages = false, log } = {}) {
  const unity = findUnityEditor(unityVersion);
  const bridge = resolveBridge({ dev, pin, bridgeDir });
  const isProtected = !!bridge.protected;
  const vKey = templateVariantKey(unity.version, fullPackages, isProtected);
  const tmplDir = path.join(templatesRoot(), vKey);
  if (!templateValid(tmplDir, { fullPackages, isProtected })) return { ok: false, reason: 'template not built yet' };

  fs.mkdirSync(sparesRoot(), { recursive: true });
  const lockFile = path.join(sparesRoot(), `${vKey}.lock`);
  const spareToken = acquireSpareLock(lockFile);
  if (!spareToken) return { ok: true, skipped: 'already preparing' };

  try {
    // Nếu bridge đã đổi so với mẫu gốc, cập nhật luôn vào mẫu để các lần chép sau không lệch hash
    const tmplMeta = readJson(metaPath(tmplDir), {});
    if (tmplMeta.bridgeHash !== bridge.hash) {
      placeBridge(tmplDir, bridge.src);
      writeJson(metaPath(tmplDir), { ...tmplMeta, bridgeHash: bridge.hash });
    }

    const spareDir = path.join(sparesRoot(), vKey);
    const curMeta = readJson(metaPath(spareDir), null);
    if (!templateValid(spareDir, { fullPackages, isProtected }) || curMeta?.bridgeHash !== bridge.hash) {
      const stageCopy = path.join(sparesRoot(), `${vKey}-copy`);
      stopRefWatchers(stageCopy);
      fs.rmSync(stageCopy, { recursive: true, force: true });
      copyProjectDir(tmplDir, stageCopy);
      writeJson(metaPath(stageCopy), {
        schema: TEMPLATE_SCHEMA,
        unityVersion: unity.version,
        fullPackages: !!fullPackages,
        protected: isProtected,
        bridgeHash: bridge.hash,
        preOpened: false,
        builtAt: new Date().toISOString(),
      });
      stopRefWatchers(spareDir);
      stopRefWatchers(stageCopy);
      fs.rmSync(spareDir, { recursive: true, force: true });
      fs.renameSync(stageCopy, spareDir);
      log?.(`spare copied for Unity ${vKey}`);
    }

    let wantOpen = !!open;
    if (wantOpen && autoOpen && os.freemem() < MIN_OPEN_SPARE_FREE_BYTES) {
      log?.('skipping auto open spare: less than 8 GB free RAM');
      wantOpen = false;
    }

    if (wantOpen) {
      const st = readOpenSpares();
      const curIdle = st.idle[vKey];
      if (curIdle) {
        const healthy = curIdle.bridgeHash === bridge.hash && pidAlive(curIdle.pid) && (await status(curIdle.realPath, 2000));
        if (healthy) {
          return {
            ok: true,
            spareDir,
            preOpened: !!readJson(metaPath(spareDir), null)?.preOpened,
            openSpare: curIdle.realPath,
            pid: curIdle.pid,
            alreadyOpen: true,
          };
        }
        updateOpenSpares((s) => { if (s.idle[vKey]?.realPath === curIdle.realPath) delete s.idle[vKey]; });
        stopRefWatchers(curIdle.realPath);
        await unityDown(curIdle.realPath).catch((e) => debugSwallow('newproject:down-idle-spare', e));
        const rmIdle = removeManagedDirSync(curIdle.realPath, { stoppedEditorPids: curIdle.pid ? [curIdle.pid] : [] });
        if (!rmIdle.ok) {
          if (log) log(`warning: ${rmIdle.error}`);
          else process.stderr.write(`warning: ${rmIdle.error}\n`);
        }
      }
      pruneOrphanOpenSpares(vKey, { log });
      const live = listProcesses({ ram: false });
      if (live.length >= labConfig().maxEditors) {
        log?.(`skipping open spare: ${live.length}/${labConfig().maxEditors} headless Editors running`);
        return {
          ok: true,
          spareDir,
          preOpened: !!readJson(metaPath(spareDir), null)?.preOpened,
          openSpare: null,
          skippedOpen: 'editor slot limit reached',
        };
      }
      const openDir = path.join(sparesRoot(), `open-${vKey}-${crypto.randomBytes(3).toString('hex')}`);
      const tOpen = now();
      const spMeta = readJson(metaPath(spareDir), null);
      let tookClosed = false;
      if (templateValid(spareDir, { fullPackages, isProtected }) && spMeta?.bridgeHash === bridge.hash && spMeta?.preOpened) {
        stopRefWatchers(spareDir);
        stopRefWatchers(openDir);
        try { fs.renameSync(spareDir, openDir); tookClosed = true; } catch { tookClosed = false; }
      }
      if (!tookClosed) copyProjectDir(tmplDir, openDir);
      const warmingFlag = path.join(openDir, 'Library', 'UnityLab', 'spare-warming.flag');
      writeJson(warmingFlag, { pid: process.pid, mode: 'open-spare' });
      try {
        const u = await unityUp(openDir, { timeoutMs: 300000, log, backgroundWarm: false });
        await hotWarm(openDir);
        const openMs = Math.round(now() - tOpen);
        const fresh = readOpenSpares();
        fresh.idle[vKey] = {
          unityVersion: unity.version,
          fullPackages: !!fullPackages,
          realPath: norm(openDir),
          bridgeHash: bridge.hash,
          pid: u.status.processId,
          startedAt: new Date().toISOString(),
        };
        updateOpenSpares((s) => { s.idle[vKey] = fresh.idle[vKey]; });
        // Đánh dấu đã làm ấm xong (vẫn giữ file để roleOf trả 'spare', nhưng không chặn pruneOrphanOpenSpares nếu sau đó bị nhường chỗ)
        writeJson(warmingFlag, { pid: process.pid, mode: 'open-spare', warmingDone: true, editorPid: u.status.processId });
        log?.(`open spare ready for Unity ${vKey} (PID ${u.status.processId}, ${openMs} ms)`);
        if (tookClosed && !fs.existsSync(spareDir)) {
          copyProjectDir(tmplDir, spareDir);
          writeJson(metaPath(spareDir), {
            schema: TEMPLATE_SCHEMA,
            unityVersion: unity.version,
            fullPackages: !!fullPackages,
            protected: isProtected,
            bridgeHash: bridge.hash,
            preOpened: false,
            builtAt: new Date().toISOString(),
          });
        }
        return {
          ok: true,
          spareDir,
          preOpened: !!readJson(metaPath(spareDir), null)?.preOpened,
          openSpare: norm(openDir),
          pid: u.status.processId,
          openMs,
        };
      } catch (e) {
        stopRefWatchers(openDir);
        await unityDown(openDir).catch((err) => debugSwallow('newproject:down-open-spare', err));
        const rmOpen = removeManagedDirSync(openDir);
        if (!rmOpen.ok) {
          if (log) log(`warning: ${rmOpen.error}`);
          else process.stderr.write(`warning: ${rmOpen.error}\n`);
        }
        throw e;
      }
    }

    const afterCopyMeta = readJson(metaPath(spareDir), null);
    if (warm && !afterCopyMeta?.preOpened) {
      pruneOrphanOpenSpares(vKey, { log });
      const live = listProcesses({ ram: false });
      if (live.length < labConfig().maxEditors) {
        const stageWarm = path.join(sparesRoot(), `${vKey}-warm`);
        stopRefWatchers(stageWarm);
        fs.rmSync(stageWarm, { recursive: true, force: true });
        copyProjectDir(tmplDir, stageWarm);
        writeJson(path.join(stageWarm, 'Library', 'UnityLab', 'spare-warming.flag'), { pid: process.pid });
        let warmedOk = false;
        try {
          await unityUp(stageWarm, { timeoutMs: 300000, prewarmDaemon: false, backgroundWarm: false });
          warmedOk = true;
        } catch (e) {
          debugSwallow('newproject:warm-spare', e);
          warmedOk = false;
        } finally {
          await unityDown(stageWarm).catch(() => {});
        }
        if (warmedOk) {
          cleanRuntimeFiles(stageWarm);
          writeJson(metaPath(stageWarm), {
            schema: TEMPLATE_SCHEMA,
            unityVersion: unity.version,
            fullPackages: !!fullPackages,
            protected: isProtected,
            bridgeHash: bridge.hash,
            preOpened: true,
            builtAt: new Date().toISOString(),
          });
          // Tráo vào spareDir (lệnh new không lấy spareDir khi tiến trình này còn giữ lockFile). Không xóa được bản cũ (tiến trình khác giữ file):
          // giữ bản cũ, bỏ bản vừa làm ấm, báo cảnh báo thay vì để renameSync ném lỗi và sót thư mục -warm
          stopRefWatchers(stageWarm);
          const warn = (m) => (log || ((x) => process.stderr.write(`${x}\n`)))(`warning: ${m}`);
          const rmOld = removeManagedDirSync(spareDir);
          let swapped = false;
          if (rmOld.ok) {
            try { fs.renameSync(stageWarm, spareDir); swapped = true; } catch (e) { warn(`could not move the pre-opened spare into ${spareDir}: ${e.message}`); }
          } else {
            warn(`kept the previous spare: ${rmOld.error}`);
          }
          if (swapped) log?.(`spare pre-opened for Unity ${vKey}`);
          else {
            const rmWarm = removeManagedDirSync(stageWarm);
            if (!rmWarm.ok) warn(rmWarm.error);
          }
        } else {
          const rmWarm = removeManagedDirSync(stageWarm);
          if (!rmWarm.ok) (log || ((m) => process.stderr.write(`${m}\n`)))(`warning: ${rmWarm.error}`);
        }
      }
    }
    return { ok: true, spareDir, preOpened: !!readJson(metaPath(spareDir), null)?.preOpened };
  } finally {
    releaseSpareLock(lockFile, spareToken);
  }
}

export function spawnSpareInBackground(unityVersion, { dev = false, pin, open = false, autoOpen = false, fullPackages = false } = {}) {
  const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
  const args = [cli, 'new', '--prepare-spare', unityVersion, '--no-serve'];
  if (dev) args.push('--dev');
  if (pin) args.push('--pin', pin);
  if (open) args.push('--open');
  if (autoOpen) args.push('--auto-open');
  if (fullPackages) args.push('--full-packages');
  spawnOutsideAsync(process.execPath, args, { cwd: ROOT }).catch((e) => debugSwallow('newproject:spawn-spare-bg', e));
}

export async function newProject(folder, { name, unity: unitySpec, dev = false, pin, bridgeDir = null, up = true, fullPackages = false, keepOpenSpare, useOpenSpare = true, prepareSpareBg = true, rebuildTemplate = false, timeoutMs = 600000, log } = {}) {
  if (!folder || typeof folder !== 'string') throw new Error('Target folder required: node tools/unitylab.mjs new <folder> [--name <name>]');
  const dest = norm(folder);
  if (isLink(dest)) throw new Error(`Target folder already exists as a symbolic link / junction: ${dest}`);
  if (fs.existsSync(dest)) {
    const entries = fs.readdirSync(dest);
    if (entries.length > 0) throw new Error(`Target folder already exists and is not empty: ${dest}`);
    stopRefWatchers(dest);
    fs.rmdirSync(dest);
  }
  fs.mkdirSync(path.dirname(dest), { recursive: true });

  const tTotal = now();
  const unity = findUnityEditor(unitySpec);
  const bridge = resolveBridge({ dev, pin, bridgeDir });
  const isProtected = !!bridge.protected;
  const vKey = templateVariantKey(unity.version, fullPackages, isProtected);
  const tmpl = await ensureTemplate(unity, bridge, { rebuild: rebuildTemplate, fullPackages, log });

  // Thứ tự ưu tiên: (1) spare đang mở sẵn -> nối junction (~2 ms), (2) đổi tên spare đóng cùng ổ (~6 ms), (3) robocopy /MT từ mẫu ấm (~2.7 s)
  const tAcquire = now();
  const spareDir = path.join(sparesRoot(), vKey);
  const lockFile = path.join(sparesRoot(), `${vKey}.lock`);
  const sameDrive = path.parse(spareDir).root.toLowerCase() === path.parse(dest).root.toLowerCase();
  let source = 'warm template (robocopy /MT)';
  let copiedMeta = null;
  let claimedOpen = null;
  let renamedSpare = false;

  if (up && useOpenSpare && !rebuildTemplate) {
    const st = readOpenSpares();
    const cand = st.idle[vKey];
    if (cand) {
      const candSt = cand.bridgeHash === bridge.hash && pidAlive(cand.pid) && fs.existsSync(cand.realPath)
        ? await status(cand.realPath, 1500)
        : null;
      // Nhận nguyên tử trong open-spares.json TRƯỚC khi ghi dấu chủ và tạo junction để hai lệnh `new` song song không giành cùng một spare.
      // Khi đang ở s.junctions, pruneOrphanOpenSpares vẫn bảo vệ thư mục (PID còn sống); sau đó ghi dấu chủ B1 rồi mới nối junction.
      if (candSt && candSt.codeVersion && !candSt.isCompiling && !candSt.isUpdating && !candSt.hasCompileErrors) {
        let reserved = false;
        updateOpenSpares((s) => {
          if (s.idle[vKey]?.realPath !== cand.realPath) return;
          delete s.idle[vKey];
          s.junctions[dest.toLowerCase()] = {
            project: dest,
            realPath: norm(cand.realPath),
            unityVersion: unity.version,
            fullPackages: !!fullPackages,
            pid: candSt.processId,
            claimedAt: new Date().toISOString(),
          };
          reserved = true;
        });
        if (reserved) {
          const marked = writeOwnerMark(cand.realPath, { kind: 'open-spare', state: 'claimed', project: dest }) && isClaimedDir(cand.realPath);
          if (!marked) {
            log?.(`warning: could not write the owner mark in ${cand.realPath}; not using the open spare (copying the template instead)`);
            updateOpenSpares((s) => {
              delete s.junctions[dest.toLowerCase()];
              if (!s.idle[vKey]) s.idle[vKey] = cand;
            });
          } else {
            stopRefWatchers(cand.realPath);
            stopRefWatchers(dest);
            try {
              fs.symlinkSync(cand.realPath, dest, 'junction');
            } catch (e) {
              try { fs.rmSync(path.join(cand.realPath, OWNER_FILE), { force: true }); } catch (err) { debugSwallow('newproject:rm-owner', err); }
              updateOpenSpares((s) => {
                delete s.junctions[dest.toLowerCase()];
                if (!s.idle[vKey]) s.idle[vKey] = cand;
              });
              throw e;
            }
            claimedOpen = { ...cand, status: candSt };
            copiedMeta = { bridgeHash: cand.bridgeHash, preOpened: true };
            source = 'open spare (junction)';
          }
        }
      } else if (!candSt || cand.bridgeHash !== bridge.hash) {
        updateOpenSpares((s) => { if (s.idle[vKey]?.realPath === cand.realPath) delete s.idle[vKey]; });
        stopRefWatchers(cand.realPath);
        await unityDown(cand.realPath).catch((e) => debugSwallow('newproject:down-stale-spare', e));
        const rmIdle = removeManagedDirSync(cand.realPath, { stoppedEditorPids: cand.pid ? [cand.pid] : [] });
        if (!rmIdle.ok) {
          if (log) log(`warning: ${rmIdle.error}`);
          else process.stderr.write(`warning: ${rmIdle.error}\n`);
        }
      }
    }
  }

  if (!copiedMeta && !tmpl.built && sameDrive && !lockActive(lockFile) && templateValid(spareDir, { fullPackages, isProtected })) {
    fs.mkdirSync(sparesRoot(), { recursive: true });
    const spareToken = acquireSpareLock(lockFile);
    if (spareToken) {
      try {
        if (templateValid(spareDir, { fullPackages, isProtected })) {
          const sm = readJson(metaPath(spareDir), null);
          try {
            stopRefWatchers(spareDir);
            stopRefWatchers(dest);
            fs.renameSync(spareDir, dest);
            copiedMeta = sm;
            renamedSpare = true;
            source = sm?.preOpened ? 'pre-warmed spare (rename)' : 'pre-copied spare (rename)';
          } catch (e) {
            debugSwallow('newproject:rename-spare', e);
            copiedMeta = null;
          }
        }
      } finally {
        releaseSpareLock(lockFile, spareToken);
      }
    }
  }
  if (!copiedMeta) {
    copyProjectDir(tmpl.tmplDir, dest);
    copiedMeta = readJson(metaPath(dest), null) || readJson(metaPath(tmpl.tmplDir), {});
  }
  const acquireMs = Math.round(now() - tAcquire);

  const tSetup = now();
  const productName = (name && String(name).trim()) || path.basename(dest);
  if (claimedOpen) {
    fs.rmSync(metaPath(dest), { force: true });
    fs.rmSync(path.join(dest, 'Library', 'UnityLab', 'spare-warming.flag'), { force: true });
    claimProcess(claimedOpen.status.processId, dest);
  } else {
    setProductName(dest, productName);
    if (copiedMeta?.bridgeHash !== bridge.hash) {
      placeBridge(dest, bridge.src);
    }
    fs.rmSync(metaPath(dest), { force: true });
    cleanRuntimeFiles(dest);
  }
  writeJson(path.join(dest, 'Library', 'UnityLab', 'tools.json'), {
    root: norm(ROOT),
    cli: norm(path.join(ROOT, 'tools', 'unitylab.mjs')),
  });
  gitHideInstall(dest);
  // project mới: mọi AI agent tự nhận ra UnityLab (lệnh chạy + AGENTS.md / CLAUDE.md, tools/agent-docs.mjs)
  try { writeAgentDocs(dest, path.join(ROOT, 'tools', 'unitylab.mjs')); } catch (e) { debugSwallow('newproject:agent-docs', e); }
  updateJson(INSTALLS, (installs) => { installs[dest] = { channel: bridge.channel, installedAt: new Date().toISOString() }; }, {});
  const setupMs = Math.round(now() - tSetup);

  let upMs = 0, started = false, st = null;
  if (up) {
    const tUp = now();
    if (claimedOpen) {
      let adopted = null;
      try {
        adopted = await call(dest, 'adopt', {
          body: { projectPath: dest.replace(/\\/g, '/'), productName },
          timeoutMs: 10000,
          retry: false,
        });
      } catch { adopted = null; }
      if (adopted?.codeVersion) {
        adopted.projectPath = dest.replace(/\\/g, '/');
        st = adopted;
      } else {
        fs.mkdirSync(path.join(dest, 'Library', 'UnityLab'), { recursive: true });
        fs.writeFileSync(path.join(dest, 'Library', 'UnityLab', 'project-path.txt'), dest.replace(/\\/g, '/'));
        setProductName(dest, productName);
        st = (await status(dest, 5000)) || { ...claimedOpen.status, projectPath: dest.replace(/\\/g, '/') };
      }
      const hp = rememberHotToken(readJson(path.join(dest, 'Library', 'UnityLab', 'hotpatch.json'), null));
      let updatedWarm = false;
      if (hp?.port && st?.processId && st?.domain !== undefined) {
        const wr = await hotPost(hp.port, 'warm', { domain: st.processId * 1000000 + st.domain, clientProject: norm(dest) }, 1500).catch(() => null);
        updatedWarm = wr?.status === 'ok';
      }
      if (!updatedWarm) kickBackgroundWarm(dest);
      upMs = Math.round(now() - tUp);
      started = true;
    } else {
      const u = await unityUp(dest, { timeoutMs, log });
      upMs = Math.round(now() - tUp);
      started = u.started;
      st = u.status;
    }
  }
  const totalMs = Math.round(now() - tTotal);

  if (prepareSpareBg) {
    const autoOpen = keepOpenSpare === undefined;
    const wantKeepOpen = keepOpenSpare !== undefined ? !!keepOpenSpare : canAutoOpenSpare();
    spawnSpareInBackground(unity.version, { dev, pin, open: wantKeepOpen, autoOpen, fullPackages });
  }

  const timings = {
    templateBuildMs: tmpl.ms,
    ...(claimedOpen ? { junctionMs: acquireMs } : renamedSpare ? { renameMs: acquireMs } : {}),
    copyMs: acquireMs,
    setupMs,
    upMs,
    totalMs,
  };

  return {
    ok: true,
    project: dest,
    realProjectPath: claimedOpen ? norm(claimedOpen.realPath) : dest,
    junction: !!claimedOpen,
    name: productName,
    unityVersion: unity.version,
    fullPackages: !!fullPackages,
    bridgeVersion: st?.codeVersion || bridge.version,
    channel: bridge.channel,
    source,
    templateBuilt: tmpl.built,
    up: !!up,
    started,
    status: st,
    timings,
  };
}

export function newSummary(r) {
  if (!r || r.ok === false) return [`✘ ${r?.error || 'failed to create project'}`];
  const t = r.timings || {};
  const parts = [];
  if (r.templateBuilt) parts.push(`template build ${t.templateBuildMs} ms (one-time for Unity ${r.unityVersion})`);
  if (t.junctionMs !== undefined) parts.push(`junction ${t.junctionMs} ms (${r.source})`);
  else if (t.renameMs !== undefined) parts.push(`rename ${t.renameMs} ms (${r.source})`);
  else parts.push(`copy ${t.copyMs} ms (${r.source})`);
  parts.push(`setup ${t.setupMs} ms`);
  if (r.up !== false) parts.push(`up ${t.upMs} ms`);
  parts.push(`total ${t.totalMs} ms`);
  const q = /\s/.test(r.project) ? `"${r.project}"` : r.project;
  const juncNote = r.junction ? ' · junction to pre-opened spare (materialized on down)' : '';
  return [
    `✔ Created Unity ${r.unityVersion} project: ${r.project} (name: ${r.name}) · ${(t.totalMs / 1000).toFixed(2)} s`,
    `  timings: ${parts.join(' · ')}`,
    `  ready: Assets/Scenes/Main.unity (in Build Settings) · Assets/Scripts/Game.asmdef · Assets/Tests/Game.Tests.asmdef · bridge ${r.bridgeVersion}${r.started ? ' · headless Editor running' : ''}${juncNote}`,
    `  next:`,
    `    compile scripts:  node tools/unitylab.mjs compile --game ${q}`,
    `    edit scene:       node tools/unitylab.mjs edit --game ${q} --scene Assets/Scenes/Main.unity --ops '[...]'`,
    `    play & verify:    node tools/unitylab.mjs scenario --game ${q} --steps '{"steps":[{"play":"Assets/Scenes/Main.unity"},{"wait":{"seconds":1}},{"shot":{"out":"shot.png"}}]}'`,
    `    run tests:        node tools/unitylab.mjs test --game ${q}`,
    `    stop Editor:      node tools/unitylab.mjs down --game ${q}`,
  ];
}
