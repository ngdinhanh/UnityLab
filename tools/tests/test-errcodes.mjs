// Kiểm không cần Unity cho B5 / C4: danh mục lỗi không lệch. Mỗi mã có next; lỗi thật hay gặp nhất (lấy từ usage.jsonl các game) ra đúng mã;
// lệnh đọc thì "safe to retry" kể cả khi không biết đã chạy chưa, lệnh ghi thì không.
// Chạy: node tools/tests/test-errcodes.mjs
import assert from 'node:assert/strict';
import { ERROR_CATALOG, describeError, errorNextLines } from '../errcodes.mjs';

const SAMPLES = [
  ['the user paused UnityLab commands in this Editor; do not retry, ask the user', 'USER_PAUSED'],
  ['license check failed', 'LICENSE'],
  ['The Editor of C:\\G has never run the bridge (not installed, or Unity not opened yet)', 'BRIDGE_MISSING'],
  ['timed out waiting for Unity to open (the first import of a large project can take long: raise --timeout)', 'UNITY_OPEN_TIMEOUT'],
  ['Unity is no longer running for this project (exited or crashed after 3.1s during pre-compile)', 'UNITY_NOT_RUNNING'],
  ['Unity exited before the bridge was ready (compile error on startup, license, project open on another machine...)', 'UNITY_NOT_RUNNING'],
  ['Unity\'s main thread is blocked by a modal dialog ("Archive And Compress Bundles (busy for 0:12)..."): press a button', 'MODAL_DIALOG'],
  ['Unity is in Play mode and deferring script compilation until Play stops ("Recompile After Finished Playing")', 'PLAY_DEFERS_COMPILE'],
  ['reverting this needs a domain reload: stop Play, then compile again (or pass --restart-play)', 'RELOAD_NEEDS_STOP'],
  ['Unity\'s main thread has not ticked for 20.2s during cmd (running cmd:play)', 'EDITOR_STALLED'],
  ['the background full compile stalled: Unity made no progress for 61.0s during background-compile (window unfocused)', 'EDITOR_STALLED'],
  ['Editor turn is busy (--no-wait): held by sess2 (PID 4120, scenario [step 3/8: wait] for 4.1s), 1 ahead in queue', 'BUSY'],
  ['fetch failed: Unity Editor is busy (--no-wait): importing assets (Start importing Assets/Resources/x.png)', 'BUSY'],
  ['scenario failed: cannot resume from step 4: the open Play session was kept open by session "sessKeepA"', 'RESUME_REFUSED'],
  ['Unity is not in Play mode', 'NOT_PLAYING'],
  ['COMPILE ERROR (not from your changes) · 120 ms', 'FOREIGN_COMPILE_ERROR'],
  ['COMPILE ERROR · 88 ms', 'COMPILE_ERROR'],
  ["eval(1,12): error CS0103: The name 'nope_missing_ident_xyz' does not exist in the current context", 'COMPILE_ERROR'],
  ['request id 9f3a was already used for a different command', 'REQUEST_CONFLICT'],
  ['step 1: create: no component C1ProbeTypo (the script must be compiled; use the class name, not the file name)', 'EDIT_INPUT'],
  ['step 3: create: No property alignment in GameObject, RectTransform, CanvasRenderer, TextMeshProUGUI (see names with get)', 'EDIT_INPUT'],
  ['C:\\G is a worker of C:\\Main: saving would write into the game', 'WORKER_READONLY'],
  ['C:\\Projects\\SampleGame has no lab yet: node tools/unitylab.mjs lab create --game "C:\\Projects\\SampleGame"', 'LAB_MISSING'],
  ['3. eval · 12 ms · expected "3", got "2"', 'ASSERT_FAILED'],
  ["code required: eval 'return 1;' (PowerShell/bash single quotes), eval - (stdin)", 'USAGE'],
  ['scenario file not found: -p', 'USAGE'],
  ['Timed out after 600s waiting for Editor turn: held by sess2 (PID 4120, compile for 599.0s)', 'QUEUE_TIMEOUT'],
  ['timed out: the Editor is busy (import, compile, Play mode or a dialog)', 'TIMEOUT'],
  ['the running scene has no EventSystem (UI won\'t receive clicks); add one with edit', 'NO_EVENT_SYSTEM'],
  ['Player is behind camera Main Camera (not visible on screen)', 'BEHIND_CAMERA'],
  ['fetch failed: connect ECONNREFUSED 127.0.0.1:52011', 'CONNECT_FAILED'],
];

let fails = 0;
let total = 0;
const check = (name, fn) => { total++; try { fn(); console.log(`  ✔ ${name}`); } catch (e) { fails++; console.log(`  ✘ ${name} · ${e.message}`); } };

check('every catalog entry has a unique code, a phase and 1-3 concrete next steps', () => {
  const codes = new Set();
  for (const e of ERROR_CATALOG) {
    assert.ok(!codes.has(e.code), 'duplicate ' + e.code);
    codes.add(e.code);
    assert.ok(['connect', 'queue', 'compile', 'run', 'verify', 'input'].includes(e.phase), e.code + ' phase');
    assert.ok(['no', 'yes', 'unknown'].includes(e.executed), e.code + ' executed');
    assert.ok(Array.isArray(e.next) && e.next.length >= 1 && e.next.length <= 3, e.code + ' next');
  }
});
check(`${SAMPLES.length} real error messages map to the expected code`, () => {
  const wrong = SAMPLES.map(([m, want]) => [m, want, describeError(m)?.code || null]).filter(([, w, got]) => w !== got);
  assert.deepEqual(wrong, [], wrong.map(([m, w, g]) => `${w} expected, got ${g}: ${m.slice(0, 80)}`).join('\n'));
});
check('every catalog code is covered by at least one real sample', () => {
  const covered = new Set(SAMPLES.map(([, c]) => c));
  const missing = ERROR_CATALOG.map((e) => e.code).filter((c) => !covered.has(c));
  assert.deepEqual(missing, []);
});
check('timeout on a write command is not safe to retry; on a read-only command it is', () => {
  const m = 'timed out: the Editor is busy (import, compile, Play mode or a dialog)';
  assert.equal(describeError(m, { cmd: 'edit' }).safeToRetry, false);
  assert.equal(describeError(m, { cmd: 'tree' }).safeToRetry, true);
  assert.equal(describeError('Editor turn is busy (--no-wait): held by x', { cmd: 'edit' }).safeToRetry, true);
});
check('waiting in the queue timed out: never ran, safe to retry even for a write command', () => {
  const info = describeError('Timed out after 600s waiting for Editor turn: held by x', { cmd: 'edit' });
  assert.equal(info.code, 'QUEUE_TIMEOUT');
  assert.equal(info.executed, 'no');
  assert.equal(info.safeToRetry, true);
});
check('trace / profile / playcheck change Editor state: a timeout there is not safe to retry as is', () => {
  const m = 'timed out: the Editor is busy (import, compile, Play mode or a dialog)';
  for (const cmd of ['trace', 'profile', 'playcheck']) assert.equal(describeError(m, { cmd }).safeToRetry, false, cmd);
});
check('printed lines carry the code and the next steps', () => {
  const lines = errorNextLines(describeError('COMPILE ERROR · 1 ms'));
  assert.match(lines[0], /COMPILE_ERROR/);
  assert.ok(lines.some((l) => l.startsWith('  next: ')));
  assert.deepEqual(errorNextLines(describeError('some brand new message nobody knows')), []);
});

if (!total) fails = 1; // không ca nào chạy: lỗi, không phải qua
console.log(fails ? `✘ ${fails}/${total} errcodes checks failed` : `✔ ${total}/${total} errcodes checks passed`);
process.exitCode = fails ? 1 : 0;
