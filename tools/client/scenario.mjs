// scenario.mjs — multi-step Unity verification runner (write/replace/compile/play/wait/eval/assert/input/shot/logs).
import fs from 'node:fs';
import path from 'node:path';
import { storeFor, currentSession, realNorm } from '../lab.mjs';
import {
  withSharedTurn, scenarioNeedsExclusiveTurn, markSharedTurnEnteredPlay, recordSessionSources,
  updateSharedTurnDetail, activeCompileErrors, classifyCompileErrors, sleepClientAware, sharedSessionId,
} from '../shared.mjs';
import { debugSwallow } from '../debug-log.mjs';
import { callerEnv, isClientDisconnected, emitProgress } from '../reqctx.mjs';
import {
  SCENARIO_ACTIONS, plural, short, isTrue, testSummary, watchSummary, traceSummary, inputSummary, hitSummary,
  timeSummary, uiSummary, profileSummary, checkSummary, setSummary, editSummary, emptyLogsNote, fileSha,
  shaMismatch, replaceMissHint, countOccurrences, lineCount, changedLinesSummary, demangle, readableStack,
  compileSummary, reloadSummary,
} from './formatters.mjs';
import {
  norm, workerInfo, reclaimStopPlay, call, dataDir, hasCap, status, evaluate, evalCompile, evalRun, idle,
  waitStatusOrBridge, shotPath, markKeptPlay, clearKeptPlay, hasKeptPlay, getActivePlayOwner,
  isSamePlayOwnerSession, resolveKeepPlayMinutes, setKeptPlayLease, runCmd, compile, reloadAssets,
} from './core.mjs';
import { runTests, watchValues, traceMethod } from './watch-trace.mjs';
import { input, timeControl, hitTest, takeShot, uiSnapshot, diffUi, profile, checkRefs, editWithAutoCompile } from './inspect.mjs';

function parseStep(step) {
  if (typeof step === 'string') return { action: step, arg: undefined, opt: {} };
  if (!step || typeof step !== 'object' || Array.isArray(step)) throw new Error('a step must be a string or an object: ' + JSON.stringify(step));
  const action = Object.keys(step).find((k) => SCENARIO_ACTIONS.includes(k));
  if (!action) throw new Error(`step has no action (${SCENARIO_ACTIONS.join(', ')}): ${JSON.stringify(step)}`);
  const { [action]: arg, ...opt } = step;
  return { action, arg, opt };
}

// Kiểm tra đường dẫn của bước write / replace trong scenario: bắt buộc nằm gọn trong thư mục project (chặn .., ổ khác, symlink ra ngoài, .git, worker chỉ-đọc).
function resolveScenarioProjectFile(projRoot, project, rawFile) {
  const w = workerInfo(project);
  if (w) throw new Error(`${project} is a worker of ${w.source}: write / replace is refused in a read-only worker (edit files in ${w.source})`);
  if (typeof rawFile !== 'string' || !rawFile.trim()) throw new Error('file path is required');
  const rootNorm = norm(projRoot);
  const abs = path.isAbsolute(rawFile) ? norm(rawFile) : norm(path.resolve(rootNorm, rawFile));
  const rel = path.relative(rootNorm, abs);
  if (!rel || rel === '.' || rel.startsWith('..') || path.isAbsolute(rel)) {
    throw new Error(`refused to write outside the project folder (${rootNorm}): ${rawFile}`);
  }
  const firstSeg = rel.split(/[\\/]/)[0];
  if (firstSeg === '.git') throw new Error('refused to modify .git inside scenario');
  let cur = abs;
  while (cur.length > rootNorm.length && !fs.existsSync(cur)) cur = path.dirname(cur);
  if (fs.existsSync(cur)) {
    const realRoot = realNorm(rootNorm);
    const realCur = realNorm(cur);
    const realRel = path.relative(realRoot, realCur);
    if (realRel.startsWith('..') || path.isAbsolute(realRel)) {
      throw new Error(`refused to write through a link outside the project folder (${rootNorm}): ${rawFile}`);
    }
  }
  return { abs, rel: rel.split(path.sep).join('/') };
}

export async function scenario(project, steps, opts = {}) {
  if (!Array.isArray(steps) || steps.length === 0) throw new Error('steps must be an array of steps');
  if (!storeFor(project) && scenarioNeedsExclusiveTurn(steps, opts)) {
    return withSharedTurn(
      {
        dataDirFn: dataDir,
        project,
        cmd: 'scenario',
        detail: `${steps.length} step(s)${opts?.from ? ` from ${opts.from}` : ''}`,
        onReclaimPlay: () => reclaimStopPlay(project),
      },
      () => scenarioInner(project, steps, opts)
    );
  }
  return scenarioInner(project, steps, opts);
}

async function scenarioInner(project, steps, {
  from, keepPlaying = false, keepOnFail = true, stopOnFail = false, keepMinutes,
  stopOnError = true, logs = 'error', autoShot = true, resumeCmd,
  strict = false, analyze = undefined, noAnalyze = false,
  restartPlay = undefined, reenable = true, keepRunning = true,
} = {}) {
  const t0 = Date.now();
  const resolvedKeepMinutes = resolveKeepPlayMinutes(keepMinutes);
  const shouldKeepOnFail = keepOnFail !== false && !stopOnFail && resolvedKeepMinutes > 0;
  const hasFrom = from !== undefined && from !== null && from !== false && from !== '';
  let startIdx = 0;
  if (hasFrom) {
    const n = Number(from);
    if (!Number.isInteger(n) || n < 1 || n > steps.length) {
      throw new Error(`from must be a 1-based step number between 1 and ${steps.length} (got ${from})`);
    }
    startIdx = n - 1;
  }
  const projRoot = currentSession()?.root ?? project;
  const resolveInputPath = (p) => {
    if (path.isAbsolute(p)) return norm(p);
    const fromCaller = norm(p);
    if (fs.existsSync(fromCaller)) return fromCaller;
    return path.resolve(projRoot, p);
  };
  const out = { ok: true, totalSteps: steps.length, ...(hasFrom ? { from: startIdx + 1 } : {}), steps: [], shots: [], logs: [], ms: 0, project };
  const actionAt = (idx) => { try { return parseStep(steps[idx]).action; } catch { return null; } };
  const hasExplicitShot = steps.some((_, idx) => actionAt(idx) === 'shot');

  let hadSkippedPlay = false;
  for (let i = 0; i < startIdx; i++) {
    const a = actionAt(i);
    if (a === 'play') hadSkippedPlay = true;
    else if (a === 'stop') hadSkippedPlay = false;
  }

  const sInit = await status(project, 5000);
  if (hasFrom) {
    if (!sInit?.isPlaying) {
      out.ok = false;
      out.error = `cannot resume from step ${startIdx + 1}: Unity is not in Play mode (run the scenario without --from to start from step 1)`;
      out.ms = Date.now() - t0;
      return out;
    }
    const playOwner = getActivePlayOwner(project, sInit);
    if (playOwner && !isSamePlayOwnerSession(playOwner)) {
      const who = playOwner.session || 'another session';
      const kindDesc = playOwner.kind === 'kept-play'
        ? `was kept open by session "${who}"${playOwner.failedStep ? ` after step ${playOwner.failedStep} failed` : ''}`
        : `was started by session "${who}"`;
      out.ok = false;
      out.error = `cannot resume from step ${startIdx + 1}: the open Play session ${kindDesc} (you are "${sharedSessionId()}"); resume as "${who}" (--as ${who}) or run without --from to start a clean Play session from step 1`;
      out.ms = Date.now() - t0;
      return out;
    }
  } else {
    // Lệnh mới không dùng --from: nếu kịch bản sắp vào Play mới hoặc còn phiên Play treo từ lần scenario hỏng trước, thoát Play sạch trước khi compile
    let hasPlayBeforeStop = false;
    for (let i = 0; i < steps.length; i++) {
      const a = actionAt(i);
      if (a === 'stop') break;
      if (a === 'play') { hasPlayBeforeStop = true; break; }
    }
    if (sInit?.isPlaying && (hasPlayBeforeStop || (!keepPlaying && hasKeptPlay(project, sInit)))) {
      await runCmd(project, 'stop').catch(() => {});
    }
  }

  // Unity hoãn biên dịch tới khi thoát Play (Preferences › Script Changes While Playing): các bước sau sẽ chạy code CŨ -> lỗi rõ, không âm thầm
  // báo qua. Trước đây scenario --restart-play bỏ qua cờ này và báo ✔ trên code cũ (Rap, 26/11/2026)
  const markStaleCompile = (cr) => {
    if (!cr?.ok || !(cr.compileDeferred && !cr.compiled)) return;
    cr.ok = false;
    cr.errors = [`Unity deferred this compile until Play stops, so the next steps would run the OLD code${restartPlay === false ? ' (restartPlay: false)' : ''}: ` +
      'pass --restart-play (MCP restartPlay: true) to stop Play, compile and re-enter Play, or put the code edit before the play step'];
  };
  // Bước bắt đầu không phải compile / write / replace: tự compile khi mã nguồn đã đổi kể từ lần compile gần nhất (--from: bắt buộc vá nóng vào phiên Play đang mở).
  // Nếu bước đầu là write / replace thì gom compile chung ngay sau cụm sửa file để chỉ tốn 1 lần compile.
  const firstAction = actionAt(startIdx);
  let pendingEditCompile = firstAction === 'write' || firstAction === 'replace';
  const writtenAssets = []; // file tài nguyên bước write / replace vừa ghi: gửi kèm lượt compile kế tiếp (bridge cũng tự thấy qua FileSystemWatcher)
  const writtenCodeFiles = []; // file .cs bước write / replace vừa ghi: bỏ qua quét lại Assets trong recordSessionSources / markCompiledClean
  let lastEditStepNum = 0;
  let preCompileAborted = false;
  if (firstAction && firstAction !== 'compile' && !pendingEditCompile) {
    const tc = Date.now();
    let cr = null;
    try {
      // đang Play (kịch bản không có bước play) mà thay đổi không vá nóng được / Awake / Start của object đang sống đổi: mặc định dừng Play,
      // biên dịch, vào lại Play rồi mới chạy các bước (restartPlay: false -> báo lỗi thay vì kiểm trên code cũ). --from: phải vá nóng được
      cr = await compile(project, { wait: true, ifChanged: true, strict, analyze, noAnalyze, reenable, ...(hasFrom ? { requireHot: true } : { restartPlay: restartPlay !== false }) });
    } catch (e) {
      out.steps.push({ i: 0, auto: true, action: 'compile', ok: false, error: e.message, ms: Date.now() - tc });
      out.ok = false;
      out.failedStep ??= 0;
      if (stopOnError) preCompileAborted = true;
    }
    if (cr) {
      if (cr.foreignCompileNote) out.foreignCompileNote = cr.foreignCompileNote;
      if (cr.warnings?.length) (out.warnings ||= []).push(...cr.warnings);
      markStaleCompile(cr);
      if (!cr.unchanged) {
        const [head, ...rest] = compileSummary(cr);
        const errMsg = !cr.ok ? (cr.needsFullCompile ? cr.errors?.[0] : (cr.errors?.[0] || head)) : undefined;
        const st = {
          i: 0, auto: true, action: 'compile', ok: cr.ok,
          text: [head, ...rest.slice(0, 24)].join('\n'),
          ...(cr.warnings?.length ? { warnings: cr.warnings } : {}),
          ...(errMsg ? { error: errMsg } : {}),
          ...(cr.needsFullCompile ? { needsFullCompile: true } : {}),
          ms: Date.now() - tc,
        };
        out.steps.push(st);
        if (!st.ok) {
          out.ok = false;
          out.failedStep ??= 0;
          if (stopOnError) preCompileAborted = true;
        }
      }
    }
  }
  const flushEditCompile = async () => {
    if (!pendingEditCompile) return true;
    pendingEditCompile = false;
    const tc = Date.now();
    let cr;
    try {
      // giữa kịch bản (đã vào Play): chỉ vào lại Play khi gọi rõ restartPlay: true (các bước sau dựa vào trạng thái hiện tại)
      const touchedCode = writtenCodeFiles.splice(0);
      cr = await compile(project, {
        wait: true, ifChanged: true, strict, analyze, noAnalyze, reenable,
        assetPaths: writtenAssets.splice(0),
        ...(touchedCode.length ? { touched: touchedCode } : {}),
        ...(hasFrom && !played ? { requireHot: true } : {}),
        ...(restartPlay === true ? { restartPlay: true } : {}),
      });
    } catch (e) {
      out.steps.push({ i: lastEditStepNum || 0, auto: true, action: 'compile (auto)', ok: false, error: e.message, ms: Date.now() - tc });
      out.ok = false;
      out.failedStep ??= lastEditStepNum || 1;
      return false;
    }
    if (cr.foreignCompileNote) out.foreignCompileNote = cr.foreignCompileNote;
    if (cr.warnings?.length) (out.warnings ||= []).push(...cr.warnings);
    markStaleCompile(cr);
    if (!cr.unchanged) {
      const [head, ...rest] = compileSummary(cr);
      const errMsg = !cr.ok ? (cr.needsFullCompile ? cr.errors?.[0] : (cr.errors?.[0] || head)) : undefined;
      const st = {
        i: lastEditStepNum || 0, auto: true, action: 'compile (auto)', ok: cr.ok,
        text: [head, ...rest.slice(0, 24)].join('\n'),
        ...(cr.warnings?.length ? { warnings: cr.warnings } : {}),
        ...(errMsg ? { error: errMsg } : {}),
        ...(cr.needsFullCompile ? { needsFullCompile: true } : {}),
        ms: Date.now() - tc,
      };
      out.steps.push(st);
      if (!st.ok) {
        out.ok = false;
        out.failedStep ??= lastEditStepNum || 1;
        return false;
      }
    }
    return true;
  };
  const stepNeedsLogsMark = steps.some((st) => {
    try {
      const { action, arg, opt } = parseStep(st);
      if (action === 'logs') return true;
      const o = { ...opt, ...(arg && typeof arg === 'object' ? arg : {}) };
      if (action === 'wait' && o.log) return true;
      if (action === 'assert' && (o.log || o.noConsoleErrors)) return true;
      return false;
    } catch { return false; }
  });
  const canDeferErrorLogsMark = !stepNeedsLogsMark && logs === 'error' && sInit?.logErrors === 0 && typeof sInit?.logEventSeq === 'number';
  const needsLogsMark = stepNeedsLogsMark || (logs && logs !== 'none' && !canDeferErrorLogsMark);
  const mark = needsLogsMark ? await call(project, 'logs', { body: { limit: 1 }, timeoutMs: 10000 }).catch(() => null) : null;
  const since = typeof mark?.next === 'number' ? mark.next : 0;
  // Editor có thể bị mất focus hoặc game tự đặt Time.timeScale = 0 (OnApplicationFocus(false)) làm wait {seconds} kẹt.
  // Bỏ qua /keeprunning khi kịch bản không có bước play và hiện không ở Play.
  const mayRunPlay = !!(sInit?.isPlaying || hadSkippedPlay || steps.some((_, idx) => actionAt(idx) === 'play'));
  const keepRun = keepRunning !== false && callerEnv('UNITYLAB_KEEP_RUNNING') !== '0' && mayRunPlay
    ? await call(project, 'keeprunning', { body: { on: true }, timeoutMs: 5000, retry: false }).then((r) => r?.ok !== false).catch(() => false)
    : false;
  let played = false;
  const vars = new Map();
  const snapshots = new Map();

  const interpStr = (s) => {
    if (typeof s !== 'string' || vars.size === 0 || !s.includes('$')) return s;
    return s.replace(/\$\{([A-Za-z_]\w*)\}|\$([A-Za-z_]\w*)/g, (m, a1, a2) => {
      const k = a1 || a2;
      return vars.has(k) ? String(vars.get(k)) : m;
    });
  };
  const interpVal = (v) => {
    if (typeof v === 'string') return interpStr(v);
    if (Array.isArray(v)) return v.map(interpVal);
    if (v && typeof v === 'object') {
      const outObj = {};
      for (const [k, val] of Object.entries(v)) outObj[k] = interpVal(val);
      return outObj;
    }
    return v;
  };
  const probeGoState = async (goPath) => {
    const r = await call(project, 'get', { body: { path: String(goPath || ''), component: 'GameObject', props: ['m_IsActive'] }, timeoutMs: 15000 }).catch(() => ({ ok: false }));
    if (!r || r.ok === false) return { exists: false, activeSelf: false, activeInHierarchy: false };
    const activeSelf = typeof r.activeSelf === 'boolean' ? r.activeSelf : /m_IsActive = true/.test(String(r.text || ''));
    const activeInHierarchy = typeof r.activeInHierarchy === 'boolean' ? r.activeInHierarchy : activeSelf;
    return { exists: true, activeSelf, activeInHierarchy };
  };
  const cmpAssert = (actual, spec) => {
    const raw = String(actual ?? '').trim();
    const num = Number(raw);
    const hasNum = raw !== '' && Number.isFinite(num);
    let checked = 0;
    if (spec.eq !== undefined) { checked++; if (raw !== String(spec.eq).trim()) return `expected "${spec.eq}", got "${short(raw, 200)}"`; }
    if (spec.ne !== undefined) { checked++; if (raw === String(spec.ne).trim()) return `expected not "${spec.ne}", got "${short(raw, 200)}"`; }
    if (spec.contains !== undefined) { checked++; if (!raw.includes(String(spec.contains))) return `expected to contain "${spec.contains}", got "${short(raw, 200)}"`; }
    if (spec.gt !== undefined) { checked++; if (!(hasNum && num > Number(spec.gt))) return `expected > ${spec.gt}, got "${short(raw, 200)}"`; }
    if (spec.gte !== undefined) { checked++; if (!(hasNum && num >= Number(spec.gte))) return `expected >= ${spec.gte}, got "${short(raw, 200)}"`; }
    if (spec.lt !== undefined) { checked++; if (!(hasNum && num < Number(spec.lt))) return `expected < ${spec.lt}, got "${short(raw, 200)}"`; }
    if (spec.lte !== undefined) { checked++; if (!(hasNum && num <= Number(spec.lte))) return `expected <= ${spec.lte}, got "${short(raw, 200)}"`; }
    if (checked === 0) {
      return `assert schema error: missing comparison operator (valid: eq, ne, contains, gt, gte, lt, lte${spec.expect !== undefined ? '; got "expect", use "eq"' : ''})`;
    }
    return null;
  };

  const run = async (action, argIn, optIn, stepNum) => {
    const arg = interpVal(argIn);
    const opt = interpVal(optIn);
    const obj = { ...opt, ...(arg && typeof arg === 'object' && !Array.isArray(arg) ? arg : {}) };
    const saveAs = obj.saveAs ?? opt.saveAs;
    const finishStep = (res) => {
      if (res && res.ok !== false && saveAs) {
        const val = res._saveValue ?? res.result ?? res.text ?? '';
        vars.set(String(saveAs), String(val).trim());
      }
      if (res && '_saveValue' in res) delete res._saveValue;
      return res;
    };
    return finishStep(await runBody(action, arg, opt, obj, stepNum));
  };

  const runBody = async (action, arg, opt, obj, stepNum) => {
    switch (action) {
      case 'write': {
        const file = typeof arg === 'string' ? arg : (obj.file ?? opt.file);
        const text = obj.text ?? opt.text;
        if (typeof text !== 'string') return { ok: false, error: 'write requires string "text"' };
        const { abs, rel } = resolveScenarioProjectFile(projRoot, project, file);
        fs.mkdirSync(path.dirname(abs), { recursive: true });
        let before = null;
        try { before = fs.readFileSync(abs, 'utf8'); } catch (e) { debugSwallow('scenario.write.new', e); }
        const stale = shaMismatch(before, obj.ifSha ?? opt.ifSha, rel);
        if (stale) return { ok: false, error: stale };
        const sha = fileSha(text).slice(0, 8);
        // không đổi: không ghi (giữ thời điểm sửa của file), không tự compile
        if (before === text) return { ok: true, text: `${rel} unchanged (same text; not written, sha ${sha})` };
        fs.writeFileSync(abs, text, 'utf8');
        const what = before === null ? `new file, ${lineCount(text)} lines` : `overwrote: ${changedLinesSummary(before, text)}`;
        if (/\.cs$/i.test(abs)) { recordSessionSources(dataDir, project, { claimChanges: true, touchedFiles: [rel] }); writtenCodeFiles.push(rel); }
        if (/\.(cs|asmdef|asmref|rsp)$/i.test(abs)) { pendingEditCompile = true; lastEditStepNum = stepNum; }
        // tài nguyên (shader, prefab, .mat, ảnh, Spine...) trong Assets: lượt compile sau cụm sửa nhập nó + cập nhật object đang chạy (AssetSync.cs)
        else if (/^Assets\//i.test(rel) && !/\.meta$/i.test(rel)) { pendingEditCompile = true; lastEditStepNum = stepNum; writtenAssets.push(rel); }
        return { ok: true, text: `wrote ${rel} (${Buffer.byteLength(text, 'utf8')} bytes; ${what}; sha ${sha})` };
      }
      case 'replace': {
        const file = typeof arg === 'string' ? arg : (obj.file ?? opt.file);
        const oldStr = obj.old ?? opt.old;
        const newStr = obj.new ?? opt.new;
        const all = !!(obj.all ?? opt.all);
        if (typeof oldStr !== 'string' || !oldStr.length) return { ok: false, error: 'replace requires non-empty string "old"' };
        if (typeof newStr !== 'string') return { ok: false, error: 'replace requires string "new"' };
        const { abs, rel } = resolveScenarioProjectFile(projRoot, project, file);
        if (!fs.existsSync(abs)) return { ok: false, error: `file not found: ${rel}` };
        const content = fs.readFileSync(abs, 'utf8');
        const stale = shaMismatch(content, obj.ifSha ?? opt.ifSha, rel);
        if (stale) return { ok: false, error: stale };
        let oldEff = oldStr, newEff = newStr;
        let count = countOccurrences(content, oldEff);
        if (count === 0 && !oldStr.includes('\r') && oldStr.includes('\n') && content.includes('\r\n')) {
          const oldCrlf = oldStr.replace(/\n/g, '\r\n');
          const c2 = countOccurrences(content, oldCrlf);
          if (c2 > 0) { oldEff = oldCrlf; newEff = newStr.replace(/\r?\n/g, '\r\n'); count = c2; }
        }
        if (count === 0) {
          const hint = replaceMissHint(content, oldStr);
          return { ok: false, error: `"old" snippet not found in ${rel} (file was not modified)${hint ? '; ' + hint : ''}` };
        }
        if (!all && count > 1) {
          return { ok: false, error: `"old" matched ${count} places in ${rel}, expected 1 unique match (pass all: true to replace all; file was not modified)` };
        }
        let updated;
        const firstIdx = content.indexOf(oldEff);
        const atLine = content.slice(0, firstIdx).split('\n').length;
        if (all) updated = content.split(oldEff).join(newEff);
        else updated = content.slice(0, firstIdx) + newEff + content.slice(firstIdx + oldEff.length);
        const lineDelta = `${lineCount(oldEff)} -> ${lineCount(newEff)} line(s)`;
        const sha = fileSha(updated).slice(0, 8);
        if (updated === content) return { ok: true, text: `${rel} unchanged ("new" equals "old" at line ${atLine}; not written, sha ${sha})` };
        fs.writeFileSync(abs, updated, 'utf8');
        if (/\.cs$/i.test(abs)) { recordSessionSources(dataDir, project, { claimChanges: true, touchedFiles: [rel] }); writtenCodeFiles.push(rel); }
        if (/\.(cs|asmdef|asmref|rsp)$/i.test(abs)) { pendingEditCompile = true; lastEditStepNum = stepNum; }
        // tài nguyên (shader, prefab, .mat, ảnh, Spine...) trong Assets: lượt compile sau cụm sửa nhập nó + cập nhật object đang chạy (AssetSync.cs)
        else if (/^Assets\//i.test(rel) && !/\.meta$/i.test(rel)) { pendingEditCompile = true; lastEditStepNum = stepNum; writtenAssets.push(rel); }
        return { ok: true, text: `replaced ${all ? count + ' occurrence(s)' : '1 match'} in ${rel} at line ${atLine}${all && count > 1 ? ' (first)' : ''} (${lineDelta}; sha ${sha})` };
      }
      case 'compile': {
        pendingEditCompile = false;
        const r = await compile(project, {
          hot: obj.hot !== false, wait: true,
          strict: obj.strict ?? strict, analyze: obj.analyze ?? analyze, noAnalyze: obj.noAnalyze ?? noAnalyze,
          reenable: obj.reenable ?? reenable,
          assetPaths: writtenAssets.splice(0),
          ...(hasFrom && !played ? { requireHot: true } : {}),
          ...(obj.restartPlay !== undefined ? { restartPlay: obj.restartPlay } : (restartPlay === true ? { restartPlay: true } : {})),
        }); // các bước sau cần code mới: chờ luôn, lỗi báo ngay ở bước này
        if (r.foreignCompileNote) out.foreignCompileNote = r.foreignCompileNote;
        if (r.warnings?.length) (out.warnings ||= []).push(...r.warnings);
        markStaleCompile(r);
        const [head, ...rest] = compileSummary(r);
        return {
          ok: r.ok, text: [head, ...rest.slice(0, 24)].join('\n'),
          ...(r.warnings?.length ? { warnings: r.warnings } : {}),
          ...(!r.ok ? { error: r.errors?.[0] || head } : {}),
          ...(r.needsFullCompile ? { needsFullCompile: true } : {}),
        };
      }
      case 'play': {
        if ((await status(project, 3000))?.isPlaying) await runCmd(project, 'stop').catch(() => {});
        markSharedTurnEnteredPlay(dataDir, project);
        // fixed / seed áp từ khung hình đầu: của chính bước play, hoặc của bước time {fixed} đứng NGAY SAU (bước time đó vẫn chạy như thường: bridge cũ
        // bỏ qua tham số lạ của play). hold mặc định bật khi có fixed (time {fixed, hold: false} để game chạy tự do như trước)
        let pf = obj.fixed > 0 ? { fixed: obj.fixed, seed: obj.seed, hold: obj.hold !== false } : null;
        if (!pf) {
          let nx = null;
          try { nx = steps[stepNum] !== undefined ? parseStep(steps[stepNum]) : null; } catch (e) { debugSwallow('scenario.play.peekNext', e); }
          const t = nx?.action === 'time' && nx.arg && typeof nx.arg === 'object' ? nx.arg : null;
          if (t?.fixed > 0) pf = { fixed: t.fixed, seed: t.seed, hold: t.hold !== false };
        }
        const r = await runCmd(project, 'play', { scene: typeof arg === 'string' ? arg : obj.scene, fresh: obj.fresh, ...(pf ? { fixed: pf.fixed, ...(pf.seed !== undefined ? { seed: pf.seed } : {}), hold: pf.hold } : {}) }, { frames: obj.frames ?? 2 });
        if (r.ok !== false) { played = true; clearKeptPlay(project); }
        let errMsg = r.error;
        if (r.ok === false && errMsg) {
          const errs = activeCompileErrors(dataDir, project, null);
          if (errs.length) {
            const cls = classifyCompileErrors(dataDir, project, errs);
            if (cls.anyForeign) errMsg = `${errMsg} (${cls.summaryNote})`;
          }
        }
        return { ok: r.ok !== false, text: r.text, error: errMsg };
      }
      case 'stop': {
        const r = await runCmd(project, 'stop');
        if (r.ok !== false) clearKeptPlay(project);
        return { ok: r.ok !== false, text: r.text, error: r.error };
      }
      case 'wait': {
        const w = typeof arg === 'number' ? { ...obj, ms: arg } : obj;
        const tw = Date.now();
        // đang giữ (time {fixed, hold}): game chỉ tiến trong bước wait, đúng số khung hình. ms cũng tính theo thời gian game (thời gian thực vô nghĩa
        // khi game đứng yên giữa các bước)
        const sh = await status(project, 3000).catch(() => null);
        if (sh?.held && sh.isPlaying && sh.captureDeltaTime > 0) {
          const fps = 1 / sh.captureDeltaTime;
          const frames = Math.round(w.frames || 0) + Math.round((w.seconds || 0) * fps) + Math.round(((w.ms || 0) / 1000) * fps);
          const sec = (n) => Math.round((n / fps) * 1000) / 1000;
          let ran = 0;
          if (frames > 0) {
            const a = await timeControl(project, { advance: frames }, { timeoutMs: (w.timeoutSec || Math.max(60, (frames / fps) * 3)) * 1000 });
            if (a.ok === false) return { ok: false, error: a.error };
            ran = frames;
          }
          if (w.until) {
            // tiến từng đoạn 0,1 s game rồi hỏi lại; timeoutSec ở đây là giây GAME
            const chunk = Math.max(1, Math.round(fps / 10)), maxFrames = Math.round((w.timeoutSec || 10) * fps);
            const c = await evalCompile(project, w.until);
            if (!c.ok) return { ok: false, error: 'until failed to compile: ' + (c.error || (c.errors || []).join(' | ')) };
            let last = '', waited = 0;
            for (;;) {
              if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
              const r = await evalRun(project, c, { quiet: !!last }).catch((e) => ({ ok: false, error: e.message }));
              last = r.ok ? r.result : r.error;
              if (r.ok && isTrue(r.result)) break;
              if (waited >= maxFrames) return { ok: false, error: `${sec(waited)} s of game time passed, ${w.until} still not true (last: ${short(String(last), 200)})` };
              const a = await timeControl(project, { advance: chunk });
              if (a.ok === false) return { ok: false, error: a.error };
              waited += chunk;
            }
            return { ok: true, text: `true after ${sec(ran + waited)} s of game time (${ran + waited} frames, checked every ${chunk}): ${w.until}` };
          }
          // Hỗ trợ toàn bộ điều kiện khai báo (exists/gone/scene/log/text/settled) ngay cả khi đang hold: bước từng chunk khung hình
          const hasDecl = !!(w.exists || w.gone || w.scene || w.log || w.text || w.settled);
          if (hasDecl) {
            const chunk = Math.max(1, Math.round(fps / 10)), maxFrames = Math.round((w.timeoutSec || 10) * fps);
            const sigOf = (u) => JSON.stringify((u?.items || []).map((i) => [i.id, i.text || '', i.rect, !!i.off, !!i.hidden, !!i.interactable]));
            let waited = 0, prevSig = null, lastScene = '';
            for (;;) {
              if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
              if (w.exists || w.gone) {
                const st = await probeGoState(w.exists || w.gone);
                if (w.exists ? st.exists : !st.exists)
                  return { ok: true, text: `${w.exists || w.gone} ${w.exists ? 'appeared' : 'disappeared'} after ${sec(ran + waited)} s of game time (held)` };
              } else if (w.scene) {
                const s = await status(project, 3000);
                lastScene = s?.activeScene || '';
                if (lastScene && lastScene.toLowerCase().includes(String(w.scene).toLowerCase()))
                  return { ok: true, text: `scene "${lastScene}" loaded after ${sec(ran + waited)} s of game time (held)` };
              } else if (w.log) {
                const lr = await call(project, 'logs', { body: { since, types: 'error,warning,log', filter: String(w.log), limit: 5 }, timeoutMs: 10000 }).catch(() => null);
                if (lr?.ok !== false && lr?.entries?.length > 0)
                  return { ok: true, text: `log matched "${w.log}" after ${sec(ran + waited)} s of game time (held): ${short(lr.entries[0].message, 160)}` };
              } else if (w.text) {
                const want = String(w.text).toLowerCase();
                const u = await uiSnapshot(project, { diff: false, max: 200 }).catch(() => null);
                const hit = u?.items?.find((it) => !it.off && !it.hidden && String(it.text || '').toLowerCase().includes(want));
                if (hit) return { ok: true, text: `UI text "${w.text}" appeared on ${hit.path} after ${sec(ran + waited)} s of game time (held)` };
              } else if (w.settled) {
                const u = await uiSnapshot(project, { diff: false, max: 200 }).catch(() => null);
                const cur = u?.ok !== false ? sigOf(u) : null;
                if (cur && cur === prevSig) return { ok: true, text: `UI settled after ${sec(ran + waited)} s of game time (held)` };
                prevSig = cur;
              }
              if (waited >= maxFrames) {
                const what = w.exists ? `"${w.exists}" never appeared` : w.gone ? `"${w.gone}" is still present` : w.scene ? `scene "${w.scene}" not loaded (active "${lastScene || '?'}")` : w.log ? `no log matching "${w.log}"` : w.text ? `no visible UI text "${w.text}"` : 'UI did not settle';
                return { ok: false, error: `${sec(waited)} s of game time passed (held): ${what}` };
              }
              const a = await timeControl(project, { advance: chunk });
              if (a.ok === false) return { ok: false, error: a.error };
              waited += chunk;
            }
          }
          if (!frames) return { ok: true, text: 'nothing to wait for (held: give frames, seconds, until, exists, gone, scene, log, text, or settled)' };
          return { ok: true, text: `game time +${sec(frames)} s = exactly ${frames} frame(s) at fixed ${Math.round(fps * 1000) / 1000} fps (held) · ${Date.now() - tw} ms real time` };
        }
        if (w.ms) await sleepClientAware(w.ms);
        if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
        // giây thời gian game (time {fixed}: tất định, chạy ẩn nhanh hơn thời gian thực)
        let secondsNote = '';
        if (w.seconds) {
          const s0 = !w.ms && sh?.isPlaying && sh.gameTime !== undefined ? sh : await status(project, 5000);
          if (!s0?.isPlaying || s0.gameTime === undefined) return { ok: false, error: 'wait seconds needs Play mode (and a bridge with status.gameTime)' };
          const target = s0.gameTime + w.seconds;
          const f = await waitStatusOrBridge(project, { minGameTime: target, allowNotPlaying: true }, (s) => !s.isPlaying || s.gameTime >= target, { timeoutMs: (w.timeoutSec || Math.max(30, w.seconds * 3)) * 1000, intervalMs: 30, abortOnDisconnect: true });
          if (!f.ok) {
            const st = f.status || {};
            const why = st.isPaused ? 'the Editor is paused (time { pause: false } / unpause)'
              : st.timeScale === 0 ? `Time.timeScale is 0${st.isFocused === false && !st.batchMode ? ' and the Unity Editor is not focused: the game probably paused itself in OnApplicationFocus(false) / OnApplicationPause' : ' (the game or a step set it)'}; add {eval: "UnityEngine.Time.timeScale = 1f; return 1;"} before the wait, or wait {frames} instead`
              : 'paused, or timeScale 0?';
            return { ok: false, error: f.disconnected ? f.error : `game time did not reach +${w.seconds} s (${s0.gameTime} -> ${f.status?.gameTime}): ${why}` };
          }
          if (!f.status?.isPlaying) {
            return { ok: false, error: `Play mode stopped before game time reached +${w.seconds} s (${s0.gameTime} -> ${f.status?.gameTime ?? '?'})` };
          }
          secondsNote = `game time +${w.seconds} s in ${Date.now() - tw} ms real time${f.status?.captureDeltaTime > 0 ? ` (fixed ${Math.round(1 / f.status.captureDeltaTime)} fps)` : ''}`;
          const hasFollowup = !!(w.frames || w.until || w.exists || w.gone || w.scene || w.log || w.text || w.settled);
          if (!hasFollowup) return { ok: true, text: secondsNote };
        }
        if (w.frames) {
          const s0 = !w.ms && sh?.isPlaying && sh.frame !== undefined ? sh : await status(project, 5000);
          if (!s0?.isPlaying || s0.frame === undefined) return { ok: false, error: 'wait frames needs Play mode (and a bridge with status.frame)' };
          const targetFrame = s0.frame + w.frames;
          const f = await waitStatusOrBridge(project, { minFrame: targetFrame }, (s) => s.frame >= targetFrame, { timeoutMs: (w.timeoutSec || 30) * 1000, intervalMs: 50, abortOnDisconnect: true });
          if (!f.ok) return { ok: false, error: f.disconnected ? f.error : `frames did not advance by ${w.frames} (${s0.frame} -> ${f.status?.frame})` };
        }
        if (w.until) {
          const limit = (w.timeoutSec || 10) * 1000;
          let c = null, last = '';
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const s = await status(project, 3000);
            if (!s || !idle(s)) { await sleepClientAware(150); continue; }
            if (!c || c.domain !== s.processId * 1000000 + s.domain) {
              c = await evalCompile(project, w.until);
              if (!c.ok) return { ok: false, error: 'until failed to compile: ' +(c.error || (c.errors || []).join(' | ')) };
            }
            const r = await evalRun(project, c, { quiet: !!last }).catch((e) => ({ ok: false, error: e.message }));
            last = r.ok ? r.result : r.error;
            if (r.ok && isTrue(r.result)) {
              const msg = `true after ${Date.now() - tw} ms: ${w.until}`;
              return { ok: true, text: c.repairNote ? `${c.repairNote}\n${msg}` : msg };
            }
            await sleepClientAware(150);
          }
          return { ok: false, error: `${limit / 1000} s passed, ${w.until} still not true (last: ${short(String(last), 200)})` };
        }
        // Điều kiện khai báo không cần viết C#: exists, gone, scene, log, text, settled
        if (w.exists || w.gone) {
          const targetPath = w.exists || w.gone;
          const limit = (w.timeoutSec || 10) * 1000;
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const st = await probeGoState(targetPath);
            if (w.exists ? st.exists : !st.exists)
              return { ok: true, text: `${targetPath} ${w.exists ? 'appeared' : 'disappeared'} after ${Date.now() - tw} ms` };
            await sleepClientAware(100);
          }
          return { ok: false, error: `${limit / 1000} s passed: "${targetPath}" ${w.exists ? 'never appeared' : 'is still present'}` };
        }
        if (w.scene) {
          const want = String(w.scene).toLowerCase();
          const limit = (w.timeoutSec || 15) * 1000;
          if (hasCap(project, 'wait3')) {
            const ws = await waitStatusOrBridge(project, { wantScene: String(w.scene) }, (s) => !!(s.activeScene && s.activeScene.toLowerCase().includes(want)), { timeoutMs: limit, intervalMs: 100, abortOnDisconnect: true });
            if (ws.ok) return { ok: true, text: `scene "${ws.status?.activeScene || w.scene}" loaded after ${Date.now() - tw} ms` };
            if (ws.disconnected) return { ok: false, error: ws.error };
            return { ok: false, error: `${limit / 1000} s passed: expected scene matching "${w.scene}", active is "${ws.status?.activeScene || '?'}"` };
          }
          let lastScene = '';
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const s = await status(project, 3000);
            lastScene = s?.activeScene || '';
            if (lastScene && lastScene.toLowerCase().includes(want)) return { ok: true, text: `scene "${lastScene}" loaded after ${Date.now() - tw} ms` };
            await sleepClientAware(120);
          }
          return { ok: false, error: `${limit / 1000} s passed: expected scene matching "${w.scene}", active is "${lastScene || '?'}"` };
        }
        if (w.log) {
          const limit = (w.timeoutSec || 15) * 1000;
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const r = await call(project, 'logs', { body: { since, types: 'error,warning,log', filter: String(w.log), limit: 5 }, timeoutMs: 10000 }).catch(() => null);
            if (r?.ok !== false && r?.entries?.length > 0) return { ok: true, text: `log matched "${w.log}" after ${Date.now() - tw} ms: ${short(r.entries[0].message, 160)}` };
            await sleepClientAware(150);
          }
          return { ok: false, error: `${limit / 1000} s passed: no Console log matching "${w.log}"` };
        }
        if (w.text) {
          const want = String(w.text).toLowerCase();
          const limit = (w.timeoutSec || 15) * 1000;
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const u = await uiSnapshot(project, { diff: false, max: 200 }).catch(() => null);
            const hit = u?.items?.find((it) => !it.off && !it.hidden && String(it.text || '').toLowerCase().includes(want));
            if (hit) return { ok: true, text: `UI text "${w.text}" appeared on ${hit.path} after ${Date.now() - tw} ms` };
            await sleepClientAware(150);
          }
          return { ok: false, error: `${limit / 1000} s passed: no visible UI text matching "${w.text}"` };
        }
        if (w.settled) {
          const limit = (w.timeoutSec || 10) * 1000;
          const sigOf = (u) => JSON.stringify((u?.items || []).map((i) => [i.id, i.text || '', i.rect, !!i.off, !!i.hidden, !!i.interactable]));
          let prev = null;
          while (Date.now() - tw < limit) {
            if (isClientDisconnected()) return { ok: false, error: 'CLI client disconnected' };
            const u = await uiSnapshot(project, { diff: false, max: 200 }).catch(() => null);
            const cur = u?.ok !== false ? sigOf(u) : null;
            if (cur && cur === prev) return { ok: true, text: `UI settled after ${Date.now() - tw} ms` };
            prev = cur;
            await sleepClientAware(150);
          }
          return { ok: false, error: `${limit / 1000} s passed: UI did not settle` };
        }
        return { ok: true, text: secondsNote ? `${secondsNote}; waited ${Date.now() - tw} ms` : `waited ${Date.now() - tw} ms` };
      }
      case 'click': {
        const r = await runCmd(project, 'click', { path: typeof arg === 'string' ? arg : obj.path });
        return { ok: r.ok !== false, text: r.text, error: r.error };
      }
      case 'ui': {
        const r = await uiSnapshot(project, obj);
        if (r.ok === false) return { ok: false, error: r.error };
        return { ok: true, text: uiSummary(r, { changes: !!obj.changes, max: obj.max ?? 80 }).join('\n') };
      }
      case 'profile': {
        const r = await profile(project, { frames: typeof arg === 'number' ? arg : obj.frames ?? 300, ...(Array.isArray(obj.markers) ? { markers: obj.markers } : {}) });
        return r.ok === false ? { ok: false, error: r.error } : { ok: true, text: profileSummary(r).join('\n') };
      }
      case 'watch': {
        const w = Array.isArray(arg) ? { ...obj, exprs: arg } : typeof arg === 'string' ? { ...obj, exprs: [arg] } : obj;
        const r = await watchValues(project, w);
        if (r.ok === false) return { ok: false, error: [r.error || 'watch failed', ...(r.errors || [])].join('\n') };
        return { ok: true, text: watchSummary(r).join('\n') };
      }
      case 'trace': {
        const t = typeof arg === 'string' ? { ...obj, method: arg } : obj;
        const r = await traceMethod(project, t);
        if (r.ok === false) return { ok: false, error: [r.error || 'trace failed', ...(r.errors || [])].join('\n') };
        return { ok: true, text: traceSummary(r).join('\n') };
      }
      case 'buttons': {
        const r = await runCmd(project, 'buttons', { filter: typeof arg === 'string' ? arg : obj.filter });
        if (r.ok === false) return { ok: false, error: r.error };
        return { ok: true, text: [r.text, ...(r.buttons || []).map((b) => `${b.path}${b.text ? `  "${b.text}"` : ''}`)].join('\n') };
      }
      case 'eval': {
        const code = typeof arg === 'string' ? arg : obj.code;
        const r = await evaluate(project, code);
        const logLines = [
          ...(r.repairNote ? [r.repairNote] : []),
          ...(r.logs || []).map((l) => 'log: ' + l),
        ];
        if (!r.ok) {
          const errHead = demangle(r.error || 'compile failed');
          const stTrace = r.stack ? readableStack(project, r.stack) : '';
          return { ok: false, error: [errHead, ...(r.errors || []), ...(stTrace ? [stTrace] : [])].join('\n'), text: logLines.join('\n') };
        }
        const want = opt.expect ?? obj.expect;
        const text = [...logLines, short(String(r.result))].join('\n');
        if (want !== undefined && String(r.result).trim() !== String(want).trim()) return { ok: false, text, error: `expected "${want}", got "${short(String(r.result), 200)}"` };
        return { ok: true, text, _saveValue: String(r.result) };
      }
      case 'assert': {
        const a = typeof arg === 'string' ? { ...obj, exists: arg } : obj;
        let checked = 0;
        const texts = [];
        let saveVal;
        if (a.exists || a.gone || a.active) {
          checked++;
          const pth = a.exists || a.gone || a.active;
          const st = await probeGoState(pth);
          const actual = a.active ? st.activeInHierarchy : st.exists;
          const want = !a.gone;
          if (actual !== want) {
            const label = a.active ? `active "${pth}"` : a.exists ? `exists "${pth}"` : `gone "${pth}"`;
            return { ok: false, error: `assert ${label}: expected "${want}", got "${actual}"` };
          }
          texts.push(`assert ${a.active ? 'active' : a.exists ? 'exists' : 'gone'}: ${pth}`);
        }
        if (a.scene !== undefined && !(a.path && a.prop)) {
          checked++;
          const s = await status(project, 5000);
          const cur = s?.activeScene || '';
          const ok = cur.toLowerCase().includes(String(a.scene).toLowerCase());
          if (!ok) return { ok: false, error: `assert scene: expected "${a.scene}", got "${cur || '(none)'}"` };
          texts.push(`assert scene: ${cur}`);
        }
        if (a.noConsoleErrors) {
          checked++;
          const r = await call(project, 'logs', { body: { since, types: 'error', limit: 10 }, timeoutMs: 15000 });
          if (r.ok === false) return { ok: false, error: r.error };
          if (r.entries?.length) return { ok: false, error: `expected "0" console errors, got "${r.entries.length}": ${short(r.entries[0].message, 200)}` };
          texts.push('assert noConsoleErrors: 0 errors');
        }
        if (a.log !== undefined) {
          checked++;
          const r = await call(project, 'logs', { body: { since, types: 'error,warning,log', filter: String(a.log), limit: 5 }, timeoutMs: 15000 });
          if (r.ok === false) return { ok: false, error: r.error };
          if (!r.entries?.length) return { ok: false, error: `expected log matching "${a.log}", got "none"` };
          texts.push(`assert log "${a.log}": matched (${r.entries.length})`);
        }
        if (a.ui !== undefined) {
          checked++;
          const u = await uiSnapshot(project, { diff: false, max: 200 });
          if (u.ok === false) return { ok: false, error: u.error };
          const q = String(a.ui).toLowerCase();
          const hit = (u.items || []).find((it) => !it.off && !it.hidden && (String(it.text || '').toLowerCase().includes(q) || String(it.path || '').toLowerCase().includes(q)));
          if (!hit) return { ok: false, error: `expected visible UI "${a.ui}", got "not found"` };
          if (a.clickable && (!hit.interactable || hit.covered)) return { ok: false, error: `expected clickable UI "${a.ui}", got "${hit.covered ? 'covered by ' + hit.covered : 'not interactable'}"` };
          texts.push(`assert ui "${a.ui}": #${hit.id} ${hit.path}`);
        }
        if (a.path && a.prop) {
          checked++;
          const g = await call(project, 'get', { body: { path: a.path, ...(a.component ? { component: a.component } : {}), props: [a.prop], ...(a.scene ? { scene: a.scene } : {}), ...(a.prefab ? { prefab: a.prefab } : {}) }, timeoutMs: 60000 });
          if (g.ok === false) return { ok: false, error: g.error };
          const line = String(g.text || '').split(/\r?\n/).find((l) => l.includes(' = '));
          if (!line) return { ok: false, error: `assert ${a.path}.${a.prop}: property not found` };
          const valRaw = line.split(' = ').slice(1).join(' = ').trim().replace(/  \([^)]*\)\s*$/, '').trim();
          let parsed = valRaw;
          try { const j = JSON.parse(valRaw); parsed = typeof j === 'string' ? j : JSON.stringify(j); } catch (e) { debugSwallow('scenario.assert.parseVal', e); }
          const diff = cmpAssert(parsed, a);
          if (diff) return { ok: false, error: `assert ${a.path}.${a.prop}: ${diff}` };
          texts.push(`assert ${a.path}.${a.prop} = ${parsed}`);
          saveVal = parsed;
        }
        if (a.count !== undefined) {
          checked++;
          const find = typeof a.count === 'string' ? a.count : a.find;
          const tr = await call(project, 'tree', { body: { find: String(find || ''), ...(a.root ? { root: a.root } : {}), maxNodes: 500 }, timeoutMs: 60000 });
          if (tr.ok === false) return { ok: false, error: tr.error };
          const n = tr.nodes ?? 0;
          const diff = cmpAssert(n, a);
          if (diff) return { ok: false, error: `assert count(${find}): ${diff}` };
          texts.push(`assert count(${find}) = ${n}`);
          saveVal = String(n);
        }
        if (checked === 0) {
          return {
            ok: false,
            error: 'assert schema error: 0 assertions checked; valid assert keys are exists, gone, active, path+prop (with eq/ne/contains/gt/gte/lt/lte), ui, count (with eq/ne/contains/gt/gte/lt/lte), scene, noConsoleErrors, log',
          };
        }
        return { ok: true, text: texts.join('; '), ...(saveVal !== undefined ? { _saveValue: saveVal } : {}) };
      }
      case 'snapshot': {
        const s = typeof arg === 'string' ? { ...obj, name: arg } : obj;
        const name = s.name || 'default';
        const snap = { name, at: Date.now() };
        if (s.tree !== false) {
          const tr = await call(project, 'tree', { body: { ...(s.root ? { root: s.root } : {}), depth: s.depth ?? 10, maxNodes: 400 }, timeoutMs: 60000 });
          if (tr.ok !== false) snap.treeLines = String(tr.text || '').split(/\r?\n/).filter(Boolean);
        }
        if (s.ui !== false) {
          const u = await uiSnapshot(project, { diff: false, ...(s.root ? { root: s.root } : {}), max: 200 }).catch(() => null);
          if (u?.ok !== false) snap.ui = u.items || [];
        }
        snapshots.set(name, snap);
        return { ok: true, text: `snapshot "${name}" saved (${snap.treeLines?.length || 0} tree lines, ${snap.ui?.length || 0} UI items)` };
      }
      case 'diff': {
        const d = typeof arg === 'string' ? { ...obj, from: arg } : obj;
        const name = d.from || d.name || 'default';
        const prev = snapshots.get(name);
        if (!prev) return { ok: false, error: `no snapshot named "${name}" (call {"snapshot": "${name}"} first)` };
        const lines = [`diff vs snapshot "${name}":`];
        let changes = 0;
        if (prev.ui) {
          const curU = await uiSnapshot(project, { diff: false, ...(d.root ? { root: d.root } : {}), max: 200 }).catch(() => null);
          if (curU?.ok !== false) {
            const uiD = diffUi(prev.ui, curU.items || []);
            for (const x of uiD.added.slice(0, 15)) { lines.push(`  + UI [${x.role}] ${x.path}${x.text ? ` "${x.text}"` : ''}`); changes++; }
            for (const x of uiD.removed.slice(0, 15)) { lines.push(`  - UI [${x.role}] ${x.path}`); changes++; }
            for (const x of uiD.changed.slice(0, 15)) { lines.push(`  ~ UI ${x.path}: ${x.what.join(', ')}`); changes++; }
          }
        }
        if (prev.treeLines) {
          const curT = await call(project, 'tree', { body: { ...(d.root ? { root: d.root } : {}), depth: d.depth ?? 10, maxNodes: 400 }, timeoutMs: 60000 });
          if (curT.ok !== false) {
            const curLines = String(curT.text || '').split(/\r?\n/).filter(Boolean);
            const oldSet = new Set(prev.treeLines), curSet = new Set(curLines);
            const addedT = curLines.filter((l) => !oldSet.has(l)).slice(0, 15);
            const remT = prev.treeLines.filter((l) => !curSet.has(l)).slice(0, 15);
            for (const l of addedT) { lines.push(`  + tree: ${l.trim()}`); changes++; }
            for (const l of remT) { lines.push(`  - tree: ${l.trim()}`); changes++; }
          }
        }
        if (changes === 0) lines.push('  (no hierarchy or UI changes)');
        return { ok: true, text: lines.join('\n') };
      }
      case 'shot': {
        const a = typeof arg === 'string' ? { ...obj, out: arg } : obj;
        const needsPng = a.ref !== undefined || !!a.golden;
        const wantJpg = !needsPng && typeof a.format === 'string' && /^jpe?g$/i.test(a.format.trim());
        const defaultOut = shotPath(project);
        const outFile = a.out ? norm(a.out) : (wantJpg ? defaultOut.replace(/\.png$/i, '.jpg') : defaultOut);
        const isSpecialMode = !!(a.mode && a.mode !== 'game') || !!a.prefab || !!a.path || !!a.camera
          || !!a.strip || !!a.contactSheet || a.maxDim !== undefined || !!a.format || a.quality !== undefined
          || !!a.debug || !!a.pos || !!a.lookAt || a.dist !== undefined || !!a.bg || !!a.angles || !!a.scene || !!a.root;
        const shotOpts = needsPng && typeof a.format === 'string' && /^jpe?g$/i.test(a.format.trim())
          ? { ...a, format: 'png', out: outFile }
          : { ...a, out: outFile };
        const r = isSpecialMode
          ? await takeShot(project, shotOpts)
          : await runCmd(project, 'playshot', { out: outFile, w: a.w, h: a.h, render: a.render });
        if (r.ok === false) return { ok: false, error: r.error };
        if (a.annotate && !isSpecialMode && !r.annotated && r.shot && /\.png$/i.test(r.shot) && fs.existsSync(r.shot)) {
          const ui = await uiSnapshot(project, { diff: false, ...(a.scene ? { scene: a.scene } : {}), ...(a.prefab ? { prefab: a.prefab } : {}), ...(a.root ? { root: a.root } : {}) }).catch(() => null);
          if (ui?.ok !== false && Array.isArray(ui?.items)) {
            const { annotatePng } = await import('../imagediff.mjs');
            const annOut = r.shot.replace(/\.png$/i, '.annotated.png');
            const ann = annotatePng(r.shot, ui.items, annOut, { onlyInteractive: !!a.onlyInteractive, screen: ui.screen, maxLabels: 30 });
            r.rawShot = r.rawShot || r.shot;
            r.annotated = ann.file;
            r.annotationLegend = ann.legend;
          }
        }
        const cleanShot = r.rawShot || r.shot;
        const primaryShot = r.annotated || r.shot;
        out.shots.push(primaryShot);
        if (Array.isArray(r.files) && r.files.length > 1) {
          for (const f of r.files.slice(1)) if (f.file) out.shots.push(f.file);
        }
        let text = `${primaryShot} (${r.w}x${r.h}, ${r.mode || 'screen'})`;
        if (r.annotationWarning) text += `\n  ⚠ ${r.annotationWarning}`;
        if (r.annotated && Array.isArray(r.annotationLegend) && r.annotationLegend.length) {
          text += '\n' + r.annotationLegend.map((it) => `  #${it.id} [${it.role}]${it.text ? ` "${it.text}"` : ''} ${it.path}${it.covered ? ` (COVERED by ${it.covered})` : ''}`).join('\n');
        }
        if (needsPng && cleanShot && !/\.png$/i.test(cleanShot)) {
          return { ok: false, error: 'ref/golden comparison requires a .png output file', text, shot: primaryShot };
        }
        if (a.ref !== undefined) {
          const { compareRefPng, diffSummary } = await import('../imagediff.mjs');
          // Ảnh đối chiếu thiết kế ngoài (ref): luôn so trên ảnh sạch gốc (không vẽ khung SoM)
          const refFile = typeof a.ref === 'string' && a.ref.trim() ? resolveInputPath(a.ref) : '';
          const diffOut = cleanShot.replace(/\.png$/i, '.diff.png');
          const overlayOut = a.overlay === false ? undefined : cleanShot.replace(/\.png$/i, '.overlay.png');
          const d = compareRefPng(cleanShot, refFile, {
            region: a.region, fit: a.fit || 'stretch',
            tolerance: a.tolerance ?? 8, threshold: a.threshold ?? 0.002,
            diffOut, overlayOut,
          });
          if (!d.same) {
            if (d.diff) out.shots.push(d.diff);
            if (d.overlay) out.shots.push(d.overlay);
          }
          const sum = diffSummary(d);
          return {
            ok: !!d.ok,
            text: `${text}\ncompared with ${refFile || a.ref}: ${sum}`,
            error: d.ok ? undefined : (d.error ? d.error : 'differs from the reference image: ' + sum),
            shot: primaryShot, diff: d.diff, overlay: d.overlay, ratio: d.ratio, largestRegion: d.largestRegion, warnings: d.warnings,
          };
        }
        if (!a.golden) return { ok: true, text, shot: primaryShot };
        // so với ảnh mẫu golden: luôn dùng ảnh sạch gốc (không vẽ khung SoM)
        const golden = norm(a.golden);
        if (a.update || !fs.existsSync(golden)) {
          fs.mkdirSync(path.dirname(golden), { recursive: true });
          fs.copyFileSync(cleanShot, golden);
          return { ok: true, text: `${text}\nsaved as the reference image: ${golden}`, shot: primaryShot };
        }
        const { comparePng, diffSummary } = await import('../imagediff.mjs');
        const d = comparePng(cleanShot, golden, { tolerance: a.tolerance ?? 8, threshold: a.threshold ?? 0.002, diffOut: cleanShot.replace(/\.png$/i, '.diff.png') });
        if (d.diff) out.shots.push(d.diff);
        return { ok: d.ok, text: `${text}\ncompared with ${golden}: ${diffSummary(d)}`, error: d.ok ? undefined : 'differs from the reference image: ' + diffSummary(d), shot: primaryShot };
      }
      case 'logs': {
        const types = typeof arg === 'string' ? arg : obj.types || 'error,warning,log';
        const r = await call(project, 'logs', { body: { since, types, filter: obj.filter, limit: obj.limit || 30, stack: !!obj.stack }, timeoutMs: 30000 });
        if (r.ok === false) return { ok: false, error: r.error };
        return {
          ok: true,
          text: r.entries.length
            ? r.entries.map((e) => `${e.type}: ${short(e.message, 300)}`).join('\n')
            : `(${emptyLogsNote(r, { types, since, filter: obj.filter })})`,
        };
      }
      case 'gamesize': {
        const [w, h] = Array.isArray(arg) ? arg : typeof arg === 'string' ? arg.split(/x/i).map(Number) : [obj.w, obj.h];
        const r = await runCmd(project, 'gamesize', { w, h });
        return { ok: r.ok !== false, text: r.text, error: r.error };
      }
      case 'tap': case 'drag': case 'swipe': case 'scroll': case 'pointer': case 'pinch': case 'type': case 'inputaction': case 'gamepad': {
        // {tap: "Canvas/Btn"} · {tap: [x, y]} · {drag: {from, to, frames?}} · {swipe: {from, delta}} · {pinch: {at, fromDistance, toDistance}} · {type: {at, text, submit?}} · {inputaction: "Player/Jump"} · {gamepad: {button, leftStick}}
        const args = action === 'inputaction'
          ? (typeof arg === 'string' ? { ...obj, name: arg } : obj)
          : action === 'gamepad'
            ? (typeof arg === 'string' ? { ...obj, button: arg } : obj)
            : action === 'type'
              ? (typeof arg === 'string' ? { ...obj, text: arg } : obj)
              : (typeof arg === 'string' || Array.isArray(arg) ? { ...obj, at: arg } : obj);
        const r = await input(project, { ...args, action: action === 'pointer' ? obj.action : action });
        return { ok: r.ok !== false, text: inputSummary(r).join('\n'), error: r.ok === false ? r.error : undefined };
      }
      case 'hit': {
        const args = typeof arg === 'string' || Array.isArray(arg) ? { ...obj, at: arg } : obj;
        const r = await hitTest(project, args);
        return { ok: r.ok !== false, text: hitSummary(r).join('\n'), error: r.ok === false ? r.error : undefined };
      }
      case 'key': case 'safearea': {
        // {key: "Space"} · {key: {key, mode?: press|down|up, frames?}} · {safearea: [x, y, w, h] | null}: code đọc thẳng UnityEngine.Input / Screen.safeArea
        const args = action === 'key' ? (typeof arg === 'string' ? { ...obj, key: arg } : obj) : { ...obj, rect: arg ?? null };
        const r = await input(project, { ...args, action });
        return { ok: r.ok !== false, text: inputSummary(r).join('\n'), error: r.ok === false ? r.error : undefined };
      }
      case 'time': {
        // fixed trong scenario: mặc định giữ game đứng yên giữa các bước (quan sát rơi đúng khung hình được hỏi); hold: false để chạy tự do
        const r = await timeControl(project, obj.fixed > 0 && obj.hold === undefined ? { ...obj, hold: true } : obj);
        return { ok: r.ok !== false, text: r.ok === false ? '' : timeSummary(r).join('\n'), error: r.error };
      }
      case 'edit': {
        const body = Array.isArray(arg) ? { ...obj, ops: arg } : obj;
        const r = await editWithAutoCompile(project, body);
        return { ok: r.ok !== false, text: r.ok !== false ? editSummary(r).join('\n') : editSummary(r).slice(1).join('\n'), error: r.ok === false ? r.error : undefined };
      }
      case 'check': {
        const body = typeof arg === 'string'
          ? { ...obj, ...(arg === 'all' ? { all: true } : /\.prefab$/i.test(arg) ? { prefab: arg } : /\.unity$/i.test(arg) ? { scene: arg } : { asset: arg }) }
          : obj;
        const r = await checkRefs(project, body);
        if (r.ok === false) return { ok: false, error: r.error };
        const failBroken = body.failOnBroken !== false && (r.brokenCount || 0) > 0;
        const failUnassigned = !!body.strict && (r.unassignedCount || 0) > 0;
        const pass = !failBroken && !failUnassigned;
        return {
          ok: pass,
          text: checkSummary(r).join('\n'),
          error: pass ? undefined : `${r.brokenCount || 0} broken, ${r.unassignedCount || 0} unassigned wiring issue(s)`,
        };
      }
      case 'tree': case 'get': case 'set': {
        const body = typeof arg === 'string' ? { ...obj, ...(action === 'tree' ? { root: arg } : { path: arg }) } : obj;
        const r = await call(project, action, { body, timeoutMs: 610000 });
        if (r.ok === false) return { ok: false, text: action === 'set' ? setSummary(r).slice(1).join('\n') : undefined, error: r.error };
        return { ok: true, text: short(typeof r.text === 'string' ? r.text : action === 'set' ? setSummary(r).join('\n') : JSON.stringify(r), 3000) };
      }
      case 'menu': {
        const r = await runCmd(project, 'menu', { item: typeof arg === 'string' ? arg : obj.item });
        return { ok: r.ok !== false, text: 'menu ' + (typeof arg === 'string' ? arg : obj.item), error: r.ok === false ? 'could not run this menu item' : undefined };
      }
      case 'test': {
        const r = await runTests(project, { mode: obj.mode || 'edit', filter: obj.filter, category: obj.category, assembly: obj.assembly, autoCompile: false });
        return { ok: r.ok !== false && !r.failed && !r.message, text: testSummary(r).join('\n'), ...(!r.ok || r.failed || r.message ? { error: r.error || r.message || `${r.failed} test(s) failed` } : {}) };
      }
      case 'reload': {
        // {reload: "spine"} | {reload: {spine?: true, paths?: [...]}} | "reload": tài nguyên đổi trên đĩa + (spine) dựng lại skeleton đang chạy
        const o = typeof arg === 'string' ? { ...obj, spine: arg === 'spine' } : obj;
        const r = await reloadAssets(project, { spine: !!o.spine, paths: o.paths || [] });
        return { ok: r.ok !== false, text: reloadSummary(r).join('\n'), error: r.ok === false ? r.error : undefined };
      }
      case 'cmd': {
        const { name, ...rest } = typeof arg === 'string' ? { ...obj, name: arg } : obj;
        const r = await runCmd(project, name, rest);
        if (r.shot) out.shots.push(r.shot);
        return { ok: r.ok !== false, text: short(typeof r.text === 'string' ? r.text : JSON.stringify(r), 2000), error: r.error };
      }
    }
    return { ok: false, error: 'unknown action: ' + action };
  };

  for (let idx = startIdx; !preCompileAborted && idx < steps.length && (out.ok || !stopOnError); idx++) {
    if (isClientDisconnected()) {
      out.ok = false;
      out.aborted = true;
      break;
    }
    const peekAct = actionAt(idx);
    if (pendingEditCompile && peekAct !== 'write' && peekAct !== 'replace' && peekAct !== 'compile') {
      updateSharedTurnDetail(dataDir, project, `step ${idx + 1}/${steps.length}: compile (auto)`);
      const okCompile = await flushEditCompile();
      if (!okCompile && stopOnError) break;
    }
    const t = Date.now();
    let st;
    try {
      const { action, arg, opt } = parseStep(steps[idx]);
      updateSharedTurnDetail(dataDir, project, `step ${idx + 1}/${steps.length}: ${action}`);
      emitProgress(idx + 1, steps.length, `scenario step ${idx + 1}/${steps.length}: ${action}`);
      st = { i: idx + 1, step: idx + 1, action, ...(await run(action, arg, opt, idx + 1)) };
    } catch (e) {
      st = { i: idx + 1, step: idx + 1, action: typeof steps[idx] === 'string' ? steps[idx] : Object.keys(steps[idx] || {})[0] || '?', ok: false, error: e.message };
    }
    st.ms = Date.now() - t;
    out.steps.push(st);
    if (isClientDisconnected()) {
      out.ok = false;
      out.aborted = true;
      break;
    }
    if (!st.ok) {
      out.ok = false;
      out.failedStep ??= st.step;
      if (stopOnError) break;
    }
  }
  if ((out.ok || !stopOnError) && !out.aborted && pendingEditCompile) await flushEditCompile();

  let nextAutoIdx = steps.length + 1;
  const needAfterStatus = !!(sInit?.isPlaying || played || hadSkippedPlay || hasKeptPlay(project, sInit));
  const sAfter = needAfterStatus ? await status(project, 5000) : sInit;
  // Scenario có play mà không có bước shot nào: tự chụp 1 ảnh khung hình cuối (cỡ Game view hiện tại) trước khi thoát Play
  if (out.ok && !out.aborted && autoShot !== false && !hasExplicitShot && out.shots.length === 0 && (played || hadSkippedPlay) && sAfter?.isPlaying) {
    const ts = Date.now();
    const rs = await runCmd(project, 'playshot', {}).catch((e) => ({ ok: false, error: e.message }));
    if (rs.ok !== false && rs.shot) {
      out.shots.push(rs.shot);
      out.autoShot = rs.shot;
      out.steps.push({
        i: nextAutoIdx++, auto: true, action: 'shot (auto)', ok: true,
        text: `${rs.shot} (${rs.w}x${rs.h}, ${rs.mode || 'screen'})`,
        shot: rs.shot, ms: Date.now() - ts,
      });
    }
  }

  let pendingLeaseTtlMs = 0;
  if (!out.ok) {
    // Gói chẩn đoán tự động khi bước lỗi lúc Play: chụp ảnh khung hình lỗi nếu bước hỏng chưa chụp ảnh
    if (!out.aborted && sAfter?.isPlaying && autoShot !== false) {
      const failStep = out.steps.find((x) => !x.ok);
      if (failStep && !failStep.shot) {
        const tf = Date.now();
        const rf = await runCmd(project, 'playshot', {}).catch(() => null);
        if (rf?.ok !== false && rf?.shot) {
          out.shots.push(rf.shot);
          out.failShot = { shot: rf.shot, w: rf.w, h: rf.h, ms: Date.now() - tf };
        }
      }
      // Auto-attach FlightRecorder ring buffer timeline when a Play scenario fails
      const fr = await call(project, 'recorder', { body: { frames: 30, crash: true }, timeoutMs: 5000 }).catch(() => null);
      if (fr?.ok && fr.text) out.flightRecorder = { text: fr.text, hasCrashSnapshot: !!fr.hasCrashSnapshot, crashReason: fr.crashReason || null };
    }
    // Bước hỏng trong lúc Play: mặc định giữ Play mở có thời hạn để sửa code (vá nóng) rồi chạy tiếp từ bước hỏng (--from N); --no-keep / keepOnFail: false / client ngắt kết nối thì thoát ngay
    if (sAfter?.isPlaying) {
      if (!shouldKeepOnFail || out.aborted) {
        const t = Date.now();
        const r = await runCmd(project, 'stop').catch((e) => ({ ok: false, error: e.message }));
        out.steps.push({ i: nextAutoIdx++, auto: true, action: 'stop (auto)', ok: r.ok !== false, text: r.text, error: r.error, ms: Date.now() - t });
        clearKeptPlay(project);
        await setKeptPlayLease(project, 0);
      } else {
        pendingLeaseTtlMs = Math.max(200, Math.round(resolvedKeepMinutes * 60000));
        const stepN = out.failedStep || 1;
        markKeptPlay(project, sAfter, pendingLeaseTtlMs, { failedStep: stepN });
        out.playKept = true;
        out.keepMinutes = resolvedKeepMinutes;
        out.keepTimeoutMs = pendingLeaseTtlMs;
        out.resumeCmd = resumeCmd ? `${resumeCmd} --from ${stepN}` : `node tools/unitylab.mjs scenario <steps.json> --from ${stepN}`;
      }
    }
  } else if (!keepPlaying && (played || hadSkippedPlay || hasKeptPlay(project, sAfter))) {
    if (sAfter?.isPlaying) {
      const t = Date.now();
      const r = await runCmd(project, 'stop').catch((e) => ({ ok: false, error: e.message }));
      out.steps.push({ i: nextAutoIdx++, auto: true, action: 'stop (auto)', ok: r.ok !== false, text: r.text, error: r.error, ms: Date.now() - t });
    }
    clearKeptPlay(project);
  } else if (keepPlaying && hasKeptPlay(project, sAfter)) {
    clearKeptPlay(project);
    await setKeptPlayLease(project, 0);
  }

  out.logsTypes = logs && logs !== 'none' ? logs : 'none';
  if (!out.aborted && logs && logs !== 'none') {
    let skippedFinalLogs = false;
    if (canDeferErrorLogsMark) {
      const sEnd = await status(project, 3000).catch((e) => { debugSwallow('scenario.sEnd', e); return null; });
      if (sEnd?.codeVersion && sEnd.processId === sInit.processId && sEnd.domain === sInit.domain && sEnd.logErrors === 0 && sEnd.logEventSeq === sInit.logEventSeq) {
        out.logs = [];
        out.logsTotal = sEnd.logCount ?? 0;
        out.logsRead = true;
        skippedFinalLogs = true;
      }
    }
    if (!skippedFinalLogs) {
      try {
        const r = await call(project, 'logs', { body: { since, types: logs, limit: 30, stack: !out.ok }, timeoutMs: 30000 });
        if (r && r.ok !== false && Array.isArray(r.entries)) {
          out.logs = r.entries;
          out.logsTotal = r.total ?? 0;
          out.logsRead = true;
        } else {
          out.logs = [];
          out.logsRead = false;
          out.logsError = r?.error || 'bridge returned an invalid logs response';
        }
      } catch (e) {
        out.logs = [];
        out.logsRead = false;
        out.logsError = e.message;
      }
    }
  } else {
    out.logsRead = 'skipped';
  }
  if (pendingLeaseTtlMs > 0) {
    out.keepLeaseArmed = await setKeptPlayLease(project, pendingLeaseTtlMs);
  }
  if (keepRun) {
    const kr = await call(project, 'keeprunning', { body: { on: false }, timeoutMs: 5000, retry: false }).catch(() => null);
    if (kr?.restored > 0) {
      out.keptRunning = kr.restored;
      (out.notes ||= []).push(`the game set Time.timeScale = 0 ${plural(kr.restored, 'time')} when the Unity Editor lost focus (OnApplicationFocus(false)); UnityLab set it back so the steps kept running (keepRunning: false / --no-keep-running to let the game pause)`);
    }
  }
  out.ms = Date.now() - t0;
  return out;
}
