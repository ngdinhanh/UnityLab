// Node <-> Rust native CLI parity & latency test suite for tools/unitylab.exe.
// Run: node tools/tests/test-native-cli.mjs
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const EXE = path.join(ROOT, 'tools', 'unitylab.exe');
const CLI_MJS = path.join(ROOT, 'tools', 'unitylab.mjs');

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

function runCmdAsync(bin, args, { env = {}, cwd = ROOT, timeout = 15000 } = {}) {
  return new Promise((resolve) => {
    const t0 = performance.now();
    execFile(bin, args, {
      cwd,
      timeout,
      windowsHide: true,
      encoding: 'utf8',
      env: { ...process.env, UNITYLAB_NO_SERVE: '1', UNITYLAB_AUTOUP: '0', ...env },
    }, (err, stdout, stderr) => {
      resolve({
        code: err ? (typeof err.code === 'number' ? err.code : 1) : 0,
        stdout: (stdout || '').replace(/\r\n/g, '\n'),
        stderr: (stderr || '').replace(/\r\n/g, '\n'),
        ms: performance.now() - t0,
      });
    });
  });
}

const runRust = (args, opts = {}) => runCmdAsync(EXE, args, opts);
const runNode = (args, opts = {}) => runCmdAsync(process.execPath, [CLI_MJS, '--no-serve', ...args], opts);

function makeRichProject() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-native-cli-')));
  const w = (rel, text) => {
    const p = path.join(dir, rel);
    fs.mkdirSync(path.dirname(p), { recursive: true });
    fs.writeFileSync(p, text);
  };
  w('ProjectSettings/ProjectVersion.txt', 'm_EditorVersion: 6000.3.25f1\n');
  w('ProjectSettings/ProjectSettings.asset', 'PlayerSettings:\n  productName: Rust Parity Demo\n  activeInputHandler: 1\n  m_ActiveColorSpace: 1\n');
  w('ProjectSettings/GraphicsSettings.asset', 'GraphicsSettings:\n  m_CustomRenderPipeline: {fileID: 11400000}\n');
  w('ProjectSettings/EditorSettings.asset', 'EditorSettings:\n  m_DefaultBehaviorMode: 1\n');
  w('ProjectSettings/TagManager.asset', 'TagManager:\r\n  serializedVersion: 3\r\n  tags:\r\n  - FirstTag\r\n  - BossTag\r\n  layers:\r\n  - Default\r\n  - TransparentFX\r\n  - Ignore Raycast\r\n  - \r\n  - Water\r\n  - UI\r\n  - LayerSix\r\n  - \r\n  - Player\r\n  m_SortingLayers:\r\n  - name: Default\r\n');
  w('Packages/manifest.json', JSON.stringify({
    dependencies: {
      'com.unity.inputsystem': '1.11.2',
      'com.unity.render-pipelines.universal': '17.0.3',
      'com.unity.modules.ui': '1.0.0',
      'com.cysharp.unitask': '2.5.0',
    },
  }));
  w('ProjectSettings/EditorBuildSettings.asset', 'EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: eeeeeeeeffffffff0000000011111111\n');
  w('Assets/Scripts/Player.cs', 'using UnityEngine;\npublic class Player : MonoBehaviour {\n  public void Jump(float h) {}\n  public static int Score() => 1;\n  void Update() {}\n}\n');
  w('Assets/Scripts/Player.cs.meta', 'fileFormatVersion: 2\nguid: aaaaaaaabbbbbbbbccccccccdddddddd\n');
  w('Assets/Scripts/Boss.cs', 'public class Boss : Enemy {\n  public void Rage() {}\n}\n');
  w('Assets/Scripts/Boss.cs.meta', 'fileFormatVersion: 2\nguid: 12121212121212121212121212121212\n');
  w('Assets/Scripts/Enemy.cs', 'using UnityEngine;\npublic class Enemy : MonoBehaviour {\n  public void Hit(int d) {}\n}\n');
  w('Assets/Scripts/Enemy.cs.meta', 'fileFormatVersion: 2\nguid: 34343434343434343434343434343434\n');
  w('Assets/Editor/Tool.cs', 'using UnityEditor;\npublic class Tool : EditorWindow { public void Open() {} }\n');
  w('Assets/Tests/Tests.asmdef', JSON.stringify({ name: 'Game.Tests', references: ['UnityEngine.TestRunner'], defineConstraints: ['UNITY_INCLUDE_TESTS'] }));
  w('Assets/Tests/PlayerTests.cs', 'using NUnit.Framework;\npublic class PlayerTests { [Test] public void A() {} [UnityTest] public void B() {} }\n');
  w('Assets/UnityLab/Editor/UnityLabVersion.cs', 'namespace UnityLab { internal static class UnityLabVersion { public const string Version = "1.0.3"; } }\n');
  w('Assets/UI/HeroIcon.png', 'png');
  w('Assets/UI/HeroIcon.png.meta', 'fileFormatVersion: 2\nguid: 11112222333344445555666677778888\n');
  w('Assets/UI/MainFont.asset', 'font');
  w('Assets/UI/MainFont.asset.meta', 'fileFormatVersion: 2\nguid: 9999aaaabbbbccccddddeeeeffff0000\n');
  w('Assets/Scenes/Main.unity', [
    '%YAML 1.1',
    '--- !u!1 &100', 'GameObject:', '  m_Name: Main Camera',
    '--- !u!4 &101', 'Transform:', '  m_GameObject: {fileID: 100}', '  m_Father: {fileID: 0}',
    '--- !u!1 &200', 'GameObject:', '  m_Name: Player',
    '--- !u!4 &201', 'Transform:', '  m_GameObject: {fileID: 200}', '  m_Father: {fileID: 0}',
    '--- !u!114 &202', 'MonoBehaviour:', '  m_GameObject: {fileID: 200}', '  m_Script: {fileID: 11500000, guid: aaaaaaaabbbbbbbbccccccccdddddddd, type: 3}',
    '--- !u!1 &300', 'GameObject:', '  m_Name: PlayButton',
    '--- !u!224 &301', 'RectTransform:', '  m_GameObject: {fileID: 300}', '  m_Father: {fileID: 201}',
    '--- !u!114 &302', 'MonoBehaviour:', '  m_GameObject: {fileID: 300}', '  m_Script: {fileID: 11500000, guid: fe87c0e1cc204ed48ad3b37840f39efc, type: 3}', '  m_Sprite: {fileID: 21300000, guid: 11112222333344445555666677778888, type: 3}',
    '--- !u!114 &303', 'MonoBehaviour:', '  m_GameObject: {fileID: 300}', '  m_Script: {fileID: 11500000, guid: f4688fdb7df04437aeb418b961361dc5, type: 3}', '  m_fontAsset: {fileID: 11400000, guid: 9999aaaabbbbccccddddeeeeffff0000, type: 2}',
    '',
  ].join('\n'));
  w('Assets/Scenes/Main.unity.meta', 'fileFormatVersion: 2\nguid: eeeeeeeeffffffff0000000011111111\n');
  return dir;
}

function startMockBridge(expectedToken, handler) {
  let ulbCount = 0;
  let httpCount = 0;

  const ulbServer = net.createServer((sock) => {
    let buf = Buffer.alloc(0);
    sock.on('data', (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      while (buf.length >= 9) {
        if (buf.subarray(0, 4).toString('ascii') !== 'ULB1') { sock.destroy(); return; }
        const op = buf[4];
        let pos = 5;
        const tokLen = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + tokLen + 4) return;
        const tok = buf.subarray(pos, pos + tokLen).toString('utf8'); pos += tokLen;
        const metaLen = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + metaLen + 4) return;
        const meta = buf.subarray(pos, pos + metaLen).toString('utf8'); pos += metaLen;
        const b1Len = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + b1Len + 4) return;
        const b1 = buf.subarray(pos, pos + b1Len).toString('utf8'); pos += b1Len;
        const b2Len = buf.readInt32LE(pos); pos += 4;
        if (buf.length < pos + b2Len) return;
        pos += b2Len;
        buf = buf.subarray(pos);

        ulbCount++;
        let status = 200;
        let respObj;
        if (tok !== expectedToken) {
          status = 401;
          respObj = { ok: false, error: 'bad token' };
        } else {
          let cmd = 'status';
          let body = undefined;
          if (op === 3) cmd = 'status';
          else if (op === 5) cmd = 'peek';
          else if (op === 4) {
            const m = JSON.parse(meta || '{}');
            cmd = m.cmd;
            if (b1) body = JSON.parse(b1);
          }
          ({ status = 200, data: respObj } = handler(cmd, body));
        }
        const payload = Buffer.from(JSON.stringify(respObj), 'utf8');
        const out = Buffer.alloc(10 + payload.length);
        out.write('ULB1', 0, 4, 'ascii');
        out.writeUInt16LE(status, 4);
        out.writeInt32LE(payload.length, 6);
        payload.copy(out, 10);
        sock.write(out);
      }
    });
  });

  const httpServer = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      httpCount++;
      if (req.headers['x-bridge-token'] !== expectedToken) {
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ ok: false, error: 'bad token' }));
        return;
      }
      const cmd = (req.url || '/').replace(/^\//, '');
      const raw = Buffer.concat(chunks).toString('utf8');
      const body = raw ? JSON.parse(raw) : undefined;
      const { status = 200, data } = handler(cmd, body);
      res.writeHead(status, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(data));
    });
  });

  return new Promise((resolve, reject) => {
    ulbServer.listen(0, '127.0.0.1', () => {
      const binPort = ulbServer.address().port;
      httpServer.listen(0, '127.0.0.1', () => {
        const httpPort = httpServer.address().port;
        resolve({
          binPort,
          httpPort,
          counts: () => ({ ulb: ulbCount, http: httpCount }),
          close: () => new Promise((r) => ulbServer.close(() => httpServer.close(() => r()))),
        });
      });
    });
    ulbServer.on('error', reject);
    httpServer.on('error', reject);
  });
}

assert.ok(fs.existsSync(EXE), `missing ${EXE}`);
const proj = makeRichProject();
const isoHome = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-native-home-'));

try {
  await runCase('Wave 1 parity: overview (default, --full, --raw) matches Node byte-for-byte', async () => {
    for (const extra of [[], ['--full'], ['--raw']]) {
      const rRust = await runRust(['overview', '--game', proj, ...extra], { env: { UNITYLAB_HOME: isoHome } });
      const rNode = await runNode(['overview', '--game', proj, ...extra], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(rRust.code, 0, `Rust overview failed: ${rRust.stderr}`);
      assert.equal(rNode.code, 0, `Node overview failed: ${rNode.stderr}`);
      if (extra.includes('--raw')) {
        assert.deepEqual(JSON.parse(rRust.stdout), JSON.parse(rNode.stdout), 'overview --raw JSON mismatch');
      } else {
        assert.equal(rRust.stdout, rNode.stdout, `overview ${extra.join(' ')} mismatch`);
      }
    }
    return 'default + --full + --raw exact match';
  });

  await runCase('Wave 1 parity: refs (users, --uses, --raw) + Node<->Rust refs-cache.json v3 interop', async () => {
    // 1. Rust cold-builds cache, then Node reads Rust's cache with 0 rereads
    const rRustUsers = await runRust(['refs', 'Assets/UI/HeroIcon.png', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(rRustUsers.code, 0, rRustUsers.stderr);
    const jRust = JSON.parse(rRustUsers.stdout);
    assert.equal(jRust.total, 1);
    assert.ok(jRust.items[0].objects.some((o) => o.includes('Player/PlayButton (MonoBehaviour) [Image.m_Sprite]')));

    const rNodeUsers = await runNode(['refs', 'Assets/UI/HeroIcon.png', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(rNodeUsers.code, 0, rNodeUsers.stderr);
    const jNode = JSON.parse(rNodeUsers.stdout);
    assert.equal(jNode.index.readFiles, 0, `Node should reuse Rust v3 cache (readFiles=${jNode.index.readFiles})`);
    assert.equal(jNode.index.readMeta, 0, `Node should reuse Rust v3 cache (readMeta=${jNode.index.readMeta})`);
    assert.deepEqual({ ...jRust, index: null }, { ...jNode, index: null }, 'refs users JSON mismatch');

    // 2. --uses mode parity (strip timing ms line for text compare)
    const stripIdx = (s) => s.replace(/\n-- index: .*$/m, '');
    const uRust = await runRust(['refs', 'Assets/Scenes/Main.unity', '--uses', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    const uNode = await runNode(['refs', 'Assets/Scenes/Main.unity', '--uses', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(uRust.code, 0);
    assert.equal(stripIdx(uRust.stdout), stripIdx(uNode.stdout), 'refs --uses text mismatch');
    return 'users + --uses + bidirectional v3 cache reuse';
  });

  await runCase('Wave 1 parity: register & hotstats match Node', async () => {
    const rReg = await runRust(['register', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(rReg.code, 0, rReg.stderr);
    assert.equal(rReg.stdout.trim(), `✔ Registered ${proj}`);
    const installs = JSON.parse(fs.readFileSync(path.join(isoHome, 'state', 'installs.json'), 'utf8'));
    assert.ok(installs[proj], 'installs.json missing registered project');
    assert.equal(installs[proj].channel, 'current');

    // hotstats
    const statsFile = path.join(proj, 'Library', 'UnityLab', 'hotpatch-stats.json');
    fs.mkdirSync(path.dirname(statsFile), { recursive: true });
    fs.writeFileSync(statsFile, JSON.stringify({
      since: '2026-12-09',
      status: { patch: 18, restore: 1, nochange: 2, fallback: 3, errors: 1 },
      reasons: { 'added serialized field': { count: 3, example: 'Player.cs' } },
    }));
    const hRust = await runRust(['hotstats', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    const hNode = await runNode(['hotstats', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(hRust.stdout, hNode.stdout, 'hotstats output mismatch');
    const hReset = await runRust(['hotstats', '--reset', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
    assert.equal(hReset.stdout.trim(), '✔ hot reload stats cleared');
    assert.equal(fs.existsSync(statsFile), false);
    return 'register + hotstats + --reset exact';
  });

  await runCase('Wave 2 parity: 16 direct ULB1 TCP Bridge commands match Node + HTTP fallback + guard fallbacks', async () => {
    const token = 'test-bridge-token-123456';
    const mock = await startMockBridge(token, (cmd, body) => {
      switch (cmd) {
        case 'status':
          return {
            data: {
              ok: true,
              codeVersion: '1.0.3',
              unityVersion: '6000.3.25f1',
              processId: process.pid,
              batchMode: false,
              isPlaying: false,
              isCompiling: false,
              isUpdating: false,
              hasCompileErrors: false,
              activeScene: 'Assets/Scenes/Main.unity',
              assembliesCompiled: 1,
            },
          };
        case 'tree':
          return { data: { ok: true, text: 'Main Camera\nPlayer\n  PlayButton\n' } };
        case 'get':
          return { data: { ok: true, text: 'Player (Transform pos=(0,0,0))\n' } };
        case 'set':
          return { data: { ok: true, changes: ['Player.speed: 5 -> 10'], saved: 'Assets/Scenes/Main.unity' } };
        case 'logs':
          return { data: { ok: true, entries: [{ i: 1, type: 'Log', message: 'Boot OK', file: 'Assets/Scripts/Player.cs', line: 12 }], total: 1, next: 2 } };
        case 'spy':
          return { data: { ok: true, text: 'Player: speed=10\n' } };
        case 'settings':
          return { data: { ok: true, tags: ['FirstTag', 'BossTag'] } };
        case 'editor':
          return { data: { ok: true, action: body?.action || 'select', target: 'Player', type: 'GameObject', framed: true } };
        case 'spatial':
          return { data: { ok: true, text: 'frustum: 2 visible, 0 clipped' } };
        case 'recorder':
          return { data: { ok: true, text: 'recorder: 60 frames buffered' } };
        case 'verify':
          return { data: { ok: true, passed: body?.mode !== 'failmode', text: body?.mode === 'failmode' ? 'FAIL: 1 issue' : 'PASS: sanity ok' } };
        case 'check':
          return { data: { ok: true, brokenCount: body?.all ? 1 : 0, unassignedCount: 0, text: body?.all ? '1 broken ref in Main.unity' : '0 wiring issues (1 ms)' } };
        case 'time':
          return { data: { ok: true, frame: 42, paused: !!body?.pause, timeScale: 1, gameTime: 1.25 } };
        case 'hit':
          return { data: { ok: true, point: [100, 200], screen: '1920x1080', uiHits: [{ rank: 1, path: 'Canvas/PlayButton', sortingOrder: 0, depth: 3, raycastTarget: true }], physicsHits: [] } };
        case 'cmd':
          return { data: { ok: true, text: 'stopped Play mode' } };
        default:
          return { data: { ok: true, echo: cmd, body } };
      }
    });

    try {
      const dataDir = path.join(proj, 'Library', 'UnityLab');
      fs.mkdirSync(dataDir, { recursive: true });
      fs.writeFileSync(path.join(dataDir, 'token.txt'), token);
      fs.writeFileSync(path.join(dataDir, 'bridge.json'), JSON.stringify({
        port: mock.httpPort,
        binPort: mock.binPort,
        processId: process.pid,
      }));

      const cases = [
        ['call', 'status', '--game', proj],
        ['tree', '--depth', '2', '--game', proj],
        ['get', '--path', 'Player', '--game', proj],
        ['set', '--path', 'Player', '--prop', 'speed=10', '--game', proj],
        ['logs', '--types', 'log', '--game', proj],
        ['spy', 'Player', '--game', proj],
        ['settings', 'tags', '--game', proj],
        ['editor', 'select', 'Player', '--game', proj],
        ['spatial', 'frustum', '--game', proj],
        ['recorder', '--game', proj],
        ['verify', 'sanity', '--game', proj],
        ['verify', 'failmode', '--game', proj],
        ['check', 'all', '--strict', '--game', proj],
        ['time', '--pause', '--game', proj],
        ['hit', '[100,200]', '--game', proj],
        ['status', '--game', proj],
        ['overview', '--game', proj],
      ];

      const beforeUlb = mock.counts().ulb;
      for (const argv of cases) {
        const rRust = await runRust(argv, { env: { UNITYLAB_HOME: isoHome } });
        const rNode = await runNode(argv, { env: { UNITYLAB_HOME: isoHome } });
        assert.equal(rRust.code, rNode.code, `exit code mismatch for "${argv.join(' ')}": rust=${rRust.code} node=${rNode.code}`);
        assert.equal(rRust.stdout, rNode.stdout, `stdout mismatch for "${argv.join(' ')}"\nRUST:\n${rRust.stdout}\nNODE:\n${rNode.stdout}`);
      }
      assert.ok(mock.counts().ulb > beforeUlb + cases.length, 'expected ULB1 binary TCP traffic');

      // stop clears play-keep.json
      const keepFile = path.join(dataDir, 'play-keep.json');
      fs.writeFileSync(keepFile, '{}');
      const rStop = await runRust(['stop', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(rStop.code, 0);
      assert.equal(fs.existsSync(keepFile), false, 'stop must remove play-keep.json');

      // HTTP fallback when binPort == 0
      fs.writeFileSync(path.join(dataDir, 'bridge.json'), JSON.stringify({
        port: mock.httpPort,
        binPort: 0,
        processId: process.pid,
      }));
      const beforeHttp = mock.counts().http;
      const rHttp = await runRust(['tree', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(rHttp.code, 0);
      assert.ok(rHttp.stdout.includes('Main Camera'));
      assert.equal(mock.counts().http, beforeHttp + 1, 'HTTP fallback must hit mock HTTP server');

      // --help still falls back to Node cleanly
      const rHelp = await runRust(['overview', '--help'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(rHelp.code, 0);
      assert.ok(rHelp.stdout.includes('overview'), '--help must still render command help');

      return `all ${cases.length + 1} Bridge cmds exact over ULB1 + HTTP fallback + --help`;
    } finally {
      await mock.close();
    }
  });

  await runCase('Wave 3A parity: ui/diff, hit #id, input, time step, probe, profile, reload, wait, edit, shot, dialog, down, usage', async () => {
    const token = 'wave3a-token-987654';
    let uiCall = 0;
    let frame = 10;
    let batchMode = false;
    let isPlaying = false;
    let quitCalled = false;
    const minimalPng = Buffer.from([
      0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
      0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
      0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
      0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, 0xDE,
      0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ]);

    const mock = await startMockBridge(token, (cmd, body) => {
      switch (cmd) {
        case 'status':
          return {
            data: {
              ok: true,
              codeVersion: '1.0.3',
              unityVersion: '6000.3.25f1',
              processId: process.pid,
              batchMode,
              isPlaying,
              isCompiling: false,
              isUpdating: false,
              hasCompileErrors: false,
              activeScene: 'Assets/Scenes/Main.unity',
              frameCount: frame,
              frame,
              caps: ['bin1', 'shot2', 'batch', 'wait2'],
            },
          };
        case 'wait':
          frame += 2;
          return {
            data: {
              ok: true,
              matched: true,
              status: {
                ok: true,
                isPlaying,
                isCompiling: false,
                isUpdating: false,
                hasCompileErrors: false,
                frameCount: frame,
                activeScene: 'Assets/Scenes/Main.unity',
              },
            },
          };
        case 'ui': {
          uiCall++;
          const label = uiCall % 2 === 1 ? 'Start' : 'Continue';
          return {
            data: {
              ok: true,
              screen: '1920x1080',
              playing: true,
              items: [
                {
                  id: '1',
                  path: 'Canvas/PlayButton',
                  role: 'button',
                  text: label,
                  center: [960, 540],
                  rect: [860, 510, 200, 60],
                  interactable: true,
                },
              ],
            },
          };
        }
        case 'hit':
          return {
            data: {
              ok: true,
              point: Array.isArray(body?.at) ? body.at : [960, 540],
              target: typeof body?.at === 'string' ? body.at : undefined,
              screen: '1920x1080',
              uiHits: [{ rank: 1, path: 'Canvas/PlayButton', sortingOrder: 0, depth: 3, raycastTarget: true }],
              physicsHits: [],
            },
          };
        case 'input':
          frame += 1;
          return {
            data: {
              ok: true,
              action: body?.action || 'tap',
              at: body?.at,
              target: 'Canvas/PlayButton',
              hit: { path: 'Canvas/PlayButton', clicked: true },
              frame,
            },
          };
        case 'time':
          frame += Number(body?.step || body?.advance || 1);
          return { data: { ok: true, frame, paused: !!body?.pause, timeScale: 1, gameTime: 2.5 } };
        case 'batch': {
          const reqs = Array.isArray(body?.requests) ? body.requests : [];
          return {
            data: {
              ok: true,
              results: reqs.map((q) => {
                if (q.cmd === 'status') return { ok: true, data: { ok: true, isPlaying: false, activeScene: 'Assets/Scenes/Main.unity', unityVersion: '6000.3.25f1', batchMode: false } };
                if (q.cmd === 'tree') return { ok: true, data: { ok: true, text: 'Main Camera\nPlayer\n' } };
                if (q.cmd === 'logs') return { ok: true, data: { ok: true, entries: [], total: 0, next: 0 } };
                if (q.cmd === 'ui') return { ok: true, data: { ok: true, screen: [1920, 1080], elements: [] } };
                return { ok: true, data: { ok: true } };
              }),
            },
          };
        }
        case 'profile':
          if (body?.read) {
            return {
              data: {
                ok: true,
                done: true,
                frames: 10,
                fps: { avg: 60.0, min: 58.2, p95Ms: 16.9, maxMs: 17.5 },
                gcAllocKbPerFrame: 1.2,
                drawCalls: 12,
                batches: 8,
                triangles: 4200,
              },
            };
          }
          return { data: { ok: true, started: frame, want: Number(body?.frames || 10) } };
        case 'assetsync':
          return { data: { ok: true, spine: !!body?.spine, imported: 3, ms: 14 } };
        case 'edit':
          return { data: { ok: true, saved: 'Assets/Scenes/Main.unity', results: ['created Box'] } };
        case 'shot':
          if (body?.out) {
            fs.mkdirSync(path.dirname(body.out), { recursive: true });
            fs.writeFileSync(body.out, minimalPng);
          }
          return { data: { ok: true, shot: body?.out, written: true, w: 640, h: 360, mode: body?.mode || 'game' } };
        case 'quit':
          quitCalled = true;
          return { data: { ok: true } };
        default:
          return { data: { ok: true, echo: cmd, body } };
      }
    });

    try {
      const dataDir = path.join(proj, 'Library', 'UnityLab');
      fs.mkdirSync(dataDir, { recursive: true });
      fs.writeFileSync(path.join(dataDir, 'token.txt'), token);
      fs.writeFileSync(path.join(dataDir, 'bridge.json'), JSON.stringify({
        port: mock.httpPort,
        binPort: mock.binPort,
        processId: process.pid,
        capabilities: ['bin1', 'shot2', 'batch', 'wait2'],
      }));

      // 1. ui snapshot + diff + ui-last.json -> hit #1 & input tap --at #1
      const ui1 = await runRust(['ui', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(ui1.code, 0, ui1.stderr);
      assert.ok(ui1.stdout.includes('#1'), `expected #1 in ui output:\n${ui1.stdout}`);
      assert.ok(fs.existsSync(path.join(dataDir, 'ui-last.json')), 'ui must save ui-last.json');

      const ui2 = await runRust(['ui', '--changes', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(ui2.code, 0, ui2.stderr);
      assert.ok(ui2.stdout.includes('Continue') || ui2.stdout.includes('changed'), `expected diff in ui --changes:\n${ui2.stdout}`);

      const hitId = await runRust(['hit', '#1', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(hitId.code, 0, hitId.stderr);
      assert.ok(hitId.stdout.includes('target Canvas/PlayButton') && hitId.stdout.includes('960, 540'), `hit #1 failed:\n${hitId.stdout}`);

      const tapId = await runRust(['input', 'tap', '--at', '#1', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(tapId.code, 0, tapId.stderr);
      const tapJ = JSON.parse(tapId.stdout);
      assert.equal(tapJ.at, 'Canvas/PlayButton', 'input tap --at #1 must resolve UI path from ui-last.json');

      // 2. time --step 2, probe, profile, reload, wait, edit, shot
      const tStep = await runRust(['time', '--step', '2', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(tStep.code, 0, tStep.stderr);
      assert.ok(tStep.stdout.includes('frame'), tStep.stdout);

      const prb = await runRust(['probe', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(prb.code, 0, prb.stderr);
      assert.equal(JSON.parse(prb.stdout).ok, true);

      const prof = await runRust(['profile', '--frames', '10', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(prof.code, 0, prof.stderr);
      assert.ok(prof.stdout.includes('60') || prof.stdout.includes('10 frames'), prof.stdout);

      const rel = await runRust(['reload', 'spine', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(rel.code, 0, rel.stderr);
      assert.equal(JSON.parse(rel.stdout).spine, true);

      const wt = await runRust(['wait', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(wt.code, 0, wt.stderr);
      assert.ok(wt.stdout.includes('Editor ready'), wt.stdout);

      const ed = await runRust(['edit', '--ops', '[{"op":"create","name":"Box"}]', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(ed.code, 0, ed.stderr);
      assert.ok(ed.stdout.includes('✔ Assets/Scenes/Main.unity') && ed.stdout.includes('created Box'), ed.stdout);

      const shotOut = path.join(proj, 'Library', 'UnityLab', 'shots', 'wave3a-test.png');
      const sh = await runRust(['shot', '--out', shotOut, '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(sh.code, 0, sh.stderr);
      assert.ok(sh.stdout.includes('640x360') && fs.existsSync(shotOut), sh.stdout);

      // 3. dialog (Win32 native fast-path, should finish quickly without spawning PowerShell)
      const dlg = await runRust(['dialog', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(dlg.code, 0, dlg.stderr);
      assert.ok(dlg.ms < 1000, `native dialog took ${dlg.ms.toFixed(1)} ms (expected < 1000 ms)`);

      // 4. down: GUI protected, --if-headless exits 0, and not-running exits 0
      const downGui = await runRust(['down', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(downGui.code, 1);
      assert.ok(downGui.stdout.includes('GUI Editor is open'), downGui.stdout);

      const downIfH = await runRust(['down', '--if-headless', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(downIfH.code, 0, downIfH.stderr);
      assert.equal(JSON.parse(downIfH.stdout).skipped, true);

      // 5. usage report (automatically logged by native_cmds!) & --reset
      const usg = await runRust(['usage', '--game', proj, '--raw'], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(usg.code, 0, usg.stderr);
      const usgJ = JSON.parse(usg.stdout);
      assert.ok(usgJ.total >= 5, `expected usage telemetry entries >= 5, got ${usgJ.total}`);
      const usgReset = await runRust(['usage', '--reset', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(usgReset.code, 0);
      assert.ok(usgReset.stdout.includes('usage log cleared'));

      // Remove bridge.json -> down reports Editor not running
      fs.rmSync(path.join(dataDir, 'bridge.json'), { force: true });
      const downOff = await runRust(['down', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(downOff.code, 0, downOff.stderr);
      assert.ok(downOff.stdout.includes('Editor not running'), downOff.stdout);
      assert.equal(quitCalled, false);

      return 'ui+diff, hit #1, input #1, time, probe, profile, reload, wait, edit, shot, dialog, down, usage all passed';
    } finally {
      await mock.close();
    }
  });

  await runCase('Wave 3B parity: HotPatch warm, code sym/xref/map, eval (evalfast + evalrun), compile (nochange + patch), play', async () => {
    const bridgeToken = 'wave3b-bridge-tok';
    const hpToken = 'wave3b-hp-tok';
    let patchMode = 'nochange';
    let isPlaying = false;
    let frame = 100;

    const mockBridge = await startMockBridge(bridgeToken, (cmd, body) => {
      switch (cmd) {
        case 'status':
          return {
            data: {
              ok: true,
              codeVersion: '1.0.3',
              unityVersion: '6000.3.25f1',
              processId: process.pid,
              domain: 1,
              batchMode: false,
              isPlaying,
              isCompiling: false,
              isUpdating: false,
              hasCompileErrors: false,
              activeScene: 'Assets/Scenes/Main.unity',
              frameCount: frame,
              frame,
              caps: ['bin1', 'wait2'],
            },
          };
        case 'hotctx':
          return {
            data: {
              ok: true,
              assemblies: [{ name: 'Assembly-CSharp', outputPath: 'Library/ScriptAssemblies/Assembly-CSharp.dll', sourceFiles: ['Assets/Scripts/Player.cs'], defines: [], references: [] }],
            },
          };
        case 'wait':
          frame += 3;
          return {
            data: {
              ok: true,
              matched: true,
              status: {
                ok: true,
                isPlaying,
                isCompiling: false,
                isUpdating: false,
                hasCompileErrors: false,
                frameCount: frame,
                activeScene: 'Assets/Scenes/Main.unity',
              },
            },
          };
        case 'evalfast':
          if (body?.code === 'Time.frameCount') {
            return { data: { ok: true, fast: true, result: '100', type: 'System.Int32', ms: 0 } };
          }
          return { data: { ok: true, fast: false } };
        case 'evalrun':
          return { data: { ok: true, result: '42', type: 'System.Int32', ms: 2, logs: ['hi from evalrun'] } };
        case 'hotapply':
          return { data: { ok: true, patched: 1, restored: 0, methods: ['Player.Jump'] } };
        case 'cmd':
          if (body?.cmd === 'play') {
            isPlaying = true;
            frame += 5;
            return { data: { ok: true, text: 'entered Play mode' } };
          }
          if (body?.cmd === 'stop') {
            isPlaying = false;
            return { data: { ok: true, text: 'stopped Play mode' } };
          }
          return { data: { ok: true } };
        default:
          return { data: { ok: true, echo: cmd, body } };
      }
    });

    const hpDll = path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll');
    const hpDllTicks = fs.existsSync(hpDll)
      ? (BigInt(Math.floor(fs.statSync(hpDll).mtimeMs)) * 10000n + 621355968000000000n).toString()
      : '0';

    const hpServer = http.createServer((req, res) => {
      const chunks = [];
      req.on('data', (c) => chunks.push(c));
      req.on('end', () => {
        if (req.headers['x-hotpatch-token'] !== hpToken) {
          res.writeHead(401, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ ok: false, error: 'bad hp token' }));
          return;
        }
        const route = (req.url || '/').replace(/^\//, '');
        const raw = Buffer.concat(chunks).toString('utf8');
        const body = raw ? JSON.parse(raw) : {};
        let out = { ok: true };
        if (route === 'ping') out = { ok: true, project: proj, version: hpDllTicks };
        else if (route === 'warm') out = { ok: true, warmed: true, files: 4 };
        else if (route === 'sym') {
          out = {
            ok: true,
            count: 1,
            ms: 2,
            symbols: [{
              kind: 'Method',
              signature: 'public void Player.Jump(float h)',
              assembly: 'Assembly-CSharp',
              file: 'Assets/Scripts/Player.cs',
              line: 3,
            }],
          };
        } else if (route === 'xref') {
          out = {
            ok: true,
            ms: 3,
            symbol: { fullName: 'Player', location: { file: 'Assets/Scripts/Player.cs', line: 2 } },
            total: 1,
            references: [{
              kind: 'call',
              file: 'Assets/Scripts/Boss.cs',
              line: 2,
              enclosing: 'Boss.Rage',
              snippet: 'Player.Score()',
            }],
          };
        } else if (route === 'unitymap') {
          out = {
            ok: true,
            ms: 2,
            monoBehaviours: [{ fullName: 'Player', file: 'Assets/Scripts/Player.cs', line: 2, messages: ['Update'] }],
            scriptableObjects: [],
            editors: [],
            initHooks: [],
            burstTypes: [],
          };
        } else if (route === 'eval') {
          out = { ok: true, status: 'ok', dll: 'mock.dll', pdb: 'mock.pdb', type: 'Eval_1', ms: 5 };
        } else if (route === 'patch') {
          if (patchMode === 'nochange') {
            out = { ok: true, status: 'nochange', unchanged: true, ms: 4 };
          } else {
            out = { ok: true, status: 'patch', dll: 'patch.dll', methods: ['Player.Jump'], patched: 1, ms: 9 };
          }
        }
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(out));
      });
    });

    await new Promise((resolve) => hpServer.listen(0, '127.0.0.1', resolve));
    const hpPort = hpServer.address().port;

    try {
      const dataDir = path.join(proj, 'Library', 'UnityLab');
      fs.mkdirSync(dataDir, { recursive: true });
      fs.writeFileSync(path.join(dataDir, 'token.txt'), bridgeToken);
      fs.writeFileSync(path.join(dataDir, 'bridge.json'), JSON.stringify({
        port: mockBridge.httpPort,
        binPort: mockBridge.binPort,
        processId: process.pid,
        capabilities: ['bin1', 'wait2'],
      }));
      fs.writeFileSync(path.join(dataDir, 'hotpatch.json'), JSON.stringify({
        port: hpPort,
        pid: process.pid,
        token: hpToken,
      }));

      // 1. warm
      const wRes = await runRust(['warm', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(wRes.code, 0, wRes.stderr);
      assert.ok(wRes.stdout.includes(`HotPatch running (port ${hpPort}), warmed up`), wRes.stdout);

      // 2. code sym, xref (with YAML refs fusion!), map
      const cSym = await runRust(['code', 'sym', 'Player', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(cSym.code, 0, cSym.stderr);
      assert.ok(cSym.stdout.includes('Player.Jump'), cSym.stdout);

      const cXref = await runRust(['code', 'xref', 'Player', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(cXref.code, 0, cXref.stderr);
      assert.ok(cXref.stdout.includes('Boss.Rage') && cXref.stdout.includes('Assets/Scenes/Main.unity'), `code xref YAML fusion failed:\n${cXref.stdout}`);

      const cMap = await runRust(['code', 'map', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(cMap.code, 0, cMap.stderr);
      assert.ok(cMap.stdout.includes('unitymap: 1 MonoBehaviour') && cMap.stdout.includes('MB Player'), cMap.stdout);

      // 3. eval fast-path (evalfast) and Roslyn+evalrun path
      const eFast = await runRust(['eval', 'Time.frameCount', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(eFast.code, 0, eFast.stderr);
      assert.ok(eFast.stdout.includes('100') && eFast.stdout.includes('System.Int32'), eFast.stdout);

      const eRun = await runRust(['eval', '40 + 2', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(eRun.code, 0, eRun.stderr);
      assert.ok(eRun.stdout.includes('42') && eRun.stdout.includes('hi from evalrun'), eRun.stdout);

      // 4. compile nochange & hot-patch
      const cmpNo = await runRust(['compile', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(cmpNo.code, 0, cmpNo.stderr);
      assert.ok(cmpNo.stdout.includes('no code changes'), cmpNo.stdout);

      patchMode = 'patch';
      const cmpPatch = await runRust(['compile', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(cmpPatch.code, 0, cmpPatch.stderr);
      assert.ok(cmpPatch.stdout.includes('hot-patched 1 method') && cmpPatch.stdout.includes('Player.Jump'), cmpPatch.stdout);

      // 5. play fast-path (with nochange)
      patchMode = 'nochange';
      const pl = await runRust(['play', '--game', proj], { env: { UNITYLAB_HOME: isoHome } });
      assert.equal(pl.code, 0, pl.stderr);
      assert.ok(pl.stdout.includes('entered Play mode') && pl.stdout.includes('fully in Play'), pl.stdout);

      return 'warm, code sym/map, evalfast, evalrun, compile nochange+patch, play all passed';
    } finally {
      await new Promise((r) => hpServer.close(() => r()));
      await mockBridge.close();
    }
  });

  await runCase('Latency benchmark: unitylab.exe native Rust vs node --no-serve (5 runs median)', async () => {
    const median = (arr) => {
      const s = [...arr].sort((a, b) => a - b);
      return s[Math.floor(s.length / 2)];
    };
    const rustTimes = [];
    const nodeTimes = [];
    for (let i = 0; i < 5; i++) {
      rustTimes.push((await runRust(['overview', '--game', proj], { env: { UNITYLAB_HOME: isoHome } })).ms);
      nodeTimes.push((await runNode(['overview', '--game', proj], { env: { UNITYLAB_HOME: isoHome } })).ms);
    }
    const rMed = median(rustTimes);
    const nMed = median(nodeTimes);
    const speedup = nMed / Math.max(1, rMed);
    assert.ok(rMed < nMed, `expected Rust (${rMed.toFixed(1)} ms) faster than Node (${nMed.toFixed(1)} ms)`);
    return `overview median: Rust ${rMed.toFixed(1)} ms vs Node ${nMed.toFixed(1)} ms (${speedup.toFixed(1)}x faster)`;
  });
} finally {
  fs.rmSync(proj, { recursive: true, force: true });
  fs.rmSync(isoHome, { recursive: true, force: true });
}

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} native-cli tests failed` : `✔ ${results.length}/${results.length} native-cli tests passed`);
process.exitCode = failed ? 1 : 0;
