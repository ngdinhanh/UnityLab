#!/usr/bin/env node
// cli-app.mjs — lazy CLI router for UnityLab (`tools/cli/*.mjs` loaded on demand).

import { norm, installDir, status, resolveProject, unityRunning, workingProject, isBridgeKnownAlive, lastResolvedProject, unityUp, flushHotSnapshots } from './client/core.mjs';
import { logUsage } from './usage.mjs';
import { reqStore, reqCtx, installConsoleRouter, rawConsoleError, setExitCode, getExitCode, writeErr, callerEnv } from './reqctx.mjs';
import { parseArgs } from './cli-common.mjs';
import { describeError, errorNextLines } from './errcodes.mjs';
import { debugSwallow } from './debug-log.mjs';
import { IS_PACKAGED_BUILD, INTERNAL_COMMANDS, isFrameWatchArgs, waitReady, fixManifest, watchDebounceMs } from './cli/cli-helpers.mjs';

export { waitReady, fixManifest, watchDebounceMs, parseArgs };

const VALID_COMMANDS = [
  'new', 'install', 'agents', 'sync', 'uninstall', 'status', 'wait', 'call', 'import',
  'publish', 'rollback', 'list', 'meta', 'serve', 'queue', 'who', 'release',
  'compile', 'play', 'stop', 'shot', 'reload',
  'logs', 'tree', 'get', 'set', 'edit', 'check', 'input', 'time', 'refs', 'overview', 'dialog', 'worker', 'bench', 'playcheck', 'up', 'down', 'eval', 'test', 'scenario', 'selftest',
  'warm', 'watch', 'trace', 'hotstats', 'usage', 'pack', 'update', 'register', 'gh-release', 'difftest', 'survey', 'hrcompare', 'replay', 'stress', 'lab', 'ui', 'hit', 'probe', 'profile', 'errors', 'settings', 'spy', 'editor', 'code', 'spatial', 'verify', 'recorder',
];
const VALID_COMMAND_SET = new Set(VALID_COMMANDS);
const VALID_COMMAND_NAMES = [...VALID_COMMANDS, 'help'];

async function dispatchCommand(cmdName, args) {
  switch (cmdName) {
    case 'new': return (await import('./cli/project-cmd.mjs')).cmdNew(args);
    case 'install': return (await import('./cli/project-cmd.mjs')).cmdInstall(args);
    case 'agents': return (await import('./cli/project-cmd.mjs')).cmdAgents(args);
    case 'sync': return (await import('./cli/project-cmd.mjs')).cmdSync(args);
    case 'uninstall': return (await import('./cli/project-cmd.mjs')).cmdUninstall(args);
    case 'status': return (await import('./cli/project-cmd.mjs')).cmdStatus(args);
    case 'wait': return (await import('./cli/project-cmd.mjs')).cmdWait(args);
    case 'call': return (await import('./cli/project-cmd.mjs')).cmdCall(args);
    case 'import': return (await import('./cli/project-cmd.mjs')).cmdImport(args);
    case 'up': return (await import('./cli/project-cmd.mjs')).cmdUp(args);
    case 'down': return (await import('./cli/project-cmd.mjs')).cmdDown(args);
    case 'worker': return (await import('./cli/project-cmd.mjs')).cmdWorker(args);
    case 'lab': return (await import('./cli/project-cmd.mjs')).cmdLab(args);
    case 'queue':
    case 'who': return (await import('./cli/project-cmd.mjs')).cmdQueue(args);
    case 'release': return (await import('./cli/project-cmd.mjs')).cmdRelease(args);

    case 'play': return (await import('./cli/play-cmd.mjs')).cmdPlay(args);
    case 'stop': return (await import('./cli/play-cmd.mjs')).cmdStop(args);
    case 'shot': return (await import('./cli/play-cmd.mjs')).cmdShot(args);
    case 'hit': return (await import('./cli/play-cmd.mjs')).cmdHit(args);
    case 'input': return (await import('./cli/play-cmd.mjs')).cmdInput(args);
    case 'time': return (await import('./cli/play-cmd.mjs')).cmdTime(args);
    case 'ui': return (await import('./cli/play-cmd.mjs')).cmdUi(args);
    case 'probe': return (await import('./cli/play-cmd.mjs')).cmdProbe(args);
    case 'profile': return (await import('./cli/play-cmd.mjs')).cmdProfile(args);
    case 'scenario': return (await import('./cli/play-cmd.mjs')).cmdScenario(args);
    case 'recorder': return (await import('./cli/play-cmd.mjs')).cmdRecorder(args);
    case 'verify': return (await import('./cli/play-cmd.mjs')).cmdVerify(args);
    case 'spatial': return (await import('./cli/play-cmd.mjs')).cmdSpatial(args);
    case 'playcheck': return (await import('./cli/play-cmd.mjs')).cmdPlaycheck(args);

    case 'compile': return (await import('./cli/code-cmd.mjs')).cmdCompile(args);
    case 'warm': return (await import('./cli/code-cmd.mjs')).cmdWarm(args);
    case 'watch': return (await import('./cli/code-cmd.mjs')).cmdWatch(args);
    case 'trace': return (await import('./cli/code-cmd.mjs')).cmdTrace(args);
    case 'reload': return (await import('./cli/code-cmd.mjs')).cmdReload(args);
    case 'hotstats': return (await import('./cli/code-cmd.mjs')).cmdHotstats(args);
    case 'eval': return (await import('./cli/code-cmd.mjs')).cmdEval(args);
    case 'test': return (await import('./cli/code-cmd.mjs')).cmdTest(args);
    case 'logs':
    case 'tree':
    case 'get':
    case 'set': return (await import('./cli/code-cmd.mjs')).cmdCore(args);
    case 'edit': return (await import('./cli/code-cmd.mjs')).cmdEdit(args);
    case 'check': return (await import('./cli/code-cmd.mjs')).cmdCheck(args);
    case 'code': return (await import('./cli/code-cmd.mjs')).cmdCode(args);
    case 'settings': return (await import('./cli/code-cmd.mjs')).cmdSettings(args);
    case 'spy': return (await import('./cli/code-cmd.mjs')).cmdSpy(args);
    case 'editor': return (await import('./cli/code-cmd.mjs')).cmdEditor(args);
    case 'refs': return (await import('./cli/code-cmd.mjs')).cmdRefs(args);
    case 'overview': return (await import('./cli/code-cmd.mjs')).cmdOverview(args);
    case 'dialog': return (await import('./cli/code-cmd.mjs')).cmdDialog(args);

    case 'publish': return (await import('./cli/admin-cmd.mjs')).cmdPublish(args);
    case 'rollback': return (await import('./cli/admin-cmd.mjs')).cmdRollback(args);
    case 'list': return (await import('./cli/admin-cmd.mjs')).cmdList(args);
    case 'meta': return (await import('./cli/admin-cmd.mjs')).cmdMeta(args);
    case 'pack': return (await import('./cli/admin-cmd.mjs')).cmdPack(args);
    case 'update': return (await import('./cli/admin-cmd.mjs')).cmdUpdate(args);
    case 'register': return (await import('./cli/admin-cmd.mjs')).cmdRegister(args);
    case 'gh-release': return (await import('./cli/admin-cmd.mjs')).cmdGhRelease(args);
    case 'serve': return (await import('./cli/admin-cmd.mjs')).cmdServe(args);
    case 'usage': return (await import('./cli/admin-cmd.mjs')).cmdUsage(args);
    case 'errors': return (await import('./cli/admin-cmd.mjs')).cmdErrors(args);
    case 'selftest': return (await import('./cli/admin-cmd.mjs')).cmdSelftest(args);
    case 'difftest': return (await import('./cli/admin-cmd.mjs')).cmdDifftest(args);
    case 'survey': return (await import('./cli/admin-cmd.mjs')).cmdSurvey(args);
    case 'hrcompare': return (await import('./cli/admin-cmd.mjs')).cmdHrcompare(args);
    case 'replay': return (await import('./cli/admin-cmd.mjs')).cmdReplay(args);
    case 'stress': return (await import('./cli/admin-cmd.mjs')).cmdStress(args);
    case 'bench': return (await import('./cli/admin-cmd.mjs')).cmdBench(args);

    default:
      throw new Error(`Unknown command: ${cmdName}`);
  }
}

export async function commandsMap() {
  const [proj, play, code, admin] = await Promise.all([
    import('./cli/project-cmd.mjs'),
    import('./cli/play-cmd.mjs'),
    import('./cli/code-cmd.mjs'),
    import('./cli/admin-cmd.mjs'),
  ]);
  return {
    new: proj.cmdNew, install: proj.cmdInstall, agents: proj.cmdAgents, sync: proj.cmdSync, uninstall: proj.cmdUninstall, status: proj.cmdStatus, wait: proj.cmdWait, call: proj.cmdCall, import: proj.cmdImport,
    publish: admin.cmdPublish, rollback: admin.cmdRollback, list: admin.cmdList, meta: admin.cmdMeta, serve: admin.cmdServe, queue: proj.cmdQueue, who: proj.cmdQueue, release: proj.cmdRelease,
    compile: code.cmdCompile, play: play.cmdPlay, stop: play.cmdStop, shot: play.cmdShot, reload: code.cmdReload,
    logs: code.cmdCore, tree: code.cmdCore, get: code.cmdCore, set: code.cmdCore, edit: code.cmdEdit, check: code.cmdCheck, input: play.cmdInput, time: play.cmdTime, refs: code.cmdRefs, overview: code.cmdOverview, dialog: code.cmdDialog, worker: proj.cmdWorker, bench: admin.cmdBench, playcheck: play.cmdPlaycheck, up: proj.cmdUp, down: proj.cmdDown, eval: code.cmdEval, test: code.cmdTest, scenario: play.cmdScenario, selftest: admin.cmdSelftest,
    warm: code.cmdWarm, watch: code.cmdWatch, trace: code.cmdTrace, hotstats: code.cmdHotstats, usage: admin.cmdUsage, pack: admin.cmdPack, update: admin.cmdUpdate, register: admin.cmdRegister, 'gh-release': admin.cmdGhRelease, difftest: admin.cmdDifftest, survey: admin.cmdSurvey, hrcompare: admin.cmdHrcompare, replay: admin.cmdReplay, stress: admin.cmdStress, lab: proj.cmdLab, ui: play.cmdUi, hit: play.cmdHit, probe: play.cmdProbe, profile: play.cmdProfile, errors: admin.cmdErrors, settings: code.cmdSettings, spy: code.cmdSpy, editor: code.cmdEditor, code: code.cmdCode, spatial: play.cmdSpatial, verify: play.cmdVerify, recorder: play.cmdRecorder,
  };
}

const NO_SESSION = new Set(['new', 'install', 'agents', 'sync', 'uninstall', 'status', 'publish', 'rollback', 'list', 'meta', 'pack', 'update', 'register', 'gh-release', 'selftest', 'lab', 'usage', 'serve', 'help']);
const NO_USAGE = new Set(['usage', 'list', 'meta', 'publish', 'rollback', 'pack', 'update', 'register', 'gh-release', 'errors', 'serve', 'queue', 'who', 'help']);

export async function runCli(argv, opts = {}) {
  installConsoleRouter();
  const existingCtx = reqCtx();
  if (!existingCtx) {
    const directCtx = {
      cwd: process.cwd(),
      env: process.env,
      pid: process.pid,
      ppid: process.ppid,
      session: process.env.UNITYLAB_SESSION || null,
      ...(opts.preReadStdin !== undefined ? { stdin: opts.preReadStdin, isTTY: false } : {}),
      exitCode: 0,
      capturedOut: [],
      resolvedProject: null,
      disconnected: false,
      onDisconnect: new Set(),
      writeStdout: null,
      writeStderr: null,
    };
    await reqStore.run(directCtx, () => runCliInner(argv));
    if (directCtx.exitCode) process.exitCode = directCtx.exitCode;
    return directCtx.exitCode;
  }
  return runCliInner(argv);
}

const NEEDS_EDITOR = new Set(['compile', 'eval', 'scenario', 'test', 'tree', 'get', 'set', 'edit', 'check', 'reload', 'ui', 'hit', 'probe', 'input', 'time', 'watch', 'trace',
  'profile', 'play', 'shot', 'call', 'playcheck', 'settings', 'spy', 'editor', 'code', 'spatial', 'verify', 'recorder']);
async function autoUpForCli(cmdName, args) {
  if (!NEEDS_EDITOR.has(cmdName) || (callerEnv('UNITYLAB_AUTOUP') ?? callerEnv('UNITY_BRIDGE_AUTOUP')) === '0') return;
  if (cmdName === 'call' && /^(status|ping)$/.test(String(args._[1] || ''))) return;
  let p = null;
  try { p = await resolveProject(args.game); } catch (e) { debugSwallow('cli.autoUp.resolve', e); return; }
  if (!installDir(p)) return;
  if (isBridgeKnownAlive(p)) return;
  if (await status(p, 2000) || unityRunning(p)) return;
  const u = await unityUp(p, { log: (m) => writeErr('  ' + m + '\n') });
  writeErr(`  (no Editor was open: started a headless Unity automatically, ${Math.round((u?.ms || 0) / 1000)} s; down when done)\n`);
}

async function runCliInner(argv) {
  const args = parseArgs(argv);
  const ctx = reqCtx();
  if (ctx) {
    if (typeof args.as === 'string' && args.as.trim()) ctx.session = args.as.trim();
    ctx.noWait = !!args['no-wait'];
    ctx.raw = !!args.raw;
    ctx.quiet = !!args.quiet;
  }
  const cmdName = args._[0];
  if (!cmdName) {
    const { HELP } = await import('./cli/help-text.mjs');
    console.log(HELP);
    setExitCode(0);
    return getExitCode();
  }
  if (IS_PACKAGED_BUILD && INTERNAL_COMMANDS.has(cmdName)) {
    const msg = `✘ '${cmdName}' is not available in this build`;
    if (ctx?.writeStderr) ctx.writeStderr(msg + '\n');
    else rawConsoleError(msg);
    setExitCode(1);
    return getExitCode();
  }
  if (cmdName === 'help') {
    const { HELP, COMMAND_HELP, unknownCommandMessage } = await import('./cli/help-text.mjs');
    const topic = args._[1];
    if (!topic) { console.log(HELP); setExitCode(0); return getExitCode(); }
    if (IS_PACKAGED_BUILD && INTERNAL_COMMANDS.has(topic)) {
      const msg = `✘ '${topic}' is not available in this build`;
      if (ctx?.writeStderr) ctx.writeStderr(msg + '\n');
      else rawConsoleError(msg);
      setExitCode(1);
      return getExitCode();
    }
    if (COMMAND_HELP[topic]) { console.log(COMMAND_HELP[topic]); setExitCode(0); return getExitCode(); }
    console.error(unknownCommandMessage(topic, VALID_COMMAND_NAMES));
    setExitCode(1);
    return getExitCode();
  }
  if (args.help) {
    const { HELP, COMMAND_HELP, unknownCommandMessage } = await import('./cli/help-text.mjs');
    if (COMMAND_HELP[cmdName]) { console.log(COMMAND_HELP[cmdName]); setExitCode(0); return getExitCode(); }
    if (!VALID_COMMAND_SET.has(cmdName)) { console.error(unknownCommandMessage(cmdName, VALID_COMMAND_NAMES)); setExitCode(1); return getExitCode(); }
    console.log(HELP);
    setExitCode(0);
    return getExitCode();
  }
  if (!VALID_COMMAND_SET.has(cmdName)) {
    const { unknownCommandMessage } = await import('./cli/help-text.mjs');
    console.error(unknownCommandMessage(cmdName, VALID_COMMAND_NAMES));
    setExitCode(1);
    return getExitCode();
  }

  const skipUsage = NO_USAGE.has(cmdName) || (cmdName === 'watch' && !isFrameWatchArgs(args)) || (cmdName === 'warm' && args.quiet) || (cmdName === 'new' && args['prepare-spare']);
  const tCmd0 = Date.now();
  if (skipUsage && ctx) ctx.capturedOut = null;
  let sess = null;
  let caughtErr = null;
  try {
    if (!NO_SESSION.has(cmdName)) {
      const { sessionFor, withSession } = await import('./lab.mjs');
      sess = sessionFor(args.game ? norm(args.game) : workingProject());
      if (!sess) await autoUpForCli(cmdName, args);
      if (sess && !sess.noLab) {
        if (cmdName === 'worker') throw new Error('in a worktree session, commands run in the shared lab Editor; no extra worker Editor (lab status)');
        const out = await withSession(sess, () => dispatchCommand(cmdName, args));
        for (const n of out.notes) console.log(n);
      } else {
        await dispatchCommand(cmdName, args);
      }
    } else {
      await autoUpForCli(cmdName, args);
      await dispatchCommand(cmdName, args);
    }
    if (getExitCode() && !args.raw && ctx?.capturedOut?.length) {
      const outText = ctx.capturedOut.join('\n');
      if (!outText.includes('\n  next: ')) {
        const info = describeError(outText, { cmd: cmdName });
        if (info) for (const line of errorNextLines(info)) console.log(line);
      }
    }
    if (ctx?.remote) void flushHotSnapshots().catch((e) => debugSwallow('cli.flushHotSnapshots', e));
    else await flushHotSnapshots();
  } catch (e) {
    caughtErr = e;
    const info = describeError(e.message, { cmd: cmdName });
    const text = [`✘ ${e.message}`, ...errorNextLines(info), ...(ctx?.raw && info ? ['  error: ' + JSON.stringify({ ok: false, error: e.message, ...info })] : [])].join('\n');
    if (ctx?.writeStderr) ctx.writeStderr(text + '\n');
    else rawConsoleError(text);
    setExitCode(1);
  } finally {
    if (!skipUsage) {
      const ok = !caughtErr && !getExitCode();
      const target =
        lastResolvedProject() ||
        sess?.lab ||
        (typeof args.game === 'string' ? norm(args.game) : cmdName === 'new' && typeof args._[1] === 'string' ? norm(args._[1]) : workingProject());
      const captured = ctx?.capturedOut || [];
      const usagePromise = logUsage(target, {
        via: 'cli',
        cmd: cmdName,
        ms: Date.now() - tCmd0,
        ok,
        warnings: ctx?.compileWarnings,
        error: ok ? '' : caughtErr ? caughtErr.message : captured.join('\n'),
      });
      if (ctx?.remote) void usagePromise.catch((e) => debugSwallow('cli.logUsage', e));
      else await usagePromise;
    }
  }
  return getExitCode();
}
