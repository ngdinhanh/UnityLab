// Kiểm không cần Unity: bản phát hành cũ đã bỏ khỏi releases/ được lấy lại đúng từ tag git (tools/releases.mjs), publish chỉ bỏ bản đã có tag.
// Chạy: node tools/tests/test-releases.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { releaseDir, allReleases, localReleases, pruneOldReleases } from '../releases.mjs';

const results = [];
function runCase(name, fn) {
  try {
    const detail = fn();
    results.push(true);
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push(false);
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}

const git = (cwd, ...args) => {
  const r = spawnSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@t', '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false', ...args], { cwd, encoding: 'utf8', windowsHide: true });
  if (r.status !== 0) throw new Error(`git ${args.join(' ')}: ${r.stderr}`);
  return r.stdout;
};
const writeRelease = (root, v) => {
  const d = path.join(root, 'releases', v, 'Editor');
  fs.mkdirSync(d, { recursive: true });
  fs.writeFileSync(path.join(root, 'releases', v, 'package.json'), JSON.stringify({ version: v }));
  fs.writeFileSync(path.join(d, 'A.cs'), `// ${v}\n`);
};

const root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-releases-')));
try {
  git(root, 'init', '-q');
  writeRelease(root, '0.6.0');
  git(root, 'add', '-A'); git(root, 'commit', '-q', '-m', 'r1'); git(root, 'tag', 'v0.6.0');
  writeRelease(root, '0.7.0');
  fs.mkdirSync(path.join(root, 'releases', '0.7.0', 'Runtime'), { recursive: true });
  fs.writeFileSync(path.join(root, 'releases', '0.7.0', 'Runtime', 'Old.asmdef'), '{}');
  fs.writeFileSync(path.join(root, 'releases', '0.7.0', 'Editor', 'Notes.txt'), 'not a source file');
  fs.mkdirSync(path.join(root, 'tools'), { recursive: true });
  fs.writeFileSync(path.join(root, 'tools', 'package-paths-history.txt'), '# header\nEditor/Kept.cs\n');
  git(root, 'add', '-A'); git(root, 'commit', '-q', '-m', 'r2'); git(root, 'tag', 'v0.7.0');
  git(root, 'tag', 'v0.5.0'); // tag trước 0.6.0: không tính
  writeRelease(root, '0.8.0'); // bản mới, chưa có tag

  runCase('publish removes only releases that a git tag already holds', () => {
    const removed = pruneOldReleases(root, '0.8.0');
    assert.deepEqual(removed, ['0.6.0', '0.7.0']);
    assert.deepEqual(localReleases(root), ['0.8.0']);
    writeRelease(root, '0.9.0'); // chưa có tag: phải giữ
    assert.deepEqual(pruneOldReleases(root, '0.8.0'), []);
    fs.rmSync(path.join(root, 'releases', '0.9.0'), { recursive: true });
    return 'untagged kept';
  });

  runCase('pruned releases add their source paths to package-paths-history.txt (append only, no duplicates)', () => {
    const lines = fs.readFileSync(path.join(root, 'tools', 'package-paths-history.txt'), 'utf8').split(/\r?\n/).filter(Boolean);
    assert.deepEqual(lines, ['# header', 'Editor/Kept.cs', 'Editor/A.cs', 'Runtime/Old.asmdef']);
  });

  runCase('list shows tagged releases from 0.6.0 on plus local ones', () => {
    assert.deepEqual(allReleases(root), ['0.6.0', '0.7.0', '0.8.0']);
  });

  runCase('a removed release is restored from its tag into build/old-releases', () => {
    const d = releaseDir(root, '0.6.0');
    assert.equal(d, path.join(root, 'build', 'old-releases', '0.6.0'));
    // xuống dòng theo core.autocrlf của máy (như git checkout)
    assert.equal(fs.readFileSync(path.join(d, 'Editor', 'A.cs'), 'utf8').replace(/\r\n/g, '\n'), '// 0.6.0\n');
    assert.equal(JSON.parse(fs.readFileSync(path.join(d, 'package.json'), 'utf8')).version, '0.6.0');
    assert.equal(releaseDir(root, '0.6.0'), d, 'second call must reuse the restored folder');
    assert.equal(releaseDir(root, '0.8.0'), path.join(root, 'releases', '0.8.0'), 'a release in the repo is used as is');
  });

  runCase('an unknown version fails with a clear message', () => {
    assert.throws(() => releaseDir(root, '0.5.0'), /does not exist/);
    assert.throws(() => releaseDir(root, '9.9.9'), /does not exist/);
  });
} finally {
  fs.rmSync(root, { recursive: true, force: true });
}

const failed = results.filter((ok) => !ok).length;
console.log(failed ? `✘ ${failed}/${results.length} release tests failed` : `✔ ${results.length}/${results.length} release tests passed`);
process.exitCode = failed ? 1 : 0;
