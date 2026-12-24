// Regression tests for UnityLab bridge, dialog filtering, stall detection, and compile diagnostics.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

import { isProgressDialog, dialogText } from '../dialogs.mjs';
import { formatStallReason, isActiveWorkLog } from '../client/bridge-discovery.mjs';
import { createWaitTracker } from '../client/bridge-rpc.mjs';
import { compileSummary } from '../client/formatters.mjs';
import { classifyCompileErrors } from '../shared.mjs';
import { enableFsJournal, getJournalAsmdefFiles, stopFsJournals } from '../fs-journal.mjs';
import { sanitizeUsageError } from '../usage.mjs';
import { pruneStaleCliServers } from '../cliserve.mjs';
import { dataDir } from '../client/session-context.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');

function makeTmpUnityProject(prefix) {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), prefix)));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');
  return dir;
}

// 1. Progress dialog filtering (Bug #1)
{
  const compiling = { title: 'Compiling Scripts', text: ['Running Backend'], buttons: ['Cancel'], hasProgress: true };
  assert.equal(isProgressDialog(compiling), true, 'Compiling Scripts progress bar must be detected as progress');
  assert.match(dialogText(compiling), /\[progress, auto-closes\]/);

  const holdOn = { title: 'Hold on...', text: ['Importing Assets'], buttons: [], hasProgress: false };
  assert.equal(isProgressDialog(holdOn), true, 'Hold on... with no buttons must be detected as progress');

  const genericProgress = { title: 'Custom Unity Task', text: ['Working'], buttons: ['&Cancel'], hasProgress: true };
  assert.equal(isProgressDialog(genericProgress), true, 'msctls_progress32 with Cancel-only button must be detected as progress');

  const realSaveModal = { title: 'Scene(s) Have Been Modified', text: ['Do you want to save?'], buttons: ['Save', "Don't Save", 'Cancel'], hasProgress: false };
  assert.equal(isProgressDialog(realSaveModal), false, 'Real modal dialog must NOT be filtered as progress');

  const realChoiceWithProgressTitle = { title: 'Compiling Scripts', text: ['Proceed?'], buttons: ['OK', 'Cancel'], hasProgress: false };
  assert.equal(isProgressDialog(realChoiceWithProgressTitle), false, 'Two-button dialog with OK/Cancel must NOT be treated as progress');

  const realErrorPopup = { title: 'Unity Editor', text: ['Something failed'], buttons: ['OK'], hasProgress: false };
  assert.equal(isProgressDialog(realErrorPopup), false, 'Single OK button popup must NOT be treated as progress');

  const stallText = formatStallReason({
    phase: 'compile-wait',
    waitedMs: 12000,
    mainThreadLagMs: 12000,
    portState: 'answering',
    unityAlive: true,
    progressDialogs: [dialogText(compiling)],
  });
  assert.match(stallText, /progress: "Compiling Scripts"/);
  assert.doesNotMatch(stallText, /press a button with unity_dialog/i);
}

// 2. Bulk asset import active-work stall suppression (Bug #2)
{
  const proj = makeTmpUnityProject('unitylab-rap-import-');
  const prevStallEnv = process.env.UNITYLAB_STALL_MS;
  delete process.env.UNITYLAB_STALL_MS;
  try {
    assert.equal(isActiveWorkLog(['Start importing Assets/Audio/BGM_1.ogg using Guid(abc) (AudioImporter)']), true);
    assert.equal(isActiveWorkLog(['Unrelated normal log line']), false);

    const logFile = path.join(dataDir(proj), 'unity-batch.log');
    fs.writeFileSync(logFile, 'Start importing Assets/Audio/BGM_1.ogg using Guid(111) (AudioImporter) in 0.5s\n', 'utf8');
    const baseSt = {
      codeVersion: '1.0.2', processId: process.pid, batchMode: true, domain: 2,
      isCompiling: false, isUpdating: false, isPlaying: false,
      compileStarted: 1, compileFinished: 1, assembliesCompiled: 5, compileRequested: 1,
    };
    const tracker = createWaitTracker(proj, Date.now() - 1100, baseSt, 'pre-compile');
    const staleLagPeek = {
      portState: 'answering', mainThreadLagMs: 48788, stalledMs: 48788,
      pendingCommands: 0, currentCommand: null, processId: process.pid, domain: 2,
      isUpdating: false, importActivityAgoMs: -1, lastStatus: baseSt,
    };
    const r1 = await tracker.check(null, 'pre-compile', staleLagPeek);
    assert.equal(r1, null, 'Fresh actively-importing Editor.log must NOT trigger false COMPILE STALLED at 1.1s');

    fs.appendFileSync(logFile, 'Start importing Assets/Audio/BGM_2.ogg using Guid(222) (AudioImporter) in 0.5s\n', 'utf8');
    const r2 = await tracker.check(null, 'pre-compile', staleLagPeek);
    assert.equal(r2, null, 'Growing import log must keep resetting progress and avoid false stall');

    // Hook-based import activity (from BridgeImportActivityHook) must also suppress false stall
    const hookTracker = createWaitTracker(proj, Date.now() - 5000, baseSt, 'pre-compile');
    const oldTime = new Date(Date.now() - 3600 * 1000);
    fs.utimesSync(logFile, oldTime, oldTime);
    const rHook = await hookTracker.check(null, 'pre-compile', { ...staleLagPeek, isUpdating: true, importActivityAgoMs: 250 });
    assert.equal(rHook, null, 'Recent AssetPostprocessor importActivityAgoMs must suppress false stall');

    // Genuine hang (stale log, no import hook, mainThreadLagMs >> stallMs) must STILL report stalled
    const hangTracker = createWaitTracker(proj, Date.now() - 25000, baseSt, 'pre-compile');
    const rHang = await hangTracker.check(null, 'pre-compile', staleLagPeek);
    assert.equal(rHang?.stalled, true, 'Genuine hang with stale log and no import activity must still stall');
  } finally {
    if (prevStallEnv !== undefined) process.env.UNITYLAB_STALL_MS = prevStallEnv;
    fs.rmSync(proj, { recursive: true, force: true });
  }
}

// 3. compileSummary !r.ok before !r.compiled & Play-mode quick-check hint (Bug #3 & #5)
{
  const lines = compileSummary({
    ok: false, hot: false, compiled: false, reloaded: false,
    errors: ['Assets/YunaHudWebLogic.cs(120,4): error CS0592: bad attr'],
    ms: 766, compileWarnings: 27,
  });
  assert.match(lines[0], /^COMPILE ERROR · 766 ms · 27 warnings$/);
  assert.doesNotMatch(lines[0], /no code changes/i);

  const playCheckedLines = compileSummary({
    ok: false, hot: true, checked: true, isPlaying: true, compiled: false, reloaded: false,
    errors: ['Assets/YunaHudWebLogic.cs(120,4): error CS0592: bad attr'],
    ms: 900,
  });
  assert.ok(playCheckedLines.some((l) => /--restart-play/.test(l)), 'Play-mode quick-check hint should guide to --restart-play');
}

// 4. classifyCompileErrors dead ppid-* vs live ppid-* vs explicit session (Bug #4)
{
  const proj = makeTmpUnityProject('unitylab-rap-foreign-');
  try {
    const shDir = path.join(dataDir(proj), 'shared');
    fs.mkdirSync(shDir, { recursive: true });
    const errLine = 'Assets/Scripts/YunaHudWebLogic.cs(120,4): error CS0592: invalid attribute';

    // Dead transient ppid owner -> NOT foreign for another transient ppid session
    fs.writeFileSync(path.join(shDir, 'cs-mtimes.json'), JSON.stringify({
      files: { 'Assets/Scripts/YunaHudWebLogic.cs': { owner: 'ppid-99999999', mtimeMs: 100, size: 10 } },
    }), 'utf8');
    const deadCls = classifyCompileErrors(dataDir, proj, [errLine], 'ppid-88888888');
    assert.equal(deadCls.anyForeign, false, 'Dead transient ppid-* owner must NOT be classified as foreign');
    assert.equal(deadCls.allForeign, false);

    // Live transient ppid owner (current process) -> foreign for a different transient ppid session
    fs.writeFileSync(path.join(shDir, 'cs-mtimes.json'), JSON.stringify({
      files: { 'Assets/Scripts/YunaHudWebLogic.cs': { owner: `ppid-${process.pid}`, mtimeMs: 101, size: 11 } },
    }), 'utf8');
    const liveCls = classifyCompileErrors(dataDir, proj, [errLine], 'ppid-88888888');
    assert.equal(liveCls.anyForeign, true, 'Live concurrent ppid-* owner must still be classified as foreign');
    assert.equal(liveCls.allForeign, true);

    // Explicit named session owner -> always foreign for another session
    fs.writeFileSync(path.join(shDir, 'cs-mtimes.json'), JSON.stringify({
      files: { 'Assets/Scripts/YunaHudWebLogic.cs': { owner: 'agent-alpha', mtimeMs: 102, size: 12 } },
    }), 'utf8');
    const expCls = classifyCompileErrors(dataDir, proj, [errLine], 'ppid-88888888');
    assert.equal(expCls.anyForeign, true);
    assert.equal(expCls.allForeign, true);
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
}

// 5. fs-journal getJournalAsmdefFiles (Bug #7)
if (process.platform === 'win32') {
  const proj = makeTmpUnityProject('unitylab-rap-asmdef-');
  try {
    fs.writeFileSync(path.join(proj, 'Assets', 'Scripts', 'Game.Core.asmdef'), JSON.stringify({ name: 'Game.Core' }), 'utf8');
    fs.mkdirSync(path.join(proj, 'Assets', 'UnityLab', 'Editor'), { recursive: true });
    fs.writeFileSync(path.join(proj, 'Assets', 'UnityLab', 'Editor', 'UnityLab.Editor.asmdef'), JSON.stringify({ name: 'UnityLab.Editor' }), 'utf8');
    enableFsJournal(true);
    const list = getJournalAsmdefFiles(proj);
    assert.ok(Array.isArray(list), 'getJournalAsmdefFiles must return array on Windows');
    assert.ok(list.some((x) => x.rel === 'Assets/Scripts/Game.Core.asmdef'), 'must find project .asmdef');
    assert.ok(!list.some((x) => x.rel.includes('UnityLab/')), 'must skip Assets/UnityLab .asmdef');
  } finally {
    stopFsJournals();
    enableFsJournal(false);
    fs.rmSync(proj, { recursive: true, force: true });
  }
}

// 6. sanitizeUsageError JSON + compile error extraction (Bug #9 & #10)
{
  const jsonErr = JSON.stringify({ ok: false, error: 'saveAll cannot save scenes during Play mode' }, null, 2);
  assert.equal(sanitizeUsageError(jsonErr), 'saveAll cannot save scenes during Play mode');

  const compErr = '✘ COMPILE ERROR · 6874 ms\n  Assets/_Game/YunaHudWebLogic.cs(120,4): error CS0592: Attribute invalid\n  note: hint';
  assert.equal(sanitizeUsageError(compErr), 'Assets/_Game/YunaHudWebLogic.cs(120,4): error CS0592: Attribute invalid');

  const foreignCompErr = '✘ COMPILE ERROR (not from your changes) · 1410 ms (Unity compile 353 ms)\n  Assets/A.cs(10,2): error CS1061: missing Sum';
  assert.equal(sanitizeUsageError(foreignCompErr), 'Assets/A.cs(10,2): error CS1061: missing Sum');

  const stalledErr = '✘ COMPILE STALLED · 2817 ms\n  Unity main thread blocked by import';
  assert.equal(sanitizeUsageError(stalledErr), 'Unity main thread blocked by import');
}

// 7. pruneStaleCliServers (Bug #11)
{
  const srvDir = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-rap-srv-'));
  try {
    const deadJson = path.join(srvDir, 'dead1234.json');
    const deadTok = path.join(srvDir, 'dead1234.tok');
    const liveJson = path.join(srvDir, 'live5678.json');
    const liveTok = path.join(srvDir, 'live5678.tok');
    const oldDate = new Date(Date.now() - 60000);
    fs.writeFileSync(deadJson, JSON.stringify({ pid: 99999999 }), 'utf8');
    fs.writeFileSync(deadTok, 'tok', 'utf8');
    fs.utimesSync(deadJson, oldDate, oldDate);
    fs.writeFileSync(liveJson, JSON.stringify({ pid: process.pid }), 'utf8');
    fs.writeFileSync(liveTok, 'tok', 'utf8');
    fs.utimesSync(liveJson, oldDate, oldDate);

    const removed = pruneStaleCliServers(srvDir, 'keep0000');
    assert.equal(removed, 1);
    assert.equal(fs.existsSync(deadJson), false);
    assert.equal(fs.existsSync(deadTok), false);
    assert.equal(fs.existsSync(liveJson), true);
    assert.equal(fs.existsSync(liveTok), true);
  } finally {
    fs.rmSync(srvDir, { recursive: true, force: true });
  }
}

// 8. cmdWait auto-detects project from cwd without --game (Bug #8)
{
  const proj = makeTmpUnityProject('unitylab-rap-wait-');
  try {
    const r = spawnSync(process.execPath, [path.join(ROOT, 'tools', 'unitylab.mjs'), 'wait', '--timeout', '1', '--no-serve'], {
      cwd: proj,
      encoding: 'utf8',
      windowsHide: true,
      timeout: 15000,
    });
    const out = (r.stdout || '') + (r.stderr || '');
    assert.doesNotMatch(out, /Need --game <project> or --scan <dir>/i, 'wait must auto-detect project from cwd: ' + out);
  } finally {
    fs.rmSync(proj, { recursive: true, force: true });
  }
}

console.log('✔ rap-regressions: 8/8 checks passed');
