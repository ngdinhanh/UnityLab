// Thử sức chịu: nhiều bản vá liên tiếp (cả lúc Play, khi luồng nền / async / job / luồng âm thanh đang gọi hàm được vá), nhiều lần nạp lại
// domain, hai lệnh compile cùng lúc, HotPatch bị tắt giữa chừng, đóng / mở lại Unity. Mỗi bước kiểm code chạy đúng bản mới nhất, Unity
// còn trả lời (không crash / treo), bộ nhớ Unity không phình dần. Chỉ chạy trên bản chép để thử.
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { compile, compileSummary, evaluate, runCmd, status, unityUp, unityDown, dataDir, readJson, sleep } from './client.mjs';
import { killVerified, hotPatchExpect } from './orphan-workers.mjs';

const DIR = '__Stress';
const src = (v) => `// stress test (deleted after the run)
using System.Threading;
using UnityEngine;
namespace StressTest
{
    public static class Calc
    {
        public static int Value() => ${v};
        public static volatile int fromThread, fromAsync, fromJob, fromAudio, threadErrors;
        static Thread worker;
        static volatile bool stop;
        public static void StartThread()
        {
            if (worker != null) return;
            stop = false;
            worker = new Thread(() => { while (!stop) { try { fromThread = Value(); } catch { threadErrors++; } Thread.Sleep(1); } }) { IsBackground = true };
            worker.Start();
        }
        public static void StopThread() { stop = true; worker?.Join(1000); worker = null; }
    }
    public struct CalcJob : Unity.Jobs.IJob { public void Execute() { Calc.fromJob = Calc.Value(); } }
    public class StressHost : MonoBehaviour
    {
        void Start() { DontDestroyOnLoad(gameObject); Calc.StartThread(); Loop(); var a = gameObject.AddComponent<AudioSource>(); a.Play(); }
        async void Loop() { while (this != null) { Calc.fromAsync = Calc.Value(); await System.Threading.Tasks.Task.Delay(5); } }
        void Update() { Unity.Jobs.IJobExtensions.Schedule(new CalcJob()).Complete(); }
        void OnAudioFilterRead(float[] data, int channels) { Calc.fromAudio = Calc.Value(); }
        void OnDestroy() { Calc.StopThread(); }
    }
}
`;

function unityMemoryMb(project) {
  try {
    const out = execFileSync('powershell', ['-NoProfile', '-Command',
      `Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | Where-Object { $_.CommandLine -like '*${project.replace(/'/g, "''")}*' -and $_.CommandLine -notlike '*AssetImportWorker*' } | ForEach-Object { [math]::Round($_.WorkingSetSize / 1MB) }`],
      { encoding: 'utf8' }).trim().split(/\s+/).map(Number).filter((x) => x > 0);
    return out.length ? Math.max(...out) : null;
  } catch { return null; }
}

// -> { steps: [{ name, ok, detail }], mem: [...] }
export async function stress(project, { patches = 100, reloads = 20, log = () => {} } = {}) {
  const dir = path.join(project, 'Assets', DIR);
  const file = path.join(dir, 'StressHost.cs');
  const steps = [];
  const mem = [];
  let v = 1;
  const ev = async (code) => { const r = await evaluate(project, code); return r.ok ? String(r.result) : 'EVAL ERROR ' + (r.error || ''); };
  const step = async (name, fn) => {
    const t0 = Date.now();
    try { const d = await fn(); steps.push({ name, ok: true, detail: d, ms: Date.now() - t0 }); log(`  ✔ ${name}${d ? ' · ' + d : ''} · ${Date.now() - t0} ms`); }
    catch (e) { steps.push({ name, ok: false, detail: e.message, ms: Date.now() - t0 }); log(`  ✘ ${name} · ${e.message}`); }
  };
  const expect = (c, m) => { if (!c) throw new Error(m); };
  const patch = async (opts = {}) => {
    v++;
    fs.writeFileSync(file, src(v));
    const r = await compile(project, opts);
    if (!r.ok) throw new Error(`v${v}: ` + compileSummary(r).join(' | '));
    return r;
  };
  const playing = async () => (await status(project, 5000))?.isPlaying;
  const enterPlay = async () => { const p = await runCmd(project, 'play', {}); if (p.ok === false) throw new Error('play: ' + (p.error || p.text)); await ev('new GameObject("stress").AddComponent<StressTest.StressHost>(); return 1;'); await sleep(300); };
  const exitPlay = async () => { if (await playing()) await runCmd(project, 'stop', {}); for (let i = 0; i < 120 && await playing(); i++) await sleep(250); };
  // mọi luồng đều thấy bản mới (luồng nền / async / job / âm thanh chạy liên tục)
  const allSee = async (want) => {
    let got = '';
    for (let i = 0; i < 40; i++) {
      got = await ev('StressTest.Calc.Value() + "|" + StressTest.Calc.fromThread + "|" + StressTest.Calc.fromAsync + "|" + StressTest.Calc.fromJob + "|" + StressTest.Calc.threadErrors');
      const [a, t, as, j, err] = got.split('|');
      if (a === String(want) && t === String(want) && as === String(want) && j === String(want) && err === '0') return got;
      await sleep(100);
    }
    throw new Error(`threads did not all run v${want}: value|thread|async|job|errors = ${got}`);
  };

  fs.rmSync(dir, { recursive: true, force: true });
  fs.mkdirSync(dir, { recursive: true });
  try {
    fs.writeFileSync(file, src(v));
    await step('setup: full compile', async () => { const r = await compile(project, { hot: false, wait: true }); expect(r.ok, compileSummary(r).join(' | ')); });
    mem.push({ at: 'start', mb: unityMemoryMb(project) });

    await step(`${patches} hot patches in a row (every 4th in Play, with a background thread, async loop, job and audio thread calling the patched method)`, async () => {
      const ms = [];
      let inPlay = false;
      for (let i = 0; i < patches; i++) {
        if (i % 4 === 0 && !inPlay) { await enterPlay(); inPlay = true; }
        const t0 = Date.now();
        const r = await patch();
        ms.push(Date.now() - t0);
        expect(r.hot, `patch ${i + 1} was not hot: ${r.hotNote || compileSummary(r).join(' | ')}`);
        if (inPlay) {
          await allSee(v);
          const audio = await ev('StressTest.Calc.fromAudio');
          if (audio !== String(v) && audio !== '0') { await sleep(300); }
          if (i % 4 === 3) { await exitPlay(); inPlay = false; }
        } else expect(await ev('StressTest.Calc.Value()') === String(v), `patch ${i + 1}: Value() is not ${v}`);
        if (i % 25 === 24) mem.push({ at: `after ${i + 1} patches`, mb: unityMemoryMb(project) });
      }
      await exitPlay();
      ms.sort((a, b) => a - b);
      return `median ${ms[Math.floor(ms.length / 2)]} ms, max ${ms[ms.length - 1]} ms`;
    });

    await step(`${reloads} domain reloads (full compile / enter Play with reload), patches re-applied each time`, async () => {
      for (let i = 0; i < reloads; i++) {
        if (i % 2 === 0) {
          await patch();                                           // vá nóng, rồi vào Play có nạp lại domain: bản vá phải áp lại
          const p = await runCmd(project, 'play', { fresh: true });
          expect(p.ok !== false, 'play: ' + (p.error || p.text));
          const got = await ev('StressTest.Calc.Value()');
          await exitPlay();
          expect(got === String(v), `reload ${i + 1} (Play with domain reload): Value() = ${got}, want ${v}`);
        } else {
          const r = await patch({ hot: false, wait: true });       // biên dịch đủ
          expect(r.ok, 'full compile failed');
          expect(await ev('StressTest.Calc.Value()') === String(v), `reload ${i + 1} (full compile): wrong value`);
        }
      }
      mem.push({ at: 'after reloads', mb: unityMemoryMb(project) });
      return `${reloads} reloads`;
    });

    await step('two compiles at the same time end on the newest source', async () => {
      v++;
      fs.writeFileSync(file, src(v));
      const [a, b] = await Promise.all([compile(project, {}), compile(project, {})]);
      expect(a.ok && b.ok, 'one failed: ' + compileSummary(a.ok ? b : a).join(' | '));
      const got = await ev('StressTest.Calc.Value()');
      expect(got === String(v), `Value() = ${got}, want ${v}`);
      return `${a.hot ? 'hot' : 'full'} + ${b.hot ? 'hot' : 'full'}`;
    });

    await step('HotPatch killed between two compiles: the next compile restarts it and patches', async () => {
      const st = readJson(path.join(dataDir(project), 'hotpatch.json'), null);
      expect(st?.pid, 'no HotPatch running');
      // chỉ dừng khi PID đúng là daemon HotPatch của project này (không dừng nhầm tiến trình khác nếu PID đã bị dùng lại)
      const k = killVerified([st], hotPatchExpect(dataDir(project)), { tree: false });
      expect(k.killed.length === 1, 'HotPatch PID ' + st.pid + ' not stopped: ' + (k.skipped[0]?.reason || '?'));
      await sleep(500);
      const r = await patch();
      expect(r.ok, compileSummary(r).join(' | '));
      expect(await ev('StressTest.Calc.Value()') === String(v), 'wrong value after HotPatch restart');
      return r.hot ? 'hot after restart' : 'full compile after restart: ' + (r.hotNote || '').slice(0, 80);
    });

    await step('Unity closed and reopened: hot patching works on the next edit', async () => {
      await unityDown(project);
      await unityUp(project, {});
      const r = await patch();
      expect(r.ok, compileSummary(r).join(' | '));
      expect(await ev('StressTest.Calc.Value()') === String(v), 'wrong value after reopening Unity');
      return r.hot ? 'hot' : 'full: ' + (r.hotNote || '').slice(0, 80);
    });
    mem.push({ at: 'end', mb: unityMemoryMb(project) });
  } finally {
    await exitPlay().catch(() => {});
    fs.rmSync(dir, { recursive: true, force: true });
    fs.rmSync(dir + '.meta', { force: true });
    await compile(project, { hot: false, wait: true }).catch(() => {});
  }
  // bộ nhớ: so ở trạng thái ổn định (lần vào Play đầu nạp scene / asset của game, large project +2 GB): nửa sau chuỗi bản vá (sau 50 -> sau
  // 100) không được phình quá 100 MB (rò rỉ theo bản vá thì tăng đều suốt chuỗi)
  const at = (k) => mem.find((m) => m.at === k)?.mb;
  const half = at(`after ${Math.round(patches / 2 / 25) * 25} patches`), all = at(`after ${patches} patches`);
  if (half && all) steps.push({ name: 'memory', ok: all - half < 100, detail: `${half} MB -> ${all} MB over the last ${patches - Math.round(patches / 2 / 25) * 25} patches` });
  return { steps, mem };
}
