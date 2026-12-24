// B5 + C4: hợp đồng lỗi. Nơi DUY NHẤT phân loại lỗi trả cho agent: mã cố định, pha hỏng, lệnh đã chạy chưa, có thử lại an toàn không, và 1–3
// bước kế tiếp cụ thể. CLI in "next:" sau dòng ✘, MCP thêm vào nội dung lỗi; agent khỏi đoán (bench: lượt thừa đến từ trạng thái lạ không lời giải).
// Danh mục lấy từ lỗi thật hay gặp nhất trong usage.jsonl của SampleGame / SampleGame2 / large project và bench 10 việc. tools/tests/test-errcodes.mjs giữ
// danh mục không lệch (mỗi mã có next, mẫu lỗi thật ra đúng mã).
//
// executed: 'no' (chưa tới Unity / bị chặn trước khi chạy) | 'yes' (đã chạy, kết quả là lỗi) | 'unknown' (có thể đã chạy: kiểm trước khi gửi lại lệnh ghi)

const CLI = 'node <UnityLab>/tools/unitylab.mjs';
// lệnh chỉ đọc: gửi lại luôn an toàn kể cả khi không biết lần trước đã chạy chưa. Không gồm trace (vá logpoint tạm vào code), profile
// (giữ lượt riêng, bật profiler) và playcheck (vào Play): gửi lại khi lần trước còn chạy dở là chồng thêm một lượt nữa
export const READ_ONLY_CMDS = new Set(['status', 'logs', 'tree', 'get', 'check', 'ui', 'hit', 'spy', 'probe', 'refs', 'usage', 'errors', 'queue', 'who', 'help', 'list', 'hotstats', 'code', 'spatial', 'recorder', 'overview']);

export const ERROR_CATALOG = [
  { code: 'USER_PAUSED', phase: 'queue', executed: 'no', retryable: false, re: /paused UnityLab commands/i,
    next: ['do not retry: ask the user to resume (Tools > UnityLab > Pause AI commands)'] },
  { code: 'LICENSE', phase: 'connect', executed: 'no', retryable: false, re: /license (check failed|required|invalid|expired)|UnityLab license/i,
    next: ['show the message to the user as is; do not edit license files'] },
  { code: 'BRIDGE_MISSING', phase: 'connect', executed: 'no', retryable: true, re: /has never run the (UnityLab )?bridge|bridge is not installed|game chưa cài bridge/i,
    next: [`${CLI} install --game <project>`, `${CLI} up --game <project>`] },
  { code: 'UNITY_OPEN_TIMEOUT', phase: 'connect', executed: 'no', retryable: true, re: /timed out waiting for Unity to open/i,
    next: ['first import of a large project can take 10+ minutes: run up again with --timeout 1800, or wait and retry'] },
  { code: 'UNITY_NOT_RUNNING', phase: 'connect', executed: 'unknown', retryable: true, re: /Unity is not running|no longer running for this project|Unity exited before the bridge was ready/i,
    next: ['read Library/UnityLab/unity-batch.log for the cause (compile error on startup, license, project open elsewhere)', `${CLI} up --game <project>`] },
  { code: 'MODAL_DIALOG', phase: 'run', executed: 'unknown', retryable: true, re: /blocked by a modal dialog|is showing a dialog/i,
    next: [`${CLI} dialog (read the dialog text)`, 'harmless notice: dialog --press OK; anything about the user\'s work (save, discard, Safe Mode): ask the user'] },
  { code: 'PLAY_DEFERS_COMPILE', phase: 'compile', executed: 'no', retryable: true, re: /deferring script compilation until Play stops|deferred this compile until Play stops/i,
    next: ['stop Play, then run the same command again', 'or compile --restart-play (loses the Play state)'] },
  { code: 'RELOAD_NEEDS_STOP', phase: 'compile', executed: 'no', retryable: true, re: /reverting this needs a domain reload/i,
    next: ['stop Play, then compile again (or compile --restart-play)'] },
  { code: 'EDITOR_STALLED', phase: 'run', executed: 'unknown', retryable: true, re: /main thread has not ticked|made no progress for|COMPILE STALLED|compile stalled|port stayed closed/i,
    next: ['read the "Unity log tail" above: importing assets -> wait and run the command again', 'a blocking loop in Awake / OnEnable / [InitializeOnLoad] or a hung plugin: fix it, then down + up'] },
  { code: 'BUSY', phase: 'queue', executed: 'no', retryable: true, re: /is busy \(--no-wait\)/i,
    next: ['run the same command without --no-wait to wait in the queue', 'or do read-only work first (tree, get, logs, eval) and retry'] },
  { code: 'RESUME_REFUSED', phase: 'queue', executed: 'no', retryable: true, re: /cannot resume from step \d+/i,
    next: ['same task: pass --as <the session that kept Play open>', 'otherwise run the scenario from step 1 without --from'] },
  { code: 'NOT_PLAYING', phase: 'run', executed: 'no', retryable: true, re: /not in Play mode/i,
    next: ['add a {"play": "<scene>"} step before it (scenario), or run play first'] },
  { code: 'FOREIGN_COMPILE_ERROR', phase: 'compile', executed: 'no', retryable: true, re: /not from your changes/i,
    next: ['the broken file belongs to another AI session: do not edit it unless asked', 'eval / tree / get / logs still work on the loaded code; wait for that session or ask the user'] },
  { code: 'COMPILE_ERROR', phase: 'compile', executed: 'no', retryable: false, re: /COMPILE ERROR|error CS\d{4}|does not compile/i,
    next: ['fix the code at file(line,col) shown above, then run the same command again'] },
  { code: 'REQUEST_CONFLICT', phase: 'connect', executed: 'no', retryable: false, re: /already used for a different command/i,
    next: ['a client bug reused a request id: run the command again (a new id is generated)'] },
  { code: 'EDIT_INPUT', phase: 'input', executed: 'no', retryable: false, re: /no component \S+|No property \S+ in|unknown op|unknown preset|matches several types|path of the new object required/i,
    next: [`read the real names with ${CLI} get <path> (properties) or tree (objects)`, `${CLI} help edit (every op with parameters and examples)`] },
  { code: 'WORKER_READONLY', phase: 'input', executed: 'no', retryable: false, re: /is a worker of .*would write into the game/i,
    next: ['make the change in the main project, or pass save: false to try it in memory only'] },
  { code: 'LAB_MISSING', phase: 'connect', executed: 'no', retryable: false, re: /has no lab yet/i,
    next: ['ask the user before creating a lab (copies Library, needs the main Editor closed): lab create --game <project>'] },
  { code: 'ASSERT_FAILED', phase: 'verify', executed: 'yes', retryable: false, re: /expected ".*", got|· expected .* got /i,
    next: ['not a tool error: the game returned a different value; read it, fix the game code, run the scenario again'] },
  { code: 'USAGE', phase: 'input', executed: 'no', retryable: false, re: /code required: eval|scenario file not found|need --ops|usage:|is not a Unity project/i,
    next: [`${CLI} help <command>`] },
  { code: 'QUEUE_TIMEOUT', phase: 'queue', executed: 'no', retryable: true, re: /waiting for (the )?Editor turn/i,
    next: [`${CLI} queue --game <project> (who holds the Editor and for how long)`, `stale holder: ${CLI} release --game <project>; otherwise wait or ask the user`] },
  { code: 'TIMEOUT', phase: 'run', executed: 'unknown', retryable: true, re: /timed out|TimeoutError|aborted due to timeout/i,
    next: ['check whether it already ran (tree / get / logs) before sending a write command again', `${CLI} status --game <project> (is the Editor busy?)`] },
  { code: 'NO_EVENT_SYSTEM', phase: 'run', executed: 'no', retryable: false, re: /has no EventSystem/i,
    next: ['add EventSystem + StandaloneInputModule (or InputSystemUIInputModule) via edit {op:"create", path:"EventSystem", components:["EventSystem","StandaloneInputModule"]}'] },
  { code: 'BEHIND_CAMERA', phase: 'input', executed: 'no', retryable: false, re: /is behind camera/i,
    next: ['target object is outside the camera frustum: inspect its position with get or capture with shot mode "focus"'] },
  { code: 'CONNECT_FAILED', phase: 'connect', executed: 'unknown', retryable: true, re: /ECONNREFUSED|ECONNRESET|fetch failed|socket hang up/i,
    next: [`${CLI} status --game <project>`, `${CLI} up --game <project> (if Unity is not running)`] },
];

function adaptNextForMcp(step) {
  return step
    .replace(/node <UnityLab>\/tools\/unitylab\.mjs\s+help\s+edit\b/g, 'read MCP resource unity://help/edit')
    .replace(/node <UnityLab>\/tools\/unitylab\.mjs\s+help(?:\s+<command>)?\b/g, 'read MCP resource unity://help/edit or unity://help/scenario')
    .replace(/node <UnityLab>\/tools\/unitylab\.mjs\s+release(?:\s+--game\s+<project>)?/g, 'call unity_queue {action: "release"}')
    .replace(/node <UnityLab>\/tools\/unitylab\.mjs\s+get(?:\s+<[^>]+>)?/g, 'call unity_get')
    .replace(/node <UnityLab>\/tools\/unitylab\.mjs\s+(status|up|dialog|queue)(?:\s+--game\s+<project>)?/g, (_, c) => `call unity_${c}`)
    .replace(/compile --restart-play/g, 'unity_compile {restartPlay: true}');
}

// -> { code, phase, executed, retryable, safeToRetry, next } | null (không nhận ra)
export function describeError(message, { cmd, via } = {}) {
  const msg = String(message || '');
  const hit = ERROR_CATALOG.find((e) => e.re.test(msg));
  if (!hit) return null;
  const readOnly = cmd && READ_ONLY_CMDS.has(cmd);
  const safeToRetry = hit.retryable && (hit.executed === 'no' || readOnly);
  const next = via === 'mcp' ? hit.next.map(adaptNextForMcp) : hit.next;
  return { code: hit.code, phase: hit.phase, executed: readOnly && hit.executed === 'unknown' ? 'unknown (read-only command)' : hit.executed, retryable: hit.retryable, safeToRetry, next };
}

// dòng in kèm lỗi cho người / agent đọc
export function errorNextLines(info) {
  if (!info) return [];
  return [
    `  (${info.code} · ran: ${info.executed} · safe to retry as is: ${info.safeToRetry ? 'yes' : 'no'})`,
    ...info.next.map((n) => '  next: ' + n),
  ];
}
