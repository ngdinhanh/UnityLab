// Automated Contract Test: CLI <-> MCP <-> HELP <-> docs/ <-> skill/unity-bridge/SKILL.md <-> versions
// Run: node tools/tests/test-contract.mjs
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (rel) => fs.readFileSync(path.join(ROOT, rel), 'utf8');

const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

function collectMarkdownFiles(dirRel) {
  const out = [];
  const walk = (abs) => {
    for (const ent of fs.readdirSync(abs, { withFileTypes: true })) {
      const full = path.join(abs, ent.name);
      if (ent.isDirectory()) walk(full);
      else if (ent.isFile() && ent.name.endsWith('.md')) out.push(path.relative(ROOT, full).replace(/\\/g, '/'));
    }
  };
  walk(path.join(ROOT, dirRel));
  return out.sort();
}

async function queryMcpTools(profile) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-contract-home-'));
  const child = spawn(process.execPath, [path.join(ROOT, 'tools', 'mcp.mjs')], {
    cwd: os.tmpdir(),
    env: { ...process.env, UNITYLAB_PREWARM: '0', UNITYLAB_AUTOUP: '0', UNITYLAB_HOME: home, UNITYLAB_MCP_PROFILE: profile },
    stdio: ['pipe', 'pipe', 'pipe'],
    windowsHide: true,
  });
  let buf = '';
  let stderr = '';
  child.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
  const listPromise = new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error(`MCP timeout (${profile}): ${stderr}`)), 8000);
    child.stdout.on('data', (c) => {
      buf += c.toString('utf8');
      let nl;
      while ((nl = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, nl).trim();
        buf = buf.slice(nl + 1);
        if (!line) continue;
        try {
          const msg = JSON.parse(line);
          if (msg.id === 2) { clearTimeout(t); resolve(msg.result?.tools || []); }
        } catch {}
      }
    });
  });
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'contract', version: '1' } } }) + '\n');
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} }) + '\n');
  try {
    return await listPromise;
  } finally {
    const exitP = child.exitCode !== null ? Promise.resolve() : new Promise((r) => child.once('exit', r));
    try { child.stdin.end(); } catch {}
    await Promise.race([exitP, new Promise((r) => setTimeout(() => { try { child.kill(); } catch {} r(); }, 1000))]);
    fs.rmSync(home, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
}

await runCase('Version parity: package.json == unity-package/package.json == UnityLabVersion.cs == Cargo.toml', async () => {
  const pkg = JSON.parse(read('package.json'));
  const upkg = JSON.parse(read('unity-package/package.json'));
  const verCs = read('unity-package/Editor/UnityLabVersion.cs');
  const m = /Version\s*=\s*"([^"]+)"/.exec(verCs);
  const cargoToml = read('tools/native/Cargo.toml');
  const cm = /^version\s*=\s*"([^"]+)"/m.exec(cargoToml);
  assert.ok(m, 'UnityLabVersion.cs missing Version constant');
  assert.ok(cm, 'tools/native/Cargo.toml missing version');
  assert.match(pkg.version, /^\d+\.\d+\.\d+/, `invalid semver in package.json: ${pkg.version}`);
  assert.equal(upkg.version, pkg.version);
  assert.equal(m[1], pkg.version);
  assert.equal(cm[1], pkg.version);
  if (fs.existsSync(path.join(ROOT, 'releases', 'current', 'version.txt'))) {
    assert.equal(read('releases/current/version.txt').trim(), pkg.version, 'releases/current/version.txt mismatch');
  }
  return `v${pkg.version} synced across all manifests`;
});

await runCase('CLI <-> MCP <-> HELP: every MCP tool maps to CLI (except unity_tools/unity_cmd) and compact=22 / full=39', async () => {
  const cliAppSrc = read('tools/cli-app.mjs');
  const m = /const VALID_COMMANDS\s*=\s*\[([\s\S]*?)\];/.exec(cliAppSrc);
  assert.ok(m, 'VALID_COMMANDS not found in tools/cli-app.mjs');
  const cliCommands = new Set([...m[1].matchAll(/'([^']+)'/g)].map((x) => x[1]));
  for (const reqCmd of ['update', 'register', 'gh-release', 'shot', 'overview', 'scenario', 'test', 'compile', 'verify', 'code', 'spatial']) {
    assert.ok(cliCommands.has(reqCmd), `CLI missing command ${reqCmd}`);
  }

  const compactTools = await queryMcpTools('compact');
  const fullTools = await queryMcpTools('full');
  assert.equal(compactTools.length, 22, `expected 22 compact tools, got ${compactTools.length}`);
  assert.equal(fullTools.length, 39, `expected 39 full tools, got ${fullTools.length}`);
  const fullNames = new Set(fullTools.map((t) => t.name));
  assert.ok(fullNames.has('unity_tools'), 'MCP must expose unity_tools');

  for (const name of fullNames) {
    if (name === 'unity_tools' || name === 'unity_cmd') continue;
    const cliName = name.replace(/^unity_/, '');
    assert.ok(cliCommands.has(cliName), `MCP tool ${name} has no matching CLI command ${cliName}`);
  }

  // Help text documents update, register, gh-release, --debug colliders|bounds
  const helpSrc = read('tools/cli/help-text.mjs');
  assert.ok(/\bupdate\b/.test(helpSrc) && /\bregister\b/.test(helpSrc) && /\bgh-release\b/.test(helpSrc));
  assert.ok(helpSrc.includes('--debug colliders|bounds'), 'help-text.mjs must document --debug colliders|bounds');
  assert.equal(/--debug\s+(?:wireframe|overdraw)|wireframe\|overdraw/i.test(helpSrc), false, 'stale --debug wireframe|overdraw found in help-text.mjs');
  return `CLI=${cliCommands.size} cmds, compact=22, full=39`;
});

await runCase('--debug colliders|bounds (NOT wireframe|overdraw) across CLI, MCP, HELP, docs/, and skill/', async () => {
  const fullTools = await queryMcpTools('full');
  const shotTool = fullTools.find((t) => t.name === 'unity_shot');
  assert.ok(shotTool, 'unity_shot not found');
  assert.deepEqual(shotTool.inputSchema?.properties?.debug?.enum, ['colliders', 'bounds'], 'unity_shot.debug.enum must be [colliders, bounds]');

  const playCmd = read('tools/cli/play-cmd.mjs');
  assert.ok(playCmd.includes('args.debug'), 'play-cmd.mjs must pass --debug');

  const files = [
    'tools/cli/help-text.mjs',
    'tools/cli/play-cmd.mjs',
    'README.md',
    ...collectMarkdownFiles('docs'),
    ...collectMarkdownFiles('skill/unity-bridge'),
  ];
  for (const rel of files) {
    const txt = read(rel);
    assert.equal(/--debug\s+(?:wireframe|overdraw)|wireframe\|overdraw/i.test(txt), false, `stale wireframe|overdraw debug flag found in ${rel}`);
  }
  assert.ok(read('docs/commands.md').includes('colliders\\|bounds') || read('docs/commands.md').includes('colliders|bounds'));
  assert.ok(read('skill/unity-bridge/SKILL.md').includes('--debug colliders|bounds'));
  assert.ok(read('skill/unity-bridge/reference/diagnostics.md').includes('colliders') && read('skill/unity-bridge/reference/diagnostics.md').includes('bounds'));
  return 'colliders|bounds verified across CLI/MCP/HELP/docs/skill';
});

await runCase('docs/, SKILL.md, README.md, and code agree on update/register/gh-release, 30s lease, and compact/full MCP profiles', async () => {
  const docsCmd = read('docs/commands.md');
  const docsMulti = read('docs/multi-session.md');
  const skill = read('skill/unity-bridge/SKILL.md');
  const readme = read('README.md');

  for (const [label, txt] of [['docs/commands.md', docsCmd], ['SKILL.md', skill], ['README.md', readme]]) {
    assert.ok(/\bupdate\b/.test(txt), `${label} missing update`);
    assert.ok(/\bregister\b/.test(txt), `${label} missing register`);
    assert.ok(/\bgh-release\b/.test(txt), `${label} missing gh-release`);
    assert.ok(txt.includes('unity_tools'), `${label} missing unity_tools`);
    assert.ok(txt.includes('compact') && txt.includes('full'), `${label} missing compact/full MCP profile docs`);
    assert.ok(txt.includes('22') && txt.includes('39'), `${label} missing 22/39 tool counts`);
  }

  // 30s lease stale threshold agreement between code & docs
  const sharedSrc = read('tools/shared.mjs');
  const labSrc = read('tools/lab.mjs');
  assert.ok(sharedSrc.includes('30000'), 'shared.mjs missing 30000ms lease stale');
  assert.ok(labSrc.includes('STALE_MS = 30000'), 'lab.mjs missing STALE_MS = 30000');
  assert.ok(/30\s*s\b/.test(docsMulti), 'docs/multi-session.md missing 30 s lease stale doc');
  assert.ok(/30\s*s\b/.test(readme), 'README.md missing 30 s lease stale doc');
  return 'update/register/gh-release, unity_tools, compact/full, 30s lease synced';
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} contract tests failed` : `✔ ${results.length}/${results.length} contract tests passed`);
process.exitCode = failed ? 1 : 0;
