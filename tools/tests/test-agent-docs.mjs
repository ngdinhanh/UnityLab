// Kiểm không cần Unity: install ghi lệnh chạy + mục UnityLab vào AGENTS.md / CLAUDE.md ở gốc repo, giữ nội dung của người dùng, cài lại không
// nhân đôi, sync chỉ cập nhật mục đã có, uninstall trả file về như cũ; lệnh chạy chạy được và trỏ đúng project.
// Chạy: node tools/tests/test-agent-docs.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { writeAgentDocs, removeAgentDocs, setBlock, agentBlock, importsAgentDoc } from '../agent-docs.mjs';

const ROOT = path.resolve(path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')), '..', '..');
const CLI = path.join(ROOT, 'tools', 'unitylab.mjs');
const results = [];
function runCase(name, fn) {
  try { const d = fn(); results.push(true); console.log(`  ✔ ${name}${d ? ' · ' + d : ''}`); }
  catch (e) { results.push(false); console.log(`  ✘ ${name} · ${e.message}`); }
}
function fakeRepo(sub) {
  const top = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-agentdocs-'));
  tmp.push(top);
  execFileSync('git', ['init', '-q', top]);
  const project = sub ? path.join(top, sub) : top;
  fs.mkdirSync(path.join(project, 'Assets'), { recursive: true });
  fs.mkdirSync(path.join(project, 'ProjectSettings'), { recursive: true });
  fs.writeFileSync(path.join(project, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  return { top, project };
}
const tmp = [];

runCase('setBlock: add, replace, remove keep the rest of the file and its line endings', () => {
  const user = '# My game\r\n\r\nRules: be nice.\r\n';
  const a = setBlock(user, 'Game', agentBlock('Game'));
  assert.ok(a.includes('\r\n') && !/[^\r]\n/.test(a), 'CRLF kept');
  assert.ok(a.startsWith(user.trimEnd()), 'user text kept in front');
  const b = setBlock(a, 'Game', agentBlock('Game'));
  assert.equal(b, a, 'second add is a no-op');
  assert.equal(setBlock(a, 'Game', null), user, 'remove gives the original back');
  assert.equal(setBlock(setBlock('', '.', agentBlock('.')), '.', null), '', 'created-then-removed is empty');
});

runCase('install into a repo whose Unity project is a subfolder: AGENTS.md kept, CLAUDE.md created, launcher paths relative, hidden from git', () => {
  const { top, project } = fakeRepo('Game');
  tmp.push(top);
  fs.writeFileSync(path.join(top, 'AGENTS.md'), '# Team rules\n\nUse tabs.\n');
  const r = spawnSync(process.execPath, [CLI, 'install', '--dev', '--game', project], { encoding: 'utf8' });
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.match(r.stdout, /AI agents: UnityLab section in AGENTS\.md, CLAUDE\.md/);
  const ag = fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8');
  assert.ok(ag.startsWith('# Team rules\n\nUse tabs.\n'), 'user text first');
  assert.match(ag, /<!-- UnityLab:begin Game -->/);
  assert.match(ag, /& "\.\\Game\\unitylab\.cmd" <command>/);
  assert.match(ag, /\.\/Game\/unitylab <command>/);
  assert.ok(!ag.includes(ROOT.split(path.sep).join('/')) && !ag.includes(ROOT), 'no machine path in the committed text');
  assert.ok(fs.existsSync(path.join(top, 'CLAUDE.md')));
  for (const f of ['unitylab.cmd', 'unitylab']) assert.ok(fs.existsSync(path.join(project, f)), f);
  const st = execFileSync('git', ['-C', top, 'status', '--porcelain', '--untracked-files=all'], { encoding: 'utf8' });
  assert.ok(!/unitylab(\.cmd)?$/m.test(st) && !/Assets\/UnityLab/.test(st), 'launchers / bridge must be hidden from git:\n' + st);
  assert.match(st, /AGENTS\.md/);
  // cài lại: không nhân đôi
  spawnSync(process.execPath, [CLI, 'install', '--dev', '--game', project], { encoding: 'utf8' });
  assert.equal((fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8').match(/UnityLab:begin/g) || []).length, 1, 'block duplicated');
});

runCase('launcher runs the CLI for its own project from any folder', () => {
  const { project } = fakeRepo('Game');
  tmp.push(path.dirname(project));
  writeAgentDocs(project, CLI);
  // help status không cần Unity; UNITY_PROJECT trỏ đúng project thì 'overview' đọc được project đó
  if (process.platform !== 'win32') {
    const b = spawnSync('sh', [path.join(project, 'unitylab'), 'overview'], { encoding: 'utf8', cwd: os.tmpdir() });
    assert.equal(b.status, 0, b.stdout + b.stderr);
    assert.match(b.stdout, /Unity 6000\.3\.25f1 · Game/);
    return 'sh';
  }
  const r = spawnSync('cmd.exe', ['/d', '/c', path.join(project, 'unitylab.cmd'), 'overview'], { encoding: 'utf8', cwd: os.tmpdir() });
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.match(r.stdout, /Unity 6000\.3\.25f1 · Game/);
  const bash = ['C:/Program Files/Git/bin/bash.exe', 'C:/Program Files/Git/usr/bin/bash.exe'].find((b) => fs.existsSync(b));
  if (bash) {
    const b = spawnSync(bash, ['-c', `"${path.join(project, 'unitylab').split(path.sep).join('/')}" overview`], { encoding: 'utf8', cwd: os.tmpdir() });
    assert.equal(b.status, 0, b.stdout + b.stderr);
    assert.match(b.stdout, /Unity 6000\.3\.25f1 · Game/);
  }
  return bash ? 'cmd + bash' : 'cmd (no Git Bash here)';
});

runCase('sync refreshes only an existing section; a section the user deleted is not added back', () => {
  const { top, project } = fakeRepo(null);
  tmp.push(top);
  writeAgentDocs(project, CLI);
  fs.writeFileSync(path.join(top, 'CLAUDE.md'), '# mine\n'); // người dùng bỏ mục khỏi CLAUDE.md
  const old = fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8').replace('Start with `overview`', 'OLD TEXT');
  fs.writeFileSync(path.join(top, 'AGENTS.md'), old);
  const r = writeAgentDocs(project, CLI, { refreshOnly: true });
  assert.ok(!fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8').includes('OLD TEXT'), 'existing section refreshed');
  assert.equal(fs.readFileSync(path.join(top, 'CLAUDE.md'), 'utf8'), '# mine\n', 'deleted section stays deleted');
  assert.equal(writeAgentDocs(fakeRepo(null).project, CLI, { refreshOnly: true }), null, 'project never set up: nothing written');
  return r.changed.join(', ');
});

runCase('uninstall restores the user files and deletes only files UnityLab created', () => {
  const { top, project } = fakeRepo('Game');
  tmp.push(top);
  const user = '# Team rules\r\nUse tabs.\r\n';
  fs.writeFileSync(path.join(top, 'AGENTS.md'), user);
  spawnSync(process.execPath, [CLI, 'install', '--dev', '--game', project], { encoding: 'utf8' });
  const r = spawnSync(process.execPath, [CLI, 'uninstall', '--game', project], { encoding: 'utf8' });
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.equal(fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8'), user, 'AGENTS.md back to the original bytes');
  assert.ok(!fs.existsSync(path.join(top, 'CLAUDE.md')), 'CLAUDE.md created by UnityLab must be deleted');
  for (const f of ['unitylab.cmd', 'unitylab']) assert.ok(!fs.existsSync(path.join(project, f)), f + ' left behind');
  const ex = fs.readFileSync(path.join(top, '.git', 'info', 'exclude'), 'utf8');
  assert.ok(!/unitylab/.test(ex), 'exclude lines left behind:\n' + ex);
});

runCase('a user file named like a launcher is never overwritten or deleted', () => {
  const { top, project } = fakeRepo(null); tmp.push(top);
  const mine = '#!/bin/sh\necho my own unitylab script\n';
  fs.writeFileSync(path.join(project, 'unitylab'), mine);
  const w = writeAgentDocs(project, CLI);
  assert.equal(fs.readFileSync(path.join(project, 'unitylab'), 'utf8'), mine, 'user script overwritten');
  assert.deepEqual(w.skipped, ['unitylab']);
  assert.ok(fs.existsSync(path.join(project, 'unitylab.cmd')), 'the other launcher is still written');
  removeAgentDocs(project);
  assert.equal(fs.readFileSync(path.join(project, 'unitylab'), 'utf8'), mine, 'user script deleted on uninstall');
  assert.ok(!fs.existsSync(path.join(project, 'unitylab.cmd')), 'UnityLab launcher left behind');
});

runCase('a copied project does not strip the section of the repo it was copied from', () => {
  const a = fakeRepo(null); tmp.push(a.top);
  writeAgentDocs(a.project, CLI);
  const b = fakeRepo(null); tmp.push(b.top);
  fs.cpSync(path.join(a.project, 'Library'), path.join(b.project, 'Library'), { recursive: true });
  removeAgentDocs(b.project);
  assert.match(fs.readFileSync(path.join(a.top, 'AGENTS.md'), 'utf8'), /UnityLab:begin/, 'original repo section removed by the copy');
});

runCase('agents command (bridge from the .unitypackage): writes only the launcher, the section and .ignore; --remove takes them out', () => {
  const { top, project } = fakeRepo('Game'); tmp.push(top);
  fs.mkdirSync(path.join(project, 'Assets', 'UnityLab'), { recursive: true }); // bridge nhập từ gói (không có .ignore)
  const r = spawnSync(process.execPath, [CLI, 'agents', '--game', project], { encoding: 'utf8' });
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.match(fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8'), /<!-- UnityLab:begin Game -->/);
  assert.ok(fs.existsSync(path.join(project, 'unitylab.cmd')) && fs.existsSync(path.join(project, 'Assets', 'UnityLab', '.ignore')));
  const st = execFileSync('git', ['-C', top, 'status', '--porcelain', '--untracked-files=all'], { encoding: 'utf8' });
  assert.ok(!/unitylab(\.cmd)?$/m.test(st), 'launchers hidden from git:\n' + st);
  assert.match(st, /Game\/Assets\/UnityLab\//, 'the imported bridge folder is the user\'s choice: not hidden by agents');
  const rm = spawnSync(process.execPath, [CLI, 'agents', '--game', project, '--remove'], { encoding: 'utf8' });
  assert.equal(rm.status, 0, rm.stdout + rm.stderr);
  assert.ok(!fs.existsSync(path.join(top, 'AGENTS.md')) && !fs.existsSync(path.join(project, 'unitylab.cmd')), 'removed');
});

runCase('launcher uses the Node bundled with an installed package (<root>/node/node.exe) when there is one', () => {
  const { project } = fakeRepo(null); tmp.push(project);
  if (process.platform === 'win32') {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-agentdocs-root-')); tmp.push(root);
    fs.mkdirSync(path.join(root, 'tools')); fs.mkdirSync(path.join(root, 'node'));
    fs.writeFileSync(path.join(root, 'node', 'node.exe'), '');
    writeAgentDocs(project, path.join(root, 'tools', 'unitylab.mjs'));
    const cmd = fs.readFileSync(path.join(project, 'unitylab.cmd'), 'utf8');
    assert.ok(cmd.includes(`"${path.join(root, 'node', 'node.exe')}" "`), cmd);
    assert.ok(fs.readFileSync(path.join(project, 'unitylab'), 'utf8').includes('/node/node.exe" "'), 'bash launcher');
    // When unitylab.exe is ALSO present beside tools/unitylab.mjs in a bundled package, launchers invoke unitylab.exe
    const pkgExe = path.join(root, 'tools', 'unitylab.exe');
    fs.writeFileSync(pkgExe, 'MZ');
    writeAgentDocs(project, path.join(root, 'tools', 'unitylab.mjs'));
    assert.ok(fs.readFileSync(path.join(project, 'unitylab.cmd'), 'utf8').includes('unitylab.exe" %*'), 'cmd launcher should use unitylab.exe when present');
    assert.ok(fs.readFileSync(path.join(project, 'unitylab'), 'utf8').includes('/tools/unitylab.exe" "$@"'), 'bash launcher should use unitylab.exe when present');
    fs.rmSync(pkgExe);
  }
  writeAgentDocs(project, CLI); // repo: node trên PATH
  assert.match(fs.readFileSync(path.join(project, 'unitylab.cmd'), 'utf8'), /\r\nnode "/);
  // Check updated agentBlock parity with tools/agent-docs.mjs (new tools: probe, spatial, verify, recorder, mcp note)
  const agentsContent = fs.readFileSync(path.join(project, 'AGENTS.md'), 'utf8');
  assert.ok(agentsContent.includes('unitylab.cmd') && agentsContent.includes('probe') && agentsContent.includes('spatial') && agentsContent.includes('verify'));
});

runCase('bash launcher hands arguments longer than the Windows command line (32767 chars) to the CLI through a file (--argv-file)', () => {
  const sh = spawnSync('sh', ['-c', 'echo ok'], { encoding: 'utf8' });
  if (sh.status !== 0) return 'skipped (no sh on PATH)';
  const { project } = fakeRepo(null); tmp.push(project);
  const fake = path.join(project, 'fake-cli.mjs');
  // CLI giả: đọc --argv-file như tools/unitylab.mjs rồi in số đối số + độ dài
  fs.writeFileSync(fake, `import fs from 'node:fs';
let a = process.argv.slice(2);
if (a[0] === '--argv-file') { const p = fs.readFileSync(a[1], 'utf8').split('\\0'); p.pop(); fs.rmSync(a[1]); a = p; }
console.log(JSON.stringify(a.map((x) => x.length)) + ' ' + JSON.stringify(a[3] ?? ''));
`);
  writeAgentDocs(project, fake);
  // chuỗi dài tạo NGAY trong sh (như agent gọi từ bash): node -> sh cũng vướng giới hạn dòng lệnh nên không truyền thẳng được
  const r = spawnSync('sh', ['-c', 'big=$(printf "%40000s" "" | tr " " x); sh "$0" scenario --steps "$big" \'a "b" c\\d\'', path.join(project, 'unitylab')], { encoding: 'utf8' });
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.equal(r.stdout.trim(), '[8,7,40000,9] "a \\"b\\" c\\\\d"', r.stdout);
  const small = spawnSync('sh', [path.join(project, 'unitylab'), 'help', 'x', 'y', 'z w'], { encoding: 'utf8' });
  assert.equal(small.stdout.trim(), '[4,1,1,3] "z w"', small.stdout + small.stderr);
  // tools/unitylab.mjs thật cũng nhận --argv-file (help chạy offline, không cần Unity)
  const tmpArgs = path.join(project, 'argv.bin');
  fs.writeFileSync(tmpArgs, 'help\0reload\0');
  const real = spawnSync(process.execPath, [CLI, '--argv-file', tmpArgs], { encoding: 'utf8' });
  assert.match(real.stdout, /Usage: node tools\/unitylab\.mjs reload/, real.stdout + real.stderr);
  assert.ok(!fs.existsSync(tmpArgs), 'argv file removed after reading');
});

runCase('skips CLAUDE.md when it already imports @AGENTS.md (and cleans up prior duplicate block)', () => {
  assert.equal(importsAgentDoc('@AGENTS.md\n', 'AGENTS.md'), true);
  assert.equal(importsAgentDoc('  @./AGENTS.md  \r\n', 'AGENTS.md'), true);
  assert.equal(importsAgentDoc('```\n@AGENTS.md\n```\n', 'AGENTS.md'), false, 'code fence should not count as import');

  const { top, project } = fakeRepo('Game'); tmp.push(top);
  fs.writeFileSync(path.join(top, 'AGENTS.md'), '# Shared rules\n');
  fs.writeFileSync(path.join(top, 'CLAUDE.md'), '@AGENTS.md\n');
  const w1 = writeAgentDocs(project, CLI);
  assert.deepEqual(w1.deduped, ['CLAUDE.md']);
  assert.match(fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8'), /<!-- UnityLab:begin Game -->/);
  assert.equal(fs.readFileSync(path.join(top, 'CLAUDE.md'), 'utf8'), '@AGENTS.md\n', 'CLAUDE.md must not be duplicated');

  // If an older UnityLab version had already duplicated the block into CLAUDE.md, upgrading strips the duplicate
  fs.writeFileSync(path.join(top, 'CLAUDE.md'), setBlock('@AGENTS.md\n', 'Game', agentBlock('Game')));
  const w2 = writeAgentDocs(project, CLI);
  assert.ok(w2.changed.includes('CLAUDE.md (deduped)'), 'should report dedupe cleanup: ' + JSON.stringify(w2));
  assert.equal(fs.readFileSync(path.join(top, 'CLAUDE.md'), 'utf8'), '@AGENTS.md\n', 'duplicate block removed from CLAUDE.md');

  // Uninstall removes from AGENTS.md and keeps @AGENTS.md in CLAUDE.md intact
  removeAgentDocs(project);
  assert.equal(fs.readFileSync(path.join(top, 'AGENTS.md'), 'utf8'), '# Shared rules\n');
  assert.equal(fs.readFileSync(path.join(top, 'CLAUDE.md'), 'utf8'), '@AGENTS.md\n');
});

for (const d of tmp) { try { fs.rmSync(d, { recursive: true, force: true }); } catch { /* */ } }
// install ghi game giả vào sổ cài của repo: dọn
try {
  const f = path.join(ROOT, 'state', 'installs.json');
  const j = JSON.parse(fs.readFileSync(f, 'utf8'));
  let changed = false;
  for (const k of Object.keys(j)) if (/unitylab-agentdocs-/i.test(k)) { delete j[k]; changed = true; }
  if (changed) fs.writeFileSync(f, JSON.stringify(j, null, 2) + '\n');
} catch { /* */ }
const failed = results.filter((x) => !x).length;
console.log(failed ? `✘ ${failed}/${results.length} agent-docs tests failed` : `✔ ${results.length}/${results.length} agent-docs tests passed`);
process.exitCode = failed ? 1 : 0;
