// updater.mjs — signed self-applying auto-update engine for UnityLab (GitHub Releases + ECDSA P-256).
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import zlib from 'node:zlib';
import crypto from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { unitylabHome, updateJson } from './state-file.mjs';
import { debugSwallow } from './debug-log.mjs';

export const UPDATE_REPO = 'ngdinhanh/UnityLab';
export const UPDATER_FEED_TAG = 'updater-feed';
export const DOWNLOAD_PAGE = 'https://github.com/ngdinhanh/UnityLab/releases';
export const RELEASES_PAGE = DOWNLOAD_PAGE;
export const DEFAULT_MANIFEST_URL = `https://github.com/${UPDATE_REPO}/releases/download/${UPDATER_FEED_TAG}/manifest.json`;
const MAX_DOWNLOAD_BYTES = 512 * 1024 * 1024;
const DEFAULT_CACHE_TTL_MS = 6 * 60 * 60 * 1000; // 6 hours
const ALLOWED_HOSTS = new Set([
  'github.com',
  'objects.githubusercontent.com',
  'release-assets.githubusercontent.com',
  'api.github.com',
]);

// Embedded ECDSA P-256 SPKI public key (Base64 DER) matching %USERPROFILE%\.unitylab\release-signing.pem.
// Overridden at build time via __UNITYLAB_UPDATE_PUBKEY_B64__.
export const DEFAULT_UPDATE_PUBKEY_B64 = 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEG3r3TqLppq80vEIVe6bbjxbiFkbzK286uMo2QdxRT4RfwhKP9wItvUNcqypo2GN0HbFTq5NQLYVKLctI/3Amkg==';

function embeddedUpdatePublicKeyB64() {
  if (typeof __UNITYLAB_UPDATE_PUBKEY_B64__ !== 'undefined' && __UNITYLAB_UPDATE_PUBKEY_B64__) {
    return __UNITYLAB_UPDATE_PUBKEY_B64__;
  }
  return DEFAULT_UPDATE_PUBKEY_B64;
}

// ---------- Semver ----------

export function parseSemver(v) {
  const s = String(v || '').trim().replace(/^[vV]/, '').replace(/-protected$/i, '');
  const m = /^(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?$/.exec(s);
  if (!m) return null;
  const pre = m[4] || '';
  if (pre && (pre.includes('..') || pre.startsWith('.') || pre.endsWith('.'))) return null;
  return {
    maj: Number(m[1]),
    min: Number(m[2]),
    pat: Number(m[3] || 0),
    pre,
  };
}

function safeVersionDirName(v) {
  const clean = String(v || '').trim();
  if (!clean || clean.includes('/') || clean.includes('\\') || clean.includes('..') || clean.includes('\0')) {
    throw new Error(`Invalid version directory name: "${v}"`);
  }
  if (!parseSemver(clean) || path.basename(clean) !== clean) {
    throw new Error(`Invalid version directory name: "${v}"`);
  }
  return clean;
}

export function compareSemver(a, b) {
  const pa = parseSemver(a);
  const pb = parseSemver(b);
  if (!pa || !pb) return 0;
  if (pa.maj !== pb.maj) return pa.maj < pb.maj ? -1 : 1;
  if (pa.min !== pb.min) return pa.min < pb.min ? -1 : 1;
  if (pa.pat !== pb.pat) return pa.pat < pb.pat ? -1 : 1;
  if (pa.pre === pb.pre) return 0;
  if (!pa.pre) return 1;  // 0.10.0 > 0.10.0-dev
  if (!pb.pre) return -1;
  return pa.pre < pb.pre ? -1 : 1;
}

export function isNewerVersion(latest, current) {
  return compareSemver(latest, current) > 0;
}

// ---------- ECDSA P-256 Verification ----------

export function canonicalJson(value) {
  if (value === null || typeof value !== 'object') return JSON.stringify(value);
  if (Array.isArray(value)) return '[' + value.map(canonicalJson).join(',') + ']';
  const keys = Object.keys(value).filter((k) => value[k] !== undefined).sort();
  return '{' + keys.map((k) => JSON.stringify(k) + ':' + canonicalJson(value[k])).join(',') + '}';
}

export function canonicalManifestBytes(manifest) {
  const copy = { ...manifest };
  delete copy.manifestSignature;
  return Buffer.from(canonicalJson(copy), 'utf8');
}

function spkiKeyFromB64(pubKeyB64) {
  const clean = String(pubKeyB64 || '').trim();
  if (!clean) throw new Error('Update signing public key is not configured in this build');
  const der = Buffer.from(clean, 'base64');
  return crypto.createPublicKey({ key: der, format: 'der', type: 'spki' });
}

export function verifyBytesP256(dataBuf, sigB64, pubKeyB64 = embeddedUpdatePublicKeyB64()) {
  try {
    const key = spkiKeyFromB64(pubKeyB64);
    const sig = Buffer.from(String(sigB64 || '').trim(), 'base64');
    if (sig.length < 40 || sig.length > 200) return false;
    return crypto.verify('sha256', dataBuf, { key, dsaEncoding: 'der' }, sig);
  } catch (e) {
    debugSwallow('updater.verifyBytesP256', e);
    return false;
  }
}

export function verifyManifestSignature(
  manifest,
  pubKeyB64 = embeddedUpdatePublicKeyB64(),
  { channel = null, minVersion = null } = {}
) {
  if (!manifest || typeof manifest !== 'object' || typeof manifest.manifestSignature !== 'string') return false;
  if (!verifyBytesP256(canonicalManifestBytes(manifest), manifest.manifestSignature, pubKeyB64)) return false;
  if (!parseSemver(manifest.version)) return false;
  if (manifest.minVersion !== undefined && manifest.minVersion !== null) {
    if (typeof manifest.minVersion !== 'string' || !parseSemver(manifest.minVersion)) return false;
    if (compareSemver(manifest.version, manifest.minVersion) < 0) return false;
  }
  if (minVersion && parseSemver(minVersion) && compareSemver(manifest.version, minVersion) < 0) {
    return false;
  }
  if (channel) {
    if (manifest.channel !== undefined && manifest.channel !== null && manifest.channel !== channel) return false;
    if (!manifest.channels || typeof manifest.channels !== 'object' || !manifest.channels[channel]) return false;
  }
  return true;
}

export async function verifyFileSignature(filePath, expectedSha256, sigB64, pubKeyB64 = embeddedUpdatePublicKeyB64()) {
  const key = spkiKeyFromB64(pubKeyB64);
  const sig = Buffer.from(String(sigB64 || '').trim(), 'base64');
  if (sig.length < 40 || sig.length > 200) return { ok: false, reason: 'invalid signature format' };
  for (let attempt = 0; attempt < 6; attempt++) {
    try {
      const hasher = crypto.createHash('sha256');
      const verifier = crypto.createVerify('SHA256');
      await new Promise((resolve, reject) => {
        const rs = fs.createReadStream(filePath);
        rs.on('data', (chunk) => { hasher.update(chunk); verifier.update(chunk); });
        rs.on('error', reject);
        rs.on('end', resolve);
      });
      const actualSha = hasher.digest('hex');
      if (expectedSha256 && actualSha.toLowerCase() !== String(expectedSha256).toLowerCase()) {
        return { ok: false, reason: 'SHA-256 mismatch', actualSha };
      }
      const sigOk = verifier.verify({ key, dsaEncoding: 'der' }, sig);
      if (!sigOk) return { ok: false, reason: 'ECDSA P-256 signature verification failed', actualSha };
      return { ok: true, actualSha };
    } catch (e) {
      if (attempt < 5 && ['EPERM', 'EBUSY', 'EACCES'].includes(e.code)) {
        await new Promise((r) => setTimeout(r, 180));
        continue;
      }
      return { ok: false, reason: e.message };
    }
  }
  return { ok: false, reason: 'could not read file for signature verification' };
}

// ---------- URL Allowlist & Paths ----------

function isAllowedUrl(urlStr, { allowCustomBase = null } = {}) {
  let u;
  try { u = new URL(urlStr); } catch (e) { debugSwallow('updater.isAllowedUrl', e); return false; }
  if (u.username || u.password) return false;
  const host = u.hostname.toLowerCase();
  if (allowCustomBase) {
    try {
      const base = new URL(allowCustomBase);
      if (u.origin === base.origin) return true;
    } catch (e) { debugSwallow('updater.allowCustomBase', e); }
  }
  return u.protocol === 'https:' && ALLOWED_HOSTS.has(host);
}

async function fetchWithSafeRedirects(urlStr, fetchOpts = {}, { allowCustomBase = null, maxHops = 8 } = {}) {
  let curUrl = urlStr;
  for (let hop = 0; hop <= maxHops; hop++) {
    if (!isAllowedUrl(curUrl, { allowCustomBase })) {
      throw new Error(`Redirected or targeted untrusted host: ${curUrl}`);
    }
    const resp = await fetch(curUrl, { ...fetchOpts, redirect: 'manual' });
    if (resp.status >= 300 && resp.status < 400) {
      const loc = resp.headers.get('location');
      try { await resp.body?.cancel(); } catch (e) { debugSwallow('updater.redirectBodyCancel', e); }
      if (!loc) throw new Error(`HTTP ${resp.status} redirect missing Location header`);
      const nextUrl = new URL(loc, curUrl).toString();
      if (!isAllowedUrl(nextUrl, { allowCustomBase })) {
        throw new Error(`Update redirected to untrusted host: ${nextUrl}`);
      }
      curUrl = nextUrl;
      continue;
    }
    return { resp, finalUrl: curUrl };
  }
  throw new Error('Update server exceeded maximum HTTP redirect hops');
}

export function updateRootDir() {
  return path.join(os.tmpdir(), 'UnityLab-update');
}

export function cleanupOldDownloads(currentVersion) {
  const root = updateRootDir();
  if (!fs.existsSync(root)) return;
  let entries;
  try { entries = fs.readdirSync(root, { withFileTypes: true }); }
  catch (e) { debugSwallow('updater.cleanupOld.readdir', e); return; }
  for (const e of entries) {
    if (!e.isDirectory()) continue;
    if (parseSemver(e.name) && isNewerVersion(e.name, currentVersion)) continue;
    try { fs.rmSync(path.join(root, e.name), { recursive: true, force: true }); }
    catch (err) { debugSwallow('updater.cleanupOld.rm', err); }
  }
}

export function currentInstalledVersion(homeDir = unitylabHome()) {
  try {
    const v = fs.readFileSync(path.join(homeDir, 'version.txt'), 'utf8').trim();
    if (v) return v;
  } catch (e) { debugSwallow('updater.curVer.txt', e); }
  try {
    const p = JSON.parse(fs.readFileSync(path.join(homeDir, 'unity-package', 'package.json'), 'utf8'));
    if (p?.version) return String(p.version);
  } catch (e) { debugSwallow('updater.curVer.pkg', e); }
  return '0.0.0';
}

function installedNodeVersion(homeDir) {
  try {
    return fs.readFileSync(path.join(homeDir, 'node', 'version.txt'), 'utf8').trim();
  } catch (e) {
    debugSwallow('updater.nodeVer', e);
    return process.version;
  }
}

export function registerProjectInstall(projectPath, homeDir = unitylabHome()) {
  const abs = path.resolve(projectPath).replace(/[\\/]+$/, '');
  const installsFile = path.join(homeDir, 'state', 'installs.json');
  updateJson(installsFile, (cur) => {
    const existingKey = Object.keys(cur).find((k) => k.toLowerCase() === abs.toLowerCase());
    if (existingKey && existingKey !== abs) delete cur[existingKey];
    const prev = existingKey ? cur[existingKey] : {};
    cur[abs] = {
      channel: prev.channel || 'current',
      installedAt: prev.installedAt || new Date().toISOString(),
      lastSeenAt: new Date().toISOString(),
    };
  }, {});
}

// ---------- Check For Update ----------

export async function checkForUpdate({
  homeDir = unitylabHome(),
  currentVersion = null,
  channel = 'release',
  minVersion = null,
  force = false,
  cacheTtlMs = DEFAULT_CACHE_TTL_MS,
  manifestUrl = null,
  publicKeyB64 = null,
} = {}) {
  const curVer = currentVersion || currentInstalledVersion(homeDir);
  if (!force && process.env.UNITYLAB_NO_UPDATE_CHECK === '1') {
    return { ok: true, current: curVer, hasUpdate: false, skipped: true, reason: 'disabled by UNITYLAB_NO_UPDATE_CHECK' };
  }

  const customUrl = manifestUrl || process.env.UNITYLAB_UPDATE_URL || null;
  const targetUrl = customUrl || DEFAULT_MANIFEST_URL;
  const pubKey = publicKeyB64 || embeddedUpdatePublicKeyB64();
  if (!pubKey) {
    return { ok: false, current: curVer, hasUpdate: false, error: 'update signing public key is not embedded in this build' };
  }

  const cacheFile = path.join(homeDir, 'state', 'update-check.json');
  if (!force && !customUrl) {
    try {
      const cached = JSON.parse(fs.readFileSync(cacheFile, 'utf8'));
      if (cached && cached.checkedAt && (Date.now() - cached.checkedAt) < cacheTtlMs && cached.current === curVer && cached.channel === channel) {
        return { ...cached.result, cached: true };
      }
    } catch (e) {
      if (e?.code !== 'ENOENT') debugSwallow('updater.readCache', e);
    }
  }

  if (!isAllowedUrl(targetUrl, { allowCustomBase: customUrl })) {
    return { ok: false, current: curVer, hasUpdate: false, error: `blocked update URL: ${targetUrl}` };
  }

  let resp;
  let finalUrl = targetUrl;
  try {
    ({ resp, finalUrl } = await fetchWithSafeRedirects(targetUrl, {
      headers: { 'User-Agent': `UnityLab/${curVer}`, Accept: 'application/json' },
      signal: AbortSignal.timeout(15000),
    }, { allowCustomBase: customUrl }));
  } catch (e) {
    const msg = /untrusted host/i.test(e.message) ? e.message : `Could not reach update server: ${e.message}`;
    return { ok: false, current: curVer, hasUpdate: false, error: msg };
  }

  if (!isAllowedUrl(finalUrl || resp.url || targetUrl, { allowCustomBase: customUrl })) {
    return { ok: false, current: curVer, hasUpdate: false, error: `Update redirected to untrusted host: ${finalUrl || resp.url}` };
  }
  if (!resp.ok) {
    return { ok: false, current: curVer, hasUpdate: false, error: `Update server returned HTTP ${resp.status}` };
  }

  let manifest;
  try { manifest = await resp.json(); }
  catch (e) {
    debugSwallow('updater.parseManifest', e);
    return { ok: false, current: curVer, hasUpdate: false, error: 'Update manifest is not valid JSON' };
  }

  if (!verifyManifestSignature(manifest, pubKey, { channel, minVersion })) {
    const chMissing = manifest && typeof manifest === 'object' && (!manifest.channels?.[channel] && (!manifest.channel || manifest.channel === channel));
    return {
      ok: false,
      current: curVer,
      hasUpdate: false,
      error: chMissing && verifyManifestSignature(manifest, pubKey)
        ? `Release ${manifest.version || ''} has no "${channel}" channel or failed channel/minVersion constraint`
        : 'Update manifest ECDSA signature verification failed',
    };
  }

  const latest = String(manifest.version || '').trim();
  if (!parseSemver(latest)) {
    return { ok: false, current: curVer, hasUpdate: false, error: `Invalid version in manifest: "${latest}"` };
  }

  const pageUrl = (typeof manifest.pageUrl === 'string' && (
    manifest.pageUrl.startsWith(DOWNLOAD_PAGE) || isAllowedUrl(manifest.pageUrl, { allowCustomBase: customUrl })
  ))
    ? manifest.pageUrl
    : RELEASES_PAGE;

  if (!isNewerVersion(latest, curVer)) {
    const res = { ok: true, current: curVer, latest, channel, hasUpdate: false, pageUrl };
    try { fs.mkdirSync(path.dirname(cacheFile), { recursive: true }); fs.writeFileSync(cacheFile, JSON.stringify({ checkedAt: Date.now(), current: curVer, channel, result: res })); }
    catch (e) { debugSwallow('updater.writeCacheNoUpdate', e); }
    return res;
  }

  const minUpd = manifest.minUpdaterVersion ? String(manifest.minUpdaterVersion) : null;
  const manualRequired = !!(minUpd && compareSemver(curVer, minUpd) < 0);

  const chObj = manifest.channels?.[channel] || manifest.channels?.release || manifest.channels?.protected;
  if (!chObj) {
    return { ok: false, current: curVer, latest, hasUpdate: false, error: `Release ${latest} has no "${channel}" channel` };
  }

  const myNodeVer = installedNodeVersion(homeDir);
  const needFullNode = !!(manifest.nodeVersion && myNodeVer && myNodeVer !== manifest.nodeVersion);
  const chosenKind = (!needFullNode && chObj.update) ? 'update' : (chObj.full ? 'full' : (chObj.update ? 'update' : null));
  const chosen = chosenKind ? chObj[chosenKind] : null;
  if (!chosen || !chosen.url || !chosen.sha256 || !chosen.signature) {
    return { ok: false, current: curVer, latest, hasUpdate: false, error: `Release ${latest} is missing signed asset metadata` };
  }
  if (!isAllowedUrl(chosen.url, { allowCustomBase: customUrl })) {
    return { ok: false, current: curVer, latest, hasUpdate: false, error: `Release ${latest} asset URL is not on an allowed host` };
  }

  const res = {
    ok: true,
    current: curVer,
    latest,
    channel,
    minVersion: manifest.minVersion || null,
    hasUpdate: true,
    manualRequired,
    kind: chosenKind,
    asset: {
      name: chosen.asset || path.basename(new URL(chosen.url).pathname),
      url: chosen.url,
      sha256: chosen.sha256,
      size: Number(chosen.size) || 0,
      signature: chosen.signature,
    },
    notes: Array.isArray(manifest.notes) ? manifest.notes.map(String) : [],
    releasedAt: manifest.releasedAt || null,
    pageUrl,
    customBase: customUrl || null,
  };
  try {
    fs.mkdirSync(path.dirname(cacheFile), { recursive: true });
    fs.writeFileSync(cacheFile, JSON.stringify({ checkedAt: Date.now(), current: curVer, channel, result: res }));
  } catch (e) { debugSwallow('updater.writeCacheUpdate', e); }
  return res;
}

// ---------- Download & Streaming Verification ----------

export async function downloadAndVerify(updateInfo, { publicKeyB64 = null, onProgress = null } = {}) {
  if (!updateInfo?.hasUpdate || !updateInfo.asset) throw new Error('No update available to download');
  const pubKey = publicKeyB64 || embeddedUpdatePublicKeyB64();
  const keyObj = spkiKeyFromB64(pubKey);
  const sigBuf = Buffer.from(String(updateInfo.asset.signature || '').trim(), 'base64');
  if (sigBuf.length < 40 || sigBuf.length > 200) throw new Error('Invalid ECDSA signature metadata');

  const customBase = updateInfo.customBase || process.env.UNITYLAB_UPDATE_URL || null;
  if (!isAllowedUrl(updateInfo.asset.url, { allowCustomBase: customBase })) {
    throw new Error(`Refused to download from untrusted host: ${updateInfo.asset.url}`);
  }

  const verFolder = safeVersionDirName(updateInfo.latest);
  const rootDir = updateRootDir();
  fs.mkdirSync(rootDir, { recursive: true, mode: 0o700 });
  try { fs.chmodSync(rootDir, 0o700); } catch (e) { debugSwallow('updater.chmodRoot', e); }
  const verDir = path.join(rootDir, verFolder);
  fs.mkdirSync(verDir, { recursive: true, mode: 0o700 });
  try { fs.chmodSync(verDir, 0o700); } catch (e) { debugSwallow('updater.chmodVerDir', e); }
  const safeName = path.basename(updateInfo.asset.name).replace(/[^A-Za-z0-9._-]/g, '_');
  const finalPath = path.join(verDir, safeName);

  // Reuse already-downloaded verified file if present (and not a symlink)
  let existingIsRegular = false;
  try { existingIsRegular = fs.lstatSync(finalPath).isFile(); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('updater.lstatExisting', e); }
  if (existingIsRegular) {
    const existing = await verifyFileSignature(finalPath, updateInfo.asset.sha256, updateInfo.asset.signature, pubKey);
    if (existing.ok) {
      return {
        version: updateInfo.latest,
        kind: updateInfo.kind,
        filePath: finalPath,
        sha256: existing.actualSha,
        signature: updateInfo.asset.signature,
        reused: true,
      };
    }
    try { fs.rmSync(finalPath, { force: true }); } catch (e) { debugSwallow('updater.rmInvalidCached', e); }
  }

  const dlTmpDir = fs.mkdtempSync(path.join(verDir, 'dl-'));
  try { fs.chmodSync(dlTmpDir, 0o700); } catch (e) { debugSwallow('updater.chmodDlTmp', e); }
  const partPath = path.join(dlTmpDir, `${safeName}.part`);
  let resp;
  let finalUrl = updateInfo.asset.url;
  try {
    ({ resp, finalUrl } = await fetchWithSafeRedirects(updateInfo.asset.url, {
      headers: { 'User-Agent': `UnityLab/${updateInfo.current || '0.0.0'}` },
      signal: AbortSignal.timeout(300000),
    }, { allowCustomBase: customBase }));
  } catch (e) {
    try { fs.rmSync(dlTmpDir, { recursive: true, force: true }); } catch (ce) { debugSwallow('updater.rmDlTmpOnFetch', ce); }
    if (/untrusted host/i.test(e.message)) throw e;
    throw new Error(`Download failed: ${e.message}`);
  }

  if (!isAllowedUrl(finalUrl || resp.url || updateInfo.asset.url, { allowCustomBase: customBase })) {
    try { fs.rmSync(dlTmpDir, { recursive: true, force: true }); } catch (ce) { debugSwallow('updater.rmDlTmpRedirect', ce); }
    throw new Error(`Download redirected to untrusted host: ${finalUrl || resp.url}`);
  }
  if (!resp.ok || !resp.body) {
    try { fs.rmSync(dlTmpDir, { recursive: true, force: true }); } catch (ce) { debugSwallow('updater.rmDlTmpHttp', ce); }
    throw new Error(`Download failed (HTTP ${resp.status})`);
  }

  const hasher = crypto.createHash('sha256');
  const verifier = crypto.createVerify('SHA256');
  const ws = fs.createWriteStream(partPath, { mode: 0o600 });
  let done = 0;
  try {
    for await (const chunk of resp.body) {
      const buf = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
      done += buf.length;
      if (done > MAX_DOWNLOAD_BYTES) throw new Error('Update package exceeds maximum allowed size');
      hasher.update(buf);
      verifier.update(buf);
      if (!ws.write(buf)) await new Promise((r) => ws.once('drain', r));
      if (onProgress) onProgress(done, updateInfo.asset.size || 0);
    }
    await new Promise((resolve, reject) => { ws.on('error', reject); ws.end(resolve); });

    const actualSha = hasher.digest('hex');
    if (actualSha.toLowerCase() !== String(updateInfo.asset.sha256).toLowerCase()) {
      throw new Error('SHA-256 mismatch; downloaded file discarded');
    }
    if (!verifier.verify({ key: keyObj, dsaEncoding: 'der' }, sigBuf)) {
      throw new Error('ECDSA P-256 signature verification failed; downloaded file discarded');
    }

    // Move verified file into finalPath (retry briefly for Windows Defender scan handle)
    let renamed = false;
    let lastErr = null;
    for (let attempt = 0; attempt < 8; attempt++) {
      try {
        try { if (fs.existsSync(finalPath)) fs.rmSync(finalPath, { force: true }); } catch (re) { debugSwallow('updater.rmOldFinal', re); }
        fs.renameSync(partPath, finalPath);
        renamed = true;
        break;
      } catch (e) {
        lastErr = e;
        await new Promise((r) => setTimeout(r, 200));
      }
    }
    if (!renamed) {
      throw new Error(`Could not save downloaded update (antivirus scanning?): ${lastErr?.message}`);
    }

    return {
      version: updateInfo.latest,
      kind: updateInfo.kind,
      filePath: finalPath,
      sha256: actualSha,
      signature: updateInfo.asset.signature,
      reused: false,
    };
  } catch (e) {
    try { ws.destroy(); } catch (de) { debugSwallow('updater.destroyWs', de); }
    throw e;
  } finally {
    try { fs.rmSync(dlTmpDir, { recursive: true, force: true }); } catch (ce) { debugSwallow('updater.rmDlTmpFinally', ce); }
  }
}

// ---------- Tar.gz extraction (ustar) ----------

function readTarGzEntries(gzBuf) {
  const raw = zlib.gunzipSync(gzBuf, { maxOutputLength: MAX_DOWNLOAD_BYTES });
  const out = [];
  let pos = 0;
  while (pos + 512 <= raw.length) {
    const hdr = raw.subarray(pos, pos + 512);
    pos += 512;
    let allZero = true;
    for (let i = 0; i < 512; i++) { if (hdr[i] !== 0) { allZero = false; break; } }
    if (allZero) break;
    const nul = (b) => { const idx = b.indexOf(0); return (idx >= 0 ? b.subarray(0, idx) : b).toString('utf8'); };
    const baseName = nul(hdr.subarray(0, 100));
    const prefix = nul(hdr.subarray(345, 500));
    const name = prefix ? `${prefix}/${baseName}` : baseName;
    if (!name) throw new Error('Malformed tar header: empty entry name');
    const sizeStr = nul(hdr.subarray(124, 136)).trim();
    if (sizeStr && !/^[0-7]+$/.test(sizeStr)) {
      throw new Error(`Malformed tar header: invalid octal size "${sizeStr}"`);
    }
    const size = sizeStr ? parseInt(sizeStr, 8) : 0;
    if (!Number.isSafeInteger(size) || size < 0 || size > MAX_DOWNLOAD_BYTES || pos + size > raw.length) {
      throw new Error(`Malformed tar entry size (${size}) for ${name}`);
    }
    const typeFlag = String.fromCharCode(hdr[156] || 48);
    const data = size > 0 ? Buffer.from(raw.subarray(pos, pos + size)) : Buffer.alloc(0);
    const padded = Math.ceil(size / 512) * 512;
    if (padded < size || pos + padded > raw.length + 511) {
      throw new Error(`Tar entry overflow for ${name}`);
    }
    pos += padded;
    out.push({ name, typeFlag, data });
  }
  return out;
}

function extractTarGzSafe(gzBuf, destDir) {
  const root = path.resolve(destDir);
  fs.mkdirSync(root, { recursive: true, mode: 0o700 });
  const prefix = root.endsWith(path.sep) ? root : root + path.sep;
  let count = 0;
  for (const e of readTarGzEntries(gzBuf)) {
    if (e.typeFlag !== '0' && e.typeFlag !== '\0') continue;
    const rawSlash = String(e.name || '').replace(/\\/g, '/').replace(/^\/+/, '');
    if (!rawSlash || rawSlash.includes('\0') || /^[A-Za-z]:/.test(rawSlash)) continue;
    const clean = path.posix.normalize(rawSlash);
    if (!clean || clean === '.' || clean === '..' || clean.startsWith('../') || clean.split('/').includes('..')) continue;
    const full = path.resolve(root, clean);
    if (!full.toLowerCase().startsWith(prefix.toLowerCase())) continue;
    fs.mkdirSync(path.dirname(full), { recursive: true, mode: 0o700 });
    fs.writeFileSync(full, e.data);
    count++;
  }
  return count;
}

// ---------- Stage & Delegate to New Release's apply-update.mjs ----------

export async function stageAndApplyUpdate({
  downloaded,
  homeDir = unitylabHome(),
  project = null,
  allProjects = true,
  forceGit = false,
  noRefresh = false,
  allowPlay = false,
  publicKeyB64 = null,
}) {
  if (!downloaded?.filePath || !fs.existsSync(downloaded.filePath)) {
    throw new Error('Downloaded update file not found');
  }
  const pubKey = publicKeyB64 || embeddedUpdatePublicKeyB64();
  const keyObj = spkiKeyFromB64(pubKey);
  const sigBuf = Buffer.from(String(downloaded.signature || '').trim(), 'base64');
  if (sigBuf.length < 40 || sigBuf.length > 200) {
    throw new Error('Pre-apply verification failed: invalid signature format');
  }

  // Single-read verification from one opened descriptor to eliminate TOCTOU between verify and extract.
  let fileBuf;
  const fd = fs.openSync(downloaded.filePath, 'r');
  try {
    const st = fs.fstatSync(fd);
    if (!st.isFile()) throw new Error('Pre-apply verification failed: downloaded path is not a regular file');
    if (st.size > MAX_DOWNLOAD_BYTES) throw new Error('Pre-apply verification failed: file exceeds maximum allowed size');
    fileBuf = fs.readFileSync(fd);
  } finally {
    fs.closeSync(fd);
  }

  const actualSha = crypto.createHash('sha256').update(fileBuf).digest('hex');
  if (downloaded.sha256 && actualSha.toLowerCase() !== String(downloaded.sha256).toLowerCase()) {
    throw new Error('Pre-apply verification failed: SHA-256 mismatch');
  }
  if (!crypto.verify('sha256', fileBuf, { key: keyObj, dsaEncoding: 'der' }, sigBuf)) {
    throw new Error('Pre-apply verification failed: ECDSA P-256 signature verification failed');
  }

  const stageParent = updateRootDir();
  fs.mkdirSync(stageParent, { recursive: true, mode: 0o700 });
  try { fs.chmodSync(stageParent, 0o700); } catch (e) { debugSwallow('updater.chmodStageParent', e); }
  const stageDir = fs.mkdtempSync(path.join(stageParent, 'staged-'));
  try { fs.chmodSync(stageDir, 0o700); } catch (e) { debugSwallow('updater.chmodStageDir', e); }
  try {
    if (downloaded.kind === 'full' || downloaded.filePath.endsWith('.unitypackage')) {
      // Unpack outer .unitypackage to locate Tools tarballs (split tools + node) and outer Assets/UnityLab/* bridge files
      const outer = readTarGzEntries(fileBuf);
      const byGuid = new Map();
      for (const e of outer) {
        const m = /^([0-9a-f]{32})\/(pathname|asset|asset\.meta)$/.exec(e.name);
        if (!m) continue;
        const rec = byGuid.get(m[1]) || {};
        rec[m[2]] = e.data;
        byGuid.set(m[1], rec);
      }
      let innerTar = null;
      let innerNodeTar = null;
      const outerBridge = [];
      for (const rec of byGuid.values()) {
        const p = rec.pathname ? rec.pathname.toString('utf8').replace(/\r?\n.*$/, '').trim() : '';
        if (!p) continue;
        if (p === 'Assets/UnityLab/Tools/UnityLab-tools.tar.gz') {
          innerTar = rec.asset || null;
        } else if (p === 'Assets/UnityLab/Tools/UnityLab-node.tar.gz') {
          innerNodeTar = rec.asset || null;
        } else if (p.startsWith('Assets/UnityLab/') && p !== 'Assets/UnityLab/Tools' && !p.startsWith('Assets/UnityLab/Tools/')) {
          const rel = p.slice('Assets/UnityLab/'.length);
          if (!rel || rel.startsWith('.')) continue;
          if (rec.asset !== undefined) outerBridge.push({ rel, data: rec.asset });
          if (rec['asset.meta'] !== undefined) outerBridge.push({ rel: `${rel}.meta`, data: rec['asset.meta'] });
        }
      }
      if (!innerTar) throw new Error('Full package is missing Assets/UnityLab/Tools/UnityLab-tools.tar.gz');
      extractTarGzSafe(innerTar, stageDir);
      if (innerNodeTar) extractTarGzSafe(innerNodeTar, stageDir);
      // v1.0.3+ omits duplicate bridge/ from inner UnityLab-tools.tar.gz; reconstruct stageDir/bridge/ from outer assets
      const stagedBridge = path.join(stageDir, 'bridge');
      if (!fs.existsSync(stagedBridge) && outerBridge.length > 0) {
        const bridgeRoot = path.resolve(stagedBridge);
        const bridgePrefix = bridgeRoot + path.sep;
        for (const item of outerBridge) {
          const clean = path.posix.normalize(item.rel.replace(/\\/g, '/').replace(/^\/+/, ''));
          if (!clean || clean === '.' || clean === '..' || clean.startsWith('../') || clean.split('/').includes('..')) continue;
          const full = path.resolve(bridgeRoot, clean);
          if (!full.toLowerCase().startsWith(bridgePrefix.toLowerCase())) continue;
          fs.mkdirSync(path.dirname(full), { recursive: true, mode: 0o700 });
          fs.writeFileSync(full, item.data);
        }
      }
    } else {
      extractTarGzSafe(fileBuf, stageDir);
    }

    const applyScript = path.join(stageDir, 'tools', 'apply-update.mjs');
    if (!fs.existsSync(applyScript)) {
      throw new Error('Staged update is missing tools/apply-update.mjs');
    }

    // Prefer staged node.exe if this release upgrades Node; otherwise bundled home node.exe or current process.execPath
    const stagedNode = path.join(stageDir, 'node', 'node.exe');
    const homeNode = path.join(homeDir, 'node', 'node.exe');
    const nodeBin = fs.existsSync(stagedNode) ? stagedNode : fs.existsSync(homeNode) ? homeNode : process.execPath;

    const args = [applyScript, '--staged', stageDir, '--home', homeDir, '--json'];
    if (project) args.push('--project', project);
    if (allProjects) args.push('--all-projects');
    if (forceGit) args.push('--force-git');
    if (noRefresh) args.push('--no-refresh');
    if (allowPlay) args.push('--allow-play');

    const r = spawnSync(nodeBin, args, {
      encoding: 'utf8',
      timeout: 180000,
      windowsHide: true,
      env: { ...process.env, UNITYLAB_NO_SERVE: '1' },
    });
    const stdout = (r.stdout || '').trim();
    const stderr = (r.stderr || '').trim();
    let parsed = null;
    try { parsed = JSON.parse(stdout.split(/\r?\n/).pop() || '{}'); }
    catch (e) { debugSwallow('updater.parseApplyOut', e); }
    if (r.status !== 0 || !parsed?.ok) {
      throw new Error(parsed?.error || stderr || stdout || `apply-update exited with code ${r.status}`);
    }
    cleanupOldDownloads(parsed.version || downloaded.version);
    return parsed;
  } finally {
    try { fs.rmSync(stageDir, { recursive: true, force: true, maxRetries: 6, retryDelay: 150 }); }
    catch (e) { debugSwallow('updater.rmStageFinally', e); }
  }
}
