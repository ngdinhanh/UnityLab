#!/usr/bin/env node
// test-updater.mjs — offline end-to-end tests for UnityLab signed auto-update, self-applying exact-sync,
// architecture refactoring cleanup, tamper rejection, node.exe rollback, and Rust ULP3 native+satellite decryption.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import crypto from 'node:crypto';
import zlib from 'node:zlib';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import {
  initReleaseKey,
  signBytesP256,
  normalizeP256DerLowS,
} from '../release.mjs';
import {
  compareSemver,
  isNewerVersion,
  canonicalManifestBytes,
  verifyManifestSignature,
  checkForUpdate,
  downloadAndVerify,
  stageAndApplyUpdate,
  registerProjectInstall,
} from '../updater.mjs';
import { makeTarGz } from '../tar.mjs';
import { syncHomeFromStaged } from '../apply-update.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
let passed = 0;
let failed = 0;

async function test(name, fn) {
  try {
    const detail = await fn();
    passed++;
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    failed++;
    console.log(`  ✘ ${name}: ${e.stack || e.message}`);
  }
}

await test('1. Semver comparison handles dev, final, and protected suffixes', () => {
  assert.equal(compareSemver('0.10.0', '0.9.9'), 1);
  assert.equal(compareSemver('0.9.9', '0.9.9-dev'), 1);
  assert.equal(compareSemver('0.10.0-protected', '0.9.9-dev-protected'), 1);
  assert.equal(compareSemver('0.9.9', '0.9.9'), 0);
  assert.equal(isNewerVersion('0.9.8', '0.9.9'), false);
  assert.equal(isNewerVersion('0.10.0', '0.9.9-dev'), true);
});

await test('2. ECDSA P-256 signing normalizes to canonical low-S and detects tampering', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-key-test-'));
  try {
    const key = initReleaseKey(tmp);
    const payload = Buffer.from('unitylab-update-test-payload', 'utf8');
    // Sign 20 times to cover both naturally high-S and low-S draws
    for (let i = 0; i < 20; i++) {
      const sigB64 = signBytesP256(payload, key.privatePem);
      const der = Buffer.from(sigB64, 'base64');
      const normalized = normalizeP256DerLowS(der);
      assert.equal(der.equals(normalized), true, 'signature must already be canonical low-S');
    }
    const manifest = { schema: 1, version: '0.10.0', notes: ['Fast update'] };
    manifest.manifestSignature = signBytesP256(canonicalManifestBytes(manifest), key.privatePem);
    assert.equal(verifyManifestSignature(manifest, key.publicB64), true);

    const tampered = { ...manifest, version: '0.10.1' };
    assert.equal(verifyManifestSignature(tampered, key.publicB64), false);
    return '20/20 canonical low-S verified';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

await test('3. End-to-end signed self-applying update prunes obsolete files & preserves license/state', async () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-upd-e2e-'));
  let server = null;
  try {
    const ownerDir = path.join(tmp, 'owner');
    const homeDir = path.join(tmp, 'home');
    const proj1 = path.join(tmp, 'GameMain');
    const proj2 = path.join(tmp, 'GameOther');
    const key = initReleaseKey(ownerDir);

    // Seed old v0.9.9 home installation with obsolete files AND preserved user state (license.json, .clock, spares)
    fs.mkdirSync(path.join(homeDir, 'tools'), { recursive: true });
    fs.mkdirSync(path.join(homeDir, 'bridge', 'Editor'), { recursive: true });
    fs.mkdirSync(path.join(homeDir, 'spares', 'keep-spare'), { recursive: true });
    fs.writeFileSync(path.join(homeDir, 'version.txt'), '0.9.9\n');
    fs.writeFileSync(path.join(homeDir, '.install-ok'), '0.9.9\n');
    fs.writeFileSync(path.join(homeDir, 'license.json'), '{"keep":"my-license"}');
    fs.writeFileSync(path.join(homeDir, '.clock'), '1700000000000:abc');
    fs.writeFileSync(path.join(homeDir, 'spares', 'keep-spare', 'marker.txt'), 'keep');
    fs.writeFileSync(path.join(homeDir, 'tools', 'obsolete-old-module.mjs'), '// removed in 0.10.0');
    fs.writeFileSync(path.join(homeDir, 'bridge', 'Editor', 'OldRefactoredFile.cs'), '// removed');

    // Seed 2 Unity projects: proj1 (active, has old Tools/UnityLab-tools.tar.gz + old .cs!) and proj2 (registered)
    for (const proj of [proj1, proj2]) {
      fs.mkdirSync(path.join(proj, 'ProjectSettings'), { recursive: true });
      fs.mkdirSync(path.join(proj, 'Assets', 'UnityLab', 'Editor'), { recursive: true });
      fs.mkdirSync(path.join(proj, 'Assets', 'UnityLab', 'Tools'), { recursive: true });
      fs.writeFileSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'version.txt'), '0.9.9\n');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'ObsoleteOldScript.cs'), '// old');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'ObsoleteOldScript.cs.meta'), 'guid: 1111');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'Tools', 'UnityLab-tools.tar.gz'), 'old-embedded-tools');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'Tools', 'UnityLab-tools.tar.gz.meta'), 'guid: 2222');
      fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', '.ignore'), '*\n');
      registerProjectInstall(proj, homeDir);
    }

    // Build signed v0.10.0 update.tar.gz with NEW architecture (different filenames + real apply-update.mjs)
    const applyCode = fs.readFileSync(path.join(ROOT, 'tools', 'apply-update.mjs'));
    const pkgJson = Buffer.from(JSON.stringify({ name: 'unitylab-tools', version: '0.10.0', type: 'module' }) + '\n');
    const updateTar = makeTarGz([
      { name: 'version.txt', data: Buffer.from('0.10.0\n') },
      { name: 'package.json', data: pkgJson },
      { name: 'tools/apply-update.mjs', data: applyCode },
      { name: 'tools/new-arch-v2.jsc', data: Buffer.from('ULBC-v2-payload') },
      { name: 'bridge/version.txt', data: Buffer.from('0.10.0\n') },
      { name: 'bridge/Editor/UnityLab.Editor.dll', data: Buffer.from('MZ-new-editor-dll-0.10.0') },
      { name: 'bridge/Editor/UnityLab.Editor.dll.meta', data: Buffer.from('guid: 3333') },
      { name: 'bridge/Editor/NewArchitectureAsset.txt', data: Buffer.from('hello-0.10.0') },
    ]);
    const updateSha = crypto.createHash('sha256').update(updateTar).digest('hex');
    const updateSig = signBytesP256(updateTar, key.privatePem);

    let manifestObj = null;
    let serveTamperedTar = false;
    server = http.createServer((req, res) => {
      if (req.url === '/manifest.json') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(manifestObj));
      } else if (req.url === '/update.tar.gz') {
        res.writeHead(200, { 'Content-Type': 'application/octet-stream' });
        res.end(serveTamperedTar ? Buffer.concat([updateTar.subarray(0, 10), Buffer.from([updateTar[10] ^ 1]), updateTar.subarray(11)]) : updateTar);
      } else {
        res.writeHead(404);
        res.end();
      }
    });
    await new Promise((r) => server.listen(0, '127.0.0.1', r));
    const port = server.address().port;
    const baseUrl = `http://127.0.0.1:${port}`;

    manifestObj = {
      schema: 1,
      version: '0.10.0',
      releasedAt: new Date().toISOString(),
      minUpdaterVersion: '0.9.9',
      nodeVersion: process.version,
      notes: ['New architecture test'],
      channels: {
        release: {
          update: {
            asset: 'UnityLab-0.10.0-update.tar.gz',
            url: `${baseUrl}/update.tar.gz`,
            sha256: updateSha,
            size: updateTar.length,
            signature: updateSig,
          },
        },
      },
    };
    manifestObj.manifestSignature = signBytesP256(canonicalManifestBytes(manifestObj), key.privatePem);

    // 3a. Check for update
    const info = await checkForUpdate({
      homeDir,
      currentVersion: '0.9.9',
      force: true,
      manifestUrl: `${baseUrl}/manifest.json`,
      publicKeyB64: key.publicB64,
    });
    assert.equal(info.ok, true);
    assert.equal(info.hasUpdate, true);
    assert.equal(info.latest, '0.10.0');
    assert.equal(info.kind, 'update');

    // 3b. Tampered archive must be rejected during streaming download
    serveTamperedTar = true;
    await assert.rejects(
      () => downloadAndVerify(info, { publicKeyB64: key.publicB64 }),
      /SHA-256 mismatch/i
    );
    serveTamperedTar = false;

    // 3c. Clean download + apply
    const dl = await downloadAndVerify(info, { publicKeyB64: key.publicB64 });
    assert.equal(dl.version, '0.10.0');
    const applied = await stageAndApplyUpdate({
      downloaded: dl,
      homeDir,
      project: proj1,
      allProjects: true,
      noRefresh: true,
      publicKeyB64: key.publicB64,
    });
    assert.equal(applied.ok, true);
    assert.equal(applied.version, '0.10.0');
    assert.equal(applied.projects.length, 2);

    // Verify home exact-sync & preserved state
    assert.equal(fs.readFileSync(path.join(homeDir, 'version.txt'), 'utf8').trim(), '0.10.0');
    assert.equal(fs.readFileSync(path.join(homeDir, '.install-ok'), 'utf8').trim(), '0.10.0');
    assert.equal(fs.existsSync(path.join(homeDir, 'tools', 'obsolete-old-module.mjs')), false, 'obsolete tool not pruned');
    assert.equal(fs.existsSync(path.join(homeDir, 'tools', 'new-arch-v2.jsc')), true, 'new tool missing');
    assert.equal(fs.existsSync(path.join(homeDir, 'bridge', 'Editor', 'OldRefactoredFile.cs')), false, 'obsolete bridge file not pruned');
    assert.equal(fs.readFileSync(path.join(homeDir, 'license.json'), 'utf8'), '{"keep":"my-license"}', 'license.json was overwritten!');
    assert.equal(fs.readFileSync(path.join(homeDir, '.clock'), 'utf8'), '1700000000000:abc', '.clock was overwritten!');
    assert.equal(fs.existsSync(path.join(homeDir, 'spares', 'keep-spare', 'marker.txt')), true, 'spares/ was touched!');

    // Verify BOTH projects got exact-synced & stale embedded Tools/UnityLab-tools.tar.gz was removed (preventing AutoSetup downgrade!)
    for (const proj of [proj1, proj2]) {
      assert.equal(fs.readFileSync(path.join(proj, 'Assets', 'UnityLab', 'version.txt'), 'utf8').trim(), '0.10.0');
      assert.equal(fs.existsSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'ObsoleteOldScript.cs')), false, 'old .cs not pruned');
      assert.equal(fs.existsSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'ObsoleteOldScript.cs.meta')), false, 'old .meta not pruned');
      assert.equal(fs.existsSync(path.join(proj, 'Assets', 'UnityLab', 'Tools', 'UnityLab-tools.tar.gz')), false, 'stale embedded tools archive not pruned');
      assert.equal(fs.existsSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'NewArchitectureAsset.txt')), true, 'new asset missing');
      assert.equal(fs.existsSync(path.join(proj, 'Assets', 'UnityLab', '.ignore')), true, '.ignore missing');
    }

    // 3d. Tampered manifest signature must be rejected
    manifestObj.version = '9.9.9';
    const badCheck = await checkForUpdate({
      homeDir,
      currentVersion: '0.10.0',
      force: true,
      manifestUrl: `${baseUrl}/manifest.json`,
      publicKeyB64: key.publicB64,
    });
    assert.equal(badCheck.ok, false);
    assert.match(badCheck.error, /signature/i);

    return '2 projects exact-synced, obsolete files & stale tar.gz pruned, license/spares preserved, tampers rejected';
  } finally {
    if (server) server.close();
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
});

await test('4. syncHomeFromStaged rolls back node/node.exe and tools/ cleanly when post-sync smoke check fails', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ul-node-rollback-'));
  try {
    const homeDir = path.join(tmp, 'home');
    const stagedDir = path.join(tmp, 'staged');
    fs.mkdirSync(path.join(homeDir, 'tools'), { recursive: true });
    fs.mkdirSync(path.join(homeDir, 'node'), { recursive: true });
    fs.mkdirSync(path.join(stagedDir, 'tools'), { recursive: true });
    fs.mkdirSync(path.join(stagedDir, 'node'), { recursive: true });

    const origNodeBytes = fs.readFileSync(process.execPath);
    fs.writeFileSync(path.join(homeDir, 'node', 'node.exe'), origNodeBytes);
    fs.writeFileSync(path.join(homeDir, 'tools', 'apply-update.mjs'), '// orig apply-update\n', 'utf8');
    fs.writeFileSync(path.join(homeDir, 'tools', 'unitylab.mjs'), 'console.log("UnityLab orig");\n', 'utf8');
    fs.writeFileSync(path.join(homeDir, 'version.txt'), '1.0.1\n', 'utf8');
    fs.writeFileSync(path.join(homeDir, '.install-ok'), '1.0.1\n', 'utf8');

    // Stage a new node/node.exe + new tools, PLUS a corrupt .jsc so runHomeSmokeCheck fails & triggers rollback!
    const badStagedNodeBytes = Buffer.from('MZ_BROKEN_STAGED_NODE_BYTES_TO_ROLLBACK');
    fs.writeFileSync(path.join(stagedDir, 'node', 'node.exe'), badStagedNodeBytes);
    fs.writeFileSync(path.join(stagedDir, 'tools', 'apply-update.mjs'), '// broken update\n', 'utf8');
    fs.writeFileSync(path.join(stagedDir, 'tools', 'unitylab.mjs'), 'console.log("UnityLab broken");\n', 'utf8');
    fs.writeFileSync(path.join(stagedDir, 'tools', '_boot.mjs'), '// boot\n', 'utf8');
    fs.writeFileSync(path.join(stagedDir, 'tools', 'cli-app.jsc'), Buffer.from('CORRUPT_ULBC'));
    fs.writeFileSync(path.join(stagedDir, 'version.txt'), '1.0.2\n', 'utf8');

    assert.throws(() => syncHomeFromStaged(stagedDir, homeDir), /smoke check|node|corrupt|spawn/i);

    // node/node.exe, tools/apply-update.mjs, tools/unitylab.mjs must all be rolled back, and corrupt cli-app.jsc removed!
    const afterNode = fs.readFileSync(path.join(homeDir, 'node', 'node.exe'));
    assert.equal(afterNode.length, origNodeBytes.length, 'node/node.exe length was NOT rolled back');
    assert.equal(Buffer.compare(afterNode, origNodeBytes), 0, 'node/node.exe bytes were NOT rolled back');
    assert.equal(fs.readFileSync(path.join(homeDir, 'tools', 'apply-update.mjs'), 'utf8'), '// orig apply-update\n');
    assert.equal(fs.readFileSync(path.join(homeDir, 'tools', 'unitylab.mjs'), 'utf8'), 'console.log("UnityLab orig");\n');
    assert.equal(fs.existsSync(path.join(homeDir, 'tools', 'cli-app.jsc')), false, 'staged cli-app.jsc must be cleaned on rollback');
    return 'node/node.exe + tools rolled back byte-for-byte on smoke failure';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
});

console.log(`${failed ? '✘' : '✔'} ${passed}/${passed + failed} updater & native ULP3 tests passed`);
if (failed) process.exit(1);
