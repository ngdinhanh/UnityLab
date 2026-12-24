// Bản phát hành của UnityLab: releases/<bản> trong repo chỉ giữ bản mới nhất; bản cũ hơn (từ 0.6.0) lấy lại từ tag git v<bản>
// khi cần (rollback, install --pin, selftest --legacy-bridge), giải nén vào build/old-releases/<bản> (không commit).
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { compareSemver } from './updater.mjs';

const VERSION_RE = /^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/;
const byVersion = (a, b) => compareSemver(a, b);

function assertValidVersion(version) {
  const v = String(version ?? '');
  if (!VERSION_RE.test(v) || v.includes('..') || v.includes('/') || v.includes('\\')) {
    throw new Error(`Invalid release version "${version}"`);
  }
  return v;
}

const git = (root, args, opts = {}) => spawnSync('git', ['-C', root, ...args], { encoding: 'utf8', windowsHide: true, ...opts });

// Thư mục bản đã có trong repo (releases/<bản>)
export function localReleases(root) {
  const dir = path.join(root, 'releases');
  return fs.existsSync(dir) ? fs.readdirSync(dir).filter((v) => VERSION_RE.test(v)).sort(byVersion) : [];
}

// Bản có tag git v<bản>, từ 0.6.0 (tag trước đó không có releases/<bản>: bridge khi ấy tên PSD UI Bridge)
export function taggedReleases(root) {
  const r = git(root, ['tag', '-l', 'v*']);
  if (r.status !== 0) return [];
  return r.stdout.split(/\r?\n/).map((t) => t.trim().slice(1))
    .filter((v) => VERSION_RE.test(v) && byVersion(v, '0.6.0') >= 0).sort(byVersion);
}

// Tag v<bản> có chứa releases/<bản> không
export function tagHasRelease(root, version) {
  const v = assertValidVersion(version);
  const r = git(root, ['ls-tree', '--name-only', `v${v}`, '--', `releases/${v}/`]);
  return r.status === 0 && r.stdout.trim().length > 0;
}

// Mọi bản dùng được: trong repo + lấy lại được từ tag
export function allReleases(root) {
  return [...new Set([...localReleases(root), ...taggedReleases(root)])].sort(byVersion);
}

// Đường dẫn thư mục của một bản: releases/<bản> nếu có, không thì giải nén từ tag v<bản> vào build/old-releases/<bản>.
export function releaseDir(root, version) {
  const v = assertValidVersion(version);
  const inRepo = path.join(root, 'releases', v);
  if (fs.existsSync(inRepo)) return inRepo;
  const cached = path.join(root, 'build', 'old-releases', v);
  if (fs.existsSync(path.join(cached, 'package.json'))) return cached;
  if (!tagHasRelease(root, v)) {
    throw new Error(`Version ${v} does not exist (no releases/${v} and no git tag v${v} with that folder)`);
  }
  const oldRoot = path.dirname(cached);
  fs.mkdirSync(oldRoot, { recursive: true });
  const tmp = fs.mkdtempSync(path.join(oldRoot, `.tmp-${v}-`));
  try {
    const tar = path.join(tmp, 'r.tar');
    const a = git(root, ['archive', '--format=tar', '-o', tar, `v${v}`, `releases/${v}`]);
    if (a.status !== 0) throw new Error(`git archive v${v} failed: ${(a.stderr || '').trim()}`);
    const out = path.join(tmp, 'x');
    fs.mkdirSync(out);
    // đường dẫn tương đối: tar của Git (GNU) hiểu "C:\..." là máy từ xa
    const x = spawnSync('tar', ['-xf', path.basename(tar), '-C', path.basename(out)], { cwd: tmp, encoding: 'utf8', windowsHide: true });
    if (x.status !== 0) throw new Error(`could not unpack v${v}: ${(x.stderr || x.error?.message || '').trim()}`);
    fs.rmSync(cached, { recursive: true, force: true });
    fs.renameSync(path.join(out, 'releases', v), cached);
    return cached;
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
}

// Đường dẫn .cs / .asmdef / .asmref (dưới Editor/ hoặc Runtime/) của một thư mục bản phát hành, như collectKnownPackageSourcePaths (pack.mjs)
export function releaseSourcePaths(dir) {
  const out = [];
  const walk = (d, rel) => {
    for (const e of fs.readdirSync(d, { withFileTypes: true })) {
      const r = rel ? `${rel}/${e.name}` : e.name;
      if (e.isDirectory()) walk(path.join(d, e.name), r);
      else if (/\.(cs|asmdef|asmref)$/i.test(e.name) && /^(Editor|Runtime)\//.test(r)) out.push(r);
    }
  };
  walk(dir, '');
  return out.sort();
}

// tools/package-paths-history.txt: đường dẫn file nguồn của mọi bản đã phát hành (PackageModeGuard dùng để xóa đúng file cũ khi đổi sang gói
// che mã). Chỉ thêm, không bớt. -> số dòng đã thêm
export const PATHS_HISTORY_FILE = (root) => path.join(root, 'tools', 'package-paths-history.txt');
export function appendPathsHistory(root, paths) {
  const file = PATHS_HISTORY_FILE(root);
  const text = fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '';
  const have = new Set(text.split(/\r?\n/).map((l) => l.trim()).filter((l) => l && !l.startsWith('#')));
  const add = [...new Set(paths)].filter((p) => !have.has(p)).sort();
  if (!add.length) return 0;
  const eol = /\r\n/.test(text) ? '\r\n' : '\n';
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text + (text && !/\n$/.test(text) ? eol : '') + add.join(eol) + eol);
  return add.length;
}

// Sau publish: bỏ khỏi repo các bản cũ (trừ keep) mà tag git đã giữ đủ. Bản chưa có tag thì để nguyên. -> danh sách bản đã bỏ.
// Trước khi bỏ: ghi đường dẫn file nguồn của bản đó vào package-paths-history.txt (không thì PackageModeGuard không biết file cũ của bản đó)
export function pruneOldReleases(root, keep) {
  const removed = [];
  for (const v of localReleases(root)) {
    if (v === keep || !tagHasRelease(root, v)) continue;
    const dir = path.join(root, 'releases', v);
    appendPathsHistory(root, releaseSourcePaths(dir));
    fs.rmSync(dir, { recursive: true, force: true });
    removed.push(v);
  }
  return removed;
}
