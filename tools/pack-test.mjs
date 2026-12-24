// pack-test.mjs — helper to unpack .unitypackage archives safely for packaging tests.
import fs from 'node:fs';
import path from 'node:path';
import { readTarGzEntries } from './tar.mjs';

function resolveSafeTarPath(rootDir, entryName) {
  const raw = String(entryName || '').replace(/\\/g, '/').replace(/^\/+/, '');
  if (!raw || raw.includes('\0')) return null;
  if (path.isAbsolute(raw) || /^[A-Za-z]:/.test(raw)) {
    throw new Error(`Unsafe absolute tar entry path rejected: ${entryName}`);
  }
  const normRel = path.posix.normalize(raw).replace(/\/+$/, '');
  if (!normRel || normRel === '.') return null;
  if (normRel === '..' || normRel.startsWith('../') || normRel.split('/').includes('..')) {
    throw new Error(`Unsafe tar path traversal rejected (Tar-Slip): ${entryName}`);
  }
  const root = path.resolve(rootDir);
  const prefix = root.endsWith(path.sep) ? root : root + path.sep;
  const full = path.resolve(root, normRel);
  if (full !== root && !full.toLowerCase().startsWith(prefix.toLowerCase())) {
    throw new Error(`Tar entry escapes destination directory: ${entryName}`);
  }
  return full;
}

function extractTarGzToDir(gzBuf, destDir) {
  const entries = readTarGzEntries(gzBuf);
  const root = path.resolve(destDir);
  fs.mkdirSync(root, { recursive: true });
  for (const e of entries) {
    const full = resolveSafeTarPath(root, e.name);
    if (!full) continue;
    const rawSlash = String(e.name || '').replace(/\\/g, '/');
    if (e.typeFlag === '5' || rawSlash.endsWith('/')) {
      fs.mkdirSync(full, { recursive: true });
    } else if (e.typeFlag === '0' || e.typeFlag === '\0') {
      fs.mkdirSync(path.dirname(full), { recursive: true });
      fs.writeFileSync(full, e.data);
    }
  }
}

export function unpackUnityPackage(pkgFile, { bridgeDestDir, toolsDestDir, standaloneToolsFile } = {}) {
  const outer = readTarGzEntries(fs.readFileSync(pkgFile));
  const byGuid = new Map();
  for (const e of outer) {
    const m = /^([0-9a-f]{32})\/(pathname|asset|asset\.meta)$/.exec(e.name);
    if (!m) continue;
    let r = byGuid.get(m[1]);
    if (!r) { r = {}; byGuid.set(m[1], r); }
    if (m[2] === 'pathname') r.pathname = e.data.toString('utf8').trim();
    else if (m[2] === 'asset') r.asset = e.data;
    else if (m[2] === 'asset.meta') r.meta = e.data;
  }

  let toolsTarGz = null;
  let nodeTarGz = null;
  for (const r of byGuid.values()) {
    if (!r.pathname) continue;
    if (r.pathname === 'Assets/UnityLab/Tools/UnityLab-tools.tar.gz') {
      toolsTarGz = r.asset;
    } else if (r.pathname === 'Assets/UnityLab/Tools/UnityLab-node.tar.gz') {
      nodeTarGz = r.asset;
    }
    if (bridgeDestDir) {
      const full = resolveSafeTarPath(bridgeDestDir, r.pathname);
      if (!full) continue;
      if (r.asset !== undefined) {
        fs.mkdirSync(path.dirname(full), { recursive: true });
        fs.writeFileSync(full, r.asset);
      } else {
        fs.mkdirSync(full, { recursive: true });
      }
      if (r.meta) {
        fs.mkdirSync(path.dirname(full), { recursive: true });
        fs.writeFileSync(full + '.meta', r.meta);
      }
    }
  }

  if (toolsDestDir) {
    if (standaloneToolsFile && fs.existsSync(standaloneToolsFile)) {
      extractTarGzToDir(fs.readFileSync(standaloneToolsFile), toolsDestDir);
    } else if (toolsTarGz) {
      extractTarGzToDir(toolsTarGz, toolsDestDir);
    }
    if (nodeTarGz) {
      extractTarGzToDir(nodeTarGz, toolsDestDir);
    }
    if (!fs.existsSync(path.join(toolsDestDir, 'bridge', 'version.txt'))) {
      const bridgeOut = path.join(toolsDestDir, 'bridge');
      for (const r of byGuid.values()) {
        const p = r.pathname || '';
        if (!p.startsWith('Assets/UnityLab/') || p === 'Assets/UnityLab/Tools' || p.startsWith('Assets/UnityLab/Tools/')) continue;
        const rel = p.slice('Assets/UnityLab/'.length);
        const full = resolveSafeTarPath(bridgeOut, rel);
        if (!full) continue;
        if (r.asset !== undefined) {
          fs.mkdirSync(path.dirname(full), { recursive: true });
          fs.writeFileSync(full, r.asset);
        } else {
          fs.mkdirSync(full, { recursive: true });
        }
        if (r.meta) {
          fs.mkdirSync(path.dirname(full + '.meta'), { recursive: true });
          fs.writeFileSync(full + '.meta', r.meta);
        }
      }
    }
  }
}
