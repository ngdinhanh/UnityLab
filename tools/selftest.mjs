// selftest.mjs — bộ kiểm thử tự động toàn diện của UnityLab (chỉ dùng nội bộ trong repo, không đóng vào gói phát hành).
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { ROOT, INSTALLS, sleep, readJson, norm, isUnityProject, call, status, peekUnity, runCmd, reloadAssets, shotPath, takeShot, clearKeptPlay, withEditorTurn, waitStatus, resolveProject, compile, compileSummary, stallThresholds, unityUp, unityDown, evaluate, runTests, testSummary, scenario, scenarioSummary, emptyLogsNote, editSummary, setSummary, checkRefs, checkSummary, input, inputSummary, timeControl, timeSummary, hotDaemon, hotWarm, flushHotSnapshots, unityPids, dataDir, demangle, readableStack, autoApply, stopAutoApply, uiSnapshot, uiSummary, profile, profileSummary, watchValues, watchSummary, traceMethod, traceSummary, hotCtx, hotPost, sharedQueueStatus, sharedRelease, unityRunning, workingProject, installDir, lastResolvedProject, lockedCopyOnly, codeIntel, spatialAudit, verifySuite, flightRecorder } from './client.mjs';
import { readSharedLease, readSharedQueue, activeCompileErrors, classifyCompileErrors } from './shared.mjs';
import { logUsage, usageFile, usageReport, usageSummary } from './usage.mjs';
import { reqStore, reqCtx, installConsoleRouter, rawConsoleError, setExitCode, getExitCode, writeOut, resolveFromCwd } from './reqctx.mjs';
import { spawnCliServerInBackground, queryCliServer, stopCliServers, runCliServer } from './cliserve.mjs';
import { stopRefWatchers, inspectRefWatcher, isRefWatchersEnabled } from './refcheck.mjs';
import {
  sessionFor, withSession, currentSession, labOf, saveLab, labEntryOfLab, gitInfo as repoInfo, git, labReport, listProcesses, listOrphanManagedImportWorkers,
  labConfig, setLabConfig, canAutoOpenSpare, checkEditorLimit, holdLab, letGoLab, restoreLab, labSessions,
  readOpenSpares, writeOpenSpares, stopProjectImportWorkers, removeManagedDirSync, queryUnityProcesses,
} from './lab.mjs';
import { pidAlive as isPidAliveNow, findOrphanWorkersUnderRoots, extractProjectPath, normalizeWinPath } from './orphan-workers.mjs';
import { debugSwallow } from './debug-log.mjs';

// Thử toàn bộ lệnh cho AI trên project thử (kênh dev): chép bản đang sửa, mở Unity chạy ẩn nếu cần, tạo file / scene thử trong
// Assets/__BridgeSelfTest, chạy từng bước, in bảng kết quả, dọn sạch. Không chạy trên game thật (tạo scene mới, sửa code).
export async function runSelftest(args, cliHelpers) {
  const { PKG_SRC, STATE_DIR, writeJson, isLink, unityVersion, sourceFor, syncCopy, gitHide, deploy, HELP, commands, runCli } = cliHelpers;
  if (args['legacy-bridge']) return cmdSelftestLegacy(args, cliHelpers);
  const [
    { refs, refsSummary },
    { workerUp, workerRemove },
    { diffTest, diffSummary, bad: diffBad },
    { newProject, prepareSpare, sparesRoot },
    { initTests, initTestsSummary },
    { readPng, writePng, compareRefPng },
    { runOrphanWorkerUnitTests },
  ] = await Promise.all([
    import('./refs.mjs'),
    import('./worker.mjs'),
    import('./difftest.mjs'),
    import('./newproject.mjs'),
    import('./testinit.mjs'),
    import('./imagediff.mjs'),
    import('./tests/test-orphan-workers.mjs'),
  ]);
  const installs = readJson(INSTALLS, {});
  const project = args.game ? norm(args.game) : Object.keys(installs).find((p) => installs[p].channel === 'dev');
  if (!project) throw new Error('need --game <test project> (or a project installed on the --dev channel)');
  if (installs[project]?.channel !== 'dev' && !args.force) throw new Error(`${project} is not a test project (dev channel): selftest creates scenes and edits code in it (--force if you are sure)`);
  const dir = path.join(project, 'Assets', '__BridgeSelfTest');
  const target = path.join(dir, 'SelfTestTarget.cs');
  const only = typeof args.only === 'string' ? new RegExp(args.only, 'i') : null;
  const results = [];
  const step = async (name, fn) => {
    if (only && !/^(copy working version|up:|compile: pick up new files|eval: create test scene|set \+ get|cleanup:|down:)/.test(name) && !only.test(name)) return;
    // không có Editor thì các bước sau chỉ chờ hết giờ: bỏ qua, trừ bước dọn
    if (results.some((r) => !r.ok && r.name.startsWith("up")) && !name.startsWith("cleanup")) { results.push({ name, ok: false, ms: 0, detail: "skipped (up failed)" }); console.log(`  - ${name} · skipped (up failed)`); return; }
    const t0 = Date.now();
    try {
      const detail = await fn();
      results.push({ name, ok: true, ms: Date.now() - t0, detail: detail ?? '' });
      console.log(`  ✔ ${name} · ${Date.now() - t0} ms${detail ? ' · ' + detail : ''}`);
    } catch (e) {
      results.push({ name, ok: false, ms: Date.now() - t0, detail: e.message });
      console.log(`  ✘ ${name} · ${e.message.split('\n')[0]}`);
    }
  };
  const expect = (cond, msg) => { if (!cond) throw new Error(msg); };
  const ev = async (code) => {
    const r = await evaluate(project, code);
    if (!r.ok) throw new Error('eval failed: ' + (r.error || '') + ' ' + (r.errors || []).join(' | '));
    return r.result;
  };
  const edit = (from, to) => {
    const t = fs.readFileSync(target, 'utf8');
    if (!t.includes(from)) throw new Error('edit spot not found: ' + from);
    fs.writeFileSync(target, t.replace(from, to));
  };
  const source = `// Bridge selftest code (deleted after the test).
namespace BridgeSelfTest
{
    public static class Registry { public static int Register(SelfTestTarget t) { return t == null ? -1 : 1; } }

    public class SelfTestBase : UnityEngine.MonoBehaviour
    {
        public virtual int Bonus() => 100;
        protected virtual int Prot(ref int x) { x += 1; return 7; }
    }

    public class SelfTestTarget : SelfTestBase
    {
        public override int Bonus() => 1;
        protected override int Prot(ref int x) { return 0; }
        public int CallProt() { int x = 5; return Prot(ref x); }
        private int secret = 41;
        public int frames;
        void Update() { frames++; }
        public int Value() => secret + 1;
        public string Lambda() { var xs = new[] { 1, 2 }; return string.Join(",", System.Linq.Enumerable.Select(xs, x => x + secret)); }
        public int Reg() { return Registry.Register(this); }
        public int clicks;
        public void Click() { clicks++; }
        public void Add(int n) { clicks += n; }
    }
}
`;
  const find = 'Object.FindObjectOfType<BridgeSelfTest.SelfTestTarget>()';
  const ctorFile = path.join(dir, 'SelfTestCtor.cs');
  const ctorSource = (k) => `// Selftest code (deleted after the test).
using System.Collections.Generic;
namespace BridgeSelfTest
{
    public class CtorBase { public int baseVal; public string tag = "base-init"; public CtorBase(int x) { baseVal = x * 10; } }
    public class CtorChild : CtorBase
    {
        readonly List<int> items = new List<int> { 1, 2 };
        public readonly int ro;
        public int plain = 7;
        public string Name { get; }
        public int Auto { get; set; } = 3;
        public CtorChild(int a) : base(a + 1) { ro = a * ${k}; Name = "child" + a + "-${k}"; items.Add(${k}); plain += ${k}; }
        public CtorChild() : this(${k}) { plain = plain * 2; }
        public string Dump() => string.Join(",", items) + "|" + ro + "|" + Name + "|" + Auto + "|" + plain + "|" + baseVal + "|" + tag;
    }
    public class CtorSimple { public int v; public CtorSimple(int x) => v = x + ${k}; }
}
`;
  const ctorCheck = 'new BridgeSelfTest.CtorChild(2).Dump() + " ## " + new BridgeSelfTest.CtorChild().Dump() + " ## " + new BridgeSelfTest.CtorSimple(1).v';
  // giá trị sau biên dịch đủ của cùng code (đã đo): bản vá phải cho đúng y như vậy
  const ctorWant = {
    1: '1,2,1|2|child2-1|3|8|30|base-init ## 1,2,1|1|child1-1|3|16|20|base-init ## 2',
    2: '1,2,2|4|child2-2|3|9|30|base-init ## 1,2,2|4|child2-2|3|18|30|base-init ## 3',
  };
  const stopPlay = async () => {
    let s = await status(project, 5000);
    if (!s && unityRunning(project)) {
      for (let i = 0; i < 20 && !s; i++) { await sleep(300); s = await status(project, 2000); }
    }
    if (!s?.isPlaying && !s?.willChangePlaymode) return;
    if (s?.isPaused || (s?.captureDeltaTime > 0)) await timeControl(project, { fixed: 0, pause: false }).catch(() => {});
    await call(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 30000 }).catch(() => {});
    for (let i = 1; i <= 120; i++) {
      s = await status(project, 2000);
      if (s && s.isPlaying === false && !s.willChangePlaymode) break;
      if (i % 10 === 0 && s?.isPlaying) await call(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 15000 }).catch(() => {});
      await sleep(500);
    }
    for (let i = 0; i < 120; i++) {
      s = await status(project, 2000);
      if (s && !s.isCompiling && !s.isUpdating && !s.willChangePlaymode) break;
      await sleep(250);
    }
  };
  const scene = 'Assets/__BridgeSelfTest/SelfTest.unity';
  let startedHere = false;
  // Play nhanh tạm ghi đè Enter Play Mode Options: file của game phải còn y nguyên sau cả lượt (Unity lỡ lưu giá trị tạm thì FastPlay sửa lại)
  const playModeLines = () => { try { return (fs.readFileSync(path.join(project, 'ProjectSettings', 'EditorSettings.asset'), 'utf8').match(/^\s*m_EnterPlayModeOptions(Enabled)?:.*$/gm) || []).map((x) => x.trim()).join(' · '); } catch (e) { debugSwallow('selftest.playModeLines', e); return ''; } };
  const playModeAtStart = playModeLines();
  console.log(`selftest on ${project}`);

  try {
  await step('copy working version (dev channel)', async () => {
    if (installs[project]?.channel === 'dev') { syncCopy(project, PKG_SRC); return 'copied unity-package'; }
    return 'skipped (not dev channel)';
  });
  await step('up: headless Unity ready', async () => {
    // phiên Unity chạy ẩn mới mỗi lần (trừ --reuse): lần chạy trước có thể để lại GameView (gamesize), kiểu mới đã nạp, bản vá..., làm
    // kết quả các bước phụ thuộc lịch sử của phiên (bước input tính toạ độ theo canvas 640x480)
    const s0 = await status(project, 3000);
    if (s0?.batchMode && !args.reuse) { const d = await unityDown(project); console.log('    ' + d.note + ' (fresh session; --reuse to keep it)'); }
    const r = await unityUp(project, { log: (m) => console.log('    ' + m) });
    startedHere = r.started;
    expect(r.status.batchMode || args.force, 'an Editor with UI has this project open: selftest only runs on headless Unity (--force if you are sure)');
    return `bridge ${r.status.codeVersion}`;
  });
  // lệnh test cần gói com.unity.test-framework trong project thử
  const lock = path.join(project, 'Packages', 'packages-lock.json');
  const hasTests = fs.existsSync(lock) && fs.readFileSync(lock, 'utf8').includes('"com.unity.test-framework"');
  const writeTests = () => {
    const t = path.join(dir, 'Tests');
    fs.mkdirSync(t, { recursive: true });
    const asmdef = (name, editor) => JSON.stringify({
      name, references: ['UnityEngine.TestRunner', 'UnityEditor.TestRunner'], includePlatforms: editor ? ['Editor'] : [], overrideReferences: true,
      precompiledReferences: ['nunit.framework.dll'], autoReferenced: false, defineConstraints: ['UNITY_INCLUDE_TESTS'],
    }, null, 2);
    fs.mkdirSync(path.join(t, 'Edit'), { recursive: true });
    fs.mkdirSync(path.join(t, 'Play'), { recursive: true });
    fs.writeFileSync(path.join(t, 'Edit', 'BridgeSelfTest.EditTests.asmdef'), asmdef('BridgeSelfTest.EditTests', true));
    fs.writeFileSync(path.join(t, 'Edit', 'SelfTestEdit.cs'), `using NUnit.Framework;
namespace BridgeSelfTest.Tests
{
    public class SelfTestEdit
    {
        [Test] public void Passes() { Assert.AreEqual(2, 1 + 1); }
        [Test] public void Fails() { UnityEngine.Debug.Log("log inside test"); Assert.AreEqual(3, 1 + 1, "intentionally wrong"); }
    }
}
`);
    fs.writeFileSync(path.join(t, 'Play', 'BridgeSelfTest.PlayTests.asmdef'), asmdef('BridgeSelfTest.PlayTests', false));
    fs.writeFileSync(path.join(t, 'Play', 'SelfTestPlay.cs'), `using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
namespace BridgeSelfTest.Tests
{
    public class SelfTestPlay
    {
        [UnityTest] public IEnumerator FramesAdvance() { int f = Time.frameCount; yield return null; yield return null; Assert.Greater(Time.frameCount, f); Assert.IsTrue(Application.isPlaying); }
    }
}
`);
  };
  await step('compile: pick up new files (full compile)', async () => {
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(target, source);
    // kéo thả thử cho bước input (MonoBehaviour phải ở file trùng tên lớp)
    fs.writeFileSync(path.join(dir, 'SelfTestDrag.cs'), `// Selftest code (deleted after the test).
using UnityEngine;
using UnityEngine.EventSystems;
namespace BridgeSelfTest
{
    public class SelfTestDrag : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler, IScrollHandler
    {
        public int begins, drags, ends, scrolls;
        public void OnBeginDrag(PointerEventData e) => begins++;
        public void OnDrag(PointerEventData e) { drags++; transform.position = e.position; }
        public void OnEndDrag(PointerEventData e) => ends++;
        public void OnScroll(PointerEventData e) => scrolls++;
    }
}
`);
    // ScriptableObject thử cho bước asset (lớp phải ở file cùng tên để asset lưu được m_Script)
    fs.writeFileSync(path.join(dir, 'SelfTestData.cs'), `// Selftest code (deleted after the test).
using UnityEngine;
namespace BridgeSelfTest
{
    public class SelfTestData : ScriptableObject { public int coins = 5; public string title = "a"; public Color tint = Color.white; }
}
`);
    // Vật chuyển động đều mỗi khung hình cho bước watch và trace
    fs.writeFileSync(path.join(dir, 'SelfTestMotion.cs'), `// Selftest code (deleted after the test).
using UnityEngine;
namespace BridgeSelfTest
{
    public class SelfTestMotion : MonoBehaviour
    {
        public float speed = 60f;
        public int stepCount;
        void Update()
        {
            float dx = Advance(++stepCount, Time.deltaTime);
            transform.position += new Vector3(dx, 0f, 0f);
        }
        public float Advance(int step, float dt)
        {
            if (step <= 0 || dt <= 0f) return 0f;
            float delta = speed * dt;
            return delta;
        }
    }
}
`);
    // static của game cho bước Play nhanh: A không có static constructor, B có (thuần), C có (không thuần: gọi Debug.Log)
    fs.writeFileSync(path.join(dir, 'SelfTestStatics.cs'), `// Selftest code (deleted after the test).
using System.Collections.Generic;
using UnityEngine;
namespace BridgeSelfTest
{
    public static class SelfTestStaticsA
    {
        public static int Count;
        public static object Instance;
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void OnPlay() { Count++; Instance = new object(); SelfTestStaticsB.Items.Add(Count); SelfTestStaticsB.Calls++; SelfTestStaticsC.N++; }
    }
    public static class SelfTestStaticsB
    {
        public static int Calls = 5;
        public static readonly List<int> Items = new List<int> { 0 };
    }
    public static class SelfTestStaticsC
    {
        public static int N = Init();
        static int Init() { Debug.Log("SelfTestStaticsC init"); return 1; }
    }
}
`);
    fs.writeFileSync(ctorFile, ctorSource(1));
    if (hasTests) writeTests();
    // biên dịch thật (không kiểu mới qua bản vá): các bước sau gắn MonoBehaviour vào scene và lưu
    const r = await compile(project, { hot: false, wait: true });
    expect(r.ok && (r.compiled || r.reloaded), 'did not compile: ' + compileSummary(r).join(' '));
    return `${r.ms} ms${r.snapshotError ? ' · first baseline snapshot failed: ' + r.snapshotError : ''}`;
  });
  await step('eval: expression', async () => { expect((await ev('1 + 2')) === '3', 'did not return 3'); });
  await step('pause: Pause AI commands switch (423, no retry, HotOnSave yields Auto Refresh, status + bridge.json)', async () => {
    const s0 = await status(project, 3000);
    expect(s0 && s0.paused === false, 'expected paused: false initially, got: ' + JSON.stringify(s0?.paused));
    try {
      const heldBefore = await ev('UnityEditor.SessionState.SetBool("UnityLab.HotOnSave.AllowBatch", true); UnityLab.HotOnSave.Set(true); return UnityLab.HotOnSave.AutoRefreshHeld;');
      expect(heldBefore === 'True', 'HotOnSave should hold AutoRefresh before pause, got: ' + heldBefore);

      const pOn = await call(project, '__test_pause', { body: { paused: true }, timeoutMs: 5000 });
      expect(pOn?.ok && pOn?.paused === true, '__test_pause(true) failed: ' + JSON.stringify(pOn));
      const s1 = await status(project, 3000);
      expect(s1?.paused === true, 'status must report paused: true when paused');
      expect(s1?.autoRefreshHeld === false, 'HotOnSave must release DisallowAutoRefresh while paused so manual saves compile: ' + JSON.stringify(s1));
      const bj1 = readJson(path.join(dataDir(project), 'bridge.json'), {});
      expect(bj1.paused === true, 'bridge.json must record paused: true so HotPatch AutoPush stops');

      const tEval = Date.now();
      const evRes = await evaluate(project, '1 + 1');
      const evalElapsed = Date.now() - tEval;
      expect(evRes.ok === false, 'evaluate must fail while paused');
      expect(evalElapsed < 2500, `evaluate took ${evalElapsed} ms (client must not retry when paused)`);
      const evErrText = [evRes.error || '', ...(evRes.errors || [])].join(' ');
      expect(/paused UnityLab commands in this Editor; do not retry, ask the user/i.test(evErrText), 'unexpected paused eval message: ' + evErrText);

      const tComp = Date.now();
      const compRes = await compile(project);
      const compElapsed = Date.now() - tComp;
      expect(compRes.ok === false && compRes.paused === true, 'compile must return ok:false, paused:true: ' + JSON.stringify(compRes));
      expect(compElapsed < 2500, `compile took ${compElapsed} ms (client must not retry when paused)`);
      expect(/paused UnityLab commands in this Editor; do not retry, ask the user/i.test((compRes.errors || []).join(' ')), 'unexpected paused compile message: ' + JSON.stringify(compRes));

      const treeRes = await call(project, 'tree', { body: {}, timeoutMs: 5000 }).catch((e) => ({ ok: false, code: e.code, paused: e.paused, error: e.message }));
      expect(treeRes.ok === false && treeRes.code === 'paused', 'tree must fail with code=paused: ' + JSON.stringify(treeRes));

      let cliOut = '';
      await reqStore.run({
        cwd: project, env: process.env, pid: process.pid, ppid: process.ppid, session: null,
        exitCode: 0, capturedOut: [], resolvedProject: null, disconnected: false, onDisconnect: new Set(),
        writeStdout: (s) => { cliOut += s; }, writeStderr: (s) => { cliOut += s; },
      }, () => runCli(['status', '--game', project]));
      expect(/PAUSED/i.test(cliOut), 'CLI status must show PAUSED: ' + cliOut);

      const pOff = await call(project, '__test_pause', { body: { paused: false }, timeoutMs: 5000 });
      expect(pOff?.ok && pOff?.paused === false, '__test_pause(false) failed: ' + JSON.stringify(pOff));
      const s2 = await status(project, 3000);
      expect(s2?.paused === false, 'status must report paused: false after resume');
      expect(s2?.autoRefreshHeld === true, 'HotOnSave must re-acquire DisallowAutoRefresh after resume: ' + JSON.stringify(s2));
      expect((await ev('2 + 2')) === '4', 'eval after resume failed');

      await ev('UnityLab.HotOnSave.Set(false); UnityEditor.SessionState.SetBool("UnityLab.HotOnSave.AllowBatch", false); return 1;');
      await sleep(500);
      expect(!fs.existsSync(path.join(dataDir(project), 'watch.json')), 'HotOnSave.Set(false) left watch.json behind');
      return `eval blocked in ${evalElapsed} ms, compile blocked in ${compElapsed} ms, AutoRefresh released & re-acquired`;
    } finally {
      await call(project, '__test_pause', { body: { paused: false }, timeoutMs: 5000 }).catch(() => {});
      await ev('UnityLab.HotOnSave.Set(false); UnityEditor.SessionState.SetBool("UnityLab.HotOnSave.AllowBatch", false); return 1;').catch(() => {});
      try { fs.rmSync(path.join(dataDir(project), 'watch.json'), { force: true }); } catch {}
    }
  });
  if (protEnv) {
    await step('protected: signed license verified in Unity & obfuscated assembly active', async () => {
      const st = await status(project, 3000);
      expect(st?.licensed === true, 'expected licensed: true on protected bridge, got: ' + JSON.stringify(st));
      expect(typeof st?.machineId === 'string' && st.machineId.startsWith('ULM-'), 'missing machineId in status: ' + JSON.stringify(st));
      const checkAsm = await ev('var a = System.AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "UnityLab.Editor"); return a == null ? "missing" : a.GetTypes().Count(t => t.Name.Length <= 2).ToString();');
      expect(checkAsm !== 'missing' && Number(checkAsm) > 5, 'expected obfuscated short type names in UnityLab.Editor, got: ' + checkAsm);
      return `licensed (${st.licenseHolder}), ${checkAsm} obfuscated types in UnityLab.Editor`;
    });
  }
  await step('eval: create test scene', async () => {
    const p = await ev(`var sc = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
var canvas = new GameObject("Canvas", typeof(Canvas));
canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay; // AddComponent defaults to WorldSpace
var panel = new GameObject("Panel", typeof(RectTransform), typeof(UnityEngine.UI.Image));
panel.transform.SetParent(canvas.transform, false);
new GameObject("Target", typeof(BridgeSelfTest.SelfTestTarget));
EditorSceneManager.SaveScene(sc, "${scene}");
return sc.path;`);
    expect(p === scene, 'scene: ' + p);
    // component phải trỏ đúng MonoScript của file (Unity chỉ ghép class trùng tên file), không thì vào Play là MISSING
    const guid = /guid: (\w+)/.exec(fs.readFileSync(target + '.meta', 'utf8'))?.[1];
    const yaml = fs.readFileSync(path.join(project, scene), 'utf8');
    expect(guid && yaml.includes(`m_Script: {fileID: 11500000, guid: ${guid}`), 'scene saved the component without the m_Script of ' + path.basename(target));
  });
  await step('tree', async () => {
    const r = await call(project, 'tree', { body: { scene }, timeoutMs: 60000 });
    expect(r.ok && /Panel {2}\[Image\]/.test(r.text) && /Target {2}\[SelfTestTarget\]/.test(r.text), 'tree missing Panel / Target: ' + r.text);
  });
  await step('set + get', async () => {
    const s = await call(project, 'set', { body: { scene, path: 'Canvas/Panel', values: { color: [1, 0, 0, 1] } }, timeoutMs: 60000 });
    expect(s.ok, s.error);
    const g = await call(project, 'get', { body: { scene, path: 'Canvas/Panel', component: 'Image', props: ['m_Color'] }, timeoutMs: 60000 });
    expect(/m_Color = \[1, 0, 0, 1\]/.test(g.text), g.text);
  });
  await step('logs', async () => {
    const mark = 'selftest-' + Date.now();
    await ev(`Debug.Log("${mark}")`);
    const r = await call(project, 'logs', { body: { filter: mark, limit: 5 }, timeoutMs: 10000 });
    expect(r.entries.some((e) => e.message.includes(mark)), 'log not found');
  });
  await step('test: EditMode (1 pass, 1 intentional failure)', async () => {
    if (!hasTests) return 'skipped (test project has no com.unity.test-framework)';
    const r = await runTests(project, { mode: 'edit', filter: 'BridgeSelfTest' });
    expect(r.ok !== false && r.total === 2 && r.passed === 1 && r.failed === 1, testSummary(r).join(' | '));
    const f = r.failures[0];
    expect(/intentionally wrong/.test(f.message) && /SelfTestEdit\.cs:7/.test(f.stack) && /log inside test/.test(f.output || ''), 'missing message / line / log: ' + JSON.stringify(f));
    return `${r.ms} ms`;
  });
  await step('test: PlayMode, with a game start scene set (playModeStartScene); play {scene} still enters that scene', async () => {
    if (!hasTests) return 'skipped (test project has no com.unity.test-framework)';
    // game đặt cảnh khởi động cho nút Play (Rap: [InitializeOnLoad] gán Launch): không bỏ tạm thì Test Runner mất cảnh test, treo
    const startScene = 'Assets/__BridgeSelfTest/SelfTestStart.unity';
    const prev = await ev(`var p = EditorSceneManager.playModeStartScene; AssetDatabase.CopyAsset("${scene}", "${startScene}"); ` +
      `EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>("${startScene}"); return p == null ? "" : AssetDatabase.GetAssetPath(p);`);
    try {
      const r = await runTests(project, { mode: 'play', filter: 'BridgeSelfTest', startTimeoutMs: 60000 });
      expect(r.ok !== false && r.total === 1 && r.passed === 1, testSummary(r).join(' | '));
      const back = await ev('SceneManager.GetActiveScene().path + " " + Application.isPlaying + " " + AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene)');
      expect(back === `${scene} False ${startScene}`, 'not back on the old scene / still in Play / start scene not restored: ' + back);
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false && p.startSceneSkipped === startScene, 'play {scene}: ' + (p.error || p.text));
      const inPlay = await ev('SceneManager.GetActiveScene().path + " " + AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene)');
      await stopPlay();
      expect(inPlay === `${scene} ${startScene}`, 'play {scene} entered the wrong scene / start scene not restored: ' + inPlay);
      return `${r.ms} ms`;
    } finally {
      await stopPlay();
      await ev(`EditorSceneManager.playModeStartScene = ${prev ? `AssetDatabase.LoadAssetAtPath<SceneAsset>("${prev}")` : 'null'}; AssetDatabase.DeleteAsset("${startScene}"); return 1;`).catch(() => {});
    }
  });
  await step('hot reload: method body, lambda, passing this, private', async () => {
    edit('public int Value() => secret + 1;', 'public int Value() => secret + 1000;');
    edit('x => x + secret', 'x => x * secret');
    edit('return Registry.Register(this);', 'return Registry.Register(this) + 10;');
    const r = await compile(project);
    expect(r.ok && r.hot && r.patched >= 3, 'not hot-patched: ' + compileSummary(r).join(' '));
    const v = await ev(`var t = ${find}; return t.Value() + "|" + t.Lambda() + "|" + t.Reg();`);
    expect(v === '1041|41,82|11', 'value after patch: ' + v);
    return `${r.ms} ms`;
  });
  await step('hot reload: revert to original', async () => {
    fs.writeFileSync(target, source);
    const r = await compile(project);
    expect(r.ok && r.hot && r.restored >= 3, 'not reverted: ' + compileSummary(r).join(' '));
    expect((await ev(`${find}.Value()`)) === '42', 'Value not back to 42');
    return `${r.ms} ms`;
  });
  await step('hot reload: base.X() and new fields', async () => {
    // base. gọi KHÔNG ảo (gọi ảo thì override tự gọi lại chính nó: đệ quy vô hạn), protected + ref; field mới: khởi tạo lười, ++, static
    edit('public override int Bonus() => 1;', 'public override int Bonus() => base.Bonus() + hits++;');
    edit('protected override int Prot(ref int x) { return 0; }', 'protected override int Prot(ref int x) { int r = base.Prot(ref x); return r + x; }');
    edit('private int secret = 41;', 'private int secret = 41;\n        int hits = 5;\n        static int total = 10;');
    edit('public int Value() => secret + 1;', 'public int Value() { total += 2; return total; }');
    const r = await compile(project);
    expect(r.ok && r.hot && !r.compiled, 'not hot-patched: ' + compileSummary(r).join(' '));
    // eval biên dịch theo DLL đang chạy: chỉ gọi được hàm có sẵn (hàm mới thêm chỉ có trong bản vá)
    const v = await ev(`var t = ${find}; return t.Bonus() + "|" + t.Bonus() + "|" + t.CallProt() + "|" + t.Value() + "|" + t.Value();`);
    expect(v === '105|106|13|12|14', 'value after patch: ' + v + ' (expected 105|106|13|12|14)');
    fs.writeFileSync(target, source);
    const r2 = await compile(project);
    expect(r2.ok && r2.hot, 'not reverted: ' + compileSummary(r2).join(' '));
    expect((await ev(`${find}.Bonus()`)) === '1', 'Bonus not back to 1');
    return `${r.ms} ms`;
  });
  await step('syntax error reported fast', async () => {
    edit('public int Value() => secret + 1;', 'public int Value() => secret + 1');
    const r = await compile(project);
    fs.writeFileSync(target, source);
    expect(!r.ok && r.errors.some((e) => /CS1002/.test(e)) && r.ms < 3000, `errors: ${r.errors.join(' | ')} · ${r.ms} ms`);
    return `${r.ms} ms`;
  });
  await step('type error reported fast (quick check, no waiting for Unity)', async () => {
    // thêm field (không vá nóng được) kèm gọi hàm không có: daemon tự biên dịch thử, báo CS0103 mà không nhờ Unity
    edit('public int frames;', 'public int frames; public int extra; void Broken() { NoSuchMethod(); }');
    const r = await compile(project);
    fs.writeFileSync(target, source);
    expect(!r.ok && r.checked && !r.compiled && r.errors.some((e) => /CS0103/.test(e) && /SelfTestTarget\.cs/.test(e)) && r.ms < 3000,
      `${compileSummary(r).join(' | ')}`);
    return `${r.ms} ms`;
  });
  await step('field type change: private -> hot patch (unedited users re-patched, eval sees the new field); serialized -> full compile', async () => {
    const a = path.join(dir, 'SelfTestFieldType.cs');
    const src = (decl) => `namespace BridgeSelfTest { public class SelfTestFt { ${decl} public void Inc() { step++; } public string Show() => "s=" + step; } }\n`;
    try {
      fs.writeFileSync(a, src('private int step = 2;'));
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      // field private (không serialize) đổi kiểu: field cũ để lại, field mới ở bảng phụ, Inc / Show (chưa sửa) được vá lại
      fs.writeFileSync(a, src('private float step = 2.5f;'));
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'private field type change not hot-patched: ' + compileSummary(r1).join(' | '));
      const v = await ev('var o = new BridgeSelfTest.SelfTestFt(); o.Inc(); return o.Show() + " " + o.step;');
      expect(v === 's=3.5 3.5', 'after the private field type change (code, eval): ' + v);
      // field serialize đổi kiểu: Unity phải chuyển dữ liệu scene -> biên dịch đủ
      edit('public int frames;', 'public long frames;');
      const r = await compile(project);
      expect(r.ok && r.compiled && /field/.test(r.hotNote || ''), compileSummary(r).join(' '));
      return `private field ${r1.ms} ms (hot) · serialized field -> full compile ${r.ms} ms`;
    } finally {
      fs.rmSync(a, { force: true });
      fs.writeFileSync(target, source);
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('Play: runs in background, patch during Play', async () => {
    const p = await call(project, 'cmd', { body: { cmd: 'play', scene }, timeoutMs: 60000 });
    expect(p.ok !== false, p.error || p.text);
    try {
      // isPlaying bật từ lúc bắt đầu chuyển (trước khi nạp domain, tải scene): chờ tới khi thấy object của scene trong Play
      let inPlay = false;
      let last = '';
      for (let i = 0; i < 120 && !inPlay; i++) {
        const r = await evaluate(project, `Application.isPlaying + " " + SceneManager.GetActiveScene().path + " " + (${find} != null)`)
          .catch((e) => ({ ok: false, error: e.message }));
        last = r.ok ? r.result : (r.error || (r.errors || []).join(' '));
        inPlay = r.ok && r.result === `True ${scene} True`;
        if (!inPlay) await sleep(500);
      }
      if (!inPlay) {
        const objs = await evaluate(project, 'string.Join(" | ", SceneManager.GetActiveScene().GetRootGameObjects().Select(g => g.name + ":" + ' +
          'string.Join("/", g.GetComponents<Component>().Select(c => c == null ? "MISSING" : c.GetType().Name))))').catch((e) => ({ result: e.message }));
        const logFile = path.join(project, 'Library', 'UnityLab', 'unity-batch.log');
        const bad = fs.existsSync(logFile) ? fs.readFileSync(logFile, 'utf8').split(/\r?\n/).filter((l) => /missing|exception|error CS|failed/i.test(l)).slice(-6) : [];
        throw new Error(`scene objects not found in Play. last eval: ${last} · objects: ${objs.result || objs.error} · log: ${bad.join(' ¦ ')}`);
      }
      expect((await ev('Application.runInBackground')) === 'True', 'runInBackground not enabled');
      const f1 = Number(await ev(`${find}.frames`));
      await sleep(1000);
      const f2 = Number(await ev(`${find}.frames`));
      expect(f2 > f1, `game not running (frames ${f1} -> ${f2})`);
      edit('public int Value() => secret + 1;', 'public int Value() => secret + 7;');
      const r = await compile(project);
      expect(r.ok && r.hot, 'not hot-patched during Play: ' + compileSummary(r).join(' '));
      expect((await ev(`${find}.Value()`)) === '48', 'Value unchanged during Play');
      return `frames ${f1} -> ${f2}`;
    } finally {
      await stopPlay();
      fs.writeFileSync(target, source);
      await compile(project);
    }
  });
  await step('fast Play: no domain reload, game statics reset as after a reload, EditorSettings unchanged', async () => {
    await stopPlay();
    const settingsFile = path.join(project, 'ProjectSettings', 'EditorSettings.asset');
    const before = fs.readFileSync(settingsFile);
    const read = 'BridgeSelfTest.SelfTestStaticsA.Count + " " + (BridgeSelfTest.SelfTestStaticsA.Instance != null) + " " + BridgeSelfTest.SelfTestStaticsB.Items.Count + " " + BridgeSelfTest.SelfTestStaticsB.Calls';
    const times = [];
    // bước lỗi giữa chừng mà để Unity ở lại Play thì mọi bước sau (biên dịch đủ bị hoãn tới khi thoát Play) chờ hết giờ: luôn thoát Play
    try {
      for (const fresh of [false, false, true]) {
        const t = Date.now();
        const p = await runCmd(project, 'play', { scene, fresh });
        times.push(Date.now() - t);
        expect(p.ok !== false, 'play: ' + (p.error || p.text));
        // project tự tắt domain reload (Enter Play Mode Options): game tự lo static, UnityLab không reset -> không có gì để kiểm
        if (/disables domain reload itself/.test(p.note || '')) return 'skipped: the project disables domain reload itself (UnityLab does not reset statics there)';
        expect(fresh ? !/fast/.test(p.text) : /fast/.test(p.text), 'play text: ' + p.text);
        if (!fresh) expect((p.staticsNotReset || []).some((x) => x.startsWith('BridgeSelfTest.SelfTestStaticsC')), 'impure static constructor not reported: ' + JSON.stringify(p.staticsNotReset));
        const v = await ev(read);
        expect(v === '1 True 2 6', `statics after play${fresh ? ' fresh' : ''}: ${v} (want "1 True 2 6": reset like a domain reload)`);
        await stopPlay();
      }
    } finally {
      await stopPlay();
    }
    expect(Buffer.compare(before, fs.readFileSync(settingsFile)) === 0, 'ProjectSettings/EditorSettings.asset changed');
    return `fast ${times[0]} / ${times[1]} ms · fresh (domain reload) ${times[2]} ms`;
  });
  await step('hot reload: constructor body (field initializers, base(...) / this(...) arguments, readonly, get-only auto-property)', async () => {
    expect((await ev(ctorCheck)) === ctorWant[1], 'before: ' + (await ev(ctorCheck)));
    fs.writeFileSync(ctorFile, ctorSource(2));
    const r = await compile(project);
    expect(r.ok && r.hot && r.patched >= 3, 'not hot-patched: ' + compileSummary(r).join(' '));
    const v2 = await ev(ctorCheck);
    expect(v2 === ctorWant[2], `after patch: ${v2}\n   want (full compile): ${ctorWant[2]}`);
    fs.writeFileSync(ctorFile, ctorSource(1));
    const back = await compile(project);
    expect(back.ok && back.hot, 'revert not hot: ' + compileSummary(back).join(' '));
    expect((await ev(ctorCheck)) === ctorWant[1], 'after revert: ' + (await ev(ctorCheck)));
    return `${r.ms} ms (${r.patched} constructors) · revert ${back.ms} ms`;
  });
  await step('new types: new .cs file runs without a full compile, old code calls it, a full compile makes it real', async () => {
    const nf = path.join(dir, 'SelfTestNew.cs');
    fs.writeFileSync(nf, `// Selftest code (deleted after the test).
namespace BridgeSelfTest
{
    public static class SelfTestNew { public static int Count; public static string Hi(string n) { Count++; return "new " + n; } }
    public class SelfTestNewBehaviour : UnityEngine.MonoBehaviour { public int x = 3; }
}
`);
    try {
      const r1 = await compile(project);
      expect(r1.ok && r1.hot && (r1.newTypes || []).includes('BridgeSelfTest.SelfTestNew'), 'new file not loaded as new types: ' + compileSummary(r1).join(' | '));
      expect((await ev('BridgeSelfTest.SelfTestNew.Hi("a")')) === 'new a', 'eval cannot call the new type');
      // file cũ gọi kiểu mới: vá thân hàm, cùng thế hệ (Count đếm tiếp)
      edit('public int Value() => secret + 1;', 'public int Value() => secret + BridgeSelfTest.SelfTestNew.Hi("b").Length;');
      const r2 = await compile(project);
      expect(r2.ok && r2.hot, 'old code calling the new type not hot-patched: ' + compileSummary(r2).join(' | '));
      const v = await ev(`${find}.Value()`); // gọi đúng một lần (Count đếm số lần gọi Hi)
      expect(v === '46', 'Value() with the new type: ' + v);
      const count = await ev('BridgeSelfTest.SelfTestNew.Count');
      expect(count === '2', `type identity lost: Count ${count}, want 2 (same type across patches)`);
      // MonoBehaviour mới: edit từ chối gắn vào scene (không có MonoScript), báo rõ
      const add = await call(project, 'edit', { body: { scene, ops: [{ op: 'add', path: 'Canvas', component: 'SelfTestNewBehaviour' }] }, timeoutMs: 60000 }).catch((e) => ({ ok: false, error: e.message }));
      expect(add.ok === false && /hot patch/.test(add.error || ''), 'edit should refuse a hot-loaded component: ' + JSON.stringify(add).slice(0, 200));
      // biên dịch thật: kiểu vào DLL của game, mọi thứ vẫn chạy
      const t = Date.now();
      const r3 = await compile(project, { hot: false, wait: true });
      expect(r3.ok && (r3.compiled || r3.reloaded), 'full compile: ' + compileSummary(r3).join(' | '));
      const asmName = await ev('typeof(BridgeSelfTest.SelfTestNew).Assembly.GetName().Name');
      expect(asmName === 'Assembly-CSharp', 'type not in Assembly-CSharp after the full compile: ' + asmName);
      const v3 = await ev(`${find}.Value()`);
      expect(v3 === '46', 'Value() after the full compile: ' + v3);
      return `new file ${r1.ms} ms (hot) · old code calling it ${r2.ms} ms · full compile ${Date.now() - t} ms`;
    } finally {
      fs.writeFileSync(target, source);
      fs.rmSync(nf, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('signature change: callers edited -> hot patch; unedited callers re-patched; new method called from another file and from eval -> hot; caller in a static initializer -> full compile', async () => {
    const a = path.join(dir, 'SelfTestSig.cs'), b = path.join(dir, 'SelfTestSigCaller.cs');
    const sigSource = (v2) => `// Selftest code (deleted after the test).
namespace BridgeSelfTest
{
    public static class SelfTestSig
    {
        ${v2 ? 'public static int Mul(int a, int b) => a * b;' : 'public static int Mul(int a) => a * 2;'}
        public static int Use() => ${v2 ? 'Mul(3, 4)' : 'Mul(3)'};
        public static string Name(int x) => "int " + x;
        public static int Twice(int x) => x * 2;
    }
}
`;
    const callerSource = 'namespace BridgeSelfTest { public static class SelfTestSigCaller { public static string Call() => SelfTestSig.Name(5); public static string Other() => ""; }\n' +
      '  public static class SelfTestSigStatic { public static int v = SelfTestSig.Twice(4); } }\n';
    try {
      fs.writeFileSync(a, sigSource(false));
      fs.writeFileSync(b, callerSource);
      await compile(project);                                 // như agent: daemon đọc file mới
      const c0 = await compile(project, { hot: false, wait: true }); // biên dịch thật: mốc cho các lần sau
      expect(c0.ok, 'setup compile: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, sigSource(true));
      const r1 = await compile(project);
      expect(r1.ok && r1.hot && (r1.methods || []).some((m) => m.startsWith('- method ')), 'Mul(int) -> Mul(int, int) with its caller edited not hot-patched: ' + compileSummary(r1).join(' | '));
      const u = await ev('BridgeSelfTest.SelfTestSig.Use()');
      expect(u === '12', 'Use() after the patch: ' + u);
      // Name(int) -> Name(long): Call() (file khác, không sửa) gọi Name(5); IL cũ của nó vẫn gọi Name(int) -> phải được vá lại theo mã nguồn hiện tại
      const v3 = sigSource(true).replace('public static string Name(int x) => "int " + x;', 'public static string Name(long x) => "long " + x;');
      fs.writeFileSync(a, v3);
      const r2 = await compile(project);
      expect(r2.ok && r2.hot && (r2.hotWarnings || []).some((n) => n.includes('re-patched')), 'unedited caller of a changed signature not re-patched: ' + compileSummary(r2).join(' | '));
      const call = await ev('BridgeSelfTest.SelfTestSigCaller.Call()');
      expect(call === 'long 5', 'unedited caller after the re-patch: ' + call);
      // hàm mới của SelfTestSig, gọi từ class ở file khác (đã sửa)
      fs.writeFileSync(a, v3.replace('public static int Twice', 'public static string Shout(string w) => w + "!";\n        public static int Twice'));
      fs.writeFileSync(b, callerSource.replace('Other() => "";', 'Other() => SelfTestSig.Shout("hi");'));
      const r3 = await compile(project);
      expect(r3.ok && r3.hot, 'new method called from another file not hot-patched: ' + compileSummary(r3).join(' | '));
      const other = await ev('BridgeSelfTest.SelfTestSigCaller.Other()');
      expect(other === 'hi!', 'Other() after the patch: ' + other);
      // eval gọi thẳng hàm vừa thêm (DLL chưa có): qua class phụ của bản vá
      const shout = await ev('BridgeSelfTest.SelfTestSig.Shout("x")');
      expect(shout === 'x!', 'eval calling the new method: ' + shout);
      // Twice(int) -> Twice(long): chỗ gọi nằm trong khởi tạo static (đã chạy, không vá lại được) -> biên dịch đủ
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('public static int Twice(int x) => x * 2;', 'public static int Twice(long x) => (int)x * 2;'));
      const r4 = await compile(project, { wait: true });
      expect(r4.ok && !r4.hot, 'changing a signature called from a static initializer was hot-patched (it must not be): ' + compileSummary(r4).join(' | '));
      const sv = await ev('BridgeSelfTest.SelfTestSigStatic.v');
      expect(sv === '8', 'static initializer after the full compile: ' + sv);
      return `signature change ${r1.ms} ms · unedited caller re-patched ${r2.ms} ms · new method from another file ${r3.ms} ms (all hot) · static initializer -> full compile ${r4.ms} ms`;
    } finally {
      fs.rmSync(a, { force: true }); fs.rmSync(b, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('new override: the overridden method dispatches by type (virtual calls, base.M(), existing overrides below); revert + --no-hot removes the patch; object.ToString override -> full compile', async () => {
    const a = path.join(dir, 'SelfTestOverride.cs');
    const v1 = `namespace BridgeSelfTest {
  public class SelfTestOvBase { public virtual string M(int x) => "B" + x; public string CallM(int x) => M(x); }
  public class SelfTestOvMid : SelfTestOvBase { public string Other() => "m"; }
  public class SelfTestOvLeaf : SelfTestOvMid { public override string M(int x) => "L" + base.M(x); }
}
`;
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, v1.replace('public string Other() => "m";', 'public string Other() => "m"; public override string M(int x) => "D" + base.M(x);'));
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'new override not hot-patched: ' + compileSummary(r1).join(' | '));
      const got = await ev('new BridgeSelfTest.SelfTestOvMid().CallM(1) + " " + ((BridgeSelfTest.SelfTestOvBase)new BridgeSelfTest.SelfTestOvMid()).M(2) + " " + new BridgeSelfTest.SelfTestOvLeaf().M(3) + " " + new BridgeSelfTest.SelfTestOvBase().M(4)');
      expect(got === 'DB1 DB2 LDB3 B4', 'after the new override (want DB1 DB2 LDB3 B4): ' + got);
      // hoàn tác rồi compile --no-hot: Unity không có gì để biên dịch, bản vá phải được gỡ (trước đây báo no code changes mà bản vá vẫn chạy)
      fs.writeFileSync(a, v1);
      const rr = await compile(project, { hot: false, wait: true });
      const back = await ev('new BridgeSelfTest.SelfTestOvMid().CallM(1)');
      expect(rr.ok && rr.restored >= 1 && back === 'B1', 'revert + compile --no-hot left the patch running: ' + back + ' · ' + compileSummary(rr).join(' | '));
      fs.writeFileSync(a, v1.replace('public string Other() => "m";', 'public string Other() => "m"; public override string ToString() => "mid";'));
      const r2 = await compile(project);
      expect(r2.ok && !r2.hot, 'override of object.ToString (another assembly) was hot-patched (it must not be): ' + compileSummary(r2).join(' | '));
      return `new override ${r1.ms} ms (hot) · object.ToString override -> full compile`;
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('new properties: get / set used from another class and eval; new auto-property (++); existing auto-property type change -> hot patch', async () => {
    const a = path.join(dir, 'SelfTestProps.cs');
    const v1 = `namespace BridgeSelfTest {
  public class SelfTestProps { private int hp = 10; public long Level { get; set; } = 2; public string Show() => "hp" + hp + " L" + Level; public void Up() { Level++; } }
  public static class SelfTestPropsUser { public static string Use() { var p = new SelfTestProps(); p.Up(); return p.Show(); } }
}
`;
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      // property mới (=> / get-set) + auto-property mới, dùng từ class khác; đổi kiểu auto-property có sẵn (Show / Up chưa sửa: vá lại)
      fs.writeFileSync(a, v1
        .replace('private int hp = 10;', 'private int hp = 10; public bool IsDead => hp <= 0; public int Hp { get => hp; set => hp = value < 0 ? 0 : value; } public int Hits { get; set; }')
        .replace('public long Level { get; set; } = 2;', 'public double Level { get; set; } = 2.5;')
        .replace('public static string Use() { var p = new SelfTestProps(); p.Up(); return p.Show(); }',
          'public static string Use() { var p = new SelfTestProps(); p.Up(); p.Hp = -3; p.Hits++; p.Hits += 2; return p.Show() + " " + p.IsDead + " " + p.Hits; }'));
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'new properties / auto-property type change not hot-patched: ' + compileSummary(r1).join(' | '));
      const u = await ev('BridgeSelfTest.SelfTestPropsUser.Use()');
      expect(u === 'hp0 L3.5 True 3', 'after the patch (want hp0 L3.5 True 3): ' + u);
      const e = await ev('var p = new BridgeSelfTest.SelfTestProps(); p.Hp = 4; p.Hits = 9; return p.Hp + " " + p.Hits + " " + p.Level;');
      expect(e === '4 9 2.5', 'eval with new properties (want 4 9 2.5): ' + e);
      return `${r1.ms} ms (hot)`;
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('new Unity messages: Start / Update / LateUpdate / FixedUpdate added to a MonoBehaviour run in Play (fast and fresh); [ExecuteAlways] -> full compile', async () => {
    const a = path.join(dir, 'SelfTestMsg.cs');
    const v1 = 'namespace BridgeSelfTest { public class SelfTestMsg : UnityEngine.MonoBehaviour { public int ups, lates, fixeds, starts; }\n' +
      '  [UnityEngine.ExecuteAlways] public class SelfTestMsgEdit : UnityEngine.MonoBehaviour { public int ups; } }\n';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, v1.replace('public int ups, lates, fixeds, starts;',
        'public int ups, lates, fixeds, starts; void Start() { starts++; } void Update() { ups++; } void LateUpdate() { lates++; } void FixedUpdate() { fixeds++; }'));
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'new Unity messages not hot-patched: ' + compileSummary(r1).join(' | '));
      const times = [];
      for (const fresh of [false, true]) {
        const p = await runCmd(project, 'play', { scene, fresh });
        expect(p.ok !== false, 'play: ' + (p.error || p.text));
        try {
          await ev('var go = new GameObject("selftest-msg"); go.AddComponent<BridgeSelfTest.SelfTestMsg>(); var off = new GameObject("selftest-msg-off").AddComponent<BridgeSelfTest.SelfTestMsg>(); off.enabled = false; return 1;');
          await sleep(800);
          const v = await ev('var m = GameObject.Find("selftest-msg").GetComponent<BridgeSelfTest.SelfTestMsg>(); var o = GameObject.Find("selftest-msg-off").GetComponent<BridgeSelfTest.SelfTestMsg>(); ' +
            'return m.starts + "/" + (m.ups > 0) + "/" + (m.lates > 0) + "/" + (m.fixeds > 0) + " off " + (o.starts + o.ups + o.lates + o.fixeds);');
          expect(v === '1/True/True/True off 0', `${fresh ? 'fresh' : 'fast'} Play (want 1/True/True/True off 0): ${v}`);
          times.push(`${fresh ? 'fresh' : 'fast'} ok`);
        } finally {
          await runCmd(project, 'stop', {});
        }
      }
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('public class SelfTestMsgEdit : UnityEngine.MonoBehaviour { public int ups; }', 'public class SelfTestMsgEdit : UnityEngine.MonoBehaviour { public int ups; void Update() { ups++; } }'));
      const r2 = await compile(project);
      expect(r2.ok && !r2.hot, 'new Update on an [ExecuteAlways] type was hot-patched (it must not be): ' + compileSummary(r2).join(' | '));
      return `${r1.ms} ms (hot) · ${times.join(', ')} · [ExecuteAlways] -> full compile`;
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('hot reload: own field-like events read / invoked / cleared, private nested / internal types in signatures (constructor too)', async () => {
    const a = path.join(dir, 'SelfTestEv.cs');
    const v1 = 'namespace BridgeSelfTest { public class SelfTestEv {\n' +
      '  public event System.Action<int> Changed; public static event System.Action<string> Global; public int last;\n' +
      '  public void Fire(int x) { Changed?.Invoke(x); }\n' +
      '  public void Clear() { }\n' +
      '  public static void FireGlobal(string s) { Global?.Invoke(s); }\n' +
      '  private class Node { public int v; public Node next; public Node(int v) { this.v = v; } public int Sum() { return v + (next == null ? 0 : next.Sum()); } }\n' +
      '  private Node Link(Node a, Node b) { a.next = b; return a; }\n' +
      '  public int Build(int n) { Node h = null; for (int i = 1; i <= n; i++) h = Link(new Node(i), h); return h.Sum(); }\n' +
      '}\n' +
      '  class SelfTestNoMod { public int Z() { return 1; } } }\n'; // không ghi quyền = internal: chữ ký hàm thay thế ở assembly khác
    const read = 'var e = new BridgeSelfTest.SelfTestEv(); e.Changed += x => e.last += x; var g = ""; BridgeSelfTest.SelfTestEv.Global += t => g += t; ' +
      'e.Fire(5); BridgeSelfTest.SelfTestEv.FireGlobal("x"); e.Clear(); e.Fire(5); return e.last + " " + g + " " + e.Build(3) + " " + new BridgeSelfTest.SelfTestNoMod().Z();';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, v1
        .replace('public void Fire(int x) { Changed?.Invoke(x); }', 'public void Fire(int x) { Changed?.Invoke(x * 2); if (Changed != null) Changed(1); }')
        .replace('public void Clear() { }', 'public void Clear() { Changed = null; }')
        .replace('public static void FireGlobal(string s) { Global?.Invoke(s); }', 'public static void FireGlobal(string s) { Global?.Invoke(s + "!"); }')
        .replace('public Node(int v) { this.v = v; }', 'public Node(int v) { this.v = v * 2; }')
        .replace('return v + (next == null ? 0 : next.Sum());', 'return v * 10 + (next == null ? 0 : next.Sum());')
        .replace('a.next = b; return a;', 'a.next = b; a.v += 1; return a;')
        .replace('public int Z() { return 1; }', 'public int Z() { return 2; }'));
      const r = await compile(project);
      expect(r.ok && r.hot && r.patched >= 7, 'not hot-patched: ' + compileSummary(r).join(' | '));
      // Fire(5): 10 + 1; Clear; Fire(5): không gì. Node(i) -> 2i + 1 (Link): 7 -> 5 -> 3: 70 + 50 + 30
      const want = '11 x! 150 2';
      const v = await ev(read);
      expect(v === want, 'after patch: ' + v + ' (want ' + want + ', same as a full compile)');
      return r.ms + ' ms (' + r.patched + ' methods)';
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('hot reload: methods of generic classes (T a reference type: one shared machine code; abstract class with an enum subclass: one patch per machine code; dispatch by the closed type of this), also after a Play with domain reload; unconstrained T of a sealed class (closed versions string / int / Vector3 read from the DLLs, ignoring MakeGenericType on non-game open types); new closed version, typeof(open game type), or MakeGenericType on game / variable / parameter / field receiver -> full compile', async () => {
    const a = path.join(dir, 'SelfTestGen.cs');
    const safeBody = 'return typeof(UnityEngine.Events.UnityEvent<>).MakeGenericType(t) ?? typeof(Dictionary<,>).MakeGenericType(t, typeof(GenBox<int>));';
    const v1 = 'using System.Collections.Generic;\nnamespace BridgeSelfTest {\n' +
      '  public class GenEntry { public int v; }\n  public class GenEntryB : GenEntry { }\n' +
      '  public abstract class GenBoard<T> where T : GenEntry {\n' +
      '    protected List<T> items = new List<T>(); private int saves; public int Saves => saves;\n' +
      '    public void Add(T e) { items.Add(e); }\n' +
      '    protected virtual bool Validate() { return items.Count > 0; }\n' +
      '    public string Save() { saves++; return typeof(T).Name + ":" + items.Count; }\n' +
      '    public bool Check() => Validate();\n  }\n' +
      '  public class GenBoardA : GenBoard<GenEntry> { protected override bool Validate() { return base.Validate() && true; } }\n' +
      '  public class GenBoardB : GenBoard<GenEntryB> { }\n' +
      '  class GenPool<T> where T : class { readonly Stack<T> s = new Stack<T>(); public int Count => s.Count; public void Release(T x) { s.Push(x); } }\n' +
      '  public static class GenUse { public static string Run() { var a = new GenBoardA(); a.Add(new GenEntry()); a.Add(new GenEntry()); var b = new GenBoardB(); b.Add(new GenEntryB()); ' +
      'var p = new GenPool<string>(); p.Release("x"); var u = new GenUnitTab(); u.ids.Add(GenUnit.A); u.ids.Add(GenUnit.C); var n = new GenNameTab(); n.ids.Add("x"); ' +
      'return a.Save() + " " + b.Save() + " " + a.Saves + " " + a.Check() + " " + b.Check() + " " + p.Count + " " + u.Has(GenUnit.A) + " " + n.Has("x") + " " + u.Last() + " " + n.Last(); } }\n' +
      // class abstract, TData tự do: mỗi lớp con kiểu giá trị (enum) một mã máy riêng, mỗi bản một đích vá
      '  public abstract class GenTab<TData, TView> where TView : class { public List<TData> ids = new List<TData>(); public bool Has(TData d) { return ids.Contains(d); } public TData Last() => ids[0]; }\n' +
      '  public enum GenUnit { A = 1, B = 2, C = 3 }\n  public class GenUnitTab : GenTab<GenUnit, GenEntry> { }\n  public class GenNameTab : GenTab<string, GenEntry> { }\n' +
      // class thường, T tự do: bản đóng (string: mã dùng chung, int / Vector3: mỗi bản một mã) đọc từ metadata + IL của DLL (GenericInst)
      '  public sealed class GenBox<T> { readonly T v; public GenBox(T x) { v = x; } public string Show() { return "a" + v; } }\n' +
      '  public static class GenBoxUse { static GenBox<U> Make<U>(U x) => new GenBox<U>(x); public static string Run() { return new GenBox<string>("s").Show() + "|" + new GenBox<int>(7).Show() + "|" + Make(UnityEngine.Vector3.one).Show(); } }\n' +
      // MakeGenericType trên kiểu mở của Unity / .NET được chứng minh từ IL -> bỏ qua; trên kiểu game / biến / tham số / trường -> biên dịch đủ
      '  public static class NonGameMakeGen { public static System.Type OpenField; public static System.Type Safe(System.Type t) { ' + safeBody + ' } }\n' +
      // typeof(kiểu mở): bản đóng tạo lúc chạy không biết trước -> biên dịch đủ
      '  public class GenFree<T> { public int Id(T x) { return 1; } }\n  public static class GenFreeUse { public static System.Type Def = typeof(GenFree<>); public static int Run() { return new GenFree<int>().Id(3); } }\n}\n';
    const want = 'GenEntry#2 GenEntryB#1 10 True False 2 False False C x';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, v1
        .replace('public string Save() { saves++; return typeof(T).Name + ":" + items.Count; }', 'public string Save() { saves += 10; return typeof(T).Name + "#" + items.Count; }')
        .replace('protected virtual bool Validate() { return items.Count > 0; }', 'protected virtual bool Validate() { return items.Count > 1; }')
        .replace('public void Release(T x) { s.Push(x); }', 'public void Release(T x) { s.Push(x); s.Push(x); }')
        .replace('public bool Has(TData d) { return ids.Contains(d); }', 'public bool Has(TData d) { return !ids.Contains(d); }')
        .replace('public TData Last() => ids[0];', 'public TData Last() => ids[ids.Count - 1];'));
      const r = await compile(project);
      expect(r.ok && r.hot && r.patched >= 5, 'not hot-patched: ' + compileSummary(r).join(' | '));
      const v = await ev('BridgeSelfTest.GenUse.Run()');
      expect(v === want, 'after patch: ' + v + ' (want ' + want + ', same as a full compile)');
      // Play có nạp lại domain: bản vá được áp lại trong domain mới (Reapply), kể cả hàm của class generic
      const p = await runCmd(project, 'play', { scene, fresh: true });
      expect(p.ok !== false, 'play fresh: ' + (p.error || p.text));
      try {
        const vp = await ev('BridgeSelfTest.GenUse.Run()');
        expect(vp === want, 'in Play after a domain reload: ' + vp + ' (want ' + want + ')');
      } finally {
        await stopPlay();
      }
      // class thường, T tự do: vá cả ba bản (string, int, Vector3), không bị chặn oan bởi MakeGenericType trên kiểu mở ngoài game (UnityEvent<>, Dictionary<,>, hay ScriptableSingleton<> ở PsdUiLab)
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('public string Show() { return "a" + v; }', 'public string Show() { return "b" + v; }'));
      const rb = await compile(project);
      expect(rb.ok && rb.hot, 'unconstrained T of a sealed class: not hot-patched: ' + compileSummary(rb).join(' | '));
      const vb = String(await ev('BridgeSelfTest.GenBoxUse.Run()'));
      expect(vb.split('|').length === 3 && vb.split('|').every(s => s.startsWith('b')), 'GenBox<string / int / Vector3> after patch: ' + vb + ' (want every part to start with b)');
      // các ca KHÔNG được bỏ qua: MakeGenericType trên kiểu mở của game, hoặc bên nhận từ biến / tham số / trường -> từ chối vá nóng
      const basePatched = fs.readFileSync(a, 'utf8');
      for (const [label, badBody] of [
        ['typeof(GenBox<>).MakeGenericType', 'return typeof(GenBox<>).MakeGenericType(typeof(int));'],
        ['local var MakeGenericType', 'System.Type loc = t != null ? typeof(UnityEngine.Events.UnityEvent<>) : typeof(List<>); return loc.MakeGenericType(t);'],
        ['param MakeGenericType', 'return t.MakeGenericType(typeof(int));'],
        ['field MakeGenericType', 'return OpenField.MakeGenericType(t);'],
      ]) {
        fs.writeFileSync(a, basePatched
          .replace('public string Show() { return "b" + v; }', 'public string Show() { return "c" + v; }')
          .replace(safeBody, badBody));
        const rBad = await compile(project, { auto: true, touched: [a] });
        expect(!rBad.ok && /MakeGenericType \/ MakeGenericMethod is used/.test(String(rBad.skipped)),
          label + ': expected hot-patch refusal with MakeGenericType reason, got: ' + JSON.stringify(rBad));
      }
      fs.writeFileSync(a, basePatched);
      // bản vá dùng bản đóng mới (GenBox<long>): mã máy của nó chưa có -> biên dịch đủ
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('new GenBox<int>(7).Show() + "|"', 'new GenBox<int>(7).Show() + "|" + new GenBox<long>(8).Show() + "|"'));
      const rl = await compile(project, { wait: true });
      expect(rl.ok && !rl.hot && /new closed version/.test(compileSummary(rl).join(' ')), 'patch adds GenBox<long>: want a full compile with the reason: ' + compileSummary(rl).join(' | '));
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('public int Id(T x) { return 1; }', 'public int Id(T x) { return 2; }'));
      const r2 = await compile(project);
      expect(r2.ok && !r2.hot && /may be a struct.*typeof \/ ldtoken of the open type/.test(compileSummary(r2).join(' ')), 'typeof(GenFree<>): want a full compile with the reason: ' + compileSummary(r2).join(' | '));
      return r.ms + ' ms (' + r.patched + ' methods) · Play fresh ok · sealed GenBox<T> (string, int, Vector3) ' + rb.ms + ' ms · non-game MakeGenericType ignored, game/var/param/field MakeGenericType + new closed version / typeof(open) -> full compile';
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('hot reload: explicit interface implementations (IDisposable.Dispose, two interfaces with the same method name, a public method with that name too) on a class and a struct, via the interface and a constrained call; in a generic type -> full compile', async () => {
    const a = path.join(dir, 'SelfTestExpl.cs');
    const v1 = 'namespace BridgeSelfTest {\n' +
      '  public interface IStName { int Name(); }\n  public interface IStOther { int Name(); }\n' +
      '  public class StExpC : System.IDisposable, IStName, IStOther { public int d; public void Dispose() { d += 100; } void System.IDisposable.Dispose() { d += 1; }\n' +
      '    int IStName.Name() { return 1; } int IStOther.Name() { return 10; } public int Name() { return 1000; } }\n' +
      '  public struct StExpS : System.IDisposable, IStName { public int d; void System.IDisposable.Dispose() { d += 1; } int IStName.Name() { return 2; } public int Name() { return 2000; } }\n' +
      '  public class StExpG<T> : IStName { int IStName.Name() { return 3; } }\n' +
      '  public static class StExpUse { static void Disp<T>(ref T x) where T : System.IDisposable { x.Dispose(); }\n' +
      '    public static string Run() { var c = new StExpC(); ((System.IDisposable)c).Dispose(); c.Dispose(); var s = new StExpS(); System.IDisposable bs = s; bs.Dispose();\n' +
      '      var s2 = new StExpS(); Disp(ref s2); return c.d + " " + ((IStName)c).Name() + " " + ((IStOther)c).Name() + " " + c.Name() + " " + ((StExpS)bs).d + " " + ((IStName)s).Name() + " " + s.Name() + " " + s2.d + " " + ((IStName)new StExpG<int>()).Name(); } }\n}\n';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      const v0 = await ev('BridgeSelfTest.StExpUse.Run()');
      expect(v0 === '101 1 10 1000 1 2 2000 1 3', 'before: ' + v0);
      // chỉ sửa 4 hàm cài tường minh; IStOther.Name, Dispose / Name công khai cùng tên giữ nguyên
      fs.writeFileSync(a, v1
        .replace('void System.IDisposable.Dispose() { d += 1; }\n    int IStName.Name() { return 1; }', 'void System.IDisposable.Dispose() { d += 5; }\n    int IStName.Name() { return 7; }')
        .replace('void System.IDisposable.Dispose() { d += 1; } int IStName.Name() { return 2; }', 'void System.IDisposable.Dispose() { d += 9; } int IStName.Name() { return 8; }'));
      const r = await compile(project);
      expect(r.ok && r.hot && r.patched === 4, 'not hot-patched (want 4 methods): ' + compileSummary(r).join(' | '));
      const want = '105 7 10 1000 9 8 2000 9 3';
      const v = await ev('BridgeSelfTest.StExpUse.Run()');
      expect(v === want, 'after patch: ' + v + ' (want ' + want + ', same as a full compile)');
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('int IStName.Name() { return 3; }', 'int IStName.Name() { return 4; }'));
      const r2 = await compile(project);
      expect(r2.ok && !r2.hot && /explicit interface implementation in a generic type/.test(compileSummary(r2).join(' ')), 'generic type: want a full compile with the reason: ' + compileSummary(r2).join(' | '));
      return r.ms + ' ms (' + r.patched + ' methods) · generic type -> full compile';
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('speculative patch: the daemon patches as soon as a file changes, compile after the agent think time just applies it; a newer write wins', async () => {
    const a = path.join(dir, 'SelfTestSpec.cs');
    const v1 = 'namespace BridgeSelfTest { public static class SelfTestSpec { public static int V() { return 1; } } }\n';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      // như agent: ghi file, model nghĩ (~1,5 s), rồi compile
      fs.writeFileSync(a, v1.replace('return 1;', 'return 2;'));
      await sleep(1500);
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'not hot-patched: ' + compileSummary(r1).join(' | '));
      expect(r1.timings && r1.timings.speculated !== undefined, 'compile did not use the speculative result: ' + JSON.stringify(r1.timings));
      expect((await ev('BridgeSelfTest.SelfTestSpec.V()')) === '2', 'value after speculative patch');
      // ghi rồi ghi đè ngay (lượt đón đầu có thể đã tính bản giữa): compile phải ra bản cuối
      fs.writeFileSync(a, v1.replace('return 1;', 'return 3;'));
      await sleep(300);
      fs.writeFileSync(a, v1.replace('return 1;', 'return 4;'));
      await sleep(1500);
      const r2 = await compile(project);
      expect(r2.ok && r2.hot, 'second edit not hot-patched: ' + compileSummary(r2).join(' | '));
      const v = await ev('BridgeSelfTest.SelfTestSpec.V()');
      expect(v === '4', 'after two writes the patch must be the last one, got ' + v);
      return r1.ms + ' ms (speculated ' + r1.timings.speculated + ' ms ahead) · last write wins ' + r2.ms + ' ms';
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('hot reload: generic methods M<T> (private, or public / internal called within the assembly: callers re-patched to call the new version, also inside a lambda); used as a delegate -> full compile', async () => {
    const a = path.join(dir, 'SelfTestGm.cs');
    const v1 = 'using System; using System.Collections.Generic;\nnamespace BridgeSelfTest {\n' +
      '  public class SelfTestGm {\n' +
      '    private List<T> Pick<T>(IReadOnlyList<T> src, int n) { var r = new List<T>(); for (int i = 0; i < n && i < src.Count; i++) r.Add(src[i]); return r; }\n' +
      '    private static string Show<T>(T v) => "v:" + v;\n' +
      '    public string Run() { var a = Pick(new[] { 1, 2, 3 }, 2); var b = Pick(new List<string> { "x", "y", "z" }, 1); Func<int, int> f = x => Pick(new[] { x, x }, 2).Count; return a.Count + "," + b.Count + "," + Show(5) + "," + Show("s") + "," + f(1); }\n' +
      '  }\n' +
      '  public class SelfTestGmDel { private static int Twice<T>(int x) { return x * 2; } public int Use() { Func<int, int> g = Twice<string>; return g(2); } }\n' +
      // struct: hàm generic static (không có this) chuyển hướng được, chỗ gọi là hàm instance của struct
      '  public struct SelfTestGmStruct { public int k; private static int Count<T>(IReadOnlyList<T> xs) { return xs.Count; } public int Use() { return Count(new[] { 1, 2 }) + k; } }\n' +
      // public: chỗ gọi ở class khác (dò cả assembly qua bản kiểm nhanh)
      '  public static class SelfTestGmUtil { public static T Last<T>(IReadOnlyList<T> xs) { return xs[0]; } }\n' +
      '  public class SelfTestGmUser { public string Use() { return SelfTestGmUtil.Last(new[] { "p", "q" }) + SelfTestGmUtil.Last(new[] { 3, 4 }); } }\n}\n';
    try {
      fs.writeFileSync(a, v1);
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, v1
        .replace('for (int i = 0; i < n && i < src.Count; i++)', 'for (int i = 0; i < n + 1 && i < src.Count; i++)')
        .replace('private static string Show<T>(T v) => "v:" + v;', 'private static string Show<T>(T v) => "w:" + v;')
        .replace('{ return xs.Count; }', '{ return xs.Count * 10; }')
        .replace('{ return xs[0]; }', '{ return xs[xs.Count - 1]; }'));
      const r = await compile(project);
      expect(r.ok && r.hot, 'not hot-patched: ' + compileSummary(r).join(' | '));
      const v = await ev('new BridgeSelfTest.SelfTestGm().Run() + "|" + new BridgeSelfTest.SelfTestGmStruct { k = 1 }.Use() + "|" + new BridgeSelfTest.SelfTestGmUser().Use()');
      expect(v === '3,2,w:5,w:s,2|21|q4', 'after patch: ' + v + ' (want 3,2,w:5,w:s,2|21|q4, same as a full compile)');
      fs.writeFileSync(a, fs.readFileSync(a, 'utf8').replace('{ return x * 2; }', '{ return x * 3; }'));
      const r2 = await compile(project);
      expect(r2.ok && !r2.hot && /as a delegate/.test(compileSummary(r2).join(' ')), 'generic method used as a delegate: want a full compile with the reason: ' + compileSummary(r2).join(' | '));
      return r.ms + ' ms · delegate use -> full compile';
    } finally {
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('auto-apply (like HMR): with the watcher on, a saved edit runs without any call; compile afterwards answers "same" right away', async () => {
    const a = path.join(dir, 'SelfTestAuto.cs');
    const src = (k) => 'namespace BridgeSelfTest { public static class SelfTestAuto { public static int V() { return ' + k + '; } } }\n';
    try {
      fs.writeFileSync(a, src(1));
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      await flushHotSnapshots();
      let autoDone = null;
      expect(autoApply(project, { onResult: (r) => { if (r?.ok && ((r.patched ?? 0) > 0 || r.same)) autoDone?.(r); } }), 'could not watch the project folders');
      await sleep(300);
      const gotAuto = new Promise((resolve) => { autoDone = resolve; });
      fs.writeFileSync(a, src(2));
      const t0 = Date.now();
      let v = null;
      while (Date.now() - t0 < 8000) { await sleep(50); v = await ev('BridgeSelfTest.SelfTestAuto.V()').catch(() => null); if (v === '2') break; }
      const applied = Date.now() - t0;
      expect(v === '2', 'the saved edit did not run without a compile call (got ' + v + ')');
      await Promise.race([gotAuto, sleep(5000)]);
      const c = await compile(project);
      expect(c.ok && c.hot && c.same, 'compile after auto-apply should answer "same": ' + compileSummary(c).join(' | '));
      return 'new code running ' + applied + ' ms after the write (incl. eval polling) · compile ' + c.ms + ' ms (same)';
    } finally {
      stopAutoApply(project);
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // daemon giữ lượt quét thư mục và chỉ hỏi lại file watcher báo đổi (tools/hotpatch/ScanCache.cs): đổi tên / xóa cả thư mục (Windows chỉ
  // báo thư mục), sửa file trong thư mục vừa đổi tên, phải được thấy như khi quét đủ
  await step('scan cache: folder renamed / deleted and edits right after are seen (no stale "no change")', async () => {
    const d1 = path.join(dir, 'ScanDir1'), d2 = path.join(dir, 'ScanDir2');
    const src = (k) => 'namespace BridgeSelfTest { public static class SelfTestScan { public static int V() { return ' + k + '; } } }\n';
    try {
      fs.mkdirSync(d1, { recursive: true });
      fs.writeFileSync(path.join(d1, 'SelfTestScan.cs'), src(1));
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      const n0 = await compile(project);
      expect(n0.ok && !n0.compiled, 'setup: compile right after a full compile should change nothing: ' + compileSummary(n0).join(' | '));
      // đổi tên thư mục: file cũ biến mất, file mới xuất hiện -> Unity phải biên dịch lại (không được "không đổi")
      fs.renameSync(d1, d2);
      if (fs.existsSync(d1 + '.meta')) fs.renameSync(d1 + '.meta', d2 + '.meta');
      await sleep(200);
      const r1 = await compile(project, { wait: true });
      expect(r1.ok && r1.compiled, 'folder rename not seen (want a full compile): ' + compileSummary(r1).join(' | '));
      // sửa file trong thư mục vừa đổi tên -> vá nóng, giá trị mới
      fs.writeFileSync(path.join(d2, 'SelfTestScan.cs'), src(2));
      const r2 = await compile(project);
      expect(r2.ok && r2.hot && !r2.same, 'edit in the renamed folder not hot-patched: ' + compileSummary(r2).join(' | '));
      expect((await ev('BridgeSelfTest.SelfTestScan.V()')) === '2', 'value after editing in the renamed folder');
      // xóa cả thư mục -> biên dịch đủ, kiểu mất
      fs.rmSync(d2, { recursive: true, force: true });
      fs.rmSync(d2 + '.meta', { force: true });
      await sleep(200);
      const r3 = await compile(project, { wait: true });
      expect(r3.ok && r3.compiled, 'folder delete not seen (want a full compile): ' + compileSummary(r3).join(' | '));
      const gone = await ev('System.Type.GetType("BridgeSelfTest.SelfTestScan, Assembly-CSharp") == null');
      expect(gone === 'True', 'type still loaded after deleting its folder');
      return `rename -> full compile, edit -> hot ${r2.ms} ms, delete -> full compile`;
    } finally {
      for (const d of [d1, d2]) { fs.rmSync(d, { recursive: true, force: true }); fs.rmSync(d + '.meta', { force: true }); }
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('refactor: new class in an existing file and a renamed private field -> hot patch; renamed serialized field: with [FormerlySerializedAs] hot (value kept), without -> full compile', async () => {
    const a = path.join(dir, 'SelfTestRefactor.cs');
    try {
      fs.writeFileSync(a, 'namespace BridgeSelfTest { public class SelfTestCounter { private int count; public void Inc() { count++; } public int Get() => count; } }\n');
      await compile(project);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      fs.writeFileSync(a, 'namespace BridgeSelfTest { public class SelfTestCounter { private int total; public void Inc() { total += SelfTestStep.Size; } public int Get() => total; }\n' +
        '  public static class SelfTestStep { public static int Size => 5; } }\n');
      const r1 = await compile(project);
      expect(r1.ok && r1.hot && (r1.methods || []).some((m) => m.startsWith('+ type ')) && (r1.methods || []).some((m) => m.startsWith('- field ')),
        'new class in an existing file / renamed private field not hot-patched: ' + compileSummary(r1).join(' | '));
      const g = await ev('var c = new BridgeSelfTest.SelfTestCounter(); c.Inc(); c.Inc(); return c.Get();');
      expect(g === '10', 'counter after the patch: ' + g);
      // field serialize (public của MonoBehaviour) đổi tên kèm [FormerlySerializedAs]: vá nóng, object giữ giá trị cũ (Unity cũng chuyển dữ
      // liệu scene sang tên mới lúc biên dịch đủ); đổi tên KHÔNG kèm attribute: dữ liệu scene sẽ mất -> biên dịch đủ
      edit('public int frames;', '[UnityEngine.Serialization.FormerlySerializedAs("frames")] public int frameCount;');
      edit('void Update() { frames++; }', 'void Update() { frameCount++; }');
      const r2 = await compile(project);
      expect(r2.ok && r2.hot && (r2.hotWarnings || []).some((w) => /renamed: objects keep the old value/.test(w)), 'serialized rename with [FormerlySerializedAs] not hot-patched with the value kept: ' + compileSummary(r2).join(' | '));
      edit('[UnityEngine.Serialization.FormerlySerializedAs("frames")] public int frameCount;', 'public int frameTotal;');
      edit('void Update() { frameCount++; }', 'void Update() { frameTotal++; }');
      const r3 = await compile(project, { wait: true });
      expect(r3.ok && !r3.hot, 'renamed serialized field without [FormerlySerializedAs] was hot-patched (it must not be): ' + compileSummary(r3).join(' | '));
      return `refactor ${r1.ms} ms (hot) · [FormerlySerializedAs] rename hot ${r2.ms} ms · plain serialized rename -> full compile ${r3.ms} ms`;
    } finally {
      fs.rmSync(a, { force: true });
      fs.writeFileSync(target, source);
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('scenario: Play, wait for frames / condition, eval, headless shot, auto exit Play', async () => {
    // Panel đỏ 100x100 giữa Canvas Overlay (bước set + get): ảnh chụp chạy ẩn phải có điểm giữa màu đỏ
    const shot = path.join(project, 'Library', 'UnityLab', 'shots', 'selftest.png');
    fs.rmSync(shot, { force: true });
    // Console còn đúng 1 dòng lúc bắt đầu: vào Play Unity xóa Console, log mới lại rơi vào chỉ số 0, đọc theo chỉ số cũ thì mất
    await call(project, 'logs', { body: { limit: 1, clear: true }, timeoutMs: 10000 });
    await ev('Debug.Log("selftest: before scenario"); return 1;');
    const r = await scenario(project, [
      { play: { scene } },
      { eval: 'Debug.Log("selftest: log after entering Play"); return 1;' },
      { logs: 'log' },
      { wait: { frames: 5 } },
      { wait: { until: `${find}.frames > 3`, timeoutSec: 10 } },
      { eval: `${find}.Value()`, expect: '42' },
      // camera game nền xanh dưới canvas Overlay: ảnh phải có cả hai (URP từng đè mất hình camera bằng nền rác của camera chụp UI)
      { eval: 'var cam = new GameObject("selftest-cam").AddComponent<Camera>(); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.blue; return 1;' },
      { shot: { out: shot, w: 320, h: 240 } },
      { eval: `var t = new Texture2D(2, 2); t.LoadImage(System.IO.File.ReadAllBytes(@"${shot}")); var c = t.GetPixel(160, 120); var k = t.GetPixel(5, 5);
bool red = c.r > 0.9f && c.g < 0.1f && c.b < 0.1f, blue = k.b > 0.9f && k.r < 0.1f && k.g < 0.1f;
return t.width + "x" + t.height + " " + red + " " + blue + (red && blue ? "" : " center " + c + " corner " + k);`, expect: '320x240 True True' },
      { eval: 'Debug.LogError("selftest: intentional error in scenario"); return 1;' },
    ]);
    expect(r.ok, scenarioSummary(r).join(' | '));
    expect(r.steps.at(-1).action === 'stop (auto)' && r.steps.at(-1).ok, 'did not auto exit Play: ' + scenarioSummary(r).join(' | '));
    expect(r.shots.length === 1 && fs.existsSync(shot), 'no screenshot');
    expect(r.logs.some((e) => /intentional error in scenario/.test(e.message)), 'could not read the scenario Console error');
    expect(/log after entering Play/.test(r.steps.find((s) => s.action === 'logs')?.text || ''), 'logs step missed the log after Console was cleared on entering Play: ' + scenarioSummary(r).join(' | '));
    const st = await status(project, 5000);
    expect(st && !st.isPlaying, 'still in Play');
    // bước lỗi: dừng ngay, bước sau không chạy
    const bad = await scenario(project, [{ eval: '1 + 1', expect: '3' }, { eval: '5' }], { logs: 'none' });
    expect(!bad.ok && bad.steps.length === 1 && /expected "3", got "2"/.test(bad.steps[0].error), 'failed expect did not stop: ' + scenarioSummary(bad).join(' | '));
    const play = r.steps.find((s) => s.action === 'play');
    return `${r.ms} ms · enter Play ${play.ms} ms · ${r.steps.length} steps`;
  });
  await step('golden image: first run saves the reference, same image passes, a difference fails with a diff image', async () => {
    const golden = path.join(project, 'Library', 'UnityLab', 'shots', 'golden-selftest.png');
    fs.rmSync(golden, { force: true });
    const r = await scenario(project, [
      { play: { scene } },
      { shot: { w: 320, h: 240, golden } },
      { shot: { w: 320, h: 240, golden } },
      { set: { path: 'Canvas/Panel', values: { color: [0, 1, 0, 1] } } }, // đang Play: chỉ sửa object đang chạy
      { shot: { w: 320, h: 240, golden } },
    ], { stopOnError: false, logs: 'none' });
    const t = (i) => (r.steps[i].text || '') + ' ' + (r.steps[i].error || '');
    expect(r.steps[1].ok && /saved as the reference image/.test(t(1)), 'first shot: ' + t(1));
    expect(r.steps[2].ok && /identical to the reference/.test(t(2)), 'second shot: ' + t(2));
    expect(!r.steps[4].ok && /DIFFERS/.test(t(4)) && r.shots.some((x) => /\.diff\.png$/.test(x)), 'after color change: ' + t(4));
    return `diff: ${(/([0-9.]+)% of pixels differ/.exec(t(4)) || [])[1]}% · ${r.ms} ms`;
  });
  await step('edit: create, UI anchor, wire event, duplicate, move, component, delete; roll back on error; prefab', async () => {
    await stopPlay();
    const sceneFile = path.join(project, scene);
    const edit = (body) => call(project, 'edit', { body: { scene, ...body }, timeoutMs: 60000 });
    const t0 = Date.now();
    const r = await edit({ ops: [
      { op: 'create', path: 'EventSystem', components: ['EventSystem', 'StandaloneInputModule'] },
      { op: 'create', path: 'Canvas/Shop', components: ['Image'], values: { color: [0, 0, 1, 1] } },
      { op: 'anchor', path: 'Canvas/Shop', preset: 'top-stretch', size: [0, 300] },
      { op: 'create', path: 'Canvas/Shop/Buy', components: ['Image', 'Button'] },
      { op: 'anchor', path: 'Canvas/Shop/Buy', preset: 'center', size: [200, 80] },
      { op: 'listen', path: 'Canvas/Shop/Buy', target: 'Target', method: 'Click' },
      { op: 'listen', path: 'Canvas/Shop/Buy', event: 'onClick', target: 'Target', component: 'SelfTestTarget', method: 'Add', arg: 5 },
      { op: 'duplicate', path: 'Canvas/Shop/Buy', name: 'Buy2' },
      { op: 'move', path: 'Canvas/Shop/Buy2', parent: 'Canvas', index: 0, name: 'BuyTop' },
      { op: 'add', path: 'Canvas/BuyTop', component: 'Outline', values: { effectDistance: [3, -3] } },
      { op: 'remove', path: 'Canvas/BuyTop', component: 'Outline' },
      { op: 'delete', path: 'Canvas/BuyTop' },
    ] });
    const ms = Date.now() - t0;
    expect(r.ok, 'edit failed: ' + editSummary(r).join(' | '));
    expect(r.changes.length === 12 && r.created.includes('Canvas/Shop/Buy') && /saved/.test(r.saved), editSummary(r).join(' | '));
    const check = await ev(`var b = GameObject.Find("Canvas/Shop/Buy").GetComponent<UnityEngine.UI.Button>(); var s = (RectTransform)GameObject.Find("Canvas/Shop").transform;
var k = (RectTransform)b.transform;
return b.onClick.GetPersistentEventCount() + " " + b.onClick.GetPersistentMethodName(0) + " " + b.onClick.GetPersistentMethodName(1) + " | " + s.anchorMin + s.anchorMax + s.pivot + s.sizeDelta
  + " | " + k.sizeDelta + " | " + (GameObject.Find("Canvas/BuyTop") == null) + " " + (GameObject.Find("EventSystem") != null);`);
    expect(check === '2 Click Add | (0.00, 1.00)(1.00, 1.00)(0.50, 1.00)(0.00, 300.00) | (200.00, 80.00) | True True', 'after edit: ' + check);
    const yaml = fs.readFileSync(sceneFile, 'utf8');
    expect(/m_MethodName: Click/.test(yaml) && /m_MethodName: Add/.test(yaml) && /m_IntArgument: 5/.test(yaml), 'scene did not save the listeners');
    await sleep(300); // Undo ghi ở cuối khung hình: không được làm scene bẩn lại sau khi lưu
    expect((await ev('SceneManager.GetActiveScene().isDirty')) === 'False', 'scene dirty again after save');

    // lỗi ở bước 3: hoàn tác cả lệnh, file scene không đổi
    const bad = await edit({ ops: [
      { op: 'create', path: 'Canvas/Temp', components: ['Image'] },
      { op: 'set', path: 'Canvas/Shop', values: { color: '#FF0000' } },
      { op: 'delete', path: 'Canvas/NoSuch' },
    ] });
    expect(bad.ok === false && /step 3/.test(bad.error) && bad.rolledBack && bad.done.length === 2, 'failing command: ' + editSummary(bad).join(' | '));
    const after = await ev('(GameObject.Find("Canvas/Temp") == null) + " " + GameObject.Find("Canvas/Shop").GetComponent<UnityEngine.UI.Image>().color + " " + SceneManager.GetActiveScene().isDirty');
    expect(after === 'True RGBA(0.000, 0.000, 1.000, 1.000) False', 'not rolled back: ' + after);
    expect(fs.readFileSync(sceneFile, 'utf8') === yaml, 'scene file changed after the failing command');

    // listener đã lưu chạy khi bấm lúc Play: Click (+1) rồi Add(5)
    const sc = await scenario(project, [{ play: { scene } }, { click: 'Canvas/Shop/Buy' }, { eval: `${find}.clicks`, expect: '6' }], { logs: 'none' });
    expect(sc.ok, scenarioSummary(sc).join(' | '));

    // prefab: tạo, sửa trong prefab (bỏ tên gốc trong đường dẫn), đặt vào scene, giữ liên kết prefab
    const prefab = 'Assets/__BridgeSelfTest/Item.prefab';
    await ev(`var g = new GameObject("Item", typeof(RectTransform)); PrefabUtility.SaveAsPrefabAsset(g, "${prefab}"); Object.DestroyImmediate(g); return 1;`);
    const pr = await call(project, 'edit', { body: { prefab, ops: [
      { op: 'create', path: 'Icon', components: ['Image'] },
      { op: 'anchor', path: 'Icon', preset: 'left', size: [64, 64], pos: [10, 0] },
    ] }, timeoutMs: 60000 });
    expect(pr.ok && /saved .*Item\.prefab/.test(pr.saved), 'edit prefab: ' + editSummary(pr).join(' | '));
    const inst = await edit({ ops: [{ op: 'instantiate', prefab, parent: 'Canvas/Shop', name: 'Item1' }] });
    expect(inst.ok, 'instantiate: ' + editSummary(inst).join(' | '));
    const linked = await ev('var g = GameObject.Find("Canvas/Shop/Item1"); return PrefabUtility.IsPartOfPrefabInstance(g) + " " + g.transform.Find("Icon").GetComponent<RectTransform>().anchoredPosition;');
    expect(linked === 'True (10.00, 0.00)', 'prefab instance: ' + linked);
    return `${ms} ms for 12 operations`;
  });
  await step('edit scene builder: newScene + buildSettings, primitive (with/without collider), Camera set, Text default font, cross-refs, rollback', async () => {
    await stopPlay();
    const builtScene = 'Assets/__BridgeSelfTest/BuiltScene.unity';
    const badScene = 'Assets/__BridgeSelfTest/BadBuiltScene.unity';
    const bsAsset = path.join(project, 'ProjectSettings', 'EditorBuildSettings.asset');
    const origBs = fs.existsSync(bsAsset) ? fs.readFileSync(bsAsset) : null;
    try {
      const t0 = Date.now();
      const r = await call(project, 'edit', { body: {
        scene: builtScene,
        newScene: true,
        buildSettings: true,
        ops: [
          { op: 'set', path: 'Main Camera', values: { orthographic: true, size: 8, position: [0, 0, -10], clearFlags: 'SolidColor', backgroundColor: [0.2, 0.2, 0.27] } },
          { op: 'create', path: 'Player', primitive: 'Cube', collider: false, values: { position: [0, -4.5, 0] } },
          { op: 'create', path: 'Rock', primitive: 'Sphere', values: { position: [1, 2, 0] } },
          { op: 'create', path: 'Canvas', components: ['Canvas', 'CanvasScaler', 'GraphicRaycaster'], values: { renderMode: 'ScreenSpaceOverlay', uiScaleMode: 'ScaleWithScreenSize', referenceResolution: [540, 960] } },
          { op: 'create', path: 'Canvas/Score', components: ['Text'], anchor: { preset: 'top-left', pos: [20, -20], size: [300, 50] }, values: { fontSize: 36, text: 'Score 0', color: [1, 1, 1, 1] } },
          { op: 'create', path: 'Canvas/Over', components: ['Image', 'Button'], anchor: 'stretch', values: { color: [0, 0, 0, 0.6], targetGraphic: 'go:Canvas/Score', active: false } },
          { op: 'create', path: 'Canvas/Over/Label', components: ['Text'], values: { sizeDelta: [400, 80], fontSize: 48, text: 'GAME OVER', alignment: 'MiddleCenter', color: [1, 1, 1, 1] } },
        ],
      }, timeoutMs: 60000 });
      const ms = Date.now() - t0;
      expect(r.ok && /saved .*BuiltScene\.unity.*Build Settings/.test(r.saved), 'scene builder failed: ' + editSummary(r).join(' | '));
      const check = await ev(`
        var cam = Camera.main;
        var pl = GameObject.Find("Player");
        var rk = GameObject.Find("Rock");
        var sc = GameObject.Find("Canvas/Score").GetComponent<UnityEngine.UI.Text>();
        var cv = GameObject.Find("Canvas");
        var ov = cv.transform.Find("Over").gameObject;
        var lb = ov.transform.Find("Label").GetComponent<UnityEngine.UI.Text>();
        var inBs = EditorBuildSettings.scenes.Any(s => s.path == "${builtScene}" && s.enabled);
        return cam.orthographic + " " + cam.orthographicSize + " " + cam.clearFlags + " " + Mathf.RoundToInt(cam.backgroundColor.b * 100)
          + " | " + (pl.GetComponent<Collider>() == null) + " " + (pl.GetComponent<MeshFilter>() != null) + " " + pl.transform.position.y
          + " | " + (rk.GetComponent<SphereCollider>() != null)
          + " | " + cv.GetComponent<Canvas>().renderMode + " " + (sc.font != null) + " " + sc.fontSize + " " + sc.text
          + " | " + ov.activeSelf + " " + (ov.GetComponent<UnityEngine.UI.Button>().targetGraphic == sc) + " " + (lb.font != null) + " " + lb.alignment
          + " | " + inBs;`);
      expect(check === 'True 8 SolidColor 27 | True True -4.5 | True | ScreenSpaceOverlay True 36 Score 0 | False True True MiddleCenter | True', 'scene check: ' + check);

      // newScene lỗi ở bước giữa: không ghi file mới, khôi phục lại BuiltScene đang mở
      const fail = await call(project, 'edit', { body: {
        scene: badScene,
        newScene: 'empty',
        ops: [
          { op: 'create', path: 'TempCube', primitive: 'Cube' },
          { op: 'create', path: 'BadPrim', primitive: 'NotAShape' },
        ],
      }, timeoutMs: 60000 });
      expect(fail.ok === false && fail.rolledBack && !fs.existsSync(path.join(project, badScene)), 'rollback failed: ' + JSON.stringify(fail));
      expect((await ev('SceneManager.GetActiveScene().path')) === builtScene, 'previous scene not restored');
      return `${ms} ms (newScene + 7 ops)`;
    } finally {
      await ev(`
        if (System.IO.File.Exists("${scene}")) EditorSceneManager.OpenScene("${scene}", OpenSceneMode.Single);
        AssetDatabase.DeleteAsset("${builtScene}");
        AssetDatabase.DeleteAsset("${badScene}");
        EditorBuildSettings.scenes = EditorBuildSettings.scenes.Where(s => s.path != "${builtScene}" && s.path != "${badScene}").ToArray();
        return 1;`);
      if (origBs) fs.writeFileSync(bsAsset, origBs);
    }
  });
  await step('input / time: tap, drag, scroll via EventSystem when headless; pause, step, timeScale', async () => {
    await stopPlay();
    // Canvas của scene thử chưa có GraphicRaycaster (UI không nhận chuột); thẻ kéo thử ở dưới trái tâm
    const prep = await call(project, 'edit', { body: { scene, ops: [
      { op: 'add', path: 'Canvas', component: 'GraphicRaycaster' },
      // prefab con Item1 (bước edit) nằm đè lên nút Buy: Icon không nhận chuột để tap trúng nút
      { op: 'set', path: 'Canvas/Shop/Item1/Icon', values: { raycastTarget: false } },
      { op: 'create', path: 'Canvas/Card', components: ['Image', 'SelfTestDrag'] },
      { op: 'anchor', path: 'Canvas/Card', preset: 'center', size: [80, 80], pos: [-100, -150] },
    ] }, timeoutMs: 60000 });
    expect(prep.ok, 'setup: ' + editSummary(prep).join(' | '));
    const card = 'Object.FindObjectOfType<BridgeSelfTest.SelfTestDrag>()';
    const r = await scenario(project, [
      { play: { scene } },
      { tap: 'Canvas/Shop/Buy' },
      { eval: `${find}.clicks`, expect: '6' },
      { drag: { from: 'Canvas/Card', to: { path: 'Canvas/Card', offset: [150, 0] }, frames: 8 } },
      { scroll: { at: 'Canvas/Card', delta: [0, -2] } },
      { eval: `var d = ${card}; return d.begins + " " + (d.drags >= 8) + " " + d.ends + " " + d.scrolls + " " + Mathf.RoundToInt(d.transform.position.x);`, expect: '1 True 1 1 370' },
      { time: { pause: true } },
      { eval: 'Time.frameCount' },
      { time: { step: 3 } },
      { eval: 'Time.frameCount + " " + EditorApplication.isPaused' },
      { time: { pause: false, scale: 0.5 } },
      { eval: 'Time.timeScale', expect: '0.5' },
    ], { logs: 'error' });
    expect(r.ok, scenarioSummary(r).join(' | '));
    const f0 = Number(r.steps[7].text.trim()), [f1, paused] = r.steps[9].text.trim().split(' ');
    expect(Number(f1) === f0 + 3 && paused === 'True', `step 3: ${f0} -> ${f1} (Pause ${paused})`);
    expect(/Canvas\/Shop\/Buy/.test(r.steps[1].text), 'tap missed the button: ' + r.steps[1].text);
    return `${r.ms} ms · tap ${r.steps[1].ms} ms · drag ${r.steps[3].ms} ms`;
  });
  await step('refs: who uses script / prefab (no Unity needed)', async () => {
    // scene thử đã lưu (bước edit): component SelfTestTarget trên "Target", prefab con Item1 từ Item.prefab
    const t0 = Date.now();
    const a = refs(project, { target: 'SelfTestTarget' });
    const hit = a.items.find((x) => x.path === scene);
    expect(hit && hit.objects.some((o) => /^Target \(MonoBehaviour\)/.test(o)), 'SelfTestTarget: ' + refsSummary(a).join(' | '));
    const b = refs(project, { target: 'Assets/__BridgeSelfTest/Item.prefab' });
    expect(b.items.some((x) => x.path === scene && x.objects.some((o) => /prefab instance/.test(o))), 'Item.prefab: ' + refsSummary(b).join(' | '));
    const c = refs(project, { target: scene, mode: 'uses' });
    expect(c.items.some((x) => x.path === 'Assets/__BridgeSelfTest/SelfTestTarget.cs') && c.items.some((x) => x.path === 'Assets/__BridgeSelfTest/Item.prefab'), 'scene uses: ' + refsSummary(c).join(' | '));
    return `${Date.now() - t0} ms for 3 queries · index ${a.index.files} files`;
  });
  await step('asset: createAsset (ScriptableObject, Material), get / set / tree; failing command deletes new assets', async () => {
    const data = 'Assets/__BridgeSelfTest/Data/Shop.asset', mat = 'Assets/__BridgeSelfTest/Data/Red.mat';
    const t0 = Date.now();
    const c = await call(project, 'edit', { body: { ops: [
      { op: 'createAsset', path: data, type: 'SelfTestData', values: { coins: 42, title: 'Shop' } },
      { op: 'createAsset', path: mat, type: 'Material', shader: 'Unlit/Color', values: { _Color: [1, 0, 0, 1] } },
    ] }, timeoutMs: 60000 });
    expect(c.ok && c.assets.length === 2, 'createAsset: ' + editSummary(c).join(' | '));
    const g = await call(project, 'get', { body: { asset: data }, timeoutMs: 30000 });
    expect(g.ok && /coins = 42/.test(g.text) && /title = "Shop"/.test(g.text), 'get asset: ' + (g.text || g.error));
    const s1 = await call(project, 'set', { body: { asset: data, values: { coins: 7, tint: '#00FF00FF' } }, timeoutMs: 30000 });
    expect(s1.ok && /saved/.test(s1.saved) && /coins: 7/.test(fs.readFileSync(path.join(project, data), 'utf8')), 'set asset: ' + JSON.stringify(s1));
    const s2 = await call(project, 'set', { body: { asset: mat, values: { _Color: '#0000FFFF' } }, timeoutMs: 30000 });
    const gm = await call(project, 'get', { body: { asset: mat }, timeoutMs: 30000 });
    expect(s2.ok && /shader = "Unlit\/Color"/.test(gm.text) && /_Color = \[0, 0, 1, 1\]/.test(gm.text), 'material: ' + JSON.stringify(s2) + ' | ' + gm.text);
    expect(/_Color: \{r: 0, g: 0, b: 1, a: 1\}/.test(fs.readFileSync(path.join(project, mat), 'utf8')), 'material did not save the new color');
    const tr = await call(project, 'tree', { body: { asset: 'Assets/__BridgeSelfTest/Data' }, timeoutMs: 30000 });
    expect(/Shop\.asset {2}\[SelfTestData\]/.test(tr.text) && /Red\.mat {2}\[Material\]/.test(tr.text), 'folder tree: ' + tr.text);
    // lỗi ở bước 3: asset + thư mục vừa tạo bị xóa, giá trị đã sửa trả lại
    const bad = await call(project, 'edit', { body: { ops: [
      { op: 'createAsset', path: 'Assets/__BridgeSelfTest/Data2/Temp.asset', type: 'SelfTestData' },
      { op: 'set', asset: data, values: { coins: 99 } },
      { op: 'set', asset: data, values: { noSuchField: 1 } },
    ] }, timeoutMs: 60000 });
    expect(bad.ok === false && /step 3/.test(bad.error), 'failing command: ' + editSummary(bad).join(' | '));
    expect(!fs.existsSync(path.join(project, 'Assets/__BridgeSelfTest/Data2')), 'newly created Data2 folder not deleted');
    const back = await call(project, 'get', { body: { asset: data, props: ['coins'] }, timeoutMs: 30000 });
    expect(/coins = 7/.test(back.text) && /coins: 7/.test(fs.readFileSync(path.join(project, data), 'utf8')), 'coins not back to 7: ' + back.text);
    return `${Date.now() - t0} ms`;
  });
  // gamesize đổi Screen cho cả phiên Unity (bước input tính theo cỡ mặc định 640x480): để gần cuối
  await step('gamesize: Screen follows in a few frames, shared GameViewSizes.asset unchanged after cleanup', async () => {
    const prefs = path.join(process.env.APPDATA || '', 'Unity', 'Editor-5.x', 'Preferences', 'GameViewSizes.asset');
    const before = fs.existsSync(prefs) ? fs.readFileSync(prefs) : null;
    const out = [];
    for (const [w, h] of [[720, 1280], [1080, 1920], [720, 1280]]) {
      const r = await runCmd(project, 'gamesize', { w, h });
      expect(r.ok !== false, 'gamesize: ' + (r.error || r.text));
      out.push(r.text.replace(/^.*· /, ''));
    }
    await ev('PsAssistant.UI.Editor.GameSizeCleanup.Cleanup(); return 1;');
    if (before) expect(Buffer.compare(before, fs.readFileSync(prefs)) === 0, 'GameViewSizes.asset differs after cleanup');
    return out.join(' · ');
  });
  // --worker: Editor phụ import từ đầu (Editor chính đang mở nên không chép Library được), lâu hơn các bước khác nên không chạy mặc định
  if (args.worker) await step('worker: second headless Editor sharing Assets, scenario in parallel with the main one, saving refused, removed', async () => {
    await stopPlay();
    const w = await workerUp(project, 'selftest', { importFresh: true });
    const c = await compile(w.path);
    expect(c.ok, 'compile in worker: ' + compileSummary(c).join(' '));
    const steps = [{ play: { scene } }, { wait: { frames: 10 } }, { eval: `${find} != null`, expect: 'True' }];
    const t = Date.now();
    const [a, b] = await Promise.all([scenario(project, steps, { logs: 'none' }), scenario(w.path, steps, { logs: 'none' })]);
    const par = Date.now() - t;
    expect(a.ok, 'main: ' + scenarioSummary(a).join(' | '));
    expect(b.ok, 'worker: ' + scenarioSummary(b).join(' | '));
    const blocked = await call(w.path, 'edit', { body: { scene, ops: [{ op: 'create', path: 'WorkerX' }] }, timeoutMs: 30000 }).then(() => null, (e) => e.message);
    expect(/is a worker of/.test(blocked || ''), 'saving edit was not refused in the worker');
    const rm = await workerRemove(project, 'selftest');
    expect(rm.ok, rm.note);
    expect(fs.existsSync(path.join(project, 'Assets', 'UnityLab')), 'source Assets damaged after removing the worker');
    return `up ${Math.round(w.ms / 1000)} s (Library: ${w.library}) · both scenarios at once ${par} ms (main ${a.ms}, worker ${b.ms})`;
  });
  await step('parity 13: per-method results with lifecycle notes (Awake already ran, running coroutines keep the old code, lambdas patched in place, deferred changes with reasons)', async () => {
    const a = path.join(dir, 'SelfTestR13.cs');
    const v1 = 'namespace BridgeSelfTest { public class SelfTestR13 : UnityEngine.MonoBehaviour { public int keep = 5; void Awake() { keep = 1; } ' +
      'System.Collections.IEnumerator Loop() { yield return null; } public void Reg() { System.Action x = () => keep++; R13Hub.A = x; } public int V() { return 1; } }\n' +
      '  public static class R13Hub { public static System.Action A; } }\n';
    try {
      fs.writeFileSync(a, v1);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      await ev('new GameObject("r13").AddComponent<BridgeSelfTest.SelfTestR13>().Reg(); return 1;');
      fs.writeFileSync(a, v1.replace('keep = 1;', 'keep = 2;').replace('yield return null;', 'yield return null; yield return null;')
        .replace('() => keep++', '() => keep += 2').replace('return 1;', 'return 2;').replace('public int V()', 'public int W() => 3; public int V()')
        .replace('public int keep = 5;', 'public long keep = 5;'));
      const r = await compile(project);
      const res = r.results || r.partial?.results || [];
      const get = (n, st) => res.find((m) => m.name.endsWith(n) && m.status === st);
      const text = compileSummary(r).join('\n');
      expect(r.partial && get('::Awake', 'patched')?.lifecycle && get('::Loop', 'patched')?.coroutine && get('::Reg lambda', 'lambda') && get('::W', 'new') &&
        get('::keep (field)', 'deferred')?.notes?.length && /Unity already called it/.test(text) && /coroutines \/ async calls already running/.test(text),
        'per-method results: ' + text);
      return `${res.length} entries`;
    } finally {
      await stopPlay();
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // Dòng 11: "Hot reload on save" (người dùng Editor có giao diện): lưu .cs -> code mới chạy, không ai gọi compile; Auto Refresh chỉ tắt trong
  // Editor này (bộ đếm DisallowAutoRefresh), EditorPrefs dùng chung giữa các Editor không đổi; tắt tùy chọn -> tiến trình watch thoát
  await step('parity 11: hot reload on save (GUI Editor option): a saved script runs without any compile call; Auto Refresh paused only in this Editor (shared EditorPrefs unchanged), restored when turned off', async () => {
    await stopPlay();
    const a = path.join(dir, 'SelfTestR11.cs');
    const src = (v) => 'namespace BridgeSelfTest { public static class SelfTestR11 { public static int V() => ' + v + '; } }\n';
    const lock = path.join(project, 'Library', 'UnityLab', 'watch.json');
    const prefs = 'UnityEditor.EditorPrefs.GetInt("kAutoRefreshMode", -1) + "/" + UnityEditor.EditorPrefs.GetBool("kAutoRefresh", true)';
    try {
      fs.writeFileSync(a, src(1));
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      const before = await ev(prefs);
      await ev('UnityEditor.SessionState.SetBool("UnityLab.HotOnSave.AllowBatch", true); UnityLab.HotOnSave.Set(true); return 1;');
      for (let i = 0; i < 80 && !fs.existsSync(lock); i++) await sleep(250);
      expect(fs.existsSync(lock), 'the watcher did not start (no Library/UnityLab/watch.json)');
      expect(await ev('UnityLab.HotOnSave.AutoRefreshHeld') === 'True', 'Auto Refresh is not paused');
      await sleep(500);
      const t0 = Date.now();
      fs.writeFileSync(a, src(2));
      let v = '';
      for (let i = 0; i < 100 && v !== '2'; i++) { await sleep(100); v = await ev('BridgeSelfTest.SelfTestR11.V()'); }
      expect(v === '2', `saved edit not running after ${Date.now() - t0} ms (got ${v})`);
      const ms = Date.now() - t0;
      expect(await ev(prefs) === before, 'shared EditorPrefs (kAutoRefresh / kAutoRefreshMode) changed');
      await ev('UnityLab.HotOnSave.Set(false); return 1;');
      for (let i = 0; i < 40 && fs.existsSync(lock); i++) await sleep(250);
      expect(!fs.existsSync(lock), 'watcher still registered after turning the option off');
      expect(await ev('UnityLab.HotOnSave.AutoRefreshHeld') === 'False', 'Auto Refresh not restored');
      return `saved edit ran after ${ms} ms (incl. eval polling)`;
    } finally {
      await ev('UnityLab.HotOnSave.Set(false); UnityEditor.SessionState.SetBool("UnityLab.HotOnSave.AllowBatch", false); return 1;').catch(() => {});
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // Dòng 16: Multiplayer Play Mode. Người chơi ảo (clone, tiến trình Unity riêng ở Library/VP/<id>) chạy cùng code đã vá với Editor chính:
  // bản vá tới clone ngay (kết quả có "clones"), clone nạp lại domain / vào Play theo Editor chính / bị tắt rồi mở lại vẫn chạy code mới.
  // Chỉ chạy khi project có gói com.unity.multiplayer.playmode (clone mở một cửa sổ Unity); không có thì ghi SKIPPED.
  await step('parity 16: Multiplayer Play Mode: hot patches reach the virtual player clones, also after a clone domain reload, in Play, and in a clone relaunched later', async () => {
    const manifest = readJson(path.join(project, 'Packages', 'manifest.json'), {});
    if (!manifest.dependencies?.['com.unity.multiplayer.playmode']) return 'SKIPPED: the project has no com.unity.multiplayer.playmode package';
    await stopPlay();
    const a = path.join(dir, 'SelfTestR16.cs');
    const src = (v) => 'namespace BridgeSelfTest { public static class SelfTestR16 { public static int V() { return ' + v + '; } }' +
      ' public class SelfTestR16Msg : UnityEngine.MonoBehaviour { public int ups;' + (v > 1 ? ' void Update() { ups++; }' : '') + ' } }\n';
    const player = (verb) => `var asm = AppDomain.CurrentDomain.GetAssemblies().First(x => x.GetName().Name == "UnityEditor.MultiplayerModule");
var F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
var p2 = asm.GetType("Unity.Multiplayer.PlayMode.Editor.MultiplayerPlaymode").GetProperty("PlayerTwo", F).GetValue(null);
var t = p2.GetType();
${verb ? `var m = t.GetMethod("${verb}", F); var args = m.GetParameters().Length == 2 ? new object[] { null, null } : new object[] { null }; if (!(bool)m.Invoke(p2, args)) return "failed: " + args[0];` : ''}
return t.GetProperty("PlayerState", F).GetValue(p2).ToString();`;
    const clonesDir = path.join(project, 'Library', 'UnityLab', 'clones');
    const cloneId = () => {
      for (const id of fs.existsSync(clonesDir) ? fs.readdirSync(clonesDir) : []) {
        const info = readJson(path.join(clonesDir, id, 'bridge.json'), null);
        try { if (info && process.kill(info.processId, 0)) return id; } catch (e) { debugSwallow('selftest.mppmCloneAlive', e); }
      }
      return null;
    };
    const evc = async (code) => { const id = cloneId(); if (!id) return 'no clone'; const r = await evaluate(path.join(project, 'Library', 'VP', id), code).catch((e) => ({ ok: false, error: e.message })); return r.ok ? String(r.result) : 'ERR ' + (r.error || (r.errors || []).join(' | ')); };
    const waitClone = async (want, ms = 180000) => { const t0 = Date.now(); let v; while (Date.now() - t0 < ms) { v = await evc('BridgeSelfTest.SelfTestR16.V()'); if (v === want) return v; await sleep(1000); } return v; };
    const wasActive = /^(Launching|Launched)$/.test(String(await ev(player(null))));
    const out = [];
    try {
      fs.writeFileSync(a, src(1));
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      if (!cloneId()) { const st = await ev(player('Activate')); expect(!st.startsWith('failed'), 'could not activate Player 2: ' + st); }
      let v = await waitClone('1');
      expect(v === '1', `the clone did not come up with the compiled code (got ${v})`);
      fs.writeFileSync(a, src(2));
      const c1 = await compile(project, {});
      expect(c1.ok && c1.hot, 'hot patch: ' + compileSummary(c1).join(' | '));
      expect(c1.clones?.length && c1.clones.every((c) => c.ok !== false && !c.failed?.length), 'patch result has no successful clone entry: ' + JSON.stringify(c1.clones));
      v = await evc('BridgeSelfTest.SelfTestR16.V()');
      expect(v === '2', `the clone runs ${v} after the hot patch (main Editor: ${await ev('BridgeSelfTest.SelfTestR16.V()')})`);
      out.push(`patched in ${c1.ms} ms incl. clone`);
      // clone nạp lại domain: áp lại bản vá đã lưu của Editor chính
      const id = cloneId();
      const s0 = await status(path.join(project, 'Library', 'VP', id), 5000);
      await evc('UnityEditor.EditorUtility.RequestScriptReload(); return 1;');
      for (let i = 0; i < 240; i++) { await sleep(500); const s = await status(path.join(project, 'Library', 'VP', id), 3000); if (s && s.domain !== s0?.domain && !s.isCompiling) break; }
      v = await evc('BridgeSelfTest.SelfTestR16.V()');
      expect(v === '2', `after a clone domain reload the clone runs ${v}`);
      // vào Play ở Editor chính (clone vào Play theo)
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      v = await evc('UnityEngine.Application.isPlaying + ":" + BridgeSelfTest.SelfTestR16.V()');
      for (let i = 0; i < 60 && !v.startsWith('True'); i++) { await sleep(500); v = await evc('UnityEngine.Application.isPlaying + ":" + BridgeSelfTest.SelfTestR16.V()'); }
      expect(v === 'True:2', `in Play the clone says ${v} (want True:2)`);
      await stopPlay();
      // tắt rồi mở lại người chơi ảo (MPPM giết tiến trình clone): clone mới phải chạy code đã vá
      await ev(player('Deactivate'));
      for (let i = 0; i < 60 && cloneId(); i++) await sleep(1000);
      expect(!cloneId(), 'the clone did not stop');
      const st = await ev(player('Activate'));
      expect(!st.startsWith('failed'), 'could not activate Player 2 again: ' + st);
      v = await waitClone('2');
      expect(v === '2', `a clone launched after the patch runs ${v} (want 2)`);
      // clone mở sau khi đã vá thêm Update() (tiến trình mới, SessionState trống): đọc danh sách message từ file của Editor chính
      const p2 = await runCmd(project, 'play', { scene });
      expect(p2.ok !== false, 'play after relaunch: ' + (p2.error || p2.text));
      for (let i = 0; i < 60 && !(await evc('UnityEngine.Application.isPlaying')).startsWith('True'); i++) await sleep(500);
      await evc('var go = new UnityEngine.GameObject("selftest-r16-msg"); go.AddComponent<BridgeSelfTest.SelfTestR16Msg>(); return 1;');
      await sleep(600);
      const ups = await evc('var m = UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestR16Msg>(); return m == null ? -1 : m.ups;');
      expect(Number(ups) > 0, `a clone launched after adding Update() did not call Update in Play (got ups=${ups})`);
      await stopPlay();
      out.push('reload / Play / relaunch keep the patch + new messages');
      return out.join(' · ');
    } finally {
      await stopPlay();
      if (!wasActive) await ev(player('Deactivate')).catch(() => {});
      fs.rmSync(a, { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // Ngang Hot Reload (reports/parity-progress.md): mỗi dòng của bảng đối chiếu có ca thử vi sai (tools/difftest-cases.mjs): vá nóng rồi đo,
  // biên dịch đủ cùng mã nguồn rồi đo lại, phải giống hệt (hoặc khác mà kết quả vá cảnh báo rõ, ca khai báo diffOk). Chạy cả bộ một lần
  // (2 lần biên dịch đủ), mỗi dòng một bước báo kết quả.
  let parity = null;
  await step('difftest: parity cases (hot patch vs full compile on the same source)', async () => {
    await stopPlay();
    const { CASES } = await import('./difftest-cases.mjs');
    parity = await diffTest(project, CASES, {});
    const bad = parity.results.filter(diffBad);
    for (const l of diffSummary({ ...parity, results: bad })) if (bad.length) console.log('      ' + l); // chi tiết ca hỏng (dòng bước chỉ hiện dòng đầu)
    if (bad.length) console.log('      Editor code optimization now: ' + ((await status(project, 5000).catch(() => null))?.codeOptimization ?? '?'));
    expect(!bad.length, diffSummary({ ...parity, results: bad }).join('\n'));
    return `${parity.results.length} cases · hot ${parity.results.filter((x) => x.hot).length} · ${Math.round(parity.ms / 1000)} s`;
  });
  const PARITY_LINES = {
    1: 'lambdas registered before the patch (AddListener, +=, fields, closures) run the new code; unmatched ones are reported',
    5: 'partial class / struct across files (edit, add method / field, constructor), struct constructor, record body edits (record shape change -> full compile), new nested types in an old type',
    6: 'changed const / enum values / default parameter values: every use (other files, switch cases, consts computed from them, calls that omit the argument) runs the new value; enum names read at run time / attribute arguments -> full compile',
    7: 'operators / conversions / indexers / custom add-remove events: body edits and new ones run; access modifier changes hot; new == / implicit conversion, access change with a same-name member, new virtual, new interface -> full compile',
    8: 'new serialized fields show in the Inspector (read / write through the patch) and are copied by Instantiate; renamed fields keep their value ([FormerlySerializedAs] or one removed + one added of the same type)',
    9: 'changed static field / auto-property initializers (type without a static constructor): re-initialized with the new value, every use reads it; static constructor (already ran) -> full compile for that member, the rest is patched right away',
    15: 'Hot Reload silent bugs are correct or reported: const -> static readonly, generic method edits, lost IL weaving (line 14)',
    14: 'methods rewritten by an IL weaver / ILPostProcessor (found by comparing the DLL IL with the source) -> full compile for them, the rest is patched',
    12: 'full compile during Play: restartPlay stops Play, compiles, enters Play again and says the game state was lost; otherwise commands keep working while Unity defers the compile',
    3: 'partial apply: the patchable part runs right away (also in Play), the rest is listed with its reason and goes to a full compile',
    2: 'new Unity messages (Awake / OnEnable / OnDisable / OnDestroy by enabled state, triggers / collisions 2D + 3D, OnTransformParentChanged...) in Play, also for objects Instantiated later, after a domain reload; OnValidate / ScriptableObject messages -> full compile',
    17: 'declaration changes: method param rename in place, return type / async / static / unsafe & body-property type / accessor changes (compatible old entry points thunked & generation-chained, incompatible lambda / iterator / delegate callers full-compiled), generic class new instance & per-closed-type static fields / auto-props, layout-preserving type modifiers (partial, sealed, unsafe) + semantically verified partial-file moves',
  };
  for (const [line, what] of Object.entries(PARITY_LINES)) {
    await step(`parity ${line}: ${what}`, async () => {
      expect(parity, 'difftest did not run');
      const mine = parity.results.filter((x) => String(x.line) === line);
      expect(mine.length, 'no difftest case for this line');
      const bad = mine.filter(diffBad);
      expect(!bad.length, diffSummary({ ...parity, results: bad }).join('\n'));
      return mine.map((x) => `${x.name} ${x.hot ? 'hot' : x.partial ? 'partial' : 'full'}${x.allowed ? ' (warned)' : ''}`).join(', ');
    });
  }
  // Kiểm nhanh (QuickCheck) phải bắt ngay lỗi biên dịch ở file CHƯA sửa khi thêm `sealed` lên lớp đang có lớp kế thừa (CS0509)
  // hoặc bỏ setter của property đang bị gán ở file khác (CS0200), giống hệt biên dịch đủ mà không phải đợi Unity biên dịch
  await step('parity 17: adding sealed with an existing subclass in another file fails quick check (CS0509); removing a used setter fails quick check (CS0200)', async () => {
    await stopPlay();
    const baseFile = path.join(dir, 'SelfTestSealedBase.cs');
    const subFile = path.join(dir, 'SelfTestSealedSub.cs');
    const vBase = `namespace BridgeSelfTest {\n  public class SelfTestSealBase { public int Hp { get => _h; set => _h = value; } int _h = 1; }\n}\n`;
    const vSub = `namespace BridgeSelfTest {\n  public class SelfTestSealSub : SelfTestSealBase { public void Touch() { Hp = 5; } }\n}\n`;
    try {
      fs.writeFileSync(baseFile, vBase);
      fs.writeFileSync(subFile, vSub);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));

      // (a) Thêm sealed lên SelfTestSealBase trong khi SelfTestSealSub (file khác, không sửa) đang kế thừa -> kiểm nhanh báo CS0509
      fs.writeFileSync(baseFile, vBase.replace('public class SelfTestSealBase', 'public sealed class SelfTestSealBase'));
      const rSeal = await compile(project);
      expect(!rSeal.ok && rSeal.checked && (rSeal.errors || []).some((e) => e.includes('CS0509')),
        'expected quick check CS0509 when adding sealed with an unedited subclass: ' + compileSummary(rSeal).join(' | '));

      // (b) Trả lại class thường nhưng bỏ setter của Hp trong khi SelfTestSealSub.Touch() vẫn gán Hp = 5 -> kiểm nhanh báo CS0200
      fs.writeFileSync(baseFile, vBase.replace('public int Hp { get => _h; set => _h = value; }', 'public int Hp => _h;'));
      const rNoSet = await compile(project);
      expect(!rNoSet.ok && rNoSet.checked && (rNoSet.errors || []).some((e) => e.includes('CS0200')),
        'expected quick check CS0200 when removing a setter used by an unedited file: ' + compileSummary(rNoSet).join(' | '));

      // Khôi phục hợp lệ rồi vá nóng lại bình thường
      fs.writeFileSync(baseFile, vBase);
      const rBack = await compile(project);
      expect(rBack.ok, 'recover after quick-check errors: ' + compileSummary(rBack).join(' | '));
      return `CS0509 (${rSeal.ms} ms) · CS0200 (${rNoSet.ms} ms) caught by quick check`;
    } finally {
      fs.rmSync(baseFile, { force: true }); fs.rmSync(baseFile + '.meta', { force: true });
      fs.rmSync(subFile, { force: true }); fs.rmSync(subFile + '.meta', { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // C1 (REVIEW-2): Chuỗi thế hệ nối (__LabChain) và EvalPatched không được quay lại số nhỏ hơn khi daemon khởi động lại giữa phiên
  await step('parity 17: generation chain and eval survive hotpatch daemon kill and restart', async () => {
    await stopPlay();
    const restartFile = path.join(dir, 'SelfTestDaemonRestart.cs');
    const v0 = `namespace BridgeSelfTest {\n  public class SelfTestRestartHost {\n    public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();\n    public string log = "";\n    public void OnEnable() { onClick.AddListener(() => Spawn()); }\n    public void Spawn() { log += "V0;"; }\n  }\n  public static class SelfTestRestartHub {\n    public static SelfTestRestartHost H;\n    public static System.Func<bool> Gen1Wrap;\n    public static void Setup() { H = new SelfTestRestartHost(); H.OnEnable(); Gen1Wrap = null; }\n    public static string Click() { H.log = ""; H.onClick.Invoke(); bool w = Gen1Wrap != null && Gen1Wrap(); return H.log + w; }\n  }\n}\n`;
    const v1 = v0.replace(
      'public void Spawn() { log += "V0;"; }',
      'public bool Spawn() { log += "G1;"; return true; }\n    public void CaptureWrap() { SelfTestRestartHub.Gen1Wrap = this.Spawn; }\n    public int Bonus() => 11;',
    );
    const v2 = v1
      .replace('log += "G1;";', 'log += "G2;";')
      .replace('public int Bonus() => 11;', 'public int Bonus() => 22;');
    try {
      fs.writeFileSync(restartFile, v0);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      await ev('BridgeSelfTest.SelfTestRestartHub.Setup(); return 1;');
      // Nạp sẵn LabCodeEval1..LabCodeEval4 trong domain này trước khi kill daemon để nếu bộ đếm quay về 1..4 sau restart sẽ đụng tên ngay
      for (let w = 0; w < 3; w++) await ev('return ' + w + ';');

      fs.writeFileSync(restartFile, v1);
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'gen1 hot patch failed: ' + compileSummary(r1).join(' | '));
      await ev('BridgeSelfTest.SelfTestRestartHub.H.CaptureWrap(); return 1;');
      const out1 = await ev('BridgeSelfTest.SelfTestRestartHub.Click() + "|" + BridgeSelfTest.SelfTestRestartHub.H.Bonus()');
      expect(out1 === 'G1;G1;True|11', 'gen1 mismatch: ' + out1);

      const killDaemonAndWait = async (label) => {
        const info = readJson(path.join(dataDir(project), 'hotpatch.json'), null);
        expect(info?.pid > 0, `${label}: hotpatch.json missing daemon pid: ` + JSON.stringify(info));
        try { process.kill(info.pid); } catch (e) { debugSwallow('selftest.hotDaemon.kill', e); }
        for (let i = 0; i < 40; i++) {
          let alive = true;
          try { process.kill(info.pid, 0); } catch (e) { debugSwallow('selftest.hotDaemon.pollExit', e); alive = false; }
          if (!alive) break;
          await sleep(50);
        }
        return info.pid;
      };

      const pid1 = await killDaemonAndWait('daemon1');

      fs.writeFileSync(restartFile, v2);
      const r2 = await compile(project);
      expect(r2.ok && r2.hot, 'gen2 hot patch after daemon kill failed: ' + compileSummary(r2).join(' | '));
      const hpInfo2 = readJson(path.join(dataDir(project), 'hotpatch.json'), null);
      expect(hpInfo2?.pid > 0 && hpInfo2.pid !== pid1, `expected new daemon pid, got ${pid1} -> ${hpInfo2?.pid}`);
      const out2 = await ev('BridgeSelfTest.SelfTestRestartHub.Click() + "|" + BridgeSelfTest.SelfTestRestartHub.H.Bonus()');
      expect(out2 === 'G2;G2;True|22', `gen2 after daemon restart ran stale code: ${out2}`);

      // C3 + E4 bền vững qua daemon kill: kill daemon lần 2 rồi hoàn tác bool Spawn() -> void Spawn() khi Gen1Wrap còn giữ slot bool -> phải biên dịch đủ
      const pid2 = await killDaemonAndWait('daemon2');
      fs.writeFileSync(restartFile, v0);
      const r3 = await compile(project);
      expect(r3.ok && !r3.hot && /return type bool -> baseline void/i.test(r3.hotNote || ''),
        'expected full compile with bool->void revert reason after daemon kill, got: ' + JSON.stringify({ hot: r3.hot, note: r3.hotNote }));
      const hpInfo3 = readJson(path.join(dataDir(project), 'hotpatch.json'), null);
      expect(hpInfo3?.pid > 0 && hpInfo3.pid !== pid2, `expected 3rd daemon pid, got ${pid2} -> ${hpInfo3?.pid}`);
      await ev('BridgeSelfTest.SelfTestRestartHub.Setup(); return 1;');
      const out3 = await ev('BridgeSelfTest.SelfTestRestartHub.Click()');
      expect(out3 === 'V0;False', `after full-compile revert expected V0;False, got: ${out3}`);
      return `PID ${pid1} -> ${hpInfo2.pid} -> ${hpInfo3.pid} · ${out1} -> ${out2} -> full(${out3})`;
    } finally {
      fs.rmSync(restartFile, { force: true });
      fs.rmSync(restartFile + '.meta', { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // G1 + G3 (REVIEW-5): Vào Play có reload (fresh: true) không được xóa chain state / cờ Escaped; hoàn tác về V0 lúc đang Play phải báo lỗi rõ
  // (hoặc dừng Play -> xóa bản vá + nạp lại domain sạch -> vào Play lại khi có restartPlay: true)
  await step('parity 17: escaped chain slots survive Play domain reload (G1) and unadaptable V0 revert in Play reports / reloads cleanly (G3)', async () => {
    await stopPlay();
    const gFile = path.join(dir, 'SelfTestPlayChainG1G3.cs');
    const v0 = `namespace BridgeSelfTest {\n  public class SelfTestPlayChainHost {\n    public string log = "";\n    public void Bind() { log = "V0;"; }\n    public void Probe() { log += "P0;"; }\n  }\n  public static class SelfTestPlayChainHub {\n    public static SelfTestPlayChainHost H;\n    public static System.Action<int> OnHit;\n    public static System.Func<bool> ProbeFn;\n    public static void Setup() { H = new SelfTestPlayChainHost(); OnHit = null; ProbeFn = null; H.Bind(); }\n    public static string Fire(int d) { H.log = ""; OnHit?.Invoke(d); bool p = ProbeFn != null && ProbeFn(); return H.log + "|" + p; }\n  }\n}\n`;
    const v1 = v0
      .replace(
        'public void Bind() { log = "V0;"; }',
        'public void Hit(int d) { log += "H1:" + d + ";"; }\n    public void Bind() { SelfTestPlayChainHub.OnHit = Hit; SelfTestPlayChainHub.ProbeFn = Probe; }',
      )
      .replace('public void Probe() { log += "P0;"; }', 'public bool Probe() { log += "P1;"; return true; }');
    const v2 = v1
      .replace('public void Hit(int d) { log += "H1:" + d + ";"; }', 'public void Hit(int d, bool crit) { log += "H2:" + d + ":" + crit + ";"; }')
      .replace('SelfTestPlayChainHub.OnHit = Hit;', 'SelfTestPlayChainHub.OnHit = (x) => Hit(x, true);');
    try {
      fs.writeFileSync(gFile, v0);
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));

      // Lượt 1 (Edit mode): thêm Hit(int) + đổi void Probe() -> bool Probe(), cả hai đăng ký delegate thoát ra ngoài (Escaped = true)
      fs.writeFileSync(gFile, v1);
      const r1 = await compile(project);
      expect(r1.ok && r1.hot, 'v1 hot patch failed: ' + compileSummary(r1).join(' | '));

      // Vào Play kèm nạp lại domain (fresh: true): Unity Reapply lại bản vá v1 (cùng stamp)
      const pPlay = await runCmd(project, 'play', { scene, fresh: true });
      expect(pPlay.ok !== false, 'play fresh failed: ' + (pPlay.error || pPlay.text));
      await ev('BridgeSelfTest.SelfTestPlayChainHub.Setup(); return 1;');
      const fire1 = await ev('BridgeSelfTest.SelfTestPlayChainHub.Fire(7)');
      expect(fire1 === 'H1:7;P1;|True', 'after Play fresh Reapply expected H1:7;P1;|True, got: ' + fire1);

      // (a) G1: sau khi Play nạp lại domain, đổi chữ ký Hit(int) -> Hit(int, bool) PHẢI bị từ chối vá nóng (slot Escaped còn sống!)
      fs.writeFileSync(gFile, v2);
      const rG1 = await compile(project, { requireHot: true });
      expect(!rG1.ok && rG1.needsFullCompile && /previously hot-patched signature.*Hit/i.test(rG1.hotNote || ''),
        'G1: expected escaped Hit(int) slot to refuse hot patch after Play domain reload, got: ' + JSON.stringify({ ok: rG1.ok, hot: rG1.hot, note: rG1.hotNote }));

      // (b) G3 không có restartPlay: hoàn tác về v0 ngay lúc đang Play -> phải trả ok: false kèm lý do rõ thay vì báo ok giả
      fs.writeFileSync(gFile, v0);
      const rG3Refuse = await compile(project);
      expect(!rG3Refuse.ok && rG3Refuse.needsReload && (rG3Refuse.errors || []).some((e) => /reverting this needs a domain reload: stop Play/i.test(e)),
        'G3: expected ok: false with clear Play reload message when reverting to V0 in Play, got: ' + JSON.stringify(rG3Refuse));

      // (c) G3 có restartPlay: dừng Play -> xóa bản vá lưu đĩa + resetchain + RequestScriptCompilation -> vào Play lại trên đúng mã V0 gốc
      const rG3Restart = await compile(project, { restartPlay: true, wait: true });
      expect(rG3Restart.ok && rG3Restart.playRestarted && rG3Restart.reloaded,
        'G3: expected restartPlay V0 revert to reload cleanly and re-enter Play, got: ' + compileSummary(rG3Restart).join(' | '));
      const v0Check = await ev('var m = typeof(BridgeSelfTest.SelfTestPlayChainHost).GetMethod("Probe"); BridgeSelfTest.SelfTestPlayChainHub.Setup(); BridgeSelfTest.SelfTestPlayChainHub.H.Probe(); return m.ReturnType.Name + "|" + BridgeSelfTest.SelfTestPlayChainHub.H.log;');
      expect(v0Check === 'Void|V0;P0;', 'G3: after restartPlay V0 revert expected Void|V0;P0;, got: ' + v0Check);

      // (d) G1 hoàn tác về V0 ở Edit mode sau một vòng vào/thoát Play có reload vẫn từ chối vá nóng và nạp lại domain đúng như khi không Play
      await stopPlay();
      fs.writeFileSync(gFile, v1);
      const r1Again = await compile(project);
      expect(r1Again.ok && r1Again.hot, 'v1 again failed: ' + compileSummary(r1Again).join(' | '));
      const pPlay2 = await runCmd(project, 'play', { scene, fresh: true });
      expect(pPlay2.ok !== false, 'play2 fresh failed');
      await stopPlay();
      fs.writeFileSync(gFile, v0);
      const rEditRev = await compile(project);
      expect(rEditRev.ok && !rEditRev.hot && rEditRev.reloaded && /return type bool -> baseline void/i.test(rEditRev.hotNote || ''),
        'G1: expected Edit-mode V0 revert after Play reload to trigger reload with bool->void reason, got: ' + JSON.stringify({ hot: rEditRev.hot, reloaded: rEditRev.reloaded, note: rEditRev.hotNote }));
      return `G1 refused in Play · G3 Play error (${rG3Refuse.ms} ms) & restartPlay (${rG3Restart.ms} ms) · Edit revert (${rEditRev.ms} ms)`;
    } finally {
      await stopPlay().catch(() => {});
      fs.rmSync(gFile, { force: true });
      fs.rmSync(gFile + '.meta', { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  // (để cuối: bước này đổi chế độ biên dịch của cả Editor sang Release rồi trả lại)
  // Dòng 15: lỗi im lặng của Hot Reload phải đúng hoặc được báo. (a) sửa file trong lúc Unity đang biên dịch đủ (#260): code chạy cuối cùng
  // phải là mã nguồn mới nhất. (b) Editor ở Release: hàm ngắn đã bị JIT chép vào chỗ gọi -> không báo "đã vá" mà chạy code cũ
  await step('parity 15: edit while Unity is compiling ends on the newest source; Release Editor: an inlined method is never reported patched while running old code', async () => {
    await stopPlay();
    const a = path.join(dir, 'SelfTestR15.cs');
    const src = (v) => 'namespace BridgeSelfTest { public static class SelfTestR15 { public static int Tiny() => ' + v + '; public static int Caller() => Tiny() + Tiny(); public static int V() { return ' + v + '; } } }\n';
    const out = [];
    const r15ClogPath = path.join(dataDir(project), 'compile-log.jsonl');
    const savedR15Clog = fs.existsSync(r15ClogPath) ? fs.readFileSync(r15ClogPath) : null;
    try {
      fs.writeFileSync(a, src(1));
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok, 'setup: ' + compileSummary(c0).join(' | '));
      // (a) Unity bắt đầu biên dịch đủ bản 2, trong lúc đó sửa thành bản 3 và compile (vá nóng)
      fs.writeFileSync(a, src(2));
      await ev('UnityEditor.AssetDatabase.Refresh(); UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(); return 1;');
      fs.writeFileSync(a, src(3));
      const c1 = await compile(project);
      // chờ Unity yên (biên dịch / nạp domain xong), rồi một lần compile nữa như agent sẽ gọi: phải trả về bản 3 chạy thật
      for (let i = 0; i < 240; i++) { const st = await status(project, 3000).catch(() => null); if (st && !st.isCompiling) break; await sleep(250); }
      const v = await ev('BridgeSelfTest.SelfTestR15.V()');
      out.push(`during compile: ${c1.hot ? 'hot' : 'full'} -> ${v}`);
      if (v !== '3') {
        // không được im lặng: chạy bản cũ thì lần compile kế tiếp phải thấy mã nguồn khác DLL và đưa về bản 3
        const c2 = await compile(project);
        const v2 = await ev('BridgeSelfTest.SelfTestR15.V()');
        expect(v2 === '3', `after editing during a Unity compile the code runs ${v} and the next compile left ${v2} (${compileSummary(c2).join(' | ')})`);
        out.push('next compile -> 3');
      }
      // (b) Release: Caller() JIT xong (Tiny ngắn bị chép vào), sửa Tiny -> vá nóng phải chạy đúng hoặc biên dịch đủ
      fs.writeFileSync(a, src(3));
      await ev('UnityEditor.Compilation.CompilationPipeline.codeOptimization = UnityEditor.Compilation.CodeOptimization.Release; return 1;');
      const c3 = await compile(project, { hot: false, wait: true });
      expect(c3.ok, 'Release compile: ' + compileSummary(c3).join(' | '));
      await ev('BridgeSelfTest.SelfTestR15.Caller()');
      fs.writeFileSync(a, src(5));
      const c4 = await compile(project);
      const r = await ev('BridgeSelfTest.SelfTestR15.Caller()');
      expect(r === '10', `Release: Tiny edited to 5, Caller() returns ${r} after ${c4.hot ? 'a hot patch' : 'a full compile'}: ${compileSummary(c4).join(' | ')}`);
      out.push(`Release: ${c4.hot ? 'hot' : 'full compile (' + (c4.hotNote || '').slice(0, 60) + ')'}`);
      return out.join(' · ');
    } finally {
      // Đợi biên dịch nền (nếu có) xong, xóa file thử + Refresh trước rồi mới đặt lại Debug (đặt codeOptimization kích hoạt csc ngay; xóa file sau đó làm csc lỗi CS2001 và kẹt ở Release)
      for (let i = 0; i < 60; i++) {
        const st = await status(project, 3000).catch(() => null);
        if (st && !st.isCompiling && !st.isUpdating) break;
        await sleep(250);
      }
      fs.rmSync(a, { force: true });
      fs.rmSync(a + '.meta', { force: true });
      for (let i = 0; i < 40; i++) {
        const m = await ev('UnityEditor.AssetDatabase.Refresh(); UnityEditor.Compilation.CompilationPipeline.codeOptimization = UnityEditor.Compilation.CodeOptimization.Debug; return UnityEditor.Compilation.CompilationPipeline.codeOptimization.ToString();').catch(() => '');
        if (m === 'Debug') break;
        await sleep(500);
      }
      await compile(project, { hot: false, wait: true });
      try {
        if (savedR15Clog !== null) fs.writeFileSync(r15ClogPath, savedR15Clog);
        else fs.rmSync(r15ClogPath, { force: true });
      } catch {}
    }
  });
  await step('scenario / test auto-compile: edit + scenario in one call (hot, unchanged < 70 ms, error stops, full), test auto-compiles', async () => {
    try {
      await call(project, 'tree', { body: { scene }, timeoutMs: 30000 });
      fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => 77;'));
      const r1 = await scenario(project, [{ play: { scene } }, { eval: `${find}.Value()`, expect: '77' }], { logs: 'none' });
      expect(r1.ok && r1.steps[0].action === 'compile' && r1.steps[1].action === 'play' && r1.steps[2].action === 'eval', 'hot auto-compile: ' + scenarioSummary(r1).join(' | '));
      // không đổi gì kể từ lần compile gần nhất: không thêm bước compile, phí kiểm < 70 ms (cả trong cùng tiến trình lẫn CLI đọc last-applied.json)
      const tCheck = Date.now();
      const cSame = await compile(project, { wait: true, ifChanged: true });
      const checkMs = Date.now() - tCheck;
      expect(cSame.ok && cSame.unchanged && checkMs < 70, `unchanged check took ${checkMs} ms (want < 70 ms): ` + JSON.stringify(cSame));
      const r2 = await scenario(project, [{ eval: '1 + 1', expect: '2' }], { logs: 'none' });
      expect(r2.ok && r2.steps.length === 1 && r2.steps[0].action === 'eval', 'unchanged scenario added a compile step: ' + scenarioSummary(r2).join(' | '));
      const cliOut = execFileSync(process.execPath, [path.join(ROOT, 'tools', 'unitylab.mjs'), 'scenario', '--game', project,
        '--steps', '[{"eval":"1 + 1","expect":"2"}]', '--logs', 'none'], { encoding: 'utf8' });
      expect(/1\/1 steps passed/.test(cliOut) && !/\. compile/.test(cliOut), 'CLI unchanged scenario added a compile step: ' + cliOut.trim());
      // tự áp (autoApply, như ở MCP): file sửa được vá nóng trong nền trước khi gọi scenario / test -> lần gọi đầu vẫn in bước compile
      // ("hot-patched 1 method" + "applied when the file changed"), lần gọi thứ hai (cờ shown đã bật) mới bỏ qua không in bước compile
      let autoDone = null;
      const waitNextAuto = () => new Promise((resolve) => { autoDone = resolve; });
      let gotAuto = waitNextAuto();
      autoApply(project, { onResult: (r) => { if (r?.ok) autoDone?.(r); } });
      try {
        fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => 79;'));
        await Promise.race([gotAuto, sleep(2500)]);
        const rAuto1 = await scenario(project, [{ eval: '1 + 1', expect: '2' }], { logs: 'none' });
        expect(rAuto1.ok && rAuto1.steps.length === 2 && rAuto1.steps[0].action === 'compile' &&
          /hot-patched 1 method/.test(rAuto1.steps[0].text || '') && /applied when the file changed/.test(rAuto1.steps[0].text || ''),
          'first scenario after autoApply did not show hot-patch step: ' + scenarioSummary(rAuto1).join(' | '));
        const rAuto2 = await scenario(project, [{ eval: '1 + 1', expect: '2' }], { logs: 'none' });
        expect(rAuto2.ok && rAuto2.steps.length === 1 && rAuto2.steps[0].action === 'eval',
          'second scenario after autoApply repeated compile step: ' + scenarioSummary(rAuto2).join(' | '));
        if (hasTests) {
          gotAuto = waitNextAuto();
          fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => 80;'));
          await Promise.race([gotAuto, sleep(2500)]);
          const rtAuto1 = await runTests(project, { mode: 'edit', filter: 'BridgeSelfTest.Tests.SelfTestEdit.Passes' });
          expect(rtAuto1.ok !== false && rtAuto1.passed === 1 && /hot-patched 1 method/.test(rtAuto1.compiled || '') &&
            /applied when the file changed/.test(rtAuto1.compiled || ''),
            'first test after autoApply did not show hot-patch step: ' + testSummary(rtAuto1).join(' | '));
          const rtAuto2 = await runTests(project, { mode: 'edit', filter: 'BridgeSelfTest.Tests.SelfTestEdit.Passes' });
          expect(rtAuto2.ok !== false && rtAuto2.passed === 1 && !rtAuto2.compiled,
            'second test after autoApply repeated compile step: ' + testSummary(rtAuto2).join(' | '));
        }
      } finally {
        stopAutoApply(project);
      }
      // lỗi biên dịch: dừng ngay ở bước compile đầu, bước sau không chạy
      fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => ;'));
      const rErr = await scenario(project, [{ eval: '1', expect: '1' }], { logs: 'none' });
      expect(!rErr.ok && rErr.steps.length === 1 && rErr.steps[0].action === 'compile' && !rErr.steps[0].ok && /COMPILE ERROR/.test(rErr.steps[0].text || ''),
        'compile error did not stop at compile step: ' + scenarioSummary(rErr).join(' | '));
      // thay đổi cần biên dịch đủ: tự chờ nạp domain rồi chạy bước tiếp theo với code mới (mốc vá nóng chụp song song nền)
      fs.writeFileSync(target, source.replace('public int frames;', 'public long frames;').replace('public int Value() => secret + 1;', 'public int Value() => 88;'));
      const rFull = await scenario(project, [{ play: { scene } }, { eval: `${find}.Value()`, expect: '88' }], { logs: 'none' });
      expect(rFull.ok && rFull.steps[0].action === 'compile' && /full compile done/.test(rFull.steps[0].text || ''),
        'full auto-compile: ' + scenarioSummary(rFull).join(' | '));
      // sửa thân hàm ngay lập tức sau biên dịch đủ: lệnh vá nóng phải tự chờ mốc nền xong rồi vá nóng ngay (không rơi về biên dịch đủ lần 2)
      fs.writeFileSync(target, source.replace('public int frames;', 'public long frames;').replace('public int Value() => secret + 1;', 'public int Value() => 89;'));
      const rHotAfterFull = await scenario(project, [{ play: { scene } }, { eval: `${find}.Value()`, expect: '89' }], { logs: 'none' });
      expect(rHotAfterFull.ok && rHotAfterFull.steps[0].action === 'compile' && /hot-patched 1 method/.test(rHotAfterFull.steps[0].text || ''),
        'hot-patch right after full compile (async snapshot): ' + scenarioSummary(rHotAfterFull).join(' | '));
      // test cũng tự compile khi file test vừa sửa
      if (hasTests) {
        const editTest = path.join(dir, 'Tests', 'Edit', 'SelfTestEdit.cs');
        fs.writeFileSync(editTest, fs.readFileSync(editTest, 'utf8').replace('Assert.AreEqual(3, 1 + 1, "intentionally wrong");', 'Assert.AreEqual(2, 1 + 1);'));
        const rt = await runTests(project, { mode: 'edit', filter: 'BridgeSelfTest.Tests.SelfTestEdit.Fails' });
        expect(rt.ok !== false && rt.passed === 1 && rt.failed === 0 && rt.compiled, 'test auto-compile: ' + testSummary(rt).join(' | '));
      }
      return `hot ${r1.steps[0].ms} ms · unchanged ${checkMs} ms (0 extra step, CLI ok) · error stopped · full ${rFull.steps[0].ms} ms`;
    } finally {
      fs.writeFileSync(target, source);
      if (hasTests) writeTests();
    }
  });
  await step('stall & diagnostics: adaptive thresholds, 25s stall -> ~20s early return -> background recovery + hot patch, Play deferred', async () => {
    const logPath = path.join(dataDir(project), 'compile-log.jsonl');
    const lastLog = () => {
      const lines = fs.readFileSync(logPath, 'utf8').trim().split(/\r?\n/).filter(Boolean);
      return JSON.parse(lines[lines.length - 1]);
    };
    const tmpProj = path.join(STATE_DIR, 'selftest-thresholds-tmp');
    try {
      // (a) ngưỡng kẹt thích nghi theo lịch sử compile-log.jsonl của project: chưa có lịch sử = 60 s, game nhỏ = 20 s, game lớn (SampleGame2) = ~30–36 s
      stopRefWatchers(tmpProj);
      fs.rmSync(tmpProj, { recursive: true, force: true });
      fs.mkdirSync(path.join(tmpProj, 'Assets', 'UnityLab'), { recursive: true });
      const thCold = stallThresholds(tmpProj);
      expect(thCold.hardMs === 20000 && thCold.compileMs === 60000 && thCold.reloadMs === 60000, 'cold thresholds != 60s: ' + JSON.stringify(thCold));
      fs.mkdirSync(path.join(tmpProj, 'Library', 'UnityLab'), { recursive: true });
      const makeupEntries = [11800, 12100, 12400, 11500, 13200].map((ms) => JSON.stringify({ kind: 'full', ms, reloadMs: 6400 })).join('\n') + '\n';
      fs.writeFileSync(path.join(tmpProj, 'Library', 'UnityLab', 'compile-log.jsonl'), makeupEntries);
      const thLarge = stallThresholds(tmpProj);
      expect(thLarge.hardMs === 20000 && thLarge.compileMs >= 35000 && thLarge.reloadMs >= 30000,
        'large project thresholds too tight for 17.4s reload: ' + JSON.stringify(thLarge));
      const smallEntries = [4200, 4500, 4100, 4600, 4300].map((ms) => JSON.stringify({ kind: 'full', ms, reloadMs: 2600 })).join('\n') + '\n';
      fs.writeFileSync(path.join(tmpProj, 'Library', 'UnityLab', 'compile-log.jsonl'), smallEntries);
      const thSmall = stallThresholds(tmpProj);
      expect(thSmall.hardMs === 20000 && thSmall.compileMs === 20000 && thSmall.reloadMs === 20000, 'small project thresholds != 20s: ' + JSON.stringify(thSmall));
      const thHere = stallThresholds(project);
      // Ngưỡng của project thử tính theo lịch sử biên dịch của chính nó (máy vừa khởi động lại: trung vị ~6,9 s -> 20,7 s). Bước (c) chỉ cần
      // ngưỡng đủ thấp để ca kẹt 25 s trả về trong [19,5 s, 24 s)
      expect(thHere.hardMs === 20000 && thHere.compileMs >= 20000 && thHere.compileMs <= 23000 && thHere.reloadMs >= 20000 && thHere.reloadMs <= 23000,
        'project thresholds outside 20-23s (step (c) needs the 25s stall to return before 24s): ' + JSON.stringify(thHere));

      // (b) /peek (/alive), long-poll /wait và ghi diag khi chờ vượt ngưỡng chẩn đoán
      const pk0 = await peekUnity(project, 1000);
      const alive0 = await call(project, 'alive', { timeoutMs: 1000 });
      const wait0 = await call(project, 'wait', { body: { wantIdle: true, minPumps: 1, timeoutMs: 2000 }, timeoutMs: 3000 });
      expect(pk0.portState === 'answering' && pk0.mainThreadLagMs >= 0 && pk0.mainThreadLagMs < 2000 && typeof pk0.processId === 'number', '/peek idle: ' + JSON.stringify(pk0));
      expect(alive0?.ok && typeof alive0.stalledMs === 'number' && typeof alive0.domain === 'number', '/alive idle: ' + JSON.stringify(alive0));
      expect(wait0?.ok && wait0?.ready && wait0?.status?.codeVersion, '/wait idle: ' + JSON.stringify(wait0));
      expect(typeof pk0.lastStatus?.assembliesCompiled === 'number' && typeof pk0.lastStatus?.isFocused === 'boolean',
        '/peek lastStatus missing new fields: ' + JSON.stringify(pk0.lastStatus));

      process.env.UNITYLAB_DIAG_MS = '250';
      fs.writeFileSync(target, source.replace('public int frames;', 'public long frames;'));
      const rSlow = await compile(project, { hot: false, wait: true });
      delete process.env.UNITYLAB_DIAG_MS;
      expect(rSlow.ok && rSlow.diag?.portState === 'answering', 'slow compile diag missing: ' + JSON.stringify(rSlow));
      const logSlow = lastLog();
      expect(logSlow.kind === 'full' && logSlow.diag && typeof logSlow.diag.isPlaying === 'boolean' && typeof logSlow.diag.isFocused === 'boolean',
        'compile-log.jsonl missing diag on slow compile: ' + JSON.stringify(logSlow));

      // (c) ca thật kẹt 25 s ở ngưỡng mặc định (~20 s): trả sớm kèm 3–5 dòng log có nghĩa + báo rõ compile có thể vẫn xong ở nền;
      // sau khi Unity chạy tiếp + biên dịch + nạp domain xong: eval chạy trên code MỚI, sửa thân hàm kế tiếp vẫn vá nóng (không rơi về "no copy of the compiled version")
      const waitMainThreadFrozen = async (minLagMs = 60, maxMs = 3000) => {
        const t0 = Date.now();
        let pk = null;
        while (Date.now() - t0 < maxMs) {
          pk = await peekUnity(project, 800).catch(() => null);
          if (pk?.portState === 'answering' && pk.mainThreadLagMs >= minLagMs) return pk;
          await sleep(25);
        }
        throw new Error(`Unity main thread did not enter frozen callback within ${maxMs} ms: ${JSON.stringify(pk)}`);
      };
      const preStallDomain = (await status(project, 2000))?.domain;
      await ev('UnityEngine.Debug.Log("[SelfTest] Importing heavy table before 25s stall"); UnityEditor.EditorApplication.CallbackFunction fn = null; fn = () => { UnityEditor.EditorApplication.update -= fn; System.Threading.Thread.Sleep(25000); }; UnityEditor.EditorApplication.update += fn; return 1;');
      // Cần mainThreadLagMs >= 200 ms (> cửa sổ fresh 120 ms của BridgeServer.HandleWait) để waitEditorIdle không đi lối tắt bản chụp cũ
      await waitMainThreadFrozen(200, 3000);
      const tPeek = Date.now();
      const pkFrozen = await peekUnity(project, 800);
      const peekMs = Date.now() - tPeek;
      expect(pkFrozen.portState === 'answering' && peekMs < 300 && pkFrozen.mainThreadLagMs >= 50,
        `/peek blocked by frozen main thread (${peekMs} ms): ` + JSON.stringify(pkFrozen));

      const v1 = source.replace('public int frames;', 'public long frames;\n        public static int StallProbe() => 321;');
      fs.writeFileSync(target, v1);
      const rStall25 = await compile(project, { wait: true });
      const sum25 = compileSummary(rStall25).join('\n');
      const tail25 = rStall25.diag?.logTail || [];
      expect(!rStall25.ok && rStall25.stalled && rStall25.ms >= 19500 && rStall25.ms < 24000,
        `25s stall did not return at ~20s (${rStall25.ms} ms): ` + sum25);
      expect(/COMPILE STALLED/.test(sum25) && /main thread has not ticked/i.test(rStall25.stallReason || '') && /may still finish in the background/i.test(sum25),
        '25s stall summary missing background continuation note: ' + sum25);
      expect(/Unity log tail:/.test(sum25) && tail25.length >= 3 && tail25.length <= 5 &&
        tail25.some((l) => l.includes('Importing heavy table before 25s stall')) &&
        !tail25.some((l) => /^##utp:|^\(Filename:|DebugLogHandler:LogFormat/.test(l)),
        '25s stall logTail noisy or missing meaningful lines: ' + JSON.stringify(tail25));
      expect(fs.existsSync(path.join(dataDir(project), 'bg-compile.json')),
        'bg-compile.json missing after early stall return');
      const logStall = lastLog();
      expect(logStall.kind === 'stalled' && logStall.diag?.unityAlive === true && (logStall.diag?.mainThreadLagMs ?? 0) >= 18000,
        'compile-log.jsonl missing stalled diag: ' + JSON.stringify(logStall));

      // chờ phần còn lại của 25 s (~5 s) + Unity biên dịch đủ + nạp domain xong ở nền (dùng status để giữ nguyên bg-compile.json cho evaluate bên dưới)
      const tRecover = Date.now();
      while (Date.now() - tRecover < 25000) {
        const stRec = await status(project, 1500);
        if (stRec && stRec.domain !== preStallDomain && !stRec.isCompiling && !stRec.isUpdating) break;
        await sleep(200);
      }
      const rEvalNew = await evaluate(project, 'BridgeSelfTest.SelfTestTarget.StallProbe()');
      expect(rEvalNew.ok && String(rEvalNew.result).trim() === '321',
        'next eval after 25s stall did not run on new code (expected 321): ' + JSON.stringify(rEvalNew));

      // sửa thân hàm kế tiếp phải vá nóng ngay trên mốc mới (không rơi về "no copy of the compiled version")
      const v2 = v1.replace('public static int StallProbe() => 321;', 'public static int StallProbe() => 355;');
      fs.writeFileSync(target, v2);
      const rHotNext = await compile(project, { wait: true });
      expect(rHotNext.ok && rHotNext.hot && rHotNext.patched === 1 && !/no copy of the compiled version/i.test(JSON.stringify(rHotNext)),
        'method-body edit after recovered stall did not hot-patch: ' + compileSummary(rHotNext).join(' | ') + ' · raw=' + JSON.stringify(rHotNext));
      expect(await ev('BridgeSelfTest.SelfTestTarget.StallProbe()') === '355', 'hot-patched value after stall != 355');

      // (d) eval dừng sớm khi luồng chính treo, và lỗi biên dịch cũ ở nền không chặn bản sửa mới trong scenario kế tiếp
      await ev('UnityEditor.EditorApplication.CallbackFunction fn = null; fn = () => { UnityEditor.EditorApplication.update -= fn; System.Threading.Thread.Sleep(4500); }; UnityEditor.EditorApplication.update += fn; return 1;');
      await waitMainThreadFrozen(200, 3000);
      process.env.UNITYLAB_STALL_MS = '1100';
      fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => syntax_err_here;'));
      const rStallErr = await compile(project, { hot: false, wait: true });
      const rEvalStall = await evaluate(project, '1 + 1');
      delete process.env.UNITYLAB_STALL_MS;
      expect(!rStallErr.ok && rStallErr.stalled && !rEvalStall.ok && rEvalStall.stalled && /Unity log tail:/i.test(rEvalStall.error || ''),
        'fast eval stall check failed: ' + JSON.stringify({ rStallErr, rEvalStall }));
      // chờ Unity thoát sleep và chạy xong lượt biên dịch lỗi ở nền
      const tErrBg = Date.now();
      while (Date.now() - tErrBg < 15000) {
        const stErr = await status(project, 1000);
        if (stErr && stErr.hasCompileErrors && !stErr.isCompiling && !stErr.isUpdating) break;
        await sleep(150);
      }
      // sửa lại file đúng rồi gọi scenario: phải biên dịch bản mới thay vì báo lại lỗi cũ của bg-compile
      fs.writeFileSync(target, source.replace('return t == null ? -1 : 1;', 'return 444;'));
      const rFixed = await scenario(project, [{ eval: 'BridgeSelfTest.Registry.Register(null)', expect: '444' }], { logs: 'none' });
      expect(rFixed.ok, 'scenario reported stale bg error instead of compiling fixed source: ' + scenarioSummary(rFixed).join(' | '));

      // (e) đang Play mà code đổi cần biên dịch đủ (cả mặc định lẫn wait: true): trả nhanh compileDeferred, KHÔNG ghi bg-compile.json,
      // kẹt lúc Play cũng không để lại bg-compile.json, và stop vẫn thoát Play ngay cả khi còn bg-compile.json tồn đọng
      fs.writeFileSync(target, source);
      await compile(project, { hot: false, wait: true });
      await call(project, 'tree', { body: { scene }, timeoutMs: 30000 });
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      fs.writeFileSync(target, source.replace('public int frames;', 'public long frames;'));
      const rDefBg = await compile(project);
      expect(rDefBg.ok && rDefBg.compileDeferred && !rDefBg.background && rDefBg.ms < 5000 &&
        !fs.existsSync(path.join(dataDir(project), 'bg-compile.json')),
        'default compile in Play wrote bg-compile or missed compileDeferred: ' + compileSummary(rDefBg).join(' | '));
      const rDef = await compile(project, { wait: true });
      expect(rDef.ok && rDef.compileDeferred && rDef.ms < 5000 && /compile deferred until Play stops/.test(compileSummary(rDef)[0]) && /restartPlay/.test(rDef.note || ''),
        'Play deferred compile: ' + compileSummary(rDef).join(' | '));
      expect(await ev('1 + 1') === '2', 'eval blocked while compile is deferred in Play');

      await ev('UnityEditor.EditorApplication.CallbackFunction fn = null; fn = () => { UnityEditor.EditorApplication.update -= fn; System.Threading.Thread.Sleep(2200); }; UnityEditor.EditorApplication.update += fn; return 1;');
      await waitMainThreadFrozen(160, 3000);
      process.env.UNITYLAB_STALL_MS = '900';
      const rPlayStall = await compile(project);
      delete process.env.UNITYLAB_STALL_MS;
      expect(!rPlayStall.ok && rPlayStall.stalled && !fs.existsSync(path.join(dataDir(project), 'bg-compile.json')),
        'Play stall left bg-compile.json behind: ' + JSON.stringify(rPlayStall));
      const tUnfreeze = Date.now();
      while (Date.now() - tUnfreeze < 5000) {
        const pkPlay = await peekUnity(project, 500).catch(() => null);
        if (pkPlay?.portState === 'answering' && pkPlay.mainThreadLagMs < 400) break;
        await sleep(50);
      }
      expect(await ev('2 + 2') === '4', 'eval blocked after Play stall');

      const stPlayNow = await status(project, 2000);
      fs.writeFileSync(path.join(dataDir(project), 'bg-compile.json'), JSON.stringify({
        at: Date.now(), processId: stPlayNow?.processId ?? -1, domain: stPlayNow?.domain ?? -1,
        compileStarted: 999999, compileFinished: 999999, compileRequested: 999999, reason: 'stale test',
      }));
      const tStop = Date.now();
      const rStopSend = await runCmd(project, 'stop', {}, { wait: false });
      expect(rStopSend.ok !== false && Date.now() - tStop < 2000, 'stop dispatch blocked by pending bg-compile in Play: ' + JSON.stringify(rStopSend));
      const rStop = await runCmd(project, 'stop', {});
      expect(rStop.ok !== false && Date.now() - tStop < 15000, 'stop blocked by pending bg-compile in Play: ' + JSON.stringify(rStop));
      fs.rmSync(path.join(dataDir(project), 'bg-compile.json'), { force: true });
      await stopPlay();
      return `thresholds (cold 60s, large ${thLarge.reloadMs}ms, here 20s) · 25s stall -> ${rStall25.ms} ms -> eval=321 -> hot-patch ${rHotNext.ms} ms · Play deferred ${rDefBg.ms}/${rDef.ms} ms`;
    } finally {
      stopRefWatchers(tmpProj);
      fs.rmSync(tmpProj, { recursive: true, force: true });
      delete process.env.UNITYLAB_DIAG_MS;
      delete process.env.UNITYLAB_STALL_MS;
      await stopPlay().catch(() => {});
      fs.writeFileSync(target, source);
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('test --init: adds package, warns when game scripts have no asmdef, wires --game-asmdef + --play, runs sample test, hints on total 0', async () => {
    await stopPlay();
    // (a) Kiểm trên cây project giả (không mở Editor): thiếu gói + code chưa có .asmdef -> cảnh báo rõ, chỉ tạo game .asmdef khi có --game-asmdef
    const tmpInit = path.join(path.dirname(project), `_selftest_testinit_${process.pid}`);
    try {
      stopRefWatchers(tmpInit);
      fs.rmSync(tmpInit, { recursive: true, force: true });
      fs.mkdirSync(path.join(tmpInit, 'ProjectSettings'), { recursive: true });
      fs.writeFileSync(path.join(tmpInit, 'ProjectSettings', 'ProjectVersion.txt'), `m_EditorVersion: ${unityVersion(project)}\n`);
      fs.mkdirSync(path.join(tmpInit, 'Packages'), { recursive: true });
      fs.writeFileSync(path.join(tmpInit, 'Packages', 'manifest.json'), '{\n  "dependencies": {\n    "com.unity.ugui": "2.0.0"\n  }\n}\n');
      fs.mkdirSync(path.join(tmpInit, 'Assets', 'Scripts'), { recursive: true });
      fs.writeFileSync(path.join(tmpInit, 'Assets', 'Scripts', 'Hero.cs'), 'public class Hero { public int hp = 10; }\n');

      const r1 = await initTests(tmpInit, {});
      expect(r1.ok && r1.package?.added, 'did not add com.unity.test-framework to manifest.json');
      expect(!fs.existsSync(path.join(tmpInit, 'Assets', 'Scripts', 'Game.asmdef')), 'created a game .asmdef without --game-asmdef');
      expect((r1.warnings || []).some((w) => /Assembly-CSharp/.test(w) && /--game-asmdef Assets\/Scripts/.test(w)), 'missing clear Assembly-CSharp warning: ' + JSON.stringify(r1.warnings));

      const r2 = await initTests(tmpInit, { gameAsmdef: 'Assets/Scripts', play: true });
      expect(r2.ok && !(r2.warnings || []).length, 'unexpected warning after --game-asmdef: ' + JSON.stringify(r2.warnings));
      expect(fs.existsSync(path.join(tmpInit, 'Assets', 'Scripts', 'Game.asmdef')), 'Game.asmdef not created with --game-asmdef');
      const editJ = readJson(path.join(tmpInit, r2.editAssembly.path), {});
      const playJ = readJson(path.join(tmpInit, r2.playAssembly.path), {});
      expect((editJ.references || []).includes('Game') && (playJ.references || []).includes('Game'), 'test assemblies do not reference Game');
    } finally {
      stopRefWatchers(tmpInit);
      fs.rmSync(tmpInit, { recursive: true, force: true });
    }

    // (b) Kiểm trực tiếp trong Editor đang mở: tạo game .asmdef + EditMode test assembly trong __BridgeSelfTest, biên dịch và chạy thật
    const suiteRoot = path.join(dir, 'InitSuite');
    try {
      fs.mkdirSync(path.join(suiteRoot, 'Code'), { recursive: true });
      fs.writeFileSync(path.join(suiteRoot, 'Code', 'InitCalc.cs'), 'public static class InitCalc { public static int Add(int a, int b) => a + b; }\n');
      const rLive = await initTests(project, {
        dir: 'Assets/__BridgeSelfTest/InitSuite/Tests',
        gameAsmdef: 'Assets/__BridgeSelfTest/InitSuite/Code',
      });
      expect(rLive.ok && rLive.sampleRun?.passed === 1, 'live test --init failed: ' + initTestsSummary(rLive).join(' | '));

      // Test trong assembly mới gọi thẳng được hàm của assembly game vừa tạo
      fs.writeFileSync(path.join(suiteRoot, 'Tests', 'EditModeSampleTests.cs'),
        'using NUnit.Framework;\npublic class EditModeSampleTests { [Test] public void CallsGameAssembly() { Assert.AreEqual(7, InitCalc.Add(3, 4)); } }\n');
      const c = await compile(project, { hot: false, wait: true });
      expect(c.ok, 'compile game test: ' + compileSummary(c).join(' | '));
      const run = await runTests(project, { mode: 'edit', assembly: rLive.editAssembly.name });
      expect(run.ok !== false && run.passed === 1 && run.failed === 0, 'running test against new game asmdef: ' + testSummary(run).join(' | '));

      // Khi tổng = 0, thông báo phải chỉ thẳng lệnh test --init
      const zero = await runTests(project, { mode: 'edit', filter: '__NoSuchTest_BridgeSelfTest__' });
      expect(zero.total === 0 && testSummary(zero).some((l) => /test --init/.test(l)), 'zero-test summary did not point to test --init: ' + testSummary(zero).join(' | '));
      return `sample + game-ref test passed (${run.ms} ms)`;
    } finally {
      fs.rmSync(suiteRoot, { recursive: true, force: true });
      fs.rmSync(suiteRoot + '.meta', { force: true });
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('new: create project from warm template (manifest, asmdefs, Main.unity in Build Settings, warmed Library)', async () => {
    const tmpNew = path.join(path.dirname(project), `_selftest_new_${process.pid}`);
    const installsBefore = fs.existsSync(INSTALLS) ? fs.readFileSync(INSTALLS, 'utf8') : null;
    try {
      stopRefWatchers(tmpNew);
      fs.rmSync(tmpNew, { recursive: true, force: true });
      const r = await newProject(tmpNew, {
        name: 'SelfTestNew',
        unity: unityVersion(project),
        ...(protEnv ? { bridgeDir: protEnv.bridgeDir } : { dev: true }),
        up: false,
        prepareSpareBg: false,
      });
      expect(r.ok && fs.existsSync(path.join(tmpNew, 'Assets', 'Scenes', 'Main.unity')), 'Main.unity missing');
      const manifest = readJson(path.join(tmpNew, 'Packages', 'manifest.json'), {});
      expect(manifest.dependencies?.['com.unity.test-framework'] && manifest.dependencies?.['com.unity.ugui'], 'manifest missing test-framework or ugui');
      expect(Object.keys(manifest.dependencies || {}).length <= 18, `expected trimmed manifest (<= 18 deps), got ${Object.keys(manifest.dependencies || {}).length}`);
      const gameAsm = readJson(path.join(tmpNew, 'Assets', 'Scripts', 'Game.asmdef'), {});
      const testAsm = readJson(path.join(tmpNew, 'Assets', 'Tests', 'Game.Tests.asmdef'), {});
      expect(gameAsm.name === 'Game' && (testAsm.references || []).includes('Game'), 'asmdef setup invalid');
      const ps = fs.readFileSync(path.join(tmpNew, 'ProjectSettings', 'ProjectSettings.asset'), 'utf8');
      expect(/productName:\s*SelfTestNew/.test(ps), 'productName not set');
      const ebs = fs.readFileSync(path.join(tmpNew, 'ProjectSettings', 'EditorBuildSettings.asset'), 'utf8');
      expect(/Assets\/Scenes\/Main\.unity/.test(ebs), 'Main.unity not in EditorBuildSettings');
      const hasBridgeDll = fs.existsSync(path.join(tmpNew, 'Library', 'ScriptAssemblies', 'UnityLab.Editor.dll')) ||
        (fs.existsSync(path.join(tmpNew, 'Assets', 'UnityLab', 'Editor', 'UnityLab.Editor.dll')) && fs.existsSync(path.join(tmpNew, 'Library', 'ScriptAssemblies', 'Game.dll')));
      expect(hasBridgeDll, 'warmed Library missing UnityLab.Editor.dll / Game.dll');
      expect(canAutoOpenSpare({ freeRamBytes: 4 * 1024 ** 3, extraBusy: -99 }) === false, 'canAutoOpenSpare should reject < 8 GB free RAM');
      expect(canAutoOpenSpare({ freeRamBytes: 12 * 1024 ** 3, extraBusy: 99 }) === false, 'canAutoOpenSpare should reject when editor slots are full');
      return `${r.timings.totalMs} ms (${r.source}, ${Object.keys(manifest.dependencies || {}).length} manifest deps)`;
    } finally {
      stopRefWatchers(tmpNew);
      fs.rmSync(tmpNew, { recursive: true, force: true });
      if (installsBefore !== null) fs.writeFileSync(INSTALLS, installsBefore);
      else fs.rmSync(INSTALLS, { force: true });
    }
  });
  await step('orphan-workers: selection safety rules (live/dead/reused parent, junction, quoted args, GUI Editor)', async () => {
    const u = runOrphanWorkerUnitTests();
    expect(u.ok && u.count >= 8, 'orphan-workers unit tests failed');
    return `${u.count}/${u.count} cases passed`;
  });
  await step('new (open spare): junction project, status.projectPath, hot reload, down materializes folder', async () => {
    if (listProcesses({ ram: false }).length >= labConfig().maxEditors) {
      return `skipped (${listProcesses({ ram: false }).length}/${labConfig().maxEditors} editor slots busy)`;
    }
    const tmpOpen = path.join(path.dirname(project), `_selftest_open_${process.pid}`);
    const installsBefore = fs.existsSync(INSTALLS) ? fs.readFileSync(INSTALLS, 'utf8') : null;
    try {
      stopRefWatchers(tmpOpen);
      fs.rmSync(tmpOpen, { recursive: true, force: true });
      const spYield = await prepareSpare(unityVersion(project), { ...(protEnv ? { bridgeDir: protEnv.bridgeDir } : { dev: true }), open: true });
      expect(spYield.ok && spYield.openSpare && spYield.pid, 'prepareSpare --open for yield check failed: ' + JSON.stringify(spYield));
      const prevMax = labConfig().maxEditors;
      try {
        const curLive = listProcesses({ ram: false }).length;
        setLabConfig({ maxEditors: Math.max(1, curLive) });
        checkEditorLimit(path.join(path.dirname(project), `_selftest_yield_${process.pid}`));
        expect(!listProcesses({ ram: false }).some((p) => p.pid === spYield.pid), 'open spare did not yield slot on checkEditorLimit');
      } finally {
        setLabConfig({ maxEditors: prevMax });
      }
      const sp = await prepareSpare(unityVersion(project), { ...(protEnv ? { bridgeDir: protEnv.bridgeDir } : { dev: true }), open: true });
      expect(sp.ok && sp.openSpare, 'prepareSpare --open did not open a spare: ' + JSON.stringify(sp));
      const r = await newProject(tmpOpen, {
        name: 'SelfTestOpen',
        unity: unityVersion(project),
        ...(protEnv ? { bridgeDir: protEnv.bridgeDir } : { dev: true }),
        up: true,
        keepOpenSpare: false,
        prepareSpareBg: false,
      });
      expect(r.ok && r.junction && isLink(tmpOpen), 'expected junction project: ' + JSON.stringify(r));
      const st = await status(tmpOpen, 5000);
      expect(st?.projectPath === tmpOpen.replace(/\\/g, '/'), 'status.projectPath mismatch: ' + st?.projectPath);
      const pn = await evaluate(tmpOpen, 'UnityEngine.Application.productName');
      expect(pn.ok && pn.result === 'SelfTestOpen', 'productName mismatch: ' + JSON.stringify(pn));
      const testCs = path.join(tmpOpen, 'Assets', 'Tests', 'GameTests.cs');
      fs.writeFileSync(testCs, fs.readFileSync(testCs, 'utf8').replace('Assert.Pass();', 'Assert.AreEqual(2, 1 + 1);'));
      const c = await compile(tmpOpen);
      expect(c.ok && c.hot && c.patched >= 1, 'hot reload via junction failed: ' + compileSummary(c).join(' | '));
      // Kiểm down tắt được Unity chạy ẩn ngay cả khi đang Play kèm biên dịch hoãn + bg-compile.json tồn đọng
      const pOpen = await runCmd(tmpOpen, 'play', { scene: 'Assets/Scenes/Main.unity' });
      expect(pOpen.ok !== false, 'play on open spare failed: ' + JSON.stringify(pOpen));
      fs.writeFileSync(testCs, fs.readFileSync(testCs, 'utf8').replace('public void SamplePasses()', 'public int SamplePasses() => 1; void OldBody()'));
      const cDefOpen = await compile(tmpOpen);
      expect(cDefOpen.ok && cDefOpen.compileDeferred, 'expected deferred compile in Play before down: ' + JSON.stringify(cDefOpen));
      fs.writeFileSync(path.join(dataDir(tmpOpen), 'bg-compile.json'), JSON.stringify({
        at: Date.now(), processId: st.processId, domain: st.domain, compileStarted: 999999, compileFinished: 999999, compileRequested: 999999,
      }));
      const d = await unityDown(tmpOpen);
      expect(d.ok && d.finalized && !isLink(tmpOpen) && fs.existsSync(path.join(tmpOpen, 'Assets', 'Scenes', 'Main.unity')), 'down did not materialize junction: ' + JSON.stringify(d));

      // Kiểm cuối bắt buộc: 0 tiến trình Unity.exe có -projectPath dưới spares\open-* mà cha đã chết,
      // và 0 thư mục open-* nào nằm ngoài open-spares.json
      const spRoot = sparesRoot();
      const spPrefix = normalizeWinPath(spRoot) + '\\open-';
      const osState = readOpenSpares();
      const activeOpenDirs = new Set([
        ...Object.values(osState.idle).filter((i) => i?.realPath && isPidAliveNow(i?.pid)).map((i) => normalizeWinPath(i.realPath)),
        ...Object.values(osState.junctions).filter((j) => j?.realPath && (isPidAliveNow(j?.pid) || fs.existsSync(j?.project || ''))).map((j) => normalizeWinPath(j.realPath)),
      ]);
      const activeSparePids = new Set([
        ...Object.values(osState.idle).map((i) => Number(i?.pid)),
        ...Object.values(osState.junctions).map((j) => Number(j?.pid)),
      ].filter((id) => isPidAliveNow(id)));

      const snapEnd = queryUnityProcesses();
      const orphanWorkersEnd = findOrphanWorkersUnderRoots([spRoot], { snapshot: snapEnd })
        .filter((w) => normalizeWinPath(w.project).startsWith(spPrefix));
      const deadParentOpenProcs = snapEnd.filter((p) => {
        const pp = normalizeWinPath(extractProjectPath(p) || '');
        if (!pp.startsWith(spPrefix)) return false;
        if (activeSparePids.has(p.pid)) return false;
        return !isPidAliveNow(p.ppid);
      });
      expect(orphanWorkersEnd.length === 0 && deadParentOpenProcs.length === 0,
        'orphan Unity.exe under spares\\open-* after new (open spare): ' +
        JSON.stringify({ orphanWorkersEnd, deadParentOpenProcs }));

      const extraOpenDirs = fs.existsSync(spRoot)
        ? fs.readdirSync(spRoot, { withFileTypes: true })
          .filter((e) => e.isDirectory() && e.name.toLowerCase().startsWith('open-'))
          .map((e) => path.join(spRoot, e.name))
          .filter((full) => !activeOpenDirs.has(normalizeWinPath(full)))
        : [];
      expect(extraOpenDirs.length === 0,
        'orphan open-* folder(s) left outside open-spares.json: ' + JSON.stringify(extraOpenDirs));

      return `new ${r.timings.totalMs} ms · hot ${c.ms} ms · finalize ${d.finalizeMs} ms · 0 orphan workers/folders`;
    } finally {
      await unityDown(tmpOpen).catch(() => {});
      stopRefWatchers(tmpOpen);
      if (isLink(tmpOpen)) { try { fs.unlinkSync(tmpOpen); } catch { /* */ } }
      else fs.rmSync(tmpOpen, { recursive: true, force: true });
      if (installsBefore !== null) fs.writeFileSync(INSTALLS, installsBefore);
      else fs.rmSync(INSTALLS, { force: true });
    }
  });
  await step('eval & scenario: shell-mangled quotes recovery + stdin (-)', async () => {
    const r1 = await evaluate(project, 'var p = \\Assets/UI/btn.png\\; var q = \\"ok\\"; return p + ":" + q;');
    expect(r1.ok && r1.result === 'Assets/UI/btn.png:ok', 'mangled quotes eval failed: ' + JSON.stringify(r1));
    expect(typeof r1.repairNote === 'string' && /re-read shell-mangled quotes/.test(r1.repairNote) && /ran:/.test(r1.repairNote),
      'missing repairNote: ' + JSON.stringify(r1));
    const rBad = await evaluate(project, 'return 1 \\ 2;');
    expect(!rBad.ok && (rBad.errors || []).some((e) => /CS1056/.test(e)) && (rBad.errors || []).some((e) => /^hint:/.test(e)),
      'unrepairable CS1056 did not keep original error + hint: ' + JSON.stringify(rBad));
    const cliEval = execFileSync(process.execPath, [path.join(ROOT, 'tools', 'unitylab.mjs'), 'eval', '-', '--game', project], {
      input: 'var secretToken = "STDIN_SECRET_42"; return secretToken.Length;\n',
      encoding: 'utf8',
    });
    expect(/\b15\b/.test(cliEval), 'eval - stdin failed: ' + cliEval.trim());
    const cliScen = execFileSync(process.execPath, [path.join(ROOT, 'tools', 'unitylab.mjs'), 'scenario', '-', '--game', project, '--logs', 'none'], {
      input: '[{"eval":"20 + 22","expect":"42"}]\n',
      encoding: 'utf8',
    });
    expect(/1\/1 steps passed/.test(cliScen), 'scenario - stdin failed: ' + cliScen.trim());
    return `quote repair ${r1.ms} ms · eval - & scenario - ok`;
  });
  await step('usage: real-world log + summary without code leak (< 1 ms overhead)', async () => {
    const uFile = usageFile(project);
    // nếu chỉ chạy riêng bước này (--only usage) thì ghi tối thiểu 1 dòng mẫu trước
    const savedBefore = fs.existsSync(uFile) ? fs.readFileSync(uFile, 'utf8') : '';
    try {
      await logUsage(project, { via: 'cli', cmd: 'eval', ms: 15, ok: true });
      await logUsage(project, {
        via: 'mcp',
        cmd: 'eval',
        ms: 12,
        ok: false,
        error: "note: re-read; ran: secretCode\nERROR: compile\nSnippet.cs(1,10): error CS1056: Unexpected character '\\'",
      });
      const raw = fs.readFileSync(uFile, 'utf8');
      expect(!raw.includes('STDIN_SECRET_42') && !raw.includes('secretCode') && !raw.includes('Assets/UI/btn.png'),
        'usage.jsonl leaked code or args: ' + raw.slice(-400));
      const rep = usageReport(project, { since: '1h' });
      expect(rep.total >= 2 && rep.errors >= 1 && rep.commands.some((c) => c.cmd === 'eval'), 'usageReport missing counts: ' + JSON.stringify(rep));
      expect(rep.errorShapes.some((s) => /CS1056/.test(s.shape)), 'usageReport missing CS1056 error shape: ' + JSON.stringify(rep.errorShapes));
      expect(usageSummary(rep).length >= 2 && rep.longest?.ms >= 0, 'usageSummary invalid');

      // đo chi phí gọi logUsage (bất đồng bộ, không chặn lệnh của agent)
      const n = 100;
      const snapshotNow = fs.readFileSync(uFile, 'utf8');
      const t0 = performance.now();
      const pending = [];
      for (let i = 0; i < n; i++) pending.push(logUsage(project, { via: 'mcp', cmd: 'eval', ms: 5, ok: true }));
      const callerMs = (performance.now() - t0) / n;
      await Promise.all(pending);
      const flushMs = (performance.now() - t0) / n;
      fs.writeFileSync(uFile, snapshotNow, 'utf8');
      expect(callerMs < 1, `logUsage caller overhead ${callerMs.toFixed(3)} ms >= 1 ms`);
      return `${rep.total} logged calls · caller ${callerMs.toFixed(3)} ms/call (flush ${flushMs.toFixed(3)} ms)`;
    } finally {
      if (savedBefore) fs.writeFileSync(uFile, savedBefore, 'utf8');
    }
  });
  await step('time hold: with fixed the game stands still between scenario steps, wait / tap / step advance exact frames, two runs give the same numbers', async () => {
    await stopPlay();
    const T = find;
    const D = 'System.AppDomain.CurrentDomain';
    const mark = `${D}.SetData("ul.f0", ${T}.frames); ${D}.SetData("ul.t0", UnityEngine.Time.time); ${D}.SetData("ul.c0", ${T}.clicks); return "ok";`;
    const delta = `(${T}.frames - (int)${D}.GetData("ul.f0")) + "|" + (UnityEngine.Time.time - (float)${D}.GetData("ul.t0")).ToString("F4")`;
    const abs = `${T}.frames + "|" + UnityEngine.Time.time.ToString("F4") + "|" + UnityEngine.Time.frameCount + "|" + UnityEditor.EditorApplication.isPaused`;
    const runOnce = async () => {
      const r = await scenario(project, [
        { play: { scene } },
        { time: { fixed: 60, seed: 7 } },
        { eval: abs },                                      // 3: trạng thái lúc đứng ngay sau khi vào Play
        { eval: mark },
        { eval: delta, expect: '0|0.0000' },                // 5: giữa hai bước game không trôi (eval mất ~100 ms thật)
        { wait: { frames: 90 } },
        { eval: delta, expect: '90|1.5000' },               // 7: đúng 90 khung = 1,5 s (EditorApplication.Step sẽ ra 1,8 s)
        { wait: { seconds: 2 } },
        { eval: delta, expect: '210|3.5000' },
        { wait: 500 },                                       // ms lúc giữ = thời gian game: 30 khung
        { eval: delta, expect: '240|4.0000' },
        { time: { step: 30 } },                              // step lúc fixed: đúng 30 khung, 0,5 s
        { eval: delta, expect: '270|4.5000' },
        { wait: { until: `${T}.frames - (int)${D}.GetData("ul.f0") >= 300`, timeoutSec: 5 } },
        { eval: delta, expect: '300|5.0000' },               // 15: until tiến từng 6 khung, dừng đúng lúc điều kiện đúng
        { tap: 'Canvas/Shop/Buy' },                          // bấm lúc đang giữ: chạy đúng số khung thao tác cần rồi đứng lại
        { eval: `(${T}.clicks - (int)${D}.GetData("ul.c0")) + "|" + UnityEditor.EditorApplication.isPaused`, expect: '6|True' },
        { eval: delta },                                     // 18: số khung một lần tap tốn (cố định)
        { shot: { w: 320, h: 240 } },                        // chụp lúc đang đứng
        { eval: abs },                                       // 20: trạng thái cuối
      ], { logs: 'none' });
      expect(r.ok, 'held scenario: ' + scenarioSummary(r).join(' | '));
      const out = (n) => String(r.steps[n - 1].text || '').trim().split('\n').pop().trim();
      return { start: out(3), tap: out(18), end: out(20), ms: r.steps.reduce((a, s) => a + (s.ms || 0), 0) };
    };
    const a = await runOnce();
    const b = await runOnce();
    expect(a.start === b.start && a.tap === b.tap && a.end === b.end, `two runs differ: ${JSON.stringify(a)} vs ${JSON.stringify(b)}`);
    expect(/\|True$/.test(a.start), 'not paused right after play + time {fixed}: ' + a.start);
    // hold: false = như cũ: game tự chạy giữa các bước
    const free = await scenario(project, [
      { play: { scene } }, { time: { fixed: 60, hold: false } }, { eval: mark }, { wait: 300 },
      { eval: `(${T}.frames - (int)${D}.GetData("ul.f0")) > 0 && !UnityEditor.EditorApplication.isPaused`, expect: 'True' },
    ], { logs: 'none' });
    expect(free.ok, 'hold: false must let the game run: ' + scenarioSummary(free).join(' | '));
    // ngoài scenario: time {fixed} không tự giữ; {hold: true} rồi {advance}
    const p = await runCmd(project, 'play', { scene });
    expect(p.ok !== false, 'play: ' + (p.error || p.text));
    try {
      const t1 = await timeControl(project, { fixed: 50 });
      expect(t1.ok && t1.held === false, 'time {fixed} outside a scenario must not hold: ' + JSON.stringify(t1));
      const t2 = await timeControl(project, { hold: true });
      expect(t2.ok && t2.held === true && t2.paused === true, 'time {hold: true}: ' + JSON.stringify(t2));
      const s0 = await status(project, 5000);
      const t3 = await timeControl(project, { advance: 25 });
      const s1 = await status(project, 5000);
      expect(t3.ok && s1.frame - s0.frame === 25 && Math.abs((s1.gameTime - s0.gameTime) - 0.5) < 1e-3 && s1.isPaused,
        `advance 25 at 50 fps: frames +${s1.frame - s0.frame}, time +${s1.gameTime - s0.gameTime}, paused ${s1.isPaused}`);
      const noFixed = await timeControl(project, { fixed: 0 });
      expect(noFixed.ok && noFixed.held === false && noFixed.paused === false, 'time {fixed: 0} must release the hold and resume: ' + JSON.stringify(noFixed));
      const bad = await timeControl(project, { hold: true });
      expect(bad.ok === false && /fixed/.test(bad.error || ''), 'hold without fixed must be refused: ' + JSON.stringify(bad));
    } finally { await stopPlay(); }
    return `start ${a.start} · end ${a.end} (same on 2 runs) · tap = ${a.tap.split('|')[0] - 300} frames · ${a.ms} ms per run`;
  });
  await step('watch: deterministic per-frame series + conditional pause (until + pause)', async () => {
    await stopPlay();
    try {
      await call(project, 'tree', { body: { scene }, timeoutMs: 30000 });
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      // Tạm dừng trước khi tạo Mover ở x=0 để không khung hình nào trôi trong lúc biên dịch biểu thức watch (chạy ẩn với fixed: 60 tua rất nhanh)
      await timeControl(project, { fixed: 60, pause: true });
      await ev('var old = UnityEngine.GameObject.Find("Mover"); if (old != null) UnityEngine.Object.DestroyImmediate(old); var go = new UnityEngine.GameObject("Mover", typeof(BridgeSelfTest.SelfTestMotion)); go.transform.position = UnityEngine.Vector3.zero; return 1;');

      const w1 = await watchValues(project, {
        exprs: [
          'UnityEngine.GameObject.Find("Mover").transform.position.x',
          'UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestMotion>().stepCount',
        ],
        frames: 10,
        pause: true,
      });
      expect(w1.ok && w1.frames === 10 && w1.samples === 10 && w1.rows.length === 10, 'watch 10 frames failed: ' + watchSummary(w1).join(' | '));
      const xs = w1.rows.map((r) => Number(r.values[0]));
      expect(xs.join(',') === '1,2,3,4,5,6,7,8,9,10', `expected exact 1..10 per-frame positions, got ${xs.join(',')}`);
      expect(w1.summary[0].first === '1' && w1.summary[0].last === '10' && w1.summary[0].changes === 9,
        'watch summary mismatch: ' + JSON.stringify(w1.summary[0]));

      const w2 = await watchValues(project, {
        exprs: ['UnityEngine.GameObject.Find("Mover").transform.position.x'],
        frames: 30,
        until: 'UnityEngine.GameObject.Find("Mover").transform.position.x >= 15f',
        pause: true,
      });
      expect(w2.ok && w2.untilHit && w2.paused && w2.hitStep === 5, 'watch until+pause failed: ' + watchSummary(w2).join(' | '));
      const pausedState = await ev('UnityEditor.EditorApplication.isPaused + ":" + UnityEngine.Mathf.RoundToInt(UnityEngine.GameObject.Find("Mover").transform.position.x)');
      expect(pausedState === 'True:15', `expected Editor paused at x=15, got ${pausedState}`);

      await timeControl(project, { pause: false });
      const wEx = await watchValues(project, { exprs: ['((string)null).Length'], frames: 3 });
      expect(wEx.ok && wEx.exceptions?.length === 3 && wEx.summary[0].errors === 3, 'watch exception capture failed: ' + JSON.stringify(wEx));

      // bước watch ngay trong scenario
      const scW = await scenario(project, [
        { watch: { exprs: ['UnityEngine.GameObject.Find("Mover").transform.position.x'], frames: 3 } },
      ], { keepPlaying: true, logs: 'none' });
      expect(scW.ok && scW.steps[0].action === 'watch' && /3 frame\(s\)/.test(scW.steps[0].text || ''),
        'scenario watch step failed: ' + scenarioSummary(scW).join(' | '));
      return `10 frames exact (1..10) in ${w1.ms} ms · until+pause stopped at step ${w2.hitStep} (x=15)`;
    } finally {
      await timeControl(project, { fixed: 0, pause: false }).catch(() => {});
      await stopPlay();
    }
  });
  await step('trace: method logpoint via hotpatch + clean restore + compile "same"', async () => {
    const motionFile = path.join(dir, 'SelfTestMotion.cs');
    const motionOrig = fs.readFileSync(motionFile, 'utf8');
    await stopPlay();
    try {
      await call(project, 'tree', { body: { scene }, timeoutMs: 30000 });
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      await timeControl(project, { fixed: 60, pause: true });
      await ev('var old = UnityEngine.GameObject.Find("Mover"); if (old != null) UnityEngine.Object.DestroyImmediate(old); var go = new UnityEngine.GameObject("Mover", typeof(BridgeSelfTest.SelfTestMotion)); go.transform.position = UnityEngine.Vector3.zero; return 1;');

      await sleep(600); // chờ Stats.Flush nền (500 ms) của bước trước ghi xong xuống đĩa
      const statsFile = path.join(dataDir(project), 'hotpatch-stats.json');
      const statsBefore = JSON.stringify(readJson(statsFile, null)?.status || {});
      const tr1 = await traceMethod(project, {
        method: 'BridgeSelfTest.SelfTestMotion.Advance',
        frames: 8,
        args: true,
        expr: 'this.speed + step',
        max: 5,
      });
      expect(tr1.ok && tr1.restored && tr1.totalCalls === 8 && tr1.entries.length === 5,
        'trace 8 frames failed: ' + traceSummary(tr1).join(' | '));
      expect(tr1.entries[0].return === '1' && Number(tr1.entries[0].expr) === 60 + Number(tr1.entries[0].args[0]),
        'trace entry args/expr/return mismatch: ' + JSON.stringify(tr1.entries[0]));
      expect(typeof tr1.timing?.avgMs === 'number' && typeof tr1.timing?.p95Ms === 'number',
        'trace timing stats missing: ' + JSON.stringify(tr1.timing));
      await sleep(600);
      const statsAfter = JSON.stringify(readJson(statsFile, null)?.status || {});
      expect(statsAfter === statsBefore, `trace polluted hotpatch-stats.json: ${statsBefore} -> ${statsAfter}`);

      // Đĩa đang có bản vá nóng: trace vẫn ghi đúng trên bản vá đó rồi trả lại nguyên trạng (compile kế tiếp vẫn "same")
      fs.writeFileSync(motionFile, motionOrig.replace('float delta = speed * dt;', 'float delta = speed * dt * 2f;'));
      const cHot = await compile(project);
      expect(cHot.ok && cHot.hot && cHot.patched >= 1, 'hot patch before trace failed: ' + compileSummary(cHot).join(' | '));
      const tr2 = await traceMethod(project, { method: 'BridgeSelfTest.SelfTestMotion.Advance', frames: 4 });
      expect(tr2.ok && tr2.restored && tr2.totalCalls === 4 && tr2.entries[0].return === '2',
        'trace over hot-patched method failed: ' + traceSummary(tr2).join(' | '));
      const afterVal = await ev('UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestMotion>().Advance(1, 0.5f)');
      expect(afterVal === '60', `expected hot-patched Advance(1, 0.5f) == 60 after untrace, got ${afterVal}`);
      const cSame = await compile(project, { wait: true, ifChanged: true });
      expect(cSame.ok && cSame.unchanged && cSame.same, 'compile after trace lost "same" fast path: ' + JSON.stringify(cSame));

      // Sửa file trên đĩa NGAY TRONG LÚC đang trace: khi gỡ trace, trạng thái cuối phải theo bản mới trên đĩa
      await timeControl(project, { fixed: 0, pause: false }); // chạy theo thời gian thực để cửa sổ 0.2 s chắc chắn bao trọn lúc ghi đĩa ở 60 ms
      const editDuring = sleep(60).then(() => {
        fs.writeFileSync(motionFile, motionOrig.replace('float delta = speed * dt;', 'float delta = speed * dt * 3f;'));
      });
      const trMid = await traceMethod(project, { method: 'BridgeSelfTest.SelfTestMotion.Advance', seconds: 0.2 });
      await editDuring;
      expect(trMid.ok && trMid.restored, 'trace with concurrent disk edit failed: ' + traceSummary(trMid).join(' | '));
      const afterMid = await ev('UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestMotion>().Advance(1, 0.5f)');
      expect(afterMid === '90', `expected disk-edited Advance(1, 0.5f) == 90 after untrace, got ${afterMid}`);

      // bước trace ngay trong scenario
      const scT = await scenario(project, [
        { trace: { method: 'BridgeSelfTest.SelfTestMotion.Advance', calls: 2 } },
      ], { keepPlaying: true, logs: 'none' });
      expect(scT.ok && scT.steps.at(-1).action === 'trace' && /2 call\(s\)/.test(scT.steps.at(-1).text || ''),
        'scenario trace step failed: ' + scenarioSummary(scT).join(' | '));

      const trBad = await traceMethod(project, { method: 'BridgeSelfTest.NoSuchType.Missing', calls: 1 });
      expect(!trBad.ok && /not found/i.test(trBad.error || ''), 'missing method did not report clear reason: ' + JSON.stringify(trBad));
      return `8 calls exact (${tr1.ms} ms, patch ${tr1.patchMs} ms, untrace ${tr1.untraceMs} ms) · mid-trace disk edit -> 90 · hotstats + "same" preserved`;
    } finally {
      await timeControl(project, { fixed: 0, pause: false }).catch(() => {});
      await stopPlay();
      fs.writeFileSync(motionFile, motionOrig);
      await compile(project, { wait: true });
    }
  });
  await step('trace: overlap guard, mid-trace compile on traced method, abandoned TTL expiry + autoApply, domain reload', async () => {
    const motionFile = path.join(dir, 'SelfTestMotion.cs');
    const motionOrig = fs.readFileSync(motionFile, 'utf8');
    const targetOrig = fs.readFileSync(target, 'utf8');
    const waitTraceRunning = async (maxMs = 5000) => {
      const t0 = Date.now();
      while (Date.now() - t0 < maxMs) {
        const r = await call(project, 'trace', { body: { action: 'read' }, timeoutMs: 5000 });
        if (r?.running) return r;
        await sleep(15);
      }
      throw new Error('trace did not enter running state within ' + maxMs + ' ms');
    };
    const waitValue = async (expr, want, maxMs = 8000) => {
      const t0 = Date.now();
      let last = null;
      while (Date.now() - t0 < maxMs) {
        await sleep(50);
        last = await ev(expr).catch(() => null);
        if (last === want) return Date.now() - t0;
      }
      throw new Error(`expected ${expr} == ${want}, got ${last}`);
    };
    await stopPlay();
    try {
      await call(project, 'tree', { body: { scene }, timeoutMs: 30000 });
      const p = await runCmd(project, 'play', { scene });
      expect(p.ok !== false, 'play: ' + (p.error || p.text));
      await timeControl(project, { fixed: 60, pause: true });
      await ev('var old = UnityEngine.GameObject.Find("Mover"); if (old != null) UnityEngine.Object.DestroyImmediate(old); var go = new UnityEngine.GameObject("Mover", typeof(BridgeSelfTest.SelfTestMotion)); go.transform.position = UnityEngine.Vector3.zero; return 1;');

      // 1) UnityLab.Trace.Begin / End với traceId không active: no-op rẻ và tuyệt đối không ném ngoại lệ
      const noopRes = await ev('long t0; bool b = UnityLab.Trace.Begin(987654, out t0); UnityLab.Trace.End(987654, 0L, null, null, null, null, true, new System.Exception("boom")); return b + ":" + t0;');
      expect(noopRes === 'False:0', 'inactive Trace.Begin/End was not a clean no-op: ' + noopRes);

      // 2) Chồng 2 lệnh trace khi đang có trace chạy: từ chối rõ ràng và không làm hỏng savedAutoOn
      expect(autoApply(project), 'could not start autoApply');
      await sleep(200);
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 5;'));
      await waitValue(`${find}.Value()`, '46');
      fs.writeFileSync(target, targetOrig);
      await waitValue(`${find}.Value()`, '42');

      const pFirst = traceMethod(project, { method: 'BridgeSelfTest.SelfTestMotion.Advance', calls: 3 });
      await waitTraceRunning();
      const trSecond = await traceMethod(project, { method: 'BridgeSelfTest.SelfTestTarget.Value', calls: 1 });
      expect(!trSecond.ok && /another trace is already active/i.test(trSecond.error || ''),
        'overlapping trace should be rejected cleanly: ' + JSON.stringify(trSecond));
      await timeControl(project, { step: 3 });
      const rFirst = await pFirst;
      expect(rFirst.ok && rFirst.restored && rFirst.totalCalls === 3,
        'first trace broke after overlapping call: ' + traceSummary(rFirst).join(' | '));
      // savedAutoOn không bị hỏng sau lệnh chồng bị từ chối: sửa file không gọi compile vẫn tự áp
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 6;'));
      await waitValue(`${find}.Value()`, '47');
      fs.writeFileSync(target, targetOrig);
      await waitValue(`${find}.Value()`, '42');
      stopAutoApply(project);

      // 3) Sửa chính thân hàm đang được trace giữa chừng + compile: vừa chạy code mới vừa giữ bọc trace tới hết cửa sổ, sau untrace giữ bản mới sạch
      const pMidCompile = traceMethod(project, { method: 'BridgeSelfTest.SelfTestMotion.Advance', calls: 4, max: 10 });
      await waitTraceRunning();
      await timeControl(project, { step: 2 }); // 2 lời gọi đầu chạy thân cũ (* 1f -> trả 1)
      fs.writeFileSync(
        motionFile,
        motionOrig.replace(
          '        public float Advance(int step, float dt)',
          '        // shifted span mid-trace\n        public float Advance(int step, float dt)'
        ).replace('float delta = speed * dt;', 'float delta = speed * dt * 4f;')
      );
      const cMid = await compile(project);
      expect(cMid.ok && cMid.hot && cMid.patched >= 1, 'mid-trace compile on traced method failed: ' + compileSummary(cMid).join(' | '));
      await timeControl(project, { step: 2 }); // 2 lời gọi sau chạy thân mới (* 4f -> trả 4) và vẫn đi qua Trace.Begin/End
      const rMidCompile = await pMidCompile;
      expect(rMidCompile.ok && rMidCompile.restored && rMidCompile.totalCalls === 4,
        'mid-trace compiled trace did not finish with 4 calls: ' + traceSummary(rMidCompile).join(' | '));
      const midNums = rMidCompile.entries.map((e) => Number(e.return));
      const midRets = rMidCompile.entries.map((e) => e.return).join(',');
      expect(midNums.length === 4 && midNums[0] > 0 && midNums[0] === midNums[1] && Math.abs(midNums[2] - midNums[0] * 4) < 1e-3 && midNums[2] === midNums[3],
        `expected mid-trace returns [x,x,4x,4x] (old then new body still traced), got ${midRets}`);
      const afterCleanNew = await ev('UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestMotion>().Advance(1, 0.5f)');
      expect(afterCleanNew === '120', `expected clean new Advance(1, 0.5f) == 120 after untrace, got ${afterCleanNew}`);
      fs.writeFileSync(motionFile, motionOrig);
      const cRevertMotion = await compile(project);
      expect(cRevertMotion.ok, 'revert motion after mid-trace compile: ' + compileSummary(cRevertMotion).join(' | '));

      // 4) Gọi thẳng endpoint /trace MÀ KHÔNG gọi /untrace (giả lập client chết), chờ quá hạn, sửa hàm khác + compile -> gỡ bọc trace, hàm đích chạy gốc, autoApply hoạt động lại
      expect(autoApply(project), 'could not restart autoApply for expiry test');
      await sleep(200);
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 3;'));
      await waitValue(`${find}.Value()`, '44');
      fs.writeFileSync(target, targetOrig);
      await waitValue(`${find}.Value()`, '42');

      const stDead = await status(project, 5000);
      const port = await hotDaemon(project);
      const deadKey = stDead.processId * 1000000 + stDead.domain;
      const deadTraceId = 424242;
      let rawTr = await hotPost(port, 'trace', {
        domain: deadKey,
        clientProject: norm(project),
        messages: stDead.messageDriver === true,
        messageProxies: stDead.messageProxies === true,
        method: 'BridgeSelfTest.SelfTestMotion.Advance',
        traceId: deadTraceId,
        captureArgs: true,
        seconds: 0.1,
      });
      if (rawTr.status === 'needctx') {
        rawTr = await hotPost(port, 'trace', {
          domain: deadKey,
          ctx: await hotCtx(project),
          clientProject: norm(project),
          messages: stDead.messageDriver === true,
          messageProxies: stDead.messageProxies === true,
          method: 'BridgeSelfTest.SelfTestMotion.Advance',
          traceId: deadTraceId,
          captureArgs: true,
          seconds: 0.1,
        });
      }
      expect(rawTr.status === 'patch' && rawTr.leaseMs >= 1000 && rawTr.leaseMs <= 5000,
        'direct /trace failed or missing leaseMs: ' + JSON.stringify(rawTr));
      const rawApply = await call(project, 'hotpatch', {
        body: { patches: rawTr.patches, seq: rawTr.seq, daemon: rawTr.daemon, newTypes: rawTr.newTypes, ephemeral: true },
        timeoutMs: 30000,
      });
      expect(rawApply.ok !== false, 'applying direct trace patch failed: ' + JSON.stringify(rawApply));
      const rawStart = await call(project, 'trace', {
        body: { action: 'start', id: deadTraceId, method: rawTr.resolvedMethod, frames: 5000, ttlMs: rawTr.leaseMs, hasArgs: true },
        timeoutMs: 10000,
      });
      expect(rawStart.ok !== false, 'starting Unity trace for dead-client test failed: ' + JSON.stringify(rawStart));
      await timeControl(project, { step: 1 });
      const activeRead = await call(project, 'trace', { body: { action: 'read' }, timeoutMs: 5000 });
      expect(activeRead.totalCalls >= 1, 'direct trace did not record initial call: ' + JSON.stringify(activeRead));

      // Không gọi /untrace: chờ quá hạn lease rồi sửa thân một hàm khác + compile
      await sleep(rawTr.leaseMs + 300);
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 10;'));
      const cExpired = await compile(project);
      expect(cExpired.ok && cExpired.hot, 'compile after trace expiry failed: ' + compileSummary(cExpired).join(' | '));
      expect(!(cExpired.methods || []).some((m) => m.includes('Advance')),
        'patch after trace expiry still wrapped Advance: ' + JSON.stringify(cExpired.methods));
      expect((await ev(`${find}.Value()`)) === '51', 'edited sibling method did not update to 51');
      // Kiểm chứng hàm đích chạy lại đúng mã gốc và không còn nhảy vào Trace.Begin(deadTraceId)
      await call(project, 'trace', { body: { action: 'start', id: deadTraceId, method: 'probe', calls: 10 }, timeoutMs: 5000 });
      const origRet = await ev('UnityEngine.Object.FindFirstObjectByType<BridgeSelfTest.SelfTestMotion>().Advance(1, 0.5f)');
      const probeRead = await call(project, 'trace', { body: { action: 'read' }, timeoutMs: 5000 });
      await call(project, 'trace', { body: { action: 'stop' }, timeoutMs: 5000 });
      expect(origRet === '30' && probeRead.totalCalls === 0,
        `expected unwrapped original Advance == 30 with 0 trace hits, got ret=${origRet}, hits=${probeRead.totalCalls}`);

      // autoApply phải tự hoạt động lại sau khi trace mồ côi hết hạn (sửa file không gọi compile)
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 20;'));
      const autoRecoveryMs = await waitValue(`${find}.Value()`, '61');
      stopAutoApply(project);
      fs.writeFileSync(target, targetOrig);
      const cRevertTarget = await compile(project);
      expect(cRevertTarget.ok, 'revert target after expiry: ' + compileSummary(cRevertTarget).join(' | '));

      // 5) Domain reload / full compile giữa lúc đang trace: trạng thái trace sạch cả hai phía ngay lập tức
      await timeControl(project, { fixed: 0, pause: false });
      await stopPlay();
      const stEdit = await status(project, 5000);
      const editKey = stEdit.processId * 1000000 + stEdit.domain;
      const reloadTraceId = 515151;
      const trBeforeReload = await hotPost(port, 'trace', {
        domain: editKey,
        clientProject: norm(project),
        method: 'BridgeSelfTest.SelfTestTarget.Value',
        traceId: reloadTraceId,
        captureArgs: true,
        calls: 50,
      });
      expect(trBeforeReload.status === 'patch', 'pre-reload /trace failed: ' + JSON.stringify(trBeforeReload));
      await call(project, 'hotpatch', {
        body: { patches: trBeforeReload.patches, seq: trBeforeReload.seq, daemon: trBeforeReload.daemon, ephemeral: true },
        timeoutMs: 30000,
      });
      await call(project, 'trace', { body: { action: 'start', id: reloadTraceId, method: 'BridgeSelfTest.SelfTestTarget.Value', calls: 50 }, timeoutMs: 10000 });
      // Kích biên dịch đủ + nạp lại domain ngay giữa lúc trace 515151 còn ~30 s lease
      fs.writeFileSync(motionFile, motionOrig.replace('// Selftest code', '// Selftest code (domain reload check)'));
      const cFull = await compile(project, { hot: false, wait: true });
      expect(cFull.ok && cFull.compiled, 'full compile mid-trace failed: ' + compileSummary(cFull).join(' | '));
      const readAfterReload = await call(project, 'trace', { body: { action: 'read' }, timeoutMs: 5000 });
      expect(readAfterReload.ok === false && /no trace running/i.test(readAfterReload.error || ''),
        'Unity trace state not clean after domain reload: ' + JSON.stringify(readAfterReload));
      // Daemon cũng phải sạch activeTrace (không báo busy, bản vá sau không bọc lại Value)
      const pAfterReload = traceMethod(project, { method: 'BridgeSelfTest.SelfTestTarget.Value', calls: 1 });
      await waitTraceRunning();
      await ev(`${find}.Value()`);
      const rAfterReload = await pAfterReload;
      expect(rAfterReload.ok && rAfterReload.restored && rAfterReload.totalCalls === 1,
        'trace after domain reload failed (daemon state dirty?): ' + traceSummary(rAfterReload).join(' | '));

      return `overlap rejected cleanly · mid-trace compile returns=${midRets}->120 · abandoned lease (${rawTr.leaseMs} ms) expired + autoApply ${autoRecoveryMs} ms · reload clean`;
    } finally {
      stopAutoApply(project);
      await timeControl(project, { fixed: 0, pause: false }).catch(() => {});
      await stopPlay();
      fs.writeFileSync(motionFile, motionOrig);
      fs.writeFileSync(target, targetOrig);
      await compile(project, { wait: true });
    }
  });
  await step('cli server (serve): output + exit code parity with direct CLI, survives server kill mid-way', async () => {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    await stopCliServers({ project });
    const warm = spawnSync(process.execPath, [cli, 'eval', '1 + 1', '--game', project], { encoding: 'utf8' });
    expect(warm.status === 0 && /^2\r?$/m.test(warm.stdout), 'warm eval failed: ' + warm.stdout + warm.stderr);
    let st = null;
    for (let i = 0; i < 30; i++) {
      st = await queryCliServer(project);
      if (st.running) break;
      await sleep(50);
    }
    expect(st?.running && st.pid > 0, 'CLI server did not auto-start: ' + JSON.stringify(st));

    const stripTiming = (s) => String(s || '').replace(/· \d+ ms/g, '· X ms').trim();
    const viaOk = spawnSync(process.execPath, [cli, 'eval', '40 + 2', '--game', project], { encoding: 'utf8' });
    const dirOk = spawnSync(process.execPath, [cli, 'eval', '40 + 2', '--game', project, '--no-serve'], { encoding: 'utf8' });
    expect(viaOk.status === 0 && viaOk.status === dirOk.status, `exit mismatch: serve=${viaOk.status} direct=${dirOk.status}`);
    expect(stripTiming(viaOk.stdout) === stripTiming(dirOk.stdout) && viaOk.stderr === dirOk.stderr,
      `output mismatch:\nserve: ${viaOk.stdout}\ndirect: ${dirOk.stdout}`);

    const viaBad = spawnSync(process.execPath, [cli, 'eval', 'nope_missing_ident_xyz', '--game', project], { encoding: 'utf8' });
    const dirBad = spawnSync(process.execPath, [cli, 'eval', 'nope_missing_ident_xyz', '--game', project, '--no-serve'], { encoding: 'utf8' });
    expect(viaBad.status === 1 && viaBad.status === dirBad.status, `error exit mismatch: serve=${viaBad.status} direct=${dirBad.status}`);
    expect(stripTiming(viaBad.stdout) === stripTiming(dirBad.stdout), `error stdout mismatch:\nserve: ${viaBad.stdout}\ndirect: ${dirBad.stdout}`);

    const viaHelp = spawnSync(process.execPath, [cli, 'help', 'scenario', '--game', project], { encoding: 'utf8' });
    const dirHelp = spawnSync(process.execPath, [cli, 'help', 'scenario', '--game', project, '--no-serve'], { encoding: 'utf8' });
    expect(viaHelp.status === 0 && viaHelp.stdout === dirHelp.stdout, 'help scenario mismatch between serve and --no-serve');

    const viaFlagH = spawnSync(process.execPath, [cli, 'shot', '-h', '--game', project], { encoding: 'utf8' });
    const dirFlagH = spawnSync(process.execPath, [cli, 'shot', '-h', '--game', project, '--no-serve'], { encoding: 'utf8' });
    expect(viaFlagH.status === 0 && viaFlagH.stdout === dirFlagH.stdout, 'shot -h mismatch between serve and --no-serve');

    const viaUnk = spawnSync(process.execPath, [cli, 'foo', '--game', project], { encoding: 'utf8' });
    const dirUnk = spawnSync(process.execPath, [cli, 'foo', '--game', project, '--no-serve'], { encoding: 'utf8' });
    expect(viaUnk.status === 1 && dirUnk.status === 1 && viaUnk.stderr === dirUnk.stderr && /unknown command "foo"/.test(viaUnk.stderr),
      `unknown command mismatch:\nserve(${viaUnk.status}): ${viaUnk.stderr}\ndirect(${dirUnk.status}): ${dirUnk.stderr}`);

    const viaStdin = spawnSync(process.execPath, [cli, 'eval', '-', '--game', project], { input: 'return 6 * 7;', encoding: 'utf8' });
    expect(viaStdin.status === 0 && /^42\r?$/m.test(viaStdin.stdout), 'stdin via serve failed: ' + viaStdin.stdout + viaStdin.stderr);

    // kill server ngay lúc đang xử lý một lệnh dở dang -> lệnh sau vẫn chạy sạch
    const oldPid = st.pid;
    const inflight = spawn(process.execPath, [cli, 'eval', 'System.Threading.Thread.Sleep(800); return 77;', '--game', project], { stdio: 'pipe' });
    const inflightDone = new Promise((res) => inflight.on('close', () => res()));
    const tInflight = Date.now();
    while (Date.now() - tInflight < 5000 && inflight.exitCode === null) {
      const [srvNow, pkNow] = await Promise.all([
        queryCliServer(project).catch(() => null),
        peekUnity(project, 500).catch(() => null),
      ]);
      if ((srvNow?.active ?? 0) >= 1 && pkNow?.currentCommand === 'eval') break;
      await sleep(20);
    }
    try { process.kill(oldPid); } catch (e) { debugSwallow('selftest.cliserve.killOld', e); }
    await inflightDone;
    const afterKill = spawnSync(process.execPath, [cli, 'eval', '99 + 1', '--game', project], { encoding: 'utf8' });
    expect(afterKill.status === 0 && /^100\r?$/m.test(afterKill.stdout), 'command after mid-flight server kill failed: ' + afterKill.stdout + afterKill.stderr);
    return `PID ${oldPid} killed mid-flight -> next command ok · help/-h/unknown parity ok`;
  });
  await step('shared editor: FIFO turn queue + holder notice, <=5s dead-holder auto-release, foreign compile error isolation', async () => {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const spawnCliHandle = (cliArgs) => {
      const child = spawn(process.execPath, [cli, ...cliArgs], { stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
      let stdout = '', stderr = '';
      child.stdout.on('data', (c) => { stdout += c.toString('utf8'); });
      child.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
      const done = new Promise((resolve) => {
        child.on('close', (code, signal) => resolve({ code, signal, stdout, stderr, pid: child.pid }));
      });
      return { child, done, out: () => stdout + stderr };
    };
    const waitLeaseSession = async (wantSess, maxMs = 8000) => {
      const t0 = Date.now();
      while (Date.now() - t0 < maxMs) {
        const ls = readSharedLease(dataDir, project);
        if (ls && !ls.stale && ls.session === wantSess) return ls;
        await sleep(30);
      }
      throw new Error(`lease was not acquired by ${wantSess} within ${maxMs} ms`);
    };
    const waitQueuedWaiter = async (handle, wantSess, wantHolder, maxMs = 5000) => {
      const t0 = Date.now();
      const wantNotice = new RegExp(`waiting for Editor turn: held by ${wantHolder}\\b`);
      while (Date.now() - t0 < maxMs) {
        const inQueue = readSharedQueue(dataDir, project).some((t) => !t.stale && t.session === wantSess);
        if (inQueue && wantNotice.test(handle.out())) return;
        if (handle.child.exitCode !== null) break;
        await sleep(25);
      }
      throw new Error(
        `${wantSess} did not queue behind ${wantHolder} within ${maxMs} ms ` +
        `(exit=${handle.child.exitCode}, queue=${JSON.stringify(readSharedQueue(dataDir, project).map((t) => t.session))}, out=${handle.out()})`
      );
    };

    await stopPlay();
    await sharedRelease(project, { force: true });

    // 1) Hai tiến trình CLI cùng gọi scenario có Play vào một Editor -> chạy tuần tự, cái sau in người giữ; --no-wait trả về ngay kèm thông tin người giữ
    const p1Steps = JSON.stringify([{ play: scene }, { wait: { ms: 3500 } }, { eval: 'UnityEngine.Application.isPlaying', expect: 'True' }]);
    const p2Steps = JSON.stringify([{ play: scene }, { wait: { ms: 120 } }, { eval: 'UnityEngine.Application.isPlaying', expect: 'True' }]);
    // Khởi nóng CLI server trước để đo đúng thời gian phản hồi --no-wait (~80 ms) và tránh đua lúc cold-start
    spawnSync(process.execPath, [cli, 'status', '--game', project], { encoding: 'utf8' });
    const h1 = spawnCliHandle(['scenario', '--as', 'sess1', '--game', project, '--steps', p1Steps]);
    let h2 = null;
    try {
      await waitLeaseSession('sess1');

      h2 = spawnCliHandle(['scenario', '--as', 'sess2', '--game', project, '--steps', p2Steps]);
      await waitQueuedWaiter(h2, 'sess2', 'sess1', 5000);

      const whoOut = spawnSync(process.execPath, [cli, 'who', '--game', project], { encoding: 'utf8' });
      expect(whoOut.status === 0 && /Holder:\s+sess1\b/.test(whoOut.stdout), 'who command did not report sess1 holder: ' + whoOut.stdout);

      const tNoWait = Date.now();
      const noWaitOut = spawnSync(process.execPath, [cli, 'scenario', '--as', 'sess3', '--no-wait', '--game', project, '--steps', JSON.stringify([{ play: scene }])], { encoding: 'utf8' });
      const noWaitMs = Date.now() - tNoWait;
      expect(noWaitOut.status === 1 && /held by sess1/.test(noWaitOut.stdout + noWaitOut.stderr),
        '--no-wait did not exit immediately with sess1 holder info: ' + noWaitOut.stdout + noWaitOut.stderr);
      expect(noWaitMs < 1500, `--no-wait took too long (${noWaitMs} ms)`);

      const [r1, r2] = await Promise.all([h1.done, h2.done]);
      expect(r1.code === 0, 'sess1 scenario failed: ' + r1.stdout + r1.stderr);
      expect(r2.code === 0, 'sess2 scenario failed: ' + r2.stdout + r2.stderr);
      expect(/waiting for Editor turn: held by sess1/.test(r2.stdout + r2.stderr),
        'sess2 did not print holder sess1 while waiting: ' + r2.stdout + r2.stderr);

      // --no-wait chỉ từ chối khi Unity bận việc KHÁC: lệnh chậm của chính mình (main thread >1 s) phải chạy xong, không bị hủy giữa chừng, không in "waiting on"
      const ownSlow = spawnSync(process.execPath, [cli, 'eval', 'System.Threading.Thread.Sleep(2500); return "own-slow";', '--no-wait', '--game', project], { encoding: 'utf8' });
      expect(ownSlow.status === 0 && /own-slow/.test(ownSlow.stdout) && !/waiting on Unity Editor|busy \(--no-wait\)/.test(ownSlow.stdout + ownSlow.stderr),
        '--no-wait aborted or announced its own slow command: ' + ownSlow.stdout + ownSlow.stderr);
    } finally {
      try { h1.child.kill(); } catch { /* */ }
      if (h2) { try { h2.child.kill(); } catch { /* */ } }
      await Promise.all([h1.done, h2 ? h2.done : Promise.resolve()]);
    }

    // 2) Tiến trình giữ lượt bị kill giữa lúc đang Play -> lượt tự nhả trong <= 5 s, tiến trình chờ vào lượt và chạy thành công
    const doomedSteps = JSON.stringify([{ play: scene }, { wait: { ms: 20000 } }]);
    const doomed = spawnCliHandle(['scenario', '--as', 'doomed', '--no-serve', '--game', project, '--steps', doomedSteps]);
    let survivor = null;
    let reclaimMs = 0;
    try {
      await waitLeaseSession('doomed');
      // Chờ Unity thật sự vào Play để kiểm luôn nhánh tự thoát Play của người giữ bị kill
      const tPlay = Date.now();
      while (Date.now() - tPlay < 8000) {
        if ((await status(project, 1500))?.isPlaying) break;
        await sleep(50);
      }
      survivor = spawnCliHandle(['scenario', '--as', 'survivor', '--game', project, '--steps', p2Steps]);
      await waitQueuedWaiter(survivor, 'survivor', 'doomed', 5000);
      const tKill = Date.now();
      try { doomed.child.kill(); } catch (e) { debugSwallow('selftest.shared.killDoomed', e); }
      await waitLeaseSession('survivor', 5000);
      reclaimMs = Date.now() - tKill;
      expect(reclaimMs <= 5000, `dead holder lease took ${reclaimMs} ms > 5000 ms to auto-release`);
      const survRes = await survivor.done;
      await doomed.done;
      expect(survRes.code === 0, 'survivor scenario after doomed kill failed: ' + survRes.stdout + survRes.stderr);
      expect(/held by doomed/.test(survRes.stdout + survRes.stderr), 'survivor did not report waiting on doomed: ' + survRes.stdout);
    } finally {
      try { doomed.child.kill(); } catch (e) { debugSwallow('selftest.shared.killDoomed', e); }
      if (survivor) { try { survivor.child.kill(); } catch { /* */ } }
      await Promise.all([doomed.done, survivor ? survivor.done : Promise.resolve()]);
    }

    // 3) Lỗi biên dịch do phiên khác (sessA) được báo rõ "not from your changes" + tên file/lỗi, và không chặn eval / scenario đọc của sessB
    const brokenFile = path.join(dir, 'BrokenBySessA.cs');
    try {
      fs.writeFileSync(brokenFile, 'namespace BridgeSelfTest { public class BrokenBySessA { public int Bad() => ; } }\n');
      const compA = spawnSync(process.execPath, [cli, 'compile', '--as', 'sessA', '--game', project], { encoding: 'utf8' });
      expect(compA.status === 1 && /BrokenBySessA\.cs/.test(compA.stdout) && !/not from your changes/i.test(compA.stdout),
        'sessA own compile error was misclassified: ' + compA.stdout + compA.stderr);

      const compB = spawnSync(process.execPath, [cli, 'compile', '--as', 'sessB', '--game', project], { encoding: 'utf8' });
      expect(compB.status === 1 && /BrokenBySessA\.cs/.test(compB.stdout) && /sessA/.test(compB.stdout) && /not from your changes/i.test(compB.stdout),
        'sessB compile did not attribute foreign error to sessA: ' + compB.stdout + compB.stderr);

      const evalB = spawnSync(process.execPath, [cli, 'eval', '40 + 2', '--as', 'sessB', '--game', project], { encoding: 'utf8' });
      expect(evalB.status === 0 && /^42\r?$/m.test(evalB.stdout),
        'sessB eval failed despite loaded assemblies being intact: ' + evalB.stdout + evalB.stderr);
      expect(/BrokenBySessA\.cs/.test(evalB.stdout) && /not from your changes/i.test(evalB.stdout),
        'sessB eval did not surface foreign compile error note: ' + evalB.stdout);

      const scenB = spawnSync(process.execPath, [cli, 'scenario', '--as', 'sessB', '--game', project, '--steps', JSON.stringify([{ eval: '21 * 2', expect: '42' }])], { encoding: 'utf8' });
      expect(scenB.status === 0 && /not from your changes/i.test(scenB.stdout),
        'sessB non-C# scenario was blocked by sessA compile error: ' + scenB.stdout + scenB.stderr);
    } finally {
      fs.rmSync(brokenFile, { force: true });
      fs.rmSync(brokenFile + '.meta', { force: true });
      await compile(project, { wait: true });
      await sharedRelease(project, { force: true });
    }

    // 4) Scenario hỏng giữ Play mở phải nhả lượt Editor ngay; phiên khác gọi --from bị chặn (exit 1, nêu tên phiên giữ Play) mà không tắt Play
    try {
      const keepFailSteps = JSON.stringify([{ play: scene }, { eval: '1', expect: '2' }]);
      const keepResSteps = JSON.stringify([{ play: scene }, { eval: '1', expect: '1' }]);
      const failA = spawnSync(process.execPath, [cli, 'scenario', '--as', 'sessKeepA', '--logs', 'none', '--game', project, '--steps', keepFailSteps], { encoding: 'utf8' });
      expect(failA.status === 1 && /Play mode kept open/.test(failA.stdout), 'sessKeepA failing scenario did not keep Play open: ' + failA.stdout + failA.stderr);
      const qFree = spawnSync(process.execPath, [cli, 'who', '--game', project], { encoding: 'utf8' });
      expect(qFree.status === 0 && /Holder:\s+none\b/.test(qFree.stdout), 'kept Play did not immediately release Editor turn lease: ' + qFree.stdout);
      expect((await status(project, 5000))?.isPlaying === true, 'Play was not kept open after sessKeepA failure');

      const fromCross = spawnSync(process.execPath, [cli, 'scenario', '--as', 'sessKeepB', '--from', '2', '--logs', 'none', '--game', project, '--steps', keepResSteps], { encoding: 'utf8' });
      const crossText = (fromCross.stdout || '') + (fromCross.stderr || '');
      expect(fromCross.status === 1 && /sessKeepA/.test(crossText), 'cross-session --from did not fail naming sessKeepA: ' + crossText);
      expect((await status(project, 5000))?.isPlaying === true, 'cross-session --from killed sessKeepA Play session');

      const fromOwner = spawnSync(process.execPath, [cli, 'scenario', '--as', 'sessKeepA', '--from', '2', '--logs', 'none', '--no-auto-shot', '--game', project, '--steps', keepResSteps], { encoding: 'utf8' });
      expect(fromOwner.status === 0 && (await status(project, 5000))?.isPlaying === false, 'owner sessKeepA --from 2 failed: ' + fromOwner.stdout + fromOwner.stderr);
    } finally {
      await stopPlay();
      await sharedRelease(project, { force: true });
    }

    // 5) Scenario có write/replace + auto-compile chỉ xin lượt 1 lần cho trọn kịch bản (đợi người giữ xong mới ghi file + compile)
    const qWriteRel = 'Assets/__BridgeSelfTest/QueuedWriteBySess2.cs';
    const qWriteAbs = path.join(project, qWriteRel);
    fs.rmSync(qWriteAbs, { force: true });
    let hHold = null, hWrite = null;
    try {
      hHold = spawnCliHandle(['scenario', '--as', 'sessHold', '--no-auto-shot', '--logs', 'none', '--game', project, '--steps', JSON.stringify([{ play: scene }, { wait: { ms: 3500 } }])]);
      await waitLeaseSession('sessHold');
      const writeSteps = JSON.stringify([
        { write: { file: qWriteRel, text: 'namespace BridgeSelfTest { public static class QueuedWriteBySess2 { public static int V() => 77; } }\n' } },
        { eval: 'BridgeSelfTest.QueuedWriteBySess2.V()', expect: '77' },
      ]);
      hWrite = spawnCliHandle(['scenario', '--as', 'sessWriter', '--no-auto-shot', '--logs', 'none', '--game', project, '--steps', writeSteps]);
      await waitQueuedWaiter(hWrite, 'sessWriter', 'sessHold', 5000);
      expect(!fs.existsSync(qWriteAbs), 'sessWriter wrote file before acquiring the Editor turn');
      const [rHold, rWrite] = await Promise.all([hHold.done, hWrite.done]);
      expect(rHold.code === 0 && rWrite.code === 0, `queued write scenario failed: hold=${rHold.code} write=${rWrite.code}\n${rWrite.stdout}${rWrite.stderr}`);
      const waitNotices = (rWrite.stdout + rWrite.stderr).match(/waiting for Editor turn: held by sessHold/g) || [];
      expect(waitNotices.length === 1, `expected exactly 1 queue wait for write+auto-compile scenario, got ${waitNotices.length}: ` + rWrite.stdout + rWrite.stderr);
    } finally {
      if (hHold) { try { hHold.child.kill(); } catch { /* */ } }
      if (hWrite) { try { hWrite.child.kill(); } catch { /* */ } }
      await Promise.all([hHold ? hHold.done : Promise.resolve(), hWrite ? hWrite.done : Promise.resolve()]);
      await stopPlay();
      fs.rmSync(qWriteAbs, { force: true });
      fs.rmSync(qWriteAbs + '.meta', { force: true });
      await compile(project, { hot: false, wait: true });
      await sharedRelease(project, { force: true });
    }
    return `FIFO sess1->sess2 ok · dead holder reclaimed in ${reclaimMs} ms (<=5000 ms) · foreign error isolated · kept-Play turn release & single-queue write ok`;
  });
  await step('scenario: fail-first summary, Play kept open on failure, --from N resume + positional file', async () => {
    const specFile = path.join(dir, 'resume-selftest.json');
    const targetOrig = fs.readFileSync(target, 'utf8');
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    await stopPlay();
    await compile(project, { wait: true, ifChanged: true });
    try {
      // 1) --from khi chưa vào Play: báo lỗi rõ ràng
      const notPlay = await scenario(project, [{ play: { scene } }, { eval: '1', expect: '1' }], { from: 2, logs: 'none' });
      expect(!notPlay.ok && /not in Play mode/i.test(notPlay.error || ''), 'expected clear error when --from used outside Play: ' + JSON.stringify(notPlay));

      // 2) Kịch bản 5 bước: bước 4 hỏng, bước 2 (ui) vốn dài nhiều dòng -> khi hỏng phải gom 1 dòng / bước đạt, lỗi + Console ở ngay đầu, giữ Play mở
      const resumeSteps = [
        { play: { scene } },
        { ui: {} },
        { eval: `var t = ${find}; t.clicks = 900; return "prep-" + t.clicks;`, expect: 'prep-900' },
        { eval: `UnityEngine.Debug.LogError("selftest-resume-step4-err"); return ${find}.Value();`, expect: '91' },
        { eval: `var t = ${find}; return t.clicks + ":" + t.Value();`, expect: '900:91' },
      ];
      fs.writeFileSync(specFile, JSON.stringify(resumeSteps, null, 2));
      const tFull0 = Date.now();
      const runFail = spawnSync(process.execPath, [cli, 'scenario', specFile, '--game', project], { encoding: 'utf8' });
      const failCliMs = Date.now() - tFull0;
      const failOut = (runFail.stdout || '') + (runFail.stderr || '');
      const failLines = (runFail.stdout || '').trim().split(/\r?\n/);
      expect(runFail.status !== 0, 'failing scenario exited 0: ' + failOut);
      expect(/^✘ scenario failed at step 4\/5 \(eval\): expected "91", got "42"/.test(failLines[0] || ''),
        'first line did not state failing step + reason: ' + (failLines[0] || failOut));
      const stepsIdx = failLines.findIndex((l) => /^Steps \(\d+\/\d+ passed\):/.test(l));
      const consoleIdx = failLines.findIndex((l) => /selftest-resume-step4-err/.test(l));
      const resumeHintIdx = failLines.findIndex((l) => /Play mode kept open.*auto-exits after 10 min without UnityLab commands.*--no-keep.*--from 4/.test(l));
      expect(stepsIdx > 0 && consoleIdx > 0 && consoleIdx < stepsIdx,
        `Console error was not placed above step list (stepsIdx=${stepsIdx}, consoleIdx=${consoleIdx}): ` + failLines.join(' || '));
      expect(resumeHintIdx > 0 && resumeHintIdx < stepsIdx,
        'Play-kept lease + resume command missing above step list: ' + failLines.join(' || '));
      const stepRows = failLines.slice(stepsIdx + 1);
      const userStepRows = stepRows.filter((l) => !/^\s*✔ 0\.\s/.test(l));
      expect(userStepRows.length === 4 && userStepRows.slice(0, 3).every((l) => /^\s*✔ [123]\.\s/.test(l)),
        'passed steps were not compacted to 1 line per step: ' + stepRows.join(' || '));
      const stAfterFail = await status(project, 5000);
      expect(stAfterFail?.isPlaying === true && (stAfterFail.keptPlayLeaseMs ?? 0) > 0,
        'Play mode was not kept open with an active bridge lease on failure: status=' + JSON.stringify(stAfterFail));

      // 3) Thay đổi đòi biên dịch đủ khi chạy --from: báo rõ cần chạy lại từ bước 1 (không lặng lẽ chạy code cũ hay làm mất trạng thái)
      fs.writeFileSync(target, targetOrig.replace('public int frames;', 'public long frames;'));
      const needFull = await scenario(project, resumeSteps, { from: 4, logs: 'none' });
      expect(!needFull.ok && /cannot hot-patch into the open Play session|without --from/i.test(scenarioSummary(needFull).join('\n')),
        '--from did not reject full-compile change clearly: ' + scenarioSummary(needFull).join(' | '));
      expect((await status(project, 5000))?.isPlaying === true, 'Play mode was lost after rejected full-compile --from');

      // 4) Sửa code vá nóng được + chạy lại từ bước 4 bằng đối số vị trí: không có bước play mới, giữ nguyên clicks=900 từ bước 3, xong tự thoát Play
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 50;'));
      const tRes0 = Date.now();
      const runPass = spawnSync(process.execPath, [cli, 'scenario', specFile, '--from', '4', '--game', project], { encoding: 'utf8' });
      const resumeCliMs = Date.now() - tRes0;
      const passOut = (runPass.stdout || '') + (runPass.stderr || '');
      expect(runPass.status === 0, '--from 4 failed: ' + passOut);
      expect(/resumed from step 4/.test(passOut) && !/\bplay ·/.test(passOut) && /900:91/.test(passOut),
        '--from 4 output unexpected (should have no play step and preserve clicks=900): ' + passOut);
      expect((await status(project, 5000))?.isPlaying === false, 'completed --from 4 scenario did not auto-exit Play at the end');

      // Đo đối chứng cùng một scenario 5 bước hỏng ở bước 4 -> sửa code -> chạy lại TỪ ĐẦU (cả Play nhanh lẫn Play fresh có domain reload)
      fs.writeFileSync(target, targetOrig);
      await compile(project, { wait: true, ifChanged: true });
      spawnSync(process.execPath, [cli, 'scenario', specFile, '--game', project], { encoding: 'utf8' });
      fs.writeFileSync(target, targetOrig.replace('public int Value() => secret + 1;', 'public int Value() => secret + 50;'));
      const tRerun0 = Date.now();
      const rerunFull = spawnSync(process.execPath, [cli, 'scenario', specFile, '--game', project], { encoding: 'utf8' });
      const rerunFromStartMs = Date.now() - tRerun0;
      expect(rerunFull.status === 0 && /900:91/.test(rerunFull.stdout || ''),
        'full rerun from step 1 failed: ' + (rerunFull.stdout || '') + (rerunFull.stderr || ''));

      // 5) Dọn Play thừa: bước hỏng giữ Play mở (clicks=777), lệnh scenario mới không có --from phải tự thoát Play cũ và vào Play sạch (clicks=0)
      const dirty = await scenario(project, [
        { play: { scene } },
        { eval: `${find}.clicks = 777; return 1;` },
        { eval: '1', expect: '2' },
      ], { logs: 'none' });
      expect(!dirty.ok && dirty.playKept && (await status(project, 5000))?.isPlaying === true, 'dirty setup did not keep Play open');
      const tClean0 = Date.now();
      const freshRun = await scenario(project, [
        { play: { scene } },
        { eval: `${find}.clicks`, expect: '0' },
      ], { logs: 'none' });
      const fullCleanMs = Date.now() - tClean0;
      expect(freshRun.ok, 'subsequent scenario without --from did not reset leftover Play: ' + scenarioSummary(freshRun).join(' | '));
      expect((await status(project, 5000))?.isPlaying === false, 'Play still open after fresh scenario');

      // 6) Hạn tự thoát Play phía bridge (CLI đã chết) + gia hạn khi có lệnh UnityLab + --no-keep / keepOnFail: false
      const noKeepJs = await scenario(project, [{ play: { scene } }, { eval: '1', expect: '2' }], { keepOnFail: false, logs: 'none' });
      expect(!noKeepJs.ok && !noKeepJs.playKept && (await status(project, 5000))?.isPlaying === false,
        'keepOnFail: false did not exit Play immediately: ' + scenarioSummary(noKeepJs).join(' | '));
      const noKeepCli = spawnSync(process.execPath, [
        cli, 'scenario', '--no-keep', '--logs', 'none', '--game', project,
        '--steps', JSON.stringify([{ play: { scene } }, { eval: '1', expect: '2' }]),
      ], { encoding: 'utf8' });
      expect(noKeepCli.status !== 0 && !/Play mode kept open/.test(noKeepCli.stdout || '') && (await status(project, 5000))?.isPlaying === false,
        '--no-keep CLI did not exit Play immediately: ' + noKeepCli.stdout + noKeepCli.stderr);

      const leaseCli = spawnSync(process.execPath, [
        cli, 'scenario', '--keep-minutes', '0.025', '--logs', 'none', '--game', project,
        '--steps', JSON.stringify([{ play: { scene } }, { eval: '1', expect: '2' }]),
      ], { encoding: 'utf8' });
      expect(leaseCli.status !== 0 && /auto-exits after 1\.5 s without UnityLab commands/.test(leaseCli.stdout || ''),
        'short --keep-minutes lease note missing in CLI output: ' + leaseCli.stdout + leaseCli.stderr);
      const pk1 = await peekUnity(project, 1500);
      expect(pk1.isPlaying === true && pk1.keptPlayLeaseMs > 0,
        'bridge did not hold active Play lease right after CLI exited: ' + JSON.stringify(pk1));
      // Gửi 1 lệnh thật ở ~900 ms để gia hạn; tới 1800 ms (> 1500 ms gốc) Play vẫn phải còn sống
      await sleep(900);
      const evTouch = await evaluate(project, '1 + 1');
      expect(evTouch.ok, 'eval during kept-Play lease failed: ' + JSON.stringify(evTouch));
      await sleep(900);
      const pk2 = await peekUnity(project, 1500);
      expect(pk2.isPlaying === true && pk2.keptPlayLeaseMs > 0,
        'UnityLab command did not refresh the kept-Play idle timer: ' + JSON.stringify(pk2));
      // Không gửi thêm lệnh nào quá 1.5 s -> bridge tự thoát Play dù tiến trình CLI đã kết thúc từ trước
      await sleep(1900);
      const stExpired = await status(project, 5000);
      expect(stExpired?.isPlaying === false && (stExpired.keptPlayLeaseMs ?? 0) === 0,
        'bridge did not auto-exit kept Play after idle timeout: ' + JSON.stringify(stExpired));

      return `5-step fail CLI ${failCliMs} ms -> hot-fix + --from 4 CLI ${resumeCliMs} ms vs rerun from step 1 ${rerunFromStartMs} ms · 1.5s bridge lease & --no-keep ok`;
    } finally {
      fs.rmSync(specFile, { force: true });
      await stopPlay();
      fs.writeFileSync(target, targetOrig);
      await compile(project, { wait: true });
    }
  });
  await step('verification guards: shot ref (resize, region, overlay, missing ref, transparent warning), non-silent empty logs, honest Console status, auto final shot', async () => {
    const refDir = path.join(project, 'Library', 'UnityLab', 'shots', 'ref-selftest');
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    fs.rmSync(refDir, { recursive: true, force: true });
    fs.mkdirSync(refDir, { recursive: true });
    await stopPlay();
    await compile(project, { wait: true, ifChanged: true });
    try {
      // 1) Auto final-frame shot + trung thực trạng thái Console (chỉ báo "no Console errors" khi thật sự đọc được logs)
      const rAuto = await scenario(project, [
        { play: { scene } },
        { eval: '1 + 1', expect: '2' },
      ], { keepPlaying: true, logs: 'error' });
      const sumAuto = scenarioSummary(rAuto).join('\n');
      expect(rAuto.ok && rAuto.shots.length === 1 && rAuto.autoShot && fs.existsSync(rAuto.autoShot),
        'scenario with play and no shot did not capture auto final shot: ' + sumAuto);
      expect(rAuto.steps.some((s) => s.action === 'shot (auto)'), 'missing shot (auto) step: ' + sumAuto);
      expect(rAuto.logsRead === true && /Console: no Console errors since start/.test(sumAuto),
        'missing verified Console clean line: ' + sumAuto);
      const sumUnverified = scenarioSummary({ ...rAuto, logsRead: false, logsError: 'simulated bridge timeout' }).join('\n');
      expect(!/no Console errors/.test(sumUnverified) && /⚠ Console \(error\) could not be read: simulated bridge timeout/.test(sumUnverified),
        'scenarioSummary claimed clean Console when logsRead failed: ' + sumUnverified);

      // 2) So ảnh thiết kế ngoài {shot: {ref}}: khác kích thước (160x120 vs 320x240), overlay 50%, thiếu ref không tự lưu, cảnh báo vùng trong suốt, vùng lệch lớn nhất
      const baseShot = path.join(refDir, 'base-320x240.png');
      const rBase = await runCmd(project, 'playshot', { out: baseShot, w: 320, h: 240 });
      expect(rBase.ok !== false && fs.existsSync(baseShot), 'base playshot failed: ' + JSON.stringify(rBase));
      const img0 = readPng(baseShot);
      const rw = 160, rh = 120;
      const halfData = new Uint8Array(rw * rh * 4);
      for (let y = 0; y < rh; y++) {
        for (let x = 0; x < rw; x++) {
          const k00 = ((y * 2) * img0.width + (x * 2)) * 4;
          const k10 = k00 + 4;
          const k01 = k00 + img0.width * 4;
          const k11 = k01 + 4;
          const dst = (y * rw + x) * 4;
          for (let c = 0; c < 4; c++) halfData[dst + c] = (img0.data[k00 + c] + img0.data[k10 + c] + img0.data[k01 + c] + img0.data[k11 + c] + 2) >> 2;
        }
      }
      const refHalf = path.join(refDir, 'design-160x120.png');
      writePng(refHalf, { width: rw, height: rh, data: halfData });
      const transData = new Uint8Array(halfData);
      for (let y = 0; y < 36; y++) for (let x = 0; x < rw; x++) transData[(y * rw + x) * 4 + 3] = 0; // 30% trong suốt (layer PSD bị ẩn)
      const refTrans = path.join(refDir, 'design-transparent.png');
      writePng(refTrans, { width: rw, height: rh, data: transData });
      const missingRef = path.join(refDir, 'never-created-ref.png');

      const rRef = await scenario(project, [
        { shot: { out: path.join(refDir, 's-match.png'), w: 320, h: 240, ref: refHalf, fit: 'stretch', tolerance: 20, threshold: 0.03 } },
        { shot: { out: path.join(refDir, 's-trans.png'), w: 320, h: 240, ref: refTrans, fit: 'stretch', tolerance: 20, threshold: 0.5 } },
        { shot: { out: path.join(refDir, 's-miss.png'), w: 320, h: 240, ref: missingRef } },
        { set: { path: 'Canvas/Panel', values: { color: [0, 1, 0, 1] } } },
        { shot: { out: path.join(refDir, 's-diff.png'), w: 320, h: 240, ref: refHalf, fit: 'stretch', threshold: 0.01 } },
      ], { stopOnError: false, keepPlaying: true, logs: 'none' });
      const st = rRef.steps;
      expect(st[0].ok && /ref 160x120 -> 320x240 stretch/.test(st[0].text || '') && fs.existsSync(st[0].diff) && fs.existsSync(st[0].overlay),
        'resized matching ref failed or missing diff/overlay: ' + JSON.stringify(st[0]));
      expect(/⚠ reference image has .*transparent pixels/i.test(st[1].text || ''),
        'transparent PSD layer warning missing: ' + JSON.stringify(st[1]));
      expect(!st[2].ok && /reference image not found/i.test(st[2].error || '') && !fs.existsSync(missingRef),
        'missing ref must fail and never auto-save: ' + JSON.stringify(st[2]));
      expect(!st[4].ok && /largest diff region \[\d+, \d+, \d+, \d+\]/.test(st[4].text || '') && st[4].largestRegion?.pixels > 0 &&
        rRef.shots.includes(st[4].diff) && rRef.shots.includes(st[4].overlay) && fs.existsSync(st[4].diff) && fs.existsSync(st[4].overlay),
        'changed UI panel against ref did not fail with largestRegion + diff + overlay: ' + JSON.stringify(st[4]));

      // Kiểm chứng thêm region [x, y, w, h] và fit: "contain" khác tỉ lệ khung
      const modPng = path.join(refDir, 'mod-patch.png');
      const modData = new Uint8Array(img0.data);
      for (let y = 150; y < 180; y++) {
        for (let x = 200; x < 240; x++) {
          const k = (y * img0.width + x) * 4;
          modData[k] = 255; modData[k + 1] = 0; modData[k + 2] = 220; modData[k + 3] = 255;
        }
      }
      writePng(modPng, { width: img0.width, height: img0.height, data: modData });
      const regClean = compareRefPng(modPng, refHalf, { region: [10, 10, 80, 60], tolerance: 20, threshold: 0.03 });
      const regDirty = compareRefPng(modPng, refHalf, { region: [190, 140, 60, 50], tolerance: 20, threshold: 0.02 });
      expect(regClean.ok && !regDirty.ok && regDirty.largestRegion?.pixels >= 1000,
        `region scoping failed: clean=${JSON.stringify(regClean)} dirty=${JSON.stringify(regDirty)}`);

      const refContain = path.join(refDir, 'contain-160x80.png');
      const shotLetterbox = path.join(refDir, 'letterbox-320x240.png');
      const blue160x80 = new Uint8Array(160 * 80 * 4);
      for (let i = 0; i < blue160x80.length; i += 4) { blue160x80[i] = 30; blue160x80[i + 1] = 90; blue160x80[i + 2] = 210; blue160x80[i + 3] = 255; }
      writePng(refContain, { width: 160, height: 80, data: blue160x80 });
      const lb320x240 = new Uint8Array(320 * 240 * 4);
      for (let y = 0; y < 240; y++) {
        for (let x = 0; x < 320; x++) {
          const k = (y * 320 + x) * 4;
          const inContent = y >= 40 && y < 200;
          lb320x240[k] = inContent ? 30 : 0; lb320x240[k + 1] = inContent ? 90 : 0; lb320x240[k + 2] = inContent ? 210 : 0; lb320x240[k + 3] = 255;
        }
      }
      writePng(shotLetterbox, { width: 320, height: 240, data: lb320x240 });
      const cContain = compareRefPng(shotLetterbox, refContain, { fit: 'contain', threshold: 0.005 });
      expect(cContain.ok && cContain.same, 'fit: "contain" failed on letterboxed screenshot: ' + JSON.stringify(cContain));

      // 3) logs không im lặng khi Console có bài mà filter/types/since loại hết
      await ev('UnityEngine.Debug.Log("selftest-console-has-entries"); return 1;');
      const cliLogs = spawnSync(process.execPath, [cli, 'logs', '--game', project, '--filter', '__never_match_selftest_404__'], { encoding: 'utf8' });
      expect(cliLogs.status === 0 && /\d+ entries exist in Console, but none matched.*filter="__never_match_selftest_404__"/.test(cliLogs.stdout || ''),
        'CLI logs was silent on empty filter result: ' + (cliLogs.stdout || cliLogs.stderr));
      const scLogs = await scenario(project, [{ logs: { filter: '__never_match_selftest_404__' } }], { keepPlaying: true, logs: 'none' });
      expect(scLogs.ok && /\d+ entries exist in Console, but none matched/.test(scLogs.steps[0]?.text || ''),
        'scenario logs step was silent on empty filter result: ' + JSON.stringify(scLogs));

      // 4) --no-auto-shot tắt tự chụp cuối phiên
      const cliNoShot = spawnSync(process.execPath, [
        cli, 'scenario', '--game', project, '--no-auto-shot', '--logs', 'none',
        '--steps', JSON.stringify([{ play: { scene } }, { eval: '1', expect: '1' }]),
      ], { encoding: 'utf8' });
      expect(cliNoShot.status === 0 && !/shot \(auto\)/.test(cliNoShot.stdout || ''),
        '--no-auto-shot still captured auto shot: ' + (cliNoShot.stdout || cliNoShot.stderr));
      if (rAuto.autoShot) fs.rmSync(rAuto.autoShot, { force: true });

      return `ref resize+region+contain+overlay ok · missing ref guarded · transparent warned · empty logs explicit · autoShot ok`;
    } finally {
      await stopPlay();
      fs.rmSync(refDir, { recursive: true, force: true });
    }
  });
  await step('cli ergonomics: unknown command suggestion, help <cmd> / --help schema, short play/stop/shot, non-zero exit codes', async () => {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const shotTmp = path.join(project, 'Library', 'UnityLab', 'shots', 'cli-short-selftest.png');
    fs.rmSync(shotTmp, { force: true });
    await stopPlay();
    await compile(project, { wait: true, ifChanged: true });
    try {
      // 1) Lệnh lạ: báo ngắn gọn + gợi ý gần nhất, KHÔNG đổ nguyên màn HELP dài, mã thoát != 0
      const u1 = spawnSync(process.execPath, [cli, 'foo'], { encoding: 'utf8' });
      const u1Text = ((u1.stdout || '') + (u1.stderr || '')).trim();
      expect(u1.status !== 0 && /^✘ unknown command "foo"/.test(u1Text) && u1Text.split(/\r?\n/).length <= 4 && !/install and update the bridge/.test(u1Text),
        'unknown command "foo" dumped full HELP or exited 0: ' + u1Text);
      const u2 = spawnSync(process.execPath, [cli, 'screenshot'], { encoding: 'utf8' });
      expect(u2.status !== 0 && /did you mean "shot"\?/.test((u2.stdout || '') + (u2.stderr || '')),
        'alias suggestion missing for "screenshot": ' + (u2.stdout || '') + (u2.stderr || ''));
      const u3 = spawnSync(process.execPath, [cli, 'scneario'], { encoding: 'utf8' });
      expect(u3.status !== 0 && /did you mean "scenario"\?/.test((u3.stdout || '') + (u3.stderr || '')),
        'typo suggestion missing for "scneario": ' + (u3.stdout || '') + (u3.stderr || ''));
      const uHelpBad = spawnSync(process.execPath, [cli, 'help', 'notacmd'], { encoding: 'utf8' });
      expect(uHelpBad.status !== 0 && /unknown command "notacmd"/.test((uHelpBad.stdout || '') + (uHelpBad.stderr || '')),
        'help <unknown> did not fail cleanly');

      // 2) help <cmd> và <cmd> --help: đầy đủ cú pháp, cờ, toàn bộ schema bước của scenario + ví dụ chạy được
      const h1 = spawnSync(process.execPath, [cli, 'help', 'scenario'], { encoding: 'utf8' });
      const h2 = spawnSync(process.execPath, [cli, 'scenario', '--help'], { encoding: 'utf8' });
      const h3 = spawnSync(process.execPath, [cli, 'shot', '-h'], { encoding: 'utf8' });
      expect(h1.status === 0 && h2.status === 0 && h1.stdout === h2.stdout, 'help scenario != scenario --help');
      expect(h3.status === 0 && /--ref <design\.png>/.test(h3.stdout || '') && /--region/.test(h3.stdout || ''), 'shot -h missing options: ' + h3.stdout);
      const { SCENARIO_ACTIONS } = await import('./client.mjs');
      for (const act of SCENARIO_ACTIONS) {
        expect(new RegExp(`\\b${act}\\b`).test(h1.stdout || ''), `help scenario missing step action "${act}"`);
      }
      expect(/--from <N>/.test(h1.stdout) && /--no-keep/.test(h1.stdout) && /--keep-minutes/.test(h1.stdout) && /--no-auto-shot/.test(h1.stdout) && /Examples:/i.test(h1.stdout),
        'help scenario missing flags or examples');

      // 3) Lệnh ngắn play / shot / stop + mã thoát != 0 khi lỗi (kể cả --raw)
      const shotOutsidePlay = spawnSync(process.execPath, [cli, 'shot', shotTmp, '--game', project], { encoding: 'utf8' });
      expect(shotOutsidePlay.status !== 0 && /not in Play mode/i.test((shotOutsidePlay.stdout || '') + (shotOutsidePlay.stderr || '')),
        'shot outside Play did not exit non-zero: ' + shotOutsidePlay.stdout + shotOutsidePlay.stderr);

      const pRun = spawnSync(process.execPath, [cli, 'play', scene, '--game', project], { encoding: 'utf8' });
      expect(pRun.status === 0 && (await status(project, 5000))?.isPlaying === true, 'short play failed: ' + pRun.stdout + pRun.stderr);

      const sRun = spawnSync(process.execPath, [cli, 'shot', shotTmp, '--w', '320', '--h', '240', '--game', project], { encoding: 'utf8' });
      expect(sRun.status === 0 && fs.existsSync(shotTmp), 'short shot failed: ' + sRun.stdout + sRun.stderr);

      const sBadRef = spawnSync(process.execPath, [cli, 'shot', shotTmp, '--w', '320', '--h', '240', '--ref', path.join(dir, 'no-such-ref.png'), '--game', project], { encoding: 'utf8' });
      expect(sBadRef.status !== 0, 'shot with missing --ref exited 0: ' + sBadRef.stdout + sBadRef.stderr);

      const stRun = spawnSync(process.execPath, [cli, 'stop', '--game', project], { encoding: 'utf8' });
      expect(stRun.status === 0 && (await status(project, 5000))?.isPlaying === false, 'short stop failed: ' + stRun.stdout + stRun.stderr);

      // Kiểm chứng --raw vẫn trả mã thoát != 0 khi lệnh lỗi
      const evRawFail = spawnSync(process.execPath, [cli, 'eval', 'broken_syntax(', '--raw', '--game', project], { encoding: 'utf8' });
      expect(evRawFail.status !== 0 && JSON.parse(evRawFail.stdout).ok === false,
        'eval --raw on compile error exited 0: status=' + evRawFail.status + ' out=' + evRawFail.stdout);
      const editRawFail = spawnSync(process.execPath, [cli, 'edit', '--scene', scene, '--ops', '[{"op":"delete","path":"NoSuchNode_999"}]', '--raw', '--game', project], { encoding: 'utf8' });
      expect(editRawFail.status !== 0 && JSON.parse(editRawFail.stdout).ok === false,
        'edit --raw on failure exited 0: status=' + editRawFail.status + ' out=' + editRawFail.stdout);

      return 'unknown cmd suggested · help/--help covers all scenario actions · short play/shot/stop ok · failing --raw exits 1';
    } finally {
      await stopPlay();
      fs.rmSync(shotTmp, { force: true });
      fs.rmSync(shotTmp.replace(/\.png$/i, '.diff.png'), { force: true });
      fs.rmSync(shotTmp.replace(/\.png$/i, '.overlay.png'), { force: true });
    }
  });
  await step('scenario write / replace: single-call replace + play + eval expect, write new script, mid-Play hot replace, non-unique & path-escape rejected', async () => {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const targetOrig = fs.readFileSync(target, 'utf8');
    const targetRel = 'Assets/__BridgeSelfTest/SelfTestTarget.cs';
    const helperRel = 'Assets/__BridgeSelfTest/SelfTestScenarioWrite.cs';
    const helperAbs = path.join(project, helperRel);
    const outsideAbs = path.join(path.dirname(project), '__unitylab_escape_must_not_exist__.txt');
    fs.rmSync(outsideAbs, { force: true });
    fs.rmSync(helperAbs, { force: true });
    await stopPlay();
    await compile(project, { wait: true, ifChanged: true });
    try {
      // 1) Một lần gọi CLI duy nhất: replace sửa C# + tự compile + play + eval expect đạt (tiết kiệm 1 lượt gọi model)
      const oneCallSteps = [
        { replace: { file: targetRel, old: 'public int Value() => secret + 1;', new: 'public int Value() => secret + 300;' } },
        { play: { scene } },
        { eval: `${find}.Value()`, expect: '341' },
      ];
      const oneCall = spawnSync(process.execPath, [
        cli, 'scenario', '--game', project, '--no-auto-shot', '--logs', 'none',
        '--steps', JSON.stringify(oneCallSteps),
      ], { encoding: 'utf8' });
      expect(oneCall.status === 0 && /replaced 1 match/.test(oneCall.stdout || '') && /compile \(auto\)/.test(oneCall.stdout || ''),
        'single-call replace + play + eval failed: ' + (oneCall.stdout || '') + (oneCall.stderr || ''));

      // 2) Sửa code bằng replace ngay GIỮA phiên Play: tự vá nóng không làm mất trạng thái Play
      const midPlay = await scenario(project, [
        { play: { scene } },
        { eval: `${find}.clicks = 55; return ${find}.Value();`, expect: '341' },
        { replace: { file: targetRel, old: 'public int Value() => secret + 300;', new: 'public int Value() => secret + 400;' } },
        { eval: `${find}.clicks + ":" + ${find}.Value()`, expect: '55:441' },
      ], { autoShot: false, logs: 'none' });
      expect(midPlay.ok && midPlay.steps.some((s) => s.action === 'compile (auto)' && /hot-patched/i.test(s.text || '')),
        'mid-Play replace did not hot-patch and preserve state: ' + scenarioSummary(midPlay).join(' | '));

      // 3) write tạo file C# mới trong project -> tự biên dịch đủ rồi chạy eval ngay trong cùng scenario
      const writeNew = await scenario(project, [
        { write: { file: helperRel, text: 'namespace BridgeSelfTest { public static class SelfTestScenarioWrite { public static int Ping() => 987; } }\n' } },
        { eval: 'BridgeSelfTest.SelfTestScenarioWrite.Ping()', expect: '987' },
      ], { autoShot: false, logs: 'none' });
      expect(writeNew.ok, 'write new C# file + eval in one scenario failed: ' + scenarioSummary(writeNew).join(' | '));

      // 4) An toàn: old không khớp hoặc khớp > 1 chỗ (!all) phải báo lỗi và KHÔNG ghi đè file; đường dẫn thoát ra ngoài project phải bị từ chối
      const dupText = '// DUP_TAG\n// DUP_TAG\n' + fs.readFileSync(helperAbs, 'utf8');
      fs.writeFileSync(helperAbs, dupText, 'utf8');
      const nonUnique = await scenario(project, [
        { replace: { file: helperRel, old: '// DUP_TAG', new: '// CHANGED' } },
      ], { autoShot: false, logs: 'none' });
      expect(!nonUnique.ok && /matched 2 places/i.test(nonUnique.steps[0]?.error || '') && fs.readFileSync(helperAbs, 'utf8') === dupText,
        'non-unique replace did not fail cleanly without modifying file: ' + JSON.stringify(nonUnique));

      const missingOld = await scenario(project, [
        { replace: { file: helperRel, old: '// NEVER_IN_FILE_XYZ', new: '// X' } },
      ], { autoShot: false, logs: 'none' });
      expect(!missingOld.ok && /not found/i.test(missingOld.steps[0]?.error || '') && fs.readFileSync(helperAbs, 'utf8') === dupText,
        'missing old snippet modified file or did not fail: ' + JSON.stringify(missingOld));

      const allReplace = await scenario(project, [
        { replace: { file: helperRel, old: '// DUP_TAG', new: '// ALL_OK', all: true } },
      ], { autoShot: false, logs: 'none' });
      expect(allReplace.ok && /replaced 2 occurrence/.test(allReplace.steps[0]?.text || ''), 'replace with all: true failed: ' + JSON.stringify(allReplace));

      const escapeRel = await scenario(project, [
        { write: { file: '../__unitylab_escape_must_not_exist__.txt', text: 'nope' } },
      ], { autoShot: false, logs: 'none' });
      expect(!escapeRel.ok && /outside the project folder/i.test(escapeRel.steps[0]?.error || '') && !fs.existsSync(outsideAbs),
        'relative path escape was not blocked: ' + JSON.stringify(escapeRel));

      const escapeAbs = await scenario(project, [
        { write: { file: outsideAbs, text: 'nope' } },
      ], { autoShot: false, logs: 'none' });
      expect(!escapeAbs.ok && /outside the project folder/i.test(escapeAbs.steps[0]?.error || '') && !fs.existsSync(outsideAbs),
        'absolute path escape was not blocked: ' + JSON.stringify(escapeAbs));

      return 'single-call replace+play+eval ok · mid-Play hot replace ok · write new .cs ok · non-unique & path-escape blocked';
    } finally {
      await stopPlay();
      fs.rmSync(outsideAbs, { force: true });
      fs.rmSync(helperAbs, { force: true });
      fs.rmSync(helperAbs + '.meta', { force: true });
      fs.writeFileSync(target, targetOrig, 'utf8');
      await compile(project, { hot: false, wait: true });
    }
  });
  await step('compile: static analysis (Microsoft.Unity.Analyzers)', async () => {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const targetOrig = fs.readFileSync(target, 'utf8');
    const legacyAbs = path.join(dir, 'SelfTestLegacyWarn.cs');
    await stopPlay();
    await ev(`EditorSceneManager.OpenScene(${JSON.stringify(scene)}); return "ok";`);
    await compile(project, { wait: true, ifChanged: true });
    try {
      // 1) Cấy lỗi nhóm bug (UNT0008 null-propagation trên UnityEngine.Object) vào thân hàm: trả cảnh báo nhưng vẫn vá nóng thành công
      edit('public int Value() => secret + 1;', 'public int Value() { var _ = gameObject?.name; return secret + 701; }');
      let rBug = await compile(project, { wait: true });
      // Ngân sách phân tích 200 ms (sau lần đầu) cố ý ngắn để không làm chậm vá nóng; máy tải nặng có thể hết giờ: thử lại 1 lần với thân hàm khác (cùng kết quả 742)
      if (/static analysis timed out/.test(rBug.analyzeNote || '')) {
        edit('var _ = gameObject?.name; return', 'var _ = gameObject?.name; var __ = 0; return');
        rBug = await compile(project, { wait: true });
      }
      expect(rBug.ok && !rBug.stalled && rBug.hot && rBug.patched >= 1,
        'hot-patch with bug warning failed: ' + compileSummary(rBug).join(' | '));
      expect(Array.isArray(rBug.warnings) && rBug.warnings.some((w) => w.id === 'UNT0008' && w.group === 'bug')
        && compileSummary(rBug).some((l) => /SelfTestTarget\.cs\(\d+,\d+\): warning UNT0008:.*\[bug\]/.test(l)),
        'missing UNT0008 [bug] warning: ' + compileSummary(rBug).join(' | '));
      expect((await ev(`${find}.Value()`)) === '742', 'patched Value() != 742 despite warning');

      // 2) --strict: coi cảnh báo nhóm bug là lỗi, mã thoát khác 0 và chặn áp bản vá mới
      edit('return secret + 701;', 'return secret + 702;');
      const rStrict = await compile(project, { wait: true, strict: true });
      expect(!rStrict.ok && rStrict.strictFailed && !rStrict.patched
        && (rStrict.errors || []).some((e) => /error UNT0008:.*\[bug, --strict\]/.test(e)),
        '--strict did not reject bug warning: ' + compileSummary(rStrict).join(' | '));
      expect((await ev(`${find}.Value()`)) === '742', '--strict unexpectedly applied hot-patch');

      const cliStrict = spawnSync(process.execPath, [cli, 'compile', '--game', project, '--wait', '--strict'], { encoding: 'utf8' });
      expect(cliStrict.status !== 0 && /error UNT0008:.*\[bug, --strict\]/.test((cliStrict.stdout || '') + (cliStrict.stderr || '')),
        'CLI compile --strict did not exit non-zero: ' + (cliStrict.stdout || '') + (cliStrict.stderr || ''));

      // CLI compile thường (mã thoát 0) ghi số cảnh báo theo mã luật vào usage.jsonl
      edit('return secret + 702;', 'return secret + 703;');
      const cliWarn = spawnSync(process.execPath, [cli, 'compile', '--game', project, '--wait'], { encoding: 'utf8' });
      expect(cliWarn.status === 0 && /warning UNT0008:.*\[bug\]/.test(cliWarn.stdout || ''),
        'CLI compile with bug warning failed: ' + (cliWarn.stdout || '') + (cliWarn.stderr || ''));
      expect((usageReport(project).warningsByRule?.UNT0008 || 0) >= 1, 'usage.jsonl did not record UNT0008 warning count');

      // 3) --no-analyze: tắt hoàn toàn phân tích tĩnh
      edit('return secret + 703;', 'return secret + 704;');
      const rNo = await compile(project, { wait: true, noAnalyze: true });
      expect(rNo.ok && rNo.hot && Array.isArray(rNo.warnings) && rNo.warnings.length === 0
        && !compileSummary(rNo).some((l) => /UNT\d{4}/.test(l)),
        '--no-analyze still emitted warnings: ' + compileSummary(rNo).join(' | '));
      expect((await ev(`${find}.Value()`)) === '745', '--no-analyze did not patch Value()');

      // 4) File có sẵn cảnh báo cũ ở hàm khác: sửa hàm sạch KHÔNG xả cảnh báo cũ; --analyze perf bật nhóm perf chỉ trên hàm đổi
      fs.writeFileSync(target, targetOrig, 'utf8');
      fs.writeFileSync(legacyAbs, `using UnityEngine;
namespace BridgeSelfTest
{
    public class SelfTestLegacyWarn : MonoBehaviour
    {
        public string OldBuggy() => gameObject?.name;
        public int CleanEdit() => 10;
    }
}
`, 'utf8');
      const rBase = await compile(project, { hot: false, wait: true });
      expect(rBase.ok && !rBase.stalled, 'legacy baseline compile failed: ' + compileSummary(rBase).join(' | '));
      await flushHotSnapshots();

      fs.writeFileSync(legacyAbs, fs.readFileSync(legacyAbs, 'utf8').replace('CleanEdit() => 10;', 'CleanEdit() => 20;'), 'utf8');
      const rClean = await compile(project, { wait: true });
      expect(rClean.ok && rClean.hot && rClean.warnings.length === 0,
        'pre-existing file warning leaked into clean method edit: ' + JSON.stringify(rClean.warnings));

      fs.writeFileSync(legacyAbs, fs.readFileSync(legacyAbs, 'utf8').replace('CleanEdit() => 20;', 'CleanEdit() => gameObject.tag == "Player" ? 1 : 0;'), 'utf8');
      const rPerfOff = await compile(project, { wait: true });
      expect(rPerfOff.ok && rPerfOff.warnings.length === 0,
        'perf rule fired in default bug mode: ' + JSON.stringify(rPerfOff.warnings));
      const rPerfOn = await compile(project, { wait: true, analyze: 'perf' });
      expect(rPerfOn.ok && rPerfOn.warnings.length === 1 && rPerfOn.warnings[0].id === 'UNT0002' && rPerfOn.warnings[0].group === 'perf',
        '--analyze perf did not report only new UNT0002: ' + JSON.stringify(rPerfOn.warnings));

      // 5) scenario tự compile gắn cảnh báo ở bước compile đầu
      edit('public int Value() => secret + 1;', 'public int Value() { var _ = gameObject?.name; return secret + 705; }');
      const sc = await scenario(project, [{ eval: `${find}.Value()`, expect: '746' }], { autoShot: false, logs: 'none' });
      expect(sc.ok && sc.steps[0]?.action === 'compile' && /warning UNT0008:.*\[bug\]/.test(sc.steps[0]?.text || '')
        && Array.isArray(sc.warnings) && sc.warnings.some((w) => w.id === 'UNT0008'),
        'scenario auto-compile missing UNT0008 warning: ' + scenarioSummary(sc).join(' | '));

      return 'bug warn+patch ok · --strict blocks · --no-analyze quiet · old file warnings suppressed · --analyze perf ok · scenario+usage ok';
    } finally {
      fs.rmSync(legacyAbs, { force: true });
      fs.rmSync(legacyAbs + '.meta', { force: true });
      fs.writeFileSync(target, targetOrig, 'utf8');
      await compile(project, { hot: false, wait: true });
      await flushHotSnapshots();
    }
  });
  await step('ref-check: edit/set warnings, strict rollback + SHA-256, compile deleted-script & field-rename, check clean scene', async () => {
    const holderRel = 'Assets/__BridgeSelfTest/SelfTestRefHolder.cs';
    const holderAbs = path.join(project, holderRel);
    const assetCsRel = 'Assets/__BridgeSelfTest/SelfTestRefAsset.cs';
    const assetCsAbs = path.join(project, assetCsRel);
    const spriteRel = 'Assets/__BridgeSelfTest/SelfTestSprite.png';
    const spriteAbs = path.join(project, spriteRel);
    const cfgRel = 'Assets/__BridgeSelfTest/SelfTestCfg.asset';
    const cfgAbs = path.join(project, cfgRel);
    const sceneAbs = path.join(project, scene);
    const sha256File = (f) => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex');
    try {
      await stopPlay();
      fs.writeFileSync(holderAbs, `namespace BridgeSelfTest
{
    public class SelfTestRefHolder : UnityEngine.MonoBehaviour
    {
        public UnityEngine.GameObject linked;
        public UnityEngine.Sprite badge;
        public UnityEngine.Events.UnityEvent onAction;
        public int gauge = 7;
        public void Ping() { gauge++; }
    }
}
`, 'utf8');
      fs.writeFileSync(assetCsAbs, `namespace BridgeSelfTest
{
    public class SelfTestRefAsset : UnityEngine.ScriptableObject
    {
        public UnityEngine.Sprite badge;
        public UnityEngine.Events.UnityEvent onTrigger;
        public int tier = 1;
        public void PingAsset() { tier++; }
    }
}
`, 'utf8');
      fs.writeFileSync(spriteAbs, Buffer.from(
        'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
        'base64'
      ));
      const c0 = await compile(project, { hot: false, wait: true });
      expect(c0.ok && !c0.stalled, 'compile SelfTestRefHolder failed: ' + compileSummary(c0).join(' | '));
      await flushHotSnapshots();
      await ev(`
        AssetDatabase.ImportAsset("${spriteRel}", ImportAssetOptions.ForceUpdate);
        var imp = AssetImporter.GetAtPath("${spriteRel}") as TextureImporter;
        if (imp != null && imp.textureType != TextureImporterType.Sprite) {
          imp.textureType = TextureImporterType.Sprite;
          imp.spriteImportMode = SpriteImportMode.Single;
          imp.SaveAndReimport();
        }
        return "ok";
      `);

      // 1) edit thêm component còn field ObjectReference rỗng -> cảnh báo đúng đường dẫn & tên field
      const rEdit = await call(project, 'edit', {
        body: {
          scene,
          ops: [
            { op: 'create', path: 'RefTarget' },
            { op: 'create', path: 'RefNode', components: ['BridgeSelfTest.SelfTestRefHolder'] },
          ],
        },
        timeoutMs: 60000,
      });
      expect(rEdit.ok && rEdit.warnings?.unassignedCount === 2
        && /RefNode \[SelfTestRefHolder\]\.linked: unassigned reference/.test(rEdit.warnings?.text || '')
        && /RefNode \[SelfTestRefHolder\]\.badge: unassigned reference/.test(rEdit.warnings?.text || ''),
        'edit did not warn about unassigned fields: ' + JSON.stringify(rEdit));

      // 2) set gán đủ cả field trỏ GameObject trong scene lẫn field trỏ asset + nối listener hợp lệ -> hết cảnh báo
      const rSet = await call(project, 'set', {
        body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { linked: 'go:RefTarget', badge: spriteRel, gauge: 42 } },
        timeoutMs: 60000,
      });
      expect(rSet.ok && !rSet.warnings, 'set still reported warnings after wiring: ' + JSON.stringify(rSet));

      const rListen = await call(project, 'edit', {
        body: { scene, ops: [{ op: 'listen', path: 'RefNode', event: 'onAction', target: 'RefNode', component: 'SelfTestRefHolder', method: 'Ping' }] },
        timeoutMs: 60000,
      });
      expect(rListen.ok && !rListen.warnings, 'listen wiring failed: ' + JSON.stringify(rListen));

      const rClean = await checkRefs(project, { scene });
      expect(rClean.ok && rClean.brokenCount === 0 && rClean.unassignedCount === 0 && /0 wiring issues/.test(rClean.text || ''),
        'check on clean scene failed: ' + JSON.stringify(rClean));

      const rScenChk = await scenario(project, [{ check: { scene } }], { autoShot: false, logs: 'none' });
      expect(rScenChk.ok && /0 wiring issues/.test(rScenChk.steps[0]?.text || ''),
        'scenario {check} failed: ' + scenarioSummary(rScenChk).join(' | '));

      // 3a) Inspector.Set với strict: true trên component có cả sceneRef (linked) lẫn assetRef (badge):
      // gây lỗi broken -> hoàn tác sạch cả 2 field trong bộ nhớ, không bẩn scene và giữ nguyên SHA-256 của file .unity trên đĩa
      const sceneShaBefore = sha256File(sceneAbs);
      const rSetStrict = await call(project, 'set', {
        body: {
          scene,
          path: 'RefNode',
          component: 'SelfTestRefHolder',
          strict: true,
          values: {
            linked: null,
            gauge: 99,
            'onAction.m_PersistentCalls.m_Calls[0].m_MethodName': 'MissingMethod',
          },
        },
        timeoutMs: 60000,
      });
      expect(rSetStrict.ok === false && rSetStrict.rolledBack === true && /strict check failed/i.test(rSetStrict.error || ''),
        'strict set did not roll back broken reference: ' + JSON.stringify(rSetStrict));
      expect(sha256File(sceneAbs) === sceneShaBefore, 'strict set modified .unity file hash on disk during rollback');
      const memAfterSetStrict = await ev(`
        var sc = SceneManager.GetActiveScene();
        var node = GameObject.Find("RefNode");
        var tgt = GameObject.Find("RefTarget");
        var h = node != null ? node.GetComponent<BridgeSelfTest.SelfTestRefHolder>() : null;
        return (h != null && h.linked == tgt && tgt != null && h.badge != null && h.gauge == 42
          && h.onAction.GetPersistentMethodName(0) == "Ping" && !sc.isDirty).ToString();
      `);
      expect(memAfterSetStrict === 'True', 'strict set rollback lost scene/asset refs or left scene dirty: ' + memAfterSetStrict);

      // 3b) Assets.AssetSet với strict: true trên ScriptableObject .asset: hoàn tác sạch tham chiếu + tên + không ghi đè hash trên đĩa
      const rMkAsset = await call(project, 'edit', {
        body: { ops: [{ op: 'createAsset', path: cfgRel, type: 'BridgeSelfTest.SelfTestRefAsset', values: { badge: spriteRel, tier: 7 } }] },
        timeoutMs: 60000,
      });
      expect(rMkAsset.ok, 'createAsset SelfTestCfg failed: ' + JSON.stringify(rMkAsset));
      await ev(`
        var cfg = AssetDatabase.LoadAssetAtPath<BridgeSelfTest.SelfTestRefAsset>("${cfgRel}");
        UnityEditor.Events.UnityEventTools.AddVoidPersistentListener(cfg.onTrigger, cfg.PingAsset);
        EditorUtility.SetDirty(cfg);
        AssetDatabase.SaveAssetIfDirty(cfg);
        return "ok";
      `);
      const cfgShaBefore = sha256File(cfgAbs);
      const rAssetStrict = await call(project, 'set', {
        body: {
          asset: cfgRel,
          strict: true,
          values: {
            badge: null,
            tier: 88,
            'onTrigger.m_PersistentCalls.m_Calls[0].m_MethodName': 'MissingAssetMethod',
          },
        },
        timeoutMs: 60000,
      });
      expect(rAssetStrict.ok === false && rAssetStrict.rolledBack === true && /strict check failed/i.test(rAssetStrict.error || ''),
        'strict AssetSet did not roll back broken reference: ' + JSON.stringify(rAssetStrict));
      expect(sha256File(cfgAbs) === cfgShaBefore, 'strict AssetSet modified .asset file hash on disk during rollback');
      const memAfterAssetStrict = await ev(`
        var cfg = AssetDatabase.LoadAssetAtPath<BridgeSelfTest.SelfTestRefAsset>("${cfgRel}");
        return (cfg != null && cfg.name == "SelfTestCfg" && cfg.badge != null && cfg.tier == 7
          && cfg.onTrigger.GetPersistentMethodName(0) == "PingAsset" && !EditorUtility.IsDirty(cfg)).ToString();
      `);
      expect(memAfterAssetStrict === 'True', 'strict AssetSet rollback lost asset ref/name or left dirty: ' + memAfterAssetStrict);

      // 3c) Edit.Run với strict: true làm đứt tham chiếu -> hoàn tác cả 2 field trong bộ nhớ và giữ nguyên SHA-256 file .unity trên đĩa
      const rStrict = await call(project, 'edit', {
        body: {
          scene,
          strict: true,
          ops: [
            { op: 'set', path: 'RefNode', component: 'SelfTestRefHolder', values: { badge: null, gauge: 77 } },
            { op: 'delete', path: 'RefTarget' },
          ],
        },
        timeoutMs: 60000,
      });
      expect(rStrict.ok === false && rStrict.rolledBack === true && /strict check failed/i.test(rStrict.error || ''),
        'strict edit did not roll back broken reference: ' + JSON.stringify(rStrict));
      expect(sha256File(sceneAbs) === sceneShaBefore, 'strict edit modified .unity file hash on disk during rollback');
      const memAfterEditStrict = await ev(`
        var sc = SceneManager.GetActiveScene();
        var node = GameObject.Find("RefNode");
        var tgt = GameObject.Find("RefTarget");
        var h = node != null ? node.GetComponent<BridgeSelfTest.SelfTestRefHolder>() : null;
        return (h != null && tgt != null && h.linked == tgt && h.badge != null && h.gauge == 42 && !sc.isDirty).ToString();
      `);
      expect(memAfterEditStrict === 'True', 'strict edit rollback lost scene/asset refs or left scene dirty: ' + memAfterEditStrict);

      // 3d) Lỗi tồn đọng mức unassigned không phát dòng nhiễu đơn lẻ; chỉ lỗi tồn đọng mức broken mới báo dòng riêng
      await call(project, 'set', { body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { badge: null } }, timeoutMs: 60000 });
      const rTouchUnassigned = await call(project, 'set', {
        body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { gauge: 43 } },
        timeoutMs: 60000,
      });
      expect(rTouchUnassigned.ok && !rTouchUnassigned.warnings,
        'pre-existing unassigned emitted standalone noise: ' + JSON.stringify(rTouchUnassigned.warnings));

      await call(project, 'set', {
        body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { 'onAction.m_PersistentCalls.m_Calls[0].m_MethodName': 'BrokenPre' } },
        timeoutMs: 60000,
      });
      const rTouchBroken = await call(project, 'set', {
        body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { gauge: 44 } },
        timeoutMs: 60000,
      });
      expect(rTouchBroken.ok && /1 pre-existing broken issue remains on touched objects/.test(rTouchBroken.warnings?.text || ''),
        'pre-existing broken did not warn on touched object: ' + JSON.stringify(rTouchBroken.warnings));
      await call(project, 'set', {
        body: { scene, path: 'RefNode', component: 'SelfTestRefHolder', values: { badge: spriteRel, gauge: 42, 'onAction.m_PersistentCalls.m_Calls[0].m_MethodName': 'Ping' } },
        timeoutMs: 60000,
      });

      // 4) Đổi tên field serialize thiếu [FormerlySerializedAs] khi scene đã lưu gauge: 42 (kèm lỗi analyzer UNT0008):
      // warnings chỉ chứa UNT0008 (không trộn refWarnings), refWarnings chứa cảnh báo field cũ, compileSummary in analyzer trước rồi tới refcheck
      fs.writeFileSync(holderAbs, `namespace BridgeSelfTest
{
    public class SelfTestRefHolder : UnityEngine.MonoBehaviour
    {
        public UnityEngine.GameObject linked;
        public UnityEngine.Sprite badge;
        public UnityEngine.Events.UnityEvent onAction;
        public int meter = 7;
        public void Ping() { var _ = gameObject?.name; meter++; }
    }
}
`, 'utf8');
      const rRen = await compile(project, { wait: true });
      expect(rRen.ok && Array.isArray(rRen.warnings) && rRen.warnings.length === 1 && rRen.warnings[0].id === 'UNT0008',
        'compile warnings must hold only analyzer warnings: ' + JSON.stringify(rRen.warnings));
      expect((rRen.refWarnings || []).some((w) => /serialized field "gauge" removed from SelfTestRefHolder/.test(w) && /FormerlySerializedAs\("gauge"\)/.test(w)),
        'compile did not warn about renamed serialized field: ' + JSON.stringify(rRen.refWarnings));
      const renSum = compileSummary(rRen);
      const idxAnalyze = renSum.findIndex((l) => /warning UNT0008:.*\[bug\]/.test(l));
      const idxRef = renSum.findIndex((l) => /⚠ .*serialized field "gauge" removed/.test(l));
      expect(idxAnalyze > 0 && idxRef > idxAnalyze,
        'compileSummary must print analyzer warnings before refcheck warnings: ' + renSum.join(' | '));

      // 5) Xóa script đang gắn trên RefNode trong scene -> compile nêu đúng tên scene, object và script bị xóa
      fs.rmSync(holderAbs, { force: true });
      fs.rmSync(holderAbs + '.meta', { force: true });
      const rDel = await compile(project, { hot: false, wait: true });
      expect(rDel.ok && (rDel.refWarnings || []).some((w) => /SelfTest\.unity: 1 object uses the deleted script SelfTestRefHolder\.cs \(RefNode\)/.test(w)),
        'compile did not warn about deleted script: ' + JSON.stringify(rDel.refWarnings));

      return 'edit/set warn -> strict set/asset/edit rollback + SHA-256 -> pre-existing filter -> compile warnings';
    } finally {
      await ev(`
        AssetDatabase.DeleteAsset("${cfgRel}");
        AssetDatabase.DeleteAsset("${spriteRel}");
        return "ok";
      `).catch(() => {});
      for (const f of [holderAbs, assetCsAbs, spriteAbs, cfgAbs]) {
        fs.rmSync(f, { force: true });
        fs.rmSync(f + '.meta', { force: true });
      }
      await call(project, 'edit', { body: { scene, ops: [{ op: 'delete', path: 'RefNode' }, { op: 'delete', path: 'RefTarget' }] }, timeoutMs: 30000 }).catch(() => {});
    }
  });
  await step('ref-check: fs.watch off in direct CLI, exclusions, delete/rename/junction <5% CPU & self-exit', async () => {
    expect(isRefWatchersEnabled() === false, 'direct CLI selftest must keep fs.watch disabled');
    const diag = inspectRefWatcher(project);
    expect(diag.enabled === false && diag.watcherCount === 0 && diag.ready === false,
      'direct CLI opened fs.watch on project: ' + JSON.stringify(diag));
    const out = execFileSync(
      process.execPath,
      [path.join(ROOT, 'bench', 'refcheck', 'test-parser-and-watch.mjs'), '--no-bench'],
      { timeout: 120000, encoding: 'utf8' }
    );
    expect(/ALL \d+ PARSER & WATCHER CHECKS PASSED\./.test(out), 'watcher test suite failed:\n' + out);
    const m = out.match(/\[watch-mutations\]\s*(\{[^\r\n]+\})/);
    expect(!!m, 'missing [watch-mutations] summary line in test output:\n' + out);
    const mut = JSON.parse(m[1]);
    for (const k of ['delete', 'rename', 'junction', 'fuse']) {
      expect(mut[k] && mut[k].afterCount === 0 && mut[k].cpuPct < 5,
        `watcher mutation ${k} failed (<5% CPU / closed check): ` + JSON.stringify(mut[k]));
    }
    return `direct CLI watchers=0 · delete ${mut.delete.cpuPct}% · rename ${mut.rename.cpuPct}% · junction ${mut.junction.cpuPct}% · fuse ${mut.fuse.cpuPct}%`;
  });
  // ---------- nạp lại lúc Play (26/11/2026, lỗi gặp trên Rap): mỗi thay đổi hoặc nạp nóng đúng, hoặc tự vào lại Play / báo rõ ----------
  const reloadFile = path.join(dir, 'ReloadProbe.cs');
  const reloadScene = 'Assets/__BridgeSelfTest/Reload.unity';
  const reloadSource = `// Selftest code (deleted after the test).
using UnityEngine;
namespace BridgeSelfTest
{
    public static class ReloadHub { public static System.Action Ping; public static int a, b; }
    public class ReloadProbe : MonoBehaviour
    {
        public int awakeV;
        void Awake() { awakeV = 1; }
        void OnEnable() { ReloadHub.Ping += PingA; }
        void OnDisable() { ReloadHub.Ping -= PingA; }
        void PingA() { ReloadHub.a++; }
        void PingB() { ReloadHub.b++; }
        public static string Probe() { ReloadHub.a = 0; ReloadHub.b = 0; ReloadHub.Ping?.Invoke(); return ReloadHub.a + "|" + ReloadHub.b; }
    }
    public class ReloadHooked : MonoBehaviour
    {
        public int setup;
        int Calc() { return 1 + 0; }
        void Awake() { setup = Calc(); }
        void OnHotReload() { setup = Calc() * 10; }
    }
}
`;
  const reloadEdit = (from, to) => {
    const t = fs.readFileSync(reloadFile, 'utf8');
    if (!t.includes(from)) throw new Error('edit spot not found: ' + from);
    fs.writeFileSync(reloadFile, t.replace(from, to));
  };
  const playReload = async () => {
    const p = await runCmd(project, 'play', { scene: reloadScene });
    expect(p.ok !== false, 'play: ' + (p.error || p.text));
  };
  await step('play reload: OnEnable / OnDisable edits re-run on live objects (old OnDisable, new OnEnable); Awake edit is reported stale; OnHotReload() hook runs', async () => {
    try {
      await stopPlay();
      fs.writeFileSync(reloadFile, reloadSource);
      const r0 = await compile(project, { hot: false, wait: true });
      expect(r0.ok, 'first compile: ' + compileSummary(r0).join(' | '));
      const made = await ev(`var sc = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
new GameObject("Probe", typeof(BridgeSelfTest.ReloadProbe)); new GameObject("Hooked", typeof(BridgeSelfTest.ReloadHooked));
EditorSceneManager.SaveScene(sc, "${reloadScene}"); return sc.path;`);
      expect(made === reloadScene, 'scene: ' + made);
      await playReload();
      expect(await ev('BridgeSelfTest.ReloadProbe.Probe()') === '1|0', 'before edit: ' + await ev('BridgeSelfTest.ReloadProbe.Probe()'));
      // OnEnable / OnDisable đổi: đăng ký A (cũ) phải được gỡ bằng OnDisable CŨ, B đăng ký bằng OnEnable MỚI
      reloadEdit('void OnEnable() { ReloadHub.Ping += PingA; }', 'void OnEnable() { ReloadHub.Ping += PingB; }');
      reloadEdit('void OnDisable() { ReloadHub.Ping -= PingA; }', 'void OnDisable() { ReloadHub.Ping -= PingB; }');
      const r1 = await compile(project);
      expect(r1.ok && r1.hot && (r1.lifecycle || []).some((x) => x.action === 'reenabled' && /ReloadProbe/.test(x.type)), 'lifecycle edit: ' + compileSummary(r1).join(' | '));
      const p1 = await ev('BridgeSelfTest.ReloadProbe.Probe()');
      expect(p1 === '0|1', 'after OnEnable / OnDisable edit expected 0|1 (old handler removed, new one added), got ' + p1);
      // tắt re-enable: chỉ báo stale, không đụng object
      reloadEdit('void OnEnable() { ReloadHub.Ping += PingB; }', 'void OnEnable() { ReloadHub.Ping += PingB; ReloadHub.Ping += PingA; }');
      const r2 = await compile(project, { reenable: false });
      expect(r2.ok && r2.hot && (r2.lifecycle || []).some((x) => x.action === 'stale' && /ReloadProbe/.test(x.type)), '--no-reenable: ' + compileSummary(r2).join(' | '));
      expect(await ev('BridgeSelfTest.ReloadProbe.Probe()') === '0|1', 'reenable: false must leave live objects alone');
      // Awake đổi: không gọi lại, báo stale kèm số object; kiểu có OnHotReload(): hook chạy, không stale
      reloadEdit('void Awake() { awakeV = 1; }', 'void Awake() { awakeV = 2; }');
      reloadEdit('int Calc() { return 1 + 0; }', 'int Calc() { return 1 + 4; }');
      const r3 = await compile(project);
      const life3 = r3.lifecycle || [];
      expect(r3.ok && r3.hot && life3.some((x) => x.action === 'stale' && /ReloadProbe/.test(x.type) && /Awake/.test(x.what) && x.live === 1)
        && life3.some((x) => x.action === 'hook' && /ReloadHooked/.test(x.type)) && !life3.some((x) => x.action === 'stale' && /ReloadHooked/.test(x.type)),
        'Awake edit / hook: ' + JSON.stringify(life3) + ' · ' + compileSummary(r3).join(' | '));
      expect(await ev(`Object.FindObjectOfType<BridgeSelfTest.ReloadHooked>().setup`) === '50', 'OnHotReload() should have set setup = Calc() * 10 = 50');
      expect(/already ran the old version/.test(compileSummary(r3).join('\n')), 'stale Awake not explained: ' + compileSummary(r3).join(' | '));
      // scenario trong phiên Play đang mở (không có bước play): Awake đổi -> tự vào lại Play, bước chạy trên Awake MỚI
      reloadEdit('void Awake() { awakeV = 2; }', 'void Awake() { awakeV = 3; }');
      const sc = await scenario(project, [{ eval: 'Object.FindObjectOfType<BridgeSelfTest.ReloadProbe>().awakeV', expect: '3' }], { logs: 'none', keepPlaying: true });
      expect(sc.ok && /Play was restarted/.test(sc.steps[0]?.text || ''), 'scenario should restart Play for a stale Awake: ' + scenarioSummary(sc).join(' | '));
      // bản vá gửi lại mọi hàm đang vá (cả ReloadHooked.Calc): hook chỉ chạy khi kiểu đó vừa đổi thật
      expect(!/ReloadHooked\.OnHotReload\(\) called/.test(sc.steps[0]?.text || ''), 'OnHotReload() ran again although ReloadHooked did not change: ' + (sc.steps[0]?.text || ''));
      return `reenable ${r1.ms} ms · stale+hook ${r3.ms} ms · scenario restart ${sc.ms} ms`;
    } finally {
      await stopPlay();
    }
  });
  await step('play reload: a change Unity defers until Play stops is never tested on old code (scenario restarts Play, compiles, checks the new code is loaded; restartPlay: false fails clearly)', async () => {
    try {
      await stopPlay();
      if (!fs.existsSync(reloadFile)) fs.writeFileSync(reloadFile, reloadSource);
      fs.writeFileSync(reloadFile, fs.readFileSync(reloadFile, 'utf8').replace('public int awakeV;', 'public int awakeV;\n        public int kind;'));
      const r0 = await compile(project, { hot: false, wait: true });
      expect(r0.ok, 'compile: ' + compileSummary(r0).join(' | '));
      await playReload();
      // đổi kiểu field serialize: phải biên dịch đủ; Unity đang Play hoãn biên dịch
      reloadEdit('public int kind;', 'public long kind;');
      const fieldType = 'typeof(BridgeSelfTest.ReloadProbe).GetField("kind").FieldType.Name';
      const scNo = await scenario(project, [{ eval: fieldType, expect: 'Int64' }], { logs: 'none', keepPlaying: true, restartPlay: false });
      expect(!scNo.ok && /OLD code/.test(scenarioSummary(scNo).join('\n')), 'restartPlay: false must fail instead of testing old code: ' + scenarioSummary(scNo).join(' | '));
      expect((await status(project, 3000))?.isPlaying, 'restartPlay: false must keep the Play session');
      const sc = await scenario(project, [{ eval: fieldType, expect: 'Int64' }], { logs: 'none', keepPlaying: true });
      const txt = (sc.steps || []).map((x) => x.text || x.error || '').join('\n') + '\n' + scenarioSummary(sc).join('\n');
      expect(sc.ok && /Play was stopped, the code compiled and Play entered again/.test(txt) && /running code matches the source/.test(txt),
        'scenario should stop Play, compile, re-enter Play and verify: ' + txt);
      expect((await status(project, 3000))?.isPlaying, 'Play should be running again');
      return `deferred -> fail ${scNo.ms} ms · restart + verify ${sc.ms} ms`;
    } finally {
      await stopPlay();
    }
  });
  await step('play reload: scenario keeps the game running when the Editor loses focus and the game sets Time.timeScale = 0; keepRunning: false explains the stalled wait', async () => {
    const setFake = (v) => call(project, 'keeprunning', { body: { fakeFocus: v }, timeoutMs: 5000 });
    // chạy ẩn không có focus: giả Editor đang focus, rồi trong scenario giả mất focus + game tự đặt timeScale = 0 (như OnApplicationFocus(false))
    const lose = 'var t = System.Type.GetType("UnityLab.KeepRunning, UnityLab.Editor"); t.GetField("fakeFocus", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).SetValue(null, false); UnityEngine.Time.timeScale = 0f; return 1;';
    try {
      await stopPlay();
      if (!fs.existsSync(reloadFile)) { fs.writeFileSync(reloadFile, reloadSource); await compile(project, { hot: false, wait: true }); }
      await playReload();
      await setFake(true);
      const sc = await scenario(project, [{ eval: lose }, { wait: { seconds: 0.3, timeoutSec: 10 } }, { eval: 'UnityEngine.Time.timeScale.ToString()', expect: '1' }], { logs: 'none', keepPlaying: true });
      const txt = scenarioSummary(sc).join('\n');
      expect(sc.ok && sc.keptRunning === 1 && /lost focus/.test(txt), 'keep running: ' + txt);
      await setFake(true);
      await ev('UnityEngine.Time.timeScale = 1f; return 1;');
      const scOff = await scenario(project, [{ eval: lose }, { wait: { seconds: 0.3, timeoutSec: 3 } }], { logs: 'none', keepPlaying: true, keepRunning: false, keepOnFail: false });
      expect(!scOff.ok && /Time\.timeScale is 0/.test(scenarioSummary(scOff).join('\n')), 'keepRunning: false should fail with a clear reason: ' + scenarioSummary(scOff).join(' | '));
      return `restored ${sc.keptRunning}x · ${sc.ms} ms`;
    } finally {
      await setFake(null).catch(() => {});
      await ev('UnityEngine.Time.timeScale = 1f; return 1;').catch(() => {});
      await stopPlay();
    }
  });
  await step('play reload: eval / --steps JSON "\\n" that became a real line break inside a C# string is turned back into \\n (no "Newline in constant")', async () => {
    const r = await evaluate(project, 'var s = "a\nb"; char c = \'\n\'; return s.Length + "|" + (int)c;');
    expect(r.ok && String(r.result) === '3|10' && /line break/.test(r.repairNote || ''), 'newline repair: ' + JSON.stringify(r).slice(0, 400));
    const sc = await scenario(project, JSON.parse('[{"eval": "return \\"x\\ny\\".Length;", "expect": "3"}]'), { logs: 'none' });
    expect(sc.ok, 'scenario JSON newline: ' + scenarioSummary(sc).join(' | '));
    return `${r.ms} ms`;
  });
  await step('play reload: assets edited during Play — shader re-assigned to runtime materials, .mat copies reported, prefab NEW nodes synced into live instances (refs remapped, empty fields wired), Spine data rebuilt keeping animation', async () => {
    const hasRealSpine = fs.existsSync(path.join(project, 'Library', 'PackageCache')) && fs.readdirSync(path.join(project, 'Library', 'PackageCache')).some((n) => /spine/i.test(n));
    const sdir = path.join(dir, 'AssetSync');
    const waitDirty = async (n) => { for (let i = 0; i < 50; i++) { if (((await status(project, 3000))?.assetsDirty ?? 0) >= n) return; await sleep(100); } };
    const w = (rel, text) => { fs.mkdirSync(path.dirname(path.join(sdir, rel)), { recursive: true }); fs.writeFileSync(path.join(sdir, rel), text); };
    const shader = (extra) => `Shader "UnityLab/SyncProbe" { Properties { _Tint ("Tint", Color) = (1,1,1,1)${extra} } SubShader { Pass { CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
fixed4 _Tint; float4 vert (float4 v : POSITION) : SV_POSITION { return UnityObjectToClipPos(v); } fixed4 frag () : SV_Target { return _Tint; }
ENDCG } } }`;
    try {
      await stopPlay();
      w('SyncShader.shader', shader(''));
      w('PanelView.cs', 'namespace BridgeSelfTest { public class PanelView : UnityEngine.MonoBehaviour { public UnityEngine.GameObject badge; } }\n');
      w('BadgeProbe.cs', 'namespace BridgeSelfTest { public class BadgeProbe : UnityEngine.MonoBehaviour { public static int awakes; public static bool targetLive; public UnityEngine.Transform target;\n void Awake() { awakes++; targetLive = target != null && !UnityEditor.EditorUtility.IsPersistent(target); } } }\n');
      if (!hasRealSpine) {
        w('Spine/SpineMock.cs', `// mô phỏng đúng tên API của spine-csharp / spine-unity 4.x mà AssetSync đọc qua reflection (deleted after the test)
namespace Spine {
  public class ExposedList<T> { public T[] Items = new T[4]; public int Count; }
  public class Animation { public string Name; public Animation(string n) { Name = n; } }
  public class TrackEntry { public Animation Animation { get; set; } public bool Loop { get; set; } public float TrackTime { get; set; } public float TimeScale { get; set; } = 1; public float Alpha { get; set; } = 1; }
  public class Skin { public string Name; public Skin(string n) { Name = n; } }
  public class Skeleton { public Skin Skin { get; set; } public void SetSkin(string n) { Skin = new Skin(n); } public void SetSlotsToSetupPose() { } }
  public class AnimationState { readonly ExposedList<TrackEntry> tracks = new ExposedList<TrackEntry>(); public ExposedList<TrackEntry> Tracks => tracks;
    public TrackEntry SetAnimation(int i, string name, bool loop) { var e = new TrackEntry { Animation = new Animation(name), Loop = loop }; tracks.Items[i] = e; if (tracks.Count <= i) tracks.Count = i + 1; return e; } }
}
`);
        w('Spine/SkeletonDataAsset.cs', 'namespace Spine.Unity { public class SkeletonDataAsset : UnityEngine.ScriptableObject { public UnityEngine.TextAsset skeletonJSON; public UnityEngine.Object[] atlasAssets = new UnityEngine.Object[0]; string loaded;\n public void Clear() { loaded = null; } public string Data() { if (loaded == null) loaded = skeletonJSON.text; return loaded; } } }\n');
        w('Spine/SkeletonRenderer.cs', 'namespace Spine.Unity { public class SkeletonRenderer : UnityEngine.MonoBehaviour { public SkeletonDataAsset skeletonDataAsset; public string data; public Spine.Skeleton Skeleton { get; private set; }\n public virtual void Initialize(bool overwrite, bool quiet = false) { data = skeletonDataAsset.Data(); Skeleton = new Spine.Skeleton(); } void Awake() { Initialize(false); } } }\n');
        w('Spine/SkeletonAnimation.cs', 'namespace Spine.Unity { public class SkeletonAnimation : SkeletonRenderer { public Spine.AnimationState AnimationState { get; private set; }\n public override void Initialize(bool overwrite, bool quiet = false) { base.Initialize(overwrite, quiet); AnimationState = new Spine.AnimationState(); } } }\n');
        w('Spine/hero.json', '{"v":1}');
      }
      const r0 = await compile(project, { hot: false, wait: true });
      expect(r0.ok, 'compile: ' + compileSummary(r0).join(' | '));
      const A = 'Assets/__BridgeSelfTest/AssetSync';
      const made = await ev(`var sc = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
var root = new GameObject("Panel", typeof(BridgeSelfTest.PanelView)); new GameObject("A").transform.SetParent(root.transform, false);
PrefabUtility.SaveAsPrefabAsset(root, "${A}/Panel.prefab"); Object.DestroyImmediate(root);
var mat = new Material(Shader.Find("UnityLab/SyncProbe")); AssetDatabase.CreateAsset(mat, "${A}/Sync.mat");
${hasRealSpine ? '' : `var sda = ScriptableObject.CreateInstance<Spine.Unity.SkeletonDataAsset>(); sda.skeletonJSON = AssetDatabase.LoadAssetAtPath<TextAsset>("${A}/Spine/hero.json"); AssetDatabase.CreateAsset(sda, "${A}/Spine/hero_SkeletonData.asset");
new GameObject("Hero").AddComponent<Spine.Unity.SkeletonAnimation>().skeletonDataAsset = sda;`}
AssetDatabase.SaveAssets(); EditorSceneManager.SaveScene(sc, "${reloadScene}"); return sc.path;`);
      expect(made === reloadScene, 'scene: ' + made);
      await compile(project); // bỏ các file vừa tạo khỏi danh sách đổi
      await playReload();
      await ev(`var m = new Material(Shader.Find("UnityLab/SyncProbe")); m.name = "RuntimeProbe"; UnityEngine.Object.DontDestroyOnLoad(new GameObject("MatHolder").AddComponent<MeshRenderer>()); GameObject.Find("MatHolder").GetComponent<MeshRenderer>().sharedMaterial = m;
var copy = new Material(AssetDatabase.LoadAssetAtPath<Material>("${A}/Sync.mat")); new GameObject("CopyHolder").AddComponent<MeshRenderer>().sharedMaterial = copy;
Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>("${A}/Panel.prefab"));
${hasRealSpine ? '' : 'var h = Object.FindObjectOfType<Spine.Unity.SkeletonAnimation>(); h.AnimationState.SetAnimation(0, "run", true).TrackTime = 1.5f; h.Skeleton.SetSkin("red");'}
return 1;`);
      expect(await ev('GameObject.Find("MatHolder").GetComponent<MeshRenderer>().sharedMaterial.HasProperty("_Extra")') === 'False', 'shader property already present');
      // sửa lúc Play: shader thêm property, .mat đổi màu, prefab thêm node Badge dưới A (tham chiếu tới A + field badge của PanelView), dữ liệu Spine đổi
      w('SyncShader.shader', shader(' _Extra ("Extra", Float) = 1'));
      await ev(`var mat = AssetDatabase.LoadAssetAtPath<Material>("${A}/Sync.mat"); mat.SetColor("_Tint", Color.red); EditorUtility.SetDirty(mat); AssetDatabase.SaveAssets();
var root = PrefabUtility.LoadPrefabContents("${A}/Panel.prefab"); var b = new GameObject("Badge"); b.transform.SetParent(root.transform.Find("A"), false);
b.AddComponent<BridgeSelfTest.BadgeProbe>().target = root.transform.Find("A"); root.GetComponent<BridgeSelfTest.PanelView>().badge = b;
PrefabUtility.SaveAsPrefabAsset(root, "${A}/Panel.prefab"); PrefabUtility.UnloadPrefabContents(root); return 1;`);
      if (!hasRealSpine) w('Spine/hero.json', '{"v":2}');
      await waitDirty(hasRealSpine ? 3 : 4);
      const r = await compile(project);
      const a = r.assets || {};
      expect(r.ok && a.ok !== false && (a.imported || []).length >= (hasRealSpine ? 1 : 2), 'assetsync did not run: ' + compileSummary(r).join(' | '));
      expect(await ev('GameObject.Find("MatHolder").GetComponent<MeshRenderer>().sharedMaterial.HasProperty("_Extra")') === 'True', 'runtime material did not get the recompiled shader');
      expect((a.stale || []).some((x) => /Sync\.mat/.test(x.what)), 'runtime copy of Sync.mat not reported: ' + JSON.stringify({ stale: a.stale, imported: a.imported, notes: a.notes }));
      const pf = (a.prefabs || []).find((x) => /Panel\.prefab/.test(x.path));
      expect(pf && pf.instances === 1 && pf.addedNodes === 1 && pf.wiredFields === 1, 'prefab sync: ' + JSON.stringify(pf));
      const live = await ev(`var p = GameObject.Find("Panel(Clone)"); var b = p.transform.Find("A/Badge"); return (b != null) + "|" + BridgeSelfTest.BadgeProbe.awakes + "|" + BridgeSelfTest.BadgeProbe.targetLive + "|" + (p.GetComponent<BridgeSelfTest.PanelView>().badge == b?.gameObject) + "|" + (b?.GetComponent<BridgeSelfTest.BadgeProbe>().target == p.transform.Find("A"));`);
      expect(live === 'True|1|True|True|True', 'live prefab instance after sync (node|awakes|target live in Awake|field wired|target remapped): ' + live);
      if (!hasRealSpine) {
        const sp = await ev('var h = Object.FindObjectOfType<Spine.Unity.SkeletonAnimation>(); var e = h.AnimationState.Tracks.Items[0]; return h.data + "|" + e.Animation.Name + "|" + e.TrackTime + "|" + h.Skeleton.Skin.Name;');
        expect(sp === '{"v":2}|run|1.5|red', 'Spine rebuild (data|anim|time|skin): ' + sp);
        await ev('var h = Object.FindObjectOfType<Spine.Unity.SkeletonAnimation>(); h.AnimationState.SetAnimation(0, "jump", false).TrackTime = 0.25f; return 1;');
        const rs = await reloadAssets(project, { spine: true });
        const sp2 = await ev('var h = Object.FindObjectOfType<Spine.Unity.SkeletonAnimation>(); var e = h.AnimationState.Tracks.Items[0]; return e.Animation.Name + "|" + e.TrackTime;');
        expect(rs.ok !== false && rs.spine?.skeletons === 1 && sp2 === 'jump|0.25', 'reload spine: ' + JSON.stringify(rs.spine) + ' ' + sp2);
      }
      // component mới trên node có sẵn: không chép vào object đang chạy -> báo "not hot-loaded"
      await ev(`var root = PrefabUtility.LoadPrefabContents("${A}/Panel.prefab"); root.transform.Find("A").gameObject.AddComponent<BoxCollider>(); PrefabUtility.SaveAsPrefabAsset(root, "${A}/Panel.prefab"); PrefabUtility.UnloadPrefabContents(root); return 1;`);
      await waitDirty(1);
      const r2 = await compile(project);
      expect((r2.assets?.stale || []).some((x) => /Panel\.prefab/.test(x.what) && /BoxCollider/.test(x.why)) && /not hot-loaded/.test(compileSummary(r2).join('\n')),
        'new component on an existing node should be reported: ' + compileSummary(r2).join(' | '));
      return `${r.ms} ms · ${(a.imported || []).length} file(s) · ${hasRealSpine ? 'Spine mock skipped (project has Spine)' : 'Spine ok'}`;
    } finally {
      await stopPlay();
      fs.rmSync(sdir, { recursive: true, force: true });
      fs.rmSync(sdir + '.meta', { force: true });
    }
  });
  await step('asset watcher: a file edited in Assets is seen within 300 ms (Windows change notifications, not the ~1 s polling of Mono FileSystemWatcher); a folder moved in is seen file by file; lost events (buffer overflow) -> Assets rescanned', async () => {
    const wdir = path.join(dir, 'Watch');
    fs.mkdirSync(wdir, { recursive: true });
    try {
      const s0 = await status(project, 3000);
      expect(s0?.assetWatch === 'native', 'asset watcher mode: ' + s0?.assetWatch);
      await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
      const times = [];
      for (let i = 0; i < 5; i++) {
        await sleep(300);
        await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
        const t0 = performance.now();
        fs.writeFileSync(path.join(wdir, `w${i % 2}.txt`), 'v' + i + Date.now());
        let ms = -1;
        while (performance.now() - t0 < 3000) {
          if ((await status(project, 3000))?.assetsDirty > 0) { ms = Math.round(performance.now() - t0); break; }
          await sleep(10);
        }
        times.push(ms);
      }
      expect(times.every((x) => x >= 0 && x <= 300), 'change seen after (ms): ' + times.join(', '));
      // thư mục có sẵn file chuyển vào Assets (kéo thả / git): Windows chỉ báo thư mục
      await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
      const outside = path.join(project, 'Temp', 'UnityLabMoveIn');
      fs.rmSync(outside, { recursive: true, force: true });
      fs.mkdirSync(path.join(outside, 'sub'), { recursive: true });
      for (const n of ['a.txt', 'b.txt', 'sub/c.txt']) fs.writeFileSync(path.join(outside, n), 'moved ' + n);
      await sleep(300);
      const tm = performance.now();
      fs.renameSync(outside, path.join(wdir, 'Moved'));
      let moved = -1;
      while (performance.now() - tm < 3000) {
        if ((await status(project, 3000))?.assetsDirty >= 3) { moved = Math.round(performance.now() - tm); break; }
        await sleep(10);
      }
      expect(moved >= 0, 'files of a folder moved into Assets were not seen: assetsDirty=' + (await status(project, 3000))?.assetsDirty);
      const am = await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
      expect(['a.txt', 'b.txt', 'sub/c.txt'].every((n) => (am.imported || []).includes('Assets/__BridgeSelfTest/Watch/Moved/' + n)), 'moved folder not imported: ' + JSON.stringify(am.imported));
      // mất sự kiện: giả tràn bộ đệm + xóa danh sách đổi, file sửa sau mốc phải được tìm lại khi quét
      const lost = path.join(wdir, 'lost.txt');
      fs.writeFileSync(lost, 'v1');
      await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
      await ev(`var t = System.Type.GetType("UnityLab.AssetSync, UnityLab.Editor"); var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
t.GetMethod("Overflow", bf).Invoke(null, null); return 1;`);
      fs.writeFileSync(lost, 'v2 ' + Date.now());
      await sleep(200);
      await ev(`var t = System.Type.GetType("UnityLab.AssetSync, UnityLab.Editor"); var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
var d = (System.Collections.Generic.HashSet<string>)t.GetField("dirty", bf).GetValue(null); lock (t.GetField("gate", bf).GetValue(null)) d.Clear(); return 1;`);
      expect((await status(project, 3000))?.assetsDirty >= 1, 'a pending rescan must show in status.assetsDirty');
      const ar = await call(project, 'assetsync', { body: {}, timeoutMs: 60000 });
      expect((ar.imported || []).includes('Assets/__BridgeSelfTest/Watch/lost.txt') && (ar.notes || []).some((n) => /missed events/.test(n)),
        'rescan after lost events: ' + JSON.stringify({ imported: ar.imported, notes: ar.notes }));
      return 'seen after ' + times.join(' / ') + ` ms · moved folder ${moved} ms · rescan ${ar.ms} ms`;
    } finally {
      fs.rmSync(wdir, { recursive: true, force: true });
      fs.rmSync(wdir + '.meta', { force: true });
      fs.rmSync(path.join(project, 'Temp', 'UnityLabMoveIn'), { recursive: true, force: true });
      await call(project, 'assetsync', { body: {}, timeoutMs: 60000 }).catch(() => {});
    }
  });
  await step('compile: a compiled DLL held open by another process (antivirus, indexer) is compiled again, not reported as a compile error', async () => {
    await stopPlay();
    const dll = path.join(project, 'Library', 'ScriptAssemblies', 'Assembly-CSharp.dll');
    expect(fs.existsSync(dll), 'missing ' + dll);
    const flag = path.join(dataDir(project), 'selftest-lock-release.flag');
    const probe = path.join(dir, 'LockProbe.cs');
    fs.rmSync(flag, { force: true });
    // tiến trình khác mở DLL chỉ cho đọc chung (như File.ReadAllBytes / trình quét virus): Unity không ghi đè được tới khi có flag
    const ps = `$f = [IO.File]::Open('${dll}', 'Open', 'Read', 'Read'); 'locked'; while (-not (Test-Path '${flag}')) { Start-Sleep -Milliseconds 50 }; $f.Close()`;
    const locker = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', ps], { stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true });
    try {
      await new Promise((res, rej) => { locker.stdout.once('data', res); locker.once('exit', (c) => rej(new Error('lock helper exited with ' + c))); });
      // nhả khóa ngay khi Unity báo không chép được (compile chờ 1 s rồi mới biên dịch lại)
      let sawLock = false;
      const releaser = (async () => {
        const end = Date.now() + 180000;
        while (Date.now() < end && !fs.existsSync(flag)) {
          const s = await status(project, 3000).catch(() => null);
          if (s?.hasCompileErrors && lockedCopyOnly(s.compileErrors)) { sawLock = true; break; }
          await sleep(100);
        }
        fs.writeFileSync(flag, '1');
      })();
      fs.writeFileSync(probe, 'namespace BridgeSelfTest { public static class LockProbe { public static int V() { return 7; } } }\n');
      const r = await compile(project, { hot: false, wait: true });
      fs.writeFileSync(flag, '1');
      await releaser;
      expect(sawLock, 'Unity overwrote the DLL although another process held it (test did not hit the lock): ' + compileSummary(r).join(' | '));
      expect(r.ok && /compiled again/.test(r.retried || '') && /compiled again/.test(compileSummary(r).join('\n')), 'compile should retry once and pass: ' + compileSummary(r).join(' | '));
      expect(String(await ev('return BridgeSelfTest.LockProbe.V();')) === '7', 'new code not loaded after the retry');
      return `${r.ms} ms incl. retry`;
    } finally {
      fs.writeFileSync(flag, '1');
      try { locker.kill(); } catch {}
      fs.rmSync(probe, { force: true });
      fs.rmSync(probe + '.meta', { force: true });
      setTimeout(() => fs.rmSync(flag, { force: true }), 500);
    }
  });
  await step('ulb1 & code intelligence: binPort RPC (status/peek/logs), evalfast, Roslyn snapshot cache + generic sym/xref/map/impact/audit', async () => {
    await stopPlay();
    const st = await status(project, 5000);
    expect(Array.isArray(st?.caps) && st.caps.includes('bin1') && st.caps.includes('rpc1') && st.caps.includes('wait4'),
      'missing bin1/rpc1/wait4 caps: ' + JSON.stringify(st?.caps));
    expect(typeof st.hotMessages === 'number' && typeof st.logCount === 'number' && typeof st.logErrors === 'number' && typeof st.logEventSeq === 'number',
      'missing status counters: ' + JSON.stringify({ hotMessages: st.hotMessages, logCount: st.logCount, logErrors: st.logErrors, logEventSeq: st.logEventSeq }));
    const fast = await evaluate(project, 'Application.unityVersion');
    expect(fast.ok && fast.fast === true, 'evalfast failed: ' + JSON.stringify(fast));
    const pk = await peekUnity(project, 2000);
    expect(pk.portState === 'answering', 'peek failed: ' + JSON.stringify(pk));
    const lg = await call(project, 'logs', { body: { errors: true, max: 5 }, timeoutMs: 5000 });
    expect(lg.ok === true, 'logs via ULB1 failed: ' + JSON.stringify(lg));

    const intelCs = path.join(dir, 'SelfTestIntel.cs');
    try {
      fs.writeFileSync(intelCs, `using UnityEngine;
namespace BridgeSelfTest {
  public class R5Box<T> { public T Value; public R5Box(T v) { Value = v; } public T Get() => Value; }
  public class SelfTestIntel : MonoBehaviour {
    public static int MutableStatic = 1;
    [SerializeField] private int hp = 100;
    void Update() { var _ = GameObject.Find("MissingObj"); }
    public int Calc(int x) => hp + x;
    public int UseBox() => new R5Box<int>(hp).Get();
  }
}
`);
      const cr = await compile(project, { hot: false, wait: true });
      expect(cr.ok, 'compile intel target: ' + compileSummary(cr).join(' | '));
      const symGen = await codeIntel(project, { action: 'sym', symbol: 'R5Box<int>.Get' });
      expect(symGen.ok && symGen.count >= 1 && (symGen.symbols || []).some((s) => /R5Box/.test(s.fullName || s.name || '')), 'generic sym lookup failed: ' + JSON.stringify(symGen));
      const warmSym = await codeIntel(project, { action: 'sym', symbol: 'SelfTestIntel.Calc' });
      expect(warmSym.ok && warmSym.count >= 1 && warmSym.ms < 100 && (warmSym.symbols || []).some((s) => /SelfTestIntel/.test(s.fullName || s.name || '')), 'warm sym failed/slow: ' + JSON.stringify(warmSym));
      const xref = await codeIntel(project, { action: 'xref', symbol: 'SelfTestIntel.hp' });
      expect(xref.ok && xref.total >= 2, 'xref failed: ' + JSON.stringify(xref));
      const map = await codeIntel(project, { action: 'map', kind: 'mono' });
      expect(map.ok && (map.monoBehaviours || []).some((m) => m.name === 'SelfTestIntel'), 'map missing SelfTestIntel');
      const imp = await codeIntel(project, { action: 'impact', symbol: 'SelfTestIntel.Calc' });
      expect(imp.ok && imp.hotPatchPrediction === 'hot_body_edit', 'impact failed: ' + JSON.stringify(imp));
      const aud = await codeIntel(project, { action: 'audit', file: 'Assets/__BridgeSelfTest/SelfTestIntel.cs', kind: 'perf' });
      const ids = (aud.findings || []).map((f) => f.id);
      expect(aud.ok && ids.includes('UL002') && ids.includes('UL003'), 'audit missing UL002/UL003: ' + JSON.stringify(ids));
      return `evalfast ${fast.ms} ms · warm sym ${warmSym.ms} ms · xref=${xref.total} · audit=[${[...new Set(ids)].join(',')}]`;
    } finally {
      fs.rmSync(intelCs, { force: true });
      fs.rmSync(intelCs + '.meta', { force: true });
      await compile(project, { hot: false, wait: true }).catch(() => {});
    }
  });
  await step('spatial, verify, authoring rollback & mcp push: sliceSprite/variant rollback, ortho frustum + vram shaders, preflight/ui_sweep/recorder/JPG shot, MCP structuredContent + zero-poll push', async () => {
    await stopPlay();
    const r5Dir = path.join(dir, 'R5');
    fs.mkdirSync(r5Dir, { recursive: true });
    const jpgOut = path.join(dataDir(project), 'selftest-r5-shot.jpg');
    let sweepShot = null;
    const mcpProc = spawn(process.execPath, [path.join(ROOT, 'tools', 'mcp.mjs')], {
      cwd: ROOT, stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, UNITY_PROJECT: project },
    });
    mcpProc.stderr.resume();
    const pending = new Map();
    const notifications = [];
    let mcpBuf = '';
    let nextId = 1;
    mcpProc.stdout.on('data', (chunk) => {
      mcpBuf += chunk.toString('utf8');
      let nl;
      while ((nl = mcpBuf.indexOf('\n')) >= 0) {
        const line = mcpBuf.slice(0, nl).trim();
        mcpBuf = mcpBuf.slice(nl + 1);
        if (!line) continue;
        let msg;
        try { msg = JSON.parse(line); } catch (e) { debugSwallow('selftest.mcp.parseLine', e); continue; }
        if (msg.id && pending.has(msg.id)) {
          const { resolve } = pending.get(msg.id);
          pending.delete(msg.id);
          resolve(msg);
        } else if (msg.method) {
          notifications.push({ at: performance.now(), msg });
        }
      }
    });
    const mcpReq = (method, params = {}) => new Promise((resolve, reject) => {
      const id = nextId++;
      const t = setTimeout(() => { pending.delete(id); reject(new Error(`MCP timeout on ${method}`)); }, 20000);
      pending.set(id, { resolve: (m) => { clearTimeout(t); resolve(m); } });
      mcpProc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    });
    try {
      // 1. Atomic rollback for sliceSprite (.meta) & createPrefabVariant (existing file) + get overrides
      const pngPath = path.join(r5Dir, 'SliceSheet.png');
      writePng(pngPath, { width: 64, height: 64, data: Buffer.alloc(64 * 64 * 4, 180) });
      await runCmd(project, 'refresh', {});
      const metaBefore = fs.readFileSync(pngPath + '.meta', 'utf8');
      const failSlice = await call(project, 'edit', {
        body: {
          ops: [
            { op: 'sliceSprite', asset: 'Assets/__BridgeSelfTest/R5/SliceSheet.png', cols: 2, rows: 2, ppu: 32 },
            { op: 'delete', path: 'NonExistent_R5_Rollback_Trigger' },
          ],
        },
        timeoutMs: 30000,
      });
      expect(failSlice.ok === false, 'expected failing edit batch for sliceSprite rollback');
      expect(fs.readFileSync(pngPath + '.meta', 'utf8') === metaBefore, 'sliceSprite .meta was not restored on rollback');

      const authOk = await call(project, 'edit', {
        body: {
          ops: [
            { op: 'sliceSprite', asset: 'Assets/__BridgeSelfTest/R5/SliceSheet.png', cols: 2, rows: 2, ppu: 32 },
            { op: 'editSpriteAtlas', asset: 'Assets/__BridgeSelfTest/R5/R5Atlas.spriteatlas', create: true, add: ['Assets/__BridgeSelfTest/R5/SliceSheet.png'], packing: { padding: 4, enableRotation: false } },
            { op: 'create', path: 'R5BaseObj', components: ['BridgeSelfTest.SelfTestTarget'], values: { frames: 42 } },
            { op: 'savePrefab', path: 'R5BaseObj', prefab: 'Assets/__BridgeSelfTest/R5/R5Base.prefab', connect: false },
            { op: 'createPrefabVariant', basePrefab: 'Assets/__BridgeSelfTest/R5/R5Base.prefab', variant: 'Assets/__BridgeSelfTest/R5/R5Var.prefab', overrides: [{ component: 'BridgeSelfTest.SelfTestTarget', values: { frames: 77 } }] },
            { op: 'delete', path: 'R5BaseObj' },
          ],
        },
        timeoutMs: 60000,
      });
      expect(authOk.ok === true, 'authoring ops failed: ' + (authOk.error || JSON.stringify(authOk)));
      const ov = await call(project, 'get', { body: { prefab: 'Assets/__BridgeSelfTest/R5/R5Var.prefab', overrides: true }, timeoutMs: 30000 });
      expect(ov.ok && ov.isPrefabInstance && (ov.propertyOverrides || []).some((m) => m.property === 'frames' && m.value === '77'),
        'variant overrides mismatch: ' + JSON.stringify(ov));
      const varBefore = fs.readFileSync(path.join(r5Dir, 'R5Var.prefab'), 'utf8');
      const failVar = await call(project, 'edit', {
        body: {
          ops: [
            { op: 'createPrefabVariant', basePrefab: 'Assets/__BridgeSelfTest/R5/R5Base.prefab', variant: 'Assets/__BridgeSelfTest/R5/R5Var.prefab', overrides: [{ component: 'BridgeSelfTest.SelfTestTarget', values: { frames: 999 } }] },
            { op: 'delete', path: 'NonExistent_R5_Rollback_Trigger_2' },
          ],
        },
        timeoutMs: 30000,
      });
      expect(failVar.ok === false, 'expected failing edit batch for createPrefabVariant rollback');
      expect(fs.readFileSync(path.join(r5Dir, 'R5Var.prefab'), 'utf8') === varBefore, 'existing Prefab Variant was not restored on rollback');

      // 2. SpatialAudit (orthographic camera + VRAM shaders) & VerifySuite (sanity, leaks, preflight, ui_sweep restore) + FlightRecorder + JPG maxDim shot
      const orthoScene = 'Assets/__BridgeSelfTest/R5/R5Ortho.unity';
      await call(project, 'edit', {
        body: {
          newScene: true, scene: orthoScene,
          ops: [
            { op: 'create', path: 'OrthoCam', components: ['Camera'] },
            { op: 'create', path: 'Cube1', primitive: 'Cube', pos: [0, 0, 5] },
          ],
        },
        timeoutMs: 30000,
      });
      await ev('var c = GameObject.Find("OrthoCam").GetComponent<Camera>(); c.orthographic = true; c.orthographicSize = 5f; c.tag = "MainCamera"; return 1;');
      const sp = await spatialAudit(project, { mode: 'all', camera: 'OrthoCam', max: 10 });
      expect(sp.ok && sp.frustum?.orthographic === true && sp.frustum?.orthographicSize === 5 && typeof sp.vram?.counts?.shaders === 'number',
        'spatialAudit failed: ' + JSON.stringify({ frustum: sp.frustum?.orthographic, size: sp.frustum?.orthographicSize, shaders: sp.vram?.counts?.shaders }));

      await call(project, 'logs', { body: { clear: true }, timeoutMs: 5000 });
      const san = await verifySuite(project, { mode: 'sanity' });
      const lk = await verifySuite(project, { mode: 'leaks' });
      const pre = await verifySuite(project, { mode: 'preflight', target: 'windows' });
      expect(san.ok && san.passed && lk.ok && lk.passed && pre.ok && pre.compiledOk,
        'verify sanity/leaks/preflight failed: ' + JSON.stringify({ san: san.passed, sanIssues: san.issues, lk: lk.passed, pre: pre.compiledOk, errs: pre.errors }));
      // Regression check: verify sanity must fail when a Console error is present
      await ev('UnityEngine.Debug.LogError("SelfTestSanityErrorProbe"); return 1;');
      const sanFail = await verifySuite(project, { mode: 'sanity' });
      expect(sanFail.ok && sanFail.passed === false && (sanFail.issues || []).some((x) => x.kind === 'console_errors'),
        'verify sanity did not detect console error: ' + JSON.stringify(sanFail));
      await call(project, 'logs', { body: { clear: true }, timeoutMs: 5000 });

      const beforeScreen = (await status(project, 5000)).screen;
      const pPlay = await runCmd(project, 'play', {});
      expect(pPlay.ok !== false, 'play failed: ' + (pPlay.error || pPlay.text));
      await sleep(250);
      const shJpg = await takeShot(project, { mode: 'game', out: jpgOut, maxDim: 320, format: 'jpg', quality: 80 });
      expect(shJpg.ok && Math.max(shJpg.w, shJpg.h) === 320 && fs.existsSync(shJpg.shot), 'JPG maxDim shot failed: ' + JSON.stringify(shJpg));
      const jpgMagic = fs.readFileSync(shJpg.shot).subarray(0, 2);
      expect(jpgMagic[0] === 0xff && jpgMagic[1] === 0xd8, 'shot output is not JPEG');
      const sweep = await verifySuite(project, { mode: 'ui_sweep', resolutions: [[720, 1280]] });
      sweepShot = sweep?.shot || null;
      expect(sweep.ok === true, 'ui_sweep failed: ' + JSON.stringify(sweep));
      await sleep(150);
      const afterScreen = (await status(project, 5000)).screen;
      expect(afterScreen === beforeScreen, `ui_sweep did not restore screen: ${beforeScreen} -> ${afterScreen}`);
      await ev('Debug.LogException(new System.InvalidOperationException("SelfTestR5Crash")); return 1;');
      const rec = await flightRecorder(project, { crash: true, frames: 20 });
      expect(rec.ok === true, 'flightRecorder failed: ' + JSON.stringify(rec));
      await stopPlay();

      // 3. MCP compact profile + unity_tools + outputSchema + structuredContent + zero-poll /wait push (< 800 ms)
      const init = await mcpReq('initialize', { protocolVersion: '2025-03-26', capabilities: {}, clientInfo: { name: 'selftest', version: '1.0' } });
      expect(!!init.result?.serverInfo?.name, 'MCP initialize failed');
      const tools = await mcpReq('tools/list');
      const byName = Object.fromEntries((tools.result?.tools || []).map((t) => [t.name, t]));
      expect(!!byName['unity_tools'], 'MCP compact tools/list missing unity_tools');
      for (const n of ['unity_code', 'unity_verify']) {
        expect(!!byName[n]?.outputSchema, `MCP missing outputSchema on ${n}`);
      }
      const enRes = await mcpReq('tools/call', { name: 'unity_tools', arguments: { action: 'enable', groups: ['profiler_spatial'] } });
      expect(enRes.result?.isError !== true, 'unity_tools enable failed: ' + JSON.stringify(enRes));
      const tools2 = await mcpReq('tools/list');
      const byName2 = Object.fromEntries((tools2.result?.tools || []).map((t) => [t.name, t]));
      expect(!!byName2['unity_spatial']?.outputSchema, 'MCP missing outputSchema on unity_spatial after enabling profiler_spatial');
      const sRes = await mcpReq('tools/call', { name: 'unity_spatial', arguments: { project, mode: 'vram' } });
      const vRes = await mcpReq('tools/call', { name: 'unity_verify', arguments: { project, mode: 'sanity' } });
      expect(sRes.result?.structuredContent?.ok === true && vRes.result?.structuredContent?.ok === true,
        'MCP missing structuredContent.ok');

      await mcpReq('resources/subscribe', { uri: 'unity://logs/errors' });
      await sleep(150);
      notifications.length = 0;
      const tTrig = performance.now();
      await ev('UnityEngine.Debug.LogError("SelfTestR5ZeroPollPush"); return 1;');
      let pushMs = -1;
      const dl = performance.now() + 2000;
      while (performance.now() < dl) {
        const hit = notifications.find((n) => n.msg.method === 'notifications/resources/updated' && n.msg.params?.uri === 'unity://logs/errors');
        if (hit) { pushMs = hit.at - tTrig; break; }
        await sleep(10);
      }
      expect(pushMs >= 0 && pushMs < 800, `MCP zero-poll push too slow/missed: ${pushMs.toFixed(1)} ms`);
      await mcpReq('resources/unsubscribe', { uri: 'unity://logs/errors' });
      return `rollbacks ok · orthoSize=${sp.frustum.orthographicSize} · preflight=${pre.assemblies} · ui_sweep restored ${beforeScreen} · push=${pushMs.toFixed(1)} ms`;
    } finally {
      const exitWait = new Promise((res) => {
        if (mcpProc.exitCode !== null || mcpProc.killed) return res();
        mcpProc.once('exit', res);
        setTimeout(res, 1500);
      });
      try { mcpProc.kill(); } catch (e) { debugSwallow('selftest.mcp.kill', e); }
      await exitWait;
      await stopPlay();
      await ev('EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); return null;').catch(() => {});
      fs.rmSync(jpgOut, { force: true });
      if (sweepShot) fs.rmSync(sweepShot, { force: true });
      fs.rmSync(r5Dir, { recursive: true, force: true });
      fs.rmSync(r5Dir + '.meta', { force: true });
    }
  });
  await step('cleanup: delete test files, full compile', async () => {
    stopAutoApply(project);
    fs.rmSync(path.join(dataDir(project), 'bg-compile.json'), { force: true });
    await stopPlay(); // đang Play thì Unity hoãn biên dịch tới khi thoát
    await ev('EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); return null;').catch(() => {});
    fs.rmSync(dir, { recursive: true, force: true });
    fs.rmSync(dir + '.meta', { force: true });
    const r = await compile(project, { hot: false, wait: true });
    expect(r.ok && !r.stalled, compileSummary(r).join(' '));
    expect(playModeLines() === playModeAtStart, `ProjectSettings/EditorSettings.asset Enter Play Mode lines changed: ${playModeAtStart} -> ${playModeLines()}`);
  });
  if ((startedHere || (!args.reuse && (await status(project, 2000))?.batchMode)) && !args['keep-up']) {
    await step('down: stop headless Unity', async () => { const d = await unityDown(project); expect(d.ok, d.note); return d.note; });
  }
  if (!args['keep-up']) {
    await stopCliServers({ project }).catch(() => {});
    await stopCliServers({ project: null }).catch(() => {});
  }
  } finally {
    if (protEnv) {
      await unityDown(project).catch(() => {});
      await protEnv.cleanup({ restoreProject: installs[project]?.channel === 'dev' ? () => syncCopy(project, PKG_SRC) : null });
    }
  }
  const failed = results.filter((r) => !r.ok);
  console.log(`\n${failed.length ? '✘' : '✔'} ${results.length - failed.length}/${results.length} steps passed · ${Math.round(results.reduce((s, r) => s + r.ms, 0) / 1000)} s`);
  if (failed.length) setExitCode(1);
}

// Kiểm tra tính tương thích ngược giữa công cụ mới (tools/*) và bản bridge cũ đã phát hành (mặc định 0.6.0, chưa có /wait, /peek, assembliesCompiled, compileRequested):
// tự cài --pin 0.6.0 vào project thử, mở Unity chạy ẩn, chạy đủ các luồng (eval, compile không đổi, vá nóng, biên dịch đủ --wait + hoàn tác, --no-hot,
// biên dịch mặc định / nền + eval, lỗi biên dịch, scenario tự compile + Play + chụp chạy ẩn, test), dọn sạch, rồi khôi phục kênh dev.
async function cmdSelftestLegacy(args, cliHelpers) {
  const { PKG_SRC, STATE_DIR, writeJson, isLink, unityVersion, sourceFor, syncCopy, gitHide, deploy, HELP, commands, runCli } = cliHelpers;
  const installs = readJson(INSTALLS, {});
  const project = args.game ? norm(args.game) : Object.keys(installs).find((p) => installs[p].channel === 'dev');
  if (!project) throw new Error('need --game <test project> (or a project installed on the --dev channel)');
  if (installs[project]?.channel !== 'dev' && !args.force) {
    throw new Error(`${project} is not a test project (dev channel): selftest --legacy-bridge installs a pinned legacy bridge and edits code in it (--force if you are sure)`);
  }
  const pinVer = typeof args['legacy-bridge'] === 'string' ? args['legacy-bridge'] : '0.6.0';
  const pinSrc = sourceFor(`pin:${pinVer}`);
  if (!fs.existsSync(pinSrc)) throw new Error(`legacy release ${pinVer} does not exist (${pinSrc})`);
  const sPre = await status(project, 3000);
  if (sPre && !sPre.batchMode && !args.force) {
    throw new Error('an Editor with UI has this project open: selftest --legacy-bridge only runs on headless Unity (--force if you are sure)');
  }
  const prevInstall = installs[project] ? { ...installs[project] } : { channel: 'dev', installedAt: new Date().toISOString() };
  const dir = path.join(project, 'Assets', '__BridgeSelfTest');
  const target = path.join(dir, 'SelfTestTarget.cs');
  const scene = 'Assets/__BridgeSelfTest/SelfTest.unity';
  const find = 'Object.FindObjectOfType<BridgeSelfTest.SelfTestTarget>()';
  const playModeLines = () => {
    try { return (fs.readFileSync(path.join(project, 'ProjectSettings', 'EditorSettings.asset'), 'utf8').match(/^\s*m_EnterPlayModeOptions(Enabled)?:.*$/gm) || []).map((x) => x.trim()).join(' · '); }
    catch (e) { debugSwallow('selftest.legacy.playModeLines', e); return ''; }
  };
  const playModeAtStart = playModeLines();
  const source = `// Bridge legacy selftest code (deleted after the test).
namespace BridgeSelfTest
{
    public class SelfTestTarget : UnityEngine.MonoBehaviour
    {
        private int secret = 41;
        public int frames;
        void Update() { frames++; }
        public int Value() => secret + 1;
    }
}
`;
  const results = [];
  const expect = (cond, msg) => { if (!cond) throw new Error(msg); };
  const step = async (name, fn) => {
    if (results.some((r) => !r.ok && r.name.startsWith('up:')) && !/^(cleanup:|down:|restore )/.test(name)) {
      results.push({ name, ok: false, ms: 0, detail: 'skipped (up failed)' });
      console.log(`  - ${name} · skipped (up failed)`);
      return;
    }
    const t0 = Date.now();
    try {
      const detail = await fn();
      results.push({ name, ok: true, ms: Date.now() - t0, detail: detail ?? '' });
      console.log(`  ✔ ${name} · ${Date.now() - t0} ms${detail ? ' · ' + detail : ''}`);
    } catch (e) {
      results.push({ name, ok: false, ms: Date.now() - t0, detail: e.message });
      console.log(`  ✘ ${name} · ${e.message.split('\n')[0]}`);
    }
  };
  const ev = async (code) => {
    const r = await evaluate(project, code);
    if (!r.ok) throw new Error('eval failed: ' + (r.error || '') + ' ' + (r.errors || []).join(' | '));
    return r.result;
  };
  const edit = (from, to) => {
    const t = fs.readFileSync(target, 'utf8');
    if (!t.includes(from)) throw new Error('edit spot not found: ' + from);
    fs.writeFileSync(target, t.replace(from, to));
  };
  const stopPlay = async () => {
    let s = await status(project, 5000);
    if (!s && unityRunning(project)) {
      for (let i = 0; i < 20 && !s; i++) { await sleep(300); s = await status(project, 2000); }
    }
    if (!s?.isPlaying && !s?.willChangePlaymode) return;
    await call(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 30000 }).catch(() => {});
    for (let i = 1; i <= 120; i++) {
      s = await status(project, 2000);
      if (s && s.isPlaying === false && !s.willChangePlaymode) break;
      if (i % 10 === 0 && s?.isPlaying) await call(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 15000 }).catch(() => {});
      await sleep(500);
    }
    for (let i = 0; i < 120; i++) {
      s = await status(project, 2000);
      if (s && !s.isCompiling && !s.isUpdating && !s.willChangePlaymode) break;
      await sleep(250);
    }
  };
  const lock = path.join(project, 'Packages', 'packages-lock.json');
  const hasTests = fs.existsSync(lock) && fs.readFileSync(lock, 'utf8').includes('"com.unity.test-framework"');
  let restoredDev = false;
  const restoreDev = async () => {
    if (restoredDev) return 'already restored';
    const cur = readJson(INSTALLS, {});
    cur[project] = { ...prevInstall, channel: 'dev' };
    writeJson(INSTALLS, cur);
    const d = await deploy(project, PKG_SRC, null);
    if (!d.ok) throw new Error(d.reason || 'failed to restore dev channel');
    restoredDev = true;
    return d.note;
  };

  console.log(`selftest --legacy-bridge (${pinVer}) on ${project}`);
  try {
    await step(`install --pin ${pinVer}`, async () => {
      const s0 = await status(project, 3000);
      if (s0?.batchMode && !(args.reuse && s0.codeVersion === pinVer)) {
        const down0 = await unityDown(project);
        console.log(`    ${down0.note} (before installing ${pinVer})`);
      }
      gitHide(project);
      const cur = readJson(INSTALLS, {});
      cur[project] = { channel: `pin:${pinVer}`, installedAt: new Date().toISOString() };
      writeJson(INSTALLS, cur);
      const d = await deploy(project, pinSrc, pinVer);
      expect(d.ok, d.reason || 'deploy failed');
      return d.note;
    });

    await step(`up: headless Unity ready (bridge ${pinVer})`, async () => {
      const r = await unityUp(project, { log: (m) => console.log('    ' + m) });
      expect(r.status.batchMode || args.force, 'GUI Editor has this project open');
      expect(r.status.codeVersion === pinVer, `expected bridge ${pinVer}, got ${r.status.codeVersion}`);
      expect(r.status.assembliesCompiled === undefined && r.status.compileRequested === undefined,
        'expected legacy status without assembliesCompiled / compileRequested');
      const pk = await peekUnity(project, 1000);
      expect(pk.portState === 'answering' && pk.legacyBridge === true, 'peekUnity legacy fallback failed: ' + JSON.stringify(pk));
      return `bridge ${r.status.codeVersion}`;
    });

    await step('compile: pick up new files (--no-hot --wait) + create test scene', async () => {
      fs.rmSync(dir, { recursive: true, force: true });
      fs.mkdirSync(dir, { recursive: true });
      fs.writeFileSync(target, source);
      if (hasTests) {
        const editDir = path.join(dir, 'Tests', 'Edit');
        fs.mkdirSync(editDir, { recursive: true });
        fs.writeFileSync(path.join(editDir, 'BridgeSelfTest.EditTests.asmdef'), JSON.stringify({
          name: 'BridgeSelfTest.EditTests', references: ['UnityEngine.TestRunner', 'UnityEditor.TestRunner'],
          includePlatforms: ['Editor'], overrideReferences: true, precompiledReferences: ['nunit.framework.dll'],
          autoReferenced: false, defineConstraints: ['UNITY_INCLUDE_TESTS'],
        }, null, 2));
        fs.writeFileSync(path.join(editDir, 'SelfTestEdit.cs'), `using NUnit.Framework;
namespace BridgeSelfTest.Tests { public class SelfTestEdit { [Test] public void Passes() { Assert.AreEqual(2, 1 + 1); } } }
`);
      }
      const r = await compile(project, { hot: false, wait: true });
      expect(r.ok && !r.stalled && (r.compiled || r.reloaded), 'initial full compile failed: ' + compileSummary(r).join(' | '));
      const p = await ev(`var sc = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
var cam = new GameObject("Main Camera", typeof(Camera)).GetComponent<Camera>();
cam.clearFlags = CameraClearFlags.SolidColor;
cam.backgroundColor = Color.blue;
var canvas = new GameObject("Canvas", typeof(Canvas));
canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
var panel = new GameObject("Panel", typeof(RectTransform), typeof(UnityEngine.UI.Image));
panel.transform.SetParent(canvas.transform, false);
panel.GetComponent<UnityEngine.UI.Image>().color = Color.red;
new GameObject("Target", typeof(BridgeSelfTest.SelfTestTarget));
EditorSceneManager.SaveScene(sc, "${scene}");
return sc.path;`);
      expect(p === scene, 'scene: ' + p);
      return `${r.ms} ms`;
    });

    await step('eval + unchanged compile (hot & --no-hot)', async () => {
      expect((await ev('1 + 2')) === '3', 'eval 1 + 2 != 3');
      expect((await ev(`${find}.Value()`)) === '42', 'Value() != 42');
      const r1 = await compile(project);
      expect(r1.ok && !r1.stalled && r1.unchanged && r1.ms < 3000, 'unchanged hot compile: ' + compileSummary(r1).join(' | '));
      const r2 = await compile(project, { hot: false });
      expect(r2.ok && !r2.stalled && r2.unchanged && r2.ms < 4000, 'unchanged --no-hot compile: ' + compileSummary(r2).join(' | '));
      return `hot ${r1.ms} ms, --no-hot ${r2.ms} ms`;
    });

    await step('hot reload: method body patch + revert', async () => {
      edit('public int Value() => secret + 1;', 'public int Value() => secret + 1000;');
      const r1 = await compile(project);
      expect(r1.ok && !r1.stalled && r1.hot && r1.patched >= 1, 'not hot-patched: ' + compileSummary(r1).join(' | '));
      expect((await ev(`${find}.Value()`)) === '1041', 'patched Value() != 1041');
      fs.writeFileSync(target, source);
      const r2 = await compile(project);
      expect(r2.ok && !r2.stalled && r2.hot && r2.restored >= 1, 'not reverted: ' + compileSummary(r2).join(' | '));
      expect((await ev(`${find}.Value()`)) === '42', 'reverted Value() != 42');
      return `patch ${r1.ms} ms, revert ${r2.ms} ms`;
    });

    await step('full compile --wait (serialized field + revert) + hot-patch after reload', async () => {
      edit('public int frames;', 'public long frames;\n        public static int ExtraProbe() => 77;');
      const r1 = await compile(project, { wait: true });
      expect(r1.ok && !r1.stalled && r1.compiled && r1.reloaded, 'full compile --wait failed: ' + compileSummary(r1).join(' | '));
      expect((await ev('BridgeSelfTest.SelfTestTarget.ExtraProbe()')) === '77', 'ExtraProbe() != 77');
      fs.writeFileSync(target, source);
      const r2 = await compile(project, { wait: true });
      expect(r2.ok && !r2.stalled && r2.compiled && r2.reloaded, 'revert compile --wait failed: ' + compileSummary(r2).join(' | '));
      edit('public int Value() => secret + 1;', 'public int Value() => secret + 500;');
      const rHot = await compile(project);
      expect(rHot.ok && !rHot.stalled && rHot.hot && rHot.patched === 1, 'hot-patch right after full compile failed: ' + compileSummary(rHot).join(' | '));
      expect((await ev(`${find}.Value()`)) === '541', 'hot-patched Value() != 541');
      fs.writeFileSync(target, source);
      await compile(project);
      return `compile ${r1.ms} ms, revert ${r2.ms} ms, hot ${rHot.ms} ms`;
    });

    await step('full compile --no-hot', async () => {
      edit('public int frames;', 'public long frames;');
      const r1 = await compile(project, { hot: false });
      expect(r1.ok && !r1.stalled && r1.compiled && r1.reloaded, 'compile --no-hot failed: ' + compileSummary(r1).join(' | '));
      expect((await ev('typeof(BridgeSelfTest.SelfTestTarget).GetField("frames").FieldType.Name')) === 'Int64', 'frames field not Int64');
      fs.writeFileSync(target, source);
      const r2 = await compile(project, { hot: false, wait: true });
      expect(r2.ok && !r2.stalled && r2.compiled && r2.reloaded, 'revert --no-hot failed: ' + compileSummary(r2).join(' | '));
      return `${r1.ms} ms`;
    });

    await step('default / background compile + eval on new code', async () => {
      edit('public int frames;', 'public long frames;\n        public static int BgProbe() => 888;');
      const rc = await compile(project);
      expect(rc.ok && !rc.stalled && rc.compiled && rc.reloaded, 'default full compile failed: ' + compileSummary(rc).join(' | '));
      expect((await ev('BridgeSelfTest.SelfTestTarget.BgProbe()')) === '888', 'BgProbe() != 888 after default compile');
      // Mô phỏng thêm ca có bg-compile.json đang chờ trên bridge 0.6.0 (compileRequested < 0): lệnh eval kế tiếp phải chờ xong và chạy trên code mới
      const s0 = await status(project, 3000);
      fs.writeFileSync(target, source.replace('public int frames;', 'public int frames;\n        public static int BgProbe() => 999;'));
      const bgPath = path.join(dataDir(project), 'bg-compile.json');
      fs.writeFileSync(bgPath, JSON.stringify({
        at: Date.now(), processId: s0.processId, domain: s0.domain,
        compileStarted: s0.compileStarted, compileFinished: s0.compileFinished,
        compileRequested: -1, reason: 'legacy bg selftest',
      }));
      await call(project, 'compile', { body: {}, timeoutMs: 300, retry: false }).catch(() => {});
      const tBg = Date.now();
      const re = await evaluate(project, 'BridgeSelfTest.SelfTestTarget.BgProbe()');
      expect(re.ok && !re.stalled && String(re.result).trim() === '999', 'eval after bg-compile failed: ' + JSON.stringify(re));
      expect(!fs.existsSync(bgPath), 'bg-compile.json not cleaned up');
      return `default ${rc.ms} ms, bg+eval ${Date.now() - tBg} ms`;
    });

    await step('compile error (quick check + --no-hot) without stalling', async () => {
      fs.writeFileSync(target, source.replace('public int Value() => secret + 1;', 'public int Value() => no_such_ident;'));
      const r1 = await compile(project);
      expect(!r1.ok && !r1.stalled && r1.errors.some((e) => /CS0103/.test(e)), 'quick check error: ' + compileSummary(r1).join(' | '));
      const r2 = await compile(project, { hot: false, wait: true });
      expect(!r2.ok && !r2.stalled && r2.errors.some((e) => /CS0103/.test(e)), '--no-hot error: ' + compileSummary(r2).join(' | '));
      fs.writeFileSync(target, source);
      const r3 = await compile(project, { hot: false, wait: true });
      expect(r3.ok && !r3.stalled, 'recover compile failed: ' + compileSummary(r3).join(' | '));
      return `quick ${r1.ms} ms, full error ${r2.ms} ms`;
    });

    await step('scenario: auto-compile (full + hot) + play + shot + Play --restart-play', async () => {
      try {
        edit('public int frames;', 'public long frames;\n        public int scenVal = 333;');
        const shot = path.join(dir, 'legacy-shot.png');
        const rFull = await scenario(project, [
          { play: { scene } },
          { wait: { frames: 3 } },
          { eval: `${find}.scenVal`, expect: '333' },
          { shot: { out: shot, w: 320, h: 240 } },
        ], { logs: 'none' });
        expect(rFull.ok && rFull.steps[0]?.action === 'compile' && /full compile done/i.test(rFull.steps[0]?.text || '') && rFull.shots.length === 1 && fs.existsSync(shot),
          'scenario full auto-compile failed: ' + scenarioSummary(rFull).join(' | '));
        fs.rmSync(shot, { force: true });

        edit('public int Value() => secret + 1;', 'public int Value() => secret + 200;');
        const rHot = await scenario(project, [{ eval: `${find}.Value()`, expect: '241' }], { logs: 'none' });
        expect(rHot.ok && rHot.steps[0]?.action === 'compile' && /hot-patched/i.test(rHot.steps[0]?.text || ''),
          'scenario hot auto-compile failed: ' + scenarioSummary(rHot).join(' | '));

        const p = await runCmd(project, 'play', { scene });
        expect(p.ok !== false, 'play: ' + (p.error || p.text));
        edit('public long frames;', 'public int frames;');
        const rRest = await compile(project, { wait: true, restartPlay: true });
        expect(rRest.ok && !rRest.stalled && rRest.compiled && rRest.reloaded && rRest.playRestarted,
          'Play --restart-play compile failed: ' + compileSummary(rRest).join(' | '));
        expect((await ev('typeof(BridgeSelfTest.SelfTestTarget).GetField("frames").FieldType.Name')) === 'Int32', 'frames field not Int32 after restartPlay');
        await stopPlay();
        return `full ${rFull.ms} ms, hot ${rHot.ms} ms, restartPlay ${rRest.ms} ms`;
      } finally {
        await stopPlay();
      }
    });

    await step('test: EditMode auto-compile + run', async () => {
      fs.writeFileSync(target, source);
      if (!hasTests) {
        const rc = await compile(project, { wait: true });
        expect(rc.ok && !rc.stalled, compileSummary(rc).join(' | '));
        return 'skipped (test project has no com.unity.test-framework)';
      }
      const r = await runTests(project, { mode: 'edit', filter: 'BridgeSelfTest.Tests.SelfTestEdit.Passes' });
      expect(r.ok !== false && !r.stalled && r.total === 1 && r.passed === 1 && r.failed === 0, testSummary(r).join(' | '));
      return `${r.wallMs ?? r.ms} ms`;
    });

    await step('compile: static analysis on legacy bridge', async () => {
      await stopPlay();
      await ev(`EditorSceneManager.OpenScene(${JSON.stringify(scene)}); return "ok";`);
      fs.writeFileSync(target, source);
      await compile(project, { wait: true });
      try {
        edit('public int Value() => secret + 1;', 'public int Value() { var _ = gameObject?.name; return secret + 601; }');
        const rBug = await compile(project);
        expect(rBug.ok && !rBug.stalled && rBug.hot && rBug.patched >= 1,
          'legacy hot-patch with bug warning failed: ' + compileSummary(rBug).join(' | '));
        expect(Array.isArray(rBug.warnings) && rBug.warnings.some((w) => w.id === 'UNT0008' && w.group === 'bug')
          && compileSummary(rBug).some((l) => /warning UNT0008:.*\[bug\]/.test(l)),
          'legacy missing UNT0008 [bug] warning: ' + compileSummary(rBug).join(' | '));
        expect((await ev(`${find}.Value()`)) === '642', 'legacy patched Value() != 642');

        edit('return secret + 601;', 'return secret + 602;');
        const rStrict = await compile(project, { strict: true });
        expect(!rStrict.ok && rStrict.strictFailed && (rStrict.errors || []).some((e) => /error UNT0008:.*\[bug, --strict\]/.test(e)),
          'legacy --strict did not reject bug warning: ' + compileSummary(rStrict).join(' | '));
        expect((await ev(`${find}.Value()`)) === '642', 'legacy --strict unexpectedly patched Value()');

        const rNo = await compile(project, { noAnalyze: true });
        expect(rNo.ok && Array.isArray(rNo.warnings) && rNo.warnings.length === 0,
          'legacy --no-analyze emitted warnings: ' + JSON.stringify(rNo.warnings));
        return `warn+patch ${rBug.ms} ms, --strict + --no-analyze ok`;
      } finally {
        fs.writeFileSync(target, source);
        await compile(project);
      }
    });

    await step('ref-check: legacy bridge clear message + edit/set unaffected + compile refcheck', async () => {
      const badCs = path.join(dir, 'LegacyWrongName.cs');
      try {
        const rChk = await checkRefs(project, { scene });
        expect(rChk.ok === false && /bridge in this game does not have the check command.*run sync \/ publish/i.test(rChk.error || ''),
          'legacy check did not return clear bridge guidance: ' + JSON.stringify(rChk));

        const rEdit = await call(project, 'edit', { body: { scene, ops: [{ op: 'create', path: 'LegacyProbe', components: ['Image'] }] }, timeoutMs: 60000 });
        expect(rEdit.ok && !rEdit.warnings, 'legacy edit failed: ' + JSON.stringify(rEdit));
        const rSet = await call(project, 'set', { body: { scene, path: 'LegacyProbe', values: { color: [0, 1, 0, 1] } }, timeoutMs: 60000 });
        expect(rSet.ok && !rSet.warnings, 'legacy set failed: ' + JSON.stringify(rSet));
        const rDelNode = await call(project, 'edit', { body: { scene, ops: [{ op: 'delete', path: 'LegacyProbe' }] }, timeoutMs: 60000 });
        expect(rDelNode.ok, 'legacy edit delete failed: ' + JSON.stringify(rDelNode));

        fs.writeFileSync(badCs, 'namespace BridgeSelfTest { public struct LegacyHeader { public int v; } public class ActualLegacyComp : UnityEngine.MonoBehaviour { public int x; } }\n', 'utf8');
        const rComp = await compile(project, { hot: false, wait: true });
        expect(rComp.ok && (rComp.refWarnings || []).some((w) => /LegacyWrongName\.cs: struct LegacyHeader precedes class ActualLegacyComp/.test(w)),
          'Unity-less compile refcheck did not run on legacy bridge: ' + JSON.stringify(rComp.refWarnings));

        return 'clear legacy check message · edit unaffected · Unity-less compile refcheck ok';
      } finally {
        fs.rmSync(badCs, { force: true });
        fs.rmSync(badCs + '.meta', { force: true });
      }
    });

    await step('cleanup: delete test files, full compile', async () => {
      stopAutoApply(project);
      fs.rmSync(path.join(dataDir(project), 'bg-compile.json'), { force: true });
      await stopPlay();
      await ev('EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); return null;').catch(() => {});
      fs.rmSync(dir, { recursive: true, force: true });
      fs.rmSync(dir + '.meta', { force: true });
      const r = await compile(project, { hot: false, wait: true });
      expect(r.ok && !r.stalled, compileSummary(r).join(' | '));
      expect(playModeLines() === playModeAtStart, `ProjectSettings/EditorSettings.asset Enter Play Mode lines changed: ${playModeAtStart} -> ${playModeLines()}`);
      return `${r.ms} ms`;
    });

    if (!args['keep-up']) {
      await step('down: stop headless Unity', async () => {
        const d = await unityDown(project);
        expect(d.ok, d.note);
        return d.note;
      });
    }

    await step('restore dev channel', async () => await restoreDev());
  } finally {
    try { fs.rmSync(dir, { recursive: true, force: true }); fs.rmSync(dir + '.meta', { force: true }); } catch {}
    if (!args['keep-up'] && (await status(project, 2000))?.batchMode) await unityDown(project).catch(() => {});
    if (!args['keep-up']) {
      await stopCliServers({ project }).catch(() => {});
      await stopCliServers({ project: null }).catch(() => {});
    }
    await restoreDev().catch((e) => console.error(`  ✘ restore dev channel failed: ${e.message}`));
  }

  const failed = results.filter((r) => !r.ok);
  console.log(`\n${failed.length ? '✘' : '✔'} ${results.length - failed.length}/${results.length} steps passed · ${Math.round(results.reduce((s, r) => s + r.ms, 0) / 1000)} s`);
  if (failed.length) setExitCode(1);
}

