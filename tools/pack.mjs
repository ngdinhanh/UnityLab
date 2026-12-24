// pack.mjs — đóng UnityLab thành một file .unitypackage (lệnh: node tools/unitylab.mjs pack). Không cần mở Unity.
//
// Gói gồm:
//   Assets/UnityLab/...                          phần chạy trong Unity (bản phát hành releases/<bản>, hoặc unity-package với --dev)
//   Assets/UnityLab/Tools/UnityLab-tools.tar.gz  công cụ ngoài Unity: tools/client.mjs, mcp.mjs, unitylab.mjs, HotPatch đã build (chỉ file
//                                                cần chạy), version.txt. Cửa sổ UnityLab (tab Cài đặt) giải nén ra %LOCALAPPDATA%\UnityLab.
//
// Định dạng .unitypackage: tar.gz, mỗi asset một thư mục <guid>/ gồm asset (nội dung), asset.meta, pathname (đường dẫn trong project);
// thư mục thì chỉ có asset.meta + pathname. GUID lấy từ .meta có sẵn trong unity-package; thư mục gốc, Tools/ và file công cụ dùng GUID
// cố định (băm từ đường dẫn) để nhập bản mới thì Unity ghi đè đúng chỗ của bản cũ.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import zlib from 'node:zlib';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';

const INSTALL_PATH = 'Assets/UnityLab';
export const MAX_PACKAGE_ASSET_BYTES = 50 * 1000 * 1000; // 50 MB decimal limit (GitHub & studio git repo file-size gate)
const NOT_COPIED = new Set(['package.json', 'package.json.meta']); // như bản cài bằng CLI: package.json chỉ dùng khi là UPM package
// file của HotPatch cần để chạy (Roslyn nạp động từ <Unity>/Editor/Data/DotNetSdkRoslyn, bỏ pdb, apphost .exe, thư mục tài nguyên dịch)
const HOTPATCH_FILES = /^(HotPatch\.(dll|deps\.json|runtimeconfig\.json)|Microsoft\.Unity\.Analyzers\.dll)$/;
// công cụ nội bộ / kiểm thử không đóng vào gói phát hành
export const INTERNAL_TOOL_FILE_RE = /^(pack|pack-test|protect|license|release|selftest|difftest|difftest-cases|replay|survey|stress|hrcompare|bench|test-.*)\.mjs$/;

// Các file nhị phân cố định của gói che mã dưới Assets/UnityLab
export const PROTECTED_PACKAGE_BINARIES = [
  'Editor/UnityLab.Editor.dll',
  'Editor/UnityLab.Modules.pak',
  'Runtime/UnityLab.Runtime.dll',
];

// Gom danh sách đường dẫn tương đối (.cs / .asmdef / .asmref) của gói nguồn UnityLab (từ src hiện tại, unity-package/, releases/*
// và tools/package-paths-history.txt cho các bản cũ đã bỏ khỏi releases/)
// để PackageModeGuard chỉ xóa đúng các file thuộc gói UnityLab, tuyệt đối không quét xóa theo đuôi file.
export function collectKnownPackageSourcePaths(root, src) {
  const roots = new Set();
  if (src && fs.existsSync(src)) roots.add(path.resolve(src));
  const pkgSrc = path.join(root, 'unity-package');
  if (fs.existsSync(pkgSrc)) roots.add(path.resolve(pkgSrc));
  const relDir = path.join(root, 'releases');
  if (fs.existsSync(relDir)) {
    for (const e of fs.readdirSync(relDir, { withFileTypes: true })) {
      if (e.isDirectory()) roots.add(path.resolve(relDir, e.name));
    }
  }
  const paths = new Set();
  const scan = (dir, rel) => {
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      if (e.name.endsWith('.meta')) continue;
      if (!rel && NOT_COPIED.has(e.name)) continue;
      const full = path.join(dir, e.name);
      const r = rel ? `${rel}/${e.name}` : e.name;
      if (e.isDirectory()) {
        scan(full, r);
      } else {
        const ext = path.extname(e.name).toLowerCase();
        if ((ext === '.cs' || ext === '.asmdef' || ext === '.asmref') && (r.startsWith('Editor/') || r.startsWith('Runtime/'))) {
          paths.add(r);
        }
      }
    }
  };
  for (const rDir of roots) scan(rDir, '');
  // bản cũ đã bỏ khỏi releases/ (chỉ còn trong tag git): danh sách cố định
  const history = path.join(root, 'tools', 'package-paths-history.txt');
  if (fs.existsSync(history)) {
    for (const line of fs.readFileSync(history, 'utf8').split(/\r?\n/)) {
      const r = line.trim();
      if (r && !r.startsWith('#')) paths.add(r);
    }
  }
  return [...paths].sort();
}

export function hashPackageRelPath(rel) {
  const norm = String(rel || '').replace(/\\/g, '/').trim().toLowerCase();
  return crypto.createHash('sha256').update('ul-s2|' + norm, 'utf8').digest('hex').slice(0, 16);
}

export function buildPackageModeManifest({ root, src, mode }) {
  if (mode !== 'source' && mode !== 'protected') throw new Error(`invalid package mode: ${mode}`);
  const srcPaths = collectKnownPackageSourcePaths(root, src);
  if (srcPaths.length === 0) throw new Error('collectKnownPackageSourcePaths found 0 source files');
  if (mode === 'protected') {
    // Store SHA-256 hashes instead of plaintext .cs paths so protected packages never leak internal module filenames.
    const hashes = [...new Set(srcPaths.map(hashPackageRelPath))].sort();
    const gzBase64 = zlib.gzipSync(Buffer.from(hashes.join('\n') + '\n', 'utf8'), { level: 9 }).toString('base64');
    return `${mode}\nfiles-sha256-gz:${gzBase64}\nbins:${PROTECTED_PACKAGE_BINARIES.join(',')}\n`;
  }
  const gzBase64 = zlib.gzipSync(Buffer.from(srcPaths.join('\n') + '\n', 'utf8'), { level: 9 }).toString('base64');
  return `${mode}\nfiles-gz:${gzBase64}\nbins:${PROTECTED_PACKAGE_BINARIES.join(',')}\n`;
}

// ---------- tar (ustar) ----------

function header(name, size, type) {
  const h = Buffer.alloc(512);
  let prefix = '';
  if (Buffer.byteLength(name) > 100) {
    // tên dài: tách phần đầu sang trường prefix (155 byte) ở một dấu /
    for (let i = name.lastIndexOf('/'); i > 0; i = name.lastIndexOf('/', i - 1)) {
      if (Buffer.byteLength(name.slice(i + 1)) <= 100 && Buffer.byteLength(name.slice(0, i)) <= 155) {
        prefix = name.slice(0, i);
        name = name.slice(i + 1);
        break;
      }
    }
    if (!prefix) throw new Error('name too long for tar: ' + name);
  }
  const put = (s, at, len) => h.write(s, at, len, 'utf8');
  const oct = (n, len) => n.toString(8).padStart(len - 1, '0') + '\0';
  put(name, 0, 100);
  put(type === '5' ? '0000755\0' : '0000644\0', 100, 8);
  put('0000000\0', 108, 8);
  put('0000000\0', 116, 8);
  put(oct(size, 12), 124, 12);
  put(oct(Math.floor(Date.now() / 1000), 12), 136, 12);
  put('        ', 148, 8);
  put(type, 156, 1);
  put('ustar\0', 257, 6);
  put('00', 263, 2);
  put(prefix, 345, 155);
  let sum = 0;
  for (const b of h) sum += b;
  put(sum.toString(8).padStart(6, '0') + '\0 ', 148, 8);
  return h;
}

// entries: [{ name, data?: Buffer, dir?: true }] -> Buffer tar.gz
function tarGz(entries) {
  const parts = [];
  for (const e of entries) {
    const data = e.dir ? Buffer.alloc(0) : e.data;
    parts.push(header(e.dir ? e.name.replace(/\/?$/, '/') : e.name, data.length, e.dir ? '5' : '0'));
    if (data.length) {
      parts.push(data);
      const pad = (512 - (data.length % 512)) % 512;
      if (pad) parts.push(Buffer.alloc(pad));
    }
  }
  parts.push(Buffer.alloc(1024));
  return zlib.gzipSync(Buffer.concat(parts), { level: 9 });
}

// ---------- .meta ----------

const fixedGuid = (p) => crypto.createHash('md5').update('UnityLab/' + p).digest('hex');
const tail = '  userData: \n  assetBundleName: \n  assetBundleVariant: \n';
const folderMeta = (guid) => `fileFormatVersion: 2\nguid: ${guid}\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n${tail}`;
const fileMeta = (guid) => `fileFormatVersion: 2\nguid: ${guid}\nDefaultImporter:\n  externalObjects: {}\n${tail}`;
const textFileMeta = (guid) => `fileFormatVersion: 2\nguid: ${guid}\nTextScriptImporter:\n  externalObjects: {}\n${tail}`;

function guidOf(metaFile) {
  const m = /^guid:\s*([0-9a-f]{32})/m.exec(fs.readFileSync(metaFile, 'utf8'));
  if (!m) throw new Error('cannot read guid in ' + metaFile);
  return m[1];
}

// ---------- công cụ ----------

// Node đóng kèm gói (node/node.exe + LICENSE): máy không cài Node vẫn chạy được CLI / MCP. Lấy đúng node.exe đang chạy lệnh pack
// (bản chính thức của máy đóng gói), giấy phép theo đúng phiên bản ở tools/third-party/node-<bản>-LICENSE.txt (bắt buộc kèm khi phân phối).
// UNITYLAB_PACK_NO_NODE=1: bỏ (gói nhẹ cho bài thử nhanh). -> [{ name, data }]
export function nodeRuntimeEntries(root, log) {
  if (process.env.UNITYLAB_PACK_NO_NODE === '1') { log?.('node runtime: skipped (UNITYLAB_PACK_NO_NODE=1)'); return []; }
  if (process.platform !== 'win32' || process.arch !== 'x64') throw new Error(`the bundled Node must be Windows x64; this is ${process.platform}-${process.arch} (set UNITYLAB_PACK_NO_NODE=1 to pack without it)`);
  const thirdPartyDir = path.join(root, 'tools', 'third-party');
  let lic = path.join(thirdPartyDir, `node-${process.version}-LICENSE.txt`);
  if (!fs.existsSync(lic) && fs.existsSync(thirdPartyDir)) {
    const major = String(process.versions.node || '').split('.')[0];
    const match = fs.readdirSync(thirdPartyDir).find((f) => new RegExp(`^node-v${major}\\.\\d+\\.\\d+-LICENSE\\.txt$`).test(f));
    if (match) lic = path.join(thirdPartyDir, match);
  }
  if (!fs.existsSync(lic)) throw new Error(`missing ${lic}: save https://raw.githubusercontent.com/nodejs/node/${process.version}/LICENSE there (it must ship with node.exe), or pack with the Node version that has one`);
  log?.(`node runtime: ${process.version} (${(fs.statSync(process.execPath).size / 1048576).toFixed(0)} MB)`);
  return [
    { name: 'node/node.exe', data: fs.readFileSync(process.execPath) },
    { name: 'node/LICENSE.txt', data: fs.readFileSync(lic) },
    { name: 'node/version.txt', data: Buffer.from(process.version + '\n') },
  ];
}

// README cho người dùng gói mã nguồn (tiếng Anh)
export function sourceUserReadme(version) {
  return `# UnityLab v${version}

UnityLab connects AI coding agents (Claude Code, Codex, Antigravity, Cursor, and any MCP client) to the Unity Editor: fast C# hot reload,
running C# in the Editor, Play-mode checks with screenshots, scene / prefab / UI editing by path, and headless Editor automation.

## Requirements

- Windows 10 / 11 x64.
- Unity 2021.3 or newer.
- Nothing else to install: the package brings its own Node.js (\`node/node.exe\`) for the CLI and the MCP server. The hot-patch helper runs on
  the .NET runtime inside the Unity 6 Editor, or on an installed .NET runtime (6 or newer) for older Unity versions.

## Setup

1. In Unity: **Assets > Import Package > Custom Package...** and choose the UnityLab \`.unitypackage\`.
2. UnityLab installs its tools into \`%LOCALAPPDATA%\\UnityLab\` by itself, writes a launcher (\`unitylab.cmd\`) and a short UnityLab section in
   \`AGENTS.md\` / \`CLAUDE.md\` at the repository root so AI agents use it without further setup, and opens its window.
3. Other Unity projects on this machine: UnityLab window > Settings > **Other projects on this machine** > **Add UnityLab**.

## Use

- From the project folder: \`.\\unitylab.cmd help\` (PowerShell / cmd) or \`./unitylab help\` (bash).
- Start with \`overview\` (project map, no Unity needed), then \`compile\`, \`eval\`, \`scenario\`, \`tree\` / \`get\` / \`set\` / \`edit\`.
- New project with UnityLab already installed: \`node "%LOCALAPPDATA%\\UnityLab\\tools\\unitylab.mjs" new C:\\Projects\\MyNewGame\`.

## Troubleshooting

- **HotPatch needs a .NET runtime (6 or newer)**: install the .NET runtime (x64) from https://dotnet.microsoft.com/download, or set
  \`UNITYLAB_DOTNET\` to a \`dotnet.exe\`. Commands that do not compile keep working meanwhile.
- **Headless (batchmode) Unity**: UnityLab opens its command port in batchmode only when \`UNITYLAB=1\` is set (\`unitylab up\` sets it).
  Headless Unity auto-exits after 15 minutes idle by default (\`--idle <min>\` or \`UNITYLAB_IDLE_DOWN_MIN\`, \`0\` disables). Studio batch scripts
  can run \`.\\unitylab.cmd down --if-headless\` beforehand (exits 0 safely even if a GUI Editor is open).
- **CI / unattended install**: set \`UNITYLAB_NONINTERACTIVE=1\` (or \`UNITYLAB_NO_PROMPT=1\`, \`CI=1\`, or run Unity in \`-batchmode\`) to suppress
  all setup windows and update checks. From CLI: \`unitylab install --game <project> --non-interactive\`.
- **Slim packages (\`--slim\`)**: when using a bridge-only \`.unitypackage\` without \`Assets/UnityLab/Tools/\`, set \`UNITYLAB_TOOLS_ARCHIVE\` to the
  companion \`UnityLab-<ver>-tools.tar.gz\` or install it once via UnityLab window > **Install from file...**.
- **The AI should stop touching Unity while you edit by hand**: tick **Pause AI commands** at the top of the UnityLab window.
`;
}

// build HotPatch (Release, ExternalRoslyn=1) rồi gom công cụ thành tar.gz (tách riêng node runtime để mỗi file asset < 50 MB).
// zeroNode=true: chỉ đóng tools/unitylab.exe native Rust + HotPatch (không kèm node.exe hay tools/*.mjs -> gói ~2 MB).
// -> { buf, files, nodeBuf, nodeFiles, combinedBuf }
function toolsArchive(root, src, version, log, { slim = false, zeroNode = false } = {}) {
  const hot = path.join(root, 'tools', 'hotpatch');
  const hpOut = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-pack-hp-'));
  try {
    log?.('build HotPatch (Release, external Roslyn)…');
    execFileSync('dotnet', ['build', '-c', 'Release', '-p:ExternalRoslyn=1', '-o', hpOut, '--nologo', '-v', 'q'], { cwd: hot, stdio: 'pipe' });
    const entries = [];
    const add = (name, file) => entries.push({ name, data: fs.readFileSync(file) });
    if (!zeroNode) {
      // các module runtime của CLI / MCP (bỏ công cụ nội bộ như selftest, difftest, pack, license...)
      for (const f of fs.readdirSync(path.join(root, 'tools')).filter((x) => x.endsWith('.mjs') && !INTERNAL_TOOL_FILE_RE.test(x)).sort()) {
        add(`tools/${f}`, path.join(root, 'tools', f));
      }
      const clientSub = path.join(root, 'tools', 'client');
      if (fs.existsSync(clientSub)) {
        for (const f of fs.readdirSync(clientSub).filter((x) => x.endsWith('.mjs')).sort()) {
          add(`tools/client/${f}`, path.join(clientSub, f));
        }
      }
      const cliSub = path.join(root, 'tools', 'cli');
      if (fs.existsSync(cliSub)) {
        for (const f of fs.readdirSync(cliSub).filter((x) => x.endsWith('.mjs')).sort()) {
          add(`tools/cli/${f}`, path.join(cliSub, f));
        }
      }
    }
    const stagedExe = path.join(root, 'tools', 'unitylab.exe');
    const releaseExe = path.join(root, 'tools', 'native', 'target', 'release', 'unitylab.exe');
    const exePath = fs.existsSync(stagedExe) ? stagedExe : (fs.existsSync(releaseExe) ? releaseExe : null);
    if (zeroNode && !exePath) {
      throw new Error('zero-node pack requires tools/unitylab.exe (build tools/native first)');
    }
    if (exePath) {
      add('tools/unitylab.exe', exePath);
    }
    const hp = fs.readdirSync(hpOut).filter((f) => HOTPATCH_FILES.test(f));
    if (!hp.includes('HotPatch.dll')) throw new Error('HotPatch build produced no HotPatch.dll');
    for (const f of hp) add(`tools/hotpatch/bin/${f}`, path.join(hpOut, f));
    const cleanVer = String(version).replace(/-protected$/, '');
    // Chỉ nhúng bridge/ trong gói standalone (--slim); gói đầy đủ đã có Assets/UnityLab/* ngoài .unitypackage (LabSetup tự chép sang <home>/bridge/)
    if (slim) {
      const addBridgeDir = (dir, rel) => {
        for (const name of fs.readdirSync(dir).sort()) {
          if (!rel && NOT_COPIED.has(name)) continue;
          const full = path.join(dir, name);
          const r = rel ? `${rel}/${name}` : name;
          if (fs.statSync(full).isDirectory()) addBridgeDir(full, r);
          else add(`bridge/${r}`, full);
        }
      };
      addBridgeDir(src, '');
      const modeManifest = buildPackageModeManifest({ root, src, mode: 'source' });
      entries.push({ name: 'bridge/version.txt', data: Buffer.from(`${cleanVer}\n`, 'utf8') });
      entries.push({ name: 'bridge/version.txt.meta', data: Buffer.from(textFileMeta(fixedGuid('version.txt')), 'utf8') });
      entries.push({ name: 'bridge/package-mode.txt', data: Buffer.from(modeManifest, 'utf8') });
      entries.push({ name: 'bridge/package-mode.txt.meta', data: Buffer.from(textFileMeta(fixedGuid('package-mode.txt')), 'utf8') });
    }
    add('unity-package/package.json', path.join(root, 'unity-package', 'package.json'));
    add('package.json', path.join(root, 'package.json'));
    // README ngắn cho người dùng (README.md của repo là ghi chép nội bộ: đường dẫn máy, tên game, ghi chú phát triển)
    entries.push({ name: 'README.md', data: Buffer.from(sourceUserReadme(cleanVer), 'utf8') });
    // version.txt ĐẦU archive: LabSetup.PackageToolsVersion đọc tar tới khi gặp nó (sau mỗi lần nạp domain).
    // Cài dở không bị coi là đủ nhờ LabSetup.Extract (ghi version.txt + .install-ok sau cùng, bất kể thứ tự trong tar)
    entries.unshift({ name: 'version.txt', data: Buffer.from(version + '\n') });

    const nodeEntries = zeroNode ? [] : nodeRuntimeEntries(root, log);
    if (zeroNode) log?.('node runtime: omitted (--zero-node native Rust standalone package)');
    if (slim) {
      const combinedEntries = [...entries, ...nodeEntries];
      return {
        buf: null,
        files: combinedEntries.length,
        nodeBuf: null,
        nodeFiles: nodeEntries.length,
        combinedBuf: tarGz(combinedEntries),
      };
    }
    const buf = tarGz(entries);
    const nodeBuf = nodeEntries.length ? tarGz(nodeEntries) : null;
    return { buf, files: entries.length, nodeBuf, nodeFiles: nodeEntries.length, combinedBuf: null };
  } finally {
    fs.rmSync(hpOut, { recursive: true, force: true });
  }
}

// ---------- gói ----------

// src: thư mục bản Unity (releases/<bản> hoặc unity-package); out: file .unitypackage.
// slim: bỏ Assets/UnityLab/Tools/ khỏi .unitypackage (~1.2 MB) và xuất file *-tools.tar.gz riêng bên cạnh.
export function pack({ root, src, version, out, slim = false, zeroNode = process.env.UNITYLAB_PACK_ZERO_NODE === '1', log }) {
  const assets = []; // { guid, pathname, meta, data? }
  const walk = (dir, rel) => {
    for (const name of fs.readdirSync(dir).sort()) {
      if (name.endsWith('.meta') || name.startsWith('.')) continue; // Unity bỏ qua file tên bắt đầu bằng '.': gói .unitypackage không mang được (.ignore do lệnh agents ghi)
      if (!rel && NOT_COPIED.has(name)) continue;
      const full = path.join(dir, name);
      const r = rel ? `${rel}/${name}` : name;
      if (!fs.existsSync(full + '.meta')) throw new Error(`missing ${r}.meta (run: node tools/unitylab.mjs meta)`);
      const meta = fs.readFileSync(full + '.meta');
      const pathname = `${INSTALL_PATH}/${r}`;
      if (fs.statSync(full).isDirectory()) {
        assets.push({ guid: guidOf(full + '.meta'), pathname, meta });
        walk(full, r);
      } else assets.push({ guid: guidOf(full + '.meta'), pathname, meta, data: fs.readFileSync(full) });
    }
  };
  assets.push({ guid: fixedGuid(INSTALL_PATH), pathname: INSTALL_PATH, meta: Buffer.from(folderMeta(fixedGuid(INSTALL_PATH))) });
  walk(src, '');
  const cleanVer = String(version).replace(/-protected$/, '');
  const verRel = 'version.txt';
  assets.push({
    guid: fixedGuid(verRel),
    pathname: `${INSTALL_PATH}/${verRel}`,
    meta: Buffer.from(textFileMeta(fixedGuid(verRel))),
    data: Buffer.from(`${cleanVer}\n`),
  });
  const modeRel = 'package-mode.txt';
  assets.push({
    guid: fixedGuid(modeRel),
    pathname: `${INSTALL_PATH}/${modeRel}`,
    meta: Buffer.from(textFileMeta(fixedGuid(modeRel))),
    data: Buffer.from(buildPackageModeManifest({ root, src, mode: 'source' }), 'utf8'),
  });

  const tools = toolsArchive(root, src, version, log, { slim, zeroNode });
  let standaloneToolsPath = null;
  if (!slim) {
    const toolsDir = `${INSTALL_PATH}/Tools`;
    const toolsFile = `${toolsDir}/UnityLab-tools.tar.gz`;
    assets.push({ guid: fixedGuid(toolsDir), pathname: toolsDir, meta: Buffer.from(folderMeta(fixedGuid(toolsDir))) });
    assets.push({ guid: fixedGuid(toolsFile), pathname: toolsFile, meta: Buffer.from(fileMeta(fixedGuid(toolsFile))), data: tools.buf });
    if (tools.nodeBuf) {
      const nodeFile = `${toolsDir}/UnityLab-node.tar.gz`;
      assets.push({ guid: fixedGuid(nodeFile), pathname: nodeFile, meta: Buffer.from(fileMeta(fixedGuid(nodeFile))), data: tools.nodeBuf });
    }
  }

  for (const a of assets) {
    if (a.data && a.data.length > MAX_PACKAGE_ASSET_BYTES) {
      throw new Error(`asset ${a.pathname} is ${(a.data.length / 1e6).toFixed(2)} MB, exceeding the 50.00 MB per-file limit`);
    }
  }

  const seen = new Set();
  const entries = [];
  for (const a of assets) {
    if (seen.has(a.guid)) throw new Error(`duplicate guid ${a.guid} (${a.pathname})`);
    seen.add(a.guid);
    entries.push({ name: a.guid, dir: true });
    if (a.data) entries.push({ name: `${a.guid}/asset`, data: a.data });
    entries.push({ name: `${a.guid}/asset.meta`, data: a.meta });
    entries.push({ name: `${a.guid}/pathname`, data: Buffer.from(a.pathname) });
  }
  const buf = tarGz(entries);
  fs.mkdirSync(path.dirname(out), { recursive: true });
  fs.writeFileSync(out, buf);
  if (slim && tools.combinedBuf) {
    standaloneToolsPath = out.replace(/\.unitypackage$/i, '') + '-tools.tar.gz';
    fs.writeFileSync(standaloneToolsPath, tools.combinedBuf);
  }
  return {
    out,
    slim,
    zeroNode: !!zeroNode,
    assets: assets.length,
    toolsFiles: tools.files,
    toolsBytes: slim ? (tools.combinedBuf?.length || 0) : (tools.buf?.length || 0),
    nodeBytes: tools.nodeBuf?.length || 0,
    standaloneToolsPath,
    bytes: buf.length,
  };
}
