#!/usr/bin/env node
// release.mjs — owner-only release signing & GitHub Releases publisher for UnityLab (NEVER shipped in packages).
// Signs update archives & manifest.json with ECDSA P-256 (%USERPROFILE%\.unitylab\release-signing.pem),
// normalized to canonical low-S DER (100% compatible with Node/OpenSSL and RustCrypto p256).
//
// Usage:
//   node tools/release.mjs --init-key
//   node tools/release.mjs --dry-run [--dev] [--ref-project <unity6-proj>]
//   GITHUB_TOKEN=... node tools/release.mjs [--repo ngdinhanh/UnityLab]
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { canonicalManifestBytes, UPDATE_REPO, UPDATER_FEED_TAG, DOWNLOAD_PAGE } from './updater.mjs';
import { readTarGzEntries, makeTarGz } from './tar.mjs';
import { pack } from './pack.mjs';
import { debugSwallow } from './debug-log.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const RELEASE_KEY_FILENAME = 'release-signing.pem';

export function releaseKeyDir() {
  return path.join(os.homedir(), '.unitylab');
}

const P256_N = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;
const P256_HALF_N = P256_N >> 1n;

function encodeDerInt(v) {
  let hex = v.toString(16);
  if (hex.length % 2) hex = '0' + hex;
  let buf = Buffer.from(hex, 'hex');
  while (buf.length > 1 && buf[0] === 0) buf = buf.subarray(1);
  if (buf[0] & 0x80) buf = Buffer.concat([Buffer.from([0x00]), buf]);
  return Buffer.concat([Buffer.from([0x02, buf.length]), buf]);
}

export function normalizeP256DerLowS(der) {
  if (!Buffer.isBuffer(der) || der.length < 8 || der[0] !== 0x30 || der[2] !== 0x02) {
    throw new Error('Invalid ECDSA DER signature');
  }
  const rLen = der[3];
  const rEnd = 4 + rLen;
  if (rEnd + 2 >= der.length || der[rEnd] !== 0x02) throw new Error('Invalid ECDSA DER s-tag');
  const sLen = der[rEnd + 1];
  const sEnd = rEnd + 2 + sLen;
  if (sEnd !== der.length) throw new Error('Invalid ECDSA DER length');
  const r = BigInt('0x' + der.subarray(4, rEnd).toString('hex'));
  let s = BigInt('0x' + der.subarray(rEnd + 2, sEnd).toString('hex'));
  if (s > P256_HALF_N) s = P256_N - s;
  if (s <= 0n || s > P256_HALF_N) throw new Error('Failed to normalize s to low-S');
  const body = Buffer.concat([encodeDerInt(r), encodeDerInt(s)]);
  return Buffer.concat([Buffer.from([0x30, body.length]), body]);
}

function parseReleaseKeyInfo(keyFile, privatePem, created = false) {
  const privObj = crypto.createPrivateKey(privatePem);
  const pubObj = crypto.createPublicKey(privObj);
  const spkiDer = pubObj.export({ type: 'spki', format: 'der' });
  const publicB64 = spkiDer.toString('base64');
  const publicPem = pubObj.export({ type: 'spki', format: 'pem' });
  const fingerprint = 'SHA256:' + crypto.createHash('sha256').update(spkiDer).digest('hex').slice(0, 16);
  return { keyFile, created, privatePem, publicPem, publicB64, fingerprint };
}

export function initReleaseKey(ownerDir = releaseKeyDir(), { force = false } = {}) {
  fs.mkdirSync(ownerDir, { recursive: true });
  const keyFile = path.join(ownerDir, RELEASE_KEY_FILENAME);
  if (fs.existsSync(keyFile) && !force) {
    return { ...parseReleaseKeyInfo(keyFile, fs.readFileSync(keyFile, 'utf8'), false), alreadyExisted: true };
  }
  const { privateKey } = crypto.generateKeyPairSync('ec', {
    namedCurve: 'prime256v1',
    privateKeyEncoding: { type: 'pkcs8', format: 'pem' },
    publicKeyEncoding: { type: 'spki', format: 'pem' },
  });
  fs.writeFileSync(keyFile, privateKey, { mode: 0o600 });
  return { ...parseReleaseKeyInfo(keyFile, privateKey, true), alreadyExisted: false };
}

export function loadReleaseKey(ownerDir = releaseKeyDir()) {
  const keyFile = path.join(ownerDir, RELEASE_KEY_FILENAME);
  if (!fs.existsSync(keyFile)) {
    throw new Error(`Release signing key not found: ${keyFile}. Run "node tools/release.mjs --init-key" first.`);
  }
  return parseReleaseKeyInfo(keyFile, fs.readFileSync(keyFile, 'utf8'), false);
}

export function tryLoadReleasePublicKey(ownerDir = releaseKeyDir()) {
  const keyFile = path.join(ownerDir, RELEASE_KEY_FILENAME);
  if (!fs.existsSync(keyFile)) return null;
  return parseReleaseKeyInfo(keyFile, fs.readFileSync(keyFile, 'utf8'), false);
}

export function signBytesP256(buf, privatePem) {
  const privKey = crypto.createPrivateKey(privatePem);
  const pubKey = crypto.createPublicKey(privKey);
  const rawDer = crypto.sign('sha256', buf, { key: privKey, dsaEncoding: 'der' });
  const normDer = normalizeP256DerLowS(rawDer);
  if (!crypto.verify('sha256', buf, { key: pubKey, dsaEncoding: 'der' }, normDer)) {
    throw new Error('Normalized low-S ECDSA signature failed self-verification');
  }
  return normDer.toString('base64');
}

export function extractLightweightUpdateArchive(protectedUnityPackagePath, outTarGzPath) {
  const outer = readTarGzEntries(fs.readFileSync(protectedUnityPackagePath));
  const byGuid = new Map();
  for (const e of outer) {
    const m = /^([0-9a-f]{32})\/(pathname|asset|asset\.meta)$/.exec(e.name);
    if (!m) continue;
    const rec = byGuid.get(m[1]) || {};
    rec[m[2]] = e.data;
    byGuid.set(m[1], rec);
  }
  let innerTarBuf = null;
  let nodeTarBuf = null;
  const outerBridgeEntries = [];
  for (const rec of byGuid.values()) {
    const p = rec.pathname ? rec.pathname.toString('utf8').trim() : '';
    if (p === 'Assets/UnityLab/Tools/UnityLab-tools.tar.gz') innerTarBuf = rec.asset;
    else if (p === 'Assets/UnityLab/Tools/UnityLab-node.tar.gz') nodeTarBuf = rec.asset;
    else if (p.startsWith('Assets/UnityLab/') && p !== 'Assets/UnityLab/Tools' && !p.startsWith('Assets/UnityLab/Tools/')) {
      const rel = p.slice('Assets/UnityLab/'.length);
      if (rec.asset !== undefined) outerBridgeEntries.push({ name: `bridge/${rel}`, data: rec.asset });
      if (rec['asset.meta'] !== undefined) outerBridgeEntries.push({ name: `bridge/${rel}.meta`, data: rec['asset.meta'] });
    }
  }
  if (!innerTarBuf) throw new Error('Protected .unitypackage is missing Assets/UnityLab/Tools/UnityLab-tools.tar.gz');

  const innerEntries = readTarGzEntries(innerTarBuf).filter((e) => e.typeFlag === '0');
  let nodeVersion = null;
  if (nodeTarBuf) {
    const nodeVerEntry = readTarGzEntries(nodeTarBuf).find((e) => e.typeFlag === '0' && e.name === 'node/version.txt');
    nodeVersion = nodeVerEntry ? nodeVerEntry.data.toString('utf8').trim() : process.version;
  }
  const kept = [];
  let hasBridge = false;
  for (const e of innerEntries) {
    if (e.name === 'node/version.txt') {
      nodeVersion = e.data.toString('utf8').trim();
      continue;
    }
    if (e.name.startsWith('node/')) continue; // Omit node.exe (~35 MB compressed) from lightweight update archive
    if (e.name.startsWith('bridge/')) hasBridge = true;
    kept.push({ name: e.name, data: e.data });
  }
  // When .unitypackage omits duplicate bridge/ from UnityLab-tools.tar.gz, reconstruct bridge/ from outer Assets/UnityLab/* for update archives.
  if (!hasBridge && outerBridgeEntries.length) {
    outerBridgeEntries.sort((a, b) => a.name.localeCompare(b.name));
    kept.push(...outerBridgeEntries);
  }
  const tarBuf = makeTarGz(kept);
  fs.mkdirSync(path.dirname(outTarGzPath), { recursive: true });
  const tmp = `${outTarGzPath}.tmp-${process.pid}`;
  fs.writeFileSync(tmp, tarBuf);
  fs.renameSync(tmp, outTarGzPath);
  return { outPath: outTarGzPath, bytes: tarBuf.length, files: kept.length, nodeVersion };
}

export function buildSignedReleaseArtifacts({
  protectedPackagePath,
  version,
  ownerDir = releaseKeyDir(),
  outDir = path.dirname(protectedPackagePath),
  repo = UPDATE_REPO,
  baseDownloadUrl = null,
  notes = [],
  requireLicense = true,
}) {
  const key = loadReleaseKey(ownerDir);
  const cleanVer = String(version).replace(/-protected$/i, '');
  const tag = `v${cleanVer}`;
  const feedTag = UPDATER_FEED_TAG;
  const fullDlPrefix = (baseDownloadUrl || `https://github.com/${repo}/releases/download/${tag}`).replace(/\/+$/, '');
  const updateDlPrefix = (baseDownloadUrl || `https://github.com/${repo}/releases/download/${feedTag}`).replace(/\/+$/, '');

  const updateFileName = requireLicense ? `UnityLab-${cleanVer}-update-protected.tar.gz` : `UnityLab-${cleanVer}-update.tar.gz`;
  const updatePath = path.join(outDir, updateFileName);
  const lite = extractLightweightUpdateArchive(protectedPackagePath, updatePath);

  const fullFileName = path.basename(protectedPackagePath);
  const fullBuf = fs.readFileSync(protectedPackagePath);
  const updateBuf = fs.readFileSync(updatePath);

  const fullSha = crypto.createHash('sha256').update(fullBuf).digest('hex');
  const updateSha = crypto.createHash('sha256').update(updateBuf).digest('hex');
  const fullSig = signBytesP256(fullBuf, key.privatePem);
  const updateSig = signBytesP256(updateBuf, key.privatePem);

  fs.writeFileSync(`${updatePath}.sha256`, `${updateSha}  ${updateFileName}\n`, 'utf8');

  const manifest = {
    schema: 1,
    version: cleanVer,
    channel: 'release',
    minVersion: '1.0.0',
    releasedAt: new Date().toISOString(),
    minUpdaterVersion: '1.0.0',
    ...(lite.nodeVersion ? { nodeVersion: lite.nodeVersion } : {}),
    pageUrl: repo === UPDATE_REPO ? DOWNLOAD_PAGE : `https://github.com/${repo}/releases/tag/${tag}`,
    notes: notes.length ? notes : [
      `UnityLab ${cleanVer}: Open-source Apache-2.0 release with 8 hot-reload & bridge performance optimizations (ULB1 v2 batching, cached reference stats, Release inline caller repatch, CompileGuard, concurrent QuickCheck, binary patch storage, Play-mode Texture/TextAsset hot reload, and ReloadProfiler).`,
    ],
    channels: {
      release: {
        update: {
          asset: updateFileName,
          url: `${updateDlPrefix}/${encodeURIComponent(updateFileName)}`,
          sha256: updateSha,
          size: updateBuf.length,
          signature: updateSig,
        },
        full: {
          asset: fullFileName,
          url: `${fullDlPrefix}/${encodeURIComponent(fullFileName)}`,
          sha256: fullSha,
          size: fullBuf.length,
          signature: fullSig,
        },
      },
    },
  };
  manifest.manifestSignature = signBytesP256(canonicalManifestBytes(manifest), key.privatePem);

  const manifestPath = path.join(outDir, 'manifest.json');
  fs.writeFileSync(manifestPath, JSON.stringify(manifest, null, 2) + '\n', 'utf8');

  return {
    version: cleanVer,
    tag,
    feedTag,
    keyFingerprint: key.fingerprint,
    publicB64: key.publicB64,
    manifestPath,
    manifest,
    updatePath,
    updateSha,
    updateSig,
    updateBytes: updateBuf.length,
    fullPath: protectedPackagePath,
    fullSha,
    fullSig,
    fullBytes: fullBuf.length,
  };
}

export function resolveGitHubToken() {
  if (process.env.GITHUB_TOKEN) return process.env.GITHUB_TOKEN.trim();
  if (process.env.GH_TOKEN) return process.env.GH_TOKEN.trim();
  try {
    const r = spawnSync('git', ['credential', 'fill'], {
      input: 'protocol=https\nhost=github.com\n\n',
      encoding: 'utf8',
      timeout: 8000,
      windowsHide: true,
    });
    if (r.status === 0 && r.stdout) {
      const line = r.stdout.split(/\r?\n/).find((l) => l.startsWith('password='));
      if (line) return line.slice('password='.length).trim();
    }
  } catch (e) { debugSwallow('release.gitCredential', e); }
  return '';
}

export async function publishGitHubRelease({ repo = UPDATE_REPO, token, artifacts, log }) {
  const effectiveToken = token || resolveGitHubToken();
  if (!effectiveToken) throw new Error('GitHub auth required: set GITHUB_TOKEN (or sign in via Git Credential Manager)');
  const gh = async (url, opts = {}) => {
    const res = await fetch(url.startsWith('http') ? url : `https://api.github.com${url}`, {
      ...opts,
      signal: opts.signal || AbortSignal.timeout(30000),
      headers: {
        Authorization: `Bearer ${effectiveToken}`,
        Accept: 'application/vnd.github+json',
        'X-GitHub-Api-Version': '2022-11-28',
        ...(opts.headers || {}),
      },
    });
    const text = await res.text();
    if (!res.ok && res.status !== 404) {
      let msg = text;
      try {
        const parsedErr = text ? JSON.parse(text) : null;
        if (parsedErr?.message) msg = parsedErr.message;
      } catch (e) { debugSwallow('release.ghErrParse', e); }
      throw new Error(`GitHub ${res.status} ${url}: ${String(msg || '').slice(0, 500)}`);
    }
    let body = {};
    if (text) {
      try { body = JSON.parse(text); }
      catch (e) { throw new Error(`GitHub ${res.status} ${url}: invalid JSON response (${e.message})`); }
    }
    return { status: res.status, body };
  };

  const upsertRelease = async ({ tagName, name, body, prerelease, files }) => {
    let { status, body: rel } = await gh(`/repos/${repo}/releases/tags/${tagName}`);
    if (status === 404) {
      ({ body: rel } = await gh(`/repos/${repo}/releases`, {
        method: 'POST',
        body: JSON.stringify({ tag_name: tagName, target_commitish: 'main', name, body, prerelease }),
      }));
      log?.(`created GitHub release ${rel.html_url}`);
    } else {
      ({ body: rel } = await gh(`/repos/${repo}/releases/${rel.id}`, {
        method: 'PATCH',
        body: JSON.stringify({ name, body, prerelease }),
      }));
      log?.(`updated GitHub release ${rel.html_url}`);
    }

    // Upload archives FIRST, verify each upload, upload manifest.json LAST, and delete stale assets AFTERWARD (zero 404 window).
    const uploadFiles = files
      .filter((f) => fs.existsSync(f))
      .sort((a, b) => (path.basename(a) === 'manifest.json' ? 1 : 0) - (path.basename(b) === 'manifest.json' ? 1 : 0));
    const keepNames = new Set(uploadFiles.map((f) => path.basename(f)));

    for (const file of uploadFiles) {
      const fileName = path.basename(file);
      const old = (rel.assets || []).find((a) => a.name === fileName);
      if (old) await gh(`/repos/${repo}/releases/assets/${old.id}`, { method: 'DELETE' });
      const bytes = fs.readFileSync(file);
      const uploadTimeoutMs = bytes.length > 1024 * 1024 ? 300000 : 30000;
      const uploadBase = typeof rel.upload_url === 'string' && rel.upload_url
        ? rel.upload_url.replace(/\{[^}]*\}/g, '')
        : `https://uploads.github.com/repos/${repo}/releases/${rel.id}/assets`;
      const up = await fetch(`${uploadBase}?name=${encodeURIComponent(fileName)}`, {
        method: 'POST',
        signal: AbortSignal.timeout(uploadTimeoutMs),
        headers: { Authorization: `Bearer ${effectiveToken}`, 'Content-Type': 'application/octet-stream' },
        body: bytes,
      });
      const upText = await up.text();
      if (!up.ok) {
        let msg = upText;
        try {
          const parsedErr = upText ? JSON.parse(upText) : null;
          if (parsedErr?.message) msg = parsedErr.message;
        } catch (e) { debugSwallow('release.uploadErrParse', e); }
        throw new Error(`upload ${fileName}: ${up.status} ${String(msg || '').slice(0, 500)}`);
      }
      let j = {};
      if (upText) {
        try { j = JSON.parse(upText); }
        catch (e) { throw new Error(`upload ${fileName}: invalid JSON response (${e.message})`); }
      }
      if (typeof j.size === 'number' && j.size !== bytes.length) {
        throw new Error(`upload ${fileName}: size mismatch (uploaded ${j.size}, expected ${bytes.length})`);
      }
      log?.(`uploaded ${fileName} -> ${tagName} (${((j.size ?? bytes.length) / 1048576).toFixed(2)} MB)`);
    }

    for (const old of (rel.assets || [])) {
      if (!keepNames.has(old.name)) {
        await gh(`/repos/${repo}/releases/assets/${old.id}`, { method: 'DELETE' });
        log?.(`deleted stale asset ${old.name} (${tagName})`);
      }
    }
    return rel;
  };

  const fullName = path.basename(artifacts.fullPath);
  const fullUrl = `https://github.com/${repo}/releases/download/${artifacts.tag}/${encodeURIComponent(fullName)}`;
  const publicBodyMd = [
    `**UnityLab ${artifacts.version}** — Windows x64 · Unity 6+`,
    '',
    ...(artifacts.manifest.notes || []).map((n) => `- ${n}`),
    '',
    `👉 Download **${fullName}** below, double-click it while Unity 6 is open, and click **Import**.`,
  ].join('\n');

  // 1. Clean public user release: ONLY the .unitypackage asset
  const pubRel = await upsertRelease({
    tagName: artifacts.tag,
    name: `UnityLab ${artifacts.version}`,
    body: publicBodyMd,
    prerelease: false,
    files: [artifacts.fullPath],
  });

  // 2. Internal auto-update feed (prerelease tag so /releases/latest always stays on the clean public release)
  const feedTag = artifacts.feedTag || UPDATER_FEED_TAG;
  const feedBodyMd = [
    `Internal signed auto-update feed (current: \`v${artifacts.version}\`).`,
    '',
    'This tag is used automatically by UnityLab **Update now** / `unitylab update`. For manual installation, use the [download page](' + DOWNLOAD_PAGE + ') or the latest release.',
  ].join('\n');

  await upsertRelease({
    tagName: feedTag,
    name: 'Auto-Update Feed (internal)',
    body: feedBodyMd,
    prerelease: true,
    files: [artifacts.manifestPath, artifacts.updatePath],
  });

  // 3. Keep GitHub Pages latest.json on main synced with this release
  try {
    const latestPayload = JSON.stringify({
      version: artifacts.version,
      releasedAt: artifacts.manifest.releasedAt,
      fileName: fullName,
      sizeBytes: artifacts.fullBytes,
      sizeMB: `${(artifacts.fullBytes / 1048576).toFixed(1)} MB`,
      downloadUrl: fullUrl,
      notes: artifacts.manifest.notes || [],
    }, null, 2) + '\n';
    const cur = await gh(`/repos/${repo}/contents/latest.json`);
    const putBody = {
      message: `Update latest.json for v${artifacts.version}`,
      content: Buffer.from(latestPayload, 'utf8').toString('base64'),
      branch: 'main',
      ...(cur.status === 200 && cur.body?.sha ? { sha: cur.body.sha } : {}),
    };
    await gh(`/repos/${repo}/contents/latest.json`, { method: 'PUT', body: JSON.stringify(putBody) });
    log?.(`updated latest.json on main for v${artifacts.version}`);
  } catch (e) {
    log?.(`warning: could not update latest.json (${e.message})`);
  }

  return pubRel.html_url;
}

async function main() {
  const argv = process.argv.slice(2);
  const flag = (k) => argv.includes(`--${k}`);
  const val = (k) => {
    const i = argv.indexOf(`--${k}`);
    return i >= 0 && argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[i + 1] : null;
  };
  const ownerDir = val('owner-dir') ? path.resolve(val('owner-dir')) : releaseKeyDir();

  if (flag('init-key')) {
    const k = initReleaseKey(ownerDir, { force: flag('force') });
    console.log(`${k.alreadyExisted ? '✔ Release signing key already exists' : '✔ Created ECDSA P-256 release signing key'}: ${k.keyFile}`);
    console.log(`  fingerprint: ${k.fingerprint}`);
    console.log(`  publicB64:   ${k.publicB64}`);
    return;
  }

  const pkgVer = JSON.parse(fs.readFileSync(path.join(ROOT, 'unity-package', 'package.json'), 'utf8')).version;
  const dev = flag('dev');
  const zeroNode = flag('zero-node') || process.env.UNITYLAB_PACK_ZERO_NODE === '1';
  const version = val('version') || (dev ? `${pkgVer}-dev` : pkgVer);
  const repo = val('repo') || UPDATE_REPO;
  const buildDir = path.join(ROOT, 'build');
  const defaultPkgName = `UnityLab-${version}.unitypackage`;
  let pkgPath = val('package') ? path.resolve(val('package')) : path.join(buildDir, defaultPkgName);

  if (!fs.existsSync(pkgPath) || flag('rebuild')) {
    const src = path.join(ROOT, 'unity-package');
    console.log(`Building UnityLab package ${version}${zeroNode ? ' (zero-Node native Rust)' : ''}…`);
    pack({
      root: ROOT,
      src,
      version,
      out: pkgPath,
      zeroNode,
      log: (m) => console.log('  ' + m),
    });
  }

  const artifacts = buildSignedReleaseArtifacts({
    protectedPackagePath: pkgPath,
    version,
    ownerDir,
    outDir: buildDir,
    repo,
    requireLicense: false,
  });
  console.log(`✔ Signed release artifacts for v${artifacts.version} (key ${artifacts.keyFingerprint})`);
  console.log(`  manifest: ${artifacts.manifestPath}`);
  console.log(`  update:   ${artifacts.updatePath} (${(artifacts.updateBytes / 1048576).toFixed(2)} MB)`);
  console.log(`  full:     ${artifacts.fullPath} (${(artifacts.fullBytes / 1048576).toFixed(2)} MB)`);

  if (!flag('dry-run')) {
    const token = process.env.GITHUB_TOKEN || process.env.GH_TOKEN;
    const url = await publishGitHubRelease({ repo, token, artifacts, log: (m) => console.log('  ' + m) });
    console.log(`✔ Published: ${url}`);
  }
}

const normReal = (p) => {
  try { return fs.realpathSync(p).toLowerCase(); } catch { return path.resolve(p).toLowerCase(); }
};
const isMain = process.argv[1] && normReal(process.argv[1]) === normReal(fileURLToPath(import.meta.url));
if (isMain) {
  main().catch((e) => { console.error(`✘ ${e.message}`); process.exit(1); });
}
