// test-orphan-workers.mjs — kiểm thử đơn vị (không cần mở Unity) cho bộ lọc an toàn tiến trình AssetImportWorker mồ côi.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawn } from 'node:child_process';
import {
  parseCmdArgs,
  extractWorkerName,
  extractProjectPath,
  parseCreationMs,
  selectImportWorkersToStop,
  findOrphanWorkersUnderRoots,
  removeManagedDirSync,
  syncSleep,
} from '../orphan-workers.mjs';

const UNITY_EXE = 'C:\\Program Files\\Unity\\Hub\\Editor\\6000.3.25f1\\Editor\\Unity.exe';
const HUB_HELPER_EXE = 'C:\\Program Files\\Unity Hub\\resources\\unity.exe';

function makeWorkerCmd(workerIdx, projectFwd, parentPid = 47432) {
  return `"${UNITY_EXE}" "-adb2" "-batchMode" "-noUpm" "-name" "AssetImportWorker${workerIdx}" ` +
    `"-projectPath" "${projectFwd}" "-logFile" "Logs/AssetImportWorker${workerIdx}.log" ` +
    `"-srvPort" "59030" "-parentPid" "${parentPid}" "-job-worker-count" "5" "-name" "AssetImport"`;
}

export function runOrphanWorkerUnitTests() {
  const cases = [];
  const check = (name, fn) => {
    fn();
    cases.push(name);
  };

  // 1. Dòng lệnh nháy từng tham số như mẫu thật trên Windows + có 2 cờ `-name`
  check('quoted per-arg command line parsing', () => {
    const cmd = makeWorkerCmd(0, 'C:/Users/PC/AppData/Local/UnityLab/spares/open-6000.3.25f1-s2-7d98de', 47432);
    const args = parseCmdArgs(cmd);
    assert.equal(args[0], UNITY_EXE);
    assert.equal(extractWorkerName({ name: 'Unity.exe', exe: UNITY_EXE, cmd }), 'AssetImportWorker0');
    assert.equal(extractProjectPath(cmd), 'C:/Users/PC/AppData/Local/UnityLab/spares/open-6000.3.25f1-s2-7d98de');
    assert.equal(extractWorkerName({ name: 'unity.exe', exe: HUB_HELPER_EXE, cmd: `"${HUB_HELPER_EXE}" serve` }), null);
  });

  // 2. Worker có cha là Editor chạy ẩn còn sống (lệnh không tắt cha) -> KHÔNG chọn
  check('live headless parent editor is NOT selected', () => {
    const procs = [
      {
        pid: 2000, ppid: 900, createdMs: 1000, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: `"${UNITY_EXE}" -batchmode -debugCodeOptimization -projectPath "C:\\Projects\\SampleGame"`,
      },
      {
        pid: 2001, ppid: 2000, createdMs: 2500, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(0, 'C:/Projects/SampleGame', 2000),
      },
    ];
    const sel = selectImportWorkersToStop(procs, { project: 'C:\\Projects\\SampleGame' });
    assert.deepEqual(sel, []);
  });

  // 3. Worker có cha là chính Editor chạy ẩn mà lệnh vừa chủ động tắt -> CHỌN (parent-stopped)
  check('worker of explicitly stopped headless editor IS selected', () => {
    const procs = [
      {
        pid: 2000, ppid: 900, createdMs: 1000, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: `"${UNITY_EXE}" -batchmode -projectPath "C:\\Projects\\SampleGame"`,
      },
      {
        pid: 2001, ppid: 2000, createdMs: 2500, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(0, 'C:/Projects/SampleGame', 2000),
      },
    ];
    const sel = selectImportWorkersToStop(procs, {
      project: 'c:/projects/samplegame/',
      stoppedEditorPids: [2000],
    });
    assert.equal(sel.length, 1);
    assert.equal(sel[0].pid, 2001);
    assert.equal(sel[0].reason, 'parent-stopped');
  });

  // 4. Worker có cha đã chết -> CHỌN (parent-dead)
  check('dead parent worker IS selected', () => {
    const procs = [
      {
        pid: 3101, ppid: 3100, createdMs: 5000, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(1, 'C:/Users/PC/AppData/Local/UnityLab/spares/open-6000.3.25f1-s2-a3edc3', 3100),
      },
    ];
    const sel = selectImportWorkersToStop(procs, {
      project: 'C:\\Users\\PC\\AppData\\Local\\UnityLab\\spares\\open-6000.3.25f1-s2-a3edc3',
      isPidAlive: () => false,
    });
    assert.equal(sel.length, 1);
    assert.equal(sel[0].pid, 3101);
    assert.equal(sel[0].reason, 'parent-dead');
  });

  // 5. PID cha đã bị dùng lại (tiến trình khác không phải Unity.exe, Unity Hub helper, hoặc Unity.exe mới tạo sau worker) -> CHỌN
  check('reused parent PID (non-Unity, Unity Hub helper, or newer Unity.exe) IS selected', () => {
    const target = 'C:\\Users\\PC\\AppData\\Local\\UnityLab\\spares\\open-6000.3.25f1-s2-reuse';
    const procs = [
      // (a) PID 4100 nay là svchost.exe
      { pid: 4100, ppid: 4, createdMs: 1000, name: 'svchost.exe', exe: 'C:\\Windows\\System32\\svchost.exe', cmd: 'svchost.exe -k netsvcs' },
      { pid: 4101, ppid: 4100, createdMs: 3000, name: 'Unity.exe', exe: UNITY_EXE, cmd: makeWorkerCmd(0, target.replace(/\\/g, '/'), 4100) },
      // (b) PID 4200 nay là Unity Hub `resources\unity.exe serve`
      { pid: 4200, ppid: 8128, createdMs: 1000, name: 'unity.exe', exe: HUB_HELPER_EXE, cmd: `"${HUB_HELPER_EXE}" serve` },
      { pid: 4201, ppid: 4200, createdMs: 3000, name: 'Unity.exe', exe: UNITY_EXE, cmd: makeWorkerCmd(1, target.replace(/\\/g, '/'), 4200) },
      // (c) PID 4300 nay là một Unity.exe khác được tạo SAU worker (`/Date(...)/` của PowerShell 5.1)
      {
        pid: 4300, ppid: 14772, CreationDate: '/Date(1794590000000)/', Name: 'Unity.exe', ExecutablePath: UNITY_EXE,
        CommandLine: `"${UNITY_EXE}" -projectPath "C:\\Other\\Game"`,
      },
      {
        pid: 4301, ppid: 4300, CreationDate: '/Date(1794580000000)/', Name: 'Unity.exe', ExecutablePath: UNITY_EXE,
        CommandLine: makeWorkerCmd(2, target.replace(/\\/g, '/'), 4300),
      },
    ];
    assert.equal(parseCreationMs('/Date(1794590000000)/'), 1794590000000);
    const sel = selectImportWorkersToStop(procs, { project: target });
    assert.deepEqual(sel.map((w) => w.pid), [4101, 4201, 4301]);
    assert.ok(sel.every((w) => w.reason === 'parent-pid-reused'));

    // (d) Snapshot chỉ lọc Name='Unity.exe': ppid 4400 không có trong snapshot nhưng isPidAlive(4400) === true -> PID cha đã bị dùng lại
    const unitySnap = [
      { pid: 4401, ppid: 4400, createdMs: 3000, name: 'Unity.exe', exe: UNITY_EXE, cmd: makeWorkerCmd(0, target.replace(/\\/g, '/'), 4400) },
    ];
    const selSnap = selectImportWorkersToStop(unitySnap, {
      project: target,
      isPidAlive: (id) => id === 4400,
      unityOnlySnapshot: true,
    });
    assert.equal(selSnap.length, 1);
    assert.equal(selSnap[0].pid, 4401);
    assert.equal(selSnap[0].reason, 'parent-pid-reused');
  });

  // 6. Worker mồ côi nhưng thuộc project khác -> KHÔNG chọn
  check('orphan worker of another project is NOT selected', () => {
    const procs = [
      {
        pid: 5001, ppid: 5000, createdMs: 2000, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(0, 'C:/Dev/OtherProject', 5000),
      },
    ];
    const sel = selectImportWorkersToStop(procs, {
      project: 'C:\\Projects\\SampleGame',
      isPidAlive: () => false,
    });
    assert.deepEqual(sel, []);
  });

  // 7. Editor có giao diện (SampleGame2 PID 4444 + 2 worker con 8828, 13636) -> TUYỆT ĐỐI KHÔNG chọn kể cả khi truyền nhầm vào stoppedEditorPids
  check('GUI Editor and its live workers are NEVER selected', () => {
    const makeupPath = 'C:\\Users\\PC\\Downloads\\SampleGame2 Beauty_20261103_045604\\Project\\UnityProject';
    const procs = [
      {
        pid: 4444, ppid: 14772, createdMs: 1794565793144, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: `"${UNITY_EXE}" -projectPath "${makeupPath}" `,
      },
      {
        pid: 8828, ppid: 4444, createdMs: 1794566231276, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(0, makeupPath.replace(/\\/g, '/'), 4444),
      },
      {
        pid: 13636, ppid: 4444, createdMs: 1794566231286, name: 'Unity.exe', exe: UNITY_EXE,
        cmd: makeWorkerCmd(1, makeupPath.replace(/\\/g, '/'), 4444),
      },
    ];
    assert.deepEqual(selectImportWorkersToStop(procs, { project: makeupPath }), []);
    assert.deepEqual(selectImportWorkersToStop(procs, { project: makeupPath, stoppedEditorPids: [4444] }), []);
  });

  // 8. Đường dẫn qua junction thật trên đĩa (cả chiều junction -> thư mục thật lẫn chiều ngược lại + sau khi gỡ junction)
  check('junction path resolution selects matching orphan worker', () => {
    const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'ulab-junc-test-'));
    const realSpare = path.join(tmpRoot, 'spares', 'open-6000.3.25f1-s2-cafe01');
    const juncProj = path.join(tmpRoot, 'MyNewGame');
    try {
      fs.mkdirSync(realSpare, { recursive: true });
      fs.symlinkSync(realSpare, juncProj, 'junction');

      const procsOnReal = [
        {
          pid: 6001, ppid: 6000, createdMs: 3000, name: 'Unity.exe', exe: UNITY_EXE,
          cmd: makeWorkerCmd(0, realSpare.replace(/\\/g, '/'), 6000),
        },
      ];
      // Truyền đường dẫn junction, worker giữ đường dẫn thật
      const sel1 = selectImportWorkersToStop(procsOnReal, { project: juncProj, isPidAlive: () => false });
      assert.deepEqual(sel1.map((w) => w.pid), [6001]);

      // Truyền đường dẫn thật, worker giữ đường dẫn junction
      const procsOnJunc = [
        {
          pid: 6002, ppid: 6000, createdMs: 3000, name: 'Unity.exe', exe: UNITY_EXE,
          cmd: makeWorkerCmd(1, juncProj.replace(/\\/g, '/'), 6000),
        },
      ];
      const sel2 = selectImportWorkersToStop(procsOnJunc, { project: realSpare, isPidAlive: () => false });
      assert.deepEqual(sel2.map((w) => w.pid), [6002]);

      // Sau khi gỡ junction (như trong finalizeJunction), truyền kèm realPath
      fs.unlinkSync(juncProj);
      const sel3 = selectImportWorkersToStop(procsOnReal, { project: juncProj, realPath: realSpare, isPidAlive: () => false });
      assert.deepEqual(sel3.map((w) => w.pid), [6001]);

      // Quét theo thư mục gốc quản lý (spares, workers, labs) cho `lab ps`
      const managed = findOrphanWorkersUnderRoots([path.join(tmpRoot, 'spares')], {
        snapshot: [
          ...procsOnReal,
          {
            pid: 4444, ppid: 14772, createdMs: 1000, name: 'Unity.exe', exe: UNITY_EXE,
            cmd: `"${UNITY_EXE}" -projectPath "C:\\Users\\PC\\Downloads\\SampleGame2\\UnityProject"`,
          },
          {
            pid: 8828, ppid: 4444, createdMs: 2000, name: 'Unity.exe', exe: UNITY_EXE,
            cmd: makeWorkerCmd(0, 'C:/Users/PC/Downloads/SampleGame2/UnityProject', 4444),
          },
        ],
        isPidAlive: (id) => id === 4444,
      });
      assert.deepEqual(managed.map((w) => w.pid), [6001]);
    } finally {
      try { if (fs.existsSync(juncProj) && fs.lstatSync(juncProj).isSymbolicLink()) fs.unlinkSync(juncProj); } catch { /* */ }
      fs.rmSync(tmpRoot, { recursive: true, force: true });
    }
  });

  // 9. Khi thư mục vẫn bị tiến trình ngoài giữ khóa sau khi thử lại, removeManagedDirSync không nuốt lỗi mà báo rõ thư mục và PID giữ khóa
  check('locked directory failure reports exact remaining folder and holding PID', () => {
    const lockedDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ulab-lock-test-'));
    const readyFlag = path.join(lockedDir, 'ready.flag');
    const holder = spawn(process.execPath, [
      '-e',
      'const fs = require("fs"); process.chdir(process.argv[1]); fs.writeFileSync(process.argv[2], "1"); setInterval(() => {}, 1000);',
      lockedDir,
      readyFlag,
    ], { stdio: 'ignore', windowsHide: true });
    try {
      const deadline = Date.now() + 5000;
      while (!fs.existsSync(readyFlag) && Date.now() < deadline) syncSleep(30);
      const rm = removeManagedDirSync(lockedDir, { maxRetries: 2, retryDelayMs: 25, snapshot: [] });
      assert.equal(rm.ok, false);
      assert.ok(rm.error.includes(lockedDir), 'error must name remaining directory: ' + rm.error);
      assert.ok(rm.holdingPids.includes(holder.pid), `holdingPids must include ${holder.pid}: ${JSON.stringify(rm)}`);
      assert.ok(rm.error.includes(`PID ${holder.pid}`), 'error must name holding PID: ' + rm.error);
    } finally {
      try { process.kill(holder.pid); } catch { /* */ }
      for (let i = 0; i < 20 && fs.existsSync(lockedDir); i++) {
        syncSleep(40);
        try { fs.rmSync(lockedDir, { recursive: true, force: true }); } catch { /* */ }
      }
    }
  });

  return { ok: true, count: cases.length, cases };
}

const isDirectRun = process.argv[1] && path.resolve(process.argv[1]).toLowerCase() === path.resolve(fileURLToPath(import.meta.url)).toLowerCase();
if (isDirectRun) {
  const res = runOrphanWorkerUnitTests();
  console.log(`✔ ${res.count}/${res.count} orphan-workers unit tests passed`);
}
